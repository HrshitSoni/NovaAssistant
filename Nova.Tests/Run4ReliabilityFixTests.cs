using System.Text.Json;
using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class Run4ReliabilityFixTests
{
    private sealed class SequenceModel : IChatModelProvider
    {
        private readonly Queue<string> _replies;
        public int Calls { get; private set; }
        public SequenceModel(params string[] replies) => _replies = new Queue<string>(replies);
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(_replies.Count > 0 ? _replies.Dequeue() : "{\"recipe\":null}");
        }
    }

    private sealed class MemoryRecipeStore : IRecipeStore
    {
        public List<RecipeDefinition> Recipes { get; } = new();
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Recipes);
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Recipes.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default)
        {
            Recipes.RemoveAll(r => r.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase));
            Recipes.Add(recipe);
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Recipes.RemoveAll(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    private sealed class MemoryTraceStore : ITraceStore
    {
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Array.Empty<RecipeTrace>());
    }

    private sealed class MemoryRunStore : IRunStore
    {
        public Task SaveAsync(RunRecord run, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Array.Empty<RunRecord>());
        public Task<RunRecord?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<RunRecord?>(null);
    }

    private sealed class InMemoryStore : IMemoryStore
    {
        public List<MemoryEntry> Entries { get; } = new();
        public Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>(Entries.ToList());
        public Task SetAsync(string key, string value, string category = "fact", CancellationToken ct = default)
        {
            Entries.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            Entries.Add(new MemoryEntry { Key = key, Value = value, Category = category });
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Entries.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    private sealed class DummyProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, "", "", false));
    }

    [Fact]
    public void RequestSplitter_DoesNotSplitInAppSearchEvenWithCapabilityKeyword()
    {
        // "Wi-Fi" is a system keyword, but "search for Wi-Fi" after "open System Settings" is an in-app search.
        Assert.Equal(
            new[] { "open System Settings and search for Wi-Fi" },
            RequestSplitter.Split("open System Settings and search for Wi-Fi").ToArray());

        // Independent actions still split cleanly.
        Assert.Equal(
            new[] { "open System Settings", "turn on bluetooth" },
            RequestSplitter.Split("open System Settings and turn on bluetooth").ToArray());

        // Explicit web search still splits when requested explicitly.
        Assert.Equal(
            new[] { "open Notes", "search the web for sourdough" },
            RequestSplitter.Split("open Notes and search the web for sourdough").ToArray());
    }

    [Fact]
    public async Task CompoundPlanner_RejectsWebSearchAfterAppOpen_UnlessExplicitWebSearch()
    {
        var store = new MemoryRecipeStore();
        store.Recipes.Add(new RecipeDefinition
        {
            Id = "app.open",
            Title = "Open an app",
            Params = new List<RecipeParam> { new() { Name = "app", Required = true } }
        });
        store.Recipes.Add(new RecipeDefinition
        {
            Id = "web.search",
            Title = "Search the web",
            Params = new List<RecipeParam> { new() { Name = "query", Required = true } }
        });

        var model = new SequenceModel(
            "{\"recipe\":\"app.open\",\"arguments\":{\"app\":\"System Settings\"}}",
            "{\"recipe\":\"web.search\",\"arguments\":{\"query\":\"Wi-Fi\"}}");
        var router = new CapabilityRouter(model);
        var runner = new RecipeRunner(new MechanismRegistry(Array.Empty<IMechanism>()), new DefaultRecipeCheckEvaluator(new DummyProcessRunner()));
        var service = new CapabilityService(store, router, runner, new MemoryTraceStore());
        var planner = new CompoundPlanner(service);

        // Even when RequestSplitter splits a follow-up verb ("look up"), CompoundPlanner must not
        // substitute web.search for an in-app search after app.open.
        var outcome = await planner.TryAsync(new NovaAgentRequest
        {
            Goal = "open System Settings and look up Wi-Fi",
            DeviceId = "Mac"
        }, CancellationToken.None);

        Assert.False(outcome.Handled);
        Assert.Contains("not an explicit web search", outcome.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WebBack_RecipeLoads_AndVerifiesDeviceResponse()
    {
        var recipePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Nova.Server", "Knowledge", "Recipes", "web.back.json"));
        Assert.True(File.Exists(recipePath), $"Missing {recipePath}");

        var recipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(recipePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(recipe);
        Assert.Equal("web.back", recipe!.Id);

        var okDevice = new FakeDevice();
        okDevice.Intercept = (_, type, _) => type == "web.back"
            ? new NovaCommandResult { Success = true, Message = "{\"success\":true,\"direction\":\"back\",\"url\":\"https://example.org/\"}" }
            : null;
        var okRunner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new DeviceMechanism(okDevice) }),
            new DefaultRecipeCheckEvaluator(new DummyProcessRunner(), okDevice));

        var okRes = await okRunner.RunAsync(recipe, new Dictionary<string, string> { ["deviceId"] = "Mac" }, CancellationToken.None);
        Assert.True(okRes.Ok, okRes.Error);
        Assert.NotEmpty(recipe.Post);

        var failDevice = new FakeDevice();
        failDevice.Intercept = (_, type, _) => type == "web.back"
            ? new NovaCommandResult { Success = false, Message = "{\"success\":false,\"error\":\"Cannot go back: no previous page in tab history.\"}" }
            : null;
        var failRunner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new DeviceMechanism(failDevice) }),
            new DefaultRecipeCheckEvaluator(new DummyProcessRunner(), failDevice));

        var failRes = await failRunner.RunAsync(recipe, new Dictionary<string, string> { ["deviceId"] = "Mac" }, CancellationToken.None);
        Assert.False(failRes.Ok);
        Assert.Contains("Cannot go back", failRes.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BrowserSubgoal_DoesNotSwitchToUnrequestedNativeApp()
    {
        var h = new Harness("Brave Browser", "News");
        h.Device.Add("Brave Browser", Window("Feed - Brave Browser"));
        h.Device.Add("News", Window("News"));

        var clicked = false;
        h.Device.Intercept = (_, type, _) =>
        {
            if (type == "web.status")
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"tabs\":[]}" };
            if (type == "web.navigate")
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"navigated\":\"https://news.example.org/\",\"newTab\":true}" };
            if (type == "web.inspect")
            {
                var json = clicked
                    ? "{\"success\":true,\"url\":\"https://news.example.org/item?id=1\",\"title\":\"Comments - Example News\",\"mediaPlaying\":false,\"elements\":[{\"id\":1,\"tag\":\"a\",\"role\":\"link\",\"text\":\"Back\",\"href\":\"/\"}]}"
                    : "{\"success\":true,\"url\":\"https://news.example.org/\",\"title\":\"Example News\",\"mediaPlaying\":false,\"elements\":[{\"id\":3,\"tag\":\"a\",\"role\":\"link\",\"text\":\"42 comments\",\"href\":\"/item?id=1\"}]}";
                return new NovaCommandResult { Success = true, Message = json };
            }
            if (type == "web.click")
            {
                clicked = true;
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"42 comments\"}" };
            }
            return null;
        };

        var plan = JsonSerializer.Serialize(new
        {
            application = "Brave Browser",
            goal = "open news.example.org and open the comments for the top story",
            action = "open_comments",
            steps = new object[]
            {
                new { goal = "open news.example.org", action = "open_website", application = "Brave Browser" },
                // Model mistakenly labels subgoal 2 with the native "News" app even though the goal doesn't name it.
                new { goal = "open the comments for the top story", action = "click_comments", application = "News" }
            }
        });
        h.Ai.IntentResponses.Enqueue(plan);
        h.Ai.SayRaw(
            "{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":2},\"reason\":\"open comments\"}",
            "{\"type\":\"agent.subtask_done\",\"arguments\":{\"evidence\":[0]},\"message\":\"opened comments\"}");

        var result = await h.RunAsync("open news.example.org and open the comments for the top story");

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain(h.Device.Log, c => c.Type == "computer.activate_app" && c.Args.GetValueOrDefault("app") == "News");
        Assert.Contains(h.Device.Log, c => c.Type == "web.click");
    }

    [Fact]
    public async Task MemoryRecall_AnswersSavedFactsDirectly_AndIgnoresUnknownQuestions()
    {
        var memory = new InMemoryStore();
        await memory.SetAsync("favorite color", "blue");

        var model = new SequenceModel("{\"recipe\":null}");
        var store = new MemoryRecipeStore();
        var service = new CapabilityService(
            store,
            new CapabilityRouter(model),
            new RecipeRunner(new MechanismRegistry(Array.Empty<IMechanism>()), new DefaultRecipeCheckEvaluator(new DummyProcessRunner())),
            new MemoryTraceStore());

        var agentCalled = false;
        var handler = new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (_, _) =>
            {
                agentCalled = true;
                return Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "agent" });
            },
            new MemoryRunStore(),
            () => new[] { "Mac" },
            memory: memory);

        var reply = await handler.HandleAsync(new NovaAgentRequest { Goal = "what is my favorite color" }, CancellationToken.None);
        Assert.Equal(200, reply.StatusCode);
        Assert.Equal("memory", reply.Record.Path);
        Assert.True(reply.Record.Verified);
        Assert.Equal("Your favorite color is blue.", reply.Record.Message);
        Assert.Equal(0, model.Calls);
        Assert.False(agentCalled);

        var listReply = await handler.HandleAsync(new NovaAgentRequest { Goal = "what do you remember?" }, CancellationToken.None);
        Assert.Equal("memory", listReply.Record.Path);
        Assert.Contains("favorite color: blue", listReply.Record.Message);

        // Unrelated question whose key is NOT saved must not be falsely intercepted.
        Assert.False(MemoryHelpers.TryMatchRecall("what is my ip address", await memory.ListAsync(), out _, out _));
    }

    [Fact]
    public async Task PageLoaded_ReportsErrorPageAndStillLoadingClearly_AndMatchesSpacedBrandTitle()
    {
        // Multi-word title ("Stack Overflow") matches single-token domain ("stackoverflow.com").
        var snap = new NavigationSnapshot("Newest Questions - Stack Overflow", "", "https://stackoverflow.com");
        Assert.True(NavigationEvidence.TryProve(null, snap, "https://stackoverflow.com", out var proof));
        Assert.Contains("Stack Overflow", proof);

        // Browser error page fails immediately with the real error title instead of blaming typing.
        var errDevice = new FakeDevice();
        var webStatusCalls = 0;
        errDevice.Intercept = (_, type, _) =>
        {
            if (type != "web.status") return null;
            webStatusCalls++;
            return new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"activeTab\":{\"id\":1,\"title\":\"example.com - This site can't be reached\",\"url\":\"chrome-error://chromewebdata/\",\"status\":\"complete\"}}"
            };
        };
        var errEval = new DefaultRecipeCheckEvaluator(new DummyProcessRunner(), errDevice) { Delay = (_, _) => Task.CompletedTask };
        var bindings = new RecipeBindings(new Dictionary<string, string> { ["deviceId"] = "Mac" });
        var check = new RecipeCheck { Check = "page_loaded", Args = new Dictionary<string, string> { ["url"] = "https://example.com" } };

        var errResult = await errEval.EvaluateAsync(check, bindings, CancellationToken.None);
        Assert.False(errResult.Ok);
        Assert.Equal(1, webStatusCalls);
        Assert.Contains("page load error", errResult.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Tab stuck in "loading" reports loading/network timeout instead of "typing is not proof".
        var loadingDevice = new FakeDevice();
        loadingDevice.Intercept = (_, type, _) => type == "web.status"
            ? new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"activeTab\":{\"id\":1,\"title\":\"Untitled\",\"url\":\"https://example.com/\",\"status\":\"loading\"}}"
            }
            : null;
        var loadingEval = new DefaultRecipeCheckEvaluator(new DummyProcessRunner(), loadingDevice) { Delay = (_, _) => Task.CompletedTask };
        var loadingResult = await loadingEval.EvaluateAsync(check, bindings, CancellationToken.None);
        Assert.False(loadingResult.Ok);
        Assert.Contains("still loading", loadingResult.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NotesCreateRecipe_AllowsBodyWithoutExplicitTitle()
    {
        var recipePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Nova.Server", "Knowledge", "Recipes", "notes.create.json"));
        var recipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(recipePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(recipe);

        var decision = CapabilityRouter.Parse(
            "open Notes and create a note saying December 13 variety test",
            "{\"recipe\":\"notes.create\",\"arguments\":{\"body\":\"December 13 variety test\"}}",
            new[] { recipe! });

        Assert.True(decision.Ready, $"Expected ready without title, missing: {string.Join(", ", decision.Missing)}");
        Assert.Equal("December 13 variety test", decision.Arguments["body"]);
    }
}
