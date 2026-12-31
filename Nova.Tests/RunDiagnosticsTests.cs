using Microsoft.Extensions.Configuration;
using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Devices;
using Nova.Server.Diagnostics;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Xunit;

namespace Nova.Tests;

public class RunDiagnosticsTests
{
    private sealed class FakeModel : IChatModelProvider
    {
        private readonly Queue<string> _replies;
        public FakeModel(params string[] replies) => _replies = new Queue<string>(replies);

        public Task<string> GetResponseAsync(
            string systemPrompt,
            string message,
            string? imagePath = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_replies.Count > 0 ? _replies.Dequeue() : "{\"recipe\":null}");
    }

    private sealed class MemoryRecipeStore : IRecipeStore
    {
        public List<RecipeDefinition> Recipes { get; } = new();
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Recipes);
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Recipes.FirstOrDefault(r => r.Id == id));
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default)
        {
            Recipes.Add(recipe);
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Recipes.RemoveAll(r => r.Id == id) > 0);
    }

    private sealed class MemoryTraceStore : ITraceStore
    {
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Array.Empty<RecipeTrace>());
    }

    private sealed class MemoryRunStore : IRunStore
    {
        public List<RunRecord> Runs { get; } = new();
        public Task SaveAsync(RunRecord run, CancellationToken ct = default)
        {
            Runs.Insert(0, run);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Runs.Take(limit).ToList());
        public Task<RunRecord?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Runs.FirstOrDefault(r => r.Id == id));
    }

    private sealed class FakeMechanism : IMechanism
    {
        public string Name => "fake";
        public List<string> ExecutedOps { get; } = new();
        public Func<RecipeStep, StepResult>? Behavior { get; set; }

        public Task<StepResult> ExecuteAsync(RecipeStep step, RecipeBindings bindings, CancellationToken ct)
        {
            var arg = step.Args.TryGetValue("level", out var lvl) ? $"_{lvl}" : string.Empty;
            ExecutedOps.Add((step.Op ?? step.Id) + arg);
            return Task.FromResult(Behavior is null ? StepResult.Success("ok") : Behavior(step));
        }
    }

    private sealed class FakeCheckEvaluator : IRecipeCheckEvaluator
    {
        public Task<StepResult> EvaluateAsync(RecipeCheck check, RecipeBindings bindings, CancellationToken ct) =>
            Task.FromResult(StepResult.Success("verified"));
    }

    private sealed class FakePermissions : IPermissionService
    {
        public int EnsureCalls { get; private set; }
        public int CheckCalls { get; private set; }
        public string AccessibilityState { get; set; } = PermissionStates.Allowed;

        public Task<PermissionResult> CheckAsync(string kind, string? target, CancellationToken ct = default)
        {
            CheckCalls++;
            var state = kind == "accessibility" ? AccessibilityState : PermissionStates.Allowed;
            return Task.FromResult(new PermissionResult(state, $"{kind}: {state}"));
        }

        public Task<PermissionResult> EnsureAsync(string kind, string? target, CancellationToken ct = default)
        {
            EnsureCalls++;
            return Task.FromResult(new PermissionResult(PermissionStates.Allowed, "ok"));
        }
    }

    private sealed class OfflineGateway : IDeviceCommandGateway
    {
        public void EnsureOnline(string deviceId) => throw new InvalidOperationException("offline");
        public Task<NovaCommandResult> SendAsync(string deviceId, string type, Dictionary<string, string> args, CancellationToken ct) =>
            Task.FromResult(new NovaCommandResult { Success = false, Message = "offline" });
    }

    private static (AgentRequestHandler Handler, MemoryRunStore Runs, FakeMechanism Mech) BuildHandler(
        FakeModel model,
        IEnumerable<RecipeDefinition> recipes,
        Func<NovaAgentRequest, CancellationToken, Task<AgentRunResult>>? agent = null)
    {
        var store = new MemoryRecipeStore();
        store.Recipes.AddRange(recipes);
        var mech = new FakeMechanism();
        var runner = new RecipeRunner(new MechanismRegistry(new[] { mech }), new FakeCheckEvaluator(), (id, ct) => store.GetAsync(id, ct));
        var service = new CapabilityService(store, new CapabilityRouter(model), runner, new MemoryTraceStore());
        var compound = new CompoundPlanner(service);
        var runs = new MemoryRunStore();
        var handler = new AgentRequestHandler(
            service,
            compound,
            agent ?? ((_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "ax ok" })),
            runs,
            () => new[] { "Mac" });
        return (handler, runs, mech);
    }

    [Fact]
    public async Task CompoundRequestOfKnownRecipes_RunsAsPlan_WithoutEnteringAx()
    {
        var bt = new RecipeDefinition
        {
            Id = "bluetooth.on",
            Title = "Turn Bluetooth on",
            Steps = { new RecipeStep { Id = "on", Mechanism = "fake", Op = "bt_on" } },
            Post = { new RecipeCheck { Check = "ok" } }
        };
        var vol = new RecipeDefinition
        {
            Id = "system.volume",
            Title = "Set volume",
            Params = { new RecipeParam { Name = "level", Type = "number", Required = true } },
            Steps = { new RecipeStep { Id = "vol", Mechanism = "fake", Op = "vol", Args = { ["level"] = "{{level}}" } } },
            Post = { new RecipeCheck { Check = "ok" } }
        };

        // Call 1 (whole request): no single recipe matches.
        // Call 2 (clause 1): bluetooth.on. Call 3 (clause 2): system.volume with 50.
        var model = new FakeModel(
            "{\"recipe\":null,\"reason\":\"compound\"}",
            "{\"recipe\":\"bluetooth.on\",\"arguments\":{}}",
            "{\"recipe\":\"system.volume\",\"arguments\":{\"level\":\"50\"}}");

        var axCalled = false;
        var (handler, runs, mech) = BuildHandler(model, new[] { bt, vol }, (_, _) =>
        {
            axCalled = true;
            return Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed });
        });

        var reply = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "turn on bluetooth and set volume to 50" },
            CancellationToken.None);

        Assert.Equal(200, reply.StatusCode);
        Assert.False(axCalled);
        Assert.Equal("plan", reply.Record.Path);
        Assert.True(reply.Record.Verified);
        Assert.Equal(new[] { "bt_on", "vol_50" }, mech.ExecutedOps.ToArray());
        Assert.Single(runs.Runs);
        Assert.NotNull(await runs.GetAsync(reply.Record.Id));
    }

    [Fact]
    public async Task CompoundRequestWithIrreversibleStep_GatesBeforeRunningAnything()
    {
        var open = new RecipeDefinition
        {
            Id = "app.open",
            Title = "Open an app",
            Params = { new RecipeParam { Name = "app", Required = true } },
            Steps = { new RecipeStep { Id = "open", Mechanism = "fake", Op = "open_{{app}}" } }
        };
        var call = new RecipeDefinition
        {
            Id = "contacts.call",
            Title = "Call a contact",
            Risk = RiskLevels.Irreversible,
            Params = { new RecipeParam { Name = "contact", Required = true } },
            Steps = { new RecipeStep { Id = "dial", Mechanism = "fake", Op = "call_{{contact}}" } }
        };

        var model = new FakeModel(
            "{\"recipe\":null}",
            "{\"recipe\":\"app.open\",\"arguments\":{\"app\":\"FaceTime\"}}",
            "{\"recipe\":\"contacts.call\",\"arguments\":{\"contact\":\"Mom\"}}");

        var (handler, _, mech) = BuildHandler(model, new[] { open, call });
        var reply = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "open FaceTime and call Mom", Confirm = false },
            CancellationToken.None);

        Assert.Equal("NeedsConfirmation", reply.Record.Status);
        Assert.Empty(mech.ExecutedOps);
        Assert.Contains("-y", reply.Record.Diagnosis.NextSafeOption);
    }

    [Fact]
    public async Task SetupException_ReturnsStructuredDiagnosisAndRunId()
    {
        var model = new FakeModel("{\"recipe\":null}");
        var (handler, runs, _) = BuildHandler(model, Array.Empty<RecipeDefinition>(), (_, _) =>
            throw new InvalidOperationException("MacAgent device 'Mac' is not online."));

        var reply = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "do something custom", DeviceId = "Mac" },
            CancellationToken.None);

        Assert.Equal(400, reply.StatusCode);
        Assert.False(reply.Record.Success);
        Assert.Equal("setup", reply.Record.Diagnosis.Phase);
        Assert.Contains("Nova.MacAgent", reply.Record.Diagnosis.NextSafeOption);
        Assert.StartsWith("Stopped during setup", reply.Record.Summary);
        Assert.Single(runs.Runs);
    }

    [Fact]
    public void FailureText_ExtractsVerdictFromMultiLineSwiftJson()
    {
        var raw = "{\"success\":false,\"error\":\"cannotComplete\"}\n{\"success\":false,\"error\":\"No matching accessibility element was pressed.\"}";
        Assert.Equal("No matching accessibility element was pressed.", FailureText.OneLine(raw));
    }

    [Fact]
    public async Task Doctor_DetectsPortMismatchAndDeniedPermission_WithoutPrompting()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:BaseUrl"] = "https://api.groq.com/openai/v1",
                ["Model:Model"] = "openai/gpt-oss-120b",
                ["Model:ApiKey"] = "test-key"
            })
            .Build();
        var perms = new FakePermissions { AccessibilityState = PermissionStates.Denied };
        var doctor = new DoctorService(config, new DeviceRegistry(), new OfflineGateway(), new MemoryRecipeStore(), perms);

        var report = await doctor.CheckAsync(new[] { "http://localhost:5000" }, "http://localhost:5059");
        var json = System.Text.Json.JsonSerializer.Serialize(report);

        Assert.Equal(0, perms.EnsureCalls);
        Assert.True(perms.CheckCalls >= 2);
        Assert.Contains("\"portAgreement\":false", json);
        Assert.Contains("Port mismatch", json);
        Assert.Contains("Accessibility permission is denied", json);
    }
}
