using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class SubgoalRoutingTests
{
    private sealed class FakeSubgoalRecipes : ISubgoalCapabilityRunner
    {
        private readonly Func<string, CapabilityOutcome> _behavior;

        public FakeSubgoalRecipes(Func<string, CapabilityOutcome> behavior) => _behavior = behavior;

        public List<string> Goals { get; } = new();

        public Task<CapabilityOutcome> RunAsync(
            string goal, string deviceId, bool confirm, CancellationToken cancellationToken)
        {
            Goals.Add(goal);
            return Task.FromResult(_behavior(goal));
        }
    }

    [Fact]
    public void CompoundRequest_RoutesEachSubgoalThroughTheCapabilityLayer()
    {
        var h = new Harness("TestApp", "OtherApp");
        h.Device.Add("TestApp", Window("One"));
        h.Device.Add("OtherApp", Window("Two"), Button("Go"));
        h.Device.Foreground = "TestApp";
        h.Device.OnPress = (_, app, element) =>
        {
            if (element.Title == "Go") app.Elements.Add(Text("Finished"));
            return PressResult.Ok;
        };

        var recipes = new FakeSubgoalRecipes(goal =>
            goal.Contains("notification", StringComparison.OrdinalIgnoreCase)
                ? new CapabilityOutcome
                {
                    Matched = true,
                    Ok = true,
                    Status = "Completed",
                    Message = "Notification shown.",
                    RecipeId = "system.notification"
                }
                : new CapabilityOutcome { Matched = false, Status = "Failed", Message = "no capability matched" });
        h.SubgoalCapabilities = recipes;

        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("Send a notification, then press Go in OtherApp",
            ("Send a test notification", "TestApp", null),
            ("Press Go in OtherApp", "OtherApp", null)));
        h.Ai.Say(Reply.Press("Go"), Reply.Done("Finished"));

        var result = h.Run("Send a notification, then press Go in OtherApp");

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            new[] { "Send a test notification", "Press Go in OtherApp" },
            recipes.Goals.ToArray());
        Assert.Contains("system.notification", result.Subgoals[0].Evidence);
        Assert.Equal(1, h.Device.Presses);
    }

    [Fact]
    public void PageOpen_AddressBarTextAlone_IsNeverCompletion()
    {
        var h = new Harness("Google Chrome");
        h.Device.Add("Google Chrome", Window("Start Page"),
            E("AXTextField", "Address and search bar", value: "about:start"),
            Button("Go"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Google Chrome", "Open example.com", "open_website"));
        h.Ai.Say(
            Reply.Raw("{\"type\":\"computer.set_accessibility_value\",\"arguments\":{" +
                      "\"role\":\"AXTextField\",\"titleEquals\":\"Address and search bar\"," +
                      "\"value\":\"https://example.com\"},\"message\":\"type\"}"),
            Reply.Done("Address and search bar"));
        h.Ai.PlannerDefault = Reply.Done("Address and search bar");

        var result = h.Run("Open example.com");

        Assert.False(result.Success);
        Assert.DoesNotContain(result.Subgoals, sub => sub.Status == "Completed");
        Assert.Contains(h.Ai.Calls, call =>
            call.Feedback.Contains("not proof the page opened", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(h.Device.Of("computer.press_key"));
    }

    [Fact]
    public void PageOpen_RequiresARealTitleOrUrlChange()
    {
        var baseline = Index(Window("Start Page"),
            E("AXTextField", "Address and search bar", value: "about:start"));
        var typedOnly = Index(Window("Start Page"),
            E("AXTextField", "Address and search bar", value: "https://example.com"));
        var loaded = Index(Window("Example Domain"));
        var unrelated = Index(Window("System Settings"));

        Assert.True(NavigationEvidence.IsPageOpenGoal("Open example.com"));
        Assert.False(NavigationEvidence.IsPageOpenGoal("Open the settings page"));

        Assert.False(NavigationEvidence.TryProve(
            NavigationEvidence.Capture(baseline), NavigationEvidence.Capture(typedOnly),
            "Open example.com", out _));
        Assert.False(NavigationEvidence.TryProve(
            NavigationEvidence.Capture(baseline), NavigationEvidence.Capture(unrelated),
            "Open example.com", out _));
        Assert.True(NavigationEvidence.TryProve(
            NavigationEvidence.Capture(baseline), NavigationEvidence.Capture(loaded),
            "Open example.com", out var evidence));
        Assert.Contains("title changed", evidence);
    }

    private static ObservationIndex Index(params Nova.Core.Computer.AccessibilityElement[] elements) =>
        ObservationIndex.Create(
            new Nova.Core.Computer.AccessibilityObservation { Elements = elements.ToList() },
            generation: 1,
            requestedMax: 80);
}
