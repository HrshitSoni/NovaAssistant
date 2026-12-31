namespace Nova.MacAgent.Computer.Accessibility.Queries;

public class AccessibilityQuery
{
    public string Role { get; set; } = string.Empty;
    public string TitleEquals { get; set; } = string.Empty;
    public string TitleContains { get; set; } = string.Empty;
    public string DescriptionContains { get; set; } = string.Empty;
    public string ValueContains { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public bool? Focused { get; set; }
    public bool? Enabled { get; set; }
    public bool? Selected { get; set; }
    public int MaxDepth { get; set; } = 8;
    public int MaxResults { get; set; } = 10;
}
