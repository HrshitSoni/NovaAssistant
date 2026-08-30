namespace Nova.Core.Commands;

public class NovaCommand
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string Type { get; set; } = string.Empty;

    public Dictionary<string, string> Arguments { get; set; } = new();
}