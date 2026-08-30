namespace Nova.Core.Commands;

public class NovaCommandResult
{
    public string CommandId { get; set; } = string.Empty;

    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;
}