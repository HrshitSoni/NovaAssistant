using Nova.Core.Commands;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Xunit;

namespace Nova.Tests;

public class BluetoothCapabilityTests
{
    private sealed class RecordingGateway : IDeviceCommandGateway
    {
        public List<SentCommand> Sent { get; } = new();

        public NovaCommandResult Reply { get; set; } = new()
        {
            Success = true,
            Message = "{\"success\":true,\"connected\":true,\"power\":true,\"name\":\"JBL Flip Essential 3 SE\"}"
        };

        public void EnsureOnline(string deviceId)
        {
        }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string type,
            Dictionary<string, string> arguments,
            CancellationToken cancellationToken)
        {
            Sent.Add(new SentCommand(type, new Dictionary<string, string>(arguments, StringComparer.OrdinalIgnoreCase)));
            return Task.FromResult(Reply);
        }
    }

    private sealed record SentCommand(string Type, Dictionary<string, string> Args);

    private static RecipeBindings Bindings(string? deviceId = "mac-1") =>
        new(deviceId is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["deviceId"] = deviceId });

    [Fact]
    public async Task DeviceMechanism_ForwardsTheCommandToTheDevice()
    {
        var gateway = new RecordingGateway();
        var mechanism = new DeviceMechanism(gateway);

        var result = await mechanism.ExecuteAsync(
            new RecipeStep
            {
                Id = "connect",
                Mechanism = "device",
                Op = "computer.bluetooth",
                Args = { ["action"] = "connect", ["name"] = "JBL essential flip 3 SE" }
            },
            Bindings(),
            CancellationToken.None);

        Assert.True(result.Ok);
        var sent = Assert.Single(gateway.Sent);
        Assert.Equal("computer.bluetooth", sent.Type);
        Assert.Equal("connect", sent.Args["action"]);
        Assert.Equal("JBL essential flip 3 SE", sent.Args["name"]);
    }

    [Fact]
    public async Task DeviceMechanism_RefusesWithoutADevice()
    {
        var mechanism = new DeviceMechanism(new RecordingGateway());

        var result = await mechanism.ExecuteAsync(
            new RecipeStep { Id = "x", Mechanism = "device", Op = "computer.bluetooth" },
            Bindings(deviceId: null),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("deviceId", result.Error);
    }

    [Fact]
    public async Task BluetoothConnected_PassesOnFreshDeviceState()
    {
        var gateway = new RecordingGateway();
        var evaluator = new DefaultRecipeCheckEvaluator(new NoProcesses(), gateway)
        {
            Delay = (_, _) => Task.CompletedTask
        };

        var result = await evaluator.EvaluateAsync(
            new RecipeCheck
            {
                Check = "bluetooth_connected",
                Args = { ["name"] = "JBL essential flip 3 SE" }
            },
            Bindings(),
            CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains("JBL Flip Essential 3 SE", result.Evidence);
    }

    [Fact]
    public async Task BluetoothConnected_FailsWhenTheDeviceIsNotConnected()
    {
        var gateway = new RecordingGateway
        {
            Reply = new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"connected\":false,\"power\":true,\"name\":\"JBL Flip Essential 3 SE\"}"
            }
        };
        var evaluator = new DefaultRecipeCheckEvaluator(new NoProcesses(), gateway)
        {
            Delay = (_, _) => Task.CompletedTask
        };

        var result = await evaluator.EvaluateAsync(
            new RecipeCheck { Check = "bluetooth_connected", Args = { ["name"] = "JBL" } },
            Bindings(),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("not connected", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BluetoothDisconnected_RequiresTheRequestedState()
    {
        var gateway = new RecordingGateway
        {
            Reply = new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"connected\":true,\"power\":true,\"name\":\"JBL Flip Essential 3 SE\"}"
            }
        };
        var evaluator = new DefaultRecipeCheckEvaluator(new NoProcesses(), gateway)
        {
            Delay = (_, _) => Task.CompletedTask
        };

        var stillConnected = await evaluator.EvaluateAsync(
            new RecipeCheck
            {
                Check = "bluetooth_connected",
                Args = { ["name"] = "JBL", ["connected"] = "false" }
            },
            Bindings(),
            CancellationToken.None);

        gateway.Reply = new NovaCommandResult
        {
            Success = true,
            Message = "{\"success\":true,\"connected\":false,\"power\":true,\"name\":\"JBL Flip Essential 3 SE\"}"
        };
        var disconnected = await evaluator.EvaluateAsync(
            new RecipeCheck
            {
                Check = "bluetooth_connected",
                Args = { ["name"] = "JBL", ["connected"] = "false" }
            },
            Bindings(),
            CancellationToken.None);

        Assert.False(stillConnected.Ok);
        Assert.True(disconnected.Ok);
    }

    [Fact]
    public async Task BluetoothPower_RequiresTheRequestedState()
    {
        var gateway = new RecordingGateway
        {
            Reply = new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"power\":true,\"connected\":false}"
            }
        };
        var evaluator = new DefaultRecipeCheckEvaluator(new NoProcesses(), gateway)
        {
            Delay = (_, _) => Task.CompletedTask
        };

        var on = await evaluator.EvaluateAsync(
            new RecipeCheck { Check = "bluetooth_power", Args = { ["state"] = "on" } },
            Bindings(),
            CancellationToken.None);
        var off = await evaluator.EvaluateAsync(
            new RecipeCheck { Check = "bluetooth_power", Args = { ["state"] = "off" } },
            Bindings(),
            CancellationToken.None);

        Assert.True(on.Ok);
        Assert.False(off.Ok);
    }

    private sealed class NoProcesses : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string file,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, false));
    }
}
