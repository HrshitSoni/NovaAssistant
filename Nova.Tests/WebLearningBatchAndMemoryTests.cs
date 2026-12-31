using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.Providers;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class WebLearningBatchAndMemoryTests
{
    private sealed class MemoryRecipeStore : IRecipeStore
    {
        public List<RecipeDefinition> Recipes { get; } = new();
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Recipes);
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Recipes.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default)
        {
            Recipes.RemoveAll(r => r.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase));
            Recipes.Add(recipe);
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Recipes.RemoveAll(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    private sealed class MemoryTraceStore : ITraceStore
    {
        public List<RecipeTrace> Traces { get; } = new();
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default)
        {
            Traces.Add(trace);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(
                string.IsNullOrWhiteSpace(recipeId)
                    ? Traces.ToList()
                    : Traces.Where(t => t.RecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private sealed class DummyProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, "", "", false));
    }

    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        public string? LastRequestBody { get; private set; }
        public Uri? LastRequestUri { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var reply = "{\"choices\":[{\"message\":{\"content\":\"{\\\"recipe\\\":null}\"},\"finish_reason\":\"stop\"}]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task WebRecipeLearner_BuildsParameterizedDraft_DropsDomIds_AndAutoPromotesAfter2Traces()
    {
        var ledger = new List<ActionRecord>
        {
            new()
            {
                Step = 1, SubgoalIndex = 0, Type = "web.navigate", DispatchedType = "web.navigate",
                DispatchedArguments = new Dictionary<string, string> { ["url"] = "https://media.example.org" },
                Risk = ActionRisk.Navigation, Outcome = ActionOutcome.Succeeded
            },
            new()
            {
                Step = 2, SubgoalIndex = 1, Type = "computer.set_accessibility_value", DispatchedType = "web.type",
                DispatchedArguments = new Dictionary<string, string> { ["id"] = "17", ["value"] = "ocean waves", ["replace"] = "true", ["submit"] = "true" },
                Risk = ActionRisk.Input, Outcome = ActionOutcome.Succeeded
            },
            new()
            {
                Step = 3, SubgoalIndex = 1, Type = "computer.find_and_press", DispatchedType = "web.click",
                DispatchedArguments = new Dictionary<string, string> { ["id"] = "42", ["text"] = "Ocean Waves Official" },
                Risk = ActionRisk.Interaction, Outcome = ActionOutcome.Succeeded
            }
        };

        var finalObs = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "Ocean Waves Official - Brave Browser", Value = "https://media.example.org/watch?v=1", Description = "media playing" },
                new() { Role = "AXTextField", SubRole = "dom:url", Value = "https://media.example.org/watch?v=1" }
            }
        };

        var inputs = new Dictionary<string, string> { ["query"] = "ocean waves" };
        var draft = WebRecipeLearner.TryBuildDraft("open media.example.org and play ocean waves", "play_media", ledger, inputs, finalObs);

        Assert.NotNull(draft);
        Assert.Equal("learned.web.media_example_org.play_media", draft!.Id);
        Assert.True(draft.Draft);
        Assert.Equal(RiskLevels.Reversible, draft.Risk);
        Assert.False(draft.Unverifiable);
        Assert.Equal(3, draft.Steps.Count);
        Assert.All(draft.Steps, s => Assert.False(s.Args.ContainsKey("id"), "Ephemeral DOM ids must never be persisted."));
        Assert.Equal("{{query}}", draft.Steps[1].Args["value"]);
        Assert.Equal("{{query}}", draft.Steps[2].Args["text"]);
        Assert.Contains(draft.Post, p => p.Check == "web_state_match" && p.Args["mediaPlaying"] == "true");

        // Trace #1 keeps draft=true; Trace #2 auto-promotes to draft=false.
        var store = new MemoryRecipeStore();
        var traces = new MemoryTraceStore();
        var afterFirst = await WebRecipeLearner.RecordAndMaybePromoteAsync(draft, store, traces);
        Assert.True(afterFirst.Draft);

        var draft2 = WebRecipeLearner.TryBuildDraft("open media.example.org and play jazz", "play_media", ledger, inputs, finalObs)!;
        var afterSecond = await WebRecipeLearner.RecordAndMaybePromoteAsync(draft2, store, traces);
        Assert.False(afterSecond.Draft);
    }

    [Fact]
    public void WebRecipeLearner_RejectsConsequentialClicks_AndUnparameterizedTyping()
    {
        var obs = new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXTextField", SubRole = "dom:url", Value = "https://shop.example.org/item" }
            }
        };

        var riskyLedger = new List<ActionRecord>
        {
            new() { DispatchedType = "web.navigate", DispatchedArguments = new() { ["url"] = "https://shop.example.org" }, Risk = ActionRisk.Navigation, Outcome = ActionOutcome.Succeeded },
            new() { DispatchedType = "web.click", DispatchedArguments = new() { ["text"] = "Buy Now" }, Risk = ActionRisk.Interaction, Outcome = ActionOutcome.Succeeded }
        };
        Assert.Null(WebRecipeLearner.TryBuildDraft("buy item", "buy", riskyLedger, new Dictionary<string, string>(), obs));

        var hardcodedLedger = new List<ActionRecord>
        {
            new() { DispatchedType = "web.navigate", DispatchedArguments = new() { ["url"] = "https://shop.example.org" }, Risk = ActionRisk.Navigation, Outcome = ActionOutcome.Succeeded },
            new() { DispatchedType = "web.type", DispatchedArguments = new() { ["value"] = "literal text not in inputs" }, Risk = ActionRisk.Input, Outcome = ActionOutcome.Succeeded }
        };
        Assert.Null(WebRecipeLearner.TryBuildDraft("search shop", "search", hardcodedLedger, new Dictionary<string, string>(), obs));
    }

    [Fact]
    public async Task WebStateMatch_VerifiesLiveDomState_AndRejectsErrorPage()
    {
        var device = new FakeDevice();
        var playing = true;
        var title = "Ocean Waves - Example";
        device.Intercept = (_, type, _) => type == "web.inspect"
            ? new NovaCommandResult
            {
                Success = true,
                Message = $"{{\"success\":true,\"url\":\"https://media.example.org/watch?v=1\",\"title\":\"{title}\",\"mediaPlaying\":{(playing ? "true" : "false")},\"elements\":[]}}"
            }
            : null;

        var eval = new DefaultRecipeCheckEvaluator(new DummyProcessRunner(), device) { Delay = (_, _) => Task.CompletedTask };
        var bindings = new RecipeBindings(new Dictionary<string, string> { ["deviceId"] = "Mac" });
        var check = new RecipeCheck
        {
            Check = "web_state_match",
            Args = new Dictionary<string, string> { ["urlContains"] = "media.example.org", ["titleContains"] = "Ocean Waves", ["mediaPlaying"] = "true" }
        };

        Assert.True((await eval.EvaluateAsync(check, bindings, CancellationToken.None)).Ok);

        playing = false;
        Assert.False((await eval.EvaluateAsync(check, bindings, CancellationToken.None)).Ok);

        playing = true;
        title = "media.example.org - This site can't be reached";
        var err = await eval.EvaluateAsync(check, bindings, CancellationToken.None);
        Assert.False(err.Ok);
        Assert.Contains("error page", err.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BatchPlanning_ExecutesSafeStepsInOneModelCall_AndStopsCleanlyIfTargetVanishes()
    {
        // Case 1: 2-step batch (press field -> type) succeeds in 1 planner call.
        var h1 = new Harness("Notes");
        var bodyField = new AccessibilityElement
        {
            Role = "AXTextField", Title = "Body", Enabled = true, Actions = new() { "AXPress" }
        };
        h1.Device.Add("Notes", Window("Notes"), bodyField);
        h1.Device.OnPress = (_, app, el) =>
        {
            if (el.Title == "Body") bodyField.Focused = true;
            return PressResult.Ok;
        };

        h1.Ai.IntentResponses.Enqueue(IntentJson.Single(
            "Notes", "write hello in Body", "write",
            new Dictionary<string, string> { ["text"] = "hello" }));
        // Batch: press Body (ref 1) then type "hello" — 1 planner call for 2 actions!
        h1.Ai.Say(
            c => $"{{\"actions\":[{{\"type\":\"computer.find_and_press\",\"arguments\":{{\"ref\":{c.IdOf("Body")}}}}},{{\"type\":\"computer.type\",\"arguments\":{{\"text\":\"hello\"}}}}]}}",
            Reply.Done("hello"));

        var res1 = await h1.RunAsync("write hello in Body");
        Assert.True(res1.Success, res1.Message);
        Assert.Equal(2, h1.Ai.Calls.Count); // 1 batch turn + 1 done turn (saved a full model call!)
        Assert.Equal(0, res1.Recoveries);

        // Case 2: Step 2 targets a button that vanishes after Step 1 -> batch aborts cleanly with 0 recovery penalty!
        var h2 = new Harness("Notes");
        h2.Device.Add("Notes", Window("Notes"), Button("Open"), Button("OldButton"));
        h2.Device.OnPress = (_, app, el) =>
        {
            if (el.Title == "Open")
                app.Elements = new List<AccessibilityElement> { Window("Notes"), Button("ConfirmReady") };
            else if (el.Title == "ConfirmReady")
                app.Elements.Add(Text("Finished"));
            return PressResult.Ok;
        };

        h2.Ai.IntentResponses.Enqueue(IntentJson.Single("Notes", "open and finish", "open_and_finish"));
        h2.Ai.Say(
            c => $"{{\"actions\":[{{\"type\":\"computer.find_and_press\",\"arguments\":{{\"ref\":{c.IdOf("Open")}}}}},{{\"type\":\"computer.find_and_press\",\"arguments\":{{\"ref\":{c.IdOf("OldButton")}}}}}]}}",
            Reply.Press("ConfirmReady"),
            Reply.Done("Finished"));

        var res2 = await h2.RunAsync("open and finish");
        Assert.True(res2.Success, res2.Message);
        Assert.Equal(0, res2.Recoveries);
    }

    [Fact]
    public async Task UiMemoryStore_BoostsAndFlagsPreviouslySuccessfulControls()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nova-uimem-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileUiMemoryStore(tempDir);
            await store.RecordSuccessAsync("host:example.org", "AXSearchField", "Find items", "");

            var hints = await store.GetHintsAsync("host:example.org");
            Assert.Single(hints);

            var elements = new List<AccessibilityElement> { Window("Example") };
            for (var i = 0; i < 30; i++)
                elements.Add(Button($"Item {i}"));
            elements.Add(new AccessibilityElement { Role = "AXSearchField", Title = "Find items", Enabled = true, Actions = new() { "AXPress" } });

            var index = ObservationIndex.Create(new AccessibilityObservation { Application = "Brave Browser", Elements = elements }, 1, 100);
            var view = ObservationProjector.Project(new ProjectionRequest
            {
                Observation = index,
                RelevanceTexts = new[] { "look around" },
                PreferredHints = hints,
                CharBudget = 8000,
                MaxElements = 10
            });

            var searchEntry = view.Elements.FirstOrDefault(e => (e.GetValueOrDefault("title") as string) == "Find items");
            Assert.NotNull(searchEntry);
            var flags = Assert.IsType<List<string>>(searchEntry!["flags"]);
            Assert.Contains("hint", flags);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("turn on bluetooth", "bluetooth.on", null, null)]
    [InlineData("turn off bluetooth", "bluetooth.off", null, null)]
    [InlineData("take a screenshot", "screenshot", null, null)]
    [InlineData("copy hello world to the clipboard", "clipboard.copy", "text", "hello world")]
    [InlineData("calculate 15% of 240", "math.calculate", "expression", "15% of 240")]
    [InlineData("what is the square root of 144", "math.calculate", "expression", "square root of 144")]
    [InlineData("what is 847 times 39", "math.calculate", "expression", "847 times 39")]
    public void FastRoutes_ExpandedPatterns_MatchWithoutModelCall(string goal, string expectedRecipe, string? argKey, string? expectedValue)
    {
        var recipes = new[]
        {
            new RecipeDefinition { Id = "bluetooth.on" },
            new RecipeDefinition { Id = "bluetooth.off" },
            new RecipeDefinition { Id = "screenshot" },
            new RecipeDefinition { Id = "clipboard.copy", Params = new() { new() { Name = "text", Required = true } } },
            new RecipeDefinition { Id = "math.calculate", Params = new() { new() { Name = "expression", Required = true } } }
        };

        var decision = FastRoutes.TryMatch(goal, recipes);
        Assert.NotNull(decision);
        Assert.Equal(expectedRecipe, decision!.Recipe!.Id);
        if (argKey is not null)
            Assert.Equal(expectedValue, decision.Arguments[argKey]);
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_UsesFastModelOverrideOnlyWhenExplicitlySet()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:BaseUrl"] = "https://api.groq.com/openai/v1",
                ["Model:Model"] = "openai/gpt-oss-120b",
                ["Model:ApiKey"] = "test-key"
            })
            .Build();

        var handler1 = new CapturingHttpHandler();
        var defaultProvider = new OpenAiCompatibleProvider(new HttpClient(handler1), config);
        await defaultProvider.GetResponseAsync("sys", "msg");
        Assert.Contains("\"model\":\"openai/gpt-oss-120b\"", handler1.LastRequestBody);
        Assert.Equal("api.groq.com", handler1.LastRequestUri?.Host);

        var handler2 = new CapturingHttpHandler();
        var fastProvider = new OpenAiCompatibleProvider(new HttpClient(handler2), config, modelOverride: "llama-3.1-8b-instant");
        await fastProvider.GetResponseAsync("sys", "msg");
        Assert.Contains("\"model\":\"llama-3.1-8b-instant\"", handler2.LastRequestBody);
        Assert.Equal("api.groq.com", handler2.LastRequestUri?.Host);

        // Verify ASP.NET Core AddHttpClient typed-client DI resolves OpenAiCompatibleProvider unambiguously.
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHttpClient<Nova.Server.AI.IChatModelProvider, OpenAiCompatibleProvider>();
        using var sp = services.BuildServiceProvider();
        var resolved = sp.GetRequiredService<Nova.Server.AI.IChatModelProvider>();
        Assert.IsType<OpenAiCompatibleProvider>(resolved);
    }
}
