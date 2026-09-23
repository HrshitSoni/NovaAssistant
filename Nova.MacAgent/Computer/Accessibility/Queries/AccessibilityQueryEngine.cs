namespace Nova.MacAgent.Computer.Accessibility.Queries;

public class AccessibilityQueryEngine
{
    public IReadOnlyList<MacAccessibilityElement> Find(
        IReadOnlyList<MacAccessibilityElement> elements,
        AccessibilityQuery query)
    {
        var maxResults =
            query.MaxResults <= 0
                ? 10
                : query.MaxResults;

        return elements
            .Where(element => Matches(element, query))
            .Take(maxResults)
            .ToList();
    }

    private static bool Matches(
        MacAccessibilityElement element,
        AccessibilityQuery query)
    {
        if (!MatchesText(element.Role, query.Role))
            return false;

        if (!ContainsText(element.Title, query.TitleContains))
            return false;

        if (!ContainsText(element.Description, query.DescriptionContains))
            return false;

        if (!ContainsText(element.Value, query.ValueContains))
            return false;

        if (!string.IsNullOrWhiteSpace(query.Action) &&
            !element.Actions.Any(action =>
                action.Equals(
                    query.Action,
                    StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (query.Focused is not null &&
            element.Focused != query.Focused.Value)
        {
            return false;
        }

        if (query.Enabled is not null &&
            element.Enabled != query.Enabled.Value)
        {
            return false;
        }

        if (query.Selected is not null &&
            element.Selected != query.Selected.Value)
        {
            return false;
        }

        return true;
    }

    private static bool MatchesText(
        string actual,
        string expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return true;

        return actual.Equals(
            expected,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsText(
        string actual,
        string expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return true;

        return actual.Contains(
            expected,
            StringComparison.OrdinalIgnoreCase);
    }
}
