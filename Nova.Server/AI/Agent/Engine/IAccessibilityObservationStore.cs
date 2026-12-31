using Nova.Core.Computer;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// Persistence for diagnostic accessibility snapshots. The engine never uses a
/// stored snapshot to decide an action: every decision is made from a
/// snapshot captured during the current run.
/// </summary>
public interface IAccessibilityObservationStore
{
    Task SaveAsync(AccessibilityObservation observation, CancellationToken cancellationToken = default);
}
