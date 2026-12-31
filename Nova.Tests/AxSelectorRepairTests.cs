using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Nova.Tests.Support;
using Xunit;

namespace Nova.Tests;

public class AxSelectorRepairTests
{
    private static RecipeStep PressStep(string? role = "AXButton", string? field = "titleContains") => new()
    {
        Id = "press",
        Mechanism = "ax",
        Op = "press",
        Args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app"] = "Notes",
            ["role"] = role!,
            [field!] = "Format",
            ["maxDepth"] = "12"
        }
    };

    private static RecipeDefinition Recipe(RecipeStep step) => new()
    {
        Id = "ui.press",
        Risk = "reversible",
        Steps = new List<RecipeStep> { step }
    };

    private static RecipeRunResult Failed(RecipeStep step) => new()
    {
        Ok = false,
        Error = "No matching accessibility element was pressed.",
        Duration = TimeSpan.FromMilliseconds(120),
        Trace = new List<StepOutcome>
        {
            new() { StepId = step.Id, Mechanism = "ax", Ok = false, DurationMs = 120, Error = "no match" }
        },
        FailedStepId = step.Id,
        FailedStepIndex = 0
    };

    private static Task<IReadOnlyList<RepairCandidate>> Find(
        AxSelectorRepairService repair,
        RecipeStep step) =>
        repair.FindCandidatesAsync(
            Recipe(step),
            Failed(step),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["deviceId"] = "Mac" },
            "Mac");

    [Fact]
    public async Task PrefersTheEnabledMenuBarItemOverADisabledButton()
    {
        // This is the live Notes shape: a disabled AXButton whose description says
        // "Format", and an enabled AXMenuBarItem titled "Format".
        var device = new FakeDevice();
        device.Add(
            "Notes",
            Ui.E("AXButton", "", "Format", "", depth: 2, enabled: false, actions: "AXPress"),
            Ui.E("AXMenuBarItem", "Format", depth: 1, actions: new[] { "AXCancel", "AXPress", "AXPick" }));

        var repair = new AxSelectorRepairService(device);

        var candidates = await Find(repair, PressStep(field: "nameContains"));

        var first = Assert.IsType<RepairCandidate>(candidates.First());
        Assert.Equal("AXMenuBarItem", first.Step.Args["role"]);
        Assert.Equal("Format", first.Step.Args["titleContains"]);
        Assert.False(first.Step.Args.ContainsKey("nameContains"));
        Assert.Contains("AXMenuBarItem", first.Summary);
    }

    [Fact]
    public async Task ProposesTheFieldTheLabelActuallyLivesIn()
    {
        var device = new FakeDevice();
        device.Add("Notes", Ui.E("AXButton", "", "Format", "", depth: 2, actions: "AXPress"));

        var repair = new AxSelectorRepairService(device);

        var candidates = await Find(repair, PressStep());

        var first = Assert.Single(candidates);
        Assert.Equal("AXButton", first.Step.Args["role"]);
        Assert.Equal("Format", first.Step.Args["descriptionContains"]);
        Assert.False(first.Step.Args.ContainsKey("titleContains"));
    }

    [Fact]
    public async Task ProposesTheTitleWhenTheLabelIsInTheTitle()
    {
        var device = new FakeDevice();
        device.Add("Notes", Ui.E("AXButton", "Format", "", depth: 2, actions: "AXPress"));

        var repair = new AxSelectorRepairService(device);

        var candidates = await Find(repair, PressStep());

        var first = Assert.Single(candidates);
        Assert.Equal("Format", first.Step.Args["titleContains"]);
    }

    [Fact]
    public async Task ProposesBothMethodsWhenOneIsDisabled()
    {
        var device = new FakeDevice();
        device.Add(
            "Notes",
            Ui.E("AXButton", "", "Format", "", depth: 2, enabled: false, actions: "AXPress"),
            Ui.E("AXMenuBarItem", "Format", depth: 1, actions: "AXPress"));

        var repair = new AxSelectorRepairService(device);

        var candidates = await Find(repair, PressStep(field: "nameContains"));

        Assert.Equal(2, candidates.Count);
        Assert.True(candidates[0].Step.Args["role"] == "AXMenuBarItem");
        Assert.True(candidates[1].Step.Args["role"] == "AXButton");
    }

    [Fact]
    public async Task DoesNotRepairWhenTheFailureWasNotAnAxPress()
    {
        var device = new FakeDevice();
        var repair = new AxSelectorRepairService(device);

        var step = new RecipeStep
        {
            Id = "open",
            Mechanism = "url",
            Op = "open",
            Args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["url"] = "https://github.com"
            }
        };

        var candidates = await repair.FindCandidatesAsync(
            Recipe(step),
            Failed(step),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["deviceId"] = "Mac" },
            "Mac");

        Assert.Empty(candidates);
    }

    [Fact]
    public async Task DoesNotRepairWithoutALiveDevice()
    {
        var device = new FakeDevice();
        device.Add("Notes", Ui.E("AXButton", "Format", depth: 2, actions: "AXPress"));
        var repair = new AxSelectorRepairService(device);
        var step = PressStep();

        var candidates = await repair.FindCandidatesAsync(
            Recipe(step),
            Failed(step),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            deviceId: null);

        Assert.Empty(candidates);
    }
}
