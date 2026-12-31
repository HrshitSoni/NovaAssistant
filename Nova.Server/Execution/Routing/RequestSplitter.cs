using System.Text;
using System.Text.RegularExpressions;

namespace Nova.Server.Execution.Routing;

/// <summary>
/// Deterministically splits compound user requests ("open X and connect Y",
/// "turn on X then set Y") into ordered clauses, while never splitting inside
/// quotes or message/note/search text on the word "and".
/// </summary>
public static class RequestSplitter
{
    private static readonly Regex LeadingActionVerb = new(
        @"^(?:please\s+|then\s+)?(?:open|launch|start|close|quit|connect|disconnect|pair|unpair|" +
        @"turn|switch|enable|disable|toggle|set|adjust|change|mute|unmute|increase|decrease|" +
        @"copy|paste|search|find|google|look\s+up|compose|draft|send|email|mail|call|dial|" +
        @"calculate|compute|solve|remember|tell\s+me|" +
        @"create|make|add|new|take|capture|play|pause|stop|resume|press|click|tap|" +
        @"go|navigate|visit|browse|load|show|notify|remind)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TextIntroducer = new(
        @"\b(?:saying|say|called|titled|named|with\s+text|with\s+body|with\s+message|" +
        @"to\s+say|to\s+buy|to\s+get|search(?:\s+the\s+web)?\s+for|look\s+up|copy|about)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OpenSiteOrApp = new(
        @"^(?:please\s+)?(?:open|launch|visit|go\s+to|navigate\s+to|load)\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DependentFollowUp = new(
        @"^(?:open\s+(?:a|an|any|the|first|second|third|top|next)\b|play\b|click\b|select\b|choose\b|search\s+for\b|find\b|fill\b|type\b|enter\b|submit\b|scroll\b|watch\b|read\b|tell\s+me\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StrictInAppFollowUp = new(
        @"^(?:search\s+for\b|find\b|click\b|select\b|choose\b|fill\b|type\b|enter\b|submit\b|scroll\b|open\s+(?:a|an|any|the|first|second|third|top|next)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitWebSearch = new(
        @"\b(?:search\s+(?:the\s+)?web|web\s+search|google(?:\s+for)?|search\s+online|find\s+online)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IndependentCapabilityHint = new(
        @"\b(?:bluetooth|volume|clipboard|screenshot|notification|reminder|note|brightness|call|email|mail|" +
        @"(?:open|running)\s+apps?|apps?\s+(?:i\s+)?(?:currently\s+)?have\s+open|browser\s+tabs?|git\s+branch|what\s+i\s+am\s+doing)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Separator = new(
        @"\s*(?:;|\band\s+then\b|\bafter\s+that\b|\bafterwards\b|,\s*then\b|,\s*and\b|\bthen\b|\band\b|,)\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<string> Split(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return Array.Empty<string>();
        var trimmed = goal.Trim();

        // Mask quoted spans so we never split on "and" / "then" / ";" inside quotes.
        var (masked, literals) = MaskQuotes(trimmed);
        var matches = Separator.Matches(masked);
        if (matches.Count == 0) return new[] { trimmed };

        var clauses = new List<string>();
        var start = 0;

        foreach (Match match in matches)
        {
            var sep = match.Value.Trim();
            var left = Unmask(masked[start..match.Index], literals).Trim().TrimEnd(',');
            var right = Unmask(masked[(match.Index + match.Length)..], literals).Trim();

            if (left.Length == 0 || right.Length == 0) continue;

            // Only split on "and" / "then" / ";" when the right-hand side is clearly a new action
            // AND the left-hand side is not introducing free-form text (message/note/search query)
            // AND the right-hand side is not a dependent in-page continuation of opening a site/app.
            var isAndOrComma = sep.Equals("and", StringComparison.OrdinalIgnoreCase) ||
                               sep == "," ||
                               Regex.IsMatch(sep, @"^,\s*and$", RegexOptions.IgnoreCase);
            if (!LeadingActionVerb.IsMatch(right)) continue;
            if (isAndOrComma && TextIntroducer.IsMatch(left) && !HasExplicitSeparatorOrSecondTarget(left)) continue;
            if (OpenSiteOrApp.IsMatch(left) && !ExplicitWebSearch.IsMatch(right))
            {
                if (StrictInAppFollowUp.IsMatch(right)) continue;
                if (DependentFollowUp.IsMatch(right) && !IndependentCapabilityHint.IsMatch(right)) continue;
            }

            clauses.Add(left);
            start = match.Index + match.Length;
        }

        var tail = Unmask(masked[start..], literals).Trim().TrimEnd(',');
        if (tail.Length > 0) clauses.Add(tail);

        return clauses.Count > 1 ? clauses : new[] { trimmed };
    }

    private static bool HasExplicitSeparatorOrSecondTarget(string left) =>
        // e.g. "copy 'a and b' to the clipboard" has a closing target; "copy peanut butter" does not.
        left.Contains("to clipboard", StringComparison.OrdinalIgnoreCase) ||
        left.Contains("to the clipboard", StringComparison.OrdinalIgnoreCase);

    private static (string Masked, List<string> Literals) MaskQuotes(string input)
    {
        var sb = new StringBuilder(input.Length);
        var literals = new List<string>();
        char quote = '\0';
        var quoteStart = -1;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (quote == '\0')
            {
                if (c is '"' or '\'')
                {
                    quote = c;
                    quoteStart = i;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == quote)
            {
                literals.Add(input[quoteStart..(i + 1)]);
                sb.Append($"__Q{literals.Count - 1}__");
                quote = '\0';
            }
        }

        if (quote != '\0') sb.Append(input[quoteStart..]);
        return (sb.ToString(), literals);
    }

    private static string Unmask(string text, List<string> literals)
    {
        for (var i = 0; i < literals.Count; i++)
            text = text.Replace($"__Q{i}__", literals[i], StringComparison.Ordinal);
        return text;
    }
}
