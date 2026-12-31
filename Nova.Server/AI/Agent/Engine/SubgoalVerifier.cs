using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Computer;

namespace Nova.Server.AI.Agent.Engine;

public sealed class EvidenceClaim
{
    public string Message { get; init; } = string.Empty;

    /// <summary>Identities (not ids) of the elements the planner cited, resolved when it cited them.</summary>
    public IReadOnlyList<string> EvidenceIdentities { get; init; } = Array.Empty<string>();
}

public sealed class VerificationResult
{
    public bool Verified { get; init; }
    public string Evidence { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;

    /// <summary>Re-observing without acting could still change the answer (delayed UI transition).</summary>
    public bool MayImproveByWaiting { get; init; }

    public static VerificationResult Ok(string evidence) => new() { Verified = true, Evidence = evidence };
    public static VerificationResult No(string reason, bool wait = true) => new() { Reason = reason, MayImproveByWaiting = wait };
}

/// <summary>
/// Decides, from a fresh observation, whether a subgoal's outcome is observable.
/// A successful command, an activated app, a clicked button and a model saying
/// "done" are never enough on their own.
/// </summary>
public static class SubgoalVerifier
{
    public static VerificationResult Verify(AgentExecutionState state, SubgoalState sub, ObservationIndex fresh,
        EvidenceClaim claim, IReadOnlyList<string> inputs)
    {
        var executed = state.LedgerFor(sub.Index)
            .Where(r => r.Outcome is ActionOutcome.Succeeded or ActionOutcome.SucceededNoEffect)
            .ToList();

        if (executed.Count > 0 && fresh.Generation <= executed.Max(r => r.GenerationBefore))
            return VerificationResult.No("The observation is older than the last action; re-observe first.");

        // 1. Every explicit value the user gave must be observable (right name, right text).
        foreach (var input in inputs)
        {
            var folded = TextNormalizer.Fold(input);
            if (folded.Length < 2) continue;
            var visible = fresh.Elements.Any(e =>
                TextNormalizer.Fold(e.Title).Contains(folded, StringComparison.Ordinal) ||
                TextNormalizer.Fold(e.Description).Contains(folded, StringComparison.Ordinal) ||
                TextNormalizer.Fold(e.Value).Contains(folded, StringComparison.Ordinal) ||
                TextNormalizer.Fold(e.Context).Contains(folded, StringComparison.Ordinal));
            if (!visible)
                return VerificationResult.No($"The value '{TextNormalizer.Compact(input, 40)}' is not visible in the current UI.");
        }

        var delta = fresh.NewOrChangedSince(sub.Baseline);
        var cited = claim.EvidenceIdentities
            .Select(fresh.IndexOfIdentity).Where(i => i >= 0).ToHashSet();

        if (executed.Count == 0)
        {
            return cited.Count > 0
                ? VerificationResult.Ok($"Already true: {string.Join("; ", cited.Take(3).Select(fresh.LabelOf))}")
                : VerificationResult.No("No evidence was cited. Cite the ids of listed elements that show the outcome.", wait: false);
        }

        // Opening a page is proven only by a real window/tab title or page-URL change. The URL
        // text in the address field is where the planner typed, so it is never proof by itself.
        if (NavigationEvidence.IsPageOpenGoal(sub.Goal))
        {
            var freshNavigation = NavigationEvidence.Capture(fresh);
            if (!NavigationEvidence.TryProve(sub.NavigationBaseline, freshNavigation, sub.Goal, out _))
            {
                var typedOnly = NavigationEvidence.AddressChanged(sub.NavigationBaseline, freshNavigation);
                return VerificationResult.No(
                    typedOnly
                        ? "Typing in the address bar is not proof the page opened: the window/tab title and page URL are unchanged. Press Enter to load the page, then cite the changed title or URL."
                        : "The page did not visibly open: the window/tab title and the page URL are unchanged. Load the page, then cite the changed title or URL.",
                    wait: true);
            }
        }

        // 2. Media playback goals (play/watch/listen) are never proven by typing into a search box,
        // sitting on a search results page, or toggling a miniplayer playing a different item;
        // on web pages they require active playback on a non-search page matching the requested item.
        if (IsMediaPlaybackGoal(sub.Goal))
        {
            if (TryVerifyMediaPlayback(fresh, sub, inputs, out var mediaEvidence))
                return VerificationResult.Ok(mediaEvidence);

            var onlyTyped = executed.All(r => r.Type is "computer.type" or "computer.set_accessibility_value" or "computer.edit_accessibility_value");
            if (onlyTyped)
                return VerificationResult.No(
                    "Typing into a search box does not play media. Submit the search, click a playable result, then verify playback.",
                    wait: false);

            var pageUrl = ExtractPageUrl(fresh);
            if (IsSearchResultsUrl(pageUrl))
                return VerificationResult.No(
                    "Still on a search results page, not playing the requested item. Click a matching result link to open and play it (do not click a miniplayer or preview).",
                    wait: false);

            var hasWebDom = fresh.Elements.Any(e => string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase));
            if (hasWebDom && !PageTitleMatchesMediaTarget(fresh, sub, inputs))
                return VerificationResult.No(
                    "The current browser page does not match the requested media item yet. Open the matching result link and start playback.",
                    wait: true);
        }

        // 3. Typed text is verifiable on its own ONLY when the subgoal itself is a text-entry step,
        // never when the subgoal requires a further action (play, search, submit, click, send, call...).
        var onlyInput = executed.All(r => r.Risk is ActionRisk.Input or ActionRisk.Navigation or ActionRisk.Interaction);
        if (onlyInput && !RequiresOutcomeBeyondTyping(sub.Goal))
        {
            var typed = executed.Where(r => r.Type is "computer.type" or "computer.set_accessibility_value" or "computer.edit_accessibility_value")
                .Select(TypedText).Where(t => t.Length > 0).ToList();
            if (typed.Count > 0)
            {
                var field = fresh.Elements.Select((e, i) => (e, i))
                    .FirstOrDefault(x => AccessibilityMatcher.IsTextEntryRole(x.e.Role) &&
                        !NavigationEvidence.IsAddressBar(x.e) &&
                        typed.Any(t => x.e.Value.Contains(t, StringComparison.Ordinal)));
                if (field.e is not null)
                    return VerificationResult.Ok($"The entered text is visible in {fresh.LabelOf(field.i)}.");
            }
        }

        // 3. Otherwise the UI must have changed, and the cited evidence must be part of the change.
        if (cited.Count == 0)
            return VerificationResult.No("No evidence was cited. Cite ids of listed elements that are new or changed and show the outcome.", wait: false);

        var proof = cited.Where(delta.Contains).ToList();
        if (proof.Count > 0)
            return VerificationResult.Ok(string.Join("; ", proof.Take(3).Select(i => "new/changed " + fresh.LabelOf(i))));

        return VerificationResult.No(delta.Count == 0
            ? "The UI has not changed since the action, so the outcome is not observable yet."
            : "The cited elements existed before the action; they do not show its result.");
    }

    private static readonly Regex BeyondTypingVerbs = new(
        @"\b(?:play|watch|listen|search\s+for|find|look\s+up|submit|send|call|dial|click|press|select|open|navigate|go\s+to|visit|load|browse|buy|book|download|delete|connect|login|sign\s+in|summarize|summarise|list|read|tell|extract|describe|explain|identify)\b|^\s*search\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MediaPlaybackVerbs = new(
        @"\b(?:play|watch|listen\s+to)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> MediaStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "play", "watch", "listen", "to", "the", "a", "an", "song", "video", "track", "music",
        "audio", "movie", "clip", "on", "in", "first", "result", "official", "full", "please"
    };

    public static bool RequiresOutcomeBeyondTyping(string? goal) =>
        !string.IsNullOrWhiteSpace(goal) && BeyondTypingVerbs.IsMatch(goal);

    public static bool IsMediaPlaybackGoal(string? goal) =>
        !string.IsNullOrWhiteSpace(goal) && MediaPlaybackVerbs.IsMatch(goal);

    /// <summary>
    /// True when the live observation reports active media playback AND the window/page title
    /// matches the requested media item (so a previously playing unrelated track does not count).
    /// </summary>
    public static bool TryVerifyMediaPlayback(
        ObservationIndex fresh, SubgoalState sub, IReadOnlyList<string> inputs, out string evidence)
    {
        evidence = string.Empty;
        var playing = fresh.Elements.Any(e =>
            e.Description.Contains("media playing", StringComparison.OrdinalIgnoreCase) ||
            e.Description.Contains("video playing", StringComparison.OrdinalIgnoreCase));
        if (!playing) return false;

        var windowEl = fresh.Elements
            .FirstOrDefault(e => e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Title));
        var windowTitle = windowEl?.Title ?? string.Empty;
        if (string.IsNullOrWhiteSpace(windowTitle)) return false;

        // A search results listing page (e.g. /results?search_query=... or /search?q=...) must never
        // satisfy a media playback goal even if an inline hover preview or banner <video> plays.
        var pageUrl = ExtractPageUrl(fresh);
        if (IsSearchResultsUrl(pageUrl)) return false;

        var foldedTitle = TextNormalizer.Fold(windowTitle);

        // Extract meaningful target tokens from explicit inputs or the subgoal wording.
        var targetTokens = new List<string>();
        foreach (var input in inputs)
        {
            foreach (Match m in Regex.Matches(TextNormalizer.Fold(input), @"[a-z0-9]+"))
                if (m.Value.Length >= 2 && !MediaStopWords.Contains(m.Value))
                    targetTokens.Add(m.Value);
        }
        if (targetTokens.Count == 0)
        {
            foreach (Match m in Regex.Matches(TextNormalizer.Fold(sub.Goal), @"[a-z0-9]+"))
                if (m.Value.Length >= 2 && !MediaStopWords.Contains(m.Value))
                    targetTokens.Add(m.Value);
        }

        targetTokens = targetTokens.Distinct(StringComparer.Ordinal).ToList();
        if (targetTokens.Count > 0 && !targetTokens.Any(t => foldedTitle.Contains(t, StringComparison.Ordinal)))
            return false;

        evidence = $"Media playing on matching page: '{windowTitle}'.";
        return true;
    }

    /// <summary>
    /// Generic URL check for search-results listing pages across sites (/results, /search,
    /// ?search_query=, ?q=, ?k=) so inline hover previews on a search page never pass as playback.
    /// </summary>
    private static bool PageTitleMatchesMediaTarget(
        ObservationIndex fresh, SubgoalState sub, IReadOnlyList<string> inputs)
    {
        var windowTitle = fresh.Elements
            .FirstOrDefault(e => e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Title))
            ?.Title ?? string.Empty;
        if (string.IsNullOrWhiteSpace(windowTitle)) return false;

        var foldedTitle = TextNormalizer.Fold(windowTitle);
        var targetTokens = new List<string>();
        foreach (var input in inputs)
        {
            foreach (Match m in Regex.Matches(TextNormalizer.Fold(input), @"[a-z0-9]+"))
                if (m.Value.Length >= 2 && !MediaStopWords.Contains(m.Value))
                    targetTokens.Add(m.Value);
        }
        if (targetTokens.Count == 0)
        {
            foreach (Match m in Regex.Matches(TextNormalizer.Fold(sub.Goal), @"[a-z0-9]+"))
                if (m.Value.Length >= 2 && !MediaStopWords.Contains(m.Value))
                    targetTokens.Add(m.Value);
        }

        targetTokens = targetTokens.Distinct(StringComparer.Ordinal).ToList();
        return targetTokens.Count == 0 || targetTokens.Any(t => foldedTitle.Contains(t, StringComparison.Ordinal));
    }

    private static string ExtractPageUrl(ObservationIndex fresh)
    {
        var windowUrl = fresh.Elements
            .FirstOrDefault(e => e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Value))
            ?.Value;
        if (!string.IsNullOrWhiteSpace(windowUrl)) return windowUrl;
        return fresh.Elements
            .FirstOrDefault(e => string.Equals(e.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Value))
            ?.Value ?? string.Empty;
    }

    public static bool IsSearchResultsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        var path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        if (path.EndsWith("/results", StringComparison.Ordinal) ||
            path.EndsWith("/search", StringComparison.Ordinal) ||
            path.Contains("/search/", StringComparison.Ordinal))
            return true;

        var query = uri.Query ?? string.Empty;
        return Regex.IsMatch(query, @"(?:^|[?&])(?:search_query|q|query|k)=", RegexOptions.IgnoreCase);
    }

    private static string TypedText(ActionRecord r)
    {
        string Arg(string k) => r.Action.Arguments.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return r.Type == "computer.set_accessibility_value" ? Arg("value") : Arg("text");
    }

    /// <summary>An application launch is proven by it being foreground with a real window in the tree.</summary>
    public static VerificationResult VerifyLaunch(bool foregroundMatches, ObservationIndex fresh, string? applicationName = null)
    {
        if (!foregroundMatches) return VerificationResult.No("The application is not in the foreground.");

        var windows = fresh.Elements.Select((e, i) => (e, i))
            .Where(x => x.e.Role.Equals("AXWindow", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (windows.Count == 0)
            return VerificationResult.No("The application is foreground but exposes no window yet.");

        // A launch dialog (TextEdit's "Open", a save sheet) is a window too, but it is not a
        // main window: never present it as one. Some apps (TextEdit) open straight into a
        // dialog, so it still proves the app launched; the evidence just says so plainly.
        var main = windows.Where(x => !IsDialogWindow(x.e)).ToList();
        var candidates = main.Count > 0 ? main : windows;

        // Prefer the window that belongs to the app over any other auxiliary window.
        var appName = (applicationName ?? string.Empty).Trim();
        if (appName.Length > 0)
        {
            var named = candidates.FirstOrDefault(x =>
                x.e.Title.Contains(appName, StringComparison.OrdinalIgnoreCase));
            if (named.e is not null)
                return VerificationResult.Ok($"Foreground application exposes {fresh.LabelOf(named.i)}.");
        }

        if (main.Count == 0)
        {
            var dialog = windows[0];
            return VerificationResult.Ok(
                $"Foreground application shows its launch dialog {fresh.LabelOf(dialog.i)}; no document window is open yet.");
        }

        var standard = main.FirstOrDefault(x =>
            x.e.SubRole.Equals("AXStandardWindow", StringComparison.OrdinalIgnoreCase));
        var chosen = standard.e is not null ? standard : main[0];
        var detail = standard.e is not null
            ? "."
            : " (no standard main window is visible yet).";
        return VerificationResult.Ok($"Foreground application exposes {fresh.LabelOf(chosen.i)}{detail}");
    }

    /// <summary>Dialog/sheet windows and well-known prompt titles that never mean "the app is ready".</summary>
    private static bool IsDialogWindow(AccessibilityElement element)
    {
        var subRole = (element.SubRole ?? string.Empty).Trim();
        if (subRole.Equals("AXDialog", StringComparison.OrdinalIgnoreCase) ||
            subRole.Equals("AXSystemDialog", StringComparison.OrdinalIgnoreCase) ||
            subRole.Equals("AXSheet", StringComparison.OrdinalIgnoreCase))
            return true;

        var title = (element.Title ?? string.Empty).Trim().TrimEnd('…', '.').Trim();
        if (title.Length == 0) return false;

        return DialogTitles.Contains(title) ||
               title.EndsWith('?') ||
               title.StartsWith("Do you want", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> DialogTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Open", "Open File", "Open Folder", "Open Document", "Save", "Save As", "Save Changes",
        "Choose", "Choose File", "Choose Folder", "Select", "Select File", "Select Folder",
        "Print", "Export", "Import", "Browse", "Browse Files", "Rename", "Move", "Duplicate",
        "Go to Folder", "Go to the folder", "Find", "Replace", "Fonts", "Colors",
        "Unsaved Changes", "Confirm", "Warning", "Error"
    };
}
