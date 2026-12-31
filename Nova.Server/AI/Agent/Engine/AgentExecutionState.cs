using System.Text.Json;
using Nova.Core.Computer;
using Nova.Server.Knowledge.Applications;

namespace Nova.Server.AI.Agent.Engine;

public enum AgentPhase
{
    Initializing,
    ActivatingSubgoal,
    Observing,
    Planning,
    Gating,
    Acting,
    Verifying,
    Recovering,
    Terminated
}

public enum TerminationReason
{
    None,
    Completed,
    /// <summary>Target is ambiguous or the user must decide. Nothing was guessed.</summary>
    NeedsClarification,
    /// <summary>A consequential action needs explicit user confirmation.</summary>
    NeedsConfirmation,
    /// <summary>An action was executed once, but the UI never proved the outcome. It was not repeated.</summary>
    OutcomeUnconfirmed,
    RecoveryExhausted,
    StepLimitReached,
    PlannerOutputInvalid,
    PlanParseFailed,
    ObservationUnavailable,
    /// <summary>Something outside the planner stopped the run (device offline, app not installed, device timeout).</summary>
    Blocked
}

/// <summary>Semantic status of a subgoal. Distinct from whether a command succeeded.</summary>
public enum SubgoalStatus
{
    Pending,
    Active,
    /// <summary>Proven by a fresh accessibility observation.</summary>
    Completed,
    /// <summary>Actions ran but no observable postcondition was found.</summary>
    Unconfirmed,
    Failed
}

/// <summary>Result of attempting an action. Never implies the user-level goal was reached.</summary>
public enum ActionOutcome
{
    /// <summary>The device reported success.</summary>
    Succeeded,
    /// <summary>The device reported success but applied nothing (for example, an only-if-empty skip).</summary>
    SucceededNoEffect,
    Failed,
    /// <summary>Rejected by the controller; never sent to the device.</summary>
    Blocked
}

public enum FailureReason
{
    None,
    /// <summary>Selector matches nothing in the latest observation.</summary>
    SelectorNotGrounded,
    /// <summary>Selector matches several distinct elements.</summary>
    SelectorAmbiguous,
    /// <summary>Device found no matching element at execution time.</summary>
    TargetNotFound,
    /// <summary>Device found the element but the OS rejected the action (effect unknown).</summary>
    ActionRejected,
    DeviceTimeout,
    DeviceError,
    FocusLost,
    InvalidAction,
    RepeatedFailure,
    RepeatedSuccess,
    NonIdempotentRepeat,
    NoProgress
}

public enum ActionRisk
{
    /// <summary>Controller-only (refresh, done).</summary>
    Meta,
    /// <summary>Idempotent movement (arrows, tab, scroll, activate app).</summary>
    Navigation,
    /// <summary>Typing or setting a field value.</summary>
    Input,
    /// <summary>Press/select of a control with no known external side effect.</summary>
    Interaction,
    /// <summary>Calls, sends, submissions, purchases, destructive operations.</summary>
    NonIdempotent
}

public sealed class ActionRecord
{
    public int Step { get; init; }
    public int SubgoalIndex { get; init; }
    public string Type { get; init; } = string.Empty;
    public string DispatchedType { get; set; } = string.Empty;
    public Dictionary<string, string> DispatchedArguments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Signature { get; init; } = string.Empty;
    /// <summary>Action family + resolved element identity (or selector text when ungrounded).</summary>
    public string TargetKey { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public ActionRisk Risk { get; init; }
    public ActionOutcome Outcome { get; set; }
    public FailureReason Failure { get; set; }
    public string Result { get; set; } = string.Empty;
    /// <summary>True when a failure does not prove the action had no effect.</summary>
    public bool EffectUnknown { get; set; }
    public DateTime AtUtc { get; init; }
    public int GenerationBefore { get; init; }
    public int GenerationAfter { get; set; }
    public string PreFingerprint { get; init; } = string.Empty;
    public string PostFingerprint { get; set; } = string.Empty;
    /// <summary>Fingerprint of the elements this selector matched when the action was gated.</summary>
    public string TargetFingerprint { get; init; } = string.Empty;
    public NovaAgentAction Action { get; init; } = new();
    /// <summary>Executions of this signature in the subgoal, including this one.</summary>
    public int Attempt { get; init; } = 1;
}

public sealed class SubgoalState
{
    public int Index { get; init; }
    public string Goal { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public string ApplicationRequest { get; init; } = string.Empty;
    public Dictionary<string, JsonElement> Inputs { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Constraints { get; init; } = new();

    public SubgoalStatus Status { get; set; } = SubgoalStatus.Pending;
    public string Evidence { get; set; } = string.Empty;

    public InstalledApplication? ResolvedApplication { get; set; }

    /// <summary>Observation taken before the first action of this subgoal.</summary>
    public ObservationIndex? Baseline { get; set; }

    /// <summary>Window/tab title and URL before this subgoal; used to prove a page actually opened.</summary>
    public NavigationSnapshot? NavigationBaseline { get; set; }

    /// <summary>Recovery events (failures, blocked proposals, invalid replies, unproven claims).</summary>
    public int RecoveryCount { get; set; }
    public int VerificationObservations { get; set; }
    public int UnprovenClaims { get; set; }
    public int NoProgressRepeats { get; set; }
}

/// <summary>
/// Everything the engine knows about one run. All transitions go through the
/// engine so a run can be reconstructed from this object and its trace.
/// </summary>
public sealed class AgentExecutionState
{
    public string OriginalGoal { get; init; } = string.Empty;
    public string DeviceId { get; init; } = string.Empty;
    public InstalledApplication? TargetApplication { get; set; }

    public List<SubgoalState> Subgoals { get; } = new();
    public int ActiveIndex { get; set; }
    public SubgoalState Active => Subgoals[ActiveIndex];

    public AgentPhase Phase { get; private set; } = AgentPhase.Initializing;

    /// <summary>Latest observation of <see cref="TargetApplication"/>.</summary>
    public ObservationIndex? Observation { get; set; }
    public int ObservationGeneration { get; set; }
    public DateTime ObservedAtUtc { get; set; }
    /// <summary>0 = small, 1 = medium, 2 = large (max 3 inspection depth tiers).</summary>
    public int CurrentInspectTier { get; set; }
    public int CurrentInspectMaxElements { get; set; }
    public int CurrentInspectMaxDepth { get; set; }
    /// <summary>null = unchecked, true = browser CDP DOM active, false = fall back to AX.</summary>
    public bool? WebDomAvailable { get; set; }

    /// <summary>Set when the configured vision model returns 404/decommissioned so we stop spending 6s capturing unanalyzable guidance storyboards in this run.</summary>
    public bool VisionModelUnavailable { get; set; }

    /// <summary>Observation taken immediately before the last executed action (for new/changed detection).</summary>
    public ObservationIndex? PreActionObservation { get; set; }

    public NovaAgentAction? LastProposed { get; set; }
    public ActionRecord? LastExecuted { get; set; }
    public List<ActionRecord> Ledger { get; } = new();

    /// <summary>Controller feedback shown to the planner on its next turn.</summary>
    public string Feedback { get; set; } = string.Empty;

    public int Step { get; set; }
    public int RecoveryCount { get; set; }
    public int ConsecutiveInvalidReplies { get; set; }
    public int ConsecutiveRefreshes { get; set; }

    /// <summary>Confirmations asked about a later subgoal while the active one is unfinished.</summary>
    public int OffTaskConfirmations { get; set; }

    /// <summary>Confirmations that claimed nothing usable is listed while the observation showed usable elements.</summary>
    public int FalsePremiseConfirmations { get; set; }

    /// <summary>Signature of the most recently blocked proposal, and how many times in a row it was blocked.</summary>
    public string LastBlockedSignature { get; set; } = string.Empty;
    public int ConsecutiveBlockedProposals { get; set; }

    public TerminationReason Termination { get; set; } = TerminationReason.None;
    public string TerminationDetail { get; set; } = string.Empty;

    public List<string> Warnings { get; } = new();
    public List<string> Trace { get; } = new();

    /// <summary>The phase the run was in when it stopped (the phase before Terminated).</summary>
    public AgentPhase StoppedIn { get; private set; } = AgentPhase.Initializing;

    public void MoveTo(AgentPhase phase)
    {
        if (phase == AgentPhase.Terminated && Phase != AgentPhase.Terminated) StoppedIn = Phase;
        Phase = phase;
    }

    public IEnumerable<ActionRecord> LedgerFor(int subgoalIndex) =>
        Ledger.Where(r => r.SubgoalIndex == subgoalIndex);

    /// <summary>Executed (device-accepted) actions, oldest first. Used by URL/new-tab helpers.</summary>
    public List<NovaAgentAction> SuccessfulActions() => Ledger
        .Where(r => r.Outcome is ActionOutcome.Succeeded or ActionOutcome.SucceededNoEffect)
        .Select(r => r.Action)
        .ToList();
}

public sealed class SubgoalSummary
{
    public int Number { get; init; }
    public string Goal { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Evidence { get; init; } = string.Empty;
}

public sealed class ActionSummary
{
    public int Step { get; init; }
    public int Subgoal { get; init; }
    public string Description { get; init; } = string.Empty;
    public string Outcome { get; init; } = string.Empty;
    public string Failure { get; init; } = string.Empty;
    public string Result { get; init; } = string.Empty;
}

/// <summary>Structured outcome of a run. <see cref="Success"/> is true only when every subgoal was verified.</summary>
public sealed class AgentRunResult
{
    public bool Success => Status == TerminationReason.Completed;
    public TerminationReason Status { get; init; }
    public string Message { get; init; } = string.Empty;
    public List<string> Candidates { get; init; } = new();
    public List<SubgoalSummary> Subgoals { get; init; } = new();
    public List<ActionSummary> Actions { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public int Steps { get; init; }
    public int Recoveries { get; init; }
    public List<string> Trace { get; init; } = new();

    /// <summary>Phase the run was in when it stopped (Observing, Planning, Acting, ...).</summary>
    public string Phase { get; init; } = string.Empty;

    /// <summary>The subgoal that was active when the run stopped, if any.</summary>
    public string? ActiveSubgoal { get; init; }

    /// <summary>The last action that was attempted (sent or blocked), described for a human.</summary>
    public string? LastAction { get; init; }

    /// <summary>Live execution context captured at the end of the run for follow-up commands.</summary>
    public string? ActiveApp { get; init; }
    public string? ActiveUrl { get; init; }
    public string? ActiveTitle { get; init; }
    public string? ActiveContact { get; init; }
}

/// <summary>Internal control-flow signal: the run must stop with this structured reason.</summary>
public sealed class AgentTerminatedException : Exception
{
    public TerminationReason Reason { get; }
    public List<string> Candidates { get; }

    public AgentTerminatedException(TerminationReason reason, string message, IEnumerable<string>? candidates = null)
        : base(message)
    {
        Reason = reason;
        Candidates = candidates?.ToList() ?? new List<string>();
    }
}

/// <summary>
/// Thrown by the compatibility <c>RunAsync</c> when a run did not complete.
/// Carries the full structured result.
/// </summary>
public sealed class AgentRunFailedException : InvalidOperationException
{
    public AgentRunResult Result { get; }

    public AgentRunFailedException(AgentRunResult result)
        : base($"[{result.Status}] {result.Message}")
    {
        Result = result;
    }
}
