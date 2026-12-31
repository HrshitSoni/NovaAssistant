namespace Nova.Server.Execution;

public class CapabilityExecutionResult
{
    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;

    public object? Data { get; set; }

    /// <summary>Recipe steps that completed before the result was produced (accessibility recipes).</summary>
    public int CompletedSteps { get; set; }

    public static CapabilityExecutionResult Ok(
        string message,
        object? data = null)
    {
        return new CapabilityExecutionResult
        {
            Success = true,
            Message = message,
            Data = data
        };
    }

    public static CapabilityExecutionResult Fail(
        string message)
    {
        return new CapabilityExecutionResult
        {
            Success = false,
            Message = message
        };
    }

    public static CapabilityExecutionResult Fail(
        string message,
        int completedSteps)
    {
        return new CapabilityExecutionResult
        {
            Success = false,
            Message = message,
            CompletedSteps = completedSteps
        };
    }
}
