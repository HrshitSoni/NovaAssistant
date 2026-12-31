using System.Text.Json;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Context;

/// <summary>
/// One recent command stored in Nova's rolling short-term context window
/// (default: last 5 minutes and at most last 10 commands).
/// </summary>
public sealed class RecentContextEntry
{
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string RunId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string Channel { get; set; } = "text"; // voice | text
    public string Path { get; set; } = string.Empty; // agent | recipe | memory | plan | session | chat
    public string Goal { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string Reply { get; set; } = string.Empty;

    // Grounded execution state captured at the end of the command so follow-ups
    // ("pause it", "message him again", "summarize that page") resolve reliably.
    public string? ActiveApp { get; set; }
    public string? ActiveUrl { get; set; }
    public string? ActiveTitle { get; set; }
    public string? ActiveContact { get; set; }
    public List<string> Actions { get; set; } = new();
}

public interface IRecentContextStore
{
    TimeSpan WindowDuration { get; }
    int MaxEntries { get; }
    Task<IReadOnlyList<RecentContextEntry>> GetRecentAsync(CancellationToken cancellationToken = default);
    Task RecordAsync(RecentContextEntry entry, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Thread-safe, disk-persisted rolling context window stored under
/// <c>Knowledge/Context/recent-context.json</c>.
/// Automatically prunes entries older than <see cref="WindowDuration"/> (5 minutes)
/// and caps storage to the most recent <see cref="MaxEntries"/> (10 commands).
/// </summary>
public sealed class FileRecentContextStore : IRecentContextStore
{
    public static readonly TimeSpan DefaultWindowDuration = TimeSpan.FromMinutes(5);
    public const int DefaultMaxEntries = 10;

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TimeSpan WindowDuration { get; }
    public int MaxEntries { get; }

    /// <summary>Injectable clock so unit tests deterministically verify 5-minute expiration.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public FileRecentContextStore(
        string? rootPath = null,
        TimeSpan? windowDuration = null,
        int? maxEntries = null)
    {
        var dir = rootPath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Context");
        _filePath = Path.Combine(dir, "recent-context.json");
        WindowDuration = windowDuration is { TotalSeconds: > 0 } w ? w : DefaultWindowDuration;
        MaxEntries = maxEntries is > 0 ? maxEntries.Value : DefaultMaxEntries;
    }

    public async Task<IReadOnlyList<RecentContextEntry>> GetRecentAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var raw = await ReadUnsafeAsync(cancellationToken);
            var pruned = Prune(raw, UtcNow());
            if (pruned.Count != raw.Count)
                await WriteUnsafeAsync(pruned, cancellationToken);
            return pruned;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordAsync(RecentContextEntry entry, CancellationToken cancellationToken = default)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Goal)) return;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = UtcNow();
            if (entry.AtUtc == default)
                entry.AtUtc = now;

            var entries = await ReadUnsafeAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(entry.RunId))
                entries.RemoveAll(e => string.Equals(e.RunId, entry.RunId, StringComparison.OrdinalIgnoreCase));

            entries.Add(Normalize(entry));
            var pruned = Prune(entries, now);
            await WriteUnsafeAsync(pruned, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<RecentContextEntry> Prune(List<RecentContextEntry> entries, DateTime nowUtc)
    {
        var cutoff = nowUtc - WindowDuration;
        return entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Goal) && e.AtUtc >= cutoff)
            .OrderBy(e => e.AtUtc)
            .TakeLast(MaxEntries)
            .ToList();
    }

    private static RecentContextEntry Normalize(RecentContextEntry e) => new()
    {
        AtUtc = e.AtUtc,
        RunId = (e.RunId ?? string.Empty).Trim(),
        SessionId = (e.SessionId ?? string.Empty).Trim(),
        Channel = string.IsNullOrWhiteSpace(e.Channel) ? "text" : e.Channel.Trim().ToLowerInvariant(),
        Path = (e.Path ?? string.Empty).Trim(),
        Goal = TextNormalizer.Compact(e.Goal, 300),
        Status = (e.Status ?? string.Empty).Trim(),
        Success = e.Success,
        Reply = TextNormalizer.Compact(e.Reply, 500),
        ActiveApp = string.IsNullOrWhiteSpace(e.ActiveApp) ? null : TextNormalizer.Compact(e.ActiveApp, 80),
        ActiveUrl = string.IsNullOrWhiteSpace(e.ActiveUrl) ? null : TextNormalizer.Compact(e.ActiveUrl, 240),
        ActiveTitle = string.IsNullOrWhiteSpace(e.ActiveTitle) ? null : TextNormalizer.Compact(e.ActiveTitle, 140),
        ActiveContact = string.IsNullOrWhiteSpace(e.ActiveContact) ? null : TextNormalizer.Compact(e.ActiveContact, 100),
        Actions = (e.Actions ?? new List<string>())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => TextNormalizer.Compact(a, 120))
            .TakeLast(5)
            .ToList()
    };

    private async Task<List<RecentContextEntry>> ReadUnsafeAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return new List<RecentContextEntry>();
        try
        {
            await using var stream = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<List<RecentContextEntry>>(stream, RecipeJson.Options, ct)
                   ?? new List<RecentContextEntry>();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new List<RecentContextEntry>();
        }
    }

    private async Task WriteUnsafeAsync(List<RecentContextEntry> entries, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var temp = _filePath + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, entries, RecipeJson.Options, ct);
        File.Move(temp, _filePath, overwrite: true);
    }
}

public static class RecentContextFormatter
{
    public static string FormatAssistantTurn(RecentContextEntry entry, DateTime nowUtc)
    {
        var reply = string.IsNullOrWhiteSpace(entry.Reply)
            ? $"({entry.Status})"
            : TextNormalizer.Compact(entry.Reply, 400);

        var meta = new List<string>();
        var ageSec = Math.Max(0, (int)Math.Round((nowUtc - entry.AtUtc).TotalSeconds));
        meta.Add(ageSec < 60 ? $"{ageSec}s ago" : $"{ageSec / 60}m{ageSec % 60:D2}s ago");

        if (!string.IsNullOrWhiteSpace(entry.ActiveApp))
            meta.Add($"app={entry.ActiveApp}");
        if (!string.IsNullOrWhiteSpace(entry.ActiveContact))
            meta.Add($"contact={entry.ActiveContact}");
        if (!string.IsNullOrWhiteSpace(entry.ActiveUrl))
        {
            var titlePart = string.IsNullOrWhiteSpace(entry.ActiveTitle)
                ? string.Empty
                : $" ({TextNormalizer.Compact(entry.ActiveTitle, 60)})";
            meta.Add($"url={entry.ActiveUrl}{titlePart}");
        }
        else if (!string.IsNullOrWhiteSpace(entry.ActiveTitle))
        {
            meta.Add($"page={TextNormalizer.Compact(entry.ActiveTitle, 60)}");
        }

        if (!entry.Success && !string.IsNullOrWhiteSpace(entry.Status))
            meta.Add($"status={entry.Status}");

        return $"{reply}\n[context: {string.Join(" | ", meta)}]";
    }
}
