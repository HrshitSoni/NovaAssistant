using Nova.Server.AI.Agent;
using Nova.Server.Execution.Routing;

namespace Nova.Server.Execution.Recipes;

/// <summary>What happened when a command was offered to the capability layer.</summary>
public sealed class CapabilityOutcome
{
    public bool Matched { get; init; }

    public bool Ok { get; init; }

    /// <summary>True when the recipe left observable evidence that its outcome happened.</summary>
    public bool Verified { get; init; }

    /// <summary>Completed | CompletedUnverified | NeedsConfirmation | NeedsArguments | Failed.</summary>
    public string Status { get; init; } = "Failed";

    public string Message { get; init; } = string.Empty;

    public string? RecipeId { get; init; }

    public IReadOnlyDictionary<string, string> Arguments { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public RecipeRunResult? Run { get; init; }

    public RouteDecision? Decision { get; init; }

    /// <summary>True when a failed step was fixed and retried successfully.</summary>
    public bool Repaired { get; init; }

    public string? RepairSummary { get; init; }

    public static CapabilityOutcome NoMatch(RouteDecision decision) => new()
    {
        Matched = false,
        Status = "Failed",
        Message = decision.Reason ?? "no capability matched",
        Decision = decision
    };

    public static CapabilityOutcome NeedsArguments(RouteDecision decision, string message) => new()
    {
        Matched = true,
        Status = "NeedsArguments",
        Message = message,
        RecipeId = decision.Recipe!.Id,
        Arguments = decision.Arguments,
        Decision = decision
    };

    public static CapabilityOutcome NeedsConfirmation(RouteDecision decision, string message) => new()
    {
        Matched = true,
        Status = "NeedsConfirmation",
        Message = message,
        RecipeId = decision.Recipe!.Id,
        Arguments = decision.Arguments,
        Decision = decision
    };

    public static CapabilityOutcome Finished(
        RouteDecision decision,
        RecipeRunResult run,
        bool repaired = false,
        string? repairSummary = null,
        RecipeDefinition? executedRecipe = null)
    {
        var recipe = executedRecipe ?? decision.Recipe!;
        var hasOutcomeCheck = recipe.Post.Count > 0 || recipe.Steps.Any(step => step.Post is not null);
        var verified = run.Ok && !recipe.Unverifiable && hasOutcomeCheck;

        var directOutput = run.Ok
            ? run.Trace.LastOrDefault(s =>
                string.Equals(s.Mechanism, "search", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Mechanism, "math", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Mechanism, "reason", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Mechanism, "workspace", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Mechanism, "draft", StringComparison.OrdinalIgnoreCase))?.Evidence
            : null;
        if (run.Ok && string.IsNullOrWhiteSpace(directOutput))
            directOutput = TryFormatSavedFileEvidence(recipe.Title, run.Trace);

        return new CapabilityOutcome
        {
            Matched = true,
            Ok = run.Ok,
            Verified = verified,
            Status = run.Ok ? (verified ? "Completed" : "CompletedUnverified") : "Failed",
            Message = run.Ok
                ? verified
                    ? !string.IsNullOrWhiteSpace(directOutput) ? directOutput : $"{recipe.Title} completed."
                    : $"{recipe.Title} ran, but Nova could not verify the outcome from this recipe."
                : run.Error ?? "the recipe failed",
            RecipeId = recipe.Id,
            Arguments = decision.Arguments,
            Run = run,
            Decision = decision,
            Repaired = repaired,
            RepairSummary = repairSummary
        };
    }

    private static string? TryFormatSavedFileEvidence(string title, IReadOnlyList<StepOutcome> trace)
    {
        var last = trace.LastOrDefault(s => s.Ok && !string.IsNullOrWhiteSpace(s.Evidence))?.Evidence?.Trim();
        if (string.IsNullOrWhiteSpace(last) || !last.StartsWith('{')) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(last);
            var root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                root.TryGetProperty("path", out var p) &&
                p.ValueKind == System.Text.Json.JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(p.GetString()))
            {
                var path = p.GetString()!;
                if (root.TryGetProperty("durationSeconds", out var d) && d.TryGetDouble(out var secs) && secs > 0)
                    return $"{title} completed ({secs:0.#}s). Saved to: {path}";
                return $"{title} completed. Saved to: {path}";
            }
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }
}

/// <summary>
/// The new happy path: route to a declared capability, run it, record the trace.
/// It refuses to guess: a missing argument or an unconfirmed irreversible action is a
/// result, not something to work around.
/// </summary>
public sealed class CapabilityService
{
    /// <summary>How many different corrected methods the repair may propose for a step.</summary>
    private const int MaxRepairAttempts = 3;

    /// <summary>How many times one corrected method may be executed before moving on.</summary>
    private const int MaxExecutionRetries = 3;

    private readonly IRecipeStore _recipes;
    private readonly CapabilityRouter _router;
    private readonly RecipeRunner _runner;
    private readonly ITraceStore _traces;
    private readonly IRecipeRepairService _repair;
    private readonly RecipeLearningService? _learning;

    public CapabilityService(
        IRecipeStore recipes,
        CapabilityRouter router,
        RecipeRunner runner,
        ITraceStore traces,
        IRecipeRepairService? repair = null,
        RecipeLearningService? learning = null)
    {
        _recipes = recipes;
        _router = router;
        _runner = runner;
        _traces = traces;
        _repair = repair ?? new NoopRecipeRepairService();
        _learning = learning;
    }

    public async Task<RouteDecision> RouteAsync(string goal, CancellationToken cancellationToken)
    {
        var recipes = await _recipes.ListAsync(cancellationToken);
        return await _router.RouteAsync(goal, recipes, cancellationToken);
    }

    public async Task<CapabilityOutcome> ExecuteAsync(
        NovaAgentRequest request,
        CancellationToken cancellationToken)
    {
        var decision = await RouteAsync(request.Goal, cancellationToken);

        if (!decision.Matched) return CapabilityOutcome.NoMatch(decision);

        return await ExecuteDecisionAsync(decision, request, cancellationToken);
    }

    public async Task<CapabilityOutcome> ExecuteDecisionAsync(
        RouteDecision decision,
        NovaAgentRequest request,
        CancellationToken cancellationToken)
    {
        if (!decision.Matched) return CapabilityOutcome.NoMatch(decision);

        if (decision.Missing.Count > 0)
            return CapabilityOutcome.NeedsArguments(
                decision,
                $"'{decision.Recipe!.Title}' needs {string.Join(", ", decision.Missing)}.");

        var recipe = decision.Recipe!;

        if (recipe.Risk == RiskLevels.Irreversible && !request.Confirm)
            return CapabilityOutcome.NeedsConfirmation(
                decision,
                $"'{recipe.Title}' cannot be undone. Re-run with confirm to proceed.");

        var bindings = new RecipeBindings(decision.Arguments);
        bindings.Set("deviceId", request.DeviceId ?? string.Empty);

        // Irreversible recipes are never repaired automatically, because a wrong retry
        // there cannot be undone.
        var execution = recipe.Risk == RiskLevels.Irreversible
            ? new Execution(await _runner.RunAsync(recipe, bindings.Values, cancellationToken), recipe, false, null)
            : await RunWithRepairAsync(recipe, bindings, request.DeviceId, cancellationToken);

        var run = execution.Run;

        var recorded = execution.Recipe.Bind(bindings);
        await _traces.RecordAsync(
            new RecipeTrace
            {
                RecipeId = recipe.Id,
                At = DateTime.UtcNow,
                Ok = run.Ok,
                DurationMs = (long)run.Duration.TotalMilliseconds,
                Recipe = recorded,
                Steps = run.Trace
            },
            cancellationToken);

        // Learning is a side effect of a successful run, never a reason to fail it.
        // A learned recipe is saved as a draft, so the router will not offer it until
        // a human promotes it.
        if (run.Ok && _learning is not null)
        {
            try
            {
                if (await _recipes.GetAsync(recipe.Id + ".learned", cancellationToken) is null)
                    await _learning.TryPromoteAsync(recipe.Id, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"Recipe learning failed for '{recipe.Id}': {ex.Message}");
            }
        }

        return CapabilityOutcome.Finished(
            decision,
            run,
            execution.Repaired,
            execution.Summary,
            execution.Recipe);
    }

    /// <summary>
    /// Runs the recipe, then tries to fix the first step that failed. Each repair attempt
    /// proposes a corrected execution method; each method gets a bounded number of execution
    /// retries. A retry resumes from the failed step, so steps that already succeeded are
    /// never replayed.
    /// </summary>
    private async Task<Execution> RunWithRepairAsync(
        RecipeDefinition recipe,
        RecipeBindings bindings,
        string? deviceId,
        CancellationToken cancellationToken)
    {
        var run = await _runner.RunAsync(recipe, bindings.Values, cancellationToken);
        if (run.Ok || run.FailedStepIndex < 0 || string.IsNullOrWhiteSpace(deviceId))
            return new Execution(run, recipe, false, null);

        var current = recipe;
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var summaries = new List<string>();
        var repaired = false;

        for (var attempt = 0; attempt < MaxRepairAttempts && !run.Ok; attempt++)
        {
            var failedIndex = run.FailedStepIndex;
            if (failedIndex < 0 || failedIndex >= current.Steps.Count) break;

            // A step that can duplicate or toggle a real effect is never retried. The
            // command may have partially applied even though it reported failure.
            if (!current.Steps[failedIndex].Idempotent)
            {
                summaries.Add($"'{current.Steps[failedIndex].Id}' is not idempotent; it was not retried.");
                break;
            }

            var candidates = await _repair.FindCandidatesAsync(
                current,
                run,
                run.Bindings,
                deviceId,
                cancellationToken);

            // Skip methods already tried for this step, so a later attempt is genuinely new.
            var candidate = candidates.FirstOrDefault(item =>
                tried.Add($"{failedIndex}:{item.Key}"));
            if (candidate is null) break;

            summaries.Add(candidate.Summary);

            var patched = CloneWithStep(current, failedIndex, candidate.Step);

            for (var retry = 0; retry < MaxExecutionRetries; retry++)
            {
                // Replay only from the failed step. The trace before it is carried over
                // verbatim, so the earlier steps keep their outcomes and bindings.
                var prior = run.Trace.Take(failedIndex).ToList();
                var resumed = await _runner.ResumeAsync(
                    patched,
                    run.Bindings,
                    failedIndex,
                    prior,
                    cancellationToken);

                run = resumed;
                if (run.Ok)
                {
                    repaired = true;
                    current = patched;
                    break;
                }

                // A different step failed: stop retrying this method and let the next
                // repair attempt inspect the new failure.
                if (run.FailedStepIndex != failedIndex)
                {
                    current = patched;
                    break;
                }
            }
        }

        return new Execution(
            run,
            current,
            repaired,
            summaries.Count == 0 ? null : string.Join("; ", summaries));
    }

    private static RecipeDefinition CloneWithStep(
        RecipeDefinition recipe,
        int index,
        RecipeStep step)
    {
        var steps = new List<RecipeStep>(recipe.Steps) { [index] = step };

        return new RecipeDefinition
        {
            SchemaVersion = recipe.SchemaVersion,
            Id = recipe.Id,
            Title = recipe.Title,
            App = recipe.App,
            Risk = recipe.Risk,
            Draft = recipe.Draft,
            Unverifiable = recipe.Unverifiable,
            Origin = recipe.Origin,
            Params = recipe.Params,
            Pre = recipe.Pre,
            Steps = steps,
            Post = recipe.Post,
            Stats = recipe.Stats
        };
    }

    private sealed record Execution(
        RecipeRunResult Run,
        RecipeDefinition Recipe,
        bool Repaired,
        string? Summary);
}
