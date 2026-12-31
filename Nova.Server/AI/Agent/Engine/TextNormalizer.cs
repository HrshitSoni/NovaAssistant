using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// Text comparison that mirrors the macOS helpers: case-insensitive and
/// diacritic-insensitive (the Swift scripts use .caseInsensitive and
/// .diacriticInsensitive). Used so a selector accepted here is also accepted
/// by the device, and vice versa.
/// </summary>
public static class TextNormalizer
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Lower-case, strip diacritics, collapse whitespace.</summary>
    public static string Fold(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var text = Whitespace.Replace(value.Trim(), " ");
        string decomposed;
        try
        {
            decomposed = text.Normalize(NormalizationForm.FormD);
        }
        catch (Exception ex) when (ex is ArgumentException or PlatformNotSupportedException)
        {
            decomposed = text;
        }

        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                builder.Append(ch);
        }
        return builder.ToString().ToLowerInvariant();
    }

    public static bool EqualsFolded(string? actual, string? expected) =>
        string.Equals(Fold(actual), Fold(expected), StringComparison.Ordinal);

    public static bool ContainsFolded(string? actual, string? expected)
    {
        var needle = Fold(expected);
        return needle.Length == 0 || Fold(actual).Contains(needle, StringComparison.Ordinal);
    }

    /// <summary>
    /// Same rule as the device: a single alphanumeric token must match a whole
    /// word ("Find" must not match "Finder"); anything else is a substring match.
    /// </summary>
    public static bool ContainsTitle(string? actual, string? expected)
    {
        var needle = Fold(expected);
        if (needle.Length == 0) return true;
        var haystack = Fold(actual);
        if (!needle.All(char.IsLetterOrDigit))
            return haystack.Contains(needle, StringComparison.Ordinal);

        var start = 0;
        while (start < haystack.Length)
        {
            var index = haystack.IndexOf(needle, start, StringComparison.Ordinal);
            if (index < 0) return false;
            var beforeIsWord = index > 0 && char.IsLetterOrDigit(haystack[index - 1]);
            var end = index + needle.Length;
            var afterIsWord = end < haystack.Length && char.IsLetterOrDigit(haystack[end]);
            if (!beforeIsWord && !afterIsWord) return true;
            start = index + 1;
        }
        return false;
    }

    /// <summary>Trims to <paramref name="max"/> characters, keeping a window around <paramref name="focusTerm"/> when it would be cut off.</summary>
    public static string Compact(string? value, int max, string? focusTerm = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var normalized = Whitespace.Replace(value.Trim(), " ");
        if (normalized.Length <= max) return normalized;

        if (!string.IsNullOrWhiteSpace(focusTerm))
        {
            var at = normalized.IndexOf(focusTerm, StringComparison.OrdinalIgnoreCase);
            if (at >= max - 8)
            {
                var from = Math.Max(0, at - (max / 3));
                var length = Math.Min(max, normalized.Length - from);
                return "…" + normalized.Substring(from, length);
            }
        }
        return normalized[..max] + "…";
    }
}
