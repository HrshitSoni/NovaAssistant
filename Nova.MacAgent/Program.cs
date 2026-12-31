using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Nova.MacAgent.Commands;
using Nova.MacAgent.Computer.Web;
using Nova.Core.Commands;

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .Build();

var serverUrl = configuration["NovaServer:Url"]
    ?? throw new InvalidOperationException(
        "NovaServer:Url is not configured.");

var version = typeof(CommandHandler).Assembly.GetName().Version?.ToString() ?? "unknown";
Console.WriteLine($"Nova Mac Agent starting (v{version})...");
Console.WriteLine($"Nova Server: {serverUrl}");

var webBridge = new WebExtensionBridge();
try
{
    webBridge.Start();
    Console.WriteLine($"Web extension bridge: ws://127.0.0.1:{webBridge.Port}/ws");
}
catch (Exception ex)
{
    Console.WriteLine($"Web extension bridge could not start on port {webBridge.Port}: {ex.Message}");
}

var commandHandler = new CommandHandler(webBridge);
var deviceId = Environment.MachineName;
var deviceName = Environment.MachineName;
var deviceType = "Mac";

var connection = new HubConnectionBuilder()
    .WithUrl($"{serverUrl}/nova")
    .WithAutomaticReconnect(new InfiniteRetryPolicy())
    .Build();

connection.ServerTimeout = TimeSpan.FromMinutes(2);
connection.KeepAliveInterval = TimeSpan.FromSeconds(15);

var lastRegistration = DateTime.MinValue;

connection.Reconnecting += error =>
{
    Console.WriteLine(
        $"Connection lost. Reconnecting... {error?.Message}");

    return Task.CompletedTask;
};

connection.Reconnected += async connectionId =>
{
    Console.WriteLine(
        $"Connected again. Connection ID: {connectionId}");

    // Automatic reconnect restores the socket, not the server's device table:
    // without re-registering, /devices stays empty and every command is refused.
    try
    {
        await connection.InvokeAsync(
            "RegisterDevice",
            deviceId,
            deviceName,
            deviceType);

        // Mark the heartbeat as satisfied so the loop below does not
        // register a second time on the very next pass.
        lastRegistration = DateTime.UtcNow;

        Console.WriteLine("Device re-registered with Nova Server!");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Re-registration failed: {ex.Message}");
    }
};

connection.Closed += error =>
{
    Console.WriteLine(
        $"Connection closed: {error?.Message}");

    return Task.CompletedTask;
};

connection.On<NovaCommand>("ReceiveCommand", command =>
{
    // Dispatch off the SignalR receive loop so long-running commands (recording, AX inspection)
    // never starve keep-alive heartbeats and cause 30s server timeouts.
    _ = Task.Run(async () =>
    {
        try
        {
            var result = await commandHandler.HandleAsync(command);
            await connection.InvokeAsync("CommandResult", result);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Command '{command.Type}' failed: {ex.Message}");
            try
            {
                await connection.InvokeAsync("CommandResult", new NovaCommandResult
                {
                    CommandId = command.Id,
                    Success = false,
                    Message = ex.Message
                });
            }
            catch { }
        }
    });
});

while (true)
{
    try
    {
        if (connection.State == HubConnectionState.Disconnected)
        {
            Console.WriteLine("Connecting to Nova Server...");

            await connection.StartAsync();

            Console.WriteLine("Connected to Nova Server!");
        }

        // Automatic reconnect only restores the socket. The server's device table is
        // in-memory, so it is empty after a server restart and can also miss the first
        // registration if the Reconnected handler fails. Re-register on a heartbeat so
        // /devices always repopulates without a manual agent restart.
        if (connection.State == HubConnectionState.Connected &&
            DateTime.UtcNow - lastRegistration > TimeSpan.FromSeconds(60))
        {
            await connection.InvokeAsync(
                "RegisterDevice",
                deviceId,
                deviceName,
                deviceType);

            // Silent heartbeat: re-registering does not create a new connection, so do
            // not print a line every minute as if the agent had just connected.
            lastRegistration = DateTime.UtcNow;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine(
            $"Connection failed: {ex.Message}");

        lastRegistration = DateTime.MinValue;
    }

    await Task.Delay(5000);
}

/// <summary>
/// Reconnect forever instead of giving up after four attempts. A laptop that sleeps or
/// loses Wi-Fi can be offline for minutes; the old default policy stopped retrying, the
/// loop saw "Reconnecting" and never registered the device again.
/// </summary>
sealed class InfiniteRetryPolicy : IRetryPolicy
{
    private static readonly TimeSpan[] Delays =
    {
        TimeSpan.Zero,
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    };

    public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
        retryContext.PreviousRetryCount < Delays.Length
            ? Delays[retryContext.PreviousRetryCount]
            : TimeSpan.FromSeconds(30);
}