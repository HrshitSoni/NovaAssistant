using System.Text.Json;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Diagnostics;

public sealed class ModelUsageBucket
{
    public long Calls { get; set; }
    public long PromptTokens { get; set; }
    public long CachedTokens { get; set; }
    public long CompletionTokens { get; set; }
    public double EstimatedUsd { get; set; }
}

public sealed class UsagePeriodStats
{
    public long Calls { get; set; }
    public long PromptTokens { get; set; }
    public long CachedTokens { get; set; }
    public long CompletionTokens { get; set; }
    public double EstimatedUsd { get; set; }
    public Dictionary<string, ModelUsageBucket> ByModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class UsageStoreSnapshot
{
    public Dictionary<string, UsagePeriodStats> Days { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Thread-safe, disk-persisted daily &amp; monthly LLM token and cost tracker so the user can monitor
/// Gemini spend in real time (GET /usage and `nova usage`) against their monthly ₹ budget.
/// </summary>
public sealed class TokenUsageTracker
{
    public const double DefaultInrPerUsd = 86.0;

    private readonly string _filePath;
    private readonly object _lock = new();
    private UsageStoreSnapshot _store;

    public TokenUsageTracker(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Usage", "token-usage.json");
        _store = Load(_filePath);
    }

    public void Record(string? model, int promptTokens, int cachedTokens, int completionTokens, DateTime? utcNow = null)
    {
        if (promptTokens <= 0 && completionTokens <= 0) return;
        var now = utcNow ?? DateTime.UtcNow;
        var dayKey = now.ToString("yyyy-MM-dd");
        var modelKey = string.IsNullOrWhiteSpace(model) ? "unknown" : model.Trim();
        var clampedCached = Math.Clamp(cachedTokens, 0, Math.Max(0, promptTokens));
        var costUsd = EstimateCostUsd(modelKey, promptTokens, clampedCached, completionTokens);

        lock (_lock)
        {
            if (!_store.Days.TryGetValue(dayKey, out var day))
            {
                day = new UsagePeriodStats();
                _store.Days[dayKey] = day;
            }

            day.Calls++;
            day.PromptTokens += promptTokens;
            day.CachedTokens += clampedCached;
            day.CompletionTokens += completionTokens;
            day.EstimatedUsd += costUsd;

            if (!day.ByModel.TryGetValue(modelKey, out var bucket))
            {
                bucket = new ModelUsageBucket();
                day.ByModel[modelKey] = bucket;
            }
            bucket.Calls++;
            bucket.PromptTokens += promptTokens;
            bucket.CachedTokens += clampedCached;
            bucket.CompletionTokens += completionTokens;
            bucket.EstimatedUsd += costUsd;

            // Keep last 45 days on disk so file stays tiny.
            var cutoff = now.AddDays(-45).ToString("yyyy-MM-dd");
            foreach (var oldKey in _store.Days.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToList())
                _store.Days.Remove(oldKey);

            SaveLocked();
        }
    }

    public object GetSummary(DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var todayKey = now.ToString("yyyy-MM-dd");
        var monthPrefix = now.ToString("yyyy-MM");

        lock (_lock)
        {
            _store.Days.TryGetValue(todayKey, out var today);
            today ??= new UsagePeriodStats();

            var month = new UsagePeriodStats();
            foreach (var kv in _store.Days)
            {
                if (!kv.Key.StartsWith(monthPrefix, StringComparison.Ordinal)) continue;
                month.Calls += kv.Value.Calls;
                month.PromptTokens += kv.Value.PromptTokens;
                month.CachedTokens += kv.Value.CachedTokens;
                month.CompletionTokens += kv.Value.CompletionTokens;
                month.EstimatedUsd += kv.Value.EstimatedUsd;
                foreach (var mk in kv.Value.ByModel)
                {
                    if (!month.ByModel.TryGetValue(mk.Key, out var mb))
                    {
                        mb = new ModelUsageBucket();
                        month.ByModel[mk.Key] = mb;
                    }
                    mb.Calls += mk.Value.Calls;
                    mb.PromptTokens += mk.Value.PromptTokens;
                    mb.CachedTokens += mk.Value.CachedTokens;
                    mb.CompletionTokens += mk.Value.CompletionTokens;
                    mb.EstimatedUsd += mk.Value.EstimatedUsd;
                }
            }

            static object FormatPeriod(UsagePeriodStats p) => new
            {
                calls = p.Calls,
                promptTokens = p.PromptTokens,
                cachedTokens = p.CachedTokens,
                cacheHitPct = p.PromptTokens > 0 ? Math.Round(p.CachedTokens * 100.0 / p.PromptTokens, 1) : 0.0,
                completionTokens = p.CompletionTokens,
                estimatedUsd = Math.Round(p.EstimatedUsd, 4),
                estimatedInr = Math.Round(p.EstimatedUsd * DefaultInrPerUsd, 2),
                byModel = p.ByModel.ToDictionary(
                    kv => kv.Key,
                    kv => new
                    {
                        calls = kv.Value.Calls,
                        promptTokens = kv.Value.PromptTokens,
                        cachedTokens = kv.Value.CachedTokens,
                        completionTokens = kv.Value.CompletionTokens,
                        estimatedInr = Math.Round(kv.Value.EstimatedUsd * DefaultInrPerUsd, 2)
                    })
            };

            return new
            {
                date = todayKey,
                month = monthPrefix,
                today = FormatPeriod(today),
                thisMonth = FormatPeriod(month)
            };
        }
    }

    /// <summary>
    /// Official published USD per 1M tokens for Gemini models (returns 0 for free/unknown local models).
    /// </summary>
    public static double EstimateCostUsd(string model, int promptTokens, int cachedTokens, int completionTokens)
    {
        var m = model.Trim().ToLowerInvariant();
        if (m.StartsWith("models/")) m = m["models/".Length..];

        var (inPerM, cachedPerM, outPerM) = m switch
        {
            _ when m.Contains("gemini-2.5-flash-lite") => (0.10, 0.01, 0.40),
            _ when m.Contains("gemini-3.1-flash-lite") => (0.25, 0.025, 1.50),
            _ when m.Contains("gemini-3.5-flash-lite") => (0.30, 0.03, 2.50),
            _ when m.Contains("gemini-2.5-flash")      => (0.30, 0.03, 2.50),
            _ when m.Contains("gemini-3.5-flash")      => (1.50, 0.15, 9.00),
            _ when m.Contains("gemini-3.") && m.Contains("lite") => (0.30, 0.03, 2.50),
            _ when m.Contains("gemini-3.")             => (1.50, 0.15, 9.00),
            _ => (0.0, 0.0, 0.0)
        };

        var uncachedPrompt = Math.Max(0, promptTokens - Math.Max(0, cachedTokens));
        return (uncachedPrompt / 1_000_000.0) * inPerM
             + (Math.Max(0, cachedTokens) / 1_000_000.0) * cachedPerM
             + (Math.Max(0, completionTokens) / 1_000_000.0) * outPerM;
    }

    private static UsageStoreSnapshot Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new UsageStoreSnapshot();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<UsageStoreSnapshot>(json, RecipeJson.Options) ?? new UsageStoreSnapshot();
        }
        catch
        {
            return new UsageStoreSnapshot();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_store, RecipeJson.Options));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch { }
    }
}
