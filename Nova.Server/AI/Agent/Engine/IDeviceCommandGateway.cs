using Microsoft.AspNetCore.SignalR;
using Nova.Core.Commands;
using Nova.Server.Devices;
using Nova.Server.Hubs;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// The only way the agent talks to a Mac device. Production uses SignalR;
/// tests substitute a deterministic fake device.
/// </summary>
public interface IDeviceCommandGateway
{
    void EnsureOnline(string deviceId);

    Task<NovaCommandResult> SendAsync(
        string deviceId,
        string type,
        Dictionary<string, string> arguments,
        CancellationToken cancellationToken);
}

public sealed class HubDeviceCommandGateway : IDeviceCommandGateway
{
    private readonly DeviceRegistry _devices;
    private readonly IHubContext<NovaHub> _hub;
    private readonly CommandResultWaiter _resultWaiter;

    public HubDeviceCommandGateway(
        DeviceRegistry devices,
        IHubContext<NovaHub> hub,
        CommandResultWaiter resultWaiter)
    {
        _devices = devices;
        _hub = hub;
        _resultWaiter = resultWaiter;
    }

    public void EnsureOnline(string deviceId)
    {
        var device = _devices.Get(deviceId);
        if (device is null || !device.IsOnline || device.ConnectionId is null)
            throw new InvalidOperationException(
                $"MacAgent device '{deviceId}' is not online. Start Nova.MacAgent and register the device first.");
    }

    public async Task<NovaCommandResult> SendAsync(
        string deviceId,
        string type,
        Dictionary<string, string> arguments,
        CancellationToken cancellationToken)
    {
        EnsureOnline(deviceId);
        var device = _devices.Get(deviceId)!;
        var command = new NovaCommand
        {
            Type = type,
            Arguments = new Dictionary<string, string>(arguments, StringComparer.OrdinalIgnoreCase)
        };

        // Every device command must complete or time out. A disconnected or stale
        // agent must not leave the HTTP /agent request pending forever.
        using var commandTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        commandTimeout.CancelAfter(TimeSpan.FromSeconds(25));

        try
        {
            var resultTask = _resultWaiter.WaitAsync(command.Id, commandTimeout.Token);
            await _hub.Clients.Client(device.ConnectionId!).SendAsync(
                "ReceiveCommand", command, commandTimeout.Token);
            return await resultTask;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Mac agent did not return a result for '{type}' within 25 seconds. " +
                "The command was cancelled so the agent request cannot hang indefinitely.");
        }
    }
}
