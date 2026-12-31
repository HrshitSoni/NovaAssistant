namespace Nova.Server.Knowledge.Applications;

/// <summary>
/// One command in a reusable accessibility capability recipe.
/// Argument values may contain {{parameterName}} placeholders resolved from
/// the current capability arguments at execution time.
/// </summary>
public class AccessibilityCapabilityStep
{
    public string CommandType { get; set; } = string.Empty;

    public Dictionary<string, string> Arguments { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// For computer.query_accessibility, fail this recipe step if the query
    /// returns no matching accessibility elements.
    /// </summary>
    public bool RequireMatch { get; set; }
}
