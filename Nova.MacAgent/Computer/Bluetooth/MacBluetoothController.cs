using System.Diagnostics;

namespace Nova.MacAgent.Computer.Bluetooth;

/// <summary>
/// Runs the Bluetooth helper that talks to IOBluetooth directly. The System Settings
/// Bluetooth pane exposes each device row as non-pressable text plus several anonymous
/// "Show Detail" buttons, so UI automation cannot reliably choose an accessory. This
/// path asks macOS about the paired-device list instead.
/// </summary>
public class MacBluetoothController
{
    private const string ScriptName = "bluetooth_control.swift";

    private readonly string _scriptPath;

    public MacBluetoothController()
    {
        _scriptPath = Path.Combine(AppContext.BaseDirectory, ScriptName);
    }

    public async Task<(bool Success, string Message)> RunAsync(
        string action,
        string name = "",
        string address = "",
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_scriptPath))
        {
            return (false, $"Bluetooth helper was not found at '{_scriptPath}'.");
        }

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Connecting an audio accessory can take a few seconds; the helper waits up to 20s.
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(40));

        var process = new Process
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
        process.StartInfo.ArgumentList.Add($"action={action}");
        if (!string.IsNullOrWhiteSpace(name))
            process.StartInfo.ArgumentList.Add($"name={name}");
        if (!string.IsNullOrWhiteSpace(address))
            process.StartInfo.ArgumentList.Add($"address={address}");

        try
        {
            if (!process.Start())
                return (false, "Unable to start the Bluetooth helper.");

            var outputTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);

            var output = (await outputTask).Trim();
            var error = (await errorTask).Trim();

            if (output.Length > 0)
                return (process.ExitCode == 0, output);

            return (false, string.IsNullOrWhiteSpace(error)
                ? $"Bluetooth helper failed with exit code {process.ExitCode}."
                : error);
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

            return (false,
                "Bluetooth helper timed out. If macOS showed a permission prompt, approve it and run again.");
        }
        finally
        {
            process.Dispose();
        }
    }
}
