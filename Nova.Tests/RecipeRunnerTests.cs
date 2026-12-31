using Nova.Server.Execution.Recipes;
using Xunit;

namespace Nova.Tests;

public class RecipeRunnerTests
{
    private sealed class FakeMechanism : IMechanism
    {
        private readonly Func<RecipeStep, StepResult> _execute;

        public FakeMechanism(string name, Func<RecipeStep, StepResult>? execute = null)
        {
            Name = name;
            _execute = execute ?? (_ => StepResult.Success("ok"));
        }

        public string Name { get; }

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

    private sealed class FakeChecks : IRecipeCheckEvaluator
    {
        public List<RecipeCheck> Seen { get; } = new();

        public Func<RecipeCheck, StepResult> Decide { get; set; } = _ => StepResult.Success("ok");

        public Task<StepResult> EvaluateAsync(
            RecipeCheck check,
            RecipeBindings bindings,
            CancellationToken cancellationToken)
        {
            Seen.Add(check);
            return Task.FromResult(Decide(check));
        }
    }

    private static RecipeStep Step(
        string id,
        Dictionary<string, string>? args = null,
        string mechanism = "fake") => new()
    {
        Id = id,
        Mechanism = mechanism,
        Args = args ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    };

    private static RecipeDefinition Recipe(params RecipeStep[] steps) => new()
    {
        Id = "test.recipe",
        Steps = steps.ToList()
    };

    private static (RecipeRunner Runner, FakeMechanism Mechanism, FakeChecks Checks) Build(
        Func<RecipeStep, StepResult>? execute = null)
    {
        var mechanism = new FakeMechanism("fake", execute);
        var checks = new FakeChecks();
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mechanism }),
            checks);
        return (runner, mechanism, checks);
    }

    [Fact]
    public async Task StepsRunInOrder_AndSlotsAreResolved()
    {
        var (runner, mechanism, _) = Build();
        var recipe = Recipe(
            Step("s1", new() { ["text"] = "{{contact}}" }),
            Step("s2", new() { ["text"] = "fixed" }));

        var result = await runner.RunAsync(
            recipe,
            new Dictionary<string, string> { ["contact"] = "Papa" },
            CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(new[] { "s1", "s2" }, result.Trace.Select(t => t.StepId));
        Assert.Equal("Papa", mechanism.Executed[0].Args["text"]);
        Assert.Equal("fixed", mechanism.Executed[1].Args["text"]);
    }

    [Fact]
    public async Task StepOutput_IsAvailableToLaterSteps()
    {
        var (runner, mechanism, _) = Build(step =>
            StepResult.Success("ok", step.Id == "s1" ? "+91123" : null));

        var lookup = Step("s1");
        lookup.Output = "number";
        var dial = Step("s2", new() { ["url"] = "tel:{{number}}" });

        var result = await runner.RunAsync(Recipe(lookup, dial), null, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("tel:+91123", mechanism.Executed[1].Args["url"]);
    }

    [Fact]
    public async Task OptionalParameterDefault_IsAppliedBeforeSteps()
    {
        var (runner, mechanism, _) = Build();
        var recipe = Recipe(Step("s1", new() { ["title"] = "{{title}}" }));
        recipe.Params.Add(new RecipeParam { Name = "title", Default = "Nova" });

        var result = await runner.RunAsync(recipe, null, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("Nova", mechanism.Executed[0].Args["title"]);
    }

    [Fact]
    public async Task MissingRequiredParameter_RunsNothing()
    {
        var (runner, mechanism, _) = Build();
        var recipe = Recipe(Step("s1"));
        recipe.Params.Add(new RecipeParam { Name = "contact", Required = true });

        var result = await runner.RunAsync(recipe, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("contact", result.Error);
        Assert.Empty(mechanism.Executed);
    }

    [Fact]
    public async Task CriticalStepFailure_StopsTheRecipe()
    {
        var (runner, mechanism, _) = Build(step =>
            step.Id == "s1" ? StepResult.Failure("boom") : StepResult.Success("ok"));
        var recipe = Recipe(Step("s1"), Step("s2"));

        var result = await runner.RunAsync(recipe, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("s1", result.FailedStepId);
        Assert.Single(mechanism.Executed);
    }

    [Fact]
    public async Task NonCriticalFailure_WithSkip_Continues()
    {
        var (runner, mechanism, _) = Build(step =>
            step.Id == "s1" ? StepResult.Failure("optional bit failed") : StepResult.Success("ok"));
        var recipe = Recipe(Step("s1"), Step("s2"));
        recipe.Steps[0].OnFail = OnFailActions.Skip;

        var result = await runner.RunAsync(recipe, null, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(2, mechanism.Executed.Count);
    }

    [Fact]
    public async Task FailedStepPostcondition_FailsTheStep()
    {
        var (runner, _, checks) = Build();
        checks.Decide = check => check.Check == "visible"
            ? StepResult.Failure("nothing on screen")
            : StepResult.Success("ok");

        var step = Step("s1");
        step.Post = new RecipeCheck { Check = "visible" };

        var result = await runner.RunAsync(Recipe(step), null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("s1", result.FailedStepId);
        Assert.Contains("postcondition", result.Error);
    }

    [Fact]
    public async Task FailedRecipePostcondition_FailsTheRun()
    {
        var (runner, _, checks) = Build();
        checks.Decide = check => check.Check == "done"
            ? StepResult.Failure("not done")
            : StepResult.Success("ok");

        var recipe = Recipe(Step("s1"));
        recipe.Post.Add(new RecipeCheck { Check = "done" });

        var result = await runner.RunAsync(recipe, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("postcondition 'done' failed", result.Error);
    }

    [Fact]
    public async Task CallStep_ComposesAnotherRecipe()
    {
        var mechanism = new FakeMechanism("fake");
        var checks = new FakeChecks();
        var sub = Recipe(Step("open", new() { ["app"] = "{{app}}" }));
        sub.Id = "app.open";

        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mechanism }),
            checks,
            (id, _) => Task.FromResult<RecipeDefinition?>(id == "app.open" ? sub : null));

        var parent = Recipe(new RecipeStep
        {
            Id = "s1",
            Call = "app.open",
            Args = new Dictionary<string, string> { ["app"] = "WhatsApp" }
        });

        var result = await runner.RunAsync(parent, null, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Single(mechanism.Executed);
        Assert.Equal("WhatsApp", mechanism.Executed[0].Args["app"]);
    }

    [Fact]
    public async Task AgentStep_HandsControlBackWithAGoal()
    {
        var (runner, mechanism, _) = Build();
        var step = Step("solve", mechanism: "agent");
        step.Args["goal"] = "write a solution for 2000A";

        var result = await runner.RunAsync(Recipe(step), null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("write a solution for 2000A", result.AgentGoal);
        Assert.Equal("solve", result.FailedStepId);
        Assert.Empty(mechanism.Executed);
    }

    [Fact]
    public async Task UnknownMechanism_FailsWithItsName()
    {
        var (runner, _, _) = Build();

        var result = await runner.RunAsync(
            Recipe(Step("s1", mechanism: "teleport")),
            null,
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("teleport", result.Error);
    }

    [Fact]
    public async Task OnFailReplan_ReturnsTheStepToResumeFrom()
    {
        var (runner, _, _) = Build(step =>
            step.Id == "s2" ? StepResult.Failure("screen changed") : StepResult.Success("ok"));
        var step = Step("s2");
        step.OnFail = OnFailActions.Replan;

        var result = await runner.RunAsync(Recipe(Step("s1"), step), null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("s2", result.ReplanFromStepId);
    }

    private sealed class FakePermissions : IPermissionService
    {
        public string State { get; set; } = PermissionStates.Allowed;

        public List<(string Kind, string? Target)> Seen { get; } = new();

        public Task<PermissionResult> CheckAsync(
            string kind,
            string? target,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PermissionResult(State, State));

        public Task<PermissionResult> EnsureAsync(
            string kind,
            string? target,
            CancellationToken cancellationToken = default)
        {
            Seen.Add((kind, target));
            return Task.FromResult(new PermissionResult(State, State));
        }
    }

    [Fact]
    public async Task DeniedPermission_StopsBeforeTheMechanismRuns()
    {
        var mechanism = new FakeMechanism("fake");
        var permissions = new FakePermissions { State = PermissionStates.Denied };
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mechanism }),
            new FakeChecks(),
            permissions: permissions);

        var step = Step("press");
        step.Permission = "automation";
        step.Target = "com.apple.Music";

        var result = await runner.RunAsync(Recipe(step), null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("Privacy & Security > Automation", result.Error);
        Assert.Empty(mechanism.Executed);
        Assert.Single(permissions.Seen);
    }

    [Fact]
    public async Task AppleScriptValues_AreEscapedBeforeTheScriptIsBuilt()
    {
        var mechanism = new FakeMechanism("applescript");
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mechanism }),
            new FakeChecks());

        var step = Step("notify", new() { ["script"] = "display notification \"{{text}}\"" }, "applescript");
        var input = "He said \"hi\"\\\n";
        var result = await runner.RunAsync(
            Recipe(step),
            new Dictionary<string, string> { ["text"] = input },
            CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(
            "display notification \"He said \\\"hi\\\"\\\\\\n\"",
            mechanism.Executed[0].Args["script"]);
    }

    [Fact]
    public async Task NonNumericValue_ForNumberParameter_IsRejectedBeforeTheStepRuns()
    {
        var (runner, mechanism, _) = Build();
        var recipe = Recipe(Step("s1", new() { ["level"] = "{{level}}" }));
        recipe.Params.Add(new RecipeParam { Name = "level", Type = "number", Default = "50" });

        var result = await runner.RunAsync(
            recipe,
            new Dictionary<string, string> { ["level"] = "50; do shell script \"x\"" },
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("must be a number", result.Error);
        Assert.Empty(mechanism.Executed);
    }

    [Fact]
    public async Task UnknownPermission_StillLetsTheMechanismDecide()
    {
        var mechanism = new FakeMechanism("fake");
        var permissions = new FakePermissions { State = PermissionStates.Unknown };
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mechanism }),
            new FakeChecks(),
            permissions: permissions);

        var step = Step("press");
        step.Permission = "automation";

        var result = await runner.RunAsync(Recipe(step), null, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Single(mechanism.Executed);
    }
}
