namespace Nova.Core.Computer;
public class AccessibilityElement
{
    public string Role { get; set; } = string.Empty;

    public string SubRole { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public bool Focused { get; set; }

    public bool Selected { get; set; }

    /// <summary>Concise surrounding card/row/dropdown metadata (e.g. price, upload time, rank, or select options).</summary>
    public string Context { get; set; } = string.Empty;

    /// <summary>True when a web DOM element is inside primary page content or an active overlay/menu.</summary>
    public bool InMainContent { get; set; }

    public List<string> Actions { get; set; } = new();

    public int Depth { get; set; }

    public int X { get; set; }

    public int Y { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    public bool HasBounds => Width > 0 && Height > 0;
}