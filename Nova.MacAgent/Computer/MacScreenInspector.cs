using Nova.Core.Computer;
using Nova.MacAgent.Tools;

namespace Nova.MacAgent.Computer;

public class MacScreenInspector
{
    private readonly MacApplicationController _applicationController;
    private readonly MacScreenshot _screenshot;

    public MacScreenInspector(
        MacApplicationController applicationController,
        MacScreenshot screenshot)
    {
        _applicationController = applicationController;
        _screenshot = screenshot;
    }

    public ComputerObservation Inspect()
    {
        var foregroundApp =
            _applicationController.GetForegroundApp();

        var screenshotPath =
            _screenshot.Capture();

        return new ComputerObservation
        {
            ForegroundApp = foregroundApp,
            ScreenshotPath = screenshotPath,
            CapturedAt = DateTime.UtcNow
        };
    }
}