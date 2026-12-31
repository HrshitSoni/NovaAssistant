using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;

namespace Nova.Tests.Support;

/// <summary>Wires NovaAgent to deterministic fakes. No delays, no network, no Mac.</summary>
public sealed class Harness
{
    public FakeDevice Device { get; } = new();
    public ScriptedAI Ai { get; } = new();
    public FakeRegistry Registry { get; set; }
    public FakeCapabilityStore Capabilities { get; } = new();
    public FakeExecutor Executor { get; } = new();
    public MemoryObservationStore Store { get; } = new();
    public ISubgoalCapabilityRunner? SubgoalCapabilities { get; set; }
    public Nova.Server.Execution.Web.IWebSearchService? WebSearch { get; set; }
    public AgentOptions Options { get; } = new()
    {
        PostActionDelay = TimeSpan.Zero,
        VerificationDelay = TimeSpan.Zero,
        AppLaunchSettleDelay = TimeSpan.Zero,
        StablePollInterval = TimeSpan.Zero,
        StableWaitTimeout = TimeSpan.Zero,
        LogSink = null
    };

    public Harness(params string[] installedApps) =>
        Registry = new FakeRegistry(installedApps.Length > 0 ? installedApps : new[] { "TestApp" });

    public NovaAgent Agent() => new(Ai, Registry, Capabilities, Store, Executor, Device, Options, SubgoalCapabilities, WebSearch);

    public Task<AgentRunResult> RunAsync(string goal, int maxSteps = 20) =>
        Agent().RunWithResultAsync(new NovaAgentRequest { Goal = goal, DeviceId = "dev", MaxSteps = maxSteps }, CancellationToken.None);

    public AgentRunResult Run(string goal, int maxSteps = 20) => RunAsync(goal, maxSteps).GetAwaiter().GetResult();
}
