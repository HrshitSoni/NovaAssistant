using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Memory;

public sealed class MemoryEntry
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Category { get; set; } = "fact";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public interface IMemoryStore
{
    Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken cancellationToken = default);
    Task SetAsync(string key, string value, string category = "fact", CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);
}

public sealed class FileMemoryStore : IMemoryStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileMemoryStore(string? rootPath = null)
    {
        var dir = rootPath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Memory");
        _filePath = Path.Combine(dir, "memory.json");
    }

    public async Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadUnsafeAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetAsync(string key, string value, string category = "fact", CancellationToken cancellationToken = default)
    {
        key = (key ?? string.Empty).Trim();
        value = (value ?? string.Empty).Trim();
        if (key.Length == 0 || value.Length == 0)
            throw new ArgumentException("Memory key and value cannot be empty.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var entries = await ReadUnsafeAsync(cancellationToken);
            var existing = entries.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Value = value;
                existing.Category = string.IsNullOrWhiteSpace(category) ? existing.Category : category;
                existing.UpdatedAtUtc = DateTime.UtcNow;
            }
            else
            {
                entries.Add(new MemoryEntry
                {
                    Key = key,
                    Value = value,
                    Category = string.IsNullOrWhiteSpace(category) ? "fact" : category,
                    UpdatedAtUtc = DateTime.UtcNow
                });
            }
            await WriteUnsafeAsync(entries, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var entries = await ReadUnsafeAsync(cancellationToken);
            var removed = entries.RemoveAll(e => e.Key.Equals(key.Trim(), StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) await WriteUnsafeAsync(entries, cancellationToken);
            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<MemoryEntry>> ReadUnsafeAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return new List<MemoryEntry>();
        try
        {
            await using var stream = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<List<MemoryEntry>>(stream, RecipeJson.Options, ct)
                   ?? new List<MemoryEntry>();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new List<MemoryEntry>();
        }
    }

    private async Task WriteUnsafeAsync(List<MemoryEntry> entries, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var temp = _filePath + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, entries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToList(), RecipeJson.Options, ct);
        File.Move(temp, _filePath, overwrite: true);
    }
}

public static class MemoryHelpers
{
    private static readonly Regex RememberPattern = new(
        @"^remember(?:\s+that)?(?:\s+my)?\s+(?<key>[A-Za-z0-9][A-Za-z0-9\s_-]{0,40}?)\s+(?:is|=|:)\s+(?<value>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ListMemoryPattern = new(
        @"^(?:what\s+do\s+you\s+remember(?:\s+about\s+me)?|list\s+(?:all\s+)?(?:my\s+)?memor(?:y|ies)|show\s+(?:all\s+)?(?:my\s+|saved\s+)?memor(?:y|ies))[\?\.\!]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RecallPattern = new(
        @"^(?:(?:what(?:'s|’s|s|\s+is|\s+was)|who(?:'s|’s|\s+is)|where(?:'s|’s|\s+is)|tell\s+me|do\s+you\s+remember|recall)\s+(?:my|our)\s+(?<subject>.+?)|" +
        @"what\s+did\s+i\s+(?:say|tell\s+you)\s+(?:that\s+)?(?:my\s+)?(?<subject>.+?)\s+(?:is|was))[\?\.\!]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CompoundFollowUpInMemoryValue = new(
        @"(?:,|;|\band\b|\bthen\b)\s*(?:please\s+)?(?:calculate|compute|solve|copy|paste|open|launch|set|turn|switch|search|take|draft|send|email|mail|create|play|pause|remember|what\s+is)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryParseRemember(string? goal, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(goal)) return false;
        var match = RememberPattern.Match(goal.Trim());
        if (!match.Success) return false;

        key = match.Groups["key"].Value.Trim();
        value = match.Groups["value"].Value.Trim().TrimEnd('.');
        if (key.Length == 0 || value.Length == 0) return false;
        // Do not greedily swallow chained commands ("remember that X is 5, calculate ..., and copy ...")
        // as a single memory value; let RequestSplitter / CompoundPlanner run each clause cleanly.
        if (CompoundFollowUpInMemoryValue.IsMatch(value))
            return false;
        return true;
    }

    /// <summary>
    /// Matches natural-language memory recall questions ("what is my favorite color?",
    /// "who is my mom?", "what do you remember?") against saved personal memory entries.
    /// </summary>
    public static bool TryMatchRecall(
        string? goal,
        IReadOnlyList<MemoryEntry> entries,
        out MemoryEntry? matched,
        out bool listAll)
    {
        matched = null;
        listAll = false;
        if (string.IsNullOrWhiteSpace(goal)) return false;
        var trimmed = goal.Trim();

        if (ListMemoryPattern.IsMatch(trimmed))
        {
            listAll = true;
            return true;
        }

        if (entries.Count == 0) return false;
        var match = RecallPattern.Match(trimmed);
        if (!match.Success) return false;

        var subject = Regex.Replace(match.Groups["subject"].Value.Trim(), @"\s+(?:again|is|was)$", string.Empty, RegexOptions.IgnoreCase).Trim();
        if (subject.Length == 0) return false;

        // 1. Exact case-insensitive key match.
        var exact = entries.FirstOrDefault(e => e.Key.Equals(subject, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            matched = exact;
            return true;
        }

        // 2. Normalized token match (e.g. "favourite color" / "favorite color" or minor wording differences).
        static HashSet<string> TokenSet(string s) =>
            Regex.Matches(s.ToLowerInvariant(), @"[a-z0-9]+").Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

        var subjectTokens = TokenSet(subject);
        if (subjectTokens.Count == 0) return false;

        var best = entries
            .Select(e => (Entry: e, Tokens: TokenSet(e.Key)))
            .Where(x => x.Tokens.Count > 0 && (x.Tokens.SetEquals(subjectTokens) || x.Tokens.IsSubsetOf(subjectTokens)))
            .OrderByDescending(x => x.Tokens.Count)
            .FirstOrDefault();

        if (best.Entry is not null)
        {
            matched = best.Entry;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Expands known personal aliases/facts mentioned in the user's goal (e.g. "mom" -> "Mamma")
    /// only when the exact memory key appears as a whole word in the goal.
    /// </summary>
    public static string ApplyRelevantMemory(string goal, IReadOnlyList<MemoryEntry> entries, List<string> appliedNotes)
    {
        if (string.IsNullOrWhiteSpace(goal) || entries.Count == 0) return goal;
        var result = goal;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrWhiteSpace(entry.Value)) continue;
            var pattern = $@"\b{Regex.Escape(entry.Key)}\b";
            if (!Regex.IsMatch(result, pattern, RegexOptions.IgnoreCase)) continue;
            if (result.Contains(entry.Value, StringComparison.OrdinalIgnoreCase)) continue;

            // Replace alias in-place so SlotProvenance and downstream recipes see the real value.
            result = Regex.Replace(result, pattern, entry.Value, RegexOptions.IgnoreCase);
            appliedNotes.Add($"Used memory: '{entry.Key}' -> '{entry.Value}'.");
        }
        return result;
    }
}
