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

        var existing = _devices.Get(deviceId);
        var isNewConnection = existing is null ||
            existing.ConnectionId != Context.ConnectionId;

        _devices.Register(
            device,
            Context.ConnectionId);

        // The agent re-registers every 60 seconds. Only log a real
        // (re)connect so the console is not spammed once a minute.
        if (isNewConnection)
        {
            Console.WriteLine(
                $"Device registered: {device.Name} ({device.Type})");
        }

        await Clients.Caller.SendAsync(
            "DeviceRegistered",
            device);
    }

    public async Task CommandResult(
        NovaCommandResult result)
    {
        Console.WriteLine(
            $"Command result received: {result.CommandId}");

        Console.WriteLine(
            $"Success: {result.Success}");

        _resultWaiter.Complete(result);

        await Task.CompletedTask;
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var connectionId = Context.ConnectionId;
        var device = _devices.FindByConnectionId(connectionId);

        if (device is not null)
        {
            _devices.Disconnect(device.DeviceId, connectionId);

            Console.WriteLine(
                $"Device disconnected: {device.DeviceId}, connection: {connectionId}");
        }
        else
        {
            Console.WriteLine(
                $"Unregistered connection disconnected: {connectionId}");
        }

        await base.OnDisconnectedAsync(exception);
    }

}