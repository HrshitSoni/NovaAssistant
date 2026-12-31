using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>Selector fields as the Mac helpers understand them.</summary>
public sealed class SelectorQuery
{
    public string Role { get; init; } = string.Empty;
    public string SubRole { get; init; } = string.Empty;
    public string TitleEquals { get; init; } = string.Empty;
    public string TitleContains { get; init; } = string.Empty;
    public string DescriptionContains { get; init; } = string.Empty;
    public string ValueContains { get; init; } = string.Empty;

    /// <summary>AX action the element must list (press actions). Empty for value actions.</summary>
    public string RequiredAction { get; init; } = string.Empty;

    /// <summary>Value actions need an enabled text-entry element.</summary>
    public bool RequireTextEntry { get; init; }

    /// <summary>Allow grounded click on an element with real bounds when AXPress is not exposed.</summary>
    public bool AllowGroundedClickFallback { get; init; }

    public bool HasCriteria =>
        !string.IsNullOrWhiteSpace(Role) || !string.IsNullOrWhiteSpace(SubRole) ||
        !string.IsNullOrWhiteSpace(TitleEquals) ||
        !string.IsNullOrWhiteSpace(TitleContains) || !string.IsNullOrWhiteSpace(DescriptionContains) ||
        !string.IsNullOrWhiteSpace(ValueContains);

    public static bool IsSelectorAction(string type) =>
        IsPress(type) || IsValueAction(type) || IsSelectOption(type);

    public static bool IsSelectOption(string type) =>
        type.Equals("computer.select_option", StringComparison.OrdinalIgnoreCase);

    public static bool IsPress(string type) =>
        type.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase);

    public static bool IsValueAction(string type) =>
        type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase);

    public static SelectorQuery FromAction(NovaAgentAction action)
    {
        string Arg(string key) => action.Arguments.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty : string.Empty;

        var press = IsPress(action.Type);
        var requested = Arg("action");
        return new SelectorQuery
        {
            Role = Arg("role"),
            SubRole = Arg("subrole"),
            TitleEquals = Arg("titleEquals"),
            TitleContains = Arg("titleContains"),
            DescriptionContains = Arg("descriptionContains"),
            ValueContains = Arg("valueContains"),
            RequiredAction = press ? (string.IsNullOrWhiteSpace(requested) ? "AXPress" : requested) : string.Empty,
            RequireTextEntry = IsValueAction(action.Type),
            AllowGroundedClickFallback = press && string.Equals(Arg("allowClickFallback"), "true", StringComparison.OrdinalIgnoreCase)
        };
    }

    public string Describe()
    {
        var parts = new List<string>();
        void Add(string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) parts.Add($"{key}='{TextNormalizer.Compact(value, 40)}'");
        }
        Add("role", Role); Add("subrole", SubRole); Add("titleEquals", TitleEquals); Add("titleContains", TitleContains);
        Add("descriptionContains", DescriptionContains); Add("valueContains", ValueContains);
        return string.Join(", ", parts);
    }
}

public enum MatchStatus
{
    /// <summary>Exactly one usable element.</summary>
    Unique,
    /// <summary>Several usable elements, all with the same logical identity. The device acts on the first.</summary>
    DuplicateIdentical,
    /// <summary>Several usable elements with different identities. Picking one would be a guess.</summary>
    Ambiguous,
    /// <summary>No element in the observation matches the text criteria.</summary>
    Absent,
    /// <summary>Elements match the text but none is enabled / supports the action.</summary>
    NotActionable
}

public sealed class SelectorResolution
{
    public MatchStatus Status { get; init; }
    public IReadOnlyList<int> TextMatches { get; init; } = Array.Empty<int>();
    public IReadOnlyList<int> Usable { get; init; } = Array.Empty<int>();

    /// <summary>One element index per distinct logical identity among usable matches.</summary>
    public IReadOnlyList<int> Candidates { get; init; } = Array.Empty<int>();

    /// <summary>The element the device would act on (first usable match in traversal order).</summary>
    public int Target => Usable.Count > 0 ? Usable[0] : -1;

    /// <summary>Changes when the set of matching elements or their enabled/action state changes.</summary>
    public string Fingerprint { get; init; } = string.Empty;

    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// Resolves a selector against an observation using the same rules as the Swift
/// helpers (role equality, titleEquals equality, whole-word titleContains,
/// diacritic-insensitive substring for description/value, enabled + action).
/// </summary>
public static class AccessibilityMatcher
{
    public static bool IsTextEntryRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        (role.Equals("AXTextArea", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXTextField", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXComboBox", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXTextEntryArea", StringComparison.OrdinalIgnoreCase));

    public static bool TextMatches(Nova.Core.Computer.AccessibilityElement e, SelectorQuery q)
    {
        if (!string.IsNullOrWhiteSpace(q.Role) && !string.Equals(e.Role, q.Role, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(q.SubRole) && !string.Equals(e.SubRole, q.SubRole, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(q.TitleEquals) && !TextNormalizer.EqualsFolded(e.Title, q.TitleEquals)) return false;
        if (!TextNormalizer.ContainsTitle(e.Title, q.TitleContains)) return false;
        if (!TextNormalizer.ContainsFolded(e.Description, q.DescriptionContains)) return false;
        if (!TextNormalizer.ContainsFolded(e.Value, q.ValueContains)) return false;
        return true;
    }

    public static bool IsClickableRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        (role.Equals("AXButton", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXLink", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXRow", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXCell", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXStaticText", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXGroup", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXImage", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXHeading", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXMenuItem", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXRadioButton", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXCheckBox", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXTab", StringComparison.OrdinalIgnoreCase));

    public static bool IsUsable(Nova.Core.Computer.AccessibilityElement e, SelectorQuery q)
    {
        if (!e.Enabled) return false;
        if (q.RequireTextEntry && !IsTextEntryRole(e.Role)) return false;
        if (!string.IsNullOrWhiteSpace(q.RequiredAction) &&
            !(e.Actions?.Any(a => string.Equals(a, q.RequiredAction, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            if (q.AllowGroundedClickFallback && e.HasBounds && IsClickableRole(e.Role))
                return true;
            return false;
        }
        return true;
    }

    public static SelectorResolution Resolve(ObservationIndex observation, SelectorQuery query)
    {
        if (!query.HasCriteria)
        {
            return new SelectorResolution
            {
                Status = MatchStatus.Absent,
                Fingerprint = "no-selector",
                Reason = "The action has no selector."
            };
        }

        var text = new List<int>();
        var usable = new List<int>();
        for (var i = 0; i < observation.Elements.Count; i++)
        {
            var element = observation.Elements[i];
            if (!TextMatches(element, query)) continue;
            text.Add(i);
            if (IsUsable(element, query)) usable.Add(i);
        }

        if (text.Count == 0)
        {
            return new SelectorResolution
            {
                Status = MatchStatus.Absent,
                Fingerprint = "absent",
                Reason = "No element in the latest observation matches this selector."
            };
        }

        if (usable.Count == 0)
        {
            return new SelectorResolution
            {
                Status = MatchStatus.NotActionable,
                TextMatches = text,
                Fingerprint = "inactive:" + ObservationIndex.Hash(string.Join("\n", text.Select(i => observation.Identity[i] + (observation.Elements[i].Enabled ? "e" : "d")))),
                Reason = query.RequireTextEntry
                    ? "Matching elements exist but none is an enabled text-entry control."
                    : "Matching elements exist but none is enabled and supports " + query.RequiredAction + "."
            };
        }

        var candidates = usable
            .GroupBy(i => ObservationIndex.LogicalIdentityOf(observation.Elements[i]))
            .Select(g => g.First())
            .ToList();

        var fingerprint = "match:" + ObservationIndex.Hash(string.Join("\n",
            usable.Select(i => observation.Identity[i] + "|" + string.Join(",", observation.Elements[i].Actions ?? new List<string>()))));

        var status = usable.Count == 1 ? MatchStatus.Unique
            : candidates.Count == 1 ? MatchStatus.DuplicateIdentical
            : MatchStatus.Ambiguous;

        return new SelectorResolution
        {
            Status = status,
            TextMatches = text,
            Usable = usable,
            Candidates = candidates,
            Fingerprint = fingerprint,
            Reason = status == MatchStatus.Ambiguous
                ? $"The selector matches {candidates.Count} distinct elements."
                : string.Empty
        };
    }
}
