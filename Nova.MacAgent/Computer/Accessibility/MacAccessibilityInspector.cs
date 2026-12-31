using System.Diagnostics;
using System.Text.Json;

namespace Nova.MacAgent.Computer.Accessibility;

public class MacAccessibilityInspector
{
    private readonly string _scriptPath;

    public MacAccessibilityInspector()
    {
        _scriptPath =
            Path.Combine(
                AppContext.BaseDirectory,
                "accessibility_inspector.swift");
    }

    public Task<IReadOnlyList<MacAccessibilityElement>> InspectAsync(
        CancellationToken cancellationToken = default) =>
        InspectAsync(string.Empty, 8, 2500, cancellationToken);

    public async Task<IReadOnlyList<MacAccessibilityElement>> InspectAsync(
        string appName,
        int maxDepth = 8,
        int maxElements = 2500,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_scriptPath))
        {
            throw new FileNotFoundException(
                "Accessibility inspector script was not found.",
                _scriptPath);
        }

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutCts.CancelAfter(
            TimeSpan.FromSeconds(15));

        var process =
            new Process
            {
                StartInfo =
                    new ProcessStartInfo
                    {
                        FileName = "/usr/bin/swift",
                        ArgumentList =
                        {
                            _scriptPath
                        },
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
            };

        process.StartInfo.ArgumentList.Add($"app={appName ?? string.Empty}");
        process.StartInfo.ArgumentList.Add($"maxDepth={Math.Clamp(maxDepth, 0, 40)}");
        process.StartInfo.ArgumentList.Add($"maxElements={Math.Clamp(maxElements, 1, 5000)}");

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(
                    "Unable to start Swift accessibility inspector.");
            }

            var outputTask =
                process.StandardOutput.ReadToEndAsync(
                    timeoutCts.Token);

            var errorTask =
                process.StandardError.ReadToEndAsync(
                    timeoutCts.Token);

            await process.WaitForExitAsync(
                timeoutCts.Token);

            var output =
                await outputTask;

            var error =
                await errorTask;

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(error)
                        ? $"Accessibility inspection failed with exit code {process.ExitCode}."
                        : error.Trim());
            }

            return Parse(output);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore cleanup failures.
            }

            throw new TimeoutException(
                "macOS accessibility inspection timed out.");
        }
        finally
        {
            process.Dispose();
        }
    }

    private static List<MacAccessibilityElement> Parse(
        string output)
    {
        var result =
            new List<MacAccessibilityElement>();

        foreach (var line in output.Split(
                     '\n',
                     StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var document =
                    JsonDocument.Parse(line);

                var root =
                    document.RootElement;

                result.Add(
                    new MacAccessibilityElement
                    {
                        Role =
                            GetString(
                                root,
                                "role"),

                        SubRole =
                            GetString(
                                root,
                                "subRole"),

                        Title =
                            GetString(
                                root,
                                "title"),

                        Description =
                            GetString(
                                root,
                                "description"),

                        Value =
                            GetString(
                                root,
                                "value"),

                        Enabled =
                            GetBool(
                                root,
                                "enabled"),

                        Focused =
                            GetBool(
                                root,
                                "focused"),

                        Selected =
                            GetBool(
                                root,
                                "selected"),

                        Actions =
                            GetArray(
                                root,
                                "actions"),

                        Depth =
                            GetInt(
                                root,
                                "depth"),

                        X = GetInt(root, "x"),
                        Y = GetInt(root, "y"),
                        Width = GetInt(root, "width"),
                        Height = GetInt(root, "height")
                    });
            }
            catch (JsonException)
            {
                // Ignore malformed individual lines.
            }
        }

        return result;
    }

    private static string GetString(
        JsonElement root,
        string property)
    {
        if (!root.TryGetProperty(
                property,
                out var value))
        {
            return string.Empty;
        }

        return value.ValueKind ==
               JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool GetBool(
        JsonElement root,
        string property)
    {
        if (!root.TryGetProperty(
                property,
                out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => false
        };
    }

    private static int GetInt(
        JsonElement root,
        string property)
    {
        if (!root.TryGetProperty(
                property,
                out var value))
        {
            return 0;
        }

        return value.ValueKind ==
               JsonValueKind.Number &&
               value.TryGetInt32(
                   out var result)
            ? result
            : 0;
    }

    private static List<string> GetArray(
        JsonElement root,
        string property)
    {
        var result =
            new List<string>();

        if (!root.TryGetProperty(
                property,
                out var value) ||
            value.ValueKind !=
                JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind ==
                JsonValueKind.String)
            {
                result.Add(
                    item.GetString() ??
                    string.Empty);
            }
        }

        return result;
    }
}
