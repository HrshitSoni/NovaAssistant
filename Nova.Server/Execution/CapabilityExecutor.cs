using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Commands;
using Nova.Server.Knowledge.Applications;
using Nova.Server.Services;

namespace Nova.Server.Execution;

public class CapabilityExecutor : ICapabilityExecutor
{
    private readonly CommandOrchestrator _commandOrchestrator;

    public CapabilityExecutor(
        CommandOrchestrator commandOrchestrator)
    {
        _commandOrchestrator = commandOrchestrator;
    }

    public bool CanExecute(
        CapabilityDefinition capability)
    {
        if (capability is null)
            return false;

        if (capability.ExecutionMethod.Equals(
                "mac.open_app",
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (capability.ExecutionMethod.Equals(
                "mac.accessibility",
                StringComparison.OrdinalIgnoreCase))
        {
            return IsValidAccessibilityRecipe(capability);
        }

        return false;
    }

    public async Task<CapabilityExecutionResult> ExecuteAsync(
        CapabilityDefinition capability,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        if (capability is null)
        {
            return CapabilityExecutionResult.Fail(
                "Capability cannot be null.");
        }

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return CapabilityExecutionResult.Fail(
                "Device ID cannot be empty.");
        }

        if (capability.ExecutionMethod.Equals(
                "mac.open_app",
                StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteOpenApplicationAsync(
                capability,
                deviceId,
                cancellationToken);
        }

        if (capability.ExecutionMethod.Equals(
                "mac.accessibility",
                StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteAccessibilityAsync(
                capability,
                deviceId,
                cancellationToken);
        }

        return CapabilityExecutionResult.Fail(
            $"No executor is available for execution method '{capability.ExecutionMethod}'.");
    }

    private async Task<CapabilityExecutionResult> ExecuteAccessibilityAsync(
        CapabilityDefinition capability,
        string deviceId,
        CancellationToken cancellationToken)
    {
        if (capability.RequiresVisualConfirmation)
        {
            return CapabilityExecutionResult.Fail(
                "This capability requires user confirmation. Interactive confirmation is not wired into this executor yet, so it was not executed.");
        }

        if (!IsValidAccessibilityRecipe(capability))
        {
            return CapabilityExecutionResult.Fail(
                "Accessibility recipe is invalid or has no post-action verification query.");
        }

        if (string.IsNullOrWhiteSpace(capability.Application))
        {
            return CapabilityExecutionResult.Fail(
                "Accessibility capability requires an application name.");
        }

        NovaCommandResult? lastResult = null;
        var completedSteps = 0;

        foreach (var step in capability.AccessibilitySteps)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsRiskyPress(step))
            {
                return CapabilityExecutionResult.Fail(
                    $"Step '{step.CommandType}' targets a potentially consequential action. Nova refused to press it automatically.",
                    completedSteps);
            }

            var arguments = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var pair in step.Arguments)
            {
                if (!TryExpandArgument(
                        pair.Value,
                        capability.Arguments,
                        out var expanded,
                        out var missingArgument))
                {
                    return CapabilityExecutionResult.Fail(
                        $"Recipe step '{step.CommandType}' references missing argument '{missingArgument}'.",
                        completedSteps);
                }

                arguments[pair.Key] = expanded;
            }

            // Never let a cached recipe redirect its own steps to another app.
            arguments["app"] = capability.Application;

            var command = new NovaCommand
            {
                Type = step.CommandType,
                Arguments = arguments
            };

            lastResult = await _commandOrchestrator.ExecuteCommandAsync(
                deviceId,
                command,
                cancellationToken);

            if (!lastResult.Success)
            {
                return CapabilityExecutionResult.Fail(
                    $"Accessibility step {completedSteps + 1} ('{step.CommandType}') failed: {lastResult.Message}",
                    completedSteps);
            }

            if (step.RequireMatch &&
                step.CommandType.Equals(
                    "computer.query_accessibility",
                    StringComparison.OrdinalIgnoreCase) &&
                !QueryResultHasMatches(lastResult.Message))
            {
                return CapabilityExecutionResult.Fail(
                    $"Accessibility verification step {completedSteps + 1} returned no matching elements.",
                    completedSteps);
            }

            completedSteps++;
        }

        var completed = CapabilityExecutionResult.Ok(
            $"Accessibility capability '{capability.Id}' completed {completedSteps} steps, including a matching verification query.",
            lastResult);
        completed.CompletedSteps = completedSteps;
        return completed;
    }

    private static bool IsValidAccessibilityRecipe(
        CapabilityDefinition capability)
    {
        if (capability.AccessibilitySteps is null ||
            capability.AccessibilitySteps.Count == 0)
        {
            return false;
        }

        var allowedCommands = new HashSet<string>(
            new[]
            {
                "computer.activate_app",
                "computer.query_accessibility",
                "computer.find_and_press",
                "computer.press_accessibility",
                "computer.set_accessibility_value",
                "computer.edit_accessibility_value",
                "computer.type",
                "computer.press_key"
            },
            StringComparer.OrdinalIgnoreCase);

        if (capability.AccessibilitySteps.Any(step =>
                step is null ||
                string.IsNullOrWhiteSpace(step.CommandType) ||
                !allowedCommands.Contains(step.CommandType)))
        {
            return false;
        }

        var lastInteraction = -1;
        for (var index = 0; index < capability.AccessibilitySteps.Count; index++)
        {
            var type = capability.AccessibilitySteps[index].CommandType;
            if (type.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("computer.set_accessibility_value", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("computer.edit_accessibility_value", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("computer.type", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("computer.press_key", StringComparison.OrdinalIgnoreCase))
            {
                lastInteraction = index;
            }
        }

        // Require at least one positive query after the final UI interaction.
        return capability.AccessibilitySteps
            .Select((step, index) => new { step, index })
            .Any(item =>
                item.index > lastInteraction &&
                item.step.RequireMatch &&
                item.step.CommandType.Equals(
                    "computer.query_accessibility",
                    StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRiskyPress(AccessibilityCapabilityStep step)
    {
        if (!step.CommandType.Equals("computer.find_and_press", StringComparison.OrdinalIgnoreCase) &&
            !step.CommandType.Equals("computer.press_accessibility", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var targetText = string.Join(" ", step.Arguments
            .Where(pair => pair.Key.Contains("title", StringComparison.OrdinalIgnoreCase) ||
                           pair.Key.Contains("description", StringComparison.OrdinalIgnoreCase) ||
                           pair.Key.Equals("action", StringComparison.OrdinalIgnoreCase) ||
                           pair.Key.Equals("valueContains", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value));

        return Regex.IsMatch(
            targetText,
            @"\b(send|call|delete|remove|purchase|buy|submit|post|publish|log\s*out|transfer|payment|order|block|unsubscribe|confirm)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool TryExpandArgument(
        string template,
        IReadOnlyDictionary<string, JsonElement> values,
        out string expanded,
        out string missingArgument)
    {
        var missing = string.Empty;
        expanded = Regex.Replace(
            template ?? string.Empty,
            @"\{\{(?<name>[A-Za-z0-9_.-]+)\}\}",
            match =>
            {
                var name = match.Groups["name"].Value;
                if (!values.TryGetValue(name, out var value))
                {
                    missing = name;
                    return match.Value;
                }

                return value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString() ?? string.Empty,
                    JsonValueKind.Number => value.ToString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => string.Empty,
                    _ => value.ToString()
                };
            },
            RegexOptions.CultureInvariant);

        missingArgument = missing;
        return string.IsNullOrEmpty(missing);
    }

    private static bool QueryResultHasMatches(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(message);
            return document.RootElement.ValueKind == JsonValueKind.Array &&
                   document.RootElement.GetArrayLength() > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<CapabilityExecutionResult>
        ExecuteOpenApplicationAsync(
            CapabilityDefinition capability,
            string deviceId,
            CancellationToken cancellationToken)
    {
        var app =
            GetStringArgument(
                capability,
                "app");

        if (string.IsNullOrWhiteSpace(app))
        {
            app = capability.Application;
        }

        if (string.IsNullOrWhiteSpace(app))
        {
            return CapabilityExecutionResult.Fail(
                "mac.open_app requires an application name.");
        }

        var command =
            new NovaCommand
            {
                Type = "mac.open_app",
                Arguments =
                {
                    ["app"] = app
                }
            };

        var result =
            await _commandOrchestrator.ExecuteCommandAsync(
                deviceId,
                command,
                cancellationToken);

        return result.Success
            ? CapabilityExecutionResult.Ok(
                result.Message ?? $"Opened '{app}'.",
                result)
            : CapabilityExecutionResult.Fail(
                result.Message ?? $"Failed to open '{app}'.");
    }

    private static string? GetStringArgument(
        CapabilityDefinition capability,
        string key)
    {
        if (!capability.Arguments.TryGetValue(
                key,
                out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String =>
                value.GetString(),

            _ => null
        };
    }
}
