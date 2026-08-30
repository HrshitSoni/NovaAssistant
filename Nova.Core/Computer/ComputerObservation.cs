namespace Nova.Core.Computer;

public class ComputerObservation
{
    public string ForegroundApp { get; set; } = string.Empty;

    public string ScreenshotPath { get; set; } = string.Empty;

    public DateTime CapturedAt { get; set; }
}