namespace Nova.Server.Knowledge.Applications;

public interface IApplicationCapabilityStore
{
    Task<ApplicationKnowledge?> GetApplicationAsync(
        string application,
        CancellationToken cancellationToken = default);

    Task<CapabilityDefinition?> FindCapabilityAsync(
        string application,
        string action,
        CancellationToken cancellationToken = default);

    Task SaveApplicationAsync(
        ApplicationKnowledge knowledge,
        CancellationToken cancellationToken = default);
}
