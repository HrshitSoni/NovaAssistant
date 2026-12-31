using Nova.Server.Execution.Recipes;

namespace Nova.Server.AI.Agent;

/// <summary>
/// Optional bridge from one planned subgoal to the declared-capability engine. The whole-request
/// router deliberately refuses partial matches, so a compound request never reaches a recipe
/// there; routing each subgoal on its own lets the deterministic mechanisms do the parts they
/// actually cover while the accessibility planner handles the rest.
/// </summary>
public interface ISubgoalCapabilityRunner
{
    Task<CapabilityOutcome> RunAsync(
        string goal,
        string deviceId,
        bool confirm,
        CancellationToken cancellationToken);
}

public sealed class SubgoalCapabilityRunner : ISubgoalCapabilityRunner
{
    private readonly CapabilityService _capabilities;

    public SubgoalCapabilityRunner(CapabilityService capabilities) => _capabilities = capabilities;

    public Task<CapabilityOutcome> RunAsync(
        string goal,
        string deviceId,
        bool confirm,
        CancellationToken cancellationToken) =>
        _capabilities.ExecuteAsync(
            new NovaAgentRequest
            {
                Goal = goal,
                DeviceId = deviceId,
                Confirm = confirm,
                MaxSteps = 1
            },
            cancellationToken);
}
