using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Knowledge.Applications;

/// <summary>
/// Converts the legacy single-app accessibility capability into the canonical recipe
/// document, and back for the old executor. Learned capabilities and declarative recipes
/// therefore live in one JSON store and the compound-task router can see both.
/// </summary>
public static class CapabilityRecipeAdapter
{
    private static readonly Regex Slot = new(@"\{\{\s*([A-Za-z0-9_\-]+)\s*\}\}", RegexOptions.Compiled);

    public static RecipeDefinition ToRecipe(
        CapabilityDefinition capability,
        ApplicationKnowledge knowledge)
    {
        var application = string.IsNullOrWhiteSpace(capability.Application)
            ? knowledge.Application
            : capability.Application;

        var origin = new RecipeOrigin
        {
            Kind = RecipeOrigin.AppCapability,
            Application = application,
            BundleId = knowledge.BundleId,
            Version = knowledge.Version,
            Action = capability.Action,
            Description = capability.Description,
            Confidence = capability.Confidence,
            RequiresVisualConfirmation = capability.RequiresVisualConfirmation,
            UpdatedAt = knowledge.UpdatedAt == default ? DateTime.UtcNow : knowledge.UpdatedAt,
            Arguments = capability.Arguments.ToDictionary(
                pair => pair.Key,
                pair => JsonToString(pair.Value),
                StringComparer.OrdinalIgnoreCase)
        };

        var recipe = new RecipeDefinition
        {
            Id = capability.Id,
            Title = $"{Humanize(capability.Action)} in {application}",
            App = application,
            Risk = RiskFor(capability),
            // Learned, not hand-reviewed: the compound router must not offer it until a
            // human promotes it. The single-app path reads the same document directly.
            Draft = true,
            Origin = origin,
            Unverifiable = true
        };

        var verificationIndex = capability.AccessibilitySteps
            .Select((step, index) => new { step, index })
            .Where(item =>
                item.step.RequireMatch &&
                item.step.CommandType.Equals("computer.query_accessibility", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.index)
            .LastOrDefault(-1);

        for (var index = 0; index < capability.AccessibilitySteps.Count; index++)
        {
            var step = capability.AccessibilitySteps[index];

            if (index == verificationIndex)
            {
                // A learned capability's last step is its own proof. In a recipe that is
                // a postcondition, so a compound run is verified rather than trusting
                // the fact that a press command returned success.
                recipe.Post.Add(new RecipeCheck
                {
                    Check = "ax_query_match",
                    Args = StepArguments(step, application)
                });
                recipe.Unverifiable = false;
                continue;
            }

            recipe.Steps.Add(new RecipeStep
            {
                Id = $"step{index + 1}",
                Mechanism = "ax",
                Op = OpFor(step.CommandType),
                Permission = "accessibility",
                Target = application,
                Idempotent = IsIdempotent(step),
                Args = StepArguments(step, application, requireMatch: step.RequireMatch),
                TimeoutSeconds = 30
            });
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in recipe.Steps.SelectMany(step => step.Args.Values)
                     .Concat(recipe.Post.SelectMany(check => check.Args.Values)))
        {
            foreach (Match match in Slot.Matches(value)) names.Add(match.Groups[1].Value);
        }

        foreach (var name in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            capability.Arguments.TryGetValue(name, out var value);
            recipe.Params.Add(new RecipeParam
            {
                Name = name,
                Type = ParamType(value),
                Required = true
            });
        }

        return recipe;
    }

    public static CapabilityDefinition ToCapability(RecipeDefinition recipe)
    {
        var origin = recipe.Origin ?? new RecipeOrigin
        {
            Application = recipe.App,
            Action = recipe.Id,
            Description = recipe.Title
        };

        var steps = new List<AccessibilityCapabilityStep>();

        foreach (var step in recipe.Steps.Where(step =>
                     string.Equals(step.Mechanism, "ax", StringComparison.OrdinalIgnoreCase)))
        {
            var arguments = new Dictionary<string, string>(step.Args, StringComparer.OrdinalIgnoreCase);
            var requireMatch = arguments.TryGetValue("requireMatch", out var raw) && bool.TryParse(raw, out var parsed) && parsed;
            arguments.Remove("requireMatch");
            if (!arguments.ContainsKey("app") && !string.IsNullOrWhiteSpace(origin.Application))
                arguments["app"] = origin.Application;

            steps.Add(new AccessibilityCapabilityStep
            {
                CommandType = AxMechanism.CommandType(step.Op) ?? step.Op ?? string.Empty,
                Arguments = arguments,
                RequireMatch = requireMatch
            });
        }

        foreach (var check in recipe.Post.Where(check =>
                     check.Check.Equals("ax_query_match", StringComparison.OrdinalIgnoreCase)))
        {
            var arguments = new Dictionary<string, string>(check.Args, StringComparer.OrdinalIgnoreCase);
            arguments.Remove("requireMatch");
            if (!arguments.ContainsKey("app") && !string.IsNullOrWhiteSpace(origin.Application))
                arguments["app"] = origin.Application;

            steps.Add(new AccessibilityCapabilityStep
            {
                CommandType = "computer.query_accessibility",
                Arguments = arguments,
                RequireMatch = true
            });
        }

        var argumentsForCapability = origin.Arguments.Count > 0
            ? new Dictionary<string, JsonElement>(
                origin.Arguments.ToDictionary(
                    pair => pair.Key,
                    pair => JsonSerializer.SerializeToElement(pair.Value),
                    StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase)
            : recipe.Params.ToDictionary(
                parameter => parameter.Name,
                parameter => JsonSerializer.SerializeToElement(parameter.Default ?? string.Empty),
                StringComparer.OrdinalIgnoreCase);

        return new CapabilityDefinition
        {
            Id = recipe.Id,
            Application = string.IsNullOrWhiteSpace(origin.Application) ? recipe.App : origin.Application,
            Action = string.IsNullOrWhiteSpace(origin.Action) ? recipe.Id : origin.Action,
            Description = string.IsNullOrWhiteSpace(origin.Description) ? recipe.Title : origin.Description,
            ExecutionMethod = "mac.accessibility",
            Arguments = argumentsForCapability,
            AccessibilitySteps = steps,
            // Preserve the learned flag. The compound path gates on recipe.risk; the
            // single-app executor has its own consequential-press check, and deriving
            // this flag from risk would disable safe replay of actions such as typing.
            RequiresVisualConfirmation = origin.RequiresVisualConfirmation,
            Confidence = origin.Confidence
        };
    }

    public static bool IsAppCapability(RecipeDefinition recipe) =>
        recipe.Origin?.Kind.Equals(RecipeOrigin.AppCapability, StringComparison.OrdinalIgnoreCase) == true;

    public static bool MatchesApplication(RecipeDefinition recipe, string application) =>
        IsAppCapability(recipe) &&
        (recipe.Origin!.Application.Equals(application, StringComparison.OrdinalIgnoreCase) ||
         recipe.App.Equals(application, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, string> StepArguments(
        AccessibilityCapabilityStep step,
        string application,
        bool requireMatch = false)
    {
        var arguments = new Dictionary<string, string>(step.Arguments, StringComparer.OrdinalIgnoreCase);
        if (!arguments.ContainsKey("app") && !string.IsNullOrWhiteSpace(application))
            arguments["app"] = application;
        if (requireMatch) arguments["requireMatch"] = "true";
        return arguments;
    }

    private static string OpFor(string commandType) => commandType.ToLowerInvariant() switch
    {
        "computer.press_accessibility" => "press",
        "computer.find_and_press" => "find_press",
        "computer.query_accessibility" => "query",
        "computer.inspect_accessibility" => "inspect",
        "computer.activate_app" => "activate",
        "computer.set_accessibility_value" => "set_value",
        "computer.edit_accessibility_value" => "edit_value",
        "computer.type" => "type",
        "computer.press_key" => "key",
        _ => commandType
    };

    private static string RiskFor(CapabilityDefinition capability)
    {
        var risks = capability.AccessibilitySteps.Select(RiskOf).ToList();

        // Non-idempotent and externally consequential actions need approval. Typing is
        // not idempotent (a retry could duplicate it) but it is still reversible, so the
        // risk class must not be derived from the retry flag alone.
        if (capability.RequiresVisualConfirmation ||
            risks.Any(risk => risk == ActionRisk.NonIdempotent))
            return RiskLevels.Irreversible;

        return risks.Any(risk => risk is ActionRisk.Input or ActionRisk.Interaction)
            ? RiskLevels.Reversible
            : RiskLevels.Safe;
    }

    private static ActionRisk RiskOf(AccessibilityCapabilityStep step)
    {
        var action = new NovaAgentAction { Type = step.CommandType };
        foreach (var pair in step.Arguments)
            action.Arguments[pair.Key] = JsonSerializer.SerializeToElement(pair.Value);
        return ActionCanonicalizer.Classify(action);
    }

    private static bool IsIdempotent(AccessibilityCapabilityStep step)
    {
        // Typing or editing twice can duplicate text even when the command itself reports
        // failure, so those are never retried. Replacing a value is not in this set.
        if (step.CommandType.Equals("computer.type", StringComparison.OrdinalIgnoreCase) ||
            step.CommandType.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase))
            return false;

        return RiskOf(step) != ActionRisk.NonIdempotent;
    }

    private static string ParamType(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "bool",
        _ => "string"
    };

    private static string Humanize(string action)
    {
        var text = Regex.Replace((action ?? string.Empty).Replace('_', ' ').Replace('.', ' '), @"\s+", " ").Trim();
        return text.Length == 0
            ? "Saved action"
            : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string JsonToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.GetRawText()
    };
}
