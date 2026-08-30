namespace Nova.Server.AI.Agent;

public class NovaAgentRequest
{
    public string Goal { get; set; } = string.Empty;

    public string DeviceId { get; set; } = string.Empty;

    public int MaxSteps { get; set; } = 20;

    public string SessionId { get; set; } = string.Empty;
}