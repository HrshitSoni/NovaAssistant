
namespace Nova.Server.Devices;

public class DeviceRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, DeviceInfo> _devices = new();

    public void Register(DeviceInfo device, string connectionId)
    {
        lock (_lock)
        {
            device.ConnectionId = connectionId;
            device.IsOnline = true;
            device.LastSeen = DateTime.UtcNow;

            _devices[device.DeviceId] = device;
        }
    }

    public DeviceInfo? Get(string deviceId)
    {
        lock (_lock)
        {
            _devices.TryGetValue(deviceId, out var device);
            return device;
        }
    }

    public DeviceInfo? FindByConnectionId(string connectionId)
    {
        lock (_lock)
        {
            return _devices.Values.FirstOrDefault(
                device => device.ConnectionId == connectionId);
        }
    }

    public IReadOnlyCollection<DeviceInfo> GetAll()
    {
        lock (_lock)
        {
            return _devices.Values.ToArray();
        }
    }

    public void Disconnect(string deviceId, string? connectionId = null)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var device))
                return;

            // Do not let a stale connection disconnect a newer one.
            if (connectionId is not null &&
                device.ConnectionId != connectionId)
                return;

            device.IsOnline = false;
            device.LastSeen = DateTime.UtcNow;
            device.ConnectionId = null;
        }
    }
}
