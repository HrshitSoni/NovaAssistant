namespace Nova.Core.Computer;
public class AccessibilityObservation
{
    public string Application { get; set; } = string.Empty;

    public string BundleId { get; set; } = string.Empty;

    public DateTime CapturedAt { get; set; }

    public int ScrollY { get; set; }

    public int MaxScrollY { get; set; }

    public List<AccessibilityElement> Elements { get; set; } = new();
}
