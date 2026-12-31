using System.Diagnostics;
using System.Globalization;

namespace Nova.Server.Execution.Recipes;

/// <summary>
/// Executes a recipe step by step. It has no model, no app knowledge and no phases:
/// preconditions, mechanism, postcondition, next. Everything that needs judgement is
/// either declared in the recipe or handed back through <see cref="RecipeRunResult"/>.
/// </summary>
public sealed class RecipeRunner
{
    private const int MaxCallDepth = 4;

    private readonly MechanismRegistry _mechanisms;
    private readonly IRecipeCheckEvaluator _checks;
    private readonly Func<string, CancellationToken, Task<RecipeDefinition?>> _resolveRecipe;
    private readonly IPermissionService _permissions;

    public RecipeRunner(
        MechanismRegistry mechanisms,
        IRecipeCheckEvaluator checks,
        Func<string, CancellationToken, Task<RecipeDefinition?>>? resolveRecipe = null,
        IPermissionService? permissions = null)
    {
        _mechanisms = mechanisms;
        _checks = checks;
        _resolveRecipe = resolveRecipe ?? ((_, _) => Task.FromResult<RecipeDefinition?>(null));
        _permissions = permissions ?? new NoopPermissionService();
    }

    public Task<RecipeRunResult> RunAsync(
        RecipeDefinition recipe,
        IReadOnlyDictionary<string, string>? arguments,
        CancellationToken cancellationToken) =>
        RunCoreAsync(recipe, new RecipeBindings(arguments), 0, 0, null, cancellationToken);

    /// <summary>
    /// Continues a failed run from <paramref name="startIndex"/> without replaying the
    /// steps that already succeeded. <paramref name="priorTrace"/> is the trace recorded
    /// before the failed step, and <paramref name="bindings"/> is its binding snapshot.
    /// </summary>
    public Task<RecipeRunResult> ResumeAsync(
        RecipeDefinition recipe,
        IReadOnlyDictionary<string, string> bindings,
        int startIndex,
        IReadOnlyList<StepOutcome> priorTrace,
        CancellationToken cancellationToken) =>
        RunCoreAsync(
            recipe,
            new RecipeBindings(bindings),
            0,
            Math.Clamp(startIndex, 0, recipe.Steps.Count),
            priorTrace,
            cancellationToken);

    private async Task<RecipeRunResult> RunCoreAsync(
        RecipeDefinition recipe,
        RecipeBindings bindings,
        int depth,
        int startIndex,
        IReadOnlyList<StepOutcome>? priorTrace,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var trace = priorTrace is null ? new List<StepOutcome>() : new List<StepOutcome>(priorTrace);
        var priorMilliseconds = trace.Sum(outcome => outcome.DurationMs);

        // A resumed run keeps the bindings (and therefore the defaults) from the earlier
        // segment. Only a fresh run validates inputs and preconditions.
        if (startIndex == 0)
        {
            // Defaults are applied before validation, so an omitted optional parameter reads as set
            // (including explicit empty defaults like "" so {{slot}} placeholders resolve cleanly).
            foreach (var parameter in recipe.Params)
                if (!bindings.TryGet(parameter.Name, out _) &&
                    parameter.Default is not null &&
                    (!parameter.Required || !string.IsNullOrWhiteSpace(parameter.Default)))
                    bindings.Set(parameter.Name, parameter.Default);

            var missing = recipe.Params
                .Where(p => p.Required && !bindings.TryGet(p.Name, out _))
                .Select(p => p.Name)
                .ToList();

            if (missing.Count > 0)
                return RecipeRunResult.Failure(
                    $"missing required parameter(s): {string.Join(", ", missing)}",
                    stopwatch.Elapsed,
                    trace,
                    bindings: bindings.Values);

            // A declared number is validated here, so a value such as "50; do shell script ..."
            // cannot be pasted into an unquoted AppleScript expression.
            foreach (var parameter in recipe.Params.Where(p => p.Type.Equals("number", StringComparison.OrdinalIgnoreCase)))
            {
                if (!bindings.TryGet(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value)) continue;
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    return RecipeRunResult.Failure(
                        $"parameter '{parameter.Name}' must be a number, saw '{value}'",
                        stopwatch.Elapsed,
                        trace,
                        bindings: bindings.Values);
            }

            foreach (var precondition in recipe.Pre)
            {
                var check = precondition.Bind(bindings);
                var result = await _checks.EvaluateAsync(check, bindings, cancellationToken);
                if (!result.Ok)
                    return RecipeRunResult.Failure(
                        $"precondition '{precondition.Check}' failed: {result.Error}",
                        stopwatch.Elapsed,
                        trace,
                        bindings: bindings.Values);
            }
        }

        for (var index = startIndex; index < recipe.Steps.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var definition = recipe.Steps[index];
            var step = string.Equals(definition.Mechanism, "applescript", StringComparison.OrdinalIgnoreCase)
                ? definition.Bind(bindings, escapeAppleScript: true)
                : definition.Bind(bindings);
            var stepId = string.IsNullOrWhiteSpace(step.Id) ? $"step{index + 1}" : step.Id;
            var stepStopwatch = Stopwatch.StartNew();

            // Declared permissions are checked before the step runs. Undecided ones trigger
            // the macOS prompt; denied ones fail fast with the exact Settings pane instead
            // of hanging until the step timeout.
            if (!string.IsNullOrWhiteSpace(step.Permission))
            {
                var permission = await _permissions.EnsureAsync(
                    step.Permission!,
                    step.Target,
                    cancellationToken);

                if (permission.State is PermissionStates.Denied or PermissionStates.NeedsConsent)
                {
                    var error = DescribePermission(step.Permission!, permission);
                    trace.Add(Outcome(stepId, step, false, permission.Message, error, stepStopwatch));
                    return RecipeRunResult.Failure(
                        error,
                        Total(stopwatch, priorMilliseconds),
                        trace,
                        stepId,
                        index,
                        bindings.Values);
                }
            }

            // A step that needs judgement hands the run back with a sub-intent. The agent
            // executes it, then resumes the recipe at the next step.
            if (string.Equals(step.Mechanism, "agent", StringComparison.OrdinalIgnoreCase))
            {
                var goal = StepArguments.Get(step, "goal") ?? step.Op ?? string.Empty;
                trace.Add(Outcome(stepId, step, false, string.Empty, "reasoning required", stepStopwatch));
                return RecipeRunResult.NeedsAgent(
                    stepId,
                    goal,
                    Total(stopwatch, priorMilliseconds),
                    trace,
                    index,
                    bindings.Values);
            }

            var result = !string.IsNullOrWhiteSpace(step.Call)
                ? await RunSubRecipeAsync(step, bindings, depth, cancellationToken)
                : await RunMechanismAsync(step, bindings, stepId, cancellationToken);

            if (result.Ok && step.Post is not null)
            {
                var post = step.Post.Bind(bindings);
                var postResult = await _checks.EvaluateAsync(post, bindings, cancellationToken);
                if (!postResult.Ok)
                    result = StepResult.Failure(
                        $"postcondition '{post.Check}' failed: {postResult.Error}",
                        result.Evidence);
            }

            if (result.Ok && !string.IsNullOrWhiteSpace(step.Output))
            {
                var produced = result.Value ?? result.Evidence;
                if (!string.IsNullOrWhiteSpace(produced)) bindings.Set(step.Output, produced);
            }

            trace.Add(Outcome(stepId, step, result.Ok, result.Evidence, result.Error, stepStopwatch));

            if (result.Ok) continue;

            var action = string.IsNullOrWhiteSpace(step.OnFail) ? OnFailActions.Abort : step.OnFail;
            if (step.Critical) action = OnFailActions.Abort;

            switch (action)
            {
                case OnFailActions.Skip:
                    continue;

                case OnFailActions.Replan:
                case OnFailActions.AxFallback:
                    return RecipeRunResult.NeedsReplan(
                        stepId,
                        result.Error ?? "step failed",
                        Total(stopwatch, priorMilliseconds),
                        trace,
                        index,
                        bindings.Values);

                default:
                    return RecipeRunResult.Failure(
                        result.Error ?? $"step '{stepId}' failed",
                        Total(stopwatch, priorMilliseconds),
                        trace,
                        stepId,
                        index,
                        bindings.Values);
            }
        }

        foreach (var postcondition in recipe.Post)
        {
            var check = postcondition.Bind(bindings);
            var result = await _checks.EvaluateAsync(check, bindings, cancellationToken);
            if (!result.Ok)
                return RecipeRunResult.Failure(
                    $"postcondition '{postcondition.Check}' failed: {result.Error}",
                    Total(stopwatch, priorMilliseconds),
                    trace,
                    bindings: bindings.Values);
        }

        return RecipeRunResult.Success(
            Total(stopwatch, priorMilliseconds),
            trace,
            bindings.Values);
    }

    private async Task<StepResult> RunMechanismAsync(
        RecipeStep step,
        RecipeBindings bindings,
        string stepId,
        CancellationToken cancellationToken)
    {
        var mechanism = _mechanisms.Find(step);
        return mechanism is null
            ? StepResult.Failure($"unknown mechanism '{step.Mechanism}' for step '{stepId}'")
            : await mechanism.ExecuteAsync(step, bindings, cancellationToken);
    }

    private async Task<StepResult> RunSubRecipeAsync(
        RecipeStep step,
        RecipeBindings bindings,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth >= MaxCallDepth)
            return StepResult.Failure($"recipe nesting exceeded {MaxCallDepth} levels at '{step.Call}'");

        var subRecipe = await _resolveRecipe(step.Call!, cancellationToken);
        if (subRecipe is null)
            return StepResult.Failure($"unknown recipe '{step.Call}'");

        var run = await RunCoreAsync(
            subRecipe,
            bindings.Merge(step.Args),
            depth + 1,
            0,
            null,
            cancellationToken);

        return run.Ok
            ? StepResult.Success($"recipe '{step.Call}' ok")
            : StepResult.Failure(run.Error ?? $"recipe '{step.Call}' failed");
    }

    private static TimeSpan Total(Stopwatch stopwatch, long priorMilliseconds) =>
        TimeSpan.FromMilliseconds(priorMilliseconds + stopwatch.ElapsedMilliseconds);

    private static StepOutcome Outcome(
        string id,
        RecipeStep step,
        bool ok,
        string evidence,
        string? error,
        Stopwatch watch) => new()
    {
        StepId = id,
        Mechanism = step.Mechanism,
        Call = step.Call,
        Ok = ok,
        Evidence = evidence,
        Error = error,
        DurationMs = watch.ElapsedMilliseconds
    };

    private static string DescribePermission(string kind, PermissionResult permission)
    {
        var pane = kind.ToLowerInvariant() switch
        {
            "automation" => "Automation",
            "screen-recording" or "screen" => "Screen Recording",
            "accessibility" or "ax" => "Accessibility",
            _ => kind
        };

        return permission.State == PermissionStates.NeedsConsent
            ? permission.Message
            : $"{permission.Message} macOS will not ask again after a denial: open " +
              $"System Settings > Privacy & Security > {pane}, enable it for the app " +
              "running Nova, then run the command again.";
    }
}
