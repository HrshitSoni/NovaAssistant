using System.Text.Json;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Execution.Memory;

/// <summary>
/// Advisory hint remembering a UI control (by generic role + label, never by brittle coordinates
/// or ephemeral DOM id) that previously succeeded on a given app or website host. Used only to
/// keep useful controls inside the planner's observation window — never as a second action store.
/// </summary>
public sealed class UiElementHint
{
    public string Scope { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int Hits { get; set; } = 1;
    public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
}

public interface IUiMemoryStore
{
    Task<IReadOnlyList<UiElementHint>> GetHintsAsync(string scope, CancellationToken cancellationToken = default);
    Task RecordSuccessAsync(string scope, string role, string label, string description, CancellationToken cancellationToken = default);
}

public sealed class FileUiMemoryStore : IUiMemoryStore
{
    private const int MaxHints = 200;
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileUiMemoryStore(string? rootPath = null)
    {
        var dir = rootPath ?? Path.Combine(AppContext.BaseDirectory, "Knowledge", "Memory");
        _filePath = Path.Combine(dir, "ui-hints.json");
    }

    public async Task<IReadOnlyList<UiElementHint>> GetHintsAsync(string scope, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scope)) return Array.Empty<UiElementHint>();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var all = await ReadUnsafeAsync(cancellationToken);
            return all
                .Where(h => h.Scope.Equals(scope.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(h => h.Hits)
                .ThenByDescending(h => h.LastUsedUtc)
                .Take(12)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordSuccessAsync(
        string scope,
        string role,
        string label,
        string description,
        CancellationToken cancellationToken = default)
    {
        scope = (scope ?? string.Empty).Trim();
        role = (role ?? string.Empty).Trim();
        label = (label ?? string.Empty).Trim();
        description = (description ?? string.Empty).Trim();
        if (scope.Length == 0 || role.Length == 0 || (label.Length == 0 && description.Length == 0))
            return;

        // Avoid memorizing transient URLs or massive dynamic titles as static UI hints.
        if (label.Length > 80) label = label[..80];
        if (description.Length > 80) description = description[..80];

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var all = await ReadUnsafeAsync(cancellationToken);
            var existing = all.FirstOrDefault(h =>
                h.Scope.Equals(scope, StringComparison.OrdinalIgnoreCase) &&
                h.Role.Equals(role, StringComparison.OrdinalIgnoreCase) &&
                h.Label.Equals(label, StringComparison.OrdinalIgnoreCase) &&
                h.Description.Equals(description, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                existing.Hits++;
                existing.LastUsedUtc = DateTime.UtcNow;
            }
            else
            {
                all.Add(new UiElementHint
                {
                    Scope = scope,
                    Role = role,
                    Label = label,
                    Description = description,
                    Hits = 1,
                    LastUsedUtc = DateTime.UtcNow
                });
            }

            if (all.Count > MaxHints)
            {
                all = all
                    .OrderByDescending(h => h.LastUsedUtc)
                    .Take(MaxHints)
                    .ToList();
            }

            await WriteUnsafeAsync(all, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<UiElementHint>> ReadUnsafeAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return new List<UiElementHint>();
        try
        {
            await using var stream = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<List<UiElementHint>>(stream, RecipeJson.Options, ct)
                   ?? new List<UiElementHint>();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new List<UiElementHint>();
        }
    }

    private async Task WriteUnsafeAsync(List<UiElementHint> hints, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var temp = _filePath + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, hints, RecipeJson.Options, ct);
        File.Move(temp, _filePath, overwrite: true);
    }
}
