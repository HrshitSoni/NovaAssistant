using System;
using System.Diagnostics;

namespace Nova.MacAgent.Tools;

/// <summary>
/// Launches an application with /usr/bin/open. The previous AppleScript version
/// ("activate" + "reopen") blocked on the app's modal dialogs: TextEdit showing its
/// Open panel made the command hang until the 25s hub timeout fired.
/// </summary>
public class MacAppLauncher
{
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(5);

    public void OpenApp(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            throw new ArgumentException("App name cannot be empty.");
        }

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/open",
                UseShellExecute = false,
                RedirectStandardError = true
            }
        };

        process.StartInfo.ArgumentList.Add("-a");
        process.StartInfo.ArgumentList.Add(appName);

        process.Start();

        if (!process.WaitForExit((int)LaunchTimeout.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw new TimeoutException(
                $"Launching '{appName}' did not respond within {LaunchTimeout.TotalSeconds:0} seconds.");
        }

        if (process.ExitCode != 0)
        {
            var error = process.StandardError.ReadToEnd().Trim();
            throw new InvalidOperationException(
                $"Could not open '{appName}': {(error.Length > 0 ? error : $"exit code {process.ExitCode}")}");
        }

        Console.WriteLine($"Opening application: {appName}");
    }
}
