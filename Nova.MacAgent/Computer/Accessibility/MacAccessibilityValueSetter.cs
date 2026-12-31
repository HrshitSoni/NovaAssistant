using System.Diagnostics;

namespace Nova.MacAgent.Computer.Accessibility;

public class MacAccessibilityValueSetter
{
    private readonly string _scriptPath;

    public MacAccessibilityValueSetter()
    {
        _scriptPath = Path.Combine(
            AppContext.BaseDirectory,
            "accessibility_set_value.swift");
    }

    public async Task<string> SetValueAsync(
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_scriptPath))
        {
            throw new FileNotFoundException(
                "Accessibility value script was not found.",
                _scriptPath);
        }

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/swift",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.StartInfo.ArgumentList.Add(_scriptPath);

        foreach (var argument in BuildArgumentList(arguments))
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(
                    "Unable to start Swift accessibility value helper.");
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(
                timeoutCts.Token);
            var errorTask = process.StandardError.ReadToEndAsync(
                timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);

            var output = await outputTask;
            var error = await errorTask;

            if (process.ExitCode != 0 &&
                string.IsNullOrWhiteSpace(output))
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(error)
                        ? $"Accessibility value update failed with exit code {process.ExitCode}."
                        : error.Trim());
            }

            return output.Trim();
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            throw new TimeoutException(
                "macOS accessibility value update timed out.");
        }
    }

    /// <summary>Selector and payload keys forwarded to the Swift helper.</summary>
    internal static readonly string[] ForwardedKeys =
    {
        "app",
        "role",
        // titleEquals was previously dropped here, silently widening an exact-title
        // selector to "any enabled settable element of this role".
        "titleEquals",
        "titleContains",
        "descriptionContains",
        "valueContains",
        "value",
        "text",
        "mode",
        "maxDepth"
    };

    internal static List<string> BuildArgumentList(
        IReadOnlyDictionary<string, string> arguments)
    {
        var list = new List<string>();

        foreach (var key in ForwardedKeys)
        {
            if (arguments.TryGetValue(key, out var value))
            {
                list.Add($"{key}={value}");
            }
        }

        return list;
    }
}
