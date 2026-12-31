using System.Text.Json;
using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class FrontDoorAndSiteSearchTests
{
    private sealed class FixedModel : IChatModelProvider
    {
        public int Calls { get; private set; }
        public string Reply { get; set; } = "{}";
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Reply);
        }
    }

    private sealed class EmptyRecipeStore : IRecipeStore
    {
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Array.Empty<RecipeDefinition>());
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<RecipeDefinition?>(null);
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class NoTraceStore : ITraceStore
    {
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Array.Empty<RecipeTrace>());
    }

    private sealed class NoRunStore : IRunStore
    {
        public Task SaveAsync(RunRecord run, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Array.Empty<RunRecord>());
        public Task<RunRecord?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<RunRecord?>(null);
    }

    private sealed class DummyProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, "", "", false));
    }

    private static AgentRequestHandler Handler(
        FixedModel normalizerModel, Func<NovaAgentRequest, Task<AgentRunResult>> agent)
    {
        var service = new CapabilityService(
            new EmptyRecipeStore(),
            new CapabilityRouter(new FixedModel()),
            new RecipeRunner(new MechanismRegistry(Array.Empty<IMechanism>()), new DefaultRecipeCheckEvaluator(new DummyProcessRunner())),
            new NoTraceStore());

        return new AgentRequestHandler(
            service,
            new CompoundPlanner(service),
            (req, _) => agent(req),
            new NoRunStore(),
            () => new[] { "Mac" },
            normalizer: new ConversationNormalizer(normalizerModel));
    }

    [Theory]
    [InlineData("calculate 12*8", false, false)]
    [InlineData("turn on bluetooth", false, false)]
    [InlineData("hello nova", false, true)]
    [InlineData("thanks!", false, true)]
    [InlineData("give me a summary of what i am doing not the asking for that i am seeking for my summary", false, true)]
    [InlineData("actually play jazz instead", false, true)]
    [InlineData("do that again", true, true)]
    [InlineData("do that again", false, false)]
    public void NeedsNormalization_OnlyForMessyOrConversationalRequests(string goal, bool history, bool expected) =>
        Assert.Equal(expected, ConversationNormalizer.NeedsNormalization(goal, history));

    [Fact]
    public void Normalizer_RejectsRewritesThatInventValues_ButAcceptsHistoryAndRephrasing()
    {
        var history = new List<SessionTurn> { new() { Goal = "open github.com" } };
        var memory = new List<MemoryEntry>();

        // Rephrasing and a value that came from the recent conversation are fine.
        var ok = ConversationNormalizer.Parse(
            "actually go there again", "{\"kind\":\"command\",\"goal\":\"open github.com\"}", history, memory);
        Assert.Equal("open github.com", ok?.Goal);

        // A number, domain or quoted string the user never said is rejected.
        Assert.Null(ConversationNormalizer.Parse(
            "set it louder", "{\"kind\":\"command\",\"goal\":\"set the volume to 90\"}", history, memory));
        Assert.Null(ConversationNormalizer.Parse(
            "open my bank", "{\"kind\":\"command\",\"goal\":\"open mybank.com\"}", history, memory));
        Assert.Null(ConversationNormalizer.Parse(
            "say hi", "{\"kind\":\"command\",\"goal\":\"copy \\\"secret token\\\" to the clipboard\"}", history, memory));

        // Chat and clarify need their text; unparseable replies fall back to the original request.
        Assert.Equal("chat", ConversationNormalizer.Parse("hi", "{\"kind\":\"chat\",\"reply\":\"Hello!\"}", history, memory)?.Kind);
        Assert.Equal("clarify", ConversationNormalizer.Parse("do it", "{\"kind\":\"clarify\",\"question\":\"Do what?\"}", history, memory)?.Kind);
        Assert.Null(ConversationNormalizer.Parse("hi", "not json", history, memory));
    }

    [Fact]
    public async Task FrontDoor_AnswersChatAndAsksQuestions_WithoutRunningTheAgent()
    {
        var model = new FixedModel { Reply = "{\"kind\":\"chat\",\"reply\":\"Hello! What can I do for you?\"}" };
        var agentCalls = 0;
        var handler = Handler(model, _ => { agentCalls++; return Task.FromResult(new AgentRunResult()); });

        var chat = await handler.HandleAsync(new NovaAgentRequest { Goal = "hello nova" }, CancellationToken.None);
        Assert.Equal("chat", chat.Record.Path);
        Assert.True(chat.Record.Success);
        Assert.Equal("Hello! What can I do for you?", chat.Record.Message);
        Assert.Equal(0, agentCalls);

        model.Reply = "{\"kind\":\"clarify\",\"question\":\"Which file do you mean?\"}";
        var ask = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "actually open that one instead of the other thing" }, CancellationToken.None);
        Assert.Equal("NeedsClarification", ask.Record.Status);
        Assert.Contains("Which file", ask.Record.Message);
        Assert.Equal(0, agentCalls);
    }

    [Fact]
    public async Task FrontDoor_RewritesSelfCorrectedRequest_AndKeepsPlainCommandsOffTheModel()
    {
        var model = new FixedModel { Reply = "{\"kind\":\"command\",\"goal\":\"open wikipedia.org\"}" };
        string? seen = null;
        var handler = Handler(model, req =>
        {
            seen = req.Goal;
            return Task.FromResult(new AgentRunResult { Status = TerminationReason.Completed, Message = "ok" });
        });

        var reply = await handler.HandleAsync(
            new NovaAgentRequest { Goal = "open news.com, no wait actually I mean wikipedia.org" }, CancellationToken.None);

        Assert.Equal("open wikipedia.org", seen);
        Assert.Contains("Understood as: open wikipedia.org", (IEnumerable<string>)reply.Body["warnings"]!);
        Assert.Equal(1, model.Calls);

        // A short plain command never costs a normalizer call.
        await handler.HandleAsync(new NovaAgentRequest { Goal = "open wikipedia.org" }, CancellationToken.None);
        Assert.Equal(1, model.Calls);
    }

    [Theory]
    [InlineData("search for ocean waves", "https://media.example.org/", "ocean waves")]
    [InlineData("search for ocean waves on media.example.org", "https://media.example.org/", "ocean waves")]
    [InlineData("search for ocean waves on this site", "https://media.example.org/", "ocean waves")]
    [InlineData("search for notes on calculus", "https://media.example.org/", "notes on calculus")]
    [InlineData("look up jazz piano", "https://media.example.org/", "jazz piano")]
    [InlineData("find the first post", "https://media.example.org/", null)]
    public void ExtractSiteSearchQuery_KeepsTheUsersWords_AndOnlyStripsTheOpenSite(string goal, string url, string? expected) =>
        Assert.Equal(expected, NovaAgent.ExtractSiteSearchQuery(goal, url));

    [Fact]
    public async Task SiteSearch_IsGroundedAndVerified_WithoutAnyPlannerCall()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("Start Page"));

        var url = "https://media.example.org/";
        var title = "Media Home";
        h.Device.Intercept = (_, type, args) =>
        {
            switch (type)
            {
                case "web.status":
                    return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"tabs\":[]}" };
                case "web.inspect":
                    return new NovaCommandResult
                    {
                        Success = true,
                        Message = $"{{\"success\":true,\"url\":\"{url}\",\"title\":\"{title}\",\"mediaPlaying\":false,\"elements\":[" +
                                  "{\"id\":4,\"tag\":\"input\",\"type\":\"search\",\"text\":\"Search\",\"value\":\"\"}," +
                                  "{\"id\":5,\"tag\":\"a\",\"role\":\"link\",\"text\":\"Home\",\"href\":\"/\"}]}"
                    };
                case "web.type":
                    url = "https://media.example.org/results?q=ocean+waves";
                    title = "ocean waves - Media";
                    return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"applied\":true,\"submitted\":true}" };
                default:
                    return null;
            }
        };

        var plan = JsonSerializer.Serialize(new
        {
            application = "Brave Browser",
            goal = "open media.example.org and search for ocean waves",
            action = "search",
            steps = new object[]
            {
                new { goal = "open media.example.org", action = "open_website" },
                new { goal = "search for ocean waves", action = "search", inputs = new { query = "ocean waves" } }
            }
        });
        h.Ai.IntentResponses.Enqueue(plan);

        var result = await h.RunAsync("open media.example.org and search for ocean waves");

        Assert.True(result.Success, result.Message);
        Assert.Empty(h.Ai.Calls); // no planner turn at all
        var typed = Assert.Single(h.Device.Log, c => c.Type == "web.type");
        Assert.Equal("4", typed.Args["id"]);
        Assert.Equal("ocean waves", typed.Args["value"]);
        Assert.Equal("true", typed.Args["submit"]);
    }

    [Fact]
    public void SiteSearch_IsNotGrounded_WhenThePageHasSeveralSearchBoxes()
    {
        var obs = ObservationIndex.Create(new Nova.Core.Computer.AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<Nova.Core.Computer.AccessibilityElement>
            {
                new() { Role = "AXTextField", SubRole = "dom:4", Title = "Search videos", Enabled = true },
                new() { Role = "AXTextField", SubRole = "dom:6", Title = "Search comments", Enabled = true }
            }
        }, 1, 100);

        Assert.False(NovaAgent.TryBuildGroundedSiteSearch(obs, "ocean waves", out _));
    }
}
