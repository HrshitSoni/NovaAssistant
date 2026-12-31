using System.Text.Json;

namespace Nova.Server.Knowledge.Applications;

public class CapabilityDefinition
{
    public string Id { get; set; } = string.Empty;

    public string Application { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string ExecutionMethod { get; set; } = string.Empty;

    public Dictionary<string, JsonElement> Arguments { get; set; } = new();

    /// <summary>Reusable, validated accessibility command recipe.</summary>
    public List<AccessibilityCapabilityStep> AccessibilitySteps { get; set; } = new();

    public bool RequiresVisualConfirmation { get; set; }

    public double Confidence { get; set; }
}