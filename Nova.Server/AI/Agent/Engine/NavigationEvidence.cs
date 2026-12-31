using System.Text.RegularExpressions;
using Nova.Core.Computer;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// The only durable proof that a page actually opened: the window/tab title or the page URL
/// changed. Typing into the address field is input, not a loaded page, so its value is captured
/// only for comparison and never accepted on its own.
/// </summary>
public sealed record NavigationSnapshot(string Title, string WebAreaUrl, string AddressValue);

public static class NavigationEvidence
{
    private static readonly Regex OpenVerb = new(
        @"\b(open|navigate|visit|go\s+to|load|browse)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A destination is a URL/domain or an explicit website/web-page noun. A bare
    /// "page" is too common ("open the settings page"), so it is not a web destination.</summary>
    private static readonly Regex WebDestination = new(
        @"(https?://|www\.|\b(?:[a-z0-9-]+\.)+(?:com|org|net|io|dev|edu|gov|co|ai|app|me)\b|\bwebsite\b|\bweb\s*site\b|\bweb\s*page\b|\bhomepage\b|\bhome\s+page\b|\bbrowser\b|\burl\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UrlLike = new(
        @"^(https?://\S+|www\.\S+|(?:[a-z0-9-]+\.)+[a-z]{2,}(?:/\S*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> PlaceholderTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "new tab", "new tab page", "start page", "untitled", "untitled window",
        "about:blank", "about:start", "loading", "loading..."
    };

    /// <summary>True when the subgoal asks the browser to load a destination.</summary>
    public static bool IsPageOpenGoal(string? goal) =>
        !string.IsNullOrWhiteSpace(goal) && OpenVerb.IsMatch(goal) && WebDestination.IsMatch(goal);

    public static NavigationSnapshot Capture(ObservationIndex observation) =>
        Capture(observation.Observation);

    public static NavigationSnapshot Capture(AccessibilityObservation observation)
    {
        var elements = observation.Elements;

        // The selected tab button is the most specific page title; fall back to the tab group,
        // the front window, then the web area. Fake and real browsers populate different ones.
        var title = FirstNonBlank(
            elements.Where(e => RoleIs(e, "AXRadioButton") && SubRoleIs(e, "AXTabButton") && e.Selected)
                .Select(e => e.Title),
            elements.Where(e => RoleIs(e, "AXTabGroup")).Select(e => FirstNonBlank(e.Title, e.Value)),
            elements.Where(e => RoleIs(e, "AXWindow")).Select(e => e.Title),
            elements.Where(e => RoleIs(e, "AXWebArea")).Select(e => FirstNonBlank(e.Title, e.Description)));

        var webAreaUrl = elements
            .Where(e => RoleIs(e, "AXWebArea"))
            .Select(e => FirstNonBlank(AsUrl(e.Value), AsUrl(e.Description), AsUrl(e.Title)))
            .FirstOrDefault(value => value.Length > 0)
            ?? elements
                .Where(e => SubRoleIs(e, "dom:url"))
                .Select(e => AsUrl(e.Value))
                .FirstOrDefault(value => value.Length > 0)
            ?? string.Empty;

        var address = elements
            .Where(IsAddressBar)
            .Select(e => e.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?? string.Empty;

        return new NavigationSnapshot(title, webAreaUrl, address.Trim());
    }

    /// <summary>
    /// A real title change or a page-URL change proves navigation. A changed address field
    /// alone never does, because the user (or the planner) may only have typed there. When the
    /// request names a host, the changed title/URL must also contain that host's label, so an
    /// unrelated window change cannot be mistaken for the destination.
    /// </summary>
    public static bool TryProve(NavigationSnapshot? baseline, NavigationSnapshot fresh, out string evidence) =>
        TryProve(baseline, fresh, null, out evidence);

    public static bool TryProve(
        NavigationSnapshot? baseline, NavigationSnapshot fresh, string? goalOrUrl, out string evidence)
    {
        evidence = string.Empty;
        var token = RequiredToken(goalOrUrl);
        static string CompactAlphaNum(string value) =>
            Regex.Replace(value, @"[^a-z0-9]+", string.Empty, RegexOptions.IgnoreCase);
        bool NamesDestination(string value) =>
            token.Length == 0 ||
            value.Contains(token, StringComparison.OrdinalIgnoreCase) ||
            (token.Length >= 5 && CompactAlphaNum(value).Contains(token, StringComparison.OrdinalIgnoreCase));

        if (IsBrowserErrorTitle(fresh.Title))
            return false;

        if (IsRealTitle(fresh.Title) &&
            !string.Equals(fresh.Title, baseline?.Title ?? string.Empty, StringComparison.Ordinal) &&
            NamesDestination(fresh.Title))
        {
            evidence = $"The window/tab title changed to '{TextNormalizer.Compact(fresh.Title, 80)}'.";
            return true;
        }

        if (fresh.WebAreaUrl.Length > 0 &&
            !string.Equals(fresh.WebAreaUrl, baseline?.WebAreaUrl ?? string.Empty, StringComparison.Ordinal) &&
            NamesDestination(fresh.WebAreaUrl))
        {
            evidence = $"The page URL changed to '{TextNormalizer.Compact(fresh.WebAreaUrl, 80)}'.";
            return true;
        }

        return false;
    }

    /// <summary>The first domain label in the request ("example" for example.com), or empty.</summary>
    public static string RequiredToken(string? goalOrUrl)
    {
        if (string.IsNullOrWhiteSpace(goalOrUrl)) return string.Empty;
        var match = Regex.Match(goalOrUrl,
            @"(?:https?://)?(?:www\.)?(?<label>[a-z0-9-]{2,})\.[a-z]{2,}",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["label"].Value : string.Empty;
    }

    /// <summary>True when the address field holds a different value than the baseline.</summary>
    public static bool AddressChanged(NavigationSnapshot? baseline, NavigationSnapshot fresh) =>
        fresh.AddressValue.Length > 0 &&
        !string.Equals(fresh.AddressValue, baseline?.AddressValue ?? string.Empty, StringComparison.Ordinal);

    public static bool IsBrowserErrorTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        Regex.IsMatch(title,
            @"\b(?:network\s+error|server\s+not\s+found|page\s+load\s+error|can['’]t\s+be\s+reached|ERR_[A-Z_]+|problem\s+loading\s+page)\b",
            RegexOptions.IgnoreCase);

    public static bool IsRealTitle(string? title)
    {
        var value = (title ?? string.Empty).Trim().TrimEnd('…', '.').Trim();
        return value.Length > 0 && !PlaceholderTitles.Contains(value) && !IsBrowserErrorTitle(value);
    }

    public static bool IsAddressBar(AccessibilityElement element)
    {
        if (!IsTextEntry(element.Role)) return false;
        var label = (element.Title ?? string.Empty) + " " + (element.Description ?? string.Empty);
        return Regex.IsMatch(label,
            @"\b(address|location|url|web\s+address|address\s+bar|search\s+bar|omnibox)\b",
            RegexOptions.IgnoreCase);
    }

    private static bool IsTextEntry(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        (role.Equals("AXTextArea", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXTextField", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXComboBox", StringComparison.OrdinalIgnoreCase) ||
         role.Equals("AXTextEntryArea", StringComparison.OrdinalIgnoreCase));

    private static bool RoleIs(AccessibilityElement element, string role) =>
        element.Role.Equals(role, StringComparison.OrdinalIgnoreCase);

    private static bool SubRoleIs(AccessibilityElement element, string subRole) =>
        element.SubRole.Equals(subRole, StringComparison.OrdinalIgnoreCase);

    private static string AsUrl(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length > 0 && UrlLike.IsMatch(text) ? text : string.Empty;
    }

    private static string FirstNonBlank(params IEnumerable<string>[] sources)
    {
        foreach (var source in sources)
        {
            foreach (var value in source)
            {
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
        }

        return string.Empty;
    }

    private static string FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
}
