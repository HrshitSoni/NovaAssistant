using System.Globalization;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// Tunable limits for the execution engine. The prompt sizes are kept small so one step fits
/// a free cloud tier (Groq); appsettings.json sets the budget.
/// </summary>
public sealed class AgentOptions
{
    /// <summary>Context window of the model. Raise it only if the provider allows a larger prompt.</summary>
    public int PlannerContextTokens { get; set; } = 4096;

    /// <summary>Tokens kept free for the planner's JSON reply.</summary>
    public int PlannerReservedResponseTokens { get; set; } = 400;

    /// <summary>Conservative characters-per-token estimate for JSON-heavy prompts.</summary>
    public double CharsPerToken { get; set; } = 2.8;

    /// <summary>Upper bound for system prompt + user message, in characters.</summary>
    public int MaxPromptChars =>
        (int)((PlannerContextTokens - PlannerReservedResponseTokens) * CharsPerToken);

    /// <summary>Elements requested from the inspector for a normal observation.</summary>
    public int InspectMaxElements { get; set; } = 120;

    /// <summary>
    /// Hard cap on elements described to the planner. Keeps the prompt (and therefore the
    /// tokens counted against a free tier's per-minute limit) bounded even when the compact
    /// element encoding leaves spare characters in the budget.
    /// </summary>
    public int PlannerMaxElements { get; set; } = 25;

    /// <summary>
    /// Elements requested when a normal observation was truncated and an
    /// explicit user-provided entity is not visible in it (tier 2: medium).
    /// </summary>
    public int InspectEscalatedMaxElements { get; set; } = 250;

    /// <summary>Elements requested at tier 3 (large) when medium still misses the target.</summary>
    public int InspectLargeMaxElements { get; set; } = 500;

    /// <summary>
    /// Depth requested from the inspector at tier 1 (small).
    /// </summary>
    public int InspectMaxDepth { get; set; } = 12;

    /// <summary>Depth requested at tier 2 (medium) when small depth misses the target.</summary>
    public int InspectMediumDepth { get; set; } = 20;

    /// <summary>Depth requested at tier 3 (large) when medium depth still misses the target (e.g. deep web DOMs).</summary>
    public int InspectLargeDepth { get; set; } = 32;

    /// <summary>Failures + blocked proposals + invalid replies tolerated per subgoal.</summary>
    public int MaxRecoveryPerSubgoal { get; set; } = 4;

    /// <summary>Recovery events tolerated across the whole run.</summary>
    public int MaxRecoveryPerRun { get; set; } = 10;

    /// <summary>Consecutive unparseable planner replies tolerated.</summary>
    public int MaxConsecutiveInvalidReplies { get; set; } = 2;

    /// <summary>Maximum safe actions accepted in one planner batch turn (default 3).</summary>
    public int MaxBatchActions { get; set; } = 3;

    /// <summary>Total executions of one canonical action per subgoal (first try + permitted retries).</summary>
    public int MaxExecutionsPerSignature { get; set; } = 2;

    /// <summary>
    /// Read-only observations allowed while waiting for a delayed UI transition
    /// after a side-effecting action. No action is re-sent during these.
    /// </summary>
    public int MaxVerificationObservations { get; set; } = 8;

    public TimeSpan PostActionDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan VerificationDelay { get; set; } = TimeSpan.FromMilliseconds(850);

    /// <summary>Poll interval while waiting for the UI/DOM observation to stabilize.</summary>
    public TimeSpan StablePollInterval { get; set; } = TimeSpan.FromMilliseconds(120);

    /// <summary>Maximum wait for an observation to stabilize before proceeding with the latest tree.</summary>
    public TimeSpan StableWaitTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Time allowed for a just-opened application to draw a window and expose its AX tree.
    /// Without it, the first observation after a cold launch can return an empty tree.
    /// </summary>
    public TimeSpan AppLaunchSettleDelay { get; set; } = TimeSpan.FromMilliseconds(1200);

    /// <summary>Injectable delay so tests run instantly.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } =
        (span, token) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, token);

    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Optional sink for diagnostic lines (in addition to the console).</summary>
    public Action<string>? LogSink { get; set; }

    /// <summary>Optional override for tests: returns the OS default HTTPS browser's bundle id.</summary>
    public Func<string?>? DefaultBrowserBundleId { get; set; }

    /// <summary>
    /// Reads one property per configuration key under "Agent:" (env: Agent__Key).
    /// Missing or unparseable values keep the default, so an empty section changes nothing.
    /// </summary>
    public static AgentOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new AgentOptions();
        var section = configuration?.GetSection("Agent");
        if (section is null || !section.Exists()) return options;

        int Int(string key, int current) =>
            int.TryParse(section[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0
                ? v
                : current;

        double Double(string key, double current) =>
            double.TryParse(section[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0
                ? v
                : current;

        TimeSpan Span(string key, TimeSpan current) =>
            TimeSpan.TryParse(section[key], CultureInfo.InvariantCulture, out var v) && v >= TimeSpan.Zero
                ? v
                : current;

        options.PlannerContextTokens = Int(nameof(PlannerContextTokens), options.PlannerContextTokens);
        options.PlannerReservedResponseTokens = Int(nameof(PlannerReservedResponseTokens), options.PlannerReservedResponseTokens);
        options.CharsPerToken = Double(nameof(CharsPerToken), options.CharsPerToken);
        options.InspectMaxElements = Int(nameof(InspectMaxElements), options.InspectMaxElements);
        options.PlannerMaxElements = Int(nameof(PlannerMaxElements), options.PlannerMaxElements);
        options.InspectEscalatedMaxElements = Int(nameof(InspectEscalatedMaxElements), options.InspectEscalatedMaxElements);
        options.InspectLargeMaxElements = Int(nameof(InspectLargeMaxElements), options.InspectLargeMaxElements);
        options.InspectMaxDepth = Int(nameof(InspectMaxDepth), options.InspectMaxDepth);
        options.InspectMediumDepth = Int(nameof(InspectMediumDepth), options.InspectMediumDepth);
        options.InspectLargeDepth = Int(nameof(InspectLargeDepth), options.InspectLargeDepth);
        options.MaxRecoveryPerSubgoal = Int(nameof(MaxRecoveryPerSubgoal), options.MaxRecoveryPerSubgoal);
        options.MaxRecoveryPerRun = Int(nameof(MaxRecoveryPerRun), options.MaxRecoveryPerRun);
        options.MaxConsecutiveInvalidReplies = Int(nameof(MaxConsecutiveInvalidReplies), options.MaxConsecutiveInvalidReplies);
        options.MaxBatchActions = Int(nameof(MaxBatchActions), options.MaxBatchActions);
        options.MaxExecutionsPerSignature = Int(nameof(MaxExecutionsPerSignature), options.MaxExecutionsPerSignature);
        options.MaxVerificationObservations = Int(nameof(MaxVerificationObservations), options.MaxVerificationObservations);
        options.PostActionDelay = Span(nameof(PostActionDelay), options.PostActionDelay);
        options.VerificationDelay = Span(nameof(VerificationDelay), options.VerificationDelay);
        options.StablePollInterval = Span(nameof(StablePollInterval), options.StablePollInterval);
        options.StableWaitTimeout = Span(nameof(StableWaitTimeout), options.StableWaitTimeout);
        options.AppLaunchSettleDelay = Span(nameof(AppLaunchSettleDelay), options.AppLaunchSettleDelay);

        return options;
    }
}
