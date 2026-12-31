namespace Nova.Server.Execution.Recipes;

/// <summary>
/// What one mechanism reports. Evidence is for humans and postconditions; Value is the
/// machine-readable output that a later step can bind through {{name}}.
/// </summary>
public sealed record StepResult(bool Ok, string Evidence, string? Error = null, string? Value = null)
{
    public static StepResult Success(string evidence, string? value = null) => new(true, evidence, null, value);

    public static StepResult Failure(string error, string evidence = "") => new(false, evidence, error);
}

/// <summary>One executed step, recorded for the trace and for the ledger.</summary>
public sealed class StepOutcome
{
    public string StepId { get; init; } = string.Empty;
    public string? Mechanism { get; init; }
    public string? Call { get; init; }
    public bool Ok { get; init; }
    public string Evidence { get; init; } = string.Empty;
    public string? Error { get; init; }
    public long DurationMs { get; init; }
}

/// <summary>Outcome of a whole recipe run.</summary>
public sealed class RecipeRunResult
{
    public bool Ok { get; init; }

    public string? Error { get; init; }

    public string? FailedStepId { get; init; }

    /// <summary>Zero-based position of the failed step, or -1 when nothing ran.</summary>
    public int FailedStepIndex { get; init; } = -1;

    /// <summary>
    /// Snapshot of every binding known when the run stopped. A repair uses it to resume
    /// from the failed step without replaying the steps that already succeeded.
    /// </summary>
    public Dictionary<string, string> Bindings { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set when a step asked to hand control back to the agent from a given step.</summary>
    public string? ReplanFromStepId { get; init; }

    /// <summary>Set when a step needs reasoning; the agent runs this sub-intent and resumes.</summary>
    public string? AgentGoal { get; init; }

    public TimeSpan Duration { get; init; }

    public List<StepOutcome> Trace { get; init; } = new();

    public static RecipeRunResult Success(
        TimeSpan duration,
        List<StepOutcome> trace,
        IReadOnlyDictionary<string, string>? bindings = null) =>
        new() { Ok = true, Duration = duration, Trace = trace, Bindings = Snapshot(bindings) };

    public static RecipeRunResult Failure(
        string error,
        TimeSpan duration,
        List<StepOutcome> trace,
        string? failedStepId = null,
        int failedStepIndex = -1,
        IReadOnlyDictionary<string, string>? bindings = null) =>
        new()
        {
            Error = error,
            Duration = duration,
            Trace = trace,
            FailedStepId = failedStepId,
            FailedStepIndex = failedStepIndex,
            Bindings = Snapshot(bindings)
        };

    public static RecipeRunResult NeedsAgent(
        string stepId,
        string goal,
        TimeSpan duration,
        List<StepOutcome> trace,
        int failedStepIndex = -1,
        IReadOnlyDictionary<string, string>? bindings = null) =>
        new()
        {
            AgentGoal = goal,
            Duration = duration,
            Trace = trace,
            FailedStepId = stepId,
            FailedStepIndex = failedStepIndex,
            Bindings = Snapshot(bindings)
        };

    public static RecipeRunResult NeedsReplan(
        string stepId,
        string reason,
        TimeSpan duration,
        List<StepOutcome> trace,
        int failedStepIndex = -1,
        IReadOnlyDictionary<string, string>? bindings = null) =>
        new()
        {
            ReplanFromStepId = stepId,
            Error = reason,
            Duration = duration,
            Trace = trace,
            FailedStepId = stepId,
            FailedStepIndex = failedStepIndex,
            Bindings = Snapshot(bindings)
        };

    private static Dictionary<string, string> Snapshot(IReadOnlyDictionary<string, string>? bindings) =>
        bindings is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(bindings, StringComparer.OrdinalIgnoreCase);
}
