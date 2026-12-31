namespace Nova.MacAgent.Computer.Accessibility.Queries;

public class AccessibilityQueryEngine
{
    public IReadOnlyList<MacAccessibilityElement> Find(
        IReadOnlyList<MacAccessibilityElement> elements,
        AccessibilityQuery query)
    {
        var maxResults = query.MaxResults <= 0 ? 10 : Math.Min(query.MaxResults, 1000);
        var maxDepth = query.MaxDepth < 0 ? 0 : Math.Min(query.MaxDepth, 30);

        return elements
            .Where(element => element.Depth <= maxDepth)
            .Where(element => Matches(element, query))
            .Take(maxResults)
            .ToList();
    }

    private static bool Matches(MacAccessibilityElement element, AccessibilityQuery query)
    {
        if (!MatchesText(element.Role, query.Role)) return false;
        if (!string.IsNullOrWhiteSpace(query.TitleEquals) &&
            !EqualsText(element.Title, query.TitleEquals)) return false;
        if (!ContainsTitleText(element.Title, query.TitleContains)) return false;
        if (!ContainsText(element.Description, query.DescriptionContains)) return false;
        if (!ContainsText(element.Value, query.ValueContains)) return false;
        if (!string.IsNullOrWhiteSpace(query.Action) &&
            !element.Actions.Any(action => action.Equals(query.Action, StringComparison.OrdinalIgnoreCase))) return false;
        if (query.Focused is not null && element.Focused != query.Focused.Value) return false;
        if (query.Enabled is not null && element.Enabled != query.Enabled.Value) return false;
        if (query.Selected is not null && element.Selected != query.Selected.Value) return false;
        return true;
    }

    private static bool MatchesText(string actual, string expected) =>
        string.IsNullOrWhiteSpace(expected) || EqualsText(actual, expected);

    private static bool EqualsText(string actual, string expected) =>
        actual.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsTitleText(string actual, string expected)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;
        if (!expected.All(char.IsLetterOrDigit))
            return actual.Contains(expected, StringComparison.OrdinalIgnoreCase);

        var start = 0;
        while (start < actual.Length)
        {
            var index = actual.IndexOf(expected, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var beforeIsWord = index > 0 && char.IsLetterOrDigit(actual[index - 1]);
            var end = index + expected.Length;
            var afterIsWord = end < actual.Length && char.IsLetterOrDigit(actual[end]);
            if (!beforeIsWord && !afterIsWord) return true;
            start = index + 1;
        }
        return false;
    }

    private static bool ContainsText(string actual, string expected) =>
        string.IsNullOrWhiteSpace(expected) ||
        actual.Contains(expected, StringComparison.OrdinalIgnoreCase);
}
