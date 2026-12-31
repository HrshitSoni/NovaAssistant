using Nova.Server.Execution.Recipes;
using Xunit;

namespace Nova.Tests;

public class RecipeStoreTests
{
    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), "nova-recipes-" + Guid.NewGuid().ToString("N"));

    private static RecipeDefinition Recipe(string id = "contacts.call") => new()
    {
        Id = id,
        Title = "Call a contact",
        App = "FaceTime",
        Risk = RiskLevels.Irreversible,
        Params = { new RecipeParam { Name = "contact", Required = true } },
        Steps =
        {
            new RecipeStep
            {
                Id = "dial",
                Mechanism = "url",
                Args = { ["url"] = "tel:{{contact}}" }
            }
        }
    };

    [Fact]
    public async Task SaveThenGet_RoundTrips()
    {
        var directory = TempDir();
        try
        {
            var store = new FileRecipeStore(directory);
            await store.SaveAsync(Recipe());

            var loaded = await store.GetAsync("contacts.call");

            Assert.NotNull(loaded);
            Assert.Equal("FaceTime", loaded!.App);
            Assert.True(loaded.Params[0].Required);
            Assert.Equal("tel:{{contact}}", loaded.Steps[0].Args["url"]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task List_ReturnsAllRecipesInIdOrder()
    {
        var directory = TempDir();
        try
        {
            var store = new FileRecipeStore(directory);
            await store.SaveAsync(Recipe("zebra.last"));
            await store.SaveAsync(Recipe("alpha.first"));

            var all = await store.ListAsync();

            Assert.Equal(new[] { "alpha.first", "zebra.last" }, all.Select(recipe => recipe.Id));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CorruptFile_IsSkippedNotFatal()
    {
        var directory = TempDir();
        try
        {
            var store = new FileRecipeStore(directory);
            await store.SaveAsync(Recipe());
            await File.WriteAllTextAsync(Path.Combine(directory, "broken.json"), "{ this is not json");

            var all = await store.ListAsync();

            Assert.Single(all);
            Assert.Equal("contacts.call", all[0].Id);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void RecipeIds_CannotEscapeTheDirectory()
    {
        var name = FileRecipeStore.FileName("../../etc/passwd");

        Assert.Equal(name, Path.GetFileName(name));
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain('\\', name);
    }

    // ------------------------------------------------------------------
    // learning: repeated traces become a draft
    // ------------------------------------------------------------------

    private static RecipeTrace Trace(string url, bool ok = true, string app = "FaceTime") => new()
    {
        RecipeId = "contacts.call",
        Ok = ok,
        Recipe = new RecipeDefinition
        {
            Id = "contacts.call",
            Title = "Call a contact",
            Steps =
            {
                new RecipeStep
                {
                    Id = "dial",
                    Mechanism = "url",
                    Args = { ["url"] = url, ["app"] = app }
                }
            }
        }
    };

    [Fact]
    public void DifferingValues_BecomeSlots_AndEqualValuesStayLiteral()
    {
        var promoted = RecipePromoter.Promote(new[] { Trace("tel:+911"), Trace("tel:+922") });

        Assert.NotNull(promoted);
        Assert.Equal("{{url}}", promoted!.Steps[0].Args["url"]);
        Assert.Equal("FaceTime", promoted.Steps[0].Args["app"]);
        Assert.Single(promoted.Params);
        Assert.Equal("url", promoted.Params[0].Name);
    }

    [Fact]
    public void PromotedRecipe_IsADraftWithNoStats()
    {
        var promoted = RecipePromoter.Promote(new[] { Trace("tel:+911"), Trace("tel:+922") });

        Assert.True(promoted!.Draft);
        Assert.Equal(0, promoted.Stats.Runs);
        Assert.Empty(promoted.Pre);
        Assert.Empty(promoted.Post);
        Assert.Equal("contacts.call.learned", promoted.Id);
    }

    [Fact]
    public void TooFewTraces_IsNotPromoted()
    {
        Assert.Null(RecipePromoter.Promote(new[] { Trace("tel:+911") }));
    }

    [Fact]
    public void FailedTrace_BlocksPromotion()
    {
        Assert.Null(RecipePromoter.Promote(new[] { Trace("tel:+911"), Trace("tel:+922", ok: false) }));
    }

    [Fact]
    public void DifferentStepShape_BlocksPromotion()
    {
        var other = Trace("tel:+922");
        other.Recipe.Steps.Add(new RecipeStep { Id = "extra", Mechanism = "cli", Args = { ["file"] = "/bin/true" } });

        Assert.Null(RecipePromoter.Promote(new[] { Trace("tel:+911"), other }));
    }

    [Fact]
    public async Task LearningService_SavesTheDraft()
    {
        var tracesDirectory = TempDir();
        var recipesDirectory = TempDir();
        try
        {
            var traces = new FileTraceStore(tracesDirectory);
            await traces.RecordAsync(Trace("tel:+911"));
            await traces.RecordAsync(Trace("tel:+922"));

            var recipes = new FileRecipeStore(recipesDirectory);
            var service = new RecipeLearningService(traces, recipes);

            var promoted = await service.TryPromoteAsync("contacts.call");

            Assert.NotNull(promoted);
            Assert.NotNull(await recipes.GetAsync("contacts.call.learned"));
        }
        finally
        {
            if (Directory.Exists(tracesDirectory)) Directory.Delete(tracesDirectory, true);
            if (Directory.Exists(recipesDirectory)) Directory.Delete(recipesDirectory, true);
        }
    }
}
