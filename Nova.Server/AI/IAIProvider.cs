namespace Nova.Server.AI;

public interface IAIProvider
{
    Task<string> GetResponseAsync(
        string systemPrompt,
        string message,
        string? imagePath = null,
        string? sessionId = null);
}