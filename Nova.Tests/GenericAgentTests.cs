using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.AI.Providers;
using Nova.Server.Execution.Contacts;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Nova.Tests.Support;
using Xunit;

namespace Nova.Tests;

public class GenericAgentTests
{
    private sealed class ScriptedToolModel : IToolChatModelProvider
    {
        private readonly Queue<Func<IReadOnlyList<ChatTurn>, IReadOnlyList<ToolSpec>, ToolChatReply>> _steps = new();
        public List<List<ChatTurn>> CapturedMessages { get; } = new();

        public void Enqueue(Func<IReadOnlyList<ChatTurn>, IReadOnlyList<ToolSpec>, ToolChatReply> fn) => _steps.Enqueue(fn);
        public void Enqueue(ToolChatReply reply) => _steps.Enqueue((_, _) => reply);

        public Task<ToolChatReply> ChatWithToolsAsync(
            IReadOnlyList<ChatTurn> messages,
            IReadOnlyList<ToolSpec> tools,
            CancellationToken cancellationToken = default)
        {
            // Snapshot message contents at call time so we can verify compaction across turns.
            CapturedMessages.Add(messages.Select(m => new ChatTurn
            {
                Role = m.Role,
                Content = m.Content,
                ToolCalls = m.ToolCalls,
                ToolCallId = m.ToolCallId,
                Name = m.Name,
                CompactTag = m.CompactTag
            }).ToList());

            if (_steps.Count == 0)
                return Task.FromResult(new ToolChatReply("Done.", Array.Empty<ToolCall>(), "stop"));
            return Task.FromResult(_steps.Dequeue()(messages, tools));
        }
    }

    private sealed class MemStore : IMemoryStore
    {
        private readonly List<MemoryEntry> _items = new();
        public Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>(_items.ToList());
        public Task SetAsync(string key, string value, string category = "fact", CancellationToken ct = default)
        {
            _items.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            _items.Add(new MemoryEntry { Key = key, Value = value, Category = category });
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(_items.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();
        public List<string> RequestBodies { get; } = new();

        public void EnqueueJson(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            _responses.Enqueue(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return _responses.Dequeue();
        }
    }

    [Fact]
    public async Task GenericAgent_ExecutesParallelMemoryAndMathToolCallsInOneTurn()
    {
        var device = new FakeDevice();
        var mem = new MemStore();
        var tools = new GenericToolRegistry(device, memory: mem) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedToolModel();

        model.Enqueue(new ToolChatReply(
            string.Empty,
            new[]
            {
                new ToolCall("c1", "memory", "{\"action\":\"save\",\"key\":\"test server port\",\"value\":\"5059\"}"),
                new ToolCall("c2", "math_eval", "{\"expression\":\"(245 * 18) - 410\"}")
            },
            "tool_calls"));
        model.Enqueue(new ToolChatReply("Saved test server port = 5059 and computed (245 * 18) - 410 = 4000.", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools, mem);
        var res = await agent.RunAsync(
            new NovaAgentRequest { Goal = "remember my test server port is 5059 and calculate (245 * 18) - 410", DeviceId = "Mac" },
            session: null,
            CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.Equal(TerminationReason.Completed, res.Status);
        Assert.Contains("4000", res.Message);
        Assert.Equal(2, res.Steps);
        var saved = await mem.ListAsync();
        Assert.Single(saved);
        Assert.Equal("5059", saved[0].Value);
    }

    [Fact]
    public async Task GenericAgent_PreservesMultiTurnConversationHistoryForFollowUps()
    {
        var device = new FakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedToolModel();

        model.Enqueue((msgs, _) =>
        {
            // Verify previous turn goal AND answer are directly present in the conversation history.
            Assert.Contains(msgs, m => m.Role == "user" && (m.Content ?? "").Contains("solve x^2 - 7x + 12 = 0"));
            Assert.Contains(msgs, m => m.Role == "assistant" && (m.Content ?? "").Contains("x = 3 or x = 4"));
            return new ToolChatReply(string.Empty, new[] { new ToolCall("c1", "math_eval", "{\"expression\":\"2 * 4\"}") }, "tool_calls");
        });
        model.Enqueue(new ToolChatReply("Doubling the larger root (4) gives 8.", Array.Empty<ToolCall>(), "stop"));

        var session = new SessionState
        {
            SessionId = "s1",
            Turns = new List<SessionTurn>
            {
                new() { Goal = "solve x^2 - 7x + 12 = 0", Status = "Completed", Summary = "Answer: x = 3 or x = 4" }
            }
        };

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(
            new NovaAgentRequest { Goal = "now double the larger root", DeviceId = "Mac", SessionId = "s1" },
            session,
            CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.Contains("8", res.Message);
    }

    [Fact]
    public async Task GenericAgent_WebNavigateClickRead_UsesGroundedIdsAndCompactsOldSnapshots()
    {
        var device = new FakeDevice();
        var onArticle = false;
        var longNoise = new string('x', 240);

        device.Intercept = (_, type, args) =>
        {
            if (type == "web.navigate")
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"url\":\"https://example.org/\",\"title\":\"Home\"}" };
            if (type == "web.click")
            {
                Assert.Equal("1", args["id"]);
                Assert.Equal("/article/1", args["href"]);
                onArticle = true;
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Top Story\",\"url\":\"https://example.org/article/1\",\"title\":\"Top Story\"}" };
            }
            if (type == "web.inspect")
            {
                var url = onArticle ? "https://example.org/article/1" : "https://example.org/";
                var title = onArticle ? "Top Story" : "Home " + longNoise;
                return new NovaCommandResult
                {
                    Success = true,
                    Message = JsonSerializer.Serialize(new
                    {
                        success = true,
                        url,
                        title,
                        mediaPlaying = false,
                        scrollY = 0,
                        maxScrollY = 800,
                        elements = new[]
                        {
                            new { id = 1, tag = "a", role = "link", type = "", text = "Top Story", value = "", href = "/article/1", ctx = "1. Lead story", focused = false, selected = false }
                        }
                    })
                };
            }
            if (type == "web.read")
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"title\":\"Top Story\",\"url\":\"https://example.org/article/1\",\"text\":\"The answer is 42.\"}" };
            return null;
        };

        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedToolModel();
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "web_navigate", "{\"url\":\"https://example.org\"}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "web_click", "{\"id\":1}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c3", "web_read", "{}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("The page states the answer is 42.", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(new NovaAgentRequest { Goal = "open example.org and read Top Story", DeviceId = "Mac" }, null, CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.Contains("42", res.Message);
        // On turn 3 (after web_click produced a fresh snapshot), turn 1's earlier web_snapshot must be compacted.
        var turn3Tool1 = model.CapturedMessages[2].Single(m => m.ToolCallId == "c1");
        Assert.Contains("earlier snapshot compacted", turn3Tool1.Content ?? string.Empty);
    }

    [Fact]
    public async Task GenericAgent_EnforcesConfirmationOnConsequentialButtons_AndBlocksUngroundedIds()
    {
        var device = new FakeDevice();
        device.Intercept = (_, type, _) => type switch
        {
            "web.inspect" => new NovaCommandResult
            {
                Success = true,
                Message = JsonSerializer.Serialize(new
                {
                    success = true,
                    url = "https://shop.example.org/checkout",
                    title = "Checkout",
                    elements = new[]
                    {
                        new { id = 1, tag = "button", role = "button", type = "submit", text = "Place Order", value = "", href = "", ctx = "", focused = false, selected = false }
                    }
                })
            },
            _ => null
        };

        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedToolModel();
        // 1) Try clicking ungrounded id 99 before inspecting -> blocked, no web.click sent.
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "web_click", "{\"id\":99}") }, "tool_calls"));
        // 2) Inspect page.
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "web_inspect", "{}") }, "tool_calls"));
        // 3) Click consequential "Place Order" button without confirm -> pauses with NeedsConfirmation!
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c3", "web_click", "{\"id\":1}") }, "tool_calls"));

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(new NovaAgentRequest { Goal = "buy this item", DeviceId = "Mac", Confirm = false }, null, CancellationToken.None);

        Assert.False(res.Success);
        Assert.Equal(TerminationReason.NeedsConfirmation, res.Status);
        Assert.Contains("Place Order", res.Message);
        Assert.DoesNotContain(device.Log, c => c.Type == "web.click");
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_ChatWithToolsAsync_SerializesToolsAndParsesToolCalls()
    {
        var handler = new StubHttpHandler();
        handler.EnqueueJson("""
        {
          "choices": [
            {
              "finish_reason": "tool_calls",
              "message": {
                "role": "assistant",
                "content": "<think>checking math</think>",
                "tool_calls": [
                  {
                    "id": "call_abc",
                    "type": "function",
                    "function": {
                      "name": "math_eval",
                      "arguments": "{\"expression\":\"6 * 7\"}"
                    }
                  }
                ]
              }
            }
          ],
          "usage": { "prompt_tokens": 120, "completion_tokens": 25 }
        }
        """);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:BaseUrl"] = "https://api.groq.com/openai/v1",
                ["Model:ChatCompletionsPath"] = "/chat/completions",
                ["Model:Model"] = "openai/gpt-oss-120b",
                ["Model:ApiKey"] = "gsk_test"
            })
            .Build();

        var provider = new OpenAiCompatibleProvider(new HttpClient(handler), config);
        var reply = await provider.ChatWithToolsAsync(
            new[] { ChatTurn.System("sys"), ChatTurn.User("6 times 7") },
            new[] { new ToolSpec("math_eval", "calc", new { type = "object", properties = new { expression = new { type = "string" } } }) });

        Assert.Equal(string.Empty, reply.Content); // <think> stripped cleanly
        Assert.Single(reply.ToolCalls);
        Assert.Equal("call_abc", reply.ToolCalls[0].Id);
        Assert.Equal("math_eval", reply.ToolCalls[0].Name);
        Assert.Contains("\"tool_choice\":\"auto\"", handler.RequestBodies[0]);
        Assert.Contains("\"math_eval\"", handler.RequestBodies[0]);
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_RoundTripsGeminiThoughtSignatureExtraContent()
    {
        var handler = new StubHttpHandler();
        handler.EnqueueJson("""
        {
          "choices": [
            {
              "finish_reason": "tool_calls",
              "message": {
                "role": "assistant",
                "content": null,
                "tool_calls": [
                  {
                    "id": "call_sig_1",
                    "type": "function",
                    "extra_content": {
                      "google": {
                        "thought_signature": "SIG_TOKEN_XYZ_123"
                      }
                    },
                    "function": {
                      "name": "math_eval",
                      "arguments": "{\"expression\":\"2 + 2\"}"
                    }
                  }
                ]
              }
            }
          ]
        }
        """);
        handler.EnqueueJson("""
        {
          "choices": [
            {
              "finish_reason": "stop",
              "message": { "role": "assistant", "content": "The answer is 4." }
            }
          ]
        }
        """);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:BaseUrl"] = "https://generativelanguage.googleapis.com/v1beta/openai",
                ["Model:ChatCompletionsPath"] = "/chat/completions",
                ["Model:Model"] = "gemini-3.5-flash",
                ["Model:ApiKey"] = "AIza_test"
            })
            .Build();

        var provider = new OpenAiCompatibleProvider(new HttpClient(handler), config);
        var specs = new[] { new ToolSpec("math_eval", "calc", new { type = "object", properties = new { expression = new { type = "string" } } }) };
        var history = new List<ChatTurn> { ChatTurn.System("sys"), ChatTurn.User("2 + 2") };

        var turn1 = await provider.ChatWithToolsAsync(history, specs);
        Assert.Single(turn1.ToolCalls);
        Assert.NotNull(turn1.ToolCalls[0].ExtraContent);

        history.Add(ChatTurn.Assistant(turn1.Content, turn1.ToolCalls, turn1.ExtraContent));
        history.Add(ChatTurn.Tool("call_sig_1", "math_eval", "2 + 2 = 4"));

        var turn2 = await provider.ChatWithToolsAsync(history, specs);
        Assert.Equal("The answer is 4.", turn2.Content);
        Assert.Contains("SIG_TOKEN_XYZ_123", handler.RequestBodies[1]);
        Assert.Contains("\"extra_content\"", handler.RequestBodies[1]);
    }

    [Fact]
    public async Task GenericToolRegistry_AllToolSchemasAreStrictOpenApiCompatible()
    {
        var registry = new GenericToolRegistry(new FakeDevice());
        var specs = await registry.BuildSpecsAsync(CancellationToken.None);
        Assert.NotEmpty(specs);

        foreach (var spec in specs)
        {
            var json = JsonSerializer.Serialize(spec.ParametersSchema);
            using var doc = JsonDocument.Parse(json);
            AssertNoEmptyObjectSchemas(doc.RootElement, spec.Name);
        }

        static void AssertNoEmptyObjectSchemas(JsonElement el, string path)
        {
            if (el.ValueKind != JsonValueKind.Object) return;
            if (el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "object")
            {
                Assert.True(
                    el.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object && props.EnumerateObject().Any(),
                    $"Schema at '{path}' has type=object without non-empty properties (rejected by strict OpenAPI/Gemini hosts).");
            }
            foreach (var p in el.EnumerateObject())
                AssertNoEmptyObjectSchemas(p.Value, $"{path}.{p.Name}");
        }
    }

    [Fact]
    public async Task GenericAgent_MacInspectParsesJsonArrayAndBlocksBlindTypingWhenMultipleInputsExist()
    {
        var device = new FakeDevice();
        // MacAgent returns computer.inspect_accessibility as a raw JSON array of AccessibilityElement.
        var macAxArrayJson = JsonSerializer.Serialize(new[]
        {
            new { role = "AXWindow", subRole = "AXStandardWindow", title = "WhatsApp", description = "", value = "", actions = Array.Empty<string>(), x = 0, y = 0, width = 1000, height = 700 },
            new { role = "AXTextField", subRole = "AXSearchField", title = "Search", description = "Search or start a new chat", value = "", actions = new[] { "AXPress" }, x = 20, y = 70, width = 280, height = 34 },
            new { role = "AXTextField", subRole = "", title = "Message", description = "Type a message", value = "", actions = new[] { "AXPress" }, x = 350, y = 640, width = 600, height = 40 }
        });

        device.Intercept = (_, type, args) => type switch
        {
            "mac.open_app" => new NovaCommandResult { Success = true, Message = "Opened WhatsApp." },
            "computer.inspect_accessibility" => new NovaCommandResult { Success = true, Message = macAxArrayJson },
            "computer.activate_app" => new NovaCommandResult { Success = true, Message = "Activated." },
            "computer.edit_accessibility_value" => new NovaCommandResult { Success = true, Message = "{\"applied\":true}" },
            "computer.type" => new NovaCommandResult { Success = true, Message = "Typed." },
            _ => null
        };

        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedToolModel();
        // 1. Open WhatsApp -> must parse raw JSON array cleanly and expose [2] Search and [3] Message.
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "mac_open_app", "{\"app\":\"WhatsApp\"}") }, "tool_calls"));
        // 2. Attempt blind typing without an explicit id -> must be BLOCKED (never sent to computer.type!).
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "mac_type", "{\"app\":\"WhatsApp\",\"text\":\"om choubey\"}") }, "tool_calls"));
        // 3. Target Search field explicitly by id=2 -> succeeds via edit_accessibility_value with titleEquals=Search.
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c3", "mac_type", "{\"app\":\"WhatsApp\",\"id\":2,\"text\":\"om choubey\"}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("Searched for om choubey in the Search bar.", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(new NovaAgentRequest { Goal = "open WhatsApp and search for om choubey", DeviceId = "Mac" }, null, CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.DoesNotContain(device.Log, c => c.Type == "computer.type");
        var edit = Assert.Single(device.Log, c => c.Type == "computer.edit_accessibility_value");
        Assert.Equal("Search", edit.Args["titleEquals"]);
        Assert.Equal("om choubey", edit.Args["text"]);
        // Verify turn 2 received the parsed snapshot including @(x,y) bounds and subrole.
        var openOutput = model.CapturedMessages[1].Single(m => m.ToolCallId == "c1").Content ?? string.Empty;
        Assert.Contains("AXSearchField", openOutput);
        Assert.Contains("@(160,87)", openOutput);
        // Verify blind type error mentioned explicit 'id'.
        var blindError = model.CapturedMessages[2].Single(m => m.ToolCallId == "c2").Content ?? string.Empty;
        Assert.Contains("Multiple text inputs exist", blindError);
    }

    private sealed class InMemoryRecipeStore : IRecipeStore
    {
        private readonly Dictionary<string, RecipeDefinition> _map = new(StringComparer.OrdinalIgnoreCase);
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(_map.Values.ToList());
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(_map.TryGetValue(id, out var r) ? r : null);
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default)
        {
            _map[recipe.Id] = recipe;
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(_map.Remove(id));
    }

    private sealed class InMemoryTraceStore : ITraceStore
    {
        private readonly List<RecipeTrace> _items = new();
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default)
        {
            _items.Add(trace);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(
                recipeId is null
                    ? _items.ToList()
                    : _items.Where(t => t.RecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    [Fact]
    public async Task GenericAgent_LearnsParameterizedWebDraftRecipeAndAutoPromotesAfterTwoStableRuns()
    {
        var recipes = new InMemoryRecipeStore();
        var traces = new InMemoryTraceStore();

        async Task RunOnce(string query)
        {
            var device = new FakeDevice();
            device.Intercept = (_, type, _) => type switch
            {
                "web.navigate" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"url\":\"https://docs.example.org/\",\"title\":\"Docs\"}" },
                "web.type" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"submitted\":true}" },
                "web.inspect" => new NovaCommandResult
                {
                    Success = true,
                    Message = JsonSerializer.Serialize(new
                    {
                        success = true,
                        url = $"https://docs.example.org/search?q={Uri.EscapeDataString(query)}",
                        title = $"Search - {query}",
                        mediaPlaying = false,
                        scrollY = 0,
                        maxScrollY = 400,
                        elements = new[]
                        {
                            new { id = 1, tag = "input", role = "searchbox", type = "search", text = "Search docs", value = "", href = "", ctx = "", focused = false, selected = false }
                        }
                    })
                },
                _ => null
            };

            var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
            var model = new ScriptedToolModel();
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "web_navigate", "{\"url\":\"https://docs.example.org\"}") }, "tool_calls"));
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "web_type", $"{{\"id\":1,\"text\":\"{query}\",\"submit\":true}}") }, "tool_calls"));
            model.Enqueue(new ToolChatReply($"Searched docs.example.org for {query}.", Array.Empty<ToolCall>(), "stop"));

            var agent = new GenericNovaAgent(model, tools, recipeStore: recipes, traceStore: traces);
            var res = await agent.RunAsync(new NovaAgentRequest { Goal = $"open docs.example.org and search for {query}", DeviceId = "Mac" }, null, CancellationToken.None);
            Assert.True(res.Success, res.Message);
        }

        await RunOnce("LINQ");
        var afterFirst = await recipes.ListAsync();
        var learned = Assert.Single(afterFirst);
        Assert.StartsWith("learned.web.docs_example_org.", learned.Id);
        Assert.True(learned.Draft); // Draft on first run
        Assert.Contains(learned.Params, p => p.Name == "query");

        await RunOnce("Task");
        var afterSecond = await recipes.GetAsync(learned.Id);
        Assert.NotNull(afterSecond);
        Assert.False(afterSecond!.Draft); // Auto-promoted after 2 stable verified runs!
    }

    [Fact]
    public async Task GenericAgent_ConfirmTruePreventsAskUserConfirmationLoop()
    {
        var device = new FakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedToolModel();

        // Even if the model tries calling ask_user(kind="confirm") when Confirm=true, the tool
        // must immediately grant confirmation instead of pausing in an infinite NeedsConfirmation loop.
        model.Enqueue((msgs, _) =>
        {
            Assert.Contains(msgs, m => (m.Content ?? string.Empty).Contains("GRANTED (confirm=true)"));
            return new ToolChatReply("", new[] { new ToolCall("c1", "ask_user", "{\"kind\":\"confirm\",\"question\":\"Do you confirm submitting?\"}") }, "tool_calls");
        });
        model.Enqueue(new ToolChatReply("Submitted successfully.", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(
            new NovaAgentRequest { Goal = "submit solution", DeviceId = "Mac", Confirm = true },
            session: null,
            CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.Equal(TerminationReason.Completed, res.Status);
        var toolMsg = model.CapturedMessages[1].Single(m => m.ToolCallId == "c1").Content ?? string.Empty;
        Assert.Contains("confirm=true", toolMsg);
    }

    [Fact]
    public async Task GenericAgent_WaitForUpdate_EnforcesTwoMinuteNoReplyTimeoutAndLeavesMessage()
    {
        var device = new FakeDevice();
        var axJson = JsonSerializer.Serialize(new[]
        {
            new { role = "AXTextField", subRole = "", title = "Message", description = "Type a message", value = "", actions = new[] { "AXPress" }, x = 350, y = 640, width = 600, height = 40 }
        });
        device.Intercept = (_, type, _) => type switch
        {
            "computer.inspect_accessibility" => new NovaCommandResult { Success = true, Message = axJson },
            "computer.activate_app" => new NovaCommandResult { Success = true, Message = "ok" },
            "computer.edit_accessibility_value" => new NovaCommandResult { Success = true, Message = "{\"applied\":true}" },
            "computer.press_key" => new NovaCommandResult { Success = true, Message = "ok" },
            _ => null
        };

        var totalSleptSeconds = 0.0;
        var tools = new GenericToolRegistry(device)
        {
            Delay = (span, _) =>
            {
                totalSleptSeconds += span.TotalSeconds;
                return Task.CompletedTask;
            }
        };

        var model = new ScriptedToolModel();
        // Send message, then wait 4 x 30s = 120s (2 minutes), then try waiting one more time -> MUST be blocked with WAIT_TIMEOUT.
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c0", "mac_inspect", "{\"app\":\"ChatApp\"}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "mac_type", "{\"app\":\"ChatApp\",\"id\":1,\"text\":\"Hey!\",\"press_enter\":true}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w1", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w2", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w3", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w4", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w5", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("No reply arrived within 2 minutes; left the message there.", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(new NovaAgentRequest { Goal = "message friend and wait for reply", DeviceId = "Mac", Confirm = true }, null, CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.Equal(120, Math.Round(totalSleptSeconds)); // Hard 2-minute ceiling (w5 slept 0s!)
        var w4Output = model.CapturedMessages[6].Single(m => m.ToolCallId == "w4").Content ?? string.Empty;
        Assert.Contains("WAIT_TIMEOUT", w4Output);
        var w5Output = model.CapturedMessages[7].Single(m => m.ToolCallId == "w5").Content ?? string.Empty;
        Assert.Contains("ERROR: WAIT_TIMEOUT", w5Output);
    }

    [Fact]
    public async Task GenericAgent_WaitForUpdate_ResetsIdleTimerAfterSendingReply()
    {
        var device = new FakeDevice();
        var axJson = JsonSerializer.Serialize(new[]
        {
            new { role = "AXTextField", subRole = "", title = "Message", description = "Type a message", value = "", actions = new[] { "AXPress" }, x = 350, y = 640, width = 600, height = 40 }
        });
        device.Intercept = (_, type, _) => type switch
        {
            "computer.inspect_accessibility" => new NovaCommandResult { Success = true, Message = axJson },
            "computer.activate_app" => new NovaCommandResult { Success = true, Message = "ok" },
            "computer.edit_accessibility_value" => new NovaCommandResult { Success = true, Message = "{\"applied\":true}" },
            "computer.press_key" => new NovaCommandResult { Success = true, Message = "ok" },
            _ => null
        };

        var slept = new List<double>();
        var tools = new GenericToolRegistry(device)
        {
            Delay = (span, _) =>
            {
                if (span.TotalSeconds >= 1) slept.Add(span.TotalSeconds);
                return Task.CompletedTask;
            }
        };

        var model = new ScriptedToolModel();
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c0", "mac_inspect", "{\"app\":\"ChatApp\"}") }, "tool_calls"));
        // Wait 30s + 30s = 60s idle, then send a reply (resets idle timer to 0!), then wait 30s -> idle is 30/60 (NOT timed out!).
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w1", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w2", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "mac_type", "{\"app\":\"ChatApp\",\"id\":1,\"text\":\"Nice!\",\"press_enter\":true}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w3", "wait_for_update", "{\"app\":\"ChatApp\",\"seconds\":30}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("Replied and checked once more.", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools) { MaxIdleWaitSeconds = 60, MaxTotalWaitSeconds = 120 };
        var res = await agent.RunAsync(new NovaAgentRequest { Goal = "chat actively", DeviceId = "Mac", Confirm = true }, null, CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.Equal(new[] { 30.0, 30.0, 30.0 }, slept);
        var w3Output = model.CapturedMessages[5].Single(m => m.ToolCallId == "w3").Content ?? string.Empty;
        Assert.Contains("idle=30/60s", w3Output);
        Assert.DoesNotContain("WAIT_TIMEOUT", w3Output);
    }

    [Fact]
    public async Task VoiceTranscriptionService_SendsGeminiInputAudioAndStripsWakePhrase()
    {
        var handler = new StubHttpHandler();
        handler.EnqueueJson("""
        {
          "choices": [
            {
              "finish_reason": "stop",
              "message": { "role": "assistant", "content": "\"Hey Nova, open YouTube and play Shararat song\"" }
            }
          ]
        }
        """);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:BaseUrl"] = "https://generativelanguage.googleapis.com/v1beta/openai",
                ["Model:ChatCompletionsPath"] = "/chat/completions",
                ["Model:Model"] = "gemini-3.5-flash",
                ["Model:ApiKey"] = "AIza_test"
            })
            .Build();

        var svc = new VoiceTranscriptionService(new HttpClient(handler), config);
        var fakeWav = new byte[64];
        Array.Fill(fakeWav, (byte)1);

        var res = await svc.TranscribeWavAsync(fakeWav, "wav");
        Assert.True(res.Success, res.Error);
        Assert.Equal("gemini", res.Engine);
        Assert.Equal("gemini-3.5-flash", res.Model);
        Assert.Equal("open YouTube and play Shararat song", res.Text);
        Assert.Equal("open YouTube", VoiceTranscriptionService.CleanTranscript("Nova, open YouTube"));
        Assert.Equal("set volume to 20", VoiceTranscriptionService.CleanTranscript("background words hi nova set volume to 20"));
        Assert.Single(handler.RequestBodies);
        Assert.Contains("\"input_audio\"", handler.RequestBodies[0]);
        Assert.Contains("\"format\":\"wav\"", handler.RequestBodies[0]);
        Assert.Contains("\"reasoning_effort\":\"minimal\"", handler.RequestBodies[0]);
    }

    [Fact]
    public async Task VoiceTranscriptionService_RejectsTooShortAudioWithoutCallingNetwork()
    {
        var handler = new StubHttpHandler();
        var config = new ConfigurationBuilder().Build();
        var svc = new VoiceTranscriptionService(new HttpClient(handler), config);

        var res = await svc.TranscribeWavAsync(new byte[10], "wav");
        Assert.False(res.Success);
        Assert.Empty(handler.RequestBodies);
    }

    [Fact]
    public async Task GenericAgent_RevokesSendingWithoutConfirmationAcrossMacTypeMacKeyMacClickAndWebComposer()
    {
        var device = new FakeDevice();
        var macAx = JsonSerializer.Serialize(new[]
        {
            new { role = "AXTextField", subRole = "", title = "", description = "\u200EType a message", value = "", focused = true, actions = new[] { "AXPress" }, x = 350, y = 640, width = 600, height = 40 },
            new { role = "AXImage", subRole = "", title = "", description = "\u200ESend", value = "", focused = false, actions = new[] { "AXPress" }, x = 960, y = 640, width = 32, height = 32 }
        });
        device.Intercept = (_, type, _) => type switch
        {
            "computer.inspect_accessibility" => new NovaCommandResult { Success = true, Message = macAx },
            "web.inspect" => new NovaCommandResult
            {
                Success = true,
                Message = JsonSerializer.Serialize(new
                {
                    success = true,
                    url = "https://chat.example.org/dm",
                    title = "Chat",
                    elements = new[]
                    {
                        new { id = 1, tag = "textarea", role = "textbox", type = "", text = "Write a message", value = "", href = "", ctx = "Direct message", focused = true, selected = false }
                    }
                })
            },
            _ => null
        };

        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };

        // 1) mac_type with press_enter=true into message field -> BLOCKED with NeedsConfirmation (never typed or sent!).
        var m1 = new ScriptedToolModel();
        m1.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "mac_inspect", "{\"app\":\"WhatsApp\"}") }, "tool_calls"));
        m1.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "mac_type", "{\"app\":\"WhatsApp\",\"id\":1,\"text\":\"Mumma\",\"press_enter\":true}") }, "tool_calls"));
        var r1 = await new GenericNovaAgent(m1, tools).RunAsync(new NovaAgentRequest { Goal = "open WhatsApp chat of Mumma", DeviceId = "Mac", Confirm = false }, null, CancellationToken.None);
        Assert.Equal(TerminationReason.NeedsConfirmation, r1.Status);
        Assert.DoesNotContain(device.Log, c => c.Type is "computer.type" or "computer.edit_accessibility_value" or "computer.press_key");

        // 2) mac_key("enter") when focused element is a message composer -> BLOCKED with NeedsConfirmation!
        var m2 = new ScriptedToolModel();
        m2.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "mac_inspect", "{\"app\":\"WhatsApp\"}") }, "tool_calls"));
        m2.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "mac_key", "{\"app\":\"WhatsApp\",\"key\":\"enter\"}") }, "tool_calls"));
        var r2 = await new GenericNovaAgent(m2, tools).RunAsync(new NovaAgentRequest { Goal = "press enter", DeviceId = "Mac", Confirm = false }, null, CancellationToken.None);
        Assert.Equal(TerminationReason.NeedsConfirmation, r2.Status);
        Assert.DoesNotContain(device.Log, c => c.Type == "computer.press_key");

        // 3) mac_click on Catalyst AXImage with LRM-prefixed "\u200ESend" -> BLOCKED with NeedsConfirmation!
        var m3 = new ScriptedToolModel();
        m3.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "mac_inspect", "{\"app\":\"WhatsApp\"}") }, "tool_calls"));
        m3.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "mac_click", "{\"app\":\"WhatsApp\",\"id\":2}") }, "tool_calls"));
        var r3 = await new GenericNovaAgent(m3, tools).RunAsync(new NovaAgentRequest { Goal = "send message", DeviceId = "Mac", Confirm = false }, null, CancellationToken.None);
        Assert.Equal(TerminationReason.NeedsConfirmation, r3.Status);
        Assert.DoesNotContain(device.Log, c => c.Type is "computer.find_and_press" or "computer.click");

        // 4) web_type(submit=true) into a web chat message box -> BLOCKED with NeedsConfirmation!
        var m4 = new ScriptedToolModel();
        m4.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "web_inspect", "{}") }, "tool_calls"));
        m4.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "web_type", "{\"id\":1,\"text\":\"Hello\",\"submit\":true}") }, "tool_calls"));
        var r4 = await new GenericNovaAgent(m4, tools).RunAsync(new NovaAgentRequest { Goal = "send hello", DeviceId = "Mac", Confirm = false }, null, CancellationToken.None);
        Assert.Equal(TerminationReason.NeedsConfirmation, r4.Status);
        Assert.DoesNotContain(device.Log, c => c.Type == "web.type");
    }

    [Fact]
    public void SessionResolver_HandlesPunctuatedSpokenVoiceYesAndNo()
    {
        var sYes = new SessionState
        {
            SessionId = "v1",
            Pending = new PendingPrompt { Status = "NeedsConfirmation", OriginalGoal = "send hello to Alex" }
        };
        var reqYes = new NovaAgentRequest { Goal = "Yes, send it!", Confirm = false };
        var resYes = SessionResolver.ApplyFollowUp(sYes, reqYes);
        Assert.False(resYes.Cancelled);
        Assert.True(reqYes.Confirm);
        Assert.Equal("send hello to Alex", reqYes.Goal);

        var sNo = new SessionState
        {
            SessionId = "v2",
            Pending = new PendingPrompt { Status = "NeedsConfirmation", OriginalGoal = "send hello to Alex" }
        };
        var reqNo = new NovaAgentRequest { Goal = "No, cancel.", Confirm = false };
        var resNo = SessionResolver.ApplyFollowUp(sNo, reqNo);
        Assert.True(resNo.Cancelled);
        Assert.False(reqNo.Confirm);
    }

    [Fact]
    public async Task ContactBook_DeterministicCodeFilterResolvesFuzzyAmbiguousAndGoogleCsv()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"nova-contacts-test-{Guid.NewGuid():N}.json");
        try
        {
            var book = new FileContactBook(tmpFile);
            const string googleCsv =
                "First Name,Last Name,Nickname,Phone 1 - Value,E-mail 1 - Value\n" +
                "Mumma,,,+91 96069 03591,\n" +
                "Om,Choubey,,+91 98765 43210,om@example.com\n" +
                "Jay,Sharma,,+91 91111 11111,\n" +
                "Jay,Patel,,+91 92222 22222,\n";

            var (ok, count, _) = await book.ImportGoogleCsvAsync(googleCsv);
            Assert.True(ok);
            Assert.Equal(4, count);

            // Fuzzy match ("mamma" -> "Mumma") runs purely in C# code.
            var mumma = await book.ResolveAsync("mamma");
            Assert.Equal(ContactResolutionKind.Exact, mumma.Kind);
            Assert.Equal("Mumma", mumma.Matched!.Name);

            // Exact multi-word match
            var om = await book.ResolveAsync("om choubey");
            Assert.Equal(ContactResolutionKind.Exact, om.Kind);
            Assert.Equal("Om Choubey", om.Matched!.Name);

            // Ambiguous match ("jay" -> both Jay Sharma and Jay Patel)
            var jay = await book.ResolveAsync("jay");
            Assert.Equal(ContactResolutionKind.Ambiguous, jay.Kind);
            Assert.Equal(2, jay.Candidates.Count);
        }
        finally
        {
            try { File.Delete(tmpFile); } catch { }
        }
    }

    [Fact]
    public async Task GenericAgent_WrongChatGuardBlocksRandomOpenChat_AndDraftThenConfirmWritesWithoutSending()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"nova-contacts-guard-{Guid.NewGuid():N}.json");
        try
        {
            var book = new FileContactBook(tmpFile);
            await book.SaveContactsAsync(new[]
            {
                new ContactRecord { Name = "Om Choubey", Phones = new() { "+91 98765 43210" } },
                new ContactRecord { Name = "Mumma", Phones = new() { "+91 96069 03591" } }
            }, "test");

            var device = new FakeDevice();
            var axJson = JsonSerializer.Serialize(new[]
            {
                new { role = "AXTextField", subRole = "AXSearchField", title = "Search", description = "Search chats", value = "", focused = false, selected = false, actions = new[] { "AXPress" }, x = 40, y = 80, width = 220, height = 32 },
                new { role = "AXStaticText", subRole = "", title = "Om Choubey", description = "Om Choubey", value = "", focused = false, selected = false, actions = new[] { "AXPress" }, x = 40, y = 260, width = 220, height = 40 },
                new { role = "AXTextField", subRole = "", title = "Message", description = "Type a message", value = "", focused = true, selected = false, actions = new[] { "AXPress" }, x = 400, y = 650, width = 500, height = 38 }
            });
            device.Intercept = (_, type, _) => type switch
            {
                "computer.inspect_accessibility" => new NovaCommandResult { Success = true, Message = axJson },
                "computer.activate_app" => new NovaCommandResult { Success = true, Message = "ok" },
                "computer.find_and_press" => new NovaCommandResult { Success = true, Message = "pressed" },
                "computer.edit_accessibility_value" => new NovaCommandResult { Success = true, Message = "{\"applied\":true}" },
                "computer.type" => new NovaCommandResult { Success = true, Message = "typed" },
                "computer.press_key" => new NovaCommandResult { Success = true, Message = "enter" },
                _ => null
            };

            var tools = new GenericToolRegistry(device, contacts: book) { Delay = (_, _) => Task.CompletedTask };

            // 1) Resolve "om choubey", then hallucinate typing directly into Message box [3] WITHOUT opening Om Choubey -> HARD BLOCKED!
            var model = new ScriptedToolModel();
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall("r1", "resolve_contact", "{\"query\":\"om choubey\"}") }, "tool_calls"));
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall("i1", "mac_inspect", "{\"app\":\"WhatsApp\"}") }, "tool_calls"));
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall("t1", "mac_type", "{\"app\":\"WhatsApp\",\"id\":3,\"text\":\"Hey bhai\",\"press_enter\":true}") }, "tool_calls"));
            // 2) After being blocked, click [2] "Om Choubey" first, then try typing with press_enter=true -> writes draft WITHOUT Enter and asks to send!
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall("k1", "mac_click", "{\"app\":\"WhatsApp\",\"id\":2}") }, "tool_calls"));
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall("t2", "mac_type", "{\"app\":\"WhatsApp\",\"id\":3,\"text\":\"Hey bhai\",\"press_enter\":true}") }, "tool_calls"));

            var agent = new GenericNovaAgent(model, tools);
            var res = await agent.RunAsync(
                new NovaAgentRequest { Goal = "message om choubey hey bhai on WhatsApp", DeviceId = "Mac", Confirm = false },
                session: null,
                CancellationToken.None);

            // Turn 3 (hallucinated typing into unopened chat) was BLOCKED in code.
            var blockedMsg = model.CapturedMessages[3].Single(m => m.ToolCallId == "t1").Content ?? string.Empty;
            Assert.Contains("BLOCKED: You have NOT opened/clicked the chat for 'Om Choubey'", blockedMsg);

            // Turn 5 (after clicking Om Choubey) drafted the text WITHOUT pressing Enter and paused with natural spoken prompt!
            Assert.Equal(TerminationReason.NeedsConfirmation, res.Status);
            Assert.Contains("I have written the message for Om Choubey: \"Hey bhai\". Do you want me to send it?", res.Message);
            Assert.DoesNotContain(device.Log, c => c.Type == "computer.press_key");
            Assert.Contains(device.Log, c => c.Type == "computer.edit_accessibility_value" && c.Args["text"] == "Hey bhai");
        }
        finally
        {
            try { File.Delete(tmpFile); } catch { }
        }
    }

    private sealed class RecordingConfirmationNotifier : IConfirmationNotifier
    {
        public List<ConfirmationNotification> Notifications { get; } = new();
        public Task NotifyAsync(ConfirmationNotification notification, CancellationToken ct = default)
        {
            Notifications.Add(notification);
            return Task.CompletedTask;
        }
    }

    private sealed class NoopChatModel : IChatModelProvider
    {
        public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("{}");
    }

    [Fact]
    public async Task AgentRequestHandler_RespectsVoiceVsTextConfirmModeAndNotifiesHook()
    {
        var device = new FakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedToolModel();
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("a1", "ask_user", "{\"kind\":\"confirm\",\"question\":\"I have written the message for Mumma: Hello. Do you want me to send it?\"}") }, "tool_calls"));
        var genericAgent = new GenericNovaAgent(model, tools);

        var notifier = new RecordingConfirmationNotifier();
        var recipes = new InMemoryRecipeStore();
        var traces = new InMemoryTraceStore();
        var capService = new CapabilityService(
            recipes,
            new CapabilityRouter(new NoopChatModel()),
            new RecipeRunner(new MechanismRegistry(Array.Empty<IMechanism>()), new DefaultRecipeCheckEvaluator(new SystemProcessRunner()), (_, _) => Task.FromResult<RecipeDefinition?>(null)),
            traces);

        var runDir = Path.Combine(Path.GetTempPath(), $"nova-runs-mode-{Guid.NewGuid():N}");
        var sessDir = Path.Combine(Path.GetTempPath(), $"nova-sess-mode-{Guid.NewGuid():N}");
        try
        {
            var handler = new AgentRequestHandler(
                capService,
                compound: null,
                agent: (_, _) => throw new InvalidOperationException(),
                runs: new FileRunStore(runDir),
                onlineDevices: () => new[] { "Mac" },
                sessions: new FileSessionStore(sessDir),
                genericAgent: genericAgent,
                confirmationNotifier: notifier);

            var reply = await handler.HandleAsync(new NovaAgentRequest
            {
                Goal = "message Mumma hello",
                DeviceId = "Mac",
                InputChannel = "voice"
            }, CancellationToken.None);

            Assert.Equal("voice", reply.Body["confirmMode"]);
            Assert.Equal("NeedsConfirmation", reply.Record.Status);
            var n = Assert.Single(notifier.Notifications);
            Assert.Equal("voice", n.ConfirmMode);
            Assert.Contains("Mumma", n.Prompt);
        }
        finally
        {
            try { Directory.Delete(runDir, true); } catch { }
            try { Directory.Delete(sessDir, true); } catch { }
        }
    }

    private sealed class SequencedVisionModel : IChatModelProvider
    {
        private readonly Queue<string> _replies = new();
        public int CallCount { get; private set; }
        public void Enqueue(string json) => _replies.Enqueue(json);
        public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            Assert.False(string.IsNullOrWhiteSpace(imagePath));
            Assert.True(File.Exists(imagePath), "Ephemeral guide frame must exist while vision model reads it.");
            return Task.FromResult(_replies.Dequeue());
        }
    }

    [Fact]
    public async Task GuideCoachService_SkipsVisionOnUnchangedScreen_AdvancesOnChange_AndDeletesEphemeralFrames()
    {
        var createdFiles = new List<string>();
        var currentThumb = new byte[36 * 24 * 3];
        Array.Fill(currentThumb, (byte)20);
        var currentApp = "Finder";

        var device = new FakeDevice();
        device.Intercept = (_, type, _) =>
        {
            if (type != "mac.capture_guide_frame") return null;
            var tmpImg = Path.Combine(Path.GetTempPath(), $"nova-guide-test-{Guid.NewGuid():N}.jpg");
            File.WriteAllBytes(tmpImg, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            createdFiles.Add(tmpImg);
            return new NovaCommandResult
            {
                Success = true,
                Message = JsonSerializer.Serialize(new
                {
                    success = true,
                    path = tmpImg,
                    app = currentApp,
                    thumbBase64 = Convert.ToBase64String(currentThumb)
                })
            };
        };

        var vision = new SequencedVisionModel();
        vision.Enqueue("{\"done\":false,\"unchanged\":false,\"instruction\":\"Click the green WhatsApp icon in the Dock at the bottom.\"}");
        vision.Enqueue("{\"done\":false,\"unchanged\":false,\"instruction\":\"Great! Now click the Search bar on the top-left of WhatsApp and type the contact name.\"}");
        vision.Enqueue("{\"done\":true,\"unchanged\":false,\"instruction\":\"All done — you opened the chat and sent the message!\"}");

        var guide = new GuideCoachService(device, vision);

        // Step 1 (initial): calls vision model and gives spatial step 1.
        var s1 = await guide.NextStepAsync(new GuideStepRequest("g1", "guide me to open WhatsApp and message someone"), "Mac");
        Assert.True(s1.Success);
        Assert.Equal("step", s1.Status);
        Assert.Equal(1, s1.StepNumber);
        Assert.Contains("Dock", s1.Instruction);
        Assert.Equal(1, vision.CallCount);

        // Poll while screen hasn't changed -> ZERO extra vision calls (0 tokens!) and status="waiting".
        var wait = await guide.NextStepAsync(new GuideStepRequest("g1", null, Force: false), "Mac");
        Assert.True(wait.Success);
        Assert.Equal("waiting", wait.Status);
        Assert.False(wait.Changed);
        Assert.Equal(1, vision.CallCount);

        // User opens WhatsApp (app + pixels change) -> automatically advances to Step 2!
        currentApp = "WhatsApp";
        Array.Fill(currentThumb, (byte)180);
        var s2 = await guide.NextStepAsync(new GuideStepRequest("g1", null, Force: false), "Mac");
        Assert.True(s2.Success);
        Assert.Equal("step", s2.Status);
        Assert.Equal(2, s2.StepNumber);
        Assert.Contains("Search bar", s2.Instruction);
        Assert.Equal(2, vision.CallCount);

        // User finishes -> done=true!
        Array.Fill(currentThumb, (byte)240);
        var s3 = await guide.NextStepAsync(new GuideStepRequest("g1", null, Force: false), "Mac");
        Assert.True(s3.Success);
        Assert.True(s3.Done);
        Assert.Equal("done", s3.Status);

        // Privacy invariant: EVERY ephemeral JPEG screenshot was immediately deleted!
        Assert.Equal(4, createdFiles.Count);
        Assert.All(createdFiles, f => Assert.False(File.Exists(f), $"Ephemeral guide image '{f}' should have been deleted."));
        // Zero clicking/typing commands were ever sent in read-only Guide mode!
        Assert.All(device.Log, c => Assert.Equal("mac.capture_guide_frame", c.Type));
        Assert.True(GuideCoachService.IsGuideRequest("guide me how to open whatsapp and message someone"));
    }
}
