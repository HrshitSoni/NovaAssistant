using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.Execution.Context;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Nova.Tests.Support;
using Xunit;

namespace Nova.Tests;

public class RecentContextWindowTests
{
    private sealed class CapturingToolModel : IToolChatModelProvider
    {
        private readonly Queue<ToolChatReply> _replies = new();
        public List<List<ChatTurn>> CapturedMessages { get; } = new();

        public void Enqueue(ToolChatReply reply) => _replies.Enqueue(reply);

        public Task<ToolChatReply> ChatWithToolsAsync(
            IReadOnlyList<ChatTurn> messages,
            IReadOnlyList<ToolSpec> tools,
            CancellationToken cancellationToken = default)
        {
            CapturedMessages.Add(messages.Select(m => new ChatTurn
            {
                Role = m.Role,
                Content = m.Content,
                ToolCalls = m.ToolCalls,
                ToolCallId = m.ToolCallId,
                Name = m.Name
            }).ToList());

            return Task.FromResult(_replies.Count > 0
                ? _replies.Dequeue()
                : new ToolChatReply("Done.", Array.Empty<ToolCall>(), "stop"));
        }
    }

    private sealed class StubDevice : IDeviceCommandGateway
    {
        public void EnsureOnline(string deviceId) { }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string commandType,
            Dictionary<string, string>? arguments,
            CancellationToken cancellationToken = default)
        {
            if (commandType == "web.navigate")
            {
                return Task.FromResult(new NovaCommandResult
                {
                    Success = true,
                    Message = """{"success":true,"url":"https://www.youtube.com/watch?v=abc123","title":"GothamChess Latest - YouTube","mediaPlaying":true,"elements":[]}"""
                });
            }

            if (commandType == "web.inspect")
            {
                return Task.FromResult(new NovaCommandResult
                {
                    Success = true,
                    Message = """{"success":true,"url":"https://www.youtube.com/watch?v=abc123","title":"GothamChess Latest - YouTube","mediaPlaying":true,"elements":[]}"""
                });
            }

            return Task.FromResult(new NovaCommandResult { Success = true, Message = "ok" });
        }
    }

    private sealed class InMemoryRunStore : IRunStore
    {
        public List<RunRecord> Saved { get; } = new();
        public Task SaveAsync(RunRecord record, CancellationToken cancellationToken = default)
        {
            Saved.Add(record);
            return Task.CompletedTask;
        }
        public Task<RunRecord?> GetAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Saved.FirstOrDefault(r => r.Id == id));
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Saved.TakeLast(limit).ToList());
    }

    private sealed class InMemorySessionStore : ISessionStore
    {
        private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.OrdinalIgnoreCase);
        public Task<SessionState?> GetAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_sessions.TryGetValue(sessionId, out var s) ? s : null);
        public Task SaveAsync(SessionState session, CancellationToken cancellationToken = default)
        {
            _sessions[session.SessionId] = session;
            return Task.CompletedTask;
        }
    }

    private sealed class NoopChatModel : IChatModelProvider
    {
        public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("{}");
    }

    private sealed class InMemoryTraceStore : ITraceStore
    {
        public Task RecordAsync(RecipeTrace trace, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Array.Empty<RecipeTrace>());
    }

    private sealed class InMemoryRecipeStore : IRecipeStore
    {
        private readonly List<RecipeDefinition> _recipes;
        public InMemoryRecipeStore(params RecipeDefinition[] recipes) => _recipes = recipes.ToList();
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(_recipes);
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(_recipes.FirstOrDefault(r => r.Id == id));
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default)
        {
            _recipes.RemoveAll(r => r.Id == recipe.Id);
            _recipes.Add(recipe);
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(_recipes.RemoveAll(r => r.Id == id) > 0);
    }

    [Fact]
    public async Task FileRecentContextStore_Enforces5MinuteWindowAndPersistsAcrossReload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nova-ctx-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var clock = new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
            var store = new FileRecentContextStore(dir) { UtcNow = () => clock };

            await store.RecordAsync(new RecentContextEntry
            {
                AtUtc = clock,
                RunId = "run-1",
                Goal = "open youtube",
                Status = "Completed",
                Success = true,
                Reply = "Opened YouTube.",
                ActiveUrl = "https://www.youtube.com"
            });

            clock = clock.AddMinutes(3);
            await store.RecordAsync(new RecentContextEntry
            {
                AtUtc = clock,
                RunId = "run-2",
                Goal = "set volume to 30",
                Status = "Completed",
                Success = true,
                Reply = "Volume set to 30%."
            });

            // At T+4m59s both entries are still inside the 5-minute rolling window.
            clock = new DateTime(2026, 12, 29, 10, 4, 59, DateTimeKind.Utc);
            var reloadedBeforeExpiry = new FileRecentContextStore(dir) { UtcNow = () => clock };
            var before = await reloadedBeforeExpiry.GetRecentAsync();
            Assert.Equal(2, before.Count);
            Assert.Equal("run-1", before[0].RunId);
            Assert.Equal("run-2", before[1].RunId);

            // At T+5m01s, run-1 has expired (>5 min old) while run-2 (2m01s old) remains.
            clock = new DateTime(2026, 12, 29, 10, 5, 1, DateTimeKind.Utc);
            var after = await reloadedBeforeExpiry.GetRecentAsync();
            Assert.Single(after);
            Assert.Equal("run-2", after[0].RunId);

            // Verify expired data was pruned from disk too.
            var reloadedAfterPrune = new FileRecentContextStore(dir) { UtcNow = () => clock };
            var persisted = await reloadedAfterPrune.GetRecentAsync();
            Assert.Single(persisted);
            Assert.Equal("set volume to 30", persisted[0].Goal);

            // Clear removes all entries cleanly.
            await reloadedAfterPrune.ClearAsync();
            Assert.Empty(await reloadedAfterPrune.GetRecentAsync());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task FileRecentContextStore_CapsAtLast10CommandsWithinWindow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nova-ctx-cap-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var t0 = new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
            var now = t0;
            var store = new FileRecentContextStore(dir) { UtcNow = () => now };

            for (var i = 1; i <= 12; i++)
            {
                now = t0.AddSeconds(i * 10);
                await store.RecordAsync(new RecentContextEntry
                {
                    AtUtc = now,
                    RunId = $"r-{i}",
                    Goal = $"command {i}",
                    Status = "Completed",
                    Success = true,
                    Reply = $"done {i}"
                });
            }

            var recent = await store.GetRecentAsync();
            Assert.Equal(10, recent.Count);
            Assert.Equal("command 3", recent[0].Goal);
            Assert.Equal("command 12", recent[^1].Goal);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task GenericNovaAgent_FollowsUpAcrossDifferentSessionsUsing5MinuteContextWindow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nova-ctx-agent-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var clock = new DateTime(2026, 12, 29, 11, 0, 0, DateTimeKind.Utc);
            var recentContext = new FileRecentContextStore(dir) { UtcNow = () => clock };

            // Seed one stale command (7 minutes ago -> must be excluded) and one recent command (30s ago -> included).
            await recentContext.RecordAsync(new RecentContextEntry
            {
                AtUtc = clock.AddMinutes(-7),
                RunId = "stale-run",
                SessionId = "old-session",
                Goal = "open stale site",
                Status = "Completed",
                Success = true,
                Reply = "Opened stale site."
            });
            await recentContext.RecordAsync(new RecentContextEntry
            {
                AtUtc = clock.AddSeconds(-30),
                RunId = "voice-run-1",
                SessionId = "voice-session-A",
                Channel = "voice",
                Goal = "open WhatsApp and draft hello to Om Choubey",
                Status = "NeedsConfirmation",
                Success = false,
                Reply = "I have written the message for Om Choubey: 'hello'. Do you want me to send it?",
                ActiveApp = "WhatsApp",
                ActiveContact = "Om Choubey"
            });

            var model = new CapturingToolModel();
            model.Enqueue(new ToolChatReply("Updated draft for Om Choubey.", Array.Empty<ToolCall>(), "stop"));

            var tools = new GenericToolRegistry(new StubDevice());
            var agent = new GenericNovaAgent(model, tools, recentContext: recentContext)
            {
                UtcNow = () => clock
            };

            // Brand new session (e.g. CLI follow-up 30 seconds after voice command) with NO session.Turns!
            var cliSession = new SessionState { SessionId = "cli-session-B" };
            var res = await agent.RunAsync(
                new NovaAgentRequest { Goal = "actually tell him I will be 10 minutes late", DeviceId = "mac", SessionId = "cli-session-B" },
                cliSession,
                CancellationToken.None);

            Assert.True(res.Success);
            var sent = Assert.Single(model.CapturedMessages);
            Assert.Contains("Recent command context window (last 5 minutes, up to 10 commands)", sent[0].Content);

            // Stale command (>5 min) must NOT be in the prompt.
            Assert.DoesNotContain(sent, m => (m.Content ?? string.Empty).Contains("open stale site"));

            // Recent cross-session voice command + structured app/contact context MUST be present.
            Assert.Contains(sent, m => m.Role == "user" && m.Content == "open WhatsApp and draft hello to Om Choubey");
            Assert.Contains(sent, m => m.Role == "assistant"
                && (m.Content ?? string.Empty).Contains("app=WhatsApp")
                && (m.Content ?? string.Empty).Contains("contact=Om Choubey")
                && (m.Content ?? string.Empty).Contains("30s ago"));

            // Also verify deduplication if the exact same RunId is also inside session.Turns.
            cliSession.Turns.Add(new SessionTurn
            {
                AtUtc = clock.AddSeconds(-30),
                RunId = "voice-run-1",
                Goal = "open WhatsApp and draft hello to Om Choubey",
                Status = "NeedsConfirmation",
                Summary = "Duplicate turn"
            });
            model.Enqueue(new ToolChatReply("Second follow-up.", Array.Empty<ToolCall>(), "stop"));
            await agent.RunAsync(
                new NovaAgentRequest { Goal = "never mind", DeviceId = "mac", SessionId = "cli-session-B" },
                cliSession,
                CancellationToken.None);

            var secondPrompt = model.CapturedMessages[1];
            Assert.Equal(1, secondPrompt.Count(m => m.Role == "user" && m.Content == "open WhatsApp and draft hello to Om Choubey"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentRequestHandler_RecordsGenericAgentContextAndFollowUpSeesIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nova-ctx-handler-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var recentContext = new FileRecentContextStore(dir);
            var model = new CapturingToolModel();
            // Run 1: navigate to YouTube watch page and finish.
            model.Enqueue(new ToolChatReply(
                string.Empty,
                new[] { new ToolCall("c1", "web_navigate", """{"url":"https://www.youtube.com/watch?v=abc123"}""") },
                "tool_calls"));
            model.Enqueue(new ToolChatReply("Playing GothamChess Latest on YouTube.", Array.Empty<ToolCall>(), "stop"));
            // Run 2 (different session!): follow-up "what video did you just open?"
            model.Enqueue(new ToolChatReply("I just opened GothamChess Latest on YouTube.", Array.Empty<ToolCall>(), "stop"));

            var device = new StubDevice();
            var tools = new GenericToolRegistry(device);
            var genericAgent = new GenericNovaAgent(model, tools, recentContext: recentContext);

            var recipeStore = new InMemoryRecipeStore();
            var mechanisms = new MechanismRegistry(Array.Empty<IMechanism>());
            var runner = new RecipeRunner(mechanisms, new DefaultRecipeCheckEvaluator(new SystemProcessRunner()), recipeStore.GetAsync);
            var router = new CapabilityRouter(new NoopChatModel());
            var caps = new CapabilityService(recipeStore, router, runner, new InMemoryTraceStore());

            var handler = new AgentRequestHandler(
                caps,
                compound: null,
                agent: (_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "unused" }),
                runs: new InMemoryRunStore(),
                onlineDevices: () => new[] { "mac-1" },
                sessions: new InMemorySessionStore(),
                recipeStore: recipeStore,
                genericAgent: genericAgent,
                recentContext: recentContext);

            var r1 = await handler.HandleAsync(new NovaAgentRequest
            {
                Goal = "open youtube and play latest video by gotham chess",
                InputChannel = "voice"
            }, CancellationToken.None);
            Assert.Equal(200, r1.StatusCode);

            var stored = await recentContext.GetRecentAsync();
            var entry = Assert.Single(stored);
            Assert.Equal("voice", entry.Channel);
            Assert.Equal("https://www.youtube.com/watch?v=abc123", entry.ActiveUrl);
            Assert.Equal("GothamChess Latest - YouTube", entry.ActiveTitle);

            // Second request has NO sessionId (simulates a separate `nova "..."` CLI command!)
            var r2 = await handler.HandleAsync(new NovaAgentRequest
            {
                Goal = "what video did you just open?",
                InputChannel = "text"
            }, CancellationToken.None);
            Assert.Equal(200, r2.StatusCode);

            // Model prompt for run 2 automatically received run 1's goal + URL + title from the 5-min context store!
            var run2Prompt = model.CapturedMessages[^1];
            Assert.Contains(run2Prompt, m => m.Role == "user" && m.Content == "open youtube and play latest video by gotham chess");
            Assert.Contains(run2Prompt, m => m.Role == "assistant"
                && (m.Content ?? string.Empty).Contains("https://www.youtube.com/watch?v=abc123")
                && (m.Content ?? string.Empty).Contains("GothamChess Latest - YouTube"));

            Assert.Equal(2, (await recentContext.GetRecentAsync()).Count);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
