using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Xunit;

namespace Nova.Tests;

public class AgentControlAndFocusTests
{
    private sealed class RecordingDevice : IDeviceCommandGateway
    {
        public List<(string Command, Dictionary<string, string> Args)> Sent { get; } = new();
        public void EnsureOnline(string deviceId) { }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string commandType,
            Dictionary<string, string>? arguments,
            CancellationToken cancellationToken = default)
        {
            var copy = arguments is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(arguments, StringComparer.OrdinalIgnoreCase);
            Sent.Add((commandType, copy));

            if (commandType == "mac.focus_view")
                return Task.FromResult(new NovaCommandResult { Success = true, Message = $"Focused view ({copy.GetValueOrDefault("mode")})." });

            if (commandType is "web.inspect" or "web.type" or "web.navigate")
            {
                return Task.FromResult(new NovaCommandResult
                {
                    Success = true,
                    Message = """{"success":true,"url":"https://gallery.example/browse","title":"Gallery","mediaPlaying":false,"elements":[{"id":1,"tag":"input","role":"textbox","type":"search","text":"Search","value":"","href":"","ctx":""}]}"""
                });
            }

            return Task.FromResult(new NovaCommandResult { Success = true, Message = "ok" });
        }
    }

    private sealed class ScriptedModel : IToolChatModelProvider
    {
        private readonly Queue<Func<IReadOnlyList<ChatTurn>, CancellationToken, Task<ToolChatReply>>> _steps = new();
        public List<List<ChatTurn>> Captured { get; } = new();

        public void Enqueue(ToolChatReply reply) => _steps.Enqueue((_, _) => Task.FromResult(reply));
        public void EnqueueAsync(Func<IReadOnlyList<ChatTurn>, CancellationToken, Task<ToolChatReply>> fn) => _steps.Enqueue(fn);

        public Task<ToolChatReply> ChatWithToolsAsync(
            IReadOnlyList<ChatTurn> messages,
            IReadOnlyList<ToolSpec> tools,
            CancellationToken cancellationToken = default)
        {
            Captured.Add(messages.Select(m => new ChatTurn
            {
                Role = m.Role,
                Content = m.Content,
                ToolCalls = m.ToolCalls,
                ToolCallId = m.ToolCallId,
                Name = m.Name
            }).ToList());

            return _steps.Count > 0
                ? _steps.Dequeue()(messages, cancellationToken)
                : Task.FromResult(new ToolChatReply("Done.", Array.Empty<ToolCall>(), "stop"));
        }
    }

    private sealed class NoopChatModel : IChatModelProvider
    {
        public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("{}");
    }

    private sealed class EmptyRecipeStore : IRecipeStore
    {
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Array.Empty<RecipeDefinition>());
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<RecipeDefinition?>(null);
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class EmptyTraceStore : ITraceStore
    {
        public Task RecordAsync(RecipeTrace trace, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Array.Empty<RecipeTrace>());
    }

    private sealed class MemoryRunStore : IRunStore
    {
        public List<RunRecord> Saved { get; } = new();
        public Task SaveAsync(RunRecord record, CancellationToken cancellationToken = default) { Saved.Add(record); return Task.CompletedTask; }
        public Task<RunRecord?> GetAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(Saved.FirstOrDefault(r => r.Id == id));
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Saved.TakeLast(limit).ToList());
    }

    [Fact]
    public async Task GenericToolRegistry_MacFocusDispatchesFocusViewModesSafely()
    {
        var device = new RecordingDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var session = new GenericToolSession { DeviceId = "mac-1" };

        var r1 = await tools.ExecuteAsync(
            new ToolCall("f1", "mac_focus", """{"mode":"hide_others","app":"Preview"}"""),
            session,
            CancellationToken.None);
        Assert.True(r1.Ok, r1.Output);
        Assert.Equal("Preview", session.ActiveApp);

        var r2 = await tools.ExecuteAsync(
            new ToolCall("f2", "mac_focus", """{"mode":"show_desktop"}"""),
            session,
            CancellationToken.None);
        Assert.True(r2.Ok, r2.Output);

        Assert.Equal(2, device.Sent.Count);
        Assert.Equal("mac.focus_view", device.Sent[0].Command);
        Assert.Equal("hide_others", device.Sent[0].Args["mode"]);
        Assert.Equal("Preview", device.Sent[0].Args["app"]);
        Assert.Equal("mac.focus_view", device.Sent[1].Command);
        Assert.Equal("show_desktop", device.Sent[1].Args["mode"]);
    }

    [Fact]
    public async Task GenericNovaAgent_InjectsPivotStrategyHintAfterRepeatedNarrowSearches()
    {
        var device = new RecordingDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new ScriptedModel();

        // Inspect -> 3 repeated narrow searches on the same page -> then finish after receiving strategy hint.
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c0", "web_inspect", "{}") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "web_type", """{"id":1,"text":"narrow phrase one","submit":true}""") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c2", "web_type", """{"id":1,"text":"narrow phrase two","submit":true}""") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c3", "web_type", """{"id":1,"text":"narrow phrase three","submit":true}""") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("Broadened to parent category and succeeded.", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(
            new NovaAgentRequest { Goal = "find a specific style item", DeviceId = "mac-1" },
            session: null,
            CancellationToken.None);

        Assert.True(res.Success);
        // The prompt sent right after the 3rd search attempt must include the anti-fixation STRATEGY HINT.
        var lastPrompt = model.Captured[^1];
        Assert.Contains(lastPrompt, m => m.Role == "tool" && (m.Content ?? string.Empty).Contains("[STRATEGY HINT:"));
    }

    [Fact]
    public async Task AgentRequestHandler_StopAndQuitCommandsCancelInFlightExecutionImmediately()
    {
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("stop"));
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("quit"));
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("nova stop"));
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("nova quit"));
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("Hey Nova stop!"));
        Assert.False(AgentRequestHandler.IsStopExecutionCommand("open youtube and stop by the channel"));
        Assert.False(AgentRequestHandler.IsStopExecutionCommand("play don't stop believing"));

        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel();
        model.EnqueueAsync(async (_, ct) =>
        {
            startedTcs.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new ToolChatReply("Should never reach here.", Array.Empty<ToolCall>(), "stop");
        });

        var device = new RecordingDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var genericAgent = new GenericNovaAgent(model, tools);

        var recipes = new EmptyRecipeStore();
        var runner = new RecipeRunner(new MechanismRegistry(Array.Empty<IMechanism>()), new DefaultRecipeCheckEvaluator(new SystemProcessRunner()), recipes.GetAsync);
        var caps = new CapabilityService(recipes, new CapabilityRouter(new NoopChatModel()), runner, new EmptyTraceStore());

        var handler = new AgentRequestHandler(
            caps,
            compound: null,
            agent: (_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "unused" }),
            runs: new MemoryRunStore(),
            onlineDevices: () => new[] { "mac-1" },
            genericAgent: genericAgent);

        // Kick off a slow execution in the background.
        var slowRunTask = handler.HandleAsync(
            new NovaAgentRequest { Goal = "do a long running task", DeviceId = "mac-1" },
            CancellationToken.None);

        await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.ActiveRunCount);

        // Send "nova stop" while the slow task is mid-flight.
        var stopReply = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "nova stop", DeviceId = "mac-1" },
            CancellationToken.None);

        Assert.Equal(200, stopReply.StatusCode);
        Assert.Equal(1, stopReply.Body["stoppedCount"]);

        var cancelledRun = await slowRunTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Cancelled", cancelledRun.Record.Status);
        Assert.Equal("Execution stopped.", cancelledRun.Record.Message);
        Assert.Equal(0, handler.ActiveRunCount);
    }
}
