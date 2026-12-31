using System.Text.RegularExpressions;
using Nova.Server.Execution.Routing;

namespace Nova.Server.AI.Agent.Engine;

internal sealed record PlanValidationResult(
    bool Valid,
    List<NovaAgent.TaskStep> Steps,
    List<string> Warnings,
    string? Error = null);

/// <summary>
/// Validates and cleans the parsed task plan before any subgoal executes:
/// drops vague or unverifiable meta-steps, deduplicates repeated outcomes,
/// splits collapsed compound requests, and rejects invented destructive steps.
/// </summary>
internal static class TaskPlanValidator
{
    private static readonly Regex VagueGoal = new(
        @"^(?:do\s+(?:the\s+)?(?:task|work|job|it)|complete\s+(?:the\s+)?(?:task|request)|" +
        @"perform\s+(?:the\s+)?task|handle\s+it|finish(?:\s+up)?|continue|proceed|execute)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnverifiableMeta = new(
        @"^(?:verify|check|confirm|ensure|make\s+sure|validate|wait)(?:\s+that|\s+if|\s+for)?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] DestructiveVerbs =
    {
        "delete", "erase", "wipe", "format", "shutdown", "shut down",
        "restart", "reboot", "uninstall", "purchase", "buy", "pay", "transfer"
    };

    public static PlanValidationResult Validate(
        IReadOnlyList<NovaAgent.TaskStep> rawSteps,
        string originalGoal)
    {
        var warnings = new List<string>();
        var cleaned = new List<NovaAgent.TaskStep>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var step in rawSteps)
        {
            var goal = (step.Goal ?? string.Empty).Trim();
            if (goal.Length == 0) continue;

            if (VagueGoal.IsMatch(goal))
            {
                warnings.Add($"Dropped vague plan step '{goal}'.");
                continue;
            }

            if (UnverifiableMeta.IsMatch(goal) && !UnverifiableMeta.IsMatch(originalGoal.Trim()))
            {
                warnings.Add($"Dropped meta-verification step '{goal}' (Nova verifies outcomes automatically).");
                continue;
            }

            var invented = FindInventedDestructiveVerb(goal, originalGoal);
            if (invented is not null)
            {
                return new PlanValidationResult(
                    false,
                    new List<NovaAgent.TaskStep>(),
                    warnings,
                    $"The model proposed an unrequested '{invented}' step ('{goal}') that was not in your request.");
            }

            var key = $"{TextNormalizer.Fold(goal)}|{TextNormalizer.Fold(step.Application)}";
            if (!seen.Add(key))
            {
                warnings.Add($"Dropped duplicate plan step '{goal}'.");
                continue;
            }

            cleaned.Add(step);
        }

        // If the model collapsed a clear compound request into one step, split it deterministically.
        if (cleaned.Count == 1)
        {
            var split = RequestSplitter.Split(originalGoal);
            if (split.Count > 1)
            {
                var template = cleaned[0];
                cleaned = split.Select(clause => new NovaAgent.TaskStep
                {
                    Goal = clause,
                    Action = template.Action,
                    Inputs = template.Inputs,
                    Constraints = template.Constraints
                }).ToList();
                warnings.Add($"Split collapsed compound request into {cleaned.Count} subgoals.");
            }
        }

        if (cleaned.Count == 0)
        {
            return new PlanValidationResult(
                false,
                cleaned,
                warnings,
                "The model did not produce any concrete, verifiable steps.");
        }

        return new PlanValidationResult(true, cleaned.Take(8).ToList(), warnings);
    }

    private static string? FindInventedDestructiveVerb(string stepGoal, string originalGoal)
    {
        foreach (var verb in DestructiveVerbs)
        {
            var pattern = $@"\b{Regex.Escape(verb)}\b";
            if (Regex.IsMatch(stepGoal, pattern, RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(originalGoal, pattern, RegexOptions.IgnoreCase))
            {
                return verb;
            }
        }

        return null;
    }
}
