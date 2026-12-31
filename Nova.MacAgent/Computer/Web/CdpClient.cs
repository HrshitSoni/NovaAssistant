using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Nova.MacAgent.Computer.Web;

public sealed record CdpTarget(string Id, string Type, string Title, string Url, string WebSocketDebuggerUrl);

/// <summary>
/// Minimal Chrome DevTools Protocol (CDP) client using only built-in .NET HttpClient and
/// ClientWebSocket. Works with any Chromium-based browser (Brave, Chrome, Arc, Edge, Vivaldi)
/// started with --remote-debugging-port=9222. Zero site-specific logic.
/// </summary>
public sealed class CdpClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public int Port { get; }

    public CdpClient(int? port = null)
    {
        if (port is > 0)
        {
            Port = port.Value;
        }
        else if (int.TryParse(Environment.GetEnvironmentVariable("NOVA_CDP_PORT"), out var envPort) && envPort > 0)
        {
            Port = envPort;
        }
        else
        {
            Port = 9222;
        }
    }

    public async Task<IReadOnlyList<CdpTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync($"http://127.0.0.1:{Port}/json/list", cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        var targets = new List<CdpTarget>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return targets;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var type = GetString(item, "type");
            var ws = GetString(item, "webSocketDebuggerUrl");
            if (!type.Equals("page", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(ws))
                continue;

            targets.Add(new CdpTarget(
                GetString(item, "id"),
                type,
                GetString(item, "title"),
                GetString(item, "url"),
                ws));
        }

        return targets;
    }

    public async Task<CdpTarget?> FindActivePageAsync(
        string? urlContains = null,
        string? titleContains = null,
        CancellationToken cancellationToken = default)
    {
        var targets = await ListTargetsAsync(cancellationToken);
        if (targets.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(urlContains))
        {
            var match = targets.FirstOrDefault(t => t.Url.Contains(urlContains, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        if (!string.IsNullOrWhiteSpace(titleContains))
        {
            var match = targets.FirstOrDefault(t => t.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }

        return targets.FirstOrDefault(t =>
                   t.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   t.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
               ?? targets[0];
    }

    public async Task ActivateTargetAsync(string targetId, CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync(
            $"http://127.0.0.1:{Port}/json/activate/{Uri.EscapeDataString(targetId)}",
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<JsonElement> SendAsync(
        CdpTarget target,
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(target.WebSocketDebuggerUrl), timeoutCts.Token);

        var id = 1;
        var payload = JsonSerializer.Serialize(new
        {
            id,
            method,
            @params = parameters ?? new { }
        });
        var bytes = Encoding.UTF8.GetBytes(payload);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, timeoutCts.Token);

        var buffer = new byte[64 * 1024];
        using var messageStream = new MemoryStream();

        while (ws.State == WebSocketState.Open)
        {
            messageStream.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, timeoutCts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException("CDP WebSocket closed before returning a result.");
                messageStream.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var text = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var replyId) || replyId.GetInt32() != id)
                continue;

            if (root.TryGetProperty("error", out var error))
                throw new InvalidOperationException("CDP error: " + error.GetRawText());

            return root.TryGetProperty("result", out var res) ? res.Clone() : default;
        }

        throw new InvalidOperationException("CDP did not return a reply.");
    }

    public async Task<JsonElement> EvaluateJsonAsync(
        CdpTarget target,
        string expression,
        CancellationToken cancellationToken = default)
    {
        var result = await SendAsync(
            target,
            "Runtime.evaluate",
            new
            {
                expression,
                returnByValue = true,
                awaitPromise = true
            },
            cancellationToken);

        if (result.TryGetProperty("exceptionDetails", out var ex))
            throw new InvalidOperationException("Page script failed: " + ex.GetRawText());

        if (result.TryGetProperty("result", out var inner) &&
            inner.TryGetProperty("value", out var value))
        {
            return value.Clone();
        }

        return default;
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;
}
