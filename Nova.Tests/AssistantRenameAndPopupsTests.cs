using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Xunit;

namespace Nova.Tests;

public class AssistantRenameAndPopupsTests
{
    private sealed class InMemoryMemoryStore : IMemoryStore
    {
        private readonly List<MemoryEntry> _entries = new();
        public Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>(_entries.ToList());
        public Task SetAsync(string key, string value, string category = "fact", CancellationToken ct = default)
        {
            _entries.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            _entries.Add(new MemoryEntry { Key = key, Value = value, Category = category });
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(_entries.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    private sealed class PopupFakeDevice : IDeviceCommandGateway
    {
        public List<(string Command, Dictionary<string, string> Args)> Sent { get; } = new();
        public void EnsureOnline(string deviceId) { }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string commandType,
            Dictionary<string, string>? arguments,
            CancellationToken cancellationToken = default)
        {
            var args = arguments is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(arguments, StringComparer.OrdinalIgnoreCase);
            Sent.Add((commandType, args));

            if (commandType == "computer.get_foreground_app")
                return Task.FromResult(new NovaCommandResult { Success = true, Message = "Brave Browser" });

            if (commandType == "computer.inspect_accessibility")
            {
                return Task.FromResult(new NovaCommandResult
                {
                    Success = true,
                    Message = """
                    [
                      {"role":"AXSheet","subRole":"AXDialog","title":"Save","description":"Download dialog","value":"","x":420,"y":180,"width":520,"height":360,"actions":[]},
                      {"role":"AXButton","subRole":"AXDialog","title":"Open","description":"Open downloaded file","value":"","x":810,"y":490,"width":90,"height":32,"actions":["AXPress"]},
                      {"role":"AXButton","subRole":"","title":"Allow","description":"Allow download","value":"","x":710,"y":490,"width":90,"height":32,"actions":["AXPress"]}
                    ]
                    """
                });
            }

            return Task.FromResult(new NovaCommandResult { Success = true, Message = "ok" });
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
    public void AssistantProfile_ParsesVoiceRenameAndResetAndRejectsInvalidNames()
    {
        Assert.True(AssistantProfile.TryParseRenameCommand("I will address you as Rain", out var n1, out var r1));
        Assert.Equal("Rain", n1);
        Assert.False(r1);

        Assert.True(AssistantProfile.TryParseRenameCommand("from now on I'll call you jarvis please", out var n2, out _));
        Assert.Equal("Jarvis", n2);

        Assert.True(AssistantProfile.TryParseRenameCommand("change your name to Luna", out var n3, out _));
        Assert.Equal("Luna", n3);

        Assert.True(AssistantProfile.TryParseRenameCommand("reset your name", out var n4, out var r4));
        Assert.Equal("Nova", n4);
        Assert.True(r4);

        Assert.True(AssistantProfile.TryParseRenameCommand("aaj se tumhara naam hai Sophie", out var n5, out var r5));
        Assert.Equal("Sophie", n5);
        Assert.False(r5);

        Assert.True(AssistantProfile.TryParseRenameCommand("ab se tera naam Rain hai", out var n6, out _));
        Assert.Equal("Rain", n6);

        // Reserved control words & normal commands must NOT trigger renaming:
        Assert.False(AssistantProfile.TryParseRenameCommand("I will call you stop", out _, out _));
        Assert.False(AssistantProfile.TryParseRenameCommand("open youtube and play rain sounds", out _, out _));
    }

    [Fact]
    public async Task AgentRequestHandler_RefreshesAssistantNameAfterAgentRenamesViaMemoryTool()
    {
        var memory = new InMemoryMemoryStore();
        await memory.SetAsync(AssistantProfile.MemoryKey, "Om Chaubey", "preference");

        var recipes = new EmptyRecipeStore();
        var runner = new RecipeRunner(new MechanismRegistry(Array.Empty<IMechanism>()), new DefaultRecipeCheckEvaluator(new SystemProcessRunner()), recipes.GetAsync);
        var caps = new CapabilityService(recipes, new CapabilityRouter(new NoopChatModel()), runner, new EmptyTraceStore());

        // Simulate the generic agent saving a new assistant_name via memory tool in a language/phrasing not matched by regex.
        var handler = new AgentRequestHandler(
            caps,
            compound: null,
            agent: async (_, ct) =>
            {
                await AssistantProfile.SetNameAsync(memory, "Sophie", ct);
                return new AgentRunResult { Status = TerminationReason.Completed, Message = "Renamed to Sophie." };
            },
            runs: new MemoryRunStore(),
            onlineDevices: () => new[] { "mac-1" },
            memory: memory);

        var reply = await handler.HandleAsync(new NovaAgentRequest
        {
            Goal = "tu s'appelles Sophie maintenant",
            InputChannel = "voice"
        }, CancellationToken.None);

        Assert.Equal(200, reply.StatusCode);
        // Must return the NEW name immediately in the same response (not the stale pre-run name!).
        Assert.Equal("Sophie", reply.Body["assistantName"]);
    }

    [Fact]
    public async Task GenericToolRegistry_MemorySaveCanonicalizesAssistantNameAliases()
    {
        var memory = new InMemoryMemoryStore();
        await memory.SetAsync(AssistantProfile.MemoryKey, "OldName", "preference");
        await memory.SetAsync("preferred_name", "OldName", "preference");

        var tools = new GenericToolRegistry(new PopupFakeDevice(), memory: memory);
        var session = new GenericToolSession { DeviceId = "mac-1", Confirm = false };

        var res = await tools.ExecuteAsync(
            new ToolCall("m1", "memory", """{"action":"save","key":"preferred_name","value":"Sophie"}"""),
            session,
            CancellationToken.None);

        Assert.True(res.Ok, res.Output);
        Assert.Equal("Sophie", await AssistantProfile.GetNameAsync(memory));
        var entries = await memory.ListAsync();
        Assert.Equal("Sophie", entries.First(e => e.Key == AssistantProfile.MemoryKey).Value);
        Assert.Equal("Sophie", entries.First(e => e.Key == "preferred_name").Value);
    }

    [Fact]
    public async Task AgentRequestHandler_PersistsCustomAssistantNameAndSupportsCustomStopAndWakeStripping()
    {
        var memory = new InMemoryMemoryStore();
        var recipes = new EmptyRecipeStore();
        var runner = new RecipeRunner(new MechanismRegistry(Array.Empty<IMechanism>()), new DefaultRecipeCheckEvaluator(new SystemProcessRunner()), recipes.GetAsync);
        var caps = new CapabilityService(recipes, new CapabilityRouter(new NoopChatModel()), runner, new EmptyTraceStore());

        var handler = new AgentRequestHandler(
            caps,
            compound: null,
            agent: (_, _) => Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "unused" }),
            runs: new MemoryRunStore(),
            onlineDevices: () => new[] { "mac-1" },
            memory: memory);

        var reply = await handler.HandleAsync(new NovaAgentRequest
        {
            Goal = "I will address you as Rain",
            InputChannel = "voice"
        }, CancellationToken.None);

        Assert.Equal(200, reply.StatusCode);
        Assert.Equal("Rain", reply.Body["assistantName"]);
        Assert.Equal("Rain", await AssistantProfile.GetNameAsync(memory));

        // Strictly the set name works for stop buzzword and voice transcript stripping (old name "Nova" is ignored!).
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("Rain stop", "Rain"));
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("Hey Rain quit", "Rain"));
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("stop", "Rain"));
        Assert.False(AgentRequestHandler.IsStopExecutionCommand("Nova stop", "Rain"));
        Assert.False(AgentRequestHandler.IsStopExecutionCommand("Hey Nova quit", "Rain"));
        Assert.True(AgentRequestHandler.IsStopExecutionCommand("Nova stop", "Nova"));

        Assert.Equal("open YouTube", VoiceTranscriptionService.CleanTranscript("Hey Rain, open YouTube", "Rain"));
        Assert.Equal("set volume to 30", VoiceTranscriptionService.CleanTranscript("Rain set volume to 30", "Rain"));
        Assert.Equal("Hey Nova, open YouTube", VoiceTranscriptionService.CleanTranscript("Hey Nova, open YouTube", "Rain"));
        Assert.Equal("open YouTube", VoiceTranscriptionService.CleanTranscript("Hey Nova, open YouTube", "Nova"));
    }

    [Fact]
    public async Task AssistantProfile_FallsBackToLegacyPreferredNameAndSyncsOnRename()
    {
        var memory = new InMemoryMemoryStore();
        await memory.SetAsync("preferred_name", "Rain", "preference");

        Assert.Equal("Rain", await AssistantProfile.GetNameAsync(memory));

        await AssistantProfile.SetNameAsync(memory, "Luna");
        Assert.Equal("Luna", await AssistantProfile.GetNameAsync(memory));
        var entries = await memory.ListAsync();
        Assert.Equal("Luna", entries.First(e => e.Key == "preferred_name").Value);
    }

    [Fact]
    public async Task GenericToolRegistry_MacInspectWithEmptyAppSurfacesPopupsAndClicksThem()
    {
        var device = new PopupFakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var session = new GenericToolSession { DeviceId = "mac-1", Confirm = false };

        // Empty app "" inspects frontmost app + active overlay popups (e.g. Download / Open dialog over browser).
        var snap = await tools.ExecuteAsync(
            new ToolCall("i1", "mac_inspect", """{"app":""}"""),
            session,
            CancellationToken.None);

        Assert.True(snap.Ok, snap.Output);
        Assert.Contains("[POPUP]", snap.Output);
        Assert.Contains("\"Open\"", snap.Output);
        Assert.Contains("\"Allow\"", snap.Output);
        Assert.Equal("Brave Browser", session.ActiveApp);

        // Clicking [2] ("Open" popup button) executes cleanly.
        var click = await tools.ExecuteAsync(
            new ToolCall("c1", "mac_click", """{"id":2}"""),
            session,
            CancellationToken.None);

        Assert.True(click.Ok, click.Output);
    }
}
