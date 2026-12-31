using System.Text.Json.Serialization;

namespace Nova.Server.AI.Agent;

public class NovaAgentRequest
{
    public string Goal { get; set; } = string.Empty;

    public string DeviceId { get; set; } = string.Empty;

    public int MaxSteps { get; set; } = 20;

    public string SessionId { get; set; } = string.Empty;

    /// <summary>Required before an irreversible recipe (call, send, submit) is executed.</summary>
    public bool Confirm { get; set; }

    /// <summary>
    /// Channel the command arrived on: <c>"voice"</c> (user is speaking at the Mac, so confirmations
    /// should be asked aloud in voice format) or <c>"text"</c> (CLI/typed/remote text confirmations).
    /// </summary>
    public string InputChannel { get; set; } = "text";

    /// <summary>
    /// When true (used by interactive CLI clients like <c>scripts/nova</c>), video confirmation
    /// recordings remain active until the client prints the answer and calls
    /// <c>POST /runs/{id}/stop-recording</c>, so terminal outputs appear live inside the video.
    /// </summary>
    public bool ClientStopsRecording { get; set; }

    /// <summary>True once the whole-request router has already checked <see cref="Goal"/>.</summary>
    [JsonIgnore]
    public bool RecipeRouted { get; set; }
}