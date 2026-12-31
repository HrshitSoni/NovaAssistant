using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Computer;
using Nova.Server.Execution.Memory;

namespace Nova.Server.AI.Agent.Engine;

public sealed class ProjectionRequest
{
    public required ObservationIndex Observation { get; init; }

    /// <summary>Text that signals relevance: subgoal goal, original goal, explicit input values.</summary>
    public IReadOnlyList<string> RelevanceTexts { get; init; } = Array.Empty<string>();

    /// <summary>Explicit user-provided values (names, text, URLs). Exact matches are always kept.</summary>
    public IReadOnlyList<string> InputValues { get; init; } = Array.Empty<string>();

    public ISet<int> NewElements { get; init; } = new HashSet<int>();
    public ISet<int> BlockedElements { get; init; } = new HashSet<int>();

    /// <summary>Advisory UI element hints that previously succeeded on this app/site.</summary>
    public IReadOnlyList<UiElementHint> PreferredHints { get; init; } = Array.Empty<UiElementHint>();

    /// <summary>Characters available for the serialized element list.</summary>
    public int CharBudget { get; init; }

    /// <summary>Hard cap on shown elements. Keeps a compact encoding from filling the whole budget with extras.</summary>
    public int MaxElements { get; init; } = int.MaxValue;
}

public sealed class ObservationView
{
    public List<Dictionary<string, object?>> Elements { get; init; } = new();
    public List<int> ShownIndexes { get; init; } = new();
    public int Total { get; init; }
    public string Omitted { get; init; } = string.Empty;
    public int SerializedChars { get; init; }
}

/// <summary>
/// Chooses which part of a large accessibility tree the planner sees. Selection is
/// relevance-based and happens over the whole observation: the first N elements in
/// traversal order are not privileged.
/// </summary>
public static class ObservationProjector
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","and","then","please","open","launch","start","activate","switch","bring","up",
        "call","message","send","write","type","click","press","fill","enter","find","search",
        "for","to","with","from","into","app","application","website","site","make","use",
        "that","this","have","has","want","would","could","should","me","my","on","in","at"
    };

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static IReadOnlyList<string> ExtractTerms(IEnumerable<string> texts) =>
        Regex.Matches(string.Join(" ", texts.Select(t => TextNormalizer.Fold(t))), @"[\p{L}\p{N}]{3,}")
            .Select(m => m.Value)
            .Where(t => !StopWords.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(14)
            .ToList();

    public static ObservationView Project(ProjectionRequest request)
    {
        var obs = request.Observation;
        var appWords = AppNameWords(obs.Observation.Application);
        var terms = ExtractTerms(request.RelevanceTexts)
            .Where(t => !appWords.Contains(t))
            .ToList();
        var inputs = request.InputValues
            .Select(TextNormalizer.Fold).Where(v => v.Length >= 2).Distinct().ToList();

        // The app's menu bar (Apple menu, recent items, File/Edit menus) is part of every
        // observation. Offering it to the planner makes menu items look like the best match
        // whenever the goal names the app ("calculator" scores the Apple-menu item above the
        // calculator buttons). Show menu elements only when the goal actually asks for a menu.
        var includeMenus = MentionsMenu(request.RelevanceTexts);
        var menuElements = 0;
        var containerElements = 0;

        // Show each distinct element once; remember how many identical copies exist.
        var firstOfIdentity = new Dictionary<string, int>(StringComparer.Ordinal);
        var copies = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            if (!includeMenus && IsMenuElement(obs.Elements[i]))
            {
                menuElements++;
                continue;
            }

            // Pure layout nodes (unlabelled groups, splitters, scroll areas) cannot be selected
            // or pressed. They are not valid targets, only structure, so keep them out of the
            // candidate list that the planner chooses from.
            if (!IsSelectableCandidate(obs.Elements[i]))
            {
                containerElements++;
                continue;
            }

            var id = obs.Identity[i];
            if (!firstOfIdentity.ContainsKey(id)) firstOfIdentity[id] = i;
            copies[id] = copies.GetValueOrDefault(id) + 1;
        }

        // Native macOS document apps (e.g. TextEdit, Pages, Preview) can run with zero open windows,
        // leaving only AXApplication + the menu bar. Reveal actionable menu bar items automatically
        // in that 0-window state so the planner can open a new document (File -> New) instead of stalling.
        var hasAnyWindowOrControl = firstOfIdentity.Values.Any(i =>
            !obs.Elements[i].Role.Equals("AXApplication", StringComparison.OrdinalIgnoreCase));
        if (!includeMenus && !hasAnyWindowOrControl && menuElements > 0)
        {
            includeMenus = true;
            menuElements = 0;
            for (var i = 0; i < obs.Elements.Count; i++)
            {
                if (!IsMenuElement(obs.Elements[i]) || !IsSelectableCandidate(obs.Elements[i])) continue;
                if (obs.Elements[i].Role.Equals("AXMenu", StringComparison.OrdinalIgnoreCase) ||
                    obs.Elements[i].Role.Equals("AXMenuBar", StringComparison.OrdinalIgnoreCase))
                    continue;
                var id = obs.Identity[i];
                if (!firstOfIdentity.ContainsKey(id)) firstOfIdentity[id] = i;
                copies[id] = copies.GetValueOrDefault(id) + 1;
            }
        }

        var logicalCount = obs.Elements
            .GroupBy(ObservationIndex.LogicalIdentityOf)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var isWebDom = obs.Elements.Any(e => string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase));
        var wantsEarlyItems = isWebDom && terms.Any(t =>
            t.Equals("top", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("first", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("newest", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("cheapest", StringComparison.OrdinalIgnoreCase));

        var scored = firstOfIdentity.Values
            .Select(i => (Index: i, Score: Score(obs, i, terms, inputs, request, wantsEarlyItems)))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .ToList();

        var chosen = new List<(int Index, Dictionary<string, object?> Json, int Length)>();
        var used = 0;

        var effectiveMax = isWebDom ? Math.Max(request.MaxElements, 38) : request.MaxElements;

        void TryAdd(int index)
        {
            if (chosen.Count >= effectiveMax) return;
            if (chosen.Any(c => c.Index == index)) return;
            var entry = Describe(obs, index, copies, logicalCount, terms, request);
            var length = JsonSerializer.Serialize(entry, Json).Length + 1;
            if (used + length > request.CharBudget && chosen.Count >= 5) return;
            chosen.Add((index, entry, length));
            used += length;
        }

        // A focused control is where the next typed characters go, so it must stay visible even
        // when its own label is unrelated to the goal (live: after pressing the Phone search
        // field, the field was crowded out of the view and the planner scrolled the list
        // instead of typing the contact's name).
        foreach (var i in firstOfIdentity.Values.Where(i => obs.Elements[i].Focused).OrderBy(i => i))
            TryAdd(i);

        // On web pages, always keep the window entry plus key structural controls (search fields,
        // tabs like Videos/Latest, sort/filter dropdowns, and open menu/option lists) so keyword
        // scoring on sidebar/footer links never crowds out navigation or sorting controls.
        if (isWebDom)
        {
            if (firstOfIdentity.Values.Contains(0)) TryAdd(0);
            var webControls = firstOfIdentity.Values
                .Where(i =>
                {
                    var e = obs.Elements[i];
                    if (string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase)) return false;
                    return e.Role is "AXSearchField" or "AXTab" or "AXPopUpButton" or "AXComboBox" or "AXMenuItem";
                })
                .OrderBy(i => i)
                .Take(10);
            foreach (var i in webControls) TryAdd(i);
        }

        // Elements that appeared after the last action are the most likely next target: the pane
        // a press opened must be visible even when a long list behind it is highly relevant to the
        // goal (live: the contact pane with its call buttons was crowded out by recents rows, so
        // the planner re-proposed the row it had already pressed).
        var freshActionable = scored.Where(s =>
            request.NewElements.Contains(s.Index) &&
            (obs.Elements[s.Index].Actions is { Count: > 0 } ||
             AccessibilityMatcher.IsTextEntryRole(obs.Elements[s.Index].Role)));
        foreach (var (index, _) in freshActionable.Take(8)) TryAdd(index);

        foreach (var (index, _) in scored) TryAdd(index);

        chosen.Sort((a, b) => a.Index.CompareTo(b.Index));
        var shown = chosen.Select(c => c.Index).ToHashSet();

        var omittedRoles = firstOfIdentity.Values
            .Where(i => !shown.Contains(i))
            .GroupBy(i => RoleFamily(obs.Elements[i].Role))
            .OrderByDescending(g => g.Count())
            .Take(3)
            .Select(g => $"{g.Key} {g.Count()}")
            .ToList();
        if (!includeMenus && menuElements > 0)
            omittedRoles.Insert(0, $"menu items {menuElements} (hidden: say \"menu\" to show them)");
        if (containerElements > 0)
            omittedRoles.Insert(0, $"unlabelled containers {containerElements}");

        return new ObservationView
        {
            Elements = chosen.Select(c => c.Json).ToList(),
            ShownIndexes = chosen.Select(c => c.Index).ToList(),
            Total = obs.Elements.Count,
            Omitted = string.Join(", ", omittedRoles),
            SerializedChars = used
        };
    }

    private static readonly Regex MenuWords = new(@"\bmenus?\b|\bmenu\s*bar\b", RegexOptions.IgnoreCase);

    private static bool MentionsMenu(IEnumerable<string> texts) =>
        texts.Any(t => !string.IsNullOrEmpty(t) && MenuWords.IsMatch(t));

    /// <summary>Native macOS menu bars and items (web DOM dropdown/menu options stay visible).</summary>
    private static bool IsMenuElement(AccessibilityElement e) =>
        !e.SubRole.StartsWith(WebDomAdapter.DomSubRolePrefix, StringComparison.OrdinalIgnoreCase) &&
        (e.Role.Equals("AXMenuBar", StringComparison.OrdinalIgnoreCase) ||
         e.Role.Equals("AXMenuBarItem", StringComparison.OrdinalIgnoreCase) ||
         e.Role.Equals("AXMenuItem", StringComparison.OrdinalIgnoreCase) ||
         e.Role.Equals("AXMenu", StringComparison.OrdinalIgnoreCase));

    /// <summary>An element the planner can actually name and act on, rather than bare layout.</summary>
    private static bool IsSelectableCandidate(AccessibilityElement e) =>
        e.Actions is { Count: > 0 } ||
        AccessibilityMatcher.IsTextEntryRole(e.Role) ||
        !string.IsNullOrWhiteSpace(e.Title) ||
        !string.IsNullOrWhiteSpace(e.Description) ||
        !string.IsNullOrWhiteSpace(e.Value);

    /// <summary>
    /// The target app's own name is not a useful relevance signal: it appears in the window
    /// title and in every menu item that mentions the app, so it promotes the wrong elements.
    /// </summary>
    private static HashSet<string> AppNameWords(string appName) =>
        Regex.Matches(TextNormalizer.Fold(appName ?? string.Empty), @"[\p{L}\p{N}]{3,}")
            .Select(m => m.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);


    private static int Score(ObservationIndex obs, int index, IReadOnlyList<string> terms,
        IReadOnlyList<string> inputs, ProjectionRequest request, bool wantsEarlyItems = false)
    {
        var e = obs.Elements[index];
        var relevance = TextRelevance(e, terms, inputs);
        var score = RolePriority(e) + relevance;

        if (request.NewElements.Contains(index)) score += 50;
        if (MatchesHint(e, request.PreferredHints)) score += 35;
        if (e.InMainContent) score += 25;
        if (wantsEarlyItems && index >= 2 && index <= 14 &&
            !string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase))
            score += 15;
        // Focus only makes an element more likely to be the right target when that element
        // can actually receive input. A focused layout container is not a target.
        if (e.Focused && (e.Actions is { Count: > 0 } || AccessibilityMatcher.IsTextEntryRole(e.Role))) score += 40;
        if (e.Selected) score += 15;
        if (obs.IsUnderMenuBar(index) && relevance == 0) score -= 45;
        if (!e.Enabled && relevance == 0) score -= 25;
        return score;
    }

    private static int TextRelevance(AccessibilityElement e, IReadOnlyList<string> terms, IReadOnlyList<string> inputs)
    {
        var fields = new[] { e.Title, e.Description, e.Value, e.Context }
            .Select(TextNormalizer.Fold).Where(f => f.Length > 0).ToList();
        if (fields.Count == 0) return 0;

        var score = 0;
        foreach (var input in inputs)
        {
            if (fields.Any(f => f == input)) score = Math.Max(score, 320);
            else if (fields.Any(f => f.Contains(input, StringComparison.Ordinal))) score = Math.Max(score, 220);
        }
        foreach (var term in terms)
        {
            if (fields.Any(f => Regex.IsMatch(f, @"(?<![\p{L}\p{N}])" + Regex.Escape(term) + @"(?![\p{L}\p{N}])")))
                score += Math.Min(term.Length, 12) * 5;
        }
        return Math.Min(score, 340);
    }

    // Same role ordering the original controller used: windows, text entry, and
    // actionable controls above containers, menus and bare structure.
    private static int RolePriority(AccessibilityElement element)
    {
        var role = element.Role ?? string.Empty;
        if (role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase)) return 120;
        if (role.Contains("TextArea", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("TextField", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("TextView", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("SearchField", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("ComboBox", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("WebArea", StringComparison.OrdinalIgnoreCase)) return 115;
        if (role.Contains("Button", StringComparison.OrdinalIgnoreCase) ||
            role is "AXCheckBox" or "AXRadioButton" or "AXLink" or "AXPopUpButton" or "AXTab") return 105;
        if (role is "AXTable" or "AXOutline" or "AXList" or "AXRow" or "AXCell" or "AXScrollArea" or
            "AXToolbar" or "AXGroup" or "AXTabGroup" or "AXSplitGroup") return 90;
        if (element.Focused) return 88;
        if (role == "AXMenuItem") return 78;
        if (role == "AXMenuBarItem") return 70;
        if (!string.IsNullOrWhiteSpace(element.Title) || !string.IsNullOrWhiteSpace(element.Description) ||
            !string.IsNullOrWhiteSpace(element.Value)) return 65;
        if (element.Actions is { Count: > 0 }) return 55;
        if (role == "AXMenu") return 40;
        if (role == "AXMenuBar") return 25;
        if (role == "AXApplication") return 20;
        return 30;
    }

    private static string RoleFamily(string role) => role switch
    {
        "AXMenuItem" or "AXMenuBarItem" or "AXMenu" or "AXMenuBar" => "menu items",
        "AXGroup" or "AXSplitGroup" or "AXScrollArea" or "AXList" or "AXOutline" => "containers",
        "AXStaticText" => "text",
        var r when r.Contains("Button", StringComparison.OrdinalIgnoreCase) => "buttons",
        var r when r.Contains("Text", StringComparison.OrdinalIgnoreCase) => "text fields",
        _ => "other"
    };

    private static bool MatchesHint(AccessibilityElement e, IReadOnlyList<UiElementHint> hints)
    {
        if (hints.Count == 0) return false;
        foreach (var h in hints)
        {
            if (!e.Role.Equals(h.Role, StringComparison.OrdinalIgnoreCase)) continue;
            var labelOk = string.IsNullOrEmpty(h.Label) ||
                          e.Title.Equals(h.Label, StringComparison.OrdinalIgnoreCase);
            var descOk = string.IsNullOrEmpty(h.Description) ||
                         e.Description.Equals(h.Description, StringComparison.OrdinalIgnoreCase);
            if (labelOk && descOk && (!string.IsNullOrEmpty(h.Label) || !string.IsNullOrEmpty(h.Description)))
                return true;
        }
        return false;
    }

    private static Dictionary<string, object?> Describe(ObservationIndex obs, int index,
        Dictionary<string, int> copies, Dictionary<string, int> logicalCount,
        IReadOnlyList<string> terms, ProjectionRequest request)
    {
        var e = obs.Elements[index];
        var focusTerm = terms.FirstOrDefault(t =>
            TextNormalizer.Fold(e.Title + " " + e.Description + " " + e.Value).Contains(t, StringComparison.Ordinal));

        var isWebDomElement = e.SubRole.StartsWith(WebDomAdapter.DomSubRolePrefix, StringComparison.OrdinalIgnoreCase);
        var entry = new Dictionary<string, object?> { ["id"] = index };
        entry["role"] = e.Role;
        if (!string.IsNullOrWhiteSpace(e.Title)) entry["title"] = TextNormalizer.Compact(e.Title, 64, focusTerm);
        if (!string.IsNullOrWhiteSpace(e.Description) &&
            !(isWebDomElement && string.Equals(e.Description, e.Title, StringComparison.OrdinalIgnoreCase)))
            entry["description"] = TextNormalizer.Compact(e.Description, isWebDomElement ? 48 : 64, focusTerm);
        if (!string.IsNullOrWhiteSpace(e.Value)) entry["value"] = TextNormalizer.Compact(e.Value, 64, focusTerm);
        if (!string.IsNullOrWhiteSpace(e.Context)) entry["ctx"] = TextNormalizer.Compact(e.Context, 64, focusTerm);
        if (!e.Enabled) entry["enabled"] = false;
        if (e.Focused) entry["focused"] = true;
        if (e.Selected) entry["selected"] = true;
        // The controller only presses (or grounded-clicks when AXPress is absent on a bounded control).
        if (e.Actions?.Any(a => a.Equals("AXPress", StringComparison.OrdinalIgnoreCase)) == true)
            entry["press"] = true;
        else if (e.Enabled && e.HasBounds && AccessibilityMatcher.IsClickableRole(e.Role))
            entry["click"] = true;
        // Web DOM elements dispatch via data-nova-id (never screen coordinates), so omitting bounds
        // saves ~25 chars per element and lets crowded pages show significantly more real targets.
        if (e.HasBounds && !isWebDomElement)
            entry["bounds"] = $"{e.X},{e.Y},{e.Width}x{e.Height}";

        var flags = new List<string>();
        if (request.NewElements.Contains(index)) flags.Add("new");
        if (request.BlockedElements.Contains(index)) flags.Add("blocked");
        if (MatchesHint(e, request.PreferredHints)) flags.Add("hint");
        var identity = obs.Identity[index];
        if (copies.TryGetValue(identity, out var c) && c > 1) flags.Add($"x{c}");
        if (flags.Count > 0) entry["flags"] = flags;

        // Only label the parent when several elements share this logical identity.
        if (e.Actions is { Count: > 0 } &&
            logicalCount.TryGetValue(ObservationIndex.LogicalIdentityOf(e), out var same) && same > 1)
        {
            var under = obs.AncestorLabel(index);
            if (under.Length > 0) entry["under"] = under;
        }
        return entry;
    }
}
