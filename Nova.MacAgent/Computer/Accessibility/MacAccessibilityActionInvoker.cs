using System.Diagnostics;

namespace Nova.MacAgent.Computer.Accessibility;

public class MacAccessibilityActionInvoker
{
    private readonly string _scriptPath;

    public MacAccessibilityActionInvoker()
    {
        _scriptPath =
            Path.Combine(
                AppContext.BaseDirectory,
                "accessibility_press.swift");
    }

    public async Task<string> PressAsync(
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_scriptPath))
        {
            throw new FileNotFoundException(
                "Accessibility press script was not found.",
                _scriptPath);
        }

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutCts.CancelAfter(
            TimeSpan.FromSeconds(10));

        var process =
            new Process
            {
                StartInfo =
                    new ProcessStartInfo
                    {
                        FileName = "/usr/bin/swift",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
            };

        process.StartInfo.ArgumentList.Add(
            _scriptPath);

        AddArgument(
            process,
            arguments,
            "role");

        AddArgument(process, arguments, "app");
        AddArgument(process, arguments, "titleEquals");
        AddArgument(
            process,
            arguments,
            "titleContains");

        AddArgument(
            process,
            arguments,
            "nameContains");

        AddArgument(
            process,
            arguments,
            "descriptionContains");

        AddArgument(
            process,
            arguments,
            "valueContains");

        AddArgument(
            process,
            arguments,
            "action");

        AddArgument(
            process,
            arguments,
            "maxDepth");

        AddArgument(
            process,
            arguments,
            "allowClickFallback");

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(
                    "Unable to start Swift accessibility press helper.");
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

            if (process.ExitCode != 0 &&
                string.IsNullOrWhiteSpace(output))
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(error)
                        ? $"Accessibility press failed with exit code {process.ExitCode}."
                        : error.Trim());
            }

            return output.Trim();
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
            }

            throw new TimeoutException(
                "macOS accessibility press timed out.");
        }
        finally
        {
            process.Dispose();
        }
    }

    private static void AddArgument(
        Process process,
        IReadOnlyDictionary<string, string> arguments,
        string key)
    {
        if (!arguments.TryGetValue(
                key,
                out var value) ||
            string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        process.StartInfo.ArgumentList.Add(
            $"{key}={value}");
    }
}
