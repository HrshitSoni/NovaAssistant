using System.Text.Json;
using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Nova.Tests.Support;
using Xunit;

namespace Nova.Tests;

public class WorkspaceBriefingAndSessionTests
{
    private sealed class CapturingModel : IChatModelProvider
    {
        public string? LastSystem { get; private set; }
        public string? LastMessage { get; private set; }
        public string Reply { get; set; } = "Current focus: Building NovaAssistant.\nApps & windows: Terminal, Brave Browser.\nNext step: Restart the server.";

        public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken ct = default)
        {
            LastSystem = systemPrompt;
            LastMessage = message;
            return Task.FromResult(Reply);
        }
    }

    private sealed class FakeRunStore : IRunStore
    {
        public List<RunRecord> Runs { get; } = new();
        public Task SaveAsync(RunRecord run, CancellationToken ct = default) { Runs.Add(run); return Task.CompletedTask; }
        public Task<IReadOnlyList<RunRecord>> ListAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RunRecord>>(Runs.Take(limit).ToList());
        public Task<RunRecord?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Runs.FirstOrDefault(r => r.Id == id));
    }

    private sealed class FakeMemoryStore : IMemoryStore
    {
        public List<MemoryEntry> Entries { get; } = new();
        public Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>(Entries.ToList());
        public Task SetAsync(string key, string value, string category = "fact", CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class DummyProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, "", "", false));
    }

    [Theory]
    [InlineData("give me a summary of what i am doing")]
    [InlineData("give me a summary of what i am doing not the asking for that i am seeking for my summary i want you to go through my pc and tell me what all things i am doing what websites and application i am using")]
    [InlineData("where were we")]
    [InlineData("what am i working on")]
    [InlineData("what apps and websites am i using")]
    [InlineData("what files am i editing")]
    [InlineData("list all my open tabs")]
    [InlineData("what is on my screen")]
    [InlineData("brief me")]
    public void FastRoutes_MatchesWorkspaceBriefingPhrases(string goal)
    {
        var recipes = new[]
        {
            new RecipeDefinition
            {
                Id = "workspace.summary",
                Params = new() { new() { Name = "question", Required = false, Grounded = false } }
            }
        };

        var decision = FastRoutes.TryMatch(goal, recipes);
        Assert.NotNull(decision);
        Assert.Equal("workspace.summary", decision!.Recipe!.Id);
        Assert.Equal(goal.Trim(), decision.Arguments["question"]);
    }

    [Theory]
    [InlineData("summarize the theory of relativity in two sentences")]
    [InlineData("summarize the plot of Hamlet")]
    [InlineData("what is the capital of Canada")]
    public void FastRoutes_DoesNotHijackGeneralKnowledgeQuestions(string goal)
    {
        var recipes = new[]
        {
            new RecipeDefinition { Id = "workspace.summary" }
        };
        Assert.Null(FastRoutes.TryMatch(goal, recipes));
    }

    [Fact]
    public async Task WorkspaceSummaryMechanism_GathersLiveContextRunsAndMemory_AndRunsViaRecipe()
    {
        var recipePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Nova.Server", "Knowledge", "Recipes", "workspace.summary.json"));
        Assert.True(File.Exists(recipePath), $"Missing {recipePath}");
        var recipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(recipePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var device = new FakeDevice();
        device.Intercept = (_, type, _) => type == "computer.workspace_context"
            ? new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"frontmostApp\":\"Terminal\",\"runningApps\":[\"Terminal\",\"Brave Browser\"],\"visibleWindows\":[{\"app\":\"Terminal\",\"title\":\"NovaAssistant\"}],\"browserConnected\":true,\"openBrowserTabs\":[{\"title\":\"GitHub\",\"url\":\"https://github.com\",\"active\":true}],\"activeProjects\":[{\"name\":\"NovaAssistant\",\"branch\":\"main\",\"uncommittedChanges\":12}]}"
            }
            : null;

        var runs = new FakeRunStore();
        runs.Runs.Add(new RunRecord { Id = "r1", Goal = "turn on bluetooth", Status = "Completed", Verified = true, Summary = "Done" });
        var memory = new FakeMemoryStore();
        memory.Entries.Add(new MemoryEntry { Key = "favorite color", Value = "blue" });

        var model = new CapturingModel();
        var mech = new WorkspaceSummaryMechanism(device, model, runs, memory);
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { mech }),
            new DefaultRecipeCheckEvaluator(new DummyProcessRunner(), device));

        var res = await runner.RunAsync(
            recipe,
            new Dictionary<string, string> { ["deviceId"] = "Mac", ["question"] = "what am i working on" },
            CancellationToken.None);

        Assert.True(res.Ok, res.Error);
        Assert.Contains("NovaAssistant", model.LastMessage ?? string.Empty);
        Assert.Contains("Brave Browser", model.LastMessage ?? string.Empty);
        Assert.Contains("GitHub", model.LastMessage ?? string.Empty);
        Assert.Contains("turn on bluetooth", model.LastMessage ?? string.Empty);
        Assert.Contains("favorite color", model.LastMessage ?? string.Empty);
        Assert.Contains("Current focus", res.Trace[0].Evidence);

        var outcome = CapabilityOutcome.Finished(new RouteDecision { Goal = "what am i working on", Recipe = recipe }, res);
        Assert.True(outcome.Verified);
        Assert.Contains("Current focus", outcome.Message);
    }

    [Fact]
    public void SessionResolver_NeedsClarification_AffirmativeReplyConfirmsAndResumes()
    {
        var session = new SessionState
        {
            SessionId = "s1",
            Pending = new PendingPrompt
            {
                Status = "NeedsClarification",
                OriginalGoal = "inspect open system activity"
            }
        };

        var req = new NovaAgentRequest { Goal = "YES", SessionId = "s1" };
        var res = SessionResolver.ApplyFollowUp(session, req);

        Assert.False(res.Cancelled);
        Assert.True(req.Confirm);
        Assert.Contains("inspect open system activity", req.Goal);
        Assert.Null(session.Pending);

        var session2 = new SessionState
        {
            SessionId = "s2",
            Pending = new PendingPrompt { Status = "NeedsClarification", OriginalGoal = "delete draft" }
        };
        var cancelReq = new NovaAgentRequest { Goal = "no", SessionId = "s2" };
        var cancelRes = SessionResolver.ApplyFollowUp(session2, cancelReq);
        Assert.True(cancelRes.Cancelled);
        Assert.Null(session2.Pending);
    }

    [Fact]
    public async Task WorkspaceSummaryMechanism_RequestsPageTextAndUsesDirectPrompt_WhenAskedForDetails()
    {
        var device = new FakeDevice();
        Dictionary<string, string>? seenArgs = null;
        device.Intercept = (_, type, args) =>
        {
            if (type != "computer.workspace_context") return null;
            seenArgs = new Dictionary<string, string>(args, StringComparer.OrdinalIgnoreCase);
            return new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"frontmostApp\":\"Code\",\"runningApps\":[\"Code\",\"Brave Browser\"],\"visibleWindows\":[{\"app\":\"Code\",\"title\":\"NovaAgent.cs\",\"onScreen\":true}],\"activePageExcerpt\":\"Article body text here\",\"activeProjects\":[{\"name\":\"NovaAssistant\",\"branch\":\"main\",\"changedFiles\":[\"M NovaAgent.cs\"],\"lastCommit\":\"Initial commit\"}]}"
            };
        };

        var model = new CapturingModel { Reply = "You are editing NovaAgent.cs and viewing an article." };
        var mech = new WorkspaceSummaryMechanism(device, model);

        // 1. Default summary -> concise 5-line prompt, includePageText not requested.
        var briefStep = new RecipeStep
        {
            Id = "summarize",
            Mechanism = "workspace",
            Args = new Dictionary<string, string> { ["question"] = "give me a summary of what i am doing" }
        };
        var briefRes = await mech.ExecuteAsync(briefStep, new RecipeBindings(new Dictionary<string, string> { ["deviceId"] = "Mac" }), CancellationToken.None);
        Assert.True(briefRes.Ok);
        Assert.DoesNotContain("includePageText", seenArgs!.Keys);
        Assert.Contains("Current focus:", model.LastSystem ?? string.Empty);

        // 2. Detailed question -> requests includePageText=true and uses direct Q&A prompt (no canned 5-line override).
        var detailStep = new RecipeStep
        {
            Id = "summarize",
            Mechanism = "workspace",
            Args = new Dictionary<string, string> { ["question"] = "give me more details about what files am i editing and what can you see" }
        };
        var detailRes = await mech.ExecuteAsync(detailStep, new RecipeBindings(new Dictionary<string, string> { ["deviceId"] = "Mac" }), CancellationToken.None);
        Assert.True(detailRes.Ok);
        Assert.Equal("true", seenArgs!.GetValueOrDefault("includePageText"));
        Assert.Contains("Do NOT compress everything into a generic 5-line summary", model.LastSystem ?? string.Empty);
        Assert.Contains("Article body text here", model.LastMessage ?? string.Empty);
        Assert.Contains("NovaAgent.cs", model.LastMessage ?? string.Empty);
    }
}
