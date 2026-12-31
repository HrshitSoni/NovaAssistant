using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Xunit;

namespace Nova.Tests;

public class CapabilityServiceTests
{
    private sealed class FakeModel : IChatModelProvider
    {
        private readonly string _response;

        public FakeModel(string response) => _response = response;

        public Task<string> GetResponseAsync(
            string systemPrompt,
            string message,
            string? imagePath = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_response);
    }

    private sealed class QueueModel : IChatModelProvider
    {
        private readonly Queue<string> _responses;

        public QueueModel(params string[] responses) => _responses = new Queue<string>(responses);

        public Task<string> GetResponseAsync(
            string systemPrompt,
            string message,
            string? imagePath = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : string.Empty);
    }

    private sealed class Store : IRecipeStore
    {
        public List<RecipeDefinition> Recipes { get; } = new();

        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Recipes);

        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Recipes.FirstOrDefault(recipe => recipe.Id == id));

        public Task SaveAsync(RecipeDefinition recipe, CancellationToken cancellationToken = default)
        {
            Recipes.Add(recipe);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Recipes.RemoveAll(r => r.Id == id) > 0);
    }

    private sealed class Traces : ITraceStore
    {
        public List<RecipeTrace> Recorded { get; } = new();

        public Task RecordAsync(RecipeTrace trace, CancellationToken cancellationToken = default)
        {
            Recorded.Add(trace);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RecipeTrace>> ListAsync(
            string? recipeId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Recorded);
    }

    private sealed class FakeMechanism : IMechanism
    {
        private readonly Func<RecipeStep, StepResult> _execute;

        public FakeMechanism(Func<RecipeStep, StepResult>? execute = null) =>
            _execute = execute ?? (_ => StepResult.Success("ok"));

        public string Name => "fake";

        public List<RecipeStep> Executed { get; } = new();

        public Task<StepResult> ExecuteAsync(
            RecipeStep step,
            RecipeBindings bindings,
            CancellationToken cancellationToken)
        {
            Executed.Add(step);
            return Task.FromResult(_execute(step));
        }
    }

    private sealed class FakeRepair : IRecipeRepairService
    {
        public List<(string? StepId, int Index)> Calls { get; } = new();

        public Func<RecipeDefinition, RecipeRunResult, IReadOnlyList<RepairCandidate>> Candidates { get; set; } =
            (_, _) => Array.Empty<RepairCandidate>();

        public Task<IReadOnlyList<RepairCandidate>> FindCandidatesAsync(
            RecipeDefinition recipe,
            RecipeRunResult failed,
            IReadOnlyDictionary<string, string> bindings,
            string? deviceId,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((failed.FailedStepId, failed.FailedStepIndex));
            return Task.FromResult(Candidates(recipe, failed));
        }
    }

    private sealed class AlwaysOk : IRecipeCheckEvaluator
    {
        public Task<StepResult> EvaluateAsync(
            RecipeCheck check,
            RecipeBindings bindings,
            CancellationToken cancellationToken) =>
            Task.FromResult(StepResult.Success("ok"));
    }

    private static RecipeDefinition Recipe(
        string risk = RiskLevels.Safe,
        params RecipeParam[] parameters) => new()
    {
        Id = "test.recipe",
        Title = "Test recipe",
        Risk = risk,
        Params = parameters.ToList(),
        Post =
        {
            new RecipeCheck { Check = "not_empty", Args = { ["text"] = "ok" } }
        },
        Steps =
        {
            new RecipeStep { Id = "s1", Mechanism = "fake", Args = { ["x"] = "y" } }
        }
    };

    private static (CapabilityService Service, Traces Traces, FakeMechanism Mechanism) Build(
        RecipeDefinition recipe,
        string modelResponse = "{\"recipe\":\"test.recipe\",\"arguments\":{}}",
        IRecipeRepairService? repair = null,
        Func<RecipeStep, StepResult>? execute = null,
        RecipeLearningService? learning = null)
    {
        var store = new Store();
        store.Recipes.Add(recipe);

        var mechanism = new FakeMechanism(execute);
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mechanism }),
            new AlwaysOk());

        var traces = new Traces();
        var service = new CapabilityService(
            store,
            new CapabilityRouter(new FakeModel(modelResponse)),
            runner,
            traces,
            repair,
            learning);

        return (service, traces, mechanism);
    }

    private static RecipeDefinition ThreeSteps(string risk = RiskLevels.Safe) => new()
    {
        Id = "test.recipe",
        Title = "Test recipe",
        Risk = risk,
        Post =
        {
            new RecipeCheck { Check = "not_empty", Args = { ["text"] = "ok" } }
        },
        Steps = new List<RecipeStep>
        {
            new() { Id = "s1", Mechanism = "fake" },
            new() { Id = "s2", Mechanism = "fake" },
            new() { Id = "s3", Mechanism = "fake" }
        }
    };

    private static RepairCandidate Candidate(RecipeStep original, string method) => new(
        method,
        new RecipeStep
        {
            Id = original.Id,
            Mechanism = "fake",
            Args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["method"] = method
            }
        },
        $"try {method}");

    private static NovaAgentRequest Request(bool confirm = false) => new()
    {
        Goal = "do the thing",
        DeviceId = "test-mac",
        Confirm = confirm
    };

    [Fact]
    public async Task NoMatch_ReturnsUnmatchedAndRunsNothing()
    {
        var (service, traces, mechanism) = Build(
            Recipe(),
            "{\"recipe\":null,\"reason\":\"nothing fits\"}");

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.False(outcome.Matched);
        Assert.Empty(mechanism.Executed);
        Assert.Empty(traces.Recorded);
    }

    [Fact]
    public async Task MissingArgument_IsAHandledResult()
    {
        var (service, traces, mechanism) = Build(
            Recipe(RiskLevels.Safe, new RecipeParam { Name = "contact", Required = true }),
            "{\"recipe\":\"test.recipe\",\"arguments\":{}}");

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Matched);
        Assert.Equal("NeedsArguments", outcome.Status);
        Assert.Contains("contact", outcome.Message);
        Assert.Empty(mechanism.Executed);
        Assert.Empty(traces.Recorded);
    }

    [Fact]
    public async Task IrreversibleWithoutConfirm_DoesNotRun()
    {
        var (service, traces, mechanism) = Build(Recipe(RiskLevels.Irreversible));

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Matched);
        Assert.Equal("NeedsConfirmation", outcome.Status);
        Assert.Empty(mechanism.Executed);
        Assert.Empty(traces.Recorded);
    }

    [Fact]
    public async Task IrreversibleWithConfirm_Runs()
    {
        var (service, traces, mechanism) = Build(Recipe(RiskLevels.Irreversible));

        var outcome = await service.ExecuteAsync(Request(confirm: true), CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Equal("Completed", outcome.Status);
        Assert.Single(mechanism.Executed);
        Assert.Single(traces.Recorded);
    }

    [Fact]
    public async Task SuccessfulRecipe_IsRecordedAsATraceWithConcreteArguments()
    {
        var (service, traces, _) = Build(
            Recipe(RiskLevels.Safe, new RecipeParam { Name = "contact", Required = true }),
            "{\"recipe\":\"test.recipe\",\"arguments\":{\"contact\":\"Papa Ji\"}}");

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Ok);
        var trace = Assert.Single(traces.Recorded);
        Assert.True(trace.Ok);
        Assert.Equal("test.recipe", trace.RecipeId);
        Assert.Equal("y", trace.Recipe.Steps[0].Args["x"]);
    }

    [Fact]
    public async Task OptionalParameterDefault_IsApplied()
    {
        var recipe = Recipe(RiskLevels.Safe, new RecipeParam { Name = "title", Default = "Nova" });
        recipe.Steps[0].Args["x"] = "{{title}}";

        var (service, _, mechanism) = Build(recipe);

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Equal("Nova", mechanism.Executed[0].Args["x"]);
    }

    [Fact]
    public async Task Repair_ResumesFromTheFailedStep_WithoutReRunningEarlierSteps()
    {
        var repair = new FakeRepair
        {
            Candidates = (recipe, failed) => new[]
            {
                Candidate(recipe.Steps[failed.FailedStepIndex], "fixed")
            }
        };

        var (service, traces, mechanism) = Build(
            ThreeSteps(),
            repair: repair,
            execute: step => step.Id == "s2" && step.Args.GetValueOrDefault("method") != "fixed"
                ? StepResult.Failure("not fixed")
                : StepResult.Success("ok"));

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.True(outcome.Repaired);
        Assert.Equal(new[] { "s1", "s2", "s2", "s3" }, mechanism.Executed.Select(step => step.Id));
        Assert.Equal(1, mechanism.Executed.Count(step => step.Id == "s1"));
        Assert.Equal(2, mechanism.Executed.Count(step => step.Id == "s2"));
        Assert.Equal(1, mechanism.Executed.Count(step => step.Id == "s3"));
        Assert.Single(traces.Recorded);
    }

    [Fact]
    public async Task Repair_ExhaustsExecutionRetriesBeforeTryingTheNextMethod()
    {
        var repair = new FakeRepair
        {
            Candidates = (recipe, failed) =>
            {
                var step = recipe.Steps[failed.FailedStepIndex];
                return new[] { Candidate(step, "a"), Candidate(step, "b") };
            }
        };

        var (service, _, mechanism) = Build(
            ThreeSteps(),
            repair: repair,
            execute: step => step.Id == "s2" && step.Args.GetValueOrDefault("method") != "b"
                ? StepResult.Failure("still broken")
                : StepResult.Success("ok"));

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.True(outcome.Repaired);
        Assert.Equal(3, mechanism.Executed.Count(step =>
            step.Id == "s2" && step.Args.GetValueOrDefault("method") == "a"));
        Assert.Equal(1, mechanism.Executed.Count(step =>
            step.Id == "s2" && step.Args.GetValueOrDefault("method") == "b"));
        Assert.Contains("try a", outcome.RepairSummary);
        Assert.Contains("try b", outcome.RepairSummary);
    }

    [Fact]
    public async Task RecipeWithoutOutcomeCheck_IsReportedUnverified()
    {
        var recipe = new RecipeDefinition
        {
            Id = "test.recipe",
            Title = "Test recipe",
            Steps = { new RecipeStep { Id = "s1", Mechanism = "fake" } }
        };

        var (service, _, _) = Build(recipe);

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.False(outcome.Verified);
        Assert.Equal("CompletedUnverified", outcome.Status);
        Assert.Contains("could not verify", outcome.Message);
    }

    [Fact]
    public async Task RecipeMarkedUnverifiable_IsReportedUnverifiedEvenWithACheck()
    {
        var recipe = Recipe();
        recipe.Unverifiable = true;

        var (service, _, _) = Build(recipe);

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.False(outcome.Verified);
        Assert.Equal("CompletedUnverified", outcome.Status);
    }

    [Fact]
    public async Task NonIdempotentStep_IsNotRepairedAndIsNotRunAgain()
    {
        var repair = new FakeRepair
        {
            Candidates = (recipe, failed) => new[]
            {
                Candidate(recipe.Steps[failed.FailedStepIndex], "fixed")
            }
        };

        var recipe = ThreeSteps();
        recipe.Steps[1].Idempotent = false;

        var (service, _, mechanism) = Build(
            recipe,
            repair: repair,
            execute: step => step.Id == "s2"
                ? StepResult.Failure("may have applied")
                : StepResult.Success("ok"));

        var outcome = await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.False(outcome.Repaired);
        Assert.Empty(repair.Calls);
        Assert.Equal(new[] { "s1", "s2" }, mechanism.Executed.Select(step => step.Id));
    }

    [Fact]
    public async Task SuccessfulRuns_PromoteALearnedDraft()
    {
        var store = new Store();
        var recipe = Recipe(RiskLevels.Safe, new RecipeParam { Name = "contact", Required = true });
        recipe.Steps[0].Args["x"] = "{{contact}}";
        store.Recipes.Add(recipe);

        var traces = new Traces();
        var learning = new RecipeLearningService(traces, store);
        var mechanism = new FakeMechanism();
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mechanism }),
            new AlwaysOk());

        var service = new CapabilityService(
            store,
            new CapabilityRouter(new QueueModel(
                "{\"recipe\":\"test.recipe\",\"arguments\":{\"contact\":\"Papa Ji\"}}",
                "{\"recipe\":\"test.recipe\",\"arguments\":{\"contact\":\"Mamma\"}}")),
            runner,
            traces,
            learning: learning);

        await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Papa Ji", DeviceId = "Mac" },
            CancellationToken.None);
        Assert.DoesNotContain(store.Recipes, item => item.Id == "test.recipe.learned");

        await service.ExecuteAsync(
            new NovaAgentRequest { Goal = "call Mamma", DeviceId = "Mac" },
            CancellationToken.None);

        var learned = Assert.Single(store.Recipes, item => item.Id == "test.recipe.learned");
        Assert.True(learned.Draft);
        Assert.Contains(learned.Params, parameter => parameter.Name == "x");
    }

    [Fact]
    public async Task IrreversibleRecipe_IsNotRepairedAutomatically()
    {
        var repair = new FakeRepair
        {
            Candidates = (recipe, failed) => new[]
            {
                Candidate(recipe.Steps[failed.FailedStepIndex], "fixed")
            }
        };

        var (service, _, mechanism) = Build(
            ThreeSteps(RiskLevels.Irreversible),
            repair: repair,
            execute: _ => StepResult.Failure("boom"));

        var outcome = await service.ExecuteAsync(Request(confirm: true), CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.False(outcome.Repaired);
        Assert.Empty(repair.Calls);
        Assert.Equal(new[] { "s1" }, mechanism.Executed.Select(step => step.Id));
    }

}

public class UrlMechanismTests
{
    [Theory]
    [InlineData("github.com", "https://github.com")]
    [InlineData("tel:+91123", "tel:+91123")]
    [InlineData("mailto:a@b.c", "mailto:a@b.c")]
    [InlineData("www.google.com/search?q=hello world", "https://www.google.com/search?q=hello%20world")]
    public void Normalize_AddsSchemeAndEncodesSpaces(string input, string expected)
    {
        Assert.Equal(expected, UrlMechanism.Normalize(input));
    }
}
