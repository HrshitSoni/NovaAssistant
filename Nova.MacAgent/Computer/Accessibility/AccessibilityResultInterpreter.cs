using System.Text.Json;

namespace Nova.MacAgent.Computer.Accessibility;

internal readonly record struct AccessibilityOutcome(bool Success, bool Applied, string Error, int Attempts);

/// <summary>
/// Interprets the output of the Swift press / set-value helpers.
///
/// The helpers print one JSON object per matching element whose action FAILED, and
/// then (on success) one more object and exit 0, or (on total failure) a final
/// "No matching ..." object. So the output can legitimately be several lines, and
/// the LAST JSON line is the verdict. Parsing the whole output as one JSON document
/// (the previous behaviour) threw on multi-line output and reported a press that
/// finally succeeded as a failure.
/// </summary>
internal static class AccessibilityResultInterpreter
{
    public static AccessibilityOutcome Interpret(string? output)
    {
        var lines = new List<JsonElement>();
        foreach (var line in (output ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    lines.Add(document.RootElement.Clone());
            }
            catch (JsonException)
            {
                // Not a JSON line (stray diagnostics); ignore.
            }
        }

        if (lines.Count == 0)
            return new AccessibilityOutcome(false, false, "No result was produced by the accessibility helper.", 0);

        var verdict = lines[^1];
        var success = verdict.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        var applied = verdict.TryGetProperty("applied", out var a) ? a.ValueKind == JsonValueKind.True : success;
        var error = verdict.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : string.Empty;
        return new AccessibilityOutcome(success, applied, error, lines.Count);
    }
}
