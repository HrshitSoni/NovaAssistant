using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nova.MacAgent.Computer;

public class MacApplicationController
{
    public string GetForegroundApp()
    {
        var script = """
            tell application "System Events"
                set frontApp to first application process whose frontmost is true
                return name of frontApp
            end tell
            """;

        return RunAppleScript(script).Trim();
    }

    public string ActivateApp(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            throw new ArgumentException(
                "Application name cannot be empty.");
        }

        var escapedName = appName
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"");

        var script = $"""
            tell application "System Events"
                set targetProcess to application process "{escapedName}"
                set frontmost of targetProcess to true
            end tell
            """;

        RunAppleScript(script);

        return GetForegroundApp();
    }

    private static string RunAppleScript(string script)
    {
        var process = new Process();

        process.StartInfo = new ProcessStartInfo
        {
            FileName = "osascript",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        process.Start();

        process.StandardInput.Write(script);
        process.StandardInput.Close();

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();

        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"macOS operation failed: {error}");
        }

        return output;
    }
}