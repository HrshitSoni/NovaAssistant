namespace Nova.Server.Devices;

public class DeviceRegistry
{
    private readonly Dictionary<string, DeviceInfo> _devices = new();

    public void Register(
        DeviceInfo device,
        string connectionId)
    {
        device.ConnectionId = connectionId;
        device.IsOnline = true;
        device.LastSeen = DateTime.UtcNow;

        _devices[device.DeviceId] = device;
    }

    public DeviceInfo? Get(string deviceId)
    {
        _devices.TryGetValue(deviceId, out var device);

        return device;
    }

    public IReadOnlyCollection<DeviceInfo> GetAll()
    {
        return _devices.Values;
    }

    public void Disconnect(string deviceId)
    {
        if (_devices.TryGetValue(deviceId, out var device))
        {
            device.IsOnline = false;
            device.LastSeen = DateTime.UtcNow;
            device.ConnectionId = null;
        }
    }
}