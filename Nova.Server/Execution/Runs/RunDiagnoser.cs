using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Runs;

/// <summary>
/// Builds the structured diagnosis and the one-sentence summary for every kind of run.
/// The rules are generic: they look at the status, the phase and the failure text, never at
/// a particular app.
/// </summary>
public static class RunDiagnoser
{
    public static RunDiagnosis FromRecipe(CapabilityOutcome outcome)
    {
        var recipe = outcome.Decision?.Recipe;
        var title = recipe?.Title ?? outcome.RecipeId ?? "the recipe";
        var trace = outcome.Run?.Trace ?? new List<StepOutcome>();
        var last = trace.LastOrDefault();
        var lastAction = last is null
            ? null
            : $"step '{last.StepId}' ({last.Mechanism ?? last.Call ?? "step"}) " +
              (last.Ok ? "ok" : "failed") +
              (string.IsNullOrWhiteSpace(last.Error) ? string.Empty : ": " + FailureText.OneLine(last.Error, 160));

        var diagnosis = new RunDiagnosis
        {
            ActiveSubgoal = title,
            LastAction = lastAction,
            Verification = outcome.Verified ? "verified" : outcome.Ok ? "unverified" : outcome.Run is null ? "not-run" : "failed"
        };

        switch (outcome.Status)
        {
            case "Completed":
                diagnosis.Phase = "done";
                diagnosis.NextSafeOption = "Nothing to do.";
                break;
            case "CompletedUnverified":
                diagnosis.Phase = "verifying";
                diagnosis.BlockedReason = $"'{title}' has no observable check, so Nova cannot prove it worked.";
                diagnosis.NextSafeOption = "Check the result yourself. Do not re-run unless it clearly did not happen, because the step may repeat its effect.";
                break;
            case "NeedsArguments":
                diagnosis.Phase = "routing";
                diagnosis.BlockedReason = FailureText.OneLine(outcome.Message);
                diagnosis.NextSafeOption = "Run the command again and include the missing value in your own words.";
                break;
            case "NeedsConfirmation":
                diagnosis.Phase = "routing";
                diagnosis.BlockedReason = FailureText.OneLine(outcome.Message);
                diagnosis.NextSafeOption = "If you really want this, run it again with confirm (nova \"...\" -y).";
                break;
            default:
            {
                var error = FailureText.OneLine(outcome.Run?.Error ?? outcome.Message);
                diagnosis.Phase = error.StartsWith("postcondition", StringComparison.OrdinalIgnoreCase) ? "verifying" : "executing";
                diagnosis.BlockedReason = error.Length == 0 ? "the recipe failed" : error;
                var failedStep = recipe?.Steps.FirstOrDefault(step =>
                    string.Equals(step.Id, outcome.Run?.FailedStepId, StringComparison.OrdinalIgnoreCase));
                diagnosis.NextSafeOption = NextFromText(error)
                    ?? (failedStep is { Idempotent: false }
                        ? $"Step '{failedStep.Id}' can repeat a real effect, so Nova did not retry it. Check whether it already happened before you run it again."
                        : "Fix the cause above, then run the command again.");
                break;
            }
        }

        return diagnosis;
    }

    public static RunDiagnosis FromAgent(AgentRunResult result)
    {
        var diagnosis = new RunDiagnosis
        {
            Phase = AgentPhaseName(result.Phase),
            ActiveSubgoal = result.ActiveSubgoal,
            LastAction = result.LastAction,
            RecoveryCount = result.Recoveries,
            Verification = result.Success ? "verified" :
                result.Status == TerminationReason.OutcomeUnconfirmed ? "unverified" :
                result.Actions.Count == 0 ? "not-run" : "failed"
        };

        if (result.Success)
        {
            diagnosis.Phase = "done";
            diagnosis.NextSafeOption = "Nothing to do.";
            return diagnosis;
        }

        var reason = FailureText.OneLine(result.Message);
        diagnosis.BlockedReason = reason.Length == 0 ? result.Status.ToString() : reason;
        var sub = string.IsNullOrWhiteSpace(result.ActiveSubgoal) ? "the current step" : $"'{result.ActiveSubgoal}'";

        diagnosis.NextSafeOption = NextFromText(reason) ?? result.Status switch
        {
            TerminationReason.NeedsClarification =>
                result.Candidates.Count > 0
                    ? $"Say which one you mean ({string.Join(", ", result.Candidates.Take(4))}) and run again."
                    : "Make the request more specific and run again.",
            TerminationReason.NeedsConfirmation => "If you really want this, run it again with confirm (nova \"...\" -y).",
            TerminationReason.OutcomeUnconfirmed =>
                $"An action for {sub} was sent once and was not repeated. Check the app before running again.",
            TerminationReason.PlanParseFailed => "Rephrase the request more simply, or split it into separate commands.",
            TerminationReason.PlannerOutputInvalid => "The model gave unusable answers. Run the command again; if it repeats, split it into smaller commands.",
            TerminationReason.RecoveryExhausted or TerminationReason.StepLimitReached =>
                $"Nova could not find a working control for {sub}. Do that step by hand, or rephrase it, then run the rest.",
            TerminationReason.ObservationUnavailable =>
                "Nova could not read the app's accessibility tree. Check Accessibility permission with `nova doctor`.",
            _ => "Fix the cause above, then run the command again."
        };
        return diagnosis;
    }

    public static RunDiagnosis FromException(Exception ex, string phase = "setup") => new()
    {
        Phase = phase,
        BlockedReason = FailureText.OneLine(ex.Message),
        Verification = "not-run",
        NextSafeOption = NextFromText(ex.Message) ?? "Run `nova doctor`, fix what it reports, then run the command again."
    };

    /// <summary>One sentence: what happened and, when it did not finish, what to do next.</summary>
    public static string Summarize(RunDiagnosis diagnosis, string successMessage)
    {
        if (diagnosis.Verification == "verified" && diagnosis.BlockedReason is null)
            return "Done: " + FailureText.OneLine(successMessage);

        var where = diagnosis.Phase switch
        {
            "routing" => "before running anything",
            "setup" => "during setup",
            "planning" => "while planning",
            "verifying" => "while verifying",
            _ => "while running"
        };
        var at = string.IsNullOrWhiteSpace(diagnosis.ActiveSubgoal) ? string.Empty : $" '{diagnosis.ActiveSubgoal}'";
        var why = (diagnosis.BlockedReason ?? "it did not finish").TrimEnd('.');
        return $"Stopped {where}{at}: {why}. Next: {diagnosis.NextSafeOption}";
    }

    /// <summary>Generic causes recognised from the failure text, whatever recipe or app produced them.</summary>
    internal static string? NextFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);

        if (Has("Privacy & Security") || Has("not authorized") || Has("not permitted") ||
            Has("permission") || Has("access is denied") || Has("-1743"))
            return "Open System Settings > Privacy & Security, allow the app running Nova for the permission named above, then run again. `nova doctor` lists what is missing.";
        if (Has("not online") || Has("offline") || Has("Device not found") || Has("no device"))
            return "Start the Mac agent (dotnet run --project Nova.MacAgent), confirm it with `nova doctor`, then run again.";
        if (Has("did not return a result") || Has("timed out") || Has("timeout"))
            return "The Mac did not answer in time. Check the Mac agent with `nova doctor`, then run again; nothing was repeated automatically.";
        if (Has("Could not resolve") || Has("not an installed application"))
            return "Check the app name (it must be installed on the Mac) or name the app explicitly, then run again.";
        if (Has("router model call failed") || Has("401") || Has("429") || Has("api key") || Has("HttpRequest"))
            return "The model endpoint failed. Check the API key and network (`nova doctor`), then run again.";
        return null;
    }

    private static string AgentPhaseName(string phase) => phase switch
    {
        nameof(AgentPhase.Initializing) => "setup",
        nameof(AgentPhase.ActivatingSubgoal) or nameof(AgentPhase.Observing) => "planning",
        nameof(AgentPhase.Planning) or nameof(AgentPhase.Gating) => "planning",
        nameof(AgentPhase.Acting) or nameof(AgentPhase.Recovering) => "executing",
        nameof(AgentPhase.Verifying) => "verifying",
        _ => "executing"
    };
}
