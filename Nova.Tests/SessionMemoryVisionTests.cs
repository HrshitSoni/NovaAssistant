using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class SessionMemoryVisionTests
{
    private sealed class QueueModel : IChatModelProvider
    {
        private readonly Queue<string> _replies;
        public QueueModel(params string[] replies) => _replies = new Queue<string>(replies);
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default) =>
            Task.FromResult(_replies.Count > 0 ? _replies.Dequeue() : "{\"recipe\":null}");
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
        public List<RecipeTrace> Traces { get; } = new();
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default) { Traces.Add(trace); return Task.CompletedTask; }
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(recipeId is null
                ? Traces
                : Traces.Where(t => t.RecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private sealed class MemoryRunStore : IRunStore
    {
        public List<RunRecord> Runs { get; } = new();
        public Task SaveAsync(RunRecord run, CancellationToken ct = default) { Runs.Add(run); return Task.CompletedTask; }
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Runs.Take(limit).ToList());
        public Task<RunRecord?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Runs.FirstOrDefault(r => r.Id == id));
    }

    private sealed class MemorySessionStore : ISessionStore
    {
        private readonly Dictionary<string, SessionState> _map = new(StringComparer.OrdinalIgnoreCase);
        public Task<SessionState?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(_map.TryGetValue(id, out var s) ? s : null);
        public Task SaveAsync(SessionState session, CancellationToken ct = default)
        {
            _map[session.SessionId] = session;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryPersonalStore : IMemoryStore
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

    private sealed class FakeMechanism : IMechanism
    {
        public string Name => "fake";
        public List<string> Calls { get; } = new();
        public Task<StepResult> ExecuteAsync(RecipeStep step, RecipeBindings bindings, CancellationToken ct)
        {
            Calls.Add(step.Args.TryGetValue("contact", out var c) ? c : step.Id);
            return Task.FromResult(StepResult.Success("ok"));
        }
    }

    private sealed class AlwaysOkCheck : IRecipeCheckEvaluator
    {
        public Task<StepResult> EvaluateAsync(RecipeCheck check, RecipeBindings bindings, CancellationToken ct) =>
            Task.FromResult(StepResult.Success("verified"));
    }

    [Fact]
    public async Task WorldGroundedProvenance_AllowsBrandMatchedUrl_StillBlocksInventedContact()
    {
        var h = new Harness("Google Chrome");
        h.Device.Add("Google Chrome", Window("ExampleSite"), Button("Go"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text("Done")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single(
            "Google Chrome",
            "open examplesite",
            "open_site",
            new Dictionary<string, string>
            {
                ["url"] = "https://examplesite.com/problemset",
                ["contact"] = "InventedPerson"
            }));
        h.Ai.Say(Reply.Press("Go"), Reply.Done("Done"));

        var result = await h.RunAsync("open examplesite");

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("examplesite.com"));
        Assert.Contains(result.Warnings, w => w.Contains("InventedPerson"));
    }

    [Fact]
    public async Task ConversationalResume_ConfirmsAndExecutesPendingIrreversibleAction()
    {
        var store = new MemoryRecipeStore();
        store.Recipes.Add(new RecipeDefinition
        {
            Id = "contacts.call",
            Title = "Call a contact",
            Risk = RiskLevels.Irreversible,
            Params = { new RecipeParam { Name = "contact", Required = true } },
            Steps = { new RecipeStep { Id = "dial", Mechanism = "fake", Args = { ["contact"] = "{{contact}}" } } },
            Post = { new RecipeCheck { Check = "ok" } }
        });

        var mech = new FakeMechanism();
        var runner = new RecipeRunner(new MechanismRegistry(new[] { mech }), new AlwaysOkCheck());
        var model = new QueueModel(
            "{\"recipe\":\"contacts.call\",\"arguments\":{\"contact\":\"Mamma\"}}",
            "{\"recipe\":\"contacts.call\",\"arguments\":{\"contact\":\"Mamma\"}}");
        var service = new CapabilityService(store, new CapabilityRouter(model), runner, new MemoryTraceStore());
        var sessions = new MemorySessionStore();
        var handler = new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed }),
            new MemoryRunStore(),
            () => new[] { "Mac" },
            sessions);

        var first = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "call Mamma", SessionId = "s1" },
            CancellationToken.None);
        Assert.Equal("NeedsConfirmation", first.Record.Status);
        Assert.Empty(mech.Calls);

        var resumed = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "yes", SessionId = "s1" },
            CancellationToken.None);
        Assert.Equal("Completed", resumed.Record.Status);
        Assert.Equal(new[] { "Mamma" }, mech.Calls.ToArray());
    }

    [Fact]
    public async Task PersonalMemory_RemembersAliasAndAppliesItOnLaterCommand()
    {
        var store = new MemoryRecipeStore();
        store.Recipes.Add(new RecipeDefinition
        {
            Id = "contacts.call",
            Title = "Call a contact",
            Risk = RiskLevels.Safe,
            Params = { new RecipeParam { Name = "contact", Required = true } },
            Steps = { new RecipeStep { Id = "dial", Mechanism = "fake", Args = { ["contact"] = "{{contact}}" } } },
            Post = { new RecipeCheck { Check = "ok" } }
        });

        var mech = new FakeMechanism();
        var runner = new RecipeRunner(new MechanismRegistry(new[] { mech }), new AlwaysOkCheck());
        var model = new QueueModel("{\"recipe\":\"contacts.call\",\"arguments\":{\"contact\":\"Mamma\"}}");
        var service = new CapabilityService(store, new CapabilityRouter(model), runner, new MemoryTraceStore());
        var memory = new InMemoryPersonalStore();
        var handler = new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed }),
            new MemoryRunStore(),
            () => new[] { "Mac" },
            new MemorySessionStore(),
            memory);

        var saved = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "remember that mom is Mamma" },
            CancellationToken.None);
        Assert.True(saved.Record.Success);
        Assert.Equal("memory", saved.Record.Path);

        var called = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "call mom" },
            CancellationToken.None);
        Assert.True(called.Record.Success);
        Assert.Equal(new[] { "Mamma" }, mech.Calls.ToArray());
    }

    [Fact]
    public async Task AutoPromotion_PromotesVerifiedSafeDraft_NeverIrreversibleOrUnchecked()
    {
        var store = new MemoryRecipeStore();
        var traces = new MemoryTraceStore();
        var safeDraft = new RecipeDefinition
        {
            Id = "demo.safe",
            Title = "Safe draft",
            Risk = RiskLevels.Reversible,
            Draft = true,
            Steps = { new RecipeStep { Id = "s1", Mechanism = "fake", Args = { ["k"] = "v" } } },
            Post = { new RecipeCheck { Check = "not_empty", Args = { ["text"] = "ok" } } }
        };
        var irreversibleDraft = new RecipeDefinition
        {
            Id = "demo.irrev",
            Title = "Irreversible draft",
            Risk = RiskLevels.Irreversible,
            Draft = true,
            Steps = { new RecipeStep { Id = "s1", Mechanism = "fake", Args = { ["k"] = "v" } } },
            Post = { new RecipeCheck { Check = "not_empty", Args = { ["text"] = "ok" } } }
        };

        await store.SaveAsync(safeDraft);
        await store.SaveAsync(irreversibleDraft);
        await traces.RecordAsync(new RecipeTrace { RecipeId = "demo.safe", Ok = true, Recipe = safeDraft });
        await traces.RecordAsync(new RecipeTrace { RecipeId = "demo.safe", Ok = true, Recipe = safeDraft });
        await traces.RecordAsync(new RecipeTrace { RecipeId = "demo.irrev", Ok = true, Recipe = irreversibleDraft });
        await traces.RecordAsync(new RecipeTrace { RecipeId = "demo.irrev", Ok = true, Recipe = irreversibleDraft });

        var learning = new RecipeLearningService(traces, store);
        await learning.TryPromoteAsync("demo.safe");
        await learning.TryPromoteAsync("demo.irrev");

        Assert.False((await store.GetAsync("demo.safe"))!.Draft);
        Assert.True((await store.GetAsync("demo.irrev"))!.Draft);
    }

    private sealed class VisionMockAI : IChatModelProvider
    {
        public string? SeenImagePath { get; private set; }
        public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken ct = default)
        {
            if (systemPrompt.Contains("LOCAL task parser"))
                return Task.FromResult(IntentJson.Single("Google Chrome", "Play track", "play_item"));
            if (systemPrompt.Contains("visual fallback inspector"))
            {
                SeenImagePath = imagePath;
                return Task.FromResult("{\"visible\":\"A sign-in dialog is covering the page\",\"blocker\":\"login wall\"}");
            }
            return Task.FromResult("{}");
        }
    }

    [Fact]
    public async Task VisionFallback_DiagnosesEmptyWebAreaUsingScreenshot()
    {
        var tempPng = Path.Combine(Path.GetTempPath(), $"nova_vision_test_{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(tempPng, new byte[] { 137, 80, 78, 71 });
        try
        {
            var h = new Harness("Google Chrome");
            h.Device.Add("Google Chrome", Window("Example"), E("AXWebArea", depth: 4));
            h.Device.Intercept = (_, type, _) => type == "mac.screenshot"
                ? new Nova.Core.Commands.NovaCommandResult { Success = true, Message = $"Screenshot captured: {tempPng}" }
                : null;

            var visionAi = new VisionMockAI();
            var agent = new NovaAgent(visionAi, h.Registry, h.Capabilities, h.Store, h.Executor, h.Device, h.Options);
            var result = await agent.RunWithResultAsync(
                new NovaAgentRequest { Goal = "Play track", DeviceId = "dev" },
                CancellationToken.None);

            Assert.Equal(TerminationReason.ObservationUnavailable, result.Status);
            Assert.Equal(tempPng, visionAi.SeenImagePath);
            Assert.Contains("Visual fallback saw: A sign-in dialog is covering the page (blocker: login wall)", result.Message);
        }
        finally
        {
            if (File.Exists(tempPng)) File.Delete(tempPng);
        }
    }

    [Fact]
    public async Task MidRunBrowserSwitch_IsBlockedUnlessExplicitlyRequestedInSubgoal()
    {
        var h = new Harness("Brave Browser", "Google Chrome");
        h.Device.Add("Brave Browser", Window("ExampleSite"), Button("First Item"));
        h.Device.Add("Google Chrome", Window("Wrong Browser"));
        h.Device.OnPress = (_, app, element) =>
        {
            if (element.Title == "First Item") app.Elements.Add(Text("Opened any item"));
            return PressResult.Ok;
        };

        // Model mistakenly emits "Google Chrome" on subgoal 2 even though subgoal 1 was on Brave.
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps(
            "open examplesite on brave and select any item",
            ("Open Brave Browser", "Brave Browser", null),
            ("select any item on examplesite", "Google Chrome", new Dictionary<string, string> { ["item"] = "any" })));
        h.Ai.Say(Reply.Press("First Item"), Reply.Done("Opened any item"));

        var result = await h.RunAsync("open examplesite on brave and select any item");

        Assert.True(result.Success, result.Message);
        Assert.Equal("Brave Browser", h.Device.Foreground);
        Assert.DoesNotContain(h.Device.Of("mac.open_app"), c => c.Args.GetValueOrDefault("app") == "Google Chrome");
        Assert.DoesNotContain(h.Device.Of("computer.type"), c => c.Args.GetValueOrDefault("text")?.Contains("any.com") == true);
    }

    [Fact]
    public async Task ReasonMechanism_SolvesSymbolicMathDirectly()
    {
        var mech = new ReasonMechanism(new QueueModel(@"**Answer:** \(\frac{x^3}{3} + C\) and \sqrt{9} \pm 1"));
        var res = await mech.ExecuteAsync(
            new RecipeStep { Id = "solve", Mechanism = "reason", Args = { ["problem"] = "integral of x^2 dx" } },
            new RecipeBindings(),
            CancellationToken.None);

        Assert.True(res.Ok);
        Assert.DoesNotContain(@"\frac", res.Evidence);
        Assert.DoesNotContain("**", res.Evidence);
        Assert.Contains("(x^3)/(3) + C", res.Evidence);
        Assert.Contains("sqrt(9) +/- 1", res.Evidence);
    }

    [Fact]
    public void SessionResolver_ResolvesNumberedCandidateChoice_OnClarification()
    {
        var session = new SessionState
        {
            SessionId = "s2",
            Pending = new PendingPrompt
            {
                Status = "NeedsClarification",
                OriginalGoal = "click the link",
                Candidates = new List<string> { "Link Alpha", "Link Beta" }
            }
        };

        var req = new NovaAgentRequest { Goal = "2", SessionId = "s2" };
        var res = SessionResolver.ApplyFollowUp(session, req);

        Assert.False(res.Cancelled);
        Assert.Equal("click the link (Link Beta)", req.Goal);
        Assert.Null(session.Pending);
    }

    [Fact]
    public async Task SameHostContinue_AndDifferentHostOpensNewTabOverWebNavigate()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("OtherSite"));
        var currentUrl = "https://othersite.org/search";
        var currentTitle = "Search - OtherSite";

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.inspect")
            {
                var payload = $"{{\"success\":true,\"url\":\"{currentUrl}\",\"title\":\"{currentTitle}\",\"mediaPlaying\":false,\"elements\":[{{\"id\":1,\"tag\":\"a\",\"role\":\"link\",\"type\":\"\",\"text\":\"Play Track\",\"value\":\"\",\"href\":\"/play\",\"focused\":false,\"x\":10,\"y\":10,\"width\":120,\"height\":30}}]}}";
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = payload };
            }
            if (type == "web.navigate")
            {
                currentUrl = args["url"];
                currentTitle = "TargetSite";
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"newTab\":true}" };
            }
            if (type == "web.click")
            {
                currentTitle = "Now Playing - TargetSite";
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Play Track\"}" };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Steps(
            "open targetsite.com and play track",
            ("open targetsite.com", "Brave Browser", null),
            ("play track", "Brave Browser", null)));
        h.Ai.Say(Reply.Press("Play Track"), Reply.Done("Now Playing"));

        var result = await h.RunAsync("open targetsite.com and play track");

        Assert.True(result.Success, result.Message);
        Assert.Contains(h.Device.Log, c =>
            c.Type == "web.navigate" &&
            c.Args.GetValueOrDefault("url") == "https://targetsite.com" &&
            c.Args.GetValueOrDefault("newTab") == "true");
        // Subgoal 1 used 0 planner calls (direct grounded web.navigate); only subgoal 2 called planner.
        Assert.Equal(2, h.Ai.Calls.Count);
    }
}
