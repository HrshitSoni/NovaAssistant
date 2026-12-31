using Nova.Server.AI;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Xunit;

namespace Nova.Tests;

public class CapabilityRouterTests
{
    private sealed class FakeModel : IChatModelProvider
    {
        private readonly string _response;

        public FakeModel(string response) => _response = response;

        public int Calls { get; private set; }

        public Task<string> GetResponseAsync(
            string systemPrompt,
            string message,
            string? imagePath = null,
            CancellationToken cancellationToken = default)
        {
            Calls += 1;
            return Task.FromResult(_response);
        }
    }

    private static RecipeDefinition CallRecipe() => new()
    {
        Id = "contacts.call",
        Title = "Call a contact",
        App = "FaceTime",
        Risk = RiskLevels.Irreversible,
        Params = { new RecipeParam { Name = "contact", Required = true } },
        Steps =
        {
            new RecipeStep { Id = "dial", Mechanism = "url", Args = { ["url"] = "tel:{{contact}}" } }
        }
    };

    private static RecipeDefinition OpenRecipe() => new()
    {
        Id = "app.open",
        Title = "Open an app",
        Steps =
        {
            new RecipeStep { Id = "open", Mechanism = "cli", Args = { ["file"] = "/usr/bin/open" } }
        }
    };

    [Fact]
    public async Task ValidReply_SelectsTheRecipeAndArguments()
    {
        var model = new FakeModel(
            "{\"recipe\":\"contacts.call\",\"arguments\":{\"contact\":\"Papa Ji\"},\"confidence\":0.9,\"reason\":\"call\"}");
        var router = new CapabilityRouter(model);

        var decision = await router.RouteAsync("call papa ji", new[] { CallRecipe() });

        Assert.True(decision.Matched);
        Assert.True(decision.Ready);
        Assert.Equal("contacts.call", decision.Recipe!.Id);
        Assert.Equal("Papa Ji", decision.Arguments["contact"]);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task UnknownRecipeId_IsRejected()
    {
        var router = new CapabilityRouter(
            new FakeModel("{\"recipe\":\"launch.missiles\",\"arguments\":{}}"));

        var decision = await router.RouteAsync("do the thing", new[] { CallRecipe() });

        Assert.False(decision.Matched);
        Assert.Contains("launch.missiles", decision.Reason);
    }

    [Fact]
    public async Task MissingRequiredArgument_IsReportedNotSilentlyFilled()
    {
        var router = new CapabilityRouter(
            new FakeModel("{\"recipe\":\"contacts.call\",\"arguments\":{}}"));

        var decision = await router.RouteAsync("call someone", new[] { CallRecipe() });

        Assert.True(decision.Matched);
        Assert.False(decision.Ready);
        Assert.Contains("contact", decision.Missing);
    }

    [Fact]
    public async Task MalformedReply_ReturnsAReason()
    {
        var router = new CapabilityRouter(new FakeModel("I think you want to call someone."));

        var decision = await router.RouteAsync("call papa", new[] { CallRecipe() });

        Assert.False(decision.Matched);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }

    [Fact]
    public async Task ExactTitleWithoutRequiredArguments_SkipsTheModel()
    {
        var model = new FakeModel("{\"recipe\":\"app.open\"}");
        var router = new CapabilityRouter(model);

        var decision = await router.RouteAsync("Open an app", new[] { OpenRecipe() });

        Assert.True(decision.Matched);
        Assert.Equal("app.open", decision.Recipe!.Id);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task EmptyCatalogue_DoesNotCallTheModel()
    {
        var model = new FakeModel("{\"recipe\":\"app.open\"}");
        var router = new CapabilityRouter(model);

        var decision = await router.RouteAsync("open safari", Array.Empty<RecipeDefinition>());

        Assert.False(decision.Matched);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task DraftsAreNeverOffered()
    {
        var draft = CallRecipe();
        draft.Draft = true;
        var model = new FakeModel("{\"recipe\":\"contacts.call\"}");
        var router = new CapabilityRouter(model);

        var decision = await router.RouteAsync("call papa", new[] { draft });

        Assert.False(decision.Matched);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task NumericArguments_AreConvertedToStrings()
    {
        var router = new CapabilityRouter(
            new FakeModel("{\"recipe\":\"contacts.call\",\"arguments\":{\"contact\":12345}}"));

        var decision = await router.RouteAsync("call 12345", new[] { CallRecipe() });

        Assert.Equal("12345", decision.Arguments["contact"]);
        Assert.True(decision.Ready);
    }
}
