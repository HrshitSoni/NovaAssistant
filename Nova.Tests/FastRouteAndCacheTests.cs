using Nova.Server.AI;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Xunit;

namespace Nova.Tests;

public class FastRouteAndCacheTests
{
    private sealed class CountingModel : IChatModelProvider
    {
        public int Calls { get; private set; }
        public string Reply { get; set; } = "{\"recipe\":\"url.open\",\"arguments\":{\"url\":\"github.com\"}}";
        public Task<string> GetResponseAsync(string s, string m, string? img = null, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Reply);
        }
    }

    private static RecipeDefinition Recipe(string id, params (string Name, bool Required)[] ps) => new()
    {
        Id = id,
        Title = id,
        Params = ps.Select(p => new RecipeParam { Name = p.Name, Required = p.Required }).ToList()
    };

    private static readonly RecipeDefinition[] All =
    {
        Recipe("math.calculate", ("expression", true)),
        Recipe("web.back"),
        Recipe("url.open", ("url", true)),
        Recipe("system.volume", ("level", false))
    };

    [Theory]
    [InlineData("calculate 12*8-9+223", "math.calculate", "expression", "12*8-9+223")]
    [InlineData("what is 847 * 39", "math.calculate", "expression", "847 * 39")]
    [InlineData("go back", "web.back", null, null)]
    [InlineData("go back to the previous page", "web.back", null, null)]
    [InlineData("open example.org", "url.open", "url", "example.org")]
    [InlineData("visit https://news.example.com/a?b=1", "url.open", "url", "https://news.example.com/a?b=1")]
    [InlineData("set the volume to 35 percent", "system.volume", "level", "35")]
    public void FastRoute_MatchesSelfDescribingRequests(string goal, string recipe, string? arg, string? value)
    {
        var decision = FastRoutes.TryMatch(goal, All);
        Assert.NotNull(decision);
        Assert.Equal(recipe, decision!.Recipe!.Id);
        Assert.True(decision.Ready);
        if (arg is not null) Assert.Equal(value, decision.Arguments[arg]);
    }

    [Theory]
    [InlineData("open example.org and search for cats")]   // compound: needs the planner
    [InlineData("go back to the youtube tab")]             // names a target: not plain history back
    [InlineData("open Calculator")]                        // no domain
    [InlineData("calculate 5")]                            // no operator
    [InlineData("solve 2x + 7 = 19")]                      // not literal arithmetic
    [InlineData("set the volume to 400")]                  // out of range
    [InlineData("what is 2 plus")]                         // not evaluable
    public void FastRoute_LeavesEverythingElseToTheModel(string goal)
    {
        Assert.Null(FastRoutes.TryMatch(goal, All));
    }

    [Fact]
    public void FastRoute_NeverFiresWhenTheRecipeIsMissing()
    {
        Assert.Null(FastRoutes.TryMatch("go back", new[] { Recipe("url.open", ("url", true)) }));
    }

    [Fact]
    public async Task Router_FastRouteCostsZeroModelCalls()
    {
        var model = new CountingModel();
        var router = new CapabilityRouter(model);

        var decision = await router.RouteAsync("calculate 12*8-9+223", All);

        Assert.Equal("math.calculate", decision.Recipe!.Id);
        Assert.Equal(0, model.Calls);
        Assert.Equal(1, router.ModelCallsSaved);
    }

    [Fact]
    public async Task Router_CachesModelDecisions_ButNotAcrossDifferentRecipeSets()
    {
        var model = new CountingModel();
        var router = new CapabilityRouter(model);
        const string goal = "please take me to github";

        var first = await router.RouteAsync(goal, All);
        var second = await router.RouteAsync(goal, All);

        Assert.Equal(1, model.Calls);
        Assert.Equal(first.Recipe!.Id, second.Recipe!.Id);
        Assert.Equal(1, router.ModelCallsSaved);

        // A different catalogue (for example a newly promoted recipe) must not reuse the old answer.
        await router.RouteAsync(goal, All.Append(Recipe("notes.create", ("body", true))).ToList());
        Assert.Equal(2, model.Calls);
    }

    [Fact]
    public async Task Router_DoesNotCacheUnparseableReplies()
    {
        var model = new CountingModel { Reply = "not json at all" };
        var router = new CapabilityRouter(model);

        await router.RouteAsync("do something odd", All);
        await router.RouteAsync("do something odd", All);

        Assert.Equal(2, model.Calls);
    }
}
