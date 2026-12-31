using System.Text.Json;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class PageReadAndUtilityFixTests
{
    private sealed class FakeModel : IChatModelProvider
    {
        private readonly string _reply;
        public FakeModel(string reply) => _reply = reply;
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default) =>
            Task.FromResult(_reply);
    }

    private sealed class RecordingSubgoalCapabilities : ISubgoalCapabilityRunner
    {
        public List<string> Goals { get; } = new();
        public Task<CapabilityOutcome> RunAsync(string goal, string deviceId, bool confirm, CancellationToken ct)
        {
            Goals.Add(goal);
            return Task.FromResult(CapabilityOutcome.NoMatch(new RouteDecision { Goal = goal }));
        }
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        private readonly Queue<ProcessResult> _results;
        public FakeProcessRunner(params ProcessResult[] results) => _results = new Queue<ProcessResult>(results);

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var next = _results.Count > 1 ? _results.Dequeue() : _results.Peek();
            return Task.FromResult(next);
        }
    }

    [Fact]
    public async Task PageContentSubgoal_UsesWebRead_AndDoesNotCallSubgoalCapability()
    {
        var h = new Harness("Brave Browser");
        var subCaps = new RecordingSubgoalCapabilities();
        h.SubgoalCapabilities = subCaps;
        h.Device.Add("Brave Browser", Window("Start Page"));

        var activeUrl = "https://example.org/";
        var activeTitle = "Example Feed";

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.status")
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"tabs\":[]}" };
            if (type == "web.navigate")
            {
                activeUrl = args["url"];
                activeTitle = "Example Feed";
                return new NovaCommandResult { Success = true, Message = $"{{\"success\":true,\"navigated\":\"{activeUrl}\",\"newTab\":true}}" };
            }
            if (type == "web.inspect")
                return new NovaCommandResult { Success = true, Message = $"{{\"success\":true,\"url\":\"{activeUrl}\",\"title\":\"{activeTitle}\",\"mediaPlaying\":false,\"elements\":[{{\"id\":1,\"tag\":\"a\",\"role\":\"link\",\"text\":\"First Story\",\"href\":\"/story/1\"}}]}}" };
            if (type == "web.read")
                return new NovaCommandResult { Success = true, Message = $"{{\"success\":true,\"title\":\"{activeTitle}\",\"url\":\"{activeUrl}\",\"text\":\"1. First Story\\n2. Second Story\\n3. Third Story\",\"truncated\":false}}" };
            return null;
        };

        var plan = JsonSerializer.Serialize(new
        {
            application = "Brave Browser",
            goal = "open example.org and list the top three stories",
            action = "read_page",
            steps = new object[]
            {
                new { goal = "open example.org", action = "open_website" },
                new { goal = "list the top three stories", action = "list_stories" }
            }
        });
        h.Ai.IntentResponses.Enqueue(plan);
        // The grounded page reader call after web.read:
        h.Ai.PageReaderResponses.Enqueue("{\"needsNavigation\":false,\"answer\":\"1. First Story\\n2. Second Story\\n3. Third Story\"}");

        var result = await h.RunAsync("open example.org and list the top three stories");

        Assert.True(result.Success, result.Message);
        Assert.Contains("First Story", result.Message);
        Assert.Contains(h.Device.Log, c => c.Type == "web.read");
        Assert.DoesNotContain(subCaps.Goals, g => g.Contains("list", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PageContentSubgoal_WhenNeedsNavigation_HandsOffToPlanner_ThenReadsNewPage()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("Encyclopedia Home"));

        var onArticle = false;
        h.Device.Intercept = (_, type, _) =>
        {
            if (type == "web.inspect")
            {
                var json = onArticle
                    ? "{\"success\":true,\"url\":\"https://example.org/wiki/Topic\",\"title\":\"Topic - Encyclopedia\",\"mediaPlaying\":false,\"elements\":[{\"id\":5,\"tag\":\"a\",\"role\":\"link\",\"text\":\"References\",\"href\":\"#refs\"}]}"
                    : "{\"success\":true,\"url\":\"https://example.org/\",\"title\":\"Encyclopedia Home\",\"mediaPlaying\":false,\"elements\":[{\"id\":2,\"tag\":\"a\",\"role\":\"link\",\"text\":\"Topic Article\",\"href\":\"/wiki/Topic\"}]}";
                return new NovaCommandResult { Success = true, Message = json };
            }
            if (type == "web.read")
            {
                var json = onArticle
                    ? "{\"success\":true,\"title\":\"Topic - Encyclopedia\",\"url\":\"https://example.org/wiki/Topic\",\"text\":\"Topic is a foundational concept studied in computer science.\",\"truncated\":false}"
                    : "{\"success\":true,\"title\":\"Encyclopedia Home\",\"url\":\"https://example.org/\",\"text\":\"Welcome to the homepage. Choose an article below.\",\"truncated\":false}";
                return new NovaCommandResult { Success = true, Message = json };
            }
            if (type == "web.click")
            {
                onArticle = true;
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Topic Article\"}" };
            }
            return null;
        };

        var plan = JsonSerializer.Serialize(new
        {
            application = "Brave Browser",
            goal = "open example.org and summarize the first paragraph of Topic Article",
            action = "summarize",
            steps = new object[]
            {
                new { goal = "open example.org", action = "open_website" },
                new { goal = "summarize the first paragraph of Topic Article", action = "summarize_article" }
            }
        });
        h.Ai.IntentResponses.Enqueue(plan);
        // 1st web.read on homepage says needsNavigation: true; 2nd web.read on article page succeeds.
        h.Ai.PageReaderResponses.Enqueue("{\"needsNavigation\":true,\"reason\":\"Currently on homepage, Topic Article is not loaded yet\"}");
        h.Ai.PageReaderResponses.Enqueue("{\"needsNavigation\":false,\"answer\":\"Topic is a foundational concept studied in computer science.\"}");
        // Planner clicks Topic Article link (ref 2 in observation: 0=AXWindow, 1=dom:url, 2=Topic Article)
        h.Ai.SayRaw("{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":2},\"reason\":\"open Topic Article\"}");

        var result = await h.RunAsync("open example.org and summarize the first paragraph of Topic Article");

        Assert.True(result.Success, result.Message);
        Assert.Contains("foundational concept", result.Message);
        Assert.Equal(2, h.Device.Log.Count(c => c.Type == "web.read"));
        Assert.Contains(h.Device.Log, c => c.Type == "web.click");
    }

    [Fact]
    public void WebDomAdapter_NonUrlInAddressBar_DoesNotEmitWebNavigate()
    {
        var addressBar = new AccessibilityElement
        {
            Role = "AXTextField",
            SubRole = "dom:url",
            Title = "Address and search bar"
        };

        var cityAction = new NovaAgentAction
        {
            Type = "computer.edit_accessibility_value",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["value"] = JsonSerializer.SerializeToElement("San Francisco")
            }
        };
        Assert.False(WebDomAdapter.TryBuildWebCommand(cityAction, addressBar, "enter San Francisco into location search", out _));

        var urlAction = new NovaAgentAction
        {
            Type = "computer.set_accessibility_value",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["value"] = JsonSerializer.SerializeToElement("example.com")
            }
        };
        Assert.True(WebDomAdapter.TryBuildWebCommand(urlAction, addressBar, "open example.com", out var navCmd));
        Assert.Equal("web.navigate", navCmd.Type);
        Assert.Equal("example.com", navCmd.Arguments["url"]);
    }

    [Fact]
    public async Task InspectApplication_TransientWebInspectFailure_DoesNotPermanentlyDisableWebDom()
    {
        var h = new Harness("Brave Browser");
        h.Options.StableWaitTimeout = TimeSpan.FromSeconds(1);
        h.Options.StablePollInterval = TimeSpan.Zero;
        h.Device.Add("Brave Browser", Window("OtherSite - Brave Browser"));

        var inspectCalls = 0;
        var currentUrl = "https://othersite.org/";
        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.status")
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"tabs\":[]}" };
            if (type == "web.navigate")
            {
                currentUrl = args["url"];
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"newTab\":true}" };
            }
            if (type == "web.inspect")
            {
                inspectCalls++;
                // 2nd call simulates transient error while new tab is still loading
                if (inspectCalls == 2)
                    return new NovaCommandResult { Success = false, Message = "tab is loading" };
                return new NovaCommandResult
                {
                    Success = true,
                    Message = $"{{\"success\":true,\"url\":\"{currentUrl}\",\"title\":\"Example Domain\",\"mediaPlaying\":false,\"elements\":[]}}"
                };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "open example.com", "open_website"));
        var res = await h.RunAsync("open example.com");

        Assert.True(res.Success, res.Message);
        Assert.True(inspectCalls >= 3, $"Expected web.inspect to be retried after transient failure, saw {inspectCalls} calls.");
    }

    [Fact]
    public async Task PageLoaded_UsesLiveWebStatus_ForExampleCom_AndRejectsErrorTitle()
    {
        var device = new FakeDevice();
        device.Add("Brave Browser", Window("New Tab"));
        device.Intercept = (_, type, _) => type == "web.status"
            ? new NovaCommandResult
            {
                Success = true,
                Message = "{\"success\":true,\"activeTab\":{\"id\":1,\"title\":\"Example Domain\",\"url\":\"https://example.com/\",\"status\":\"complete\"}}"
            }
            : null;

        var eval = new DefaultRecipeCheckEvaluator(new FakeProcessRunner(new ProcessResult(0, "", "", false)), device)
        {
            Delay = (_, _) => Task.CompletedTask
        };
        var bindings = new RecipeBindings(new Dictionary<string, string> { ["deviceId"] = "Mac" });
        var check = new RecipeCheck
        {
            Check = "page_loaded",
            Args = new Dictionary<string, string> { ["url"] = "https://example.com" }
        };

        var ok = await eval.EvaluateAsync(check, bindings, CancellationToken.None);
        Assert.True(ok.Ok, ok.Error);

        // Browser error page title must be rejected even if URL contains the host.
        var badSnap = DefaultRecipeCheckEvaluator.TryExtractActiveTabSnapshot(
            "{\"success\":true,\"activeTab\":{\"id\":1,\"title\":\"example.com - This site can't be reached\",\"url\":\"https://example.com/\",\"status\":\"complete\"}}",
            "https://example.com");
        Assert.Null(badSnap);
    }

    [Theory]
    [InlineData("15% of 240", 36)]
    [InlineData("square root of 144", 12)]
    [InlineData("sqrt(144)", 12)]
    [InlineData("2 to the power of 16", 65536)]
    [InlineData("847 times 39", 33033)]
    public void MathMechanism_EvaluatesPercentageSquareRootAndWordOperators(string expr, double expected)
    {
        Assert.True(MathMechanism.TryEvaluate(expr, out var actual, out var error), error);
        Assert.Equal(expected, actual, 6);
    }

    [Fact]
    public async Task ReasonMechanism_DetectsRefusal_AndFailsInsteadOfReportingCompleted()
    {
        var refusing = new ReasonMechanism(new FakeModel("I’m sorry, but I can’t help with that."));
        var step = new RecipeStep
        {
            Id = "solve",
            Mechanism = "reason",
            Args = new Dictionary<string, string> { ["problem"] = "summarize a classic play in two sentences" }
        };

        var failed = await refusing.ExecuteAsync(step, new RecipeBindings(), CancellationToken.None);
        Assert.False(failed.Ok);
        Assert.Contains("declined", failed.Error, StringComparison.OrdinalIgnoreCase);

        var helpful = new ReasonMechanism(new FakeModel("Two young lovers from rival families marry in secret. A tragic misunderstanding leads to both of their deaths, ending their families' feud."));
        var ok = await helpful.ExecuteAsync(step, new RecipeBindings(), CancellationToken.None);
        Assert.True(ok.Ok, ok.Error);
    }

    [Fact]
    public async Task ProcessNotRunning_SucceedsWhenPgrepReturnsNonZero_AndAppQuitRecipeLoads()
    {
        var exiting = new FakeProcessRunner(
            new ProcessResult(0, "1234", "", false),
            new ProcessResult(1, "", "", false));
        var eval = new DefaultRecipeCheckEvaluator(exiting) { Delay = (_, _) => Task.CompletedTask };
        var check = new RecipeCheck
        {
            Check = "process_not_running",
            Args = new Dictionary<string, string> { ["name"] = "Calculator" }
        };

        var ok = await eval.EvaluateAsync(check, new RecipeBindings(), CancellationToken.None);
        Assert.True(ok.Ok, ok.Error);

        var stuck = new FakeProcessRunner(new ProcessResult(0, "1234", "", false));
        var evalStuck = new DefaultRecipeCheckEvaluator(stuck) { Delay = (_, _) => Task.CompletedTask };
        var fail = await evalStuck.EvaluateAsync(check, new RecipeBindings(), CancellationToken.None);
        Assert.False(fail.Ok);

        // Verify app.quit.json deserializes cleanly from Knowledge/Recipes.
        var recipePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Nova.Server", "Knowledge", "Recipes", "app.quit.json"));
        Assert.True(File.Exists(recipePath), $"Missing {recipePath}");
        var recipe = JsonSerializer.Deserialize<RecipeDefinition>(
            await File.ReadAllTextAsync(recipePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(recipe);
        Assert.Equal("app.quit", recipe!.Id);
        Assert.Contains(recipe.Pre, c => c.Check == "app_installed");
        Assert.Contains(recipe.Post, c => c.Check == "process_not_running");
    }
}
