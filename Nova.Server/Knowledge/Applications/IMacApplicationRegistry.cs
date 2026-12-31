namespace Nova.Server.Knowledge.Applications;

public interface IMacApplicationRegistry
{
    Task<IReadOnlyList<InstalledApplication>> GetApplicationsAsync(
        CancellationToken cancellationToken = default);

    Task<InstalledApplication?> FindApplicationAsync(
        string application,
        CancellationToken cancellationToken = default);
}
