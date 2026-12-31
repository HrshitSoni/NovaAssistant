using System.Diagnostics;
using System.Text.Json;

namespace Nova.MacAgent.Tools;

/// <summary>
/// Generic macOS screen recorder built on native <c>/usr/sbin/screencapture -v</c>.
/// Supports:
/// - User-requested recordings (fixed duration up to 300s, or start/stop around a task, saved for the user).
/// - Ephemeral short internal verification clips (hard-capped at 10s, analyzed locally for motion,
///   and immediately deleted so no private video data is kept or leaked).
/// </summary>
public sealed class MacScreenRecorder
{
    public const int MaxVerificationSeconds = 10;
    public const int MinVerificationSeconds = 3;
    public const int MaxUserRecordingSeconds = 300;
    public const int DefaultWarmupMs = 450;
    public const int DefaultPostRollMs = 8000;
    public const int DefaultMinConfirmationMs = 10000;
    private const string MotionScriptName = "video_motion_check.swift";

    private readonly object _lock = new();
    private Process? _activeProcess;
    private string? _activePath;
    private DateTime _activeStartedUtc;
    private readonly string _motionScriptPath;

    public MacScreenRecorder()
    {
        _motionScriptPath = Path.Combine(AppContext.BaseDirectory, MotionScriptName);
    }

    /// <summary>Records the screen for a fixed duration (seconds) to a .mov file.</summary>
    public async Task<(bool Ok, string Payload)> RecordFixedAsync(
        int durationSeconds,
        string? outputPath = null,
        CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(durationSeconds <= 0 ? 10 : durationSeconds, 1, MaxUserRecordingSeconds);
        var path = ResolveUserOutputPath(outputPath, "nova-recording");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(clamped + 20));

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/usr/sbin/screencapture",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("-x");
        process.StartInfo.ArgumentList.Add("-v");
        process.StartInfo.ArgumentList.Add("-V");
        process.StartInfo.ArgumentList.Add(clamped.ToString());
        process.StartInfo.ArgumentList.Add(path);

        try
        {
            if (!process.Start())
                return (false, Json(new { success = false, error = "Could not start screencapture." }));

            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            var stderr = (await stderrTask).Trim();

            if (process.ExitCode != 0 || !File.Exists(path))
            {
                return (false, Json(new
                {
                    success = false,
                    error = string.IsNullOrWhiteSpace(stderr)
                        ? "Screen recording failed. Check System Settings > Privacy & Security > Screen Recording."
                        : stderr
                }));
            }

            var bytes = new FileInfo(path).Length;
            if (bytes <= 0)
                return (false, Json(new { success = false, error = "Screen recording produced an empty file." }));

            return (true, Json(new
            {
                success = true,
                path,
                durationSeconds = clamped,
                bytes
            }));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return (false, Json(new { success = false, error = "Screen recording timed out or was cancelled." }));
        }
    }

    /// <summary>
    /// Starts a background screen recording for user-requested task video confirmation, waiting
    /// briefly so macOS screencapture warms up and captures frame 0 before the first action runs.
    /// </summary>
    public async Task<(bool Ok, string Payload)> StartRecordingAsync(
        string? outputPath = null,
        int warmupMs = DefaultWarmupMs,
        CancellationToken cancellationToken = default)
    {
        var started = StartRecording(outputPath);
        if (started.Ok && warmupMs > 0)
        {
            await Task.Delay(Math.Clamp(warmupMs, 0, 2000), cancellationToken);
            // Anchor start timestamp after screencapture warms up so minDurationMs reflects
            // actual captured video duration instead of process launch latency.
            lock (_lock)
            {
                if (_activeProcess is { HasExited: false })
                    _activeStartedUtc = DateTime.UtcNow;
            }
        }
        return started;
    }

    /// <summary>Starts a background screen recording for user-requested task video confirmation.</summary>
    public (bool Ok, string Payload) StartRecording(string? outputPath = null)
    {
        lock (_lock)
        {
            if (_activeProcess is { HasExited: false })
            {
                return (false, Json(new
                {
                    success = false,
                    error = "A screen recording is already in progress.",
                    path = _activePath
                }));
            }

            var path = ResolveUserOutputPath(outputPath, "nova-confirmation");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/sbin/screencapture",
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.StartInfo.ArgumentList.Add("-x");
            process.StartInfo.ArgumentList.Add("-v");
            process.StartInfo.ArgumentList.Add(path);

            if (!process.Start())
            {
                process.Dispose();
                return (false, Json(new { success = false, error = "Could not start screen recording." }));
            }

            _activeProcess = process;
            _activePath = path;
            _activeStartedUtc = DateTime.UtcNow;

            return (true, Json(new { success = true, recording = true, path }));
        }
    }

    /// <summary>
    /// Computes how long to keep recording before stopping so confirmation videos are never 0s
    /// (1-frame dead clips) and always include a post-roll buffer showing the settled result or
    /// active playback.
    /// </summary>
    internal static int ComputeStopDelayMs(double elapsedMs, int postRollMs, int minDurationMs)
    {
        var safePostRoll = Math.Clamp(postRollMs, 0, 60_000);
        var safeMin = Math.Clamp(minDurationMs, 0, 60_000);
        var remainingForMin = Math.Max(0.0, safeMin - Math.Max(0.0, elapsedMs));
        return (int)Math.Ceiling(Math.Max(safePostRoll, remainingForMin));
    }

    /// <summary>
    /// Stops the active background recording cleanly via SIGINT so macOS finalizes the .mov file,
    /// honoring post-roll and minimum-duration buffers so the final state/playback is clearly visible.
    /// </summary>
    public async Task<(bool Ok, string Payload)> StopRecordingAsync(
        int postRollMs = DefaultPostRollMs,
        int minDurationMs = DefaultMinConfirmationMs,
        CancellationToken cancellationToken = default)
    {
        DateTime startedUtcSnapshot;
        bool hasActive;
        lock (_lock)
        {
            hasActive = _activeProcess is not null && !string.IsNullOrWhiteSpace(_activePath);
            startedUtcSnapshot = _activeStartedUtc;
        }

        if (!hasActive)
            return (false, Json(new { success = false, error = "No active screen recording to stop." }));

        var elapsedMs = (DateTime.UtcNow - startedUtcSnapshot).TotalMilliseconds;
        var waitBeforeStopMs = ComputeStopDelayMs(elapsedMs, postRollMs, minDurationMs);
        if (waitBeforeStopMs > 0)
            await Task.Delay(waitBeforeStopMs, cancellationToken);

        Process? proc;
        string? path;
        DateTime startedUtc;

        lock (_lock)
        {
            proc = _activeProcess;
            path = _activePath;
            startedUtc = _activeStartedUtc;
            _activeProcess = null;
            _activePath = null;
        }

        if (proc is null || string.IsNullOrWhiteSpace(path))
            return (false, Json(new { success = false, error = "No active screen recording to stop." }));

        try
        {
            if (!proc.HasExited)
            {
                // Send SIGINT so macOS screencapture flushes the QuickTime movie atom cleanly.
                using var kill = Process.Start(new ProcessStartInfo
                {
                    FileName = "/bin/kill",
                    ArgumentList = { "-INT", proc.Id.ToString() },
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (kill is not null) await kill.WaitForExitAsync(cancellationToken);

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                waitCts.CancelAfter(TimeSpan.FromSeconds(8));
                try { await proc.WaitForExitAsync(waitCts.Token); }
                catch (OperationCanceledException)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                }
            }

            // Brief settle wait for filesystem flush.
            for (var i = 0; i < 10; i++)
            {
                if (File.Exists(path) && new FileInfo(path).Length > 0) break;
                await Task.Delay(150, cancellationToken);
            }

            if (!File.Exists(path))
                return (false, Json(new { success = false, error = "Recording stopped, but the video file was not saved." }));

            var bytes = new FileInfo(path).Length;
            var duration = Math.Round((DateTime.UtcNow - startedUtc).TotalSeconds, 1);
            return (bytes > 0, Json(new
            {
                success = bytes > 0,
                path,
                bytes,
                durationSeconds = duration,
                error = bytes > 0 ? null : "Recording produced an empty video file."
            }));
        }
        finally
        {
            proc.Dispose();
        }
    }

    /// <summary>
    /// Internal Nova verification helper: captures a short clip (hard-capped 3..10 seconds),
    /// checks frame motion locally using AVFoundation, and ALWAYS deletes the temporary clip
    /// before returning so zero verification video is retained or leaked.
    /// </summary>
    public Task<(bool Ok, string Payload)> VerifyMotionAsync(
        int durationSeconds = 4,
        CancellationToken cancellationToken = default) =>
        RunEphemeralClipAnalysisAsync(durationSeconds, produceStoryboard: false, cancellationToken);

    /// <summary>
    /// Internal Nova visual timeline helper: captures a short clip (hard-capped 3..10 seconds),
    /// extracts 4 evenly-spaced timestamped keyframes into a single compact 2x2 JPEG storyboard
    /// alongside local motion stats, and ALWAYS deletes the temporary .mov immediately.
    /// The caller is responsible for deleting the ephemeral storyboard JPEG immediately after use.
    /// </summary>
    public Task<(bool Ok, string Payload)> CaptureStoryboardAsync(
        int durationSeconds = 4,
        CancellationToken cancellationToken = default) =>
        RunEphemeralClipAnalysisAsync(durationSeconds, produceStoryboard: true, cancellationToken);

    private async Task<(bool Ok, string Payload)> RunEphemeralClipAnalysisAsync(
        int durationSeconds,
        bool produceStoryboard,
        CancellationToken cancellationToken)
    {
        var clamped = Math.Clamp(durationSeconds <= 0 ? 4 : durationSeconds, MinVerificationSeconds, MaxVerificationSeconds);
        var tempDir = Path.Combine(Path.GetTempPath(), "nova-verify");
        Directory.CreateDirectory(tempDir);
        var id = Guid.NewGuid().ToString("N");
        var tempVideo = Path.Combine(tempDir, $"verify-{id}.mov");
        var storyboardPath = produceStoryboard ? Path.Combine(tempDir, $"storyboard-{id}.jpg") : null;

        try
        {
            var (recOk, recPayload) = await RecordFixedAsync(clamped, tempVideo, cancellationToken);
            if (!recOk || !File.Exists(tempVideo))
                return (false, recPayload);

            if (!File.Exists(_motionScriptPath))
            {
                return (false, Json(new
                {
                    success = false,
                    moving = false,
                    error = $"Motion verifier script not found at '{_motionScriptPath}'."
                }));
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(20));

            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/swift",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(_motionScriptPath);
            psi.ArgumentList.Add(tempVideo);
            if (!string.IsNullOrWhiteSpace(storyboardPath))
                psi.ArgumentList.Add(storyboardPath);

            using var swift = new Process { StartInfo = psi };

            if (!swift.Start())
                return (false, Json(new { success = false, moving = false, error = "Could not start video motion verifier." }));

            var stdout = (await swift.StandardOutput.ReadToEndAsync(cts.Token)).Trim();
            var stderr = (await swift.StandardError.ReadToEndAsync(cts.Token)).Trim();
            await swift.WaitForExitAsync(cts.Token);

            if (string.IsNullOrWhiteSpace(stdout))
            {
                if (!string.IsNullOrWhiteSpace(storyboardPath) && File.Exists(storyboardPath))
                    try { File.Delete(storyboardPath); } catch { }
                return (false, Json(new
                {
                    success = false,
                    moving = false,
                    error = string.IsNullOrWhiteSpace(stderr) ? "Motion verifier returned no output." : stderr
                }));
            }

            if (swift.ExitCode != 0 && !string.IsNullOrWhiteSpace(storyboardPath) && File.Exists(storyboardPath))
                try { File.Delete(storyboardPath); } catch { }

            return (swift.ExitCode == 0, stdout);
        }
        finally
        {
            // Privacy rule: internal verification clips are strictly ephemeral and always deleted.
            try { if (File.Exists(tempVideo)) File.Delete(tempVideo); } catch { }
        }
    }

    internal static string ResolveUserOutputPath(string? requestedPath, string prefix)
    {
        var trimmed = (requestedPath ?? string.Empty).Trim();
        if (trimmed.StartsWith("{{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal))
            trimmed = string.Empty;
        if (trimmed.Length > 0)
        {
            if (trimmed.StartsWith("~/", StringComparison.Ordinal))
                trimmed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), trimmed[2..]);
            if (!trimmed.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                trimmed += ".mov";
            return Path.GetFullPath(trimmed);
        }

        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
        var dir = Directory.Exists(desktop) ? desktop : Path.GetTempPath();
        return Path.Combine(dir, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.mov");
    }

    private static string Json(object obj) => JsonSerializer.Serialize(obj);
}
