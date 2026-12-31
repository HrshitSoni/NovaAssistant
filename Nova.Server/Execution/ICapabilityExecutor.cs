using Nova.Server.Knowledge.Applications;

namespace Nova.Server.Execution;

public interface ICapabilityExecutor
{
    bool CanExecute(
        CapabilityDefinition capability);

    Task<CapabilityExecutionResult> ExecuteAsync(
        CapabilityDefinition capability,
        string deviceId,
        CancellationToken cancellationToken = default);
}
