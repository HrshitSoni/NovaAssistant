using System.Text.Json;
using Nova.Core.Computer;

namespace Nova.Server.Knowledge.Applications;

/// <summary>
/// Persists app-scoped accessibility snapshots. Snapshots are short-lived hints,
/// not a replacement for refreshing the target app after a UI action.
/// </summary>
public sealed class AccessibilityObservationStore : Nova.Server.AI.Agent.Engine.IAccessibilityObservationStore
{
    private readonly string _rootPath = Path.Combine(
        AppContext.BaseDirectory, "Knowledge", "Accessibility");
    private readonly JsonSerializerOptions _options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public async Task<AccessibilityObservation?> GetRecentAsync(
        string application, string bundleId, TimeSpan maxAge,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(application))
            return null;

        var path = GetPath(application);
        if (!File.Exists(path))
            return null;

        await _ioLock.WaitAsync(cancellationToken);
        try
        {
            await using var stream = File.OpenRead(path);
            var observation = await JsonSerializer.DeserializeAsync<AccessibilityObservation>(
                stream, _options, cancellationToken);
            if (observation is null || observation.Elements is null || observation.Elements.Count == 0)
                return null;
            if (!string.IsNullOrWhiteSpace(bundleId) &&
                !observation.BundleId.Equals(bundleId, StringComparison.OrdinalIgnoreCase))
                return null;

            var capturedAt = observation.CapturedAt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(observation.CapturedAt, DateTimeKind.Utc)
                : observation.CapturedAt.ToUniversalTime();
            var age = DateTime.UtcNow - capturedAt;
            if (age < TimeSpan.Zero || age > maxAge)
                return null;
            return observation;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(AccessibilityObservation observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        Directory.CreateDirectory(_rootPath);
        var path = GetPath(observation.Application);
        var temporaryPath = path + ".tmp";

        await _ioLock.WaitAsync(cancellationToken);
        try
        {
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, observation, _options, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            _ioLock.Release();
            try
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
            catch
            {
                // Best-effort cleanup of a temp cache file.
            }
        }
    }

    private string GetPath(string application)
    {
        var safeName = string.Concat(application.Trim().Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "unknown";
        return Path.Combine(_rootPath, safeName + ".json");
    }
}
