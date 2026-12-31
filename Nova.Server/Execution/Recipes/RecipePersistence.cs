using System.Text.Json;

namespace Nova.Server.Execution.Recipes;

/// <summary>Shared JSON settings for recipes, traces and learned drafts.</summary>
public static class RecipeJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
}

public interface IRecipeStore
{
    Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken cancellationToken = default);

    Task<RecipeDefinition?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task SaveAsync(RecipeDefinition recipe, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>One JSON file per recipe. A corrupt file is skipped, never fatal.</summary>
public sealed class FileRecipeStore : IRecipeStore
{
    private readonly string _rootPath;

    public FileRecipeStore(string? rootPath = null)
    {
        _rootPath = rootPath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Recipes");
    }

    public async Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_rootPath)) return Array.Empty<RecipeDefinition>();

        var recipes = new List<RecipeDefinition>();

        foreach (var path in Directory.EnumerateFiles(_rootPath, "*.json"))
        {
            var recipe = await ReadAsync(path, cancellationToken);
            if (recipe is not null) recipes.Add(recipe);
        }

        return recipes.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<RecipeDefinition?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        var path = Path.Combine(_rootPath, FileName(id));
        return File.Exists(path) ? await ReadAsync(path, cancellationToken) : null;
    }

    public async Task SaveAsync(RecipeDefinition recipe, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(recipe.Id))
            throw new ArgumentException("A recipe must have an id.", nameof(recipe));

        Directory.CreateDirectory(_rootPath);

        var path = Path.Combine(_rootPath, FileName(recipe.Id));
        var temp = path + ".tmp";

        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, recipe, RecipeJson.Options, cancellationToken);

        // Replace atomically so a crash never leaves a half-written recipe behind.
        File.Move(temp, path, overwrite: true);
    }

    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return Task.FromResult(false);
        var path = Path.Combine(_rootPath, FileName(id));
        if (!File.Exists(path)) return Task.FromResult(false);
        File.Delete(path);
        return Task.FromResult(true);
    }

    /// <summary>Ids become file names; anything that could escape the directory is dropped.</summary>
    internal static string FileName(string id)
    {
        var safe = string.Concat(id.Trim().Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_'));

        if (string.IsNullOrWhiteSpace(safe) || safe.StartsWith('.')) safe = "recipe" + safe;

        return safe + ".json";
    }

    private static async Task<RecipeDefinition?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RecipeDefinition>(stream, RecipeJson.Options, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>One recorded run of a recipe with concrete arguments.</summary>
public sealed class RecipeTrace
{
    public string RecipeId { get; set; } = string.Empty;
    public DateTime At { get; set; } = DateTime.UtcNow;
    public bool Ok { get; set; }
    public long DurationMs { get; set; }
    public RecipeDefinition Recipe { get; set; } = new();
    public List<StepOutcome> Steps { get; set; } = new();
}

public interface ITraceStore
{
    Task RecordAsync(RecipeTrace trace, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken cancellationToken = default);
}

public sealed class FileTraceStore : ITraceStore
{
    private readonly string _rootPath;

    public FileTraceStore(string? rootPath = null)
    {
        _rootPath = rootPath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Traces");
    }

    public async Task RecordAsync(RecipeTrace trace, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_rootPath);

        var name = $"{trace.At:yyyyMMddTHHmmss}_{FileName(trace.RecipeId)}_{Guid.NewGuid().ToString("N")[..8]}.json";
        await using var stream = File.Create(Path.Combine(_rootPath, name));
        await JsonSerializer.SerializeAsync(stream, trace, RecipeJson.Options, cancellationToken);
    }

    public async Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_rootPath)) return Array.Empty<RecipeTrace>();

        var traces = new List<RecipeTrace>();

        foreach (var path in Directory.EnumerateFiles(_rootPath, "*.json"))
        {
            try
            {
                await using var stream = File.OpenRead(path);
                var trace = await JsonSerializer.DeserializeAsync<RecipeTrace>(stream, RecipeJson.Options, cancellationToken);
                if (trace is null) continue;
                if (recipeId is not null && !string.Equals(trace.RecipeId, recipeId, StringComparison.OrdinalIgnoreCase)) continue;
                traces.Add(trace);
            }
            catch (JsonException)
            {
                // A corrupt trace is evidence we cannot use, not a reason to stop.
            }
        }

        return traces.OrderBy(t => t.At).ToList();
    }

    private static string FileName(string id) =>
        string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_'));
}

/// <summary>
/// Turns repeated successful traces into a draft recipe: differing literals become {{slots}}.
/// Preconditions and postconditions cannot be inferred from a trace, so the draft has none —
/// a human adds them before the draft is promoted out of draft state.
/// </summary>
public static class RecipePromoter
{
    public const int MinimumTraces = 2;

    public static RecipeDefinition? Promote(IReadOnlyList<RecipeTrace> traces)
    {
        if (traces.Count < MinimumTraces) return null;
        if (traces.Any(t => !t.Ok)) return null;

        var first = traces[0].Recipe;
        if (traces.Any(t => !SameShape(first, t.Recipe))) return null;

        var promoted = Clone(first);
        promoted.Id = first.Id + ".learned";
        promoted.Title = first.Title + " (learned)";
        promoted.Draft = true;
        promoted.Origin = null; // A trace-promoted draft is not an app-capability record.
        promoted.Stats = new RecipeStats();
        promoted.Params = new List<RecipeParam>();
        promoted.Pre = new List<RecipeCheck>();
        promoted.Post = new List<RecipeCheck>();

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < first.Steps.Count; index++)
        {
            foreach (var key in first.Steps[index].Args.Keys.ToList())
            {
                var values = traces
                    .Select(t => t.Recipe.Steps[index].Args.TryGetValue(key, out var value) ? value : string.Empty)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (values.Count <= 1)
                {
                    promoted.Steps[index].Args[key] = values.Count == 0 ? string.Empty : values[0];
                    continue;
                }

                var name = UniqueName(key, usedNames);
                promoted.Steps[index].Args[key] = "{{" + name + "}}";
                promoted.Params.Add(new RecipeParam { Name = name, Type = "string", Required = true });
            }
        }

        return promoted.Params.Count == 0 ? null : promoted;
    }

    internal static bool SameShape(RecipeDefinition a, RecipeDefinition b)
    {
        if (a.Steps.Count != b.Steps.Count) return false;

        for (var index = 0; index < a.Steps.Count; index++)
        {
            var left = a.Steps[index];
            var right = b.Steps[index];

            if (!Same(left.Call, right.Call)) return false;
            if (!Same(left.Mechanism, right.Mechanism)) return false;
            if (!Same(left.Op, right.Op)) return false;

            var leftKeys = left.Args.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
            var rightKeys = right.Args.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
            if (!leftKeys.SequenceEqual(rightKeys, StringComparer.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    private static bool Same(string? a, string? b) =>
        string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static string UniqueName(string key, HashSet<string> used)
    {
        var baseName = new string(key.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "value";
        if (char.IsDigit(baseName[0])) baseName = "p" + baseName;

        var name = baseName;
        var suffix = 2;
        while (!used.Add(name)) name = baseName + suffix++;

        return name;
    }

    private static RecipeDefinition Clone(RecipeDefinition recipe)
    {
        var json = JsonSerializer.Serialize(recipe, RecipeJson.Options);
        return JsonSerializer.Deserialize<RecipeDefinition>(json, RecipeJson.Options)!;
    }
}

/// <summary>Looks at recorded traces for one recipe and saves a draft when the pattern is stable.</summary>
public sealed class RecipeLearningService
{
    private readonly ITraceStore _traces;
    private readonly IRecipeStore _recipes;

    public RecipeLearningService(ITraceStore traces, IRecipeStore recipes)
    {
        _traces = traces;
        _recipes = recipes;
    }

    public async Task<RecipeDefinition?> TryPromoteAsync(string recipeId, CancellationToken cancellationToken = default)
    {
        var traces = await _traces.ListAsync(recipeId, cancellationToken);

        // If an existing draft for this recipe is safe/reversible, has an independent postcondition,
        // and has at least MinimumTraces stable successful runs, auto-promote it.
        // Irreversible recipes are NEVER auto-promoted.
        var existing = await _recipes.GetAsync(recipeId, cancellationToken);
        if (existing is { Draft: true } && CanAutoPromote(existing, traces))
        {
            existing.Draft = false;
            await _recipes.SaveAsync(existing, cancellationToken);
            return existing;
        }

        var promoted = RecipePromoter.Promote(traces);
        if (promoted is null) return null;

        await _recipes.SaveAsync(promoted, cancellationToken);
        return promoted;
    }

    public static bool CanAutoPromote(RecipeDefinition draft, IReadOnlyList<RecipeTrace> traces)
    {
        if (!draft.Draft) return false;
        if (string.Equals(draft.Risk, RiskLevels.Irreversible, StringComparison.OrdinalIgnoreCase)) return false;
        if (draft.Unverifiable) return false;

        var hasPostcondition = draft.Post.Count > 0 || draft.Steps.Any(s => s.Post is not null);
        if (!hasPostcondition) return false;

        var successful = traces.Where(t => t.Ok).ToList();
        if (successful.Count < RecipePromoter.MinimumTraces) return false;

        var first = successful[0].Recipe;
        return successful.All(t => RecipePromoter.SameShape(first, t.Recipe));
    }
}
