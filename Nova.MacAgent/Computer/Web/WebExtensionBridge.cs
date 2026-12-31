using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Nova.MacAgent.Computer.Web;

/// <summary>
/// Local WebSocket server for the Nova Browser Extension (ws://127.0.0.1:5065/ws).
/// Lets Nova inspect and operate the user's normal logged-in browser tabs with zero
/// CLI flags (--remote-debugging-port is not required).
/// </summary>
public sealed class WebExtensionBridge : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(bool Ok, string Payload)>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private WebSocket? _socket;
    private Task? _acceptLoop;

    public int Port { get; }
    public bool IsConnected => _socket is { State: WebSocketState.Open };

    public WebExtensionBridge(int? port = null)
    {
        if (port is > 0)
            Port = port.Value;
        else if (int.TryParse(Environment.GetEnvironmentVariable("NOVA_WEB_BRIDGE_PORT"), out var envPort) && envPort > 0)
            Port = envPort;
        else
            Port = 5065;
    }

    public void Start()
    {
        if (_acceptLoop is not null) return;
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public async Task<(bool Ok, string Payload)> SendAsync(
        string commandType,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken = default)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
            return (false, JsonSerializer.Serialize(new { success = false, error = "Nova Browser Extension is not connected." }));

        var id = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<(bool Ok, string Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                id,
                type = commandType,
                arguments
            });
            var bytes = Encoding.UTF8.GetBytes(payload);

            await _sendLock.WaitAsync(timeoutCts.Token);
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, timeoutCts.Token);
            }
            finally
            {
                _sendLock.Release();
            }

            return await tcs.Task;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, JsonSerializer.Serialize(new { success = false, error = $"Browser extension did not reply to '{commandType}' within 10 seconds." }));
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                break;
            }

            if (!context.Request.IsWebSocketRequest)
            {
                var status = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    bridge = "Nova.WebExtensionBridge",
                    connected = IsConnected
                }));
                context.Response.ContentType = "application/json";
                context.Response.StatusCode = 200;
                await context.Response.OutputStream.WriteAsync(status, ct);
                context.Response.Close();
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(context, ct), ct);
        }
    }

    private async Task HandleClientAsync(HttpListenerContext context, CancellationToken ct)
    {
        WebSocket? ws = null;
        try
        {
            var wsContext = await context.AcceptWebSocketAsync(null);
            ws = wsContext.WebSocket;

            var previous = Interlocked.Exchange(ref _socket, ws);
            if (previous is not null && previous != ws && previous.State == WebSocketState.Open)
            {
                try { await previous.CloseAsync(WebSocketCloseStatus.NormalClosure, "Replaced by newer connection", CancellationToken.None); }
                catch { /* ignore */ }
            }

            Console.WriteLine("Nova Browser Extension connected.");

            var buffer = new byte[64 * 1024];
            using var ms = new MemoryStream();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                var message = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                DispatchReply(message);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
            // Normal disconnect.
        }
        finally
        {
            if (ws is not null)
            {
                Interlocked.CompareExchange(ref _socket, null, ws);
                ws.Dispose();
                Console.WriteLine("Nova Browser Extension disconnected.");
            }
        }
    }

    private void DispatchReply(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            // Ignore heartbeat pings from the extension.
            if (root.TryGetProperty("type", out var msgType) &&
                msgType.ValueKind == JsonValueKind.String &&
                msgType.GetString() == "ping")
                return;

            if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
                return;

            var id = idProp.GetString() ?? string.Empty;
            if (!_pending.TryRemove(id, out var tcs)) return;

            var ok = root.TryGetProperty("success", out var okProp) && okProp.ValueKind == JsonValueKind.True;
            var payload = root.TryGetProperty("payload", out var payloadProp)
                ? (payloadProp.ValueKind == JsonValueKind.String ? payloadProp.GetString() ?? "{}" : payloadProp.GetRawText())
                : root.GetRawText();

            tcs.TrySetResult((ok, payload));
        }
        catch (JsonException)
        {
            // Ignore malformed messages.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        if (_socket is not null)
        {
            try { _socket.Dispose(); } catch { }
        }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; } catch { }
        }
        _cts.Dispose();
        _sendLock.Dispose();
    }
}
