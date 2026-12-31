using System.Text;
using System.Text.Json;

namespace Nova.Server.Execution.Sessions;

public sealed record ConfirmationNotification(
    string RunId,
    string SessionId,
    string Status,
    string ConfirmMode,
    string Prompt,
    string Goal);

/// <summary>
/// Extensible hook invoked whenever Nova pauses for user confirmation or clarification.
/// Voice commands are confirmed aloud on the active Mac voice client; text/remote channels
/// can additionally push notifications (e.g. SMS/Telegram/ntfy webhook) via Confirmation:WebhookUrl.
/// </summary>
public interface IConfirmationNotifier
{
    Task NotifyAsync(ConfirmationNotification notification, CancellationToken ct = default);
}

public sealed class WebhookConfirmationNotifier : IConfirmationNotifier
{
    private readonly HttpClient _http;
    private readonly IConfiguration _config;

    public WebhookConfirmationNotifier(HttpClient http, IConfiguration config)
    {
        _http = http;
        _config = config;
    }

    public async Task NotifyAsync(ConfirmationNotification notification, CancellationToken ct = default)
    {
        var webhookUrl = _config["Confirmation:WebhookUrl"];
        if (string.IsNullOrWhiteSpace(webhookUrl)) return;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, webhookUrl.Trim());
            var token = _config["Confirmation:WebhookToken"];
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token.Trim()}");

            req.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    runId = notification.RunId,
                    sessionId = notification.SessionId,
                    status = notification.Status,
                    confirmMode = notification.ConfirmMode,
                    prompt = notification.Prompt,
                    goal = notification.Goal
                }),
                Encoding.UTF8,
                "application/json");

            await _http.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"Confirmation webhook notification failed: {ex.Message}");
        }
    }
}
