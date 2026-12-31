namespace Nova.MacAgent.Computer.Accessibility;

public class MacAccessibilityElement
{
    public int Depth { get; set; }

    public string Role { get; set; } = string.Empty;

    public string SubRole { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public bool Focused { get; set; }

    public bool Selected { get; set; }

    public List<string> Actions { get; set; } = new();

    public int X { get; set; }

    public int Y { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }
}
