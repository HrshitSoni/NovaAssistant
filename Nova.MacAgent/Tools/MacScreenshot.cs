using System.Diagnostics;

namespace Nova.MacAgent.Tools;

public class MacScreenshot
{
    public string Capture()
    {
        var screenshotDirectory = Path.Combine(
            Path.GetTempPath(),
            "nova-screenshots");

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

    /// <summary>
    /// Captures a lightweight, resized ephemeral JPEG frame plus a tiny 36x24 pixel fingerprint
    /// for read-only live screen guidance. The caller (Nova.Server) deletes the JPEG immediately
    /// after inspection so no screen images are persisted.
    /// </summary>
    public async Task<(bool Ok, string Path, string ThumbBase64, string? Error)> CaptureGuideFrameAsync(
        CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nova-guide");
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid().ToString("N")[..10];
        var jpgPath = Path.Combine(dir, $"guide-{id}.jpg");
        var bmpPath = Path.Combine(dir, $"guide-{id}.bmp");

        try
        {
            var capOk = await RunToolAsync("/usr/sbin/screencapture", new[] { "-x", "-t", "jpg", jpgPath }, 8000, ct);
            if (!capOk || !File.Exists(jpgPath))
                return (false, string.Empty, string.Empty, "Could not capture screen (check Screen Recording permission).");

            // Resize to max 1280px so vision calls stay fast (~80KB) and low-token.
            await RunToolAsync("/usr/bin/sips", new[] { "-Z", "1280", jpgPath }, 6000, ct);

            // Generate a tiny 36x24 uncompressed BMP for fast zero-LLM local pixel-diff change detection.
            var thumbB64 = string.Empty;
            var bmpOk = await RunToolAsync("/usr/bin/sips", new[] { "-z", "24", "36", "-s", "format", "bmp", jpgPath, "--out", bmpPath }, 5000, ct);
            if (bmpOk && File.Exists(bmpPath))
            {
                var raw = await File.ReadAllBytesAsync(bmpPath, ct);
                // Strip standard 54-byte BMP header so only raw BGR pixels remain.
                var offset = raw.Length > 54 ? 54 : 0;
                thumbB64 = Convert.ToBase64String(raw, offset, raw.Length - offset);
            }
            return (true, jpgPath, thumbB64, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { if (File.Exists(jpgPath)) File.Delete(jpgPath); } catch { }
            return (false, string.Empty, string.Empty, ex.Message);
        }
        finally
        {
            try { if (File.Exists(bmpPath)) File.Delete(bmpPath); } catch { }
        }
    }

    /// <summary>
    /// Captures a live screen image and renders a labeled 0..1000 x 0..1000 normalized coordinate grid
    /// onto an ephemeral JPEG for Nova's visual screen-recording last-try fallback runner.
    /// Caller deletes the returned file immediately after visual inspection.
    /// </summary>
    public async Task<(bool Ok, string Path, int LogicalWidth, int LogicalHeight, string? Error)> CaptureVisualGridFrameAsync(
        CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nova-visual");
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid().ToString("N")[..10];
        var rawPath = Path.Combine(dir, $"raw-{id}.jpg");
        var gridPath = Path.Combine(dir, $"grid-{id}.jpg");
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "visual_grid_frame.swift");

        try
        {
            var capOk = await RunToolAsync("/usr/sbin/screencapture", new[] { "-x", "-t", "jpg", rawPath }, 8000, ct);
            if (!capOk || !File.Exists(rawPath))
                return (false, string.Empty, 0, 0, "Could not capture screen (check Screen Recording permission).");

            if (!File.Exists(scriptPath))
            {
                await RunToolAsync("/usr/bin/sips", new[] { "-Z", "1440", rawPath }, 6000, ct);
                File.Move(rawPath, gridPath, overwrite: true);
                return (true, gridPath, 1440, 900, null);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(12_000);
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/bin/swift",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            proc.StartInfo.ArgumentList.Add(scriptPath);
            proc.StartInfo.ArgumentList.Add(rawPath);
            proc.StartInfo.ArgumentList.Add(gridPath);
            proc.Start();
            var stdout = await proc.StandardOutput.ReadToEndAsync(linked.Token);
            var stderr = await proc.StandardError.ReadToEndAsync(linked.Token);
            await proc.WaitForExitAsync(linked.Token);

            if (proc.ExitCode == 0 && File.Exists(gridPath))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(stdout);
                    var root = doc.RootElement;
                    var w = root.TryGetProperty("logicalWidth", out var wp) && wp.TryGetInt32(out var wv) ? wv : 1440;
                    var h = root.TryGetProperty("logicalHeight", out var hp) && hp.TryGetInt32(out var hv) ? hv : 900;
                    return (true, gridPath, w, h, null);
                }
                catch
                {
                    return (true, gridPath, 1440, 900, null);
                }
            }

            // Fallback to plain resized JPEG if Swift grid overlay failed for any reason.
            await RunToolAsync("/usr/bin/sips", new[] { "-Z", "1440", rawPath }, 6000, ct);
            File.Move(rawPath, gridPath, overwrite: true);
            return (true, gridPath, 1440, 900, string.IsNullOrWhiteSpace(stderr) ? null : stderr.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { if (File.Exists(gridPath)) File.Delete(gridPath); } catch { }
            return (false, string.Empty, 0, 0, ex.Message);
        }
        finally
        {
            try { if (File.Exists(rawPath)) File.Delete(rawPath); } catch { }
        }
    }

    private static async Task<bool> RunToolAsync(string fileName, IEnumerable<string> args, int timeoutMs, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeoutMs);
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        foreach (var a in args) proc.StartInfo.ArgumentList.Add(a);
        try
        {
            proc.Start();
            await proc.WaitForExitAsync(linked.Token);
            return proc.ExitCode == 0;
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return false;
        }
    }
}