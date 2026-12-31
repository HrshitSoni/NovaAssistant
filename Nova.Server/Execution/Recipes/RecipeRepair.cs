using System.Text.Json;
using Nova.Core.Computer;
using Nova.Server.AI.Agent.Engine;

namespace Nova.Server.Execution.Recipes;

/// <summary>
/// One concrete way to execute the step that failed. The executor decides when to run it
/// and how many times; the repair service only finds candidates from the live UI.
/// </summary>
public sealed record RepairCandidate(string Key, RecipeStep Step, string Summary);

/// <summary>
/// Finds the correct execution method for a failed step without a model call. Kept behind
/// an interface so tests never touch a real Mac.
/// </summary>
public interface IRecipeRepairService
{
    Task<IReadOnlyList<RepairCandidate>> FindCandidatesAsync(
        RecipeDefinition recipe,
        RecipeRunResult failed,
        IReadOnlyDictionary<string, string> bindings,
        string? deviceId,
        CancellationToken cancellationToken = default);
}

public sealed class NoopRecipeRepairService : IRecipeRepairService
{
    public Task<IReadOnlyList<RepairCandidate>> FindCandidatesAsync(
        RecipeDefinition recipe,
        RecipeRunResult failed,
        IReadOnlyDictionary<string, string> bindings,
        string? deviceId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RepairCandidate>>(Array.Empty<RepairCandidate>());
}

/// <summary>A known selector field holding the label the user meant.</summary>
public sealed record AxSelectorCandidate(string Field, string Value);

/// <summary>An element that carries the label, and where the label lives on it.</summary>
public sealed record AxSelectorMatch(AccessibilityElement Element, string Field, string FieldName);

/// <summary>
/// Repairs a failed AX press on its own: inspects the live UI, finds every element that
/// actually carries the user's label, and proposes the selector field and role that can
/// press it. Enabled, pressable elements are proposed first, so a disabled toolbar button
/// does not hide an enabled menu bar item with the same label. The fix comes from the UI,
/// so it stays generic rather than a per-app patch.
/// </summary>
public sealed class AxSelectorRepairService : IRecipeRepairService
{
    private readonly IDeviceCommandGateway _gateway;

    public AxSelectorRepairService(IDeviceCommandGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<IReadOnlyList<RepairCandidate>> FindCandidatesAsync(
        RecipeDefinition recipe,
        RecipeRunResult failed,
        IReadOnlyDictionary<string, string> bindings,
        string? deviceId,
        CancellationToken cancellationToken = default)
    {
        if (failed.Ok || string.IsNullOrWhiteSpace(failed.FailedStepId) || string.IsNullOrWhiteSpace(deviceId))
            return Array.Empty<RepairCandidate>();

        var original = FindFailedStep(recipe, failed);
        if (original is null ||
            !string.Equals(original.Mechanism, "ax", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(original.Op, "press", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<RepairCandidate>();

        var bound = original.Bind(new RecipeBindings(bindings));
        var selector = FindSelector(bound, out _);
        if (selector is null)
            return Array.Empty<RepairCandidate>();

        var app = bound.Args.GetValueOrDefault("app") ?? string.Empty;
        var requestedRole = bound.Args.GetValueOrDefault("role");

        var elements = await InspectAsync(
            deviceId,
            app,
            bound.Args.GetValueOrDefault("maxDepth") ?? "12",
            cancellationToken);

        if (elements is null || elements.Count == 0)
            return Array.Empty<RepairCandidate>();

        return BuildCandidates(elements, requestedRole, selector, bound);
    }

    private static RecipeStep? FindFailedStep(RecipeDefinition recipe, RecipeRunResult failed)
    {
        if (failed.FailedStepIndex >= 0 && failed.FailedStepIndex < recipe.Steps.Count)
        {
            var indexed = recipe.Steps[failed.FailedStepIndex];
            if (string.IsNullOrWhiteSpace(failed.FailedStepId) ||
                string.Equals(indexed.Id, failed.FailedStepId, StringComparison.OrdinalIgnoreCase))
                return indexed;
        }

        return recipe.Steps.FirstOrDefault(step =>
            string.Equals(step.Id, failed.FailedStepId, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<RepairCandidate> BuildCandidates(
        List<AccessibilityElement> elements,
        string? requestedRole,
        AxSelectorCandidate selector,
        RecipeStep bound)
    {
        var matches = new List<AxSelectorMatch>();
        foreach (var element in elements)
        {
            var field = FieldFor(element, selector.Value);
            if (field is not null)
                matches.Add(new AxSelectorMatch(element, field.Value.Field, field.Value.FieldName));
        }

        // A disabled button and an enabled menu bar item can share a label. Try the one the
        // device can actually press first; the requested role is only a tie-breaker.
        var ordered = matches
            .OrderByDescending(match => IsPressable(match.Element))
            .ThenByDescending(match => RoleMatches(match.Element, requestedRole))
            .ThenBy(match => match.Element.Depth)
            .ToList();

        var candidates = new List<RepairCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var match in ordered)
        {
            var key = $"{match.Element.Role}|{match.Field}";
            if (!seen.Add(key)) continue;

            var corrected = new RecipeStep
            {
                Id = bound.Id,
                Mechanism = bound.Mechanism,
                Op = bound.Op,
                Output = bound.Output,
                Permission = bound.Permission,
                Target = bound.Target,
                Post = bound.Post,
                Critical = bound.Critical,
                OnFail = bound.OnFail,
                TimeoutSeconds = bound.TimeoutSeconds,
                Idempotent = bound.Idempotent,
                Args = new Dictionary<string, string>(bound.Args, StringComparer.OrdinalIgnoreCase)
            };

            corrected.Args.Remove(selector.Field);
            corrected.Args[match.Field] = selector.Value;
            corrected.Args["role"] = match.Element.Role;

            var pressable = IsPressable(match.Element);
            var summary = pressable
                ? $"label '{selector.Value}' is on {match.Element.Role} in {match.FieldName}; " +
                  $"retrying with {match.Field} and role {match.Element.Role}"
                : $"label '{selector.Value}' is on {match.Element.Role} in {match.FieldName} " +
                  $"but it is disabled; retrying with {match.Field}";

            candidates.Add(new RepairCandidate(key, corrected, summary));
        }

        return candidates;
    }

    private static (string Field, string FieldName)? FieldFor(AccessibilityElement element, string label)
    {
        if (TextNormalizer.ContainsTitle(element.Title, label))
            return ("titleContains", "Title");

        if (TextNormalizer.ContainsFolded(element.Description, label))
            return ("descriptionContains", "Description");

        if (TextNormalizer.ContainsFolded(element.Value, label))
            return ("valueContains", "Value");

        return null;
    }

    private static bool IsPressable(AccessibilityElement element) =>
        AccessibilityMatcher.IsUsable(element, new SelectorQuery { RequiredAction = "AXPress" });

    private static bool RoleMatches(AccessibilityElement element, string? requestedRole) =>
        !string.IsNullOrWhiteSpace(requestedRole) &&
        string.Equals(element.Role, requestedRole, StringComparison.OrdinalIgnoreCase);

    private async Task<List<AccessibilityElement>?> InspectAsync(
        string deviceId,
        string app,
        string maxDepth,
        CancellationToken cancellationToken)
    {
        try
        {
            var observation = await _gateway.SendAsync(
                deviceId,
                "computer.inspect_accessibility",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["app"] = app,
                    ["maxDepth"] = maxDepth,
                    ["maxElements"] = "600"
                },
                cancellationToken);

            if (!observation.Success || string.IsNullOrWhiteSpace(observation.Message))
                return null;

            using var document = JsonDocument.Parse(observation.Message);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("elements", out var elementsProperty) &&
                elementsProperty.ValueKind == JsonValueKind.Array)
                root = elementsProperty;

            var elements = JsonSerializer.Deserialize<List<AccessibilityElement>>(
                root.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return elements ?? new List<AccessibilityElement>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static AxSelectorCandidate? FindSelector(RecipeStep step, out string selectorValue)
    {
        selectorValue = string.Empty;
        foreach (var key in SelectorKeys)
            if (step.Args.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return new AxSelectorCandidate(key, value);

        return null;
    }

    private static readonly string[] SelectorKeys =
    {
        "titleEquals", "titleContains", "descriptionContains", "valueContains", "nameContains"
    };
}
