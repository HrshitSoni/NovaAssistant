using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Nova.MacAgent.Commands;
using Nova.Core.Commands;

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .Build();

var serverUrl = configuration["NovaServer:Url"]
    ?? throw new InvalidOperationException(
        "NovaServer:Url is not configured.");

Console.WriteLine("Nova Mac Agent starting...");
Console.WriteLine($"Nova Server: {serverUrl}");

var commandHandler = new CommandHandler();
var deviceId = Environment.MachineName;
var deviceName = Environment.MachineName;
var deviceType = "Mac";

var connection = new HubConnectionBuilder()
    .WithUrl($"{serverUrl}/nova")
    .WithAutomaticReconnect()
    .Build();

connection.Reconnecting += error =>
{
    Console.WriteLine(
        $"Connection lost. Reconnecting... {error?.Message}");

    return Task.CompletedTask;
};

connection.Reconnected += connectionId =>
{
    Console.WriteLine(
        $"Connected again. Connection ID: {connectionId}");

    return Task.CompletedTask;
};

connection.Closed += error =>
{
    Console.WriteLine(
        $"Connection closed: {error?.Message}");

    return Task.CompletedTask;
};

connection.On<NovaCommand>("ReceiveCommand", async command =>
{
    var result = await commandHandler.HandleAsync(command);

    await connection.InvokeAsync(
        "CommandResult",
        result);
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

            await connection.InvokeAsync(
                "RegisterDevice",
                deviceId,
                deviceName,
                deviceType);

            Console.WriteLine("Device registered with Nova Server!");
        }

        await Task.Delay(5000);
    }
    catch (Exception ex)
    {
        Console.WriteLine(
            $"Connection failed: {ex.Message}");

        await Task.Delay(5000);
    }
}