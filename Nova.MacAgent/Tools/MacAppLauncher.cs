using System.Diagnostics;

namespace Nova.MacAgent.Tools;

public class MacAppLauncher
{
    public void OpenApp(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            throw new ArgumentException(
                "App name cannot be empty.");
        }

        var process = new Process();

        process.StartInfo = new ProcessStartInfo
        {
            FileName = "open",
            Arguments = $"-a \"{appName}\"",
            UseShellExecute = false
        };

        process.Start();

        Console.WriteLine(
            $"Opening application: {appName}");
    }
}