using System.Text.Json;
using Nova.Core.Computer;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class RecipeFallbackAndPlaybackTests
{
    private sealed class FakeModel : IChatModelProvider
    {
        private readonly string _reply;
        public FakeModel(string reply) => _reply = reply;
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default) =>
            Task.FromResult(_reply);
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
        public List<RunRecord> Runs { get; } = new();
        public Task SaveAsync(RunRecord run, CancellationToken ct = default) { Runs.Add(run); return Task.CompletedTask; }
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Runs.Take(limit).ToList());
        public Task<RunRecord?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Runs.FirstOrDefault(r => r.Id == id));
    }

    private sealed class FailingMechanism : IMechanism
    {
        public string Name => "fake";
        private readonly string _error;
        public FailingMechanism(string error) => _error = error;
        public Task<StepResult> ExecuteAsync(RecipeStep step, RecipeBindings bindings, CancellationToken ct) =>
            Task.FromResult(StepResult.Failure(_error));
    }

    private sealed class AlwaysOkCheck : IRecipeCheckEvaluator
    {
        public Task<StepResult> EvaluateAsync(RecipeCheck check, RecipeBindings bindings, CancellationToken ct) =>
            Task.FromResult(StepResult.Success("ok"));
    }

    private sealed class NoopProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, false));
    }

    [Fact]
    public async Task SafeRecipeFailure_FallsBackToGeneralAgent_AndDemotesStaleLearnedRecipe()
    {
        var store = new MemoryRecipeStore();
        var learnedRecipe = new RecipeDefinition
        {
            Id = "learned.open_panel",
            Title = "Open panel",
            Risk = RiskLevels.Reversible,
            Draft = false,
            Origin = new RecipeOrigin { Application = "TestApp", Action = "open_panel" },
            Steps = { new RecipeStep { Id = "press", Mechanism = "fake", Idempotent = true } }
        };
        store.Recipes.Add(learnedRecipe);

        var runner = new RecipeRunner(new MechanismRegistry(new[] { new FailingMechanism("control moved") }), new AlwaysOkCheck());
        var service = new CapabilityService(
            store,
            new CapabilityRouter(new FakeModel("{\"recipe\":\"learned.open_panel\",\"arguments\":{}}")),
            runner,
            new MemoryTraceStore());

        var agentRan = false;
        var handler = new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (_, _) =>
            {
                agentRan = true;
                return Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "done via general agent" });
            },
            new MemoryRunStore(),
            () => new[] { "Mac" },
            recipeStore: store);

        var reply = await handler.HandleAsync(new NovaAgentRequest { Goal = "open panel" }, CancellationToken.None);

        Assert.True(agentRan);
        Assert.True(reply.Record.Success);
        Assert.Equal("agent", reply.Record.Path);
        Assert.Equal("learned.open_panel", reply.Body["fallbackFromRecipe"]);
        // Stale learned recipe was safely demoted back to draft.
        Assert.True((await store.GetAsync("learned.open_panel"))!.Draft);
    }

    [Fact]
    public void IsSafeRecipeFallback_RefusesIrreversibleNonIdempotentAndPermissionFailures()
    {
        var nonIdempotent = new RecipeDefinition
        {
            Id = "notes.create",
            Risk = RiskLevels.Reversible,
            Steps = { new RecipeStep { Id = "create", Mechanism = "fake", Idempotent = false } }
        };
        var nonIdempotentOutcome = CapabilityOutcome.Finished(
            new RouteDecision { Goal = "create note", Recipe = nonIdempotent },
            RecipeRunResult.Failure("failed", TimeSpan.Zero, new List<StepOutcome> { new() { StepId = "create", Ok = false } }, "create", 0));
        Assert.False(AgentRequestHandler.IsSafeRecipeFallback(nonIdempotentOutcome));

        var permOutcome = CapabilityOutcome.Finished(
            new RouteDecision { Goal = "add reminder", Recipe = new RecipeDefinition { Id = "reminders.add", Risk = RiskLevels.Reversible } },
            RecipeRunResult.Failure("open System Settings > Privacy & Security > Automation", TimeSpan.Zero, new List<StepOutcome>()));
        Assert.False(AgentRequestHandler.IsSafeRecipeFallback(permOutcome));

        var irreversibleOutcome = CapabilityOutcome.Finished(
            new RouteDecision { Goal = "call", Recipe = new RecipeDefinition { Id = "contacts.call", Risk = RiskLevels.Irreversible } },
            RecipeRunResult.Failure("failed", TimeSpan.Zero, new List<StepOutcome>()));
        Assert.False(AgentRequestHandler.IsSafeRecipeFallback(irreversibleOutcome));
    }

    [Fact]
    public async Task AppInstalledCheck_FailsFastWhenAppIsNotInstalled()
    {
        var evaluator = new DefaultRecipeCheckEvaluator(new NoopProcessRunner(), applications: new FakeRegistry("Safari"));

        var ok = await evaluator.EvaluateAsync(
            new RecipeCheck { Check = "app_installed", Args = { ["app"] = "Safari" } },
            new RecipeBindings(),
            CancellationToken.None);
        Assert.True(ok.Ok);

        var missing = await evaluator.EvaluateAsync(
            new RecipeCheck { Check = "app_installed", Args = { ["app"] = "ExampleSite" } },
            new RecipeBindings(),
            CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.Contains("not an installed", missing.Error);
    }

    [Fact]
    public void MediaPlaybackGoal_IsNotVerifiedByTypingIntoSearchBox()
    {
        var obs = ObservationIndex.Create(
            new AccessibilityObservation
            {
                Elements =
                {
                    new AccessibilityElement { Role = "AXWindow", Title = "Other Video - Browser", Description = "", Enabled = true, Depth = 0 },
                    new AccessibilityElement { Role = "AXTextField", Title = "Search", Value = "laavan song", Enabled = true, Depth = 2 }
                }
            },
            generation: 2,
            requestedMax: 80);

        var state = new AgentExecutionState();
        var sub = new SubgoalState { Index = 0, Goal = "play laavan song" };
        state.Subgoals.Add(sub);
        state.Ledger.Add(new ActionRecord
        {
            SubgoalIndex = 0,
            Type = "computer.set_accessibility_value",
            Risk = ActionRisk.Input,
            Outcome = ActionOutcome.Succeeded,
            GenerationBefore = 1,
            Action = new NovaAgentAction
            {
                Type = "computer.set_accessibility_value",
                Arguments = { ["value"] = JsonSerializer.SerializeToElement("laavan song") }
            }
        });

        var result = SubgoalVerifier.Verify(state, sub, obs, new EvidenceClaim(), new[] { "laavan song" });

        Assert.False(result.Verified);
        Assert.Contains("does not play media", result.Reason);
    }

    [Fact]
    public async Task MediaPlaybackSubgoal_StopsImmediatelyOnceMatchingMediaIsPlaying_WithoutTypingInSearchBox()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("Video Site"));
        var playing = false;

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.inspect")
            {
                var payload = playing
                    ? "{\"success\":true,\"url\":\"https://example.com/watch?v=1\",\"title\":\"LAAVAN (Official Video)\",\"mediaPlaying\":true,\"elements\":[{\"id\":1,\"tag\":\"input\",\"role\":\"searchbox\",\"type\":\"search\",\"text\":\"Search\",\"value\":\"\",\"href\":\"\",\"focused\":false,\"x\":10,\"y\":10,\"width\":300,\"height\":30},{\"id\":2,\"tag\":\"video\",\"role\":\"\",\"type\":\"\",\"text\":\"LAAVAN\",\"value\":\"\",\"href\":\"\",\"focused\":false,\"x\":10,\"y\":60,\"width\":640,\"height\":360}]}"
                    : "{\"success\":true,\"url\":\"https://example.com/results\",\"title\":\"Search Results\",\"mediaPlaying\":false,\"elements\":[{\"id\":5,\"tag\":\"a\",\"role\":\"link\",\"type\":\"\",\"text\":\"LAAVAN (Official Video)\",\"value\":\"\",\"href\":\"/watch?v=1\",\"focused\":false,\"x\":10,\"y\":100,\"width\":300,\"height\":40}]}";
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = payload };
            }
            if (type == "web.click" && args.GetValueOrDefault("id") == "5")
            {
                playing = true;
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"LAAVAN (Official Video)\"}" };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "play laavan song", "play_media"));
        // Only 1 planner call (clicking the video). No second planner call should happen once mediaPlaying=true!
        h.Ai.Say(Reply.Press("LAAVAN (Official Video)"));

        var result = await h.RunAsync("play laavan song");

        Assert.True(result.Success, result.Message);
        Assert.Single(h.Ai.Calls);
        Assert.DoesNotContain(h.Device.Log, c => c.Type == "web.type");
    }

    [Fact]
    public void WebDomAdapter_AutoSubmitsWhenTypingIntoSearchInput()
    {
        var action = new NovaAgentAction
        {
            Type = "computer.set_accessibility_value",
            Arguments = { ["value"] = JsonSerializer.SerializeToElement("laavan song") }
        };
        var searchField = new AccessibilityElement { Role = "AXTextField", SubRole = "dom:5", Title = "Search" };

        Assert.True(WebDomAdapter.TryBuildWebCommand(action, searchField, "play laavan song", out var cmd));
        Assert.Equal("web.type", cmd.Type);
        Assert.Equal("true", cmd.Arguments["submit"]);
        Assert.Equal("true", cmd.Arguments["replace"]);
    }
}
