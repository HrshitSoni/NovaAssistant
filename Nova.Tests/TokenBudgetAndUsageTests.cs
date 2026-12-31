using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.Diagnostics;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Sessions;
using Xunit;

namespace Nova.Tests;

public class TokenBudgetAndUsageTests
{
    private sealed class CapturingToolModel : IToolChatModelProvider
    {
        public List<List<ChatTurn>> Calls { get; } = new();
        public Task<ToolChatReply> ChatWithToolsAsync(
            IReadOnlyList<ChatTurn> messages,
            IReadOnlyList<ToolSpec> tools,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(messages.ToList());
            return Task.FromResult(new ToolChatReply("Done.", Array.Empty<ToolCall>(), "stop"));
        }
    }

    private sealed class DummyDevice : IDeviceCommandGateway
    {
        public void EnsureOnline(string deviceId) { }
        public Task<NovaCommandResult> SendAsync(string deviceId, string commandType, Dictionary<string, string>? arguments, CancellationToken ct = default) =>
            Task.FromResult(new NovaCommandResult { Success = true, Message = "ok" });
    }

    private sealed class InMemoryStore : IMemoryStore
    {
        private readonly List<MemoryEntry> _items = new();
        public Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MemoryEntry>>(_items.ToList());
        public Task SetAsync(string key, string value, string category = "fact", CancellationToken ct = default)
        {
            _items.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            _items.Add(new MemoryEntry { Key = key, Value = value, Category = category });
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(_items.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    [Fact]
    public void TokenUsageTracker_EstimatesFlashLiteAt5xLowerCostAndAppliesCacheDiscount()
    {
        var flashCost = TokenUsageTracker.EstimateCostUsd("gemini-3.5-flash", 1_000_000, cachedTokens: 0, completionTokens: 100_000);
        var liteCost = TokenUsageTracker.EstimateCostUsd("gemini-3.5-flash-lite", 1_000_000, cachedTokens: 0, completionTokens: 100_000);
        var liteCached = TokenUsageTracker.EstimateCostUsd("gemini-3.5-flash-lite", 1_000_000, cachedTokens: 800_000, completionTokens: 100_000);

        Assert.True(flashCost > liteCost * 4.0, $"Expected 3.5-flash ({flashCost}) to be >4x 3.5-flash-lite ({liteCost})");
        Assert.True(liteCached < liteCost * 0.65, $"Expected 80% cache hit ({liteCached}) to cut input cost significantly vs uncached ({liteCost})");

        var tmp = Path.Combine(Path.GetTempPath(), $"nova-usage-{Guid.NewGuid():N}.json");
        try
        {
            var tracker = new TokenUsageTracker(tmp);
            tracker.Record("gemini-3.5-flash-lite", promptTokens: 4000, cachedTokens: 3000, completionTokens: 200);
            Assert.True(File.Exists(tmp));

            var reloaded = new TokenUsageTracker(tmp);
            var json = System.Text.Json.JsonSerializer.Serialize(reloaded.GetSummary());
            Assert.Contains("gemini-3.5-flash-lite", json);
            Assert.Contains("\"cacheHitPct\":75", json);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public async Task GenericNovaAgent_KeepsSystemPromptByteIdenticalForPrefixCachingAcrossDynamicContexts()
    {
        var memory = new InMemoryStore();
        var model = new CapturingToolModel();
        var tools = new GenericToolRegistry(new DummyDevice(), memory: memory);
        var agent = new GenericNovaAgent(model, tools, memory: memory);

        // Call 1: confirm=false, empty memory
        await agent.RunAsync(new NovaAgentRequest { Goal = "hello", DeviceId = "mac-1", Confirm = false }, null, CancellationToken.None);

        // Call 2: confirm=true, custom name, personal facts, active session history
        await memory.SetAsync("assistant_name", "Rain", "preference");
        await memory.SetAsync("favorite_song", "Kesariya", "fact");
        var session = new SessionState
        {
            SessionId = "s-cache",
            Turns = new List<SessionTurn> { new() { Goal = "hi", Status = "Completed", Summary = "Hello!" } }
        };
        await agent.RunAsync(new NovaAgentRequest { Goal = "play it", DeviceId = "mac-1", Confirm = true }, session, CancellationToken.None);

        Assert.Equal(2, model.Calls.Count);
        // Message[0] must remain 100% static so Gemini implicit prefix caching hits at 90% discount!
        Assert.Equal(model.Calls[0][0].Content, model.Calls[1][0].Content);
        // Dynamic context (confirm, custom name, facts) goes into a separate session context turn.
        Assert.Contains(model.Calls[1].Skip(1), m => (m.Content ?? string.Empty).Contains("Your name: Rain") && (m.Content ?? string.Empty).Contains("Confirmation: GRANTED"));
    }

    [Fact]
    public void FastRoutes_MatchesCommonZeroTokenShortcutsAndRejectsAmbiguousPhrases()
    {
        var recipes = new[]
        {
            new RecipeDefinition { Id = "system.volume" },
            new RecipeDefinition { Id = "music.toggle" },
            new RecipeDefinition { Id = "app.quit" },
            new RecipeDefinition { Id = "bluetooth.connect" },
            new RecipeDefinition { Id = "bluetooth.disconnect" },
        };

        var v = FastRoutes.TryMatch("volume 35", recipes);
        Assert.NotNull(v);
        Assert.Equal("system.volume", v!.Recipe!.Id);
        Assert.Equal("35", v.Arguments["level"]);

        var mute = FastRoutes.TryMatch("mute", recipes);
        Assert.Equal("0", mute!.Arguments["level"]);

        var pause = FastRoutes.TryMatch("pause music", recipes);
        Assert.Equal("music.toggle", pause!.Recipe!.Id);

        var quit = FastRoutes.TryMatch("quit TextEdit", recipes);
        Assert.Equal("app.quit", quit!.Recipe!.Id);
        Assert.Equal("TextEdit", quit.Arguments["app"]);

        // Must NOT fast-route multi-app / ambiguous requests:
        Assert.Null(FastRoutes.TryMatch("close all other apps", recipes));
        Assert.Null(FastRoutes.TryMatch("close this tab", recipes));

        var bt = FastRoutes.TryMatch("turn on bluetooth and connect to Harshit's JBL", recipes);
        Assert.NotNull(bt);
        Assert.Equal("bluetooth.connect", bt!.Recipe!.Id);
        Assert.Equal("Harshit's JBL", bt.Arguments["device"]);
    }
}
