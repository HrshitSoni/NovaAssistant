using System.Text.Json;

namespace Nova.Server.AI;

/// <summary>Schema for one tool offered to the generic tool-calling agent.</summary>
public sealed record ToolSpec(
    string Name,
    string Description,
    object ParametersSchema);

/// <summary>A single tool invocation requested by the model.</summary>
public sealed record ToolCall(
    string Id,
    string Name,
    string ArgumentsJson,
    JsonElement? ExtraContent = null)
{
    public JsonElement ParseArguments()
    {
        if (string.IsNullOrWhiteSpace(ArgumentsJson))
            return JsonSerializer.SerializeToElement(new Dictionary<string, object>());
        try
        {
            using var doc = JsonDocument.Parse(ArgumentsJson, new JsonDocumentOptions { AllowTrailingCommas = true });
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new Dictionary<string, object>());
        }
    }
}

/// <summary>One message in a multi-turn OpenAI-compatible tool-calling conversation.</summary>
public sealed class ChatTurn
{
    public required string Role { get; init; } // system | user | assistant | tool
    public string? Content { get; set; }
    public IReadOnlyList<ToolCall>? ToolCalls { get; init; }
    public JsonElement? ExtraContent { get; init; }
    public string? ToolCallId { get; init; }
    public string? Name { get; init; }

    /// <summary>
    /// Optional tag used by the agent loop to compact superseded raw DOM/AX snapshots
    /// without losing the conversational flow or tool-call pairing required by the API.
    /// </summary>
    public string? CompactTag { get; init; }

    public static ChatTurn System(string text) => new() { Role = "system", Content = text };
    public static ChatTurn User(string text) => new() { Role = "user", Content = text };
    public static ChatTurn Assistant(string? text, IReadOnlyList<ToolCall>? calls = null, JsonElement? extraContent = null) =>
        new() { Role = "assistant", Content = text, ToolCalls = calls, ExtraContent = extraContent };
    public static ChatTurn Tool(string callId, string name, string content, string? compactTag = null) =>
        new() { Role = "tool", ToolCallId = callId, Name = name, Content = content, CompactTag = compactTag };
}

/// <summary>Structured reply from one tool-calling model turn.</summary>
public sealed record ToolChatReply(
    string Content,
    IReadOnlyList<ToolCall> ToolCalls,
    string FinishReason,
    JsonElement? ExtraContent = null);

/// <summary>Native OpenAI-compatible multi-turn tool-calling model provider.</summary>
public interface IToolChatModelProvider
{
    Task<ToolChatReply> ChatWithToolsAsync(
        IReadOnlyList<ChatTurn> messages,
        IReadOnlyList<ToolSpec> tools,
        CancellationToken cancellationToken = default);
}
