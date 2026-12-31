using System.Text.Json;
using Nova.Core.Commands;

namespace Nova.Server.AI.Agent.Engine;

public readonly record struct ClassifiedResult(ActionOutcome Outcome, FailureReason Failure, bool EffectUnknown);

/// <summary>
/// Turns a device result into an outcome and a failure reason. The Swift helpers can print
/// several JSON lines (one per matching element whose action failed, then a final verdict);
/// the LAST JSON line is the verdict.
/// </summary>
public static class DeviceResultClassifier
{
    public static ClassifiedResult Classify(string commandType, NovaCommandResult result)
    {
        var lines = JsonLines(result.Message);
        var last = lines.Count > 0 ? lines[^1] : (JsonElement?)null;

        if (result.Success)
        {
            if (last is { } v && v.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.False)
                return new(ActionOutcome.SucceededNoEffect, FailureReason.None, false);
            return new(ActionOutcome.Succeeded, FailureReason.None, false);
        }

        var message = result.Message ?? string.Empty;
        if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return new(ActionOutcome.Failed, FailureReason.DeviceTimeout, true);

        if (message.Contains("requires", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Unsupported", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Unknown command", StringComparison.OrdinalIgnoreCase))
            return new(ActionOutcome.Failed, FailureReason.InvalidAction, false);

        if (SelectorQuery.IsSelectorAction(commandType))
        {
            // An earlier matching element that rejected the action means the OS saw the request.
            var rejected = lines.Take(Math.Max(0, lines.Count - 1)).Any(HasRealError) || (last is { } l && HasRealError(l));
            if (rejected) return new(ActionOutcome.Failed, FailureReason.ActionRejected, true);
            if (message.Contains("No matching", StringComparison.OrdinalIgnoreCase))
                return new(ActionOutcome.Failed, FailureReason.TargetNotFound, false);
        }

        return new(ActionOutcome.Failed, FailureReason.DeviceError, true);
    }

    private static bool HasRealError(JsonElement line)
    {
        if (!line.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String) return false;
        var text = error.GetString() ?? string.Empty;
        return text.Length > 0 &&
               !text.Equals("success", StringComparison.OrdinalIgnoreCase) &&
               !text.StartsWith("No matching", StringComparison.OrdinalIgnoreCase);
    }

    public static List<JsonElement> JsonLines(string? output)
    {
        var result = new List<JsonElement>();
        foreach (var line in (output ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) result.Add(doc.RootElement.Clone());
            }
            catch (JsonException) { /* not JSON: ignore */ }
        }
        return result;
    }
}
