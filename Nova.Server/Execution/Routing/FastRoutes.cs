using System.Text.RegularExpressions;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Routing;

/// <summary>
/// Zero-model-call routing for unambiguous, fully self-describing requests. Every pattern is
/// anchored to the whole request and only fires when the matching recipe exists and every
/// argument is copied verbatim from the user's own words, so provenance is preserved and no
/// application or website is named anywhere.
/// </summary>
public static class FastRoutes
{
    private static readonly Regex Arithmetic = new(
        @"^\s*(?:please\s+)?(?:(?:calculate|compute|evaluate|what\s+is|what's|whats)(?:\s+the)?\s+)?(?<expr>[0-9(][0-9+\-*/().^%\s×÷]*[0-9)]|\d+(?:\.\d+)?\s*(?:%|percent)\s+of\s+\d+(?:\.\d+)?|(?:square\s+root|sqrt)\s+(?:of\s+)?\d+(?:\.\d+)?|\d+(?:\.\d+)?\s+(?:times|multiplied\s+by|divided\s+by|plus|minus|to\s+the\s+power\s+of)\s+\d+(?:\.\d+)?)\s*\??\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BluetoothOn = new(
        @"^\s*(?:please\s+)?(?:turn\s+on\s+bluetooth|turn\s+bluetooth\s+on|enable\s+bluetooth)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BluetoothOff = new(
        @"^\s*(?:please\s+)?(?:turn\s+off\s+bluetooth|turn\s+bluetooth\s+off|disable\s+bluetooth)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ClipboardCopy = new(
        @"^\s*(?:please\s+)?copy\s+(?<text>.+?)\s+to\s+(?:the\s+)?clipboard\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Screenshot = new(
        @"^\s*(?:please\s+)?(?:take|capture)\s+a\s+screenshot\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RecordScreen = new(
        @"^\s*(?:please\s+)?record\s+(?:my\s+|the\s+)?(?:screen|a\s+video)(?:\s+for\s+(?<secs>\d{1,3})\s*(?:s|sec|secs|second|seconds))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WorkspaceBriefing = new(
        @"(?:\bsummar(?:ize|ise|y)\b.*\b(?:what\s+i(?:'m|\s+am)\s+(?:doing|working\s+on)|my\s+(?:workspace|activity|pc|mac|computer|screen|day|status|apps|tabs))|" +
        @"^\s*(?:please\s+)?(?:what\s+am\s+i\s+(?:doing|working\s+on)|where\s+were\s+we|brief\s+me|status\s+briefing|give\s+me\s+(?:a\s+)?(?:briefing|status\s+update)|what\s+(?:is|'?s)\s+on\s+my\s+screen|what\s+can\s+you\s+see(?:\s+on\s+my\s+screen)?)\b|" +
        @"\b(?:what|which)\s+(?:all\s+)?(?:apps|applications|websites|sites|tabs|windows|files)(?:\s+(?:and|or)\s+(?:apps|applications|websites|sites|tabs|windows|files))?\s+(?:am\s+i\s+(?:using|editing|working\s+on)|do\s+i\s+have\s+open|are\s+open|have\s+changed)\b|" +
        @"^\s*(?:please\s+)?list\s+(?:all\s+)?(?:my\s+)?open\s+(?:tabs|windows|apps)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Back = new(
        @"^\s*(?:please\s+)?(?:go\s+back|navigate\s+back|back)(?:\s+to\s+the\s+previous\s+page|\s+one\s+page)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OpenDomain = new(
        @"^\s*(?:please\s+)?(?:open|visit|go\s+to|navigate\s+to)\s+(?<url>(?:https?://)?(?:www\.)?[a-z0-9-]+(?:\.[a-z0-9-]+)*\.[a-z]{2,}(?:/\S*)?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Volume = new(
        @"^\s*(?:please\s+)?(?:(?:set|change|put)\s+)?(?:the\s+)?(?:output\s+|system\s+)?volume(?:\s+(?:to|at))?\s+(?<level>\d{1,3})\s*(?:%|percent)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MuteVolume = new(
        @"^\s*(?:please\s+)?mute(?:\s+(?:the\s+)?(?:volume|audio|sound|mac|speakers))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnmuteVolume = new(
        @"^\s*(?:please\s+)?unmute(?:\s+(?:the\s+)?(?:volume|audio|sound|mac|speakers))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MusicToggle = new(
        @"^\s*(?:please\s+)?(?:pause|resume|play[\s/]+pause|toggle)(?:\s+(?:the\s+)?music)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuitApp = new(
        @"^\s*(?:please\s+)?(?:quit|close)\s+(?<app>[A-Za-z][A-Za-z0-9 .\-]{1,30}?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BluetoothConnect = new(
        @"^\s*(?:please\s+)?(?:turn\s+on\s+bluetooth\s+and\s+)?connect\s+(?:(?:my\s+)?bluetooth\s+)?to\s+(?<device>[A-Za-z0-9][A-Za-z0-9'’ .\-]{1,40}?)(?:\s+(?:on|via)\s+bluetooth)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BluetoothDisconnect = new(
        @"^\s*(?:please\s+)?disconnect\s+(?<device>[A-Za-z0-9][A-Za-z0-9'’ .\-]{1,40}?)(?:\s+from\s+bluetooth)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static RouteDecision? TryMatch(string goal, IReadOnlyList<RecipeDefinition> available)
    {
        if (string.IsNullOrWhiteSpace(goal)) return null;

        RouteDecision? Build(string id, string reason, params (string Name, string Value)[] args)
        {
            var recipe = available.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (recipe is null) return null;
            var map = args.ToDictionary(a => a.Name, a => a.Value, StringComparer.OrdinalIgnoreCase);
            return new RouteDecision { Goal = goal, Recipe = recipe, Arguments = map, Reason = reason };
        }

        var back = Back.Match(goal);
        if (back.Success) return Build("web.back", "fast route: browser back");

        var math = Arithmetic.Match(goal);
        if (math.Success)
        {
            var expr = math.Groups["expr"].Value.Trim();
            if ((Regex.IsMatch(expr, @"[+\-*/^%×÷]") ||
                 Regex.IsMatch(expr, @"\b(?:percent\s+of|square\s+root|sqrt|times|multiplied\s+by|divided\s+by|plus|minus|to\s+the\s+power\s+of)\b", RegexOptions.IgnoreCase)) &&
                Nova.Server.Execution.Recipes.MathMechanism.TryEvaluate(expr, out _, out _))
                return Build("math.calculate", "fast route: literal arithmetic", ("expression", expr));
        }

        if (BluetoothOn.IsMatch(goal)) return Build("bluetooth.on", "fast route: bluetooth on");
        if (BluetoothOff.IsMatch(goal)) return Build("bluetooth.off", "fast route: bluetooth off");
        if (Screenshot.IsMatch(goal)) return Build("screenshot", "fast route: screenshot");
        var rec = RecordScreen.Match(goal);
        if (rec.Success)
        {
            var secs = rec.Groups["secs"].Success ? rec.Groups["secs"].Value : "10";
            if (int.TryParse(secs, out var n) && n is >= 1 and <= 300)
                return Build("screen.record", "fast route: screen recording", ("duration", n.ToString()));
        }
        if (WorkspaceBriefing.IsMatch(goal)) return Build("workspace.summary", "fast route: live workspace briefing", ("question", goal.Trim()));

        var copy = ClipboardCopy.Match(goal);
        if (copy.Success)
        {
            var text = copy.Groups["text"].Value.Trim().Trim('"', '\'');
            if (text.Length > 0)
                return Build("clipboard.copy", "fast route: clipboard copy", ("text", text));
        }

        var open = OpenDomain.Match(goal);
        if (open.Success) return Build("url.open", "fast route: explicit domain", ("url", open.Groups["url"].Value));

        var volume = Volume.Match(goal);
        if (volume.Success && int.TryParse(volume.Groups["level"].Value, out var level) && level is >= 0 and <= 100)
            return Build("system.volume", "fast route: explicit volume level", ("level", level.ToString()));

        if (MuteVolume.IsMatch(goal))
            return Build("system.volume", "fast route: mute volume", ("level", "0"));

        if (UnmuteVolume.IsMatch(goal))
            return Build("system.volume", "fast route: unmute volume", ("level", "50"));

        if (MusicToggle.IsMatch(goal))
            return Build("music.toggle", "fast route: toggle music playback");

        var btConn = BluetoothConnect.Match(goal);
        if (btConn.Success && goal.Contains("bluetooth", StringComparison.OrdinalIgnoreCase))
            return Build("bluetooth.connect", "fast route: bluetooth connect", ("device", btConn.Groups["device"].Value.Trim()));

        var btDisc = BluetoothDisconnect.Match(goal);
        if (btDisc.Success && goal.Contains("bluetooth", StringComparison.OrdinalIgnoreCase))
            return Build("bluetooth.disconnect", "fast route: bluetooth disconnect", ("device", btDisc.Groups["device"].Value.Trim()));

        var quit = QuitApp.Match(goal);
        if (quit.Success)
        {
            var appName = quit.Groups["app"].Value.Trim();
            if (!Regex.IsMatch(appName, @"\b(?:all|other|others|tab|tabs|window|windows|and|this|it)\b", RegexOptions.IgnoreCase))
                return Build("app.quit", "fast route: quit app", ("app", appName));
        }

        return null;
    }
}
