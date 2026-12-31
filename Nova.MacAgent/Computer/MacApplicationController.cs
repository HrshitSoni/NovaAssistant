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

    /// <summary>
    /// Focuses the real-life visual view cleanly without quitting any apps or losing unsaved work:
    /// - "focus_app": activates/un-hides the requested application and brings it to front.
    /// - "hide_others": optionally activates <paramref name="appName"/> first, then hides all other
    ///   overlapping visible apps (like macOS Command+Option+H) so the active utility has clean focus.
    /// - "show_desktop": hides visible foreground app windows so the desktop/wallpaper is unobstructed.
    /// </summary>
    public string FocusView(string mode, string? appName = null)
    {
        var normalized = (mode ?? "focus_app").Trim().ToLowerInvariant();
        var escaped = (appName ?? string.Empty)
            .Trim()
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"");

        switch (normalized)
        {
            case "show_desktop":
            {
                const string script = """
                    tell application "Finder"
                        activate
                        try
                            set collapsed of (every window whose collapsed is false) to true
                        end try
                    end tell
                    delay 0.1
                    tell application "System Events"
                        set otherApps to (every application process whose name is not "Finder" and visible is true and background only is false)
                        repeat with p in otherApps
                            try
                                set visible of p to false
                            end try
                        end repeat
                        delay 0.15
                        repeat with p in (every application process whose name is not "Finder" and visible is true and background only is false)
                            try
                                if (count of windows of p) > 0 then
                                    repeat with w in (every window of p)
                                        try
                                            set value of attribute "AXMinimized" of w to true
                                        end try
                                    end repeat
                                end if
                            end try
                        end repeat
                        delay 0.1
                        set stillVisible to {}
                        repeat with p in (every application process whose name is not "Finder" and visible is true and background only is false)
                            try
                                if (count of windows of p) > 0 then
                                    set hasUnminimized to false
                                    repeat with w in (every window of p)
                                        try
                                            if (value of attribute "AXMinimized" of w) is false then
                                                set hasUnminimized to true
                                            end if
                                        on error
                                            set hasUnminimized to true
                                        end try
                                    end repeat
                                    if hasUnminimized then
                                        set end of stillVisible to name of p
                                    end if
                                end if
                            end try
                        end repeat
                        if (count of stillVisible) is 0 then
                            return "CLEAN"
                        else
                            set AppleScript's text item delimiters to ", "
                            return "VISIBLE:" & (stillVisible as text)
                        end if
                    end tell
                    """;
                var status = RunAppleScript(script).Trim();
                if (status.StartsWith("VISIBLE:", StringComparison.Ordinal))
                {
                    var apps = status["VISIBLE:".Length..].Trim();
                    return $"Attempted to reveal desktop, but overlapping window(s) from '{apps}' are still visible on screen (do not mistake those app windows for the bare desktop).";
                }
                return "Revealed bare desktop cleanly (all overlapping app windows hidden; no apps closed).";
            }

            case "hide_others":
            {
                var activatePart = string.IsNullOrEmpty(escaped)
                    ? string.Empty
                    : $"""
                        try
                            tell application "{escaped}" to activate
                        end try
                        delay 0.15
                       """;
                var script = $$"""
                    {{activatePart}}
                    tell application "System Events"
                        {{(string.IsNullOrEmpty(escaped) ? "" : $"if exists application process \"{escaped}\" then set frontmost of application process \"{escaped}\" to true")}}
                        set bgApps to (every application process whose frontmost is false and visible is true and background only is false)
                        repeat with p in bgApps
                            try
                                set visible of p to false
                            end try
                        end repeat
                        set frontApp to first application process whose frontmost is true
                        return name of frontApp
                    end tell
                    """;
                var front = RunAppleScript(script).Trim();
                return $"Focused '{front}' and hid overlapping background apps (no apps closed).";
            }

            case "focus_app":
            default:
            {
                if (string.IsNullOrEmpty(escaped))
                    return $"Foreground application is '{GetForegroundApp()}'.";
                var script = $"""
                    try
                        tell application "{escaped}" to activate
                    end try
                    tell application "System Events"
                        if exists application process "{escaped}" then
                            set visible of application process "{escaped}" to true
                            set frontmost of application process "{escaped}" to true
                        end if
                    end tell
                    """;
                RunAppleScript(script);
                var front = GetForegroundApp();
                return $"Focused application '{front}'.";
            }
        }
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