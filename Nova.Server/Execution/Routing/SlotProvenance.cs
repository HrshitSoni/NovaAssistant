using System.Text.RegularExpressions;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Routing;

/// <summary>
/// Checks that every slot value proposed by the router actually came from the user's request.
/// Prevents a model from inventing a device, contact, URL, message, or number.
/// </summary>
public static class SlotProvenance
{
    public static IReadOnlyList<string> Filter(
        string goal,
        RecipeDefinition recipe,
        IDictionary<string, string> arguments)
    {
        var rejected = new List<string>();
        foreach (var key in arguments.Keys.ToList())
        {
            var value = arguments[key];
            if (string.IsNullOrWhiteSpace(value))
            {
                arguments.Remove(key);
                continue;
            }

            var param = recipe.Params.FirstOrDefault(p =>
                p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (param is { Grounded: false }) continue;

            if (!IsGroundedInGoal(value, goal, param?.Type))
            {
                arguments.Remove(key);
                rejected.Add(key);
                continue;
            }

            // A 'url' parameter must actually look like a URL or domain (scheme or host.tld),
            // never a bare word like "codeforces" which would turn into an invalid "https://codeforces".
            if (key.Equals("url", StringComparison.OrdinalIgnoreCase) && !LooksLikeUrlOrDomain(value))
            {
                arguments.Remove(key);
                rejected.Add(key);
            }
        }

        return rejected;
    }

    public static bool LooksLikeUrlOrDomain(string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsWhiteSpace)) return false;
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                   (!string.IsNullOrWhiteSpace(uri.Host)
                       ? uri.Host.Contains('.') || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                       : true);
        }
        return trimmed.Contains('.') || trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGroundedInGoal(string value, string goal, string? type = null)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(goal)) return false;

        var foldedGoal = TextNormalizer.Fold(goal);
        var foldedValue = TextNormalizer.Fold(value);
        if (foldedValue.Length == 0) return false;

        if (foldedGoal.Contains(foldedValue, StringComparison.Ordinal)) return true;

        // URLs may be normalized with https:// or www. by the router ("github.com" -> "https://github.com").
        var strippedValue = StripUrl(foldedValue);
        var strippedGoal = StripUrl(foldedGoal);
        if (strippedValue.Length > 0 && strippedGoal.Contains(strippedValue, StringComparison.Ordinal))
            return true;

        if (string.Equals(type, "number", StringComparison.OrdinalIgnoreCase))
        {
            var number = value.Trim();
            return Regex.IsMatch(goal, $@"(?<![\d.]){Regex.Escape(number)}(?![\d.])");
        }

        // Word-order-insensitive check for names like "JBL Flip Essential 3 SE" vs "JBL essential flip 3 SE".
        var valueTokens = Tokens(foldedValue);
        if (valueTokens.Count == 0) return false;
        var goalTokens = Tokens(foldedGoal).ToHashSet(StringComparer.Ordinal);
        return valueTokens.All(goalTokens.Contains);
    }

    private static string StripUrl(string value) =>
        Regex.Replace(value, @"^https?://(www\.)?", string.Empty).TrimEnd('/');

    private static List<string> Tokens(string text) =>
        Regex.Matches(text, @"[\p{L}\p{N}]+")
            .Select(m => m.Value)
            .Where(t => t.Length > 0)
            .ToList();
}
