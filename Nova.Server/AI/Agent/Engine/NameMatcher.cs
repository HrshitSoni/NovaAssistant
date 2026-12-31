using System.Globalization;
using System.Text;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// One place that answers "does this accessibility label name the entity the user asked for?".
/// Apps decorate the same name differently per control — "Mamma", "Mamma Rossi",
/// "Chat with Alice", "‎Start voice call with Mamma", "Mamma's iPhone" — and macOS adds
/// invisible bidi marks to some labels. Plain substring tests then either miss the entity or
/// mistake an action button ("Start voice call with Mamma") for a sloppy spelling of the name
/// ("Mamma"), which is how a correct call button got rejected three times.
///
/// Rules, in terms of whole words (never raw substrings):
///   exact   — every word equals the name:            "Mamma"          vs "mamma"
///   variant — the name starts the label:             "Mamma Rossi"    vs "mamma"
///   mention — the name appears anywhere in the label: "Start voice call with Mamma"
/// A variant is a longer spelling of the same name; a mention is a different control that
/// merely contains the name. Only exact/variant labels may replace the planner's choice.
/// </summary>
public static class NameMatcher
{
    /// <summary>
    /// Scripts written without spaces between words: each character is its own word, otherwise
    /// "给李雷打电话" would be a single token and the name "李雷" could never be found inside it.
    /// </summary>
    private static bool IsUnspacedScript(char c) =>
        c is >= '\u3040' and <= '\u30FF'   // Hiragana, Katakana
            or >= '\u3400' and <= '\u4DBF' // CJK extension A
            or >= '\u4E00' and <= '\u9FFF' // CJK unified ideographs
            or >= '\uAC00' and <= '\uD7AF' // Hangul syllables
            or >= '\uF900' and <= '\uFAFF' // CJK compatibility ideographs
            or >= '\u1100' and <= '\u11FF'; // Hangul Jamo

    /// <summary>Case/diacritic folded text with invisible formatting removed.</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var folded = TextNormalizer.Fold(value);
        var builder = new StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            // Format = bidi marks (U+200E/F, U+202A-E, U+2066-9), zero-width joiners,
            // soft hyphens, BOM. They are invisible but break equality and prefix tests.
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format) continue;
            builder.Append(ch);
        }

        return TextNormalizer.Fold(builder.ToString());
    }

    /// <summary>Whole alphanumeric words of a normalized label.</summary>
    public static IReadOnlyList<string> Tokens(string? value)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0) return Array.Empty<string>();

        var tokens = new List<string>();
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length == 0) return;
            tokens.Add(current.ToString());
            current.Clear();
        }

        foreach (var ch in normalized)
        {
            if (IsUnspacedScript(ch))
            {
                Flush();
                tokens.Add(ch.ToString());
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
                continue;
            }

            Flush();
        }

        Flush();
        return tokens;
    }

    /// <summary>Label and name are the same words in the same order.</summary>
    public static bool IsExact(string? label, string? name) => Rank(label, name) == 3;

    /// <summary>The name appears in the label as a whole-word run, in any position.</summary>
    public static bool Mentions(string? label, string? name) => Rank(label, name) >= 1;

    /// <summary>The label is the name plus words after it ("Alice Smith", "Mamma's iPhone").</summary>
    public static bool IsNameVariant(string? label, string? name) => Rank(label, name) >= 2;

    /// <summary>Best rank across several label fields (title, description, value) of one element.</summary>
    public static int BestRank(IEnumerable<string?> labels, string? name)
    {
        var best = 0;
        foreach (var label in labels)
        {
            var rank = Rank(label, name);
            if (rank > best) best = rank;
            if (best == 3) break;
        }

        return best;
    }

    /// <summary>0 = unrelated, 1 = mentions the name, 2 = name variant, 3 = exactly the name.</summary>
    public static int Rank(string? label, string? name)
    {
        var nameTokens = Tokens(name);
        if (nameTokens.Count == 0) return 0;

        var labelTokens = Tokens(label);
        if (labelTokens.Count == 0) return 0;

        if (labelTokens.Count == nameTokens.Count &&
            labelTokens.SequenceEqual(nameTokens, StringComparer.Ordinal))
            return 3;

        var at = IndexOfTokens(labelTokens, nameTokens);
        if (at < 0) return 0;

        // A label that opens with the name is a longer spelling of it ("Alice Smith");
        // the same words later in the label name a different control ("Chat with Alice").
        return at == 0 && labelTokens.Count > nameTokens.Count ? 2 : 1;
    }

    private static int IndexOfTokens(IReadOnlyList<string> labelTokens, IReadOnlyList<string> nameTokens)
    {
        for (var start = 0; start + nameTokens.Count <= labelTokens.Count; start++)
        {
            var matched = true;
            for (var i = 0; i < nameTokens.Count; i++)
            {
                if (string.Equals(labelTokens[start + i], nameTokens[i], StringComparison.Ordinal)) continue;
                matched = false;
                break;
            }

            if (matched) return start;
        }

        return -1;
    }
}
