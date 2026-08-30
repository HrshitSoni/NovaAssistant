using Microsoft.AspNetCore.SignalR;
using Nova.Server.Devices;
using Nova.Core.Commands;

namespace Nova.Server.Hubs;

public class NovaHub : Hub
{
    private readonly DeviceRegistry _devices;
    private readonly CommandResultWaiter _resultWaiter;

    public NovaHub(
        DeviceRegistry devices,
        CommandResultWaiter resultWaiter)
    {
        _devices = devices;
        _resultWaiter = resultWaiter;
    }

    public async Task RegisterDevice(
        string deviceId,
        string name,
        string type)
    {
        var device = new DeviceInfo
        {
            DeviceId = deviceId,
            Name = name,
            Type = type,
            LastSeen = DateTime.UtcNow,
            IsOnline = true
        };

        _devices.Register(
            device,
            Context.ConnectionId);

        Console.WriteLine(
            $"Device registered: {device.Name} ({device.Type})");

        await Clients.Caller.SendAsync(
            "DeviceRegistered",
            device);
    }

    public async Task SendCommandToDevice(
        string deviceId,
        NovaCommand command)
    {
        var device = _devices.Get(deviceId);

        if (device is null)
        {
            throw new HubException(
                $"Device '{deviceId}' was not found.");
        }

        if (!device.IsOnline || device.ConnectionId is null)
        {
            throw new HubException(
                $"Device '{deviceId}' is offline.");
        }

        await Clients.Client(device.ConnectionId)
            .SendAsync("ReceiveCommand", command);
    }

    public async Task CommandResult(
        NovaCommandResult result)
    {
        Console.WriteLine(
            $"Command result received: {result.CommandId}");

        Console.WriteLine(
            $"Success: {result.Success}");

        Console.WriteLine(
            $"Message: {result.Message}");

        _resultWaiter.Complete(result);

        await Task.CompletedTask;
    }
    public override async Task OnDisconnectedAsync(
        Exception? exception)
    {
        Console.WriteLine(
            $"Device disconnected: {Context.ConnectionId}");

        await base.OnDisconnectedAsync(exception);
    }
}