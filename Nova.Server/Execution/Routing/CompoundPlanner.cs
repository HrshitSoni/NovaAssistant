using Nova.Server.AI.Agent;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Runs;

namespace Nova.Server.Execution.Routing;

public sealed class CompoundClauseResult
{
    public required string Text { get; init; }
    public RouteDecision? Decision { get; init; }
    public CapabilityOutcome? Outcome { get; set; }
}

/// <summary>
/// Result of trying to compose a compound request out of known recipes before falling back
/// to the accessibility planner.
/// </summary>
public sealed class CompoundPlanOutcome
{
    public bool Handled { get; init; }
    public bool Ok { get; init; }
    public bool Verified { get; init; }
    public string Status { get; init; } = "Failed";
    public string Message { get; init; } = string.Empty;
    public string? Reason { get; init; }
    public IReadOnlyList<CompoundClauseResult> Clauses { get; init; } = Array.Empty<CompoundClauseResult>();

    public static CompoundPlanOutcome NotHandled(string reason) => new()
    {
        Handled = false,
        Reason = reason
    };

    public RunDiagnosis Diagnosis()
    {
        var lastExecuted = Clauses.LastOrDefault(c => c.Outcome is not null);
        if (lastExecuted?.Outcome is not null && !Ok)
        {
            var diag = RunDiagnoser.FromRecipe(lastExecuted.Outcome);
            diag.ActiveSubgoal = lastExecuted.Text;
            return diag;
        }

        return new RunDiagnosis
        {
            Phase = Ok ? (Verified ? "done" : "verifying") : "routing",
            ActiveSubgoal = Clauses.FirstOrDefault(c => c.Outcome is null)?.Text ?? Clauses.LastOrDefault()?.Text,
            LastAction = lastExecuted?.Outcome is null ? null : $"{lastExecuted.Decision?.Recipe?.Id}: {lastExecuted.Outcome.Status}",
            BlockedReason = Ok && Verified ? null : FailureText.OneLine(Message),
            Verification = Verified ? "verified" : Ok ? "unverified" : "not-run",
            NextSafeOption = Ok && Verified
                ? "Nothing to do."
                : Status == "NeedsConfirmation"
                    ? "If you really want this, run it again with confirm (nova \"...\" -y)."
                    : Status == "NeedsArguments"
                        ? "Run the command again and include the missing value in your own words."
                        : "Check the result yourself before re-running."
        };
    }
}

/// <summary>
/// Splits a compound request into clauses and routes each clause to a declared recipe.
/// If every clause maps to a ready recipe, executes them in sequence without entering AX.
/// All argument and confirmation gates are checked before any clause executes.
/// </summary>
public sealed class CompoundPlanner
{
    private readonly CapabilityService _capabilities;
    private readonly IMemoryStore? _memory;

    public CompoundPlanner(CapabilityService capabilities, IMemoryStore? memory = null)
    {
        _capabilities = capabilities;
        _memory = memory;
    }

    public async Task<CompoundPlanOutcome> TryAsync(
        NovaAgentRequest request,
        CancellationToken cancellationToken)
    {
        var parts = RequestSplitter.Split(request.Goal);
        if (parts.Count <= 1)
            return CompoundPlanOutcome.NotHandled("request has a single clause");

        var clauses = new List<CompoundClauseResult>(parts.Count);
        foreach (var part in parts)
        {
            if (_memory is not null && MemoryHelpers.TryParseRemember(part, out var memKey, out var memVal))
            {
                clauses.Add(new CompoundClauseResult
                {
                    Text = part,
                    Decision = new RouteDecision
                    {
                        Goal = part,
                        Recipe = new RecipeDefinition
                        {
                            Id = "memory.save",
                            Title = "Save personal memory",
                            Risk = RiskLevels.Reversible
                        },
                        Arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["key"] = memKey,
                            ["value"] = memVal
                        }
                    }
                });
                continue;
            }

            var decision = await _capabilities.RouteAsync(part, cancellationToken);
            if (!decision.Matched || decision.Missing.Count > 0)
                return CompoundPlanOutcome.NotHandled($"clause '{part}' did not match a ready recipe: {decision.Reason}");

            var recipeId = decision.Recipe?.Id ?? string.Empty;
            var explicitWebSearch = System.Text.RegularExpressions.Regex.IsMatch(
                part,
                @"\b(?:search\s+(?:the\s+)?web|web\s+search|google(?:\s+for)?|search\s+online|find\s+online|look\s+up\s+online)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            // Never let web.search or web.answer substitute for an in-app/in-site search after opening an app or site.
            var priorOpenedAppOrSite = clauses.Any(c =>
                string.Equals(c.Decision?.Recipe?.Id, "app.open", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Decision?.Recipe?.Id, "url.open", StringComparison.OrdinalIgnoreCase));
            if ((string.Equals(recipeId, "web.search", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(recipeId, "web.answer", StringComparison.OrdinalIgnoreCase)) &&
                priorOpenedAppOrSite && !explicitWebSearch)
            {
                return CompoundPlanOutcome.NotHandled($"clause '{part}' follows an app/site open and is not an explicit web search; handing to agent.");
            }

            // Do not let web.search hijack a non-search clause (e.g. "open a question" after opening a site).
            if (string.Equals(recipeId, "web.search", StringComparison.OrdinalIgnoreCase) &&
                !System.Text.RegularExpressions.Regex.IsMatch(part, @"\b(?:search|google|look\s+up|find\s+online)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                return CompoundPlanOutcome.NotHandled($"clause '{part}' is not an explicit web search; handing to agent.");
            }

            clauses.Add(new CompoundClauseResult { Text = part, Decision = decision });
        }

        // Check all missing-argument and confirmation gates BEFORE running the first clause.
        var missing = clauses.FirstOrDefault(c => c.Decision!.Missing.Count > 0);
        if (missing is not null)
        {
            var need = string.Join(", ", missing.Decision!.Missing);
            return new CompoundPlanOutcome
            {
                Handled = true,
                Ok = false,
                Status = "NeedsArguments",
                Message = $"'{missing.Decision.Recipe!.Title}' needs {need}.",
                Clauses = clauses
            };
        }

        var irreversible = clauses.FirstOrDefault(c => c.Decision!.Recipe!.Risk == RiskLevels.Irreversible);
        if (irreversible is not null && !request.Confirm)
        {
            return new CompoundPlanOutcome
            {
                Handled = true,
                Ok = false,
                Status = "NeedsConfirmation",
                Message = $"'{irreversible.Decision!.Recipe!.Title}' cannot be undone. Re-run with confirm to proceed.",
                Clauses = clauses
            };
        }

        var allVerified = true;
        foreach (var clause in clauses)
        {
            var subRequest = new NovaAgentRequest
            {
                Goal = clause.Text,
                DeviceId = request.DeviceId,
                Confirm = request.Confirm,
                SessionId = request.SessionId,
                MaxSteps = 1
            };

            CapabilityOutcome outcome;
            if (_memory is not null &&
                string.Equals(clause.Decision?.Recipe?.Id, "memory.save", StringComparison.OrdinalIgnoreCase))
            {
                var k = clause.Decision!.Arguments["key"];
                var v = clause.Decision.Arguments["value"];
                await _memory.SetAsync(k, v, "fact", cancellationToken);
                outcome = new CapabilityOutcome
                {
                    Matched = true,
                    Ok = true,
                    Verified = true,
                    Status = "Completed",
                    RecipeId = "memory.save",
                    Message = $"Remembered '{k}' = '{v}'."
                };
            }
            else
            {
                outcome = await _capabilities.ExecuteDecisionAsync(clause.Decision!, subRequest, cancellationToken);
            }
            clause.Outcome = outcome;

            if (!outcome.Ok)
            {
                return new CompoundPlanOutcome
                {
                    Handled = true,
                    Ok = false,
                    Verified = false,
                    Status = outcome.Status,
                    Message = $"Step '{clause.Text}' failed: {outcome.Message}",
                    Clauses = clauses
                };
            }

            if (!outcome.Verified) allVerified = false;
        }

        var highlights = clauses
            .Where(c => c.Decision?.Recipe?.Id is { } rid &&
                        (rid.StartsWith("math.", StringComparison.OrdinalIgnoreCase) ||
                         rid.StartsWith("reason.", StringComparison.OrdinalIgnoreCase) ||
                         rid.Equals("memory.save", StringComparison.OrdinalIgnoreCase) ||
                         rid.Equals("workspace.summary", StringComparison.OrdinalIgnoreCase) ||
                         rid.Equals("web.answer", StringComparison.OrdinalIgnoreCase)) &&
                        !string.IsNullOrWhiteSpace(c.Outcome?.Message))
            .Select(c => c.Outcome!.Message.Trim())
            .ToList();
        var summaryMsg = allVerified
            ? $"Completed all {clauses.Count} steps: {string.Join(", ", clauses.Select(c => c.Decision!.Recipe!.Id))}." +
              (highlights.Count > 0 ? " " + string.Join(" | ", highlights) : string.Empty)
            : $"Ran all {clauses.Count} steps, but at least one could not be verified from the world.";

        return new CompoundPlanOutcome
        {
            Handled = true,
            Ok = true,
            Verified = allVerified,
            Status = allVerified ? "Completed" : "CompletedUnverified",
            Message = summaryMsg,
            Clauses = clauses
        };
    }
}
