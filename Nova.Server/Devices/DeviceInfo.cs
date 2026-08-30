namespace Nova.Server.Devices;

public class DeviceInfo
{
    public required string DeviceId { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    public string? ConnectionId { get; set; }

    public DateTime LastSeen { get; set; }

    public bool IsOnline { get; set; }
}