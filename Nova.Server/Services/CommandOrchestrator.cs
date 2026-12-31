using Microsoft.AspNetCore.SignalR;
using Nova.Core.Commands;
using Nova.Server.Devices;
using Nova.Server.Hubs;

namespace Nova.Server.Services;

/// <summary>Sends one command to a connected Mac agent and waits for its result.</summary>
public class CommandOrchestrator
{
    private readonly DeviceRegistry _devices;
    private readonly CommandResultWaiter _resultWaiter;
    private readonly IHubContext<NovaHub> _hub;

    public CommandOrchestrator(
        DeviceRegistry devices,
        CommandResultWaiter resultWaiter,
        IHubContext<NovaHub> hub)
    {
        _devices = devices;
        _resultWaiter = resultWaiter;
        _hub = hub;
    }

    public async Task<NovaCommandResult> ExecuteCommandAsync(
        string deviceId,
        NovaCommand command,
        CancellationToken cancellationToken)
    {
        var device = _devices.Get(deviceId);

        if (device is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' was not found.");
        }

        if (!device.IsOnline || device.ConnectionId is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is offline.");
        }

        var resultTask = _resultWaiter.WaitAsync(
            command.Id,
            cancellationToken);

        await _hub.Clients
            .Client(device.ConnectionId)
            .SendAsync(
                "ReceiveCommand",
                command,
                cancellationToken);

        return await resultTask;
    }
}
