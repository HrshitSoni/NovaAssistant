using System.Diagnostics;

namespace Nova.MacAgent.Tools;

public class MacScreenshot
{
    public string Capture()
    {
        var screenshotDirectory =
            "/Users/harshitsoni/Assistant/NovaAssistant/Screenshots";

        Directory.CreateDirectory(screenshotDirectory);

        var filePath = Path.Combine(
            screenshotDirectory,
            $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png");

        var process = new Process();

        process.StartInfo = new ProcessStartInfo
        {
            FileName = "screencapture",
            Arguments = $"-x \"{filePath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        process.Start();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            var error = process.StandardError.ReadToEnd();

            throw new InvalidOperationException(
                $"Screenshot failed: {error}");
        }

        if (!File.Exists(filePath))
        {
            throw new InvalidOperationException(
                "Screenshot file was not created.");
        }

        Console.WriteLine(
            $"Screenshot captured: {filePath}");

        return filePath;
    }
}