using System.Text.Json;
using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Knowledge.Applications;
using Xunit;

namespace Nova.Tests;

public class ApplicationCapabilityStoreTests
{
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "nova-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class NoProcesses : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string file,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, false));
    }

    private sealed class RecordingGateway : IDeviceCommandGateway
    {
        public List<string> Commands { get; } = new();

        public void EnsureOnline(string deviceId)
        {
        }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string type,
            Dictionary<string, string> arguments,
            CancellationToken cancellationToken)
        {
            Commands.Add(type);
            return Task.FromResult(type == "computer.query_accessibility"
                ? new NovaCommandResult
                {
                    Success = true,
                    Message = "[{\"role\":\"AXStaticText\",\"value\":\"hello\"}]"
                }
                : new NovaCommandResult { Success = true, Message = "ok" });
        }
    }

    private sealed class ScriptedModel : IChatModelProvider
    {
        public int Calls { get; private set; }

        public Task<string> GetResponseAsync(
            string systemPrompt,
            string message,
            string? imagePath = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(
                "{\"recipe\":\"chatapp.send_message\",\"arguments\":{\"contact\":\"Papa Ji\",\"message\":\"hello\"}}");
        }
    }

    private static ApplicationKnowledge Knowledge()
    {
        return new ApplicationKnowledge
        {
            Application = "ChatApp",
            BundleId = "test.chat",
            Version = "1.0",
            Capabilities =
            {
                new CapabilityDefinition
                {
                    Id = "chatapp.send_message",
                    Application = "ChatApp",
                    Action = "send_message",
                    Description = "Send a message to a contact",
                    ExecutionMethod = "mac.accessibility",
                    Arguments =
                    {
                        ["contact"] = JsonSerializer.SerializeToElement("Papa Ji"),
                        ["message"] = JsonSerializer.SerializeToElement("hello")
                    },
                    AccessibilitySteps =
                    {
                        new AccessibilityCapabilityStep
                        {
                            CommandType = "computer.activate_app",
                            Arguments = { ["app"] = "ChatApp" }
                        },
                        new AccessibilityCapabilityStep
                        {
                            CommandType = "computer.find_and_press",
                            Arguments =
                            {
                                ["role"] = "AXButton",
                                ["titleContains"] = "Compose"
                            }
                        },
                        new AccessibilityCapabilityStep
                        {
                            CommandType = "computer.type",
                            Arguments = { ["text"] = "{{message}}" }
                        },
                        new AccessibilityCapabilityStep
                        {
                            CommandType = "computer.find_and_press",
                            Arguments =
                            {
                                ["role"] = "AXButton",
                                ["titleContains"] = "Send"
                            }
                        },
                        new AccessibilityCapabilityStep
                        {
                            CommandType = "computer.query_accessibility",
                            Arguments =
                            {
                                ["app"] = "ChatApp",
                                ["valueContains"] = "{{message}}"
                            },
                            RequireMatch = true
                        }
                    }
                }
            }
        };
    }

    [Fact]
    public async Task SaveApplication_WritesOneExecutableRecipeAndRoundTrips()
    {
        using var temp = new TempDirectory();
        var recipes = new FileRecipeStore(temp.Path);
        var store = new ApplicationCapabilityStore(recipes);

        await store.SaveApplicationAsync(Knowledge(), CancellationToken.None);

        var recipe = Assert.Single(await recipes.ListAsync());
        Assert.Equal("chatapp.send_message", recipe.Id);
        Assert.NotNull(recipe.Origin);
        Assert.Equal(RecipeOrigin.AppCapability, recipe.Origin!.Kind);
        Assert.Equal("send_message", recipe.Origin.Action);
        Assert.True(recipe.Draft); // learned, not hand-reviewed
        Assert.False(recipe.Unverifiable);
        Assert.Equal(RiskLevels.Irreversible, recipe.Risk);
        Assert.Contains(recipe.Params, parameter => parameter.Name == "message" && parameter.Required);
        Assert.Single(recipe.Post, check => check.Check == "ax_query_match");
        Assert.Equal(4, recipe.Steps.Count);
        Assert.Equal("find_press", recipe.Steps[1].Op);
        Assert.False(recipe.Steps[2].Idempotent); // typing twice would duplicate text
        Assert.False(recipe.Steps[3].Idempotent); // Send is non-idempotent

        var knowledge = await store.GetApplicationAsync("ChatApp");
        Assert.NotNull(knowledge);
        Assert.Equal("test.chat", knowledge!.BundleId);
        var capability = Assert.Single(knowledge.Capabilities);
        Assert.Equal("send_message", capability.Action);
        Assert.Equal("mac.accessibility", capability.ExecutionMethod);
        Assert.False(capability.RequiresVisualConfirmation); // preserved from the learned action
        // The compound path gates on recipe.risk, not this legacy flag.
        Assert.Equal(5, capability.AccessibilitySteps.Count);
        Assert.True(capability.AccessibilitySteps[^1].RequireMatch);
        Assert.Equal(
            "Papa Ji",
            capability.Arguments["contact"].GetString());

        var found = await store.FindCapabilityAsync("ChatApp", "send_message");
        Assert.NotNull(found);
    }

    [Fact]
    public async Task LearnedRecipe_IsStoredInTheCanonicalRecipeStoreAndRuns()
    {
        using var temp = new TempDirectory();
        var recipes = new FileRecipeStore(temp.Path);
        var store = new ApplicationCapabilityStore(recipes);
        await store.SaveApplicationAsync(Knowledge(), CancellationToken.None);

        var recipe = Assert.Single(await recipes.ListAsync());
        var gateway = new RecordingGateway();
        var runner = new RecipeRunner(
            new MechanismRegistry(new IMechanism[] { new AxMechanism(gateway) }),
            new DefaultRecipeCheckEvaluator(new NoProcesses(), gateway));

        var run = await runner.RunAsync(
            recipe,
            new Dictionary<string, string>
            {
                ["deviceId"] = "mac-1",
                ["contact"] = "Papa Ji",
                ["message"] = "hello"
            },
            CancellationToken.None);

        Assert.True(run.Ok);
        Assert.Equal(
            new[]
            {
                "computer.activate_app",
                "computer.find_and_press",
                "computer.type",
                "computer.find_and_press",
                "computer.query_accessibility"
            },
            gateway.Commands);
    }

    [Fact]
    public async Task LearnedCapability_IsInvisibleToCompoundRoutingUntilPromoted()
    {
        using var temp = new TempDirectory();
        var recipes = new FileRecipeStore(temp.Path);
        var store = new ApplicationCapabilityStore(recipes);
        await store.SaveApplicationAsync(Knowledge(), CancellationToken.None);

        var recipe = Assert.Single(await recipes.ListAsync());
        Assert.True(recipe.Draft);

        var model = new ScriptedModel();
        var router = new CapabilityRouter(model);

        var before = await router.RouteAsync("send hello to Papa Ji in ChatApp", new[] { recipe });
        Assert.False(before.Matched);
        Assert.Equal(0, model.Calls); // a draft is never even offered

        recipe.Draft = false;
        await recipes.SaveAsync(recipe);

        var after = await router.RouteAsync("send hello to Papa Ji in ChatApp", new[] { recipe });
        Assert.True(after.Matched);
        Assert.Equal("chatapp.send_message", after.Recipe!.Id);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task RelearningAnAction_DoesNotUndoPromotion()
    {
        using var temp = new TempDirectory();
        var recipes = new FileRecipeStore(temp.Path);
        var store = new ApplicationCapabilityStore(recipes);
        await store.SaveApplicationAsync(Knowledge(), CancellationToken.None);

        var recipe = Assert.Single(await recipes.ListAsync());
        recipe.Draft = false;
        await recipes.SaveAsync(recipe);

        await store.SaveApplicationAsync(Knowledge(), CancellationToken.None);

        var saved = Assert.Single(await recipes.ListAsync());
        Assert.False(saved.Draft);
    }

    [Fact]
    public async Task TypingRecipe_IsReversible_ButItsTypeStepIsNotIdempotent()
    {
        using var temp = new TempDirectory();
        var recipes = new FileRecipeStore(temp.Path);
        var store = new ApplicationCapabilityStore(recipes);

        await store.SaveApplicationAsync(
            new ApplicationKnowledge
            {
                Application = "Editor",
                BundleId = "test.editor",
                Capabilities =
                {
                    new CapabilityDefinition
                    {
                        Id = "editor.type_text",
                        Application = "Editor",
                        Action = "type_text",
                        Description = "Type into the document",
                        ExecutionMethod = "mac.accessibility",
                        Arguments = { ["text"] = JsonSerializer.SerializeToElement("hello") },
                        AccessibilitySteps =
                        {
                            new AccessibilityCapabilityStep
                            {
                                CommandType = "computer.type",
                                Arguments = { ["text"] = "{{text}}" }
                            },
                            new AccessibilityCapabilityStep
                            {
                                CommandType = "computer.query_accessibility",
                                Arguments =
                                {
                                    ["app"] = "Editor",
                                    ["valueContains"] = "{{text}}"
                                },
                                RequireMatch = true
                            }
                        }
                    }
                }
            },
            CancellationToken.None);

        var recipe = Assert.Single(await recipes.ListAsync());
        Assert.Equal(RiskLevels.Reversible, recipe.Risk);
        Assert.False(recipe.Steps[0].Idempotent); // a retry could duplicate the text
        Assert.False(recipe.Unverifiable);
    }

    [Fact]
    public async Task LegacyApplicationFiles_AreImportedOnceIntoTheRecipeStore()
    {
        using var temp = new TempDirectory();
        var legacy = System.IO.Path.Combine(temp.Path, "legacy");
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(
            System.IO.Path.Combine(legacy, "ChatApp.json"),
            JsonSerializer.Serialize(Knowledge(), new JsonSerializerOptions { WriteIndented = true }));

        var recipes = new FileRecipeStore(System.IO.Path.Combine(temp.Path, "recipes"));
        var store = new ApplicationCapabilityStore(recipes, legacy);

        var first = await store.MigrateLegacyAsync();
        var second = await store.MigrateLegacyAsync();

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        var imported = Assert.Single(await recipes.ListAsync());
        Assert.True(imported.Draft);
    }
}
