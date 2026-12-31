using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class PlanAndRoutingTests
{
    private sealed class FakeModel : IChatModelProvider
    {
        private readonly string _reply;
        public FakeModel(string reply) => _reply = reply;
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default) =>
            Task.FromResult(_reply);
    }

    private sealed class FakeSubgoalRecipes : ISubgoalCapabilityRunner
    {
        private readonly Func<string, CapabilityOutcome> _behavior;
        public FakeSubgoalRecipes(Func<string, CapabilityOutcome> behavior) => _behavior = behavior;
        public List<string> Goals { get; } = new();

        public Task<CapabilityOutcome> RunAsync(string goal, string deviceId, bool confirm, CancellationToken ct)
        {
            Goals.Add(goal);
            return Task.FromResult(_behavior(goal));
        }
    }

    [Theory]
    [InlineData("open bluetooth and connect to JBL essential flip 3 SE", new[] { "open bluetooth", "connect to JBL essential flip 3 SE" })]
    [InlineData("turn on bluetooth then set volume to 50", new[] { "turn on bluetooth", "set volume to 50" })]
    [InlineData("open Safari; copy hello to the clipboard", new[] { "open Safari", "copy hello to the clipboard" })]
    [InlineData("open \"A and B\" and press Go", new[] { "open \"A and B\"", "press Go" })]
    public void RequestSplitter_SplitsClearConjunctions(string goal, string[] expected)
    {
        Assert.Equal(expected, RequestSplitter.Split(goal).ToArray());
    }

    [Theory]
    [InlineData("send a notification saying hello and welcome")]
    [InlineData("copy peanut butter and jelly to the clipboard")]
    [InlineData("add a reminder to buy milk and eggs")]
    [InlineData("search the web for cats and dogs")]
    public void RequestSplitter_DoesNotSplitMessageOrQueryText(string goal)
    {
        Assert.Equal(new[] { goal }, RequestSplitter.Split(goal).ToArray());
    }

    [Fact]
    public async Task Router_RejectsInventedArguments_WithSlotProvenance()
    {
        var recipe = new RecipeDefinition
        {
            Id = "contacts.call",
            Title = "Call a contact",
            Risk = RiskLevels.Irreversible,
            Params = { new RecipeParam { Name = "contact", Required = true } },
            Steps = { new RecipeStep { Id = "dial", Mechanism = "url", Args = { ["url"] = "tel:{{contact}}" } } }
        };

        var router = new CapabilityRouter(
            new FakeModel("{\"recipe\":\"contacts.call\",\"arguments\":{\"contact\":\"Alice\"}}"));

        var decision = await router.RouteAsync("call someone", new[] { recipe });

        Assert.True(decision.Matched);
        Assert.False(decision.Ready);
        Assert.Contains("contact", decision.Missing);
        Assert.Contains("contact", decision.RejectedArguments);
        Assert.False(decision.Arguments.ContainsKey("contact"));
    }

    [Fact]
    public async Task Router_AllowsWordOrderVariantAndNormalizedUrl()
    {
        var bt = new RecipeDefinition
        {
            Id = "bluetooth.connect",
            Title = "Connect Bluetooth",
            Params = { new RecipeParam { Name = "device", Required = true } },
            Steps = { new RecipeStep { Id = "c", Mechanism = "device", Op = "computer.bluetooth" } }
        };
        var url = new RecipeDefinition
        {
            Id = "url.open",
            Title = "Open URL",
            Params = { new RecipeParam { Name = "url", Required = true } },
            Steps = { new RecipeStep { Id = "u", Mechanism = "url" } }
        };

        var btDecision = await new CapabilityRouter(
            new FakeModel("{\"recipe\":\"bluetooth.connect\",\"arguments\":{\"device\":\"JBL Flip Essential 3 SE\"}}"))
            .RouteAsync("connect to JBL essential flip 3 SE", new[] { bt });
        Assert.True(btDecision.Ready);

        var urlDecision = await new CapabilityRouter(
            new FakeModel("{\"recipe\":\"url.open\",\"arguments\":{\"url\":\"https://example.com\"}}"))
            .RouteAsync("open example.com", new[] { url });
        Assert.True(urlDecision.Ready);
    }

    [Fact]
    public void TaskPlanValidator_DropsVagueAndMeta_Deduplicates_AndRejectsInventedDestructive()
    {
        var steps = new List<NovaAgent.TaskStep>
        {
            new() { Goal = "do the task" },
            new() { Goal = "Open Notes", Application = "Notes" },
            new() { Goal = "open notes", Application = "Notes" },
            new() { Goal = "verify it worked" }
        };

        var result = TaskPlanValidator.Validate(steps, "open Notes");
        Assert.True(result.Valid);
        Assert.Single(result.Steps);
        Assert.Equal("Open Notes", result.Steps[0].Goal);

        var unsafeResult = TaskPlanValidator.Validate(
            new[] { new NovaAgent.TaskStep { Goal = "Delete all notes" } },
            "open Notes");
        Assert.False(unsafeResult.Valid);
        Assert.Contains("delete", unsafeResult.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SingleStepPlan_WithNormalizedGoal_StillRoutesThroughSubgoalCapabilities()
    {
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Main"));
        var recipes = new FakeSubgoalRecipes(_ => new CapabilityOutcome
        {
            Matched = true,
            Ok = true,
            Status = "Completed",
            Message = "Notification shown.",
            RecipeId = "system.notification"
        });
        h.SubgoalCapabilities = recipes;
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Send a notification saying hi", "notify"));

        var result = await h.Agent().RunWithResultAsync(
            new NovaAgentRequest { Goal = "ping me hi", DeviceId = "dev", RecipeRouted = true },
            CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { "Send a notification saying hi" }, recipes.Goals.ToArray());
        Assert.Empty(h.Ai.Calls);
    }

    [Fact]
    public async Task SubgoalWithUninstalledWebServiceName_FallsBackToInstalledBrowser()
    {
        var h = new Harness("Google Chrome");
        h.Device.Add("Google Chrome", Window("ExampleStream"), Button("Play"));
        h.Device.OnPress = (_, app, element) =>
        {
            if (element.Title == "Play") app.Elements.Add(Text("Now Playing"));
            return PressResult.Ok;
        };

        h.Ai.WebDestinationResponse = "{\"web\":true}";
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps(
            "play sample track on ExampleStream",
            ("Press Play on ExampleStream", "ExampleStream", null)));
        h.Ai.Say(Reply.Press("Play"), Reply.Done("Now Playing"));

        var result = await h.RunAsync("play sample track on ExampleStream");

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("Could not resolve", result.Message);
        Assert.Equal(1, h.Device.Presses);
    }

    [Fact]
    public async Task GroundedClickFallback_ClicksBoundedElementWithoutAxPress_AndStillBlocksUnbounded()
    {
        var h = new Harness("Google Chrome");
        var boundedLink = E("AXLink", "Play Sample Track", depth: 2);
        boundedLink.X = 120;
        boundedLink.Y = 240;
        boundedLink.Width = 220;
        boundedLink.Height = 36;
        h.Device.Add("Google Chrome", Window("Browser"), boundedLink);
        h.Device.OnPress = (_, app, element) =>
        {
            if (element.Title == "Play Sample Track") app.Elements.Add(Text("Playing"));
            return PressResult.Ok;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Google Chrome", "Play Sample Track", "play_item"));
        h.Ai.Say(Reply.Press("Play Sample Track"), Reply.Done("Playing"));

        var result = await h.RunAsync("Play Sample Track");

        Assert.True(result.Success, result.Message);
        Assert.Contains(h.Device.Log, c =>
            c.Type == "computer.find_and_press" &&
            c.Args.GetValueOrDefault("allowClickFallback") == "true");

        // Safety gate: an element with no AXPress and no bounds is still rejected.
        var unbounded = E("AXLink", "No Bounds Link", depth: 2);
        var query = new SelectorQuery { Role = "AXLink", TitleEquals = "No Bounds Link", RequiredAction = "AXPress", AllowGroundedClickFallback = true };
        Assert.False(AccessibilityMatcher.IsUsable(unbounded, query));
    }

    [Fact]
    public async Task RecursiveDepthEscalation_TriesSmallMediumLarge_AndPressesAtLargeDepth()
    {
        var h = new Harness("Google Chrome");
        h.Device.Add("Google Chrome",
            Window("Example"),
            E("AXWebArea", depth: 4),
            Button("Play Sample", depth: 26));
        h.Device.OnPress = (_, app, element) =>
        {
            if (element.Title == "Play Sample") app.Elements.Add(Text("Now Playing", depth: 26));
            return PressResult.Ok;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Google Chrome", "Play Sample", "play_item",
            new Dictionary<string, string> { ["item"] = "Play Sample" }));
        h.Ai.Say(Reply.Press("Play Sample"), Reply.Done("Now Playing"));

        var result = await h.RunAsync("Play Sample");

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { 12, 20, 32 }, h.Device.InspectDepths.Take(3).ToArray());
        Assert.Contains(h.Device.Log, c =>
            c.Type == "computer.find_and_press" &&
            c.Args.GetValueOrDefault("maxDepth") == "32");
    }

    [Fact]
    public async Task RecursiveDepthEscalation_StopsAfter3Tiers_WhenWebAreaRemainsEmpty()
    {
        var h = new Harness("Google Chrome");
        h.Device.Add("Google Chrome",
            Window("Example"),
            E("AXWebArea", depth: 4));

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Google Chrome", "Play Sample", "play_item"));

        var result = await h.RunAsync("Play Sample");

        Assert.False(result.Success);
        Assert.Equal(TerminationReason.ObservationUnavailable, result.Status);
        Assert.Equal(new[] { 12, 20, 32 }, h.Device.InspectDepths.ToArray());
        Assert.Contains("3 inspection depths", result.Message);
        Assert.Contains("no interactive elements", result.Message);
    }

    [Fact]
    public async Task InAppSearchSubgoal_IsNotHijackedByWebSearchRecipe()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser",
            Window("ExampleStream"),
            E("AXTextField", "Search", depth: 2, enabled: true),
            Button("Go", depth: 2));
        h.Device.OnPress = (_, app, element) =>
        {
            if (element.Title == "Go") app.Elements.Add(Text("sample song results"));
            return PressResult.Ok;
        };

        var recipes = new FakeSubgoalRecipes(goal => new CapabilityOutcome
        {
            Matched = true,
            Ok = true,
            Status = "Completed",
            RecipeId = "web.search",
            Message = "Should NOT have been called for in-app search"
        });
        h.SubgoalCapabilities = recipes;
        h.Ai.WebDestinationResponse = "{\"web\":true}";
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps(
            "search sample song on ExampleStream",
            ("Open Brave Browser", "Brave Browser", null),
            ("search for sample song", "ExampleStream", null)));
        h.Ai.Say(Reply.Press("Go"), Reply.Done("sample song results"));

        var result = await h.RunAsync("search sample song on ExampleStream");

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("search for sample song", recipes.Goals);
    }

    [Fact]
    public async Task WebDestination_UsesOsDefaultBrowser_NotHardcodedChrome()
    {
        var h = new Harness("Google Chrome", "Brave Browser");
        h.Options.DefaultBrowserBundleId = () => "com.test.bravebrowser";
        h.Device.Add("Brave Browser", Window("ExampleStream"), Button("Play"));
        h.Device.Add("Google Chrome", Window("Wrong Browser"));
        h.Device.OnPress = (_, app, element) =>
        {
            if (element.Title == "Play") app.Elements.Add(Text("Playing"));
            return PressResult.Ok;
        };

        h.Ai.WebDestinationResponse = "{\"web\":true}";
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ExampleStream", "Play on ExampleStream", "play_item"));
        h.Ai.Say(Reply.Press("Play"), Reply.Done("Playing"));

        var result = await h.RunAsync("Play on ExampleStream");

        Assert.True(result.Success, result.Message);
        Assert.Equal("Brave Browser", h.Device.Foreground);
    }

    [Fact]
    public async Task ClearBeforeType_ReplacesExistingTextInFocusedSearchField_UnlessAppending()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser",
            Window("Search Page"),
            E("AXSearchField", "Search", value: "old query", depth: 2, enabled: true, focused: true));

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "type new song in the search box", "type_text",
            new Dictionary<string, string> { ["query"] = "new song" }));
        h.Ai.Say(
            Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"new song\"},\"message\":\"type query\"}"),
            Reply.Done("Search"));

        // Make FakeDevice update the focused field value on replace
        h.Device.Intercept = (dev, type, args) =>
        {
            if (type == "computer.type" && args.GetValueOrDefault("replace") == "true")
            {
                var field = dev.Apps["Brave Browser"].Elements.First(e => e.Focused);
                field.Value = args["text"];
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "Text typed successfully." };
            }
            return null;
        };

        var result = await h.RunAsync("type new song in the search box");

        Assert.True(result.Success, result.Message);
        Assert.Contains(h.Device.Log, c =>
            c.Type == "computer.type" &&
            c.Args.GetValueOrDefault("replace") == "true" &&
            c.Args.GetValueOrDefault("text") == "new song");
        Assert.False(WebDomAdapter.ShouldReplaceField("append hello to the search box"));
    }

    [Fact]
    public async Task WebDomLayer_InspectsAndClicksOverCdp_WithoutFallingBackToAx()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("ExampleStream"));
        var clicked = false;

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.inspect")
            {
                var payload = clicked
                    ? "{\"success\":true,\"url\":\"https://example.com/watch?v=1\",\"title\":\"Sample Track - Playing\",\"mediaPlaying\":true,\"elements\":[{\"id\":1,\"tag\":\"video\",\"role\":\"\",\"type\":\"\",\"text\":\"Sample Track\",\"value\":\"\",\"href\":\"\",\"focused\":false,\"x\":10,\"y\":10,\"width\":640,\"height\":360}]}"
                    : "{\"success\":true,\"url\":\"https://example.com/results\",\"title\":\"Results\",\"mediaPlaying\":false,\"elements\":[{\"id\":7,\"tag\":\"a\",\"role\":\"link\",\"type\":\"\",\"text\":\"Sample Track Official\",\"value\":\"\",\"href\":\"/watch?v=1\",\"focused\":false,\"x\":20,\"y\":100,\"width\":300,\"height\":40}]}";
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = payload };
            }
            if (type == "web.click" && args.GetValueOrDefault("id") == "7")
            {
                clicked = true;
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Sample Track Official\"}" };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "play Sample Track Official", "play_item"));
        h.Ai.Say(Reply.Press("Sample Track Official"), Reply.Done("Sample Track - Playing"));

        var result = await h.RunAsync("play Sample Track Official");

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, h.Device.InspectCount); // Never needed AX inspection
        Assert.Contains(h.Device.Log, c => c.Type == "web.inspect");
        Assert.Contains(h.Device.Log, c => c.Type == "web.click" && c.Args.GetValueOrDefault("id") == "7");

        // edit_accessibility_value passes the URL in "text" (not "value"): must still map to web.navigate.
        var editAction = new NovaAgentAction
        {
            Type = "computer.edit_accessibility_value",
            Arguments = { ["text"] = System.Text.Json.JsonSerializer.SerializeToElement("https://example.com") }
        };
        var urlField = new Nova.Core.Computer.AccessibilityElement { Role = "AXTextField", SubRole = "dom:url", Title = "Address and search bar" };
        Assert.True(WebDomAdapter.TryBuildWebCommand(editAction, urlField, "open example.com", out var navCmd));
        Assert.Equal("web.navigate", navCmd.Type);
        Assert.Equal("https://example.com", navCmd.Arguments["url"]);
    }

    [Fact]
    public async Task WebExtensionBridge_RoutesWebCommandsToConnectedExtension()
    {
        var port = 5165;
        await using var bridge = new Nova.MacAgent.Computer.Web.WebExtensionBridge(port);
        bridge.Start();

        using var client = new System.Net.WebSockets.ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), CancellationToken.None);

        // Wait briefly for server accept loop to register the socket.
        for (var i = 0; i < 20 && !bridge.IsConnected; i++)
            await Task.Delay(25);
        Assert.True(bridge.IsConnected);

        // Background fake extension responding to one command.
        var responder = Task.Run(async () =>
        {
            var buf = new byte[4096];
            var res = await client.ReceiveAsync(buf, CancellationToken.None);
            var text = System.Text.Encoding.UTF8.GetString(buf, 0, res.Count);
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            var id = doc.RootElement.GetProperty("id").GetString();
            var reply = System.Text.Json.JsonSerializer.Serialize(new
            {
                id,
                success = true,
                payload = new { success = true, transport = "extension", url = "https://example.com", title = "Example" }
            });
            await client.SendAsync(System.Text.Encoding.UTF8.GetBytes(reply), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        });

        var controller = new Nova.MacAgent.Computer.Web.MacWebController(bridge: bridge);
        var (ok, payload) = await controller.ExecuteAsync("web.status", new Dictionary<string, string>());
        await responder;

        Assert.True(ok);
        Assert.Contains("\"transport\":\"extension\"", payload);
    }

    [Fact]
    public async Task SlotProvenance_RejectsBareWordAsUrl_AndAcceptsRealDomains()
    {
        var urlRecipe = new RecipeDefinition
        {
            Id = "url.open",
            Title = "Open a URL",
            Params = { new RecipeParam { Name = "url", Required = true } },
            Steps = { new RecipeStep { Id = "u", Mechanism = "url" } }
        };

        var bare = await new CapabilityRouter(
            new FakeModel("{\"recipe\":\"url.open\",\"arguments\":{\"url\":\"examplesite\"}}"))
            .RouteAsync("open examplesite", new[] { urlRecipe });

        Assert.False(bare.Ready);
        Assert.Contains("url", bare.Missing);
        Assert.Contains("url", bare.RejectedArguments);

        Assert.True(SlotProvenance.LooksLikeUrlOrDomain("example.com"));
        Assert.True(SlotProvenance.LooksLikeUrlOrDomain("https://example.com/path"));
        Assert.False(SlotProvenance.LooksLikeUrlOrDomain("examplesite"));
    }

    [Theory]
    [InlineData("open examplesite and open a question any question")]
    [InlineData("open examplesite and play sample song")]
    [InlineData("visit examplesite and search for sample topic")]
    public void RequestSplitter_DoesNotSplitDependentInPageContinuation(string goal)
    {
        Assert.Equal(new[] { goal }, RequestSplitter.Split(goal).ToArray());
    }

    private sealed class FakeWebSearch : Nova.Server.Execution.Web.IWebSearchService
    {
        public string? ResolvedUrl { get; set; }
        public Nova.Server.Execution.Web.WebSearchResponse Response { get; set; } =
            new(true, "fake", "q", new[] { new Nova.Server.Execution.Web.WebSearchResult("Example", "https://example.org/", "Example snippet") });

        public Task<Nova.Server.Execution.Web.WebSearchResponse> SearchAsync(string query, int maxResults = 5, CancellationToken ct = default) =>
            Task.FromResult(Response);

        public Task<string?> ResolveOfficialUrlAsync(string siteName, CancellationToken ct = default) =>
            Task.FromResult(ResolvedUrl);
    }

    [Fact]
    public async Task SearchMechanism_AndParsers_ReturnVerifiedHeadlessResults()
    {
        var html = """
            <a class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.org%2F">Example Org</a>
            <a class="result__snippet">Official Example Org homepage.</a>
            """;
        var parsed = Nova.Server.Execution.Web.WebSearchService.ParseDuckDuckGoHtml(html, 5);
        Assert.Single(parsed);
        Assert.Equal("https://example.org/", parsed[0].Url);
        Assert.Equal("Example Org", parsed[0].Title);
        Assert.Contains("Official Example Org", parsed[0].Snippet);

        var mech = new SearchMechanism(new FakeWebSearch());
        var res = await mech.ExecuteAsync(
            new RecipeStep { Id = "lookup", Mechanism = "search", Args = { ["query"] = "example" } },
            new RecipeBindings(),
            CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Contains("Example snippet", res.Evidence);
    }

    [Fact]
    public async Task BareWebsiteName_IsResolvedViaHeadlessSearch_NotGuessedAsDotCom()
    {
        var h = new Harness("Google Chrome");
        var browser = new FakeBrowser();
        browser.Attach(h.Device);
        h.WebSearch = new FakeWebSearch { ResolvedUrl = "https://examplesite.org/" };
        h.Ai.WebDestinationResponse = "{\"web\":true}";
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Google Chrome", "open examplesite in a new tab", "open_website"));

        var result = await h.RunAsync("open examplesite in a new tab");

        Assert.True(result.Success, result.Message);
        Assert.Contains(browser.Tabs, t => t.Url.Contains("examplesite.org", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MathMechanism_EvaluatesArithmeticDeterministically_AndRejectsInvalidExpressions()
    {
        var mech = new MathMechanism();
        var ok = await mech.ExecuteAsync(
            new RecipeStep { Id = "eval", Mechanism = "math", Args = { ["expression"] = "12*8-9+223" } },
            new RecipeBindings(),
            CancellationToken.None);
        Assert.True(ok.Ok);
        Assert.Equal("310", ok.Value);
        Assert.Equal("12*8-9+223 = 310", ok.Evidence);

        var parens = await mech.ExecuteAsync(
            new RecipeStep { Id = "eval", Mechanism = "math", Args = { ["expression"] = "(2+3)*4^2" } },
            new RecipeBindings(),
            CancellationToken.None);
        Assert.True(parens.Ok);
        Assert.Equal("80", parens.Value);

        var divZero = await mech.ExecuteAsync(
            new RecipeStep { Id = "eval", Mechanism = "math", Args = { ["expression"] = "10/0" } },
            new RecipeBindings(),
            CancellationToken.None);
        Assert.False(divZero.Ok);
    }
}
