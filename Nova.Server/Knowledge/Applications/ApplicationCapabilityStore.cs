using System.Text.Json;
using Nova.Server.Execution.Recipes;

namespace Nova.Server.Knowledge.Applications;

/// <summary>
/// Compatibility view over the canonical recipe store. A learned app capability is a
/// <see cref="RecipeDefinition"/> with <see cref="RecipeOrigin.AppCapability"/> metadata;
/// this class converts it back to the shape the old single-app executor expects.
///
/// The old Knowledge/Applications/*.json files are read only by
/// <see cref="MigrateLegacyAsync"/>; new saves go to the recipe store.
/// </summary>
public class ApplicationCapabilityStore : IApplicationCapabilityStore
{
    private readonly IRecipeStore _recipes;
    private readonly string _legacyRootPath;
    private readonly JsonSerializerOptions _legacyJson = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public ApplicationCapabilityStore()
        : this(new FileRecipeStore())
    {
    }

    public ApplicationCapabilityStore(IRecipeStore recipes, string? legacyRootPath = null)
    {
        _recipes = recipes;
        _legacyRootPath = legacyRootPath ?? Path.Combine(
            AppContext.BaseDirectory,
            "Knowledge",
            "Applications");
    }

    public async Task<ApplicationKnowledge?> GetApplicationAsync(
        string application,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(application))
            return null;

        var recipes = await _recipes.ListAsync(cancellationToken);
        var matches = recipes
            .Where(recipe => CapabilityRecipeAdapter.MatchesApplication(recipe, application))
            .OrderBy(recipe => recipe.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 0) return null;

        var origin = matches[0].Origin!;
        var updatedAt = matches
            .Select(recipe => recipe.Origin?.UpdatedAt ?? DateTime.MinValue)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();

        return new ApplicationKnowledge
        {
            Application = string.IsNullOrWhiteSpace(origin.Application) ? application : origin.Application,
            BundleId = origin.BundleId,
            Version = origin.Version,
            UpdatedAt = updatedAt,
            Capabilities = matches.Select(CapabilityRecipeAdapter.ToCapability).ToList()
        };
    }

    public async Task<CapabilityDefinition?> FindCapabilityAsync(
        string application,
        string action,
        CancellationToken cancellationToken = default)
    {
        var knowledge = await GetApplicationAsync(application, cancellationToken);

        return knowledge?.Capabilities.FirstOrDefault(
            capability =>
                capability.Action.Equals(
                    action,
                    StringComparison.OrdinalIgnoreCase));
    }

    public async Task SaveApplicationAsync(
        ApplicationKnowledge knowledge,
        CancellationToken cancellationToken = default)
    {
        if (knowledge is null)
            throw new ArgumentNullException(nameof(knowledge));

        knowledge.UpdatedAt = DateTime.UtcNow;

        foreach (var capability in knowledge.Capabilities)
        {
            if (!IsAccessibilityCapability(capability))
                continue;

            if (string.IsNullOrWhiteSpace(capability.Application))
                capability.Application = knowledge.Application;

            var recipe = CapabilityRecipeAdapter.ToRecipe(capability, knowledge);

            // Re-learning an action must not silently undo a human's promotion.
            if (await _recipes.GetAsync(recipe.Id, cancellationToken) is { Draft: false })
                recipe.Draft = false;

            await _recipes.SaveAsync(recipe, cancellationToken);
        }
    }

    /// <summary>
    /// Imports the old per-app JSON files into the recipe store. Existing recipe ids are
    /// left alone, so running this on every start is safe and idempotent.
    /// </summary>
    public async Task<int> MigrateLegacyAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_legacyRootPath)) return 0;

        var migrated = 0;

        foreach (var path in Directory.EnumerateFiles(_legacyRootPath, "*.json"))
        {
            ApplicationKnowledge? knowledge;
            try
            {
                await using var stream = File.OpenRead(path);
                knowledge = await JsonSerializer.DeserializeAsync<ApplicationKnowledge>(
                    stream,
                    _legacyJson,
                    cancellationToken);
            }
            catch (JsonException)
            {
                // A corrupt legacy file is skipped; it is not a reason to stop the server.
                continue;
            }

            if (knowledge is null || string.IsNullOrWhiteSpace(knowledge.Application))
                continue;

            foreach (var capability in knowledge.Capabilities)
            {
                if (string.IsNullOrWhiteSpace(capability.Id) || !IsAccessibilityCapability(capability))
                    continue;

                if (await _recipes.GetAsync(capability.Id, cancellationToken) is not null)
                    continue;

                if (string.IsNullOrWhiteSpace(capability.Application))
                    capability.Application = knowledge.Application;

                await _recipes.SaveAsync(
                    CapabilityRecipeAdapter.ToRecipe(capability, knowledge),
                    cancellationToken);
                migrated++;
            }
        }

        return migrated;
    }

    private static bool IsAccessibilityCapability(CapabilityDefinition capability) =>
        string.IsNullOrWhiteSpace(capability.ExecutionMethod) ||
        capability.ExecutionMethod.Equals("mac.accessibility", StringComparison.OrdinalIgnoreCase);
}
