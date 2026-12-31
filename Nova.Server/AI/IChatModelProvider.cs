namespace Nova.Server.AI;

public interface IChatModelProvider
{
    Task<string> GetResponseAsync(
        string systemPrompt,
        string message,
        string? imagePath = null,
        CancellationToken cancellationToken = default);
}