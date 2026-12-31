using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Computer;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// Canonical identity of an action. Two actions with the same signature do the
/// same thing on the device, regardless of argument order, casing, whitespace,
/// default arguments, key aliases, or which selector field carried the text.
/// </summary>
public static class ActionCanonicalizer
{
    // Arguments that never change what the device does.
    private static readonly HashSet<string> IgnoredArguments = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "maxDepth", "ref", "evidence", "message"
    };

    private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["return"] = "enter", ["esc"] = "escape", ["up_arrow"] = "up", ["down_arrow"] = "down",
        ["left_arrow"] = "left", ["right_arrow"] = "right", ["alt"] = "option"
    };

    // Verbs whose effect leaves the machine or cannot be undone, or that toggle
    // external state. A repeat can double-send, double-charge, or re-dial.
    // This is a generic verb list, not an application list.
    private static readonly Regex NonIdempotentTerms = new(
        @"\b(call|dial|send|submit|pay|purchase|buy|order|checkout|delete|remove|erase|empty\s+trash|post|publish|share|confirm|book|reserve|transfer|subscribe|unsubscribe|block|log\s*out|sign\s*out|accept|decline|reject|install|uninstall)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string Family(string? type)
    {
        var t = (type ?? string.Empty).Trim().ToLowerInvariant();
        return t switch
        {
            "computer.find_and_press" or "computer.press_accessibility" => "press",
            "computer.set_accessibility_value" => "setvalue",
            _ => t
        };
    }

    public static string Signature(NovaAgentAction action)
    {
        var type = (action.Type ?? string.Empty).Trim().ToLowerInvariant();

        if (SelectorQuery.IsPress(type))
        {
            var requested = Fold(Arg(action, "action"));
            if (requested == "axpress") requested = string.Empty;
            return $"press|{SelectorKey(action)}|act={requested}";
        }

        if (SelectorQuery.IsSelectOption(type))
            return $"select|{SelectorKey(action)}|option={Exact(Arg(action, "option"))}";

        if (type == "computer.set_accessibility_value")
            return $"setvalue|{SelectorKey(action)}|value={Exact(Arg(action, "value"))}";

        if (type == "computer.edit_accessibility_value")
        {
            var mode = Fold(Arg(action, "mode"));
            if (mode is "" or "replace" or "clear_then_type")
                return $"setvalue|{SelectorKey(action)}|value={Exact(Arg(action, "text"))}";
            return $"editvalue|{SelectorKey(action)}|mode={mode}|text={Exact(Arg(action, "text"))}";
        }

        switch (type)
        {
            case "computer.type":
                return "type|text=" + Exact(Arg(action, "text"));
            case "computer.press_key":
                return "key|" + NormalizeKey(Arg(action, "key"));
            case "computer.click":
            case "computer.double_click":
                return $"{type}|{Arg(action, "x").Trim()},{Arg(action, "y").Trim()}";
            case "computer.scroll":
                return "scroll|" + Arg(action, "amount").Trim();
            case "computer.activate_app":
                return "activate|" + Fold(Arg(action, "app"));
        }

        var rest = action.Arguments
            .Where(p => !IgnoredArguments.Contains(p.Key))
            .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => p.Key.ToLowerInvariant() + "=" + Fold(JsonText(p.Value)));
        return type + "|" + string.Join("|", rest);
    }

    /// <summary>Role plus the set of selector texts. Which selector field held a text is irrelevant.</summary>
    public static string SelectorKey(NovaAgentAction action)
    {
        var role = Fold(Arg(action, "role"));
        var texts = new[] { "titleEquals", "titleContains", "descriptionContains", "valueContains" }
            .Select(k => Fold(Arg(action, k)))
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal);
        return $"role={role}|sel={string.Join("~", texts)}";
    }

    /// <summary>
    /// Identity of what the action targets: the action family and, when the
    /// selector resolved to an element, that element. Lets the engine block the
    /// same target even when the planner rewrites the selector text.
    /// </summary>
    public static string TargetKey(NovaAgentAction action, ObservationIndex? observation, int resolvedIndex)
    {
        var family = Family(action.Type);
        if (SelectorQuery.IsSelectorAction(action.Type ?? string.Empty))
        {
            return observation is not null && resolvedIndex >= 0 && resolvedIndex < observation.Elements.Count
                ? family + "|el=" + ObservationIndex.LogicalIdentityOf(observation.Elements[resolvedIndex])
                : family + "|" + SelectorKey(action);
        }

        // Payload actions (type, press_key, scroll) have no selector: the payload IS the target.
        // Sharing one target key across all of them made "type apple" and "type apple apple"
        // look like the same action, so the second was blocked as a duplicate of the first.
        return Signature(action);
    }

    public static string Describe(NovaAgentAction action, ObservationIndex? observation = null, int resolvedIndex = -1)
    {
        var type = action.Type ?? string.Empty;
        if (observation is not null && resolvedIndex >= 0 && resolvedIndex < observation.Elements.Count)
            return $"{ShortType(type)} {observation.LabelOf(resolvedIndex)}";

        if (SelectorQuery.IsSelectorAction(type))
            return $"{ShortType(type)} [{SelectorQuery.FromAction(action).Describe()}]";

        return type.ToLowerInvariant() switch
        {
            "computer.press_key" => $"press_key '{Arg(action, "key")}'",
            "computer.type" => $"type {Exact(Arg(action, "text")).Length} chars",
            "computer.scroll" => $"scroll {Arg(action, "amount")}",
            _ => type
        };
    }

    public static ActionRisk Classify(NovaAgentAction action, AccessibilityElement? target = null)
    {
        var type = (action.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (type.StartsWith("agent.", StringComparison.Ordinal)) return ActionRisk.Meta;

        switch (type)
        {
            case "computer.type":
            case "computer.set_accessibility_value":
            case "computer.edit_accessibility_value":
                return ActionRisk.Input;
            case "computer.scroll":
            case "computer.activate_app":
                return ActionRisk.Navigation;
            case "computer.press_key":
                return NormalizeKey(Arg(action, "key")) switch
                {
                    // Enter submits forms, messages, addresses and dialogs.
                    "enter" => ActionRisk.NonIdempotent,
                    "tab" or "up" or "down" or "left" or "right" or "home" or "end" or "pageup" or "pagedown" or "escape" => ActionRisk.Navigation,
                    "space" => ActionRisk.Interaction,
                    _ => ActionRisk.Input
                };
        }

        if (SelectorQuery.IsPress(type) || type is "computer.click" or "computer.double_click")
        {
            var label = string.Join(" ", new[]
            {
                Arg(action, "titleEquals"), Arg(action, "titleContains"), Arg(action, "descriptionContains"),
                target?.Title ?? string.Empty, target?.Description ?? string.Empty
            });
            return NonIdempotentTerms.IsMatch(label) ? ActionRisk.NonIdempotent : ActionRisk.Interaction;
        }

        return ActionRisk.Interaction;
    }

    public static string NormalizeKey(string? key)
    {
        var k = (key ?? string.Empty).Trim().ToLowerInvariant();
        return KeyAliases.TryGetValue(k, out var alias) ? alias : k;
    }

    private static string ShortType(string type) =>
        type.StartsWith("computer.", StringComparison.OrdinalIgnoreCase) ? type[9..] : type;

    private static string Arg(NovaAgentAction action, string key) =>
        action.Arguments.TryGetValue(key, out var value) ? JsonText(value) : string.Empty;

    private static string JsonText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.ToString()
    };

    private static string Fold(string? value) => TextNormalizer.Fold(value);

    // Typed text is compared exactly (after trimming): "Hello" and "hello" are different payloads.
    private static string Exact(string? value) => (value ?? string.Empty).Trim();
}
