using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Runs;

/// <summary>
/// Where a run stopped and what the user can safely do next. Every /agent reply carries one,
/// so a stuck run is never just "failed".
/// </summary>
public sealed class RunDiagnosis
{
    /// <summary>setup | routing | planning | executing | verifying | done.</summary>
    public string Phase { get; set; } = "setup";

    public string? ActiveSubgoal { get; set; }

    public string? LastAction { get; set; }

    /// <summary>One plain sentence: why the run did not finish. Null when it finished verified.</summary>
    public string? BlockedReason { get; set; }

    public int RecoveryCount { get; set; }

    /// <summary>verified | unverified | failed | not-run.</summary>
    public string Verification { get; set; } = "not-run";

    public string NextSafeOption { get; set; } = string.Empty;
}

/// <summary>One persisted /agent run: the request, the path it took, and the diagnosis.</summary>
public sealed class RunRecord
{
    public string Id { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }
    public string Goal { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public bool Confirm { get; set; }

    /// <summary>recipe | plan | agent | error.</summary>
    public string Path { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool Success { get; set; }
    public bool Verified { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? RecipeId { get; set; }
    public List<string> Plan { get; set; } = new();
    public RunDiagnosis Diagnosis { get; set; } = new();
    public string ServerBuild { get; set; } = string.Empty;

    /// <summary>The full /agent reply body, kept so a run can be inspected later.</summary>
    public JsonElement? Response { get; set; }
}

public interface IRunStore
{
    Task SaveAsync(RunRecord run, CancellationToken cancellationToken = default);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken cancellationToken = default);

    Task<RunRecord?> GetAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>Knowledge/Runs/&lt;timestamp&gt;_&lt;id&gt;.json. A corrupt file is skipped, never fatal.</summary>
public sealed class FileRunStore : IRunStore
{
    private readonly string _rootPath;

    public FileRunStore(string? rootPath = null) =>
        _rootPath = rootPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "Knowledge", "Runs");

    public string RootPath => _rootPath;

    public async Task SaveAsync(RunRecord run, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_rootPath);
        var name = $"{run.StartedAt:yyyyMMddTHHmmssfff}_{Safe(run.Id)}.json";
        var path = System.IO.Path.Combine(_rootPath, name);
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, run, RecipeJson.Options, cancellationToken);
        File.Move(temp, path, overwrite: true);
    }

    public async Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_rootPath)) return Array.Empty<RunRecord>();
        var runs = new List<RunRecord>();
        // File names start with a sortable timestamp, so newest-first is a name sort.
        foreach (var path in Directory.EnumerateFiles(_rootPath, "*.json")
                     .OrderByDescending(p => System.IO.Path.GetFileName(p), StringComparer.Ordinal)
                     .Take(Math.Clamp(limit, 1, 500)))
        {
            var run = await ReadAsync(path, cancellationToken);
            if (run is not null) runs.Add(run);
        }
        return runs;
    }

    public async Task<RunRecord?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id) || !Directory.Exists(_rootPath)) return null;
        var suffix = "_" + Safe(id) + ".json";
        var path = Directory.EnumerateFiles(_rootPath, "*.json")
            .FirstOrDefault(p => p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        return path is null ? null : await ReadAsync(path, cancellationToken);
    }

    private static async Task<RunRecord?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RunRecord>(stream, RecipeJson.Options, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private static string Safe(string id) =>
        string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
}

/// <summary>
/// Turns raw device and helper output into one readable sentence. The Swift helpers can
/// print several JSON lines; the last one is the verdict.
/// </summary>
public static class FailureText
{
    public static string OneLine(string? raw, int max = 240)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim();

        string? fromJson = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                foreach (var key in new[] { "error", "message", "detail" })
                {
                    if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(value.GetString()) &&
                        !value.GetString()!.Equals("success", StringComparison.OrdinalIgnoreCase))
                    {
                        fromJson = value.GetString();
                        break;
                    }
                }
                if (fromJson is not null) break;
            }
            catch (JsonException)
            {
                // Not JSON; keep looking.
            }
        }

        text = Regex.Replace(fromJson ?? text, @"\s+", " ").Trim();
        return text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
    }
}
