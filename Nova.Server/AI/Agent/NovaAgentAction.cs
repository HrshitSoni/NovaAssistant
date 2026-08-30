using System.Text.Json;

namespace Nova.Server.AI.Agent;

public class NovaAgentAction
{
    public string Type { get; set; } = string.Empty;

    public Dictionary<string, JsonElement> Arguments { get; set; }
        = new();

    public string? Message { get; set; }
}