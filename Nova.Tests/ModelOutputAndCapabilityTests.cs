using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution;
using Nova.Server.Knowledge.Applications;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class ModelOutputAndCapabilityTests
{
    private static Harness Simple()
    {
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Pager"), Button("Next"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text("Page 2")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Go to the next page", "next_page"));
        return h;
    }

    [Fact]
    public void ProseInsteadOfJson_GetsACorrectiveTurn_NotACrash()
    {
        var h = Simple();
        h.Ai.SayRaw("I think we should click the Next button.");
        h.Ai.Say(Reply.Press("Next"), Reply.Done("Page 2"));

        var result = h.Run("Go to the next page");

        Assert.True(result.Success, result.Message);
        Assert.Contains("invalid", h.Ai.Calls[1].Feedback);
        Assert.Equal(1, h.Device.Presses);
    }

    [Fact]
    public void FencedJsonWithTrailingCommas_AndThinkBlocks_AreAccepted()
    {
        var h = Simple();
        h.Ai.SayRaw(
            "<think>maybe refresh</think>```json\n{\"type\":\"agent.refresh_accessibility\",\"arguments\":{},}\n```");
        h.Ai.Say(Reply.Press("Next"), Reply.Done("Page 2"));
        Assert.True(h.Run("Go to the next page").Success);
    }

    [Fact]
    public void RepeatedGarbage_StopsSafely_WithoutTouchingTheDevice()
    {
        var h = Simple();
        h.Ai.PlannerDefault = _ => "no json here";

        var result = h.Run("Go to the next page");

        Assert.Equal(TerminationReason.PlannerOutputInvalid, result.Status);
        Assert.Equal(0, h.Device.Presses);
        Assert.Equal(h.Options.MaxConsecutiveInvalidReplies + 1, h.Ai.Calls.Count);
    }

    [Fact]
    public void TruncatedJson_IsReportedAsInvalid()
    {
        var h = Simple();
        h.Ai.SayRaw("{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":1");
        h.Ai.Say(Reply.Press("Next"), Reply.Done("Page 2"));
        var result = h.Run("Go to the next page");
        Assert.True(result.Success, result.Message);
        Assert.Contains("cut off", h.Ai.Calls[1].Feedback);
    }

    [Fact]
    public void UnsupportedActions_AndCoordinateClicks_AreRefusedAsFeedback()
    {
        var h = Simple();
        h.Ai.SayRaw("{\"type\":\"computer.format_disk\",\"arguments\":{}}",
                    "{\"type\":\"computer.click\",\"arguments\":{\"x\":\"10\",\"y\":\"10\"}}");
        h.Ai.Say(Reply.Press("Next"), Reply.Done("Page 2"));

        var result = h.Run("Go to the next page");

        Assert.True(result.Success, result.Message);
        Assert.Empty(h.Device.Of("computer.click"));
        Assert.Contains("not a supported action", h.Ai.Calls[1].Feedback);
        Assert.Contains("no coordinates", h.Ai.Calls[2].Feedback);
    }

    [Fact]
    public void FabricatedElements_AreNeverSent()
    {
        var h = Simple();
        h.Ai.SayRaw("{\"type\":\"computer.find_and_press\",\"arguments\":{\"role\":\"AXButton\",\"titleEquals\":\"Teleport\"}}",
                    "{\"type\":\"computer.find_and_press\",\"arguments\":{\"ref\":99}}");
        h.Ai.Say(Reply.Press("Next"), Reply.Done("Page 2"));

        var result = h.Run("Go to the next page");

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, h.Device.Presses);                          // only the real button
        Assert.Equal(0, h.Device.PressesOf("Teleport"));
        Assert.Contains("not grounded", h.Ai.Calls[1].Feedback);
        Assert.Contains("does not exist", h.Ai.Calls[2].Feedback);
    }

    [Fact]
    public void UnusableTaskPlan_StopsBeforeAnyActionIsTaken()
    {
        var h = Simple();
        h.Ai.IntentResponses.Clear();
        h.Ai.IntentResponses.Enqueue("this is not json");

        var result = h.Run("Go to the next page");

        Assert.Equal(TerminationReason.PlanParseFailed, result.Status);
        Assert.Equal(2, h.Ai.IntentCalls);                         // one retry, then stop
        Assert.DoesNotContain(h.Device.Log, c => c.Type != "computer.get_foreground_app");
    }

    // ---- stale stored capabilities -------------------------------------------------

    private static Harness WithRecipe(Func<CapabilityDefinition, CapabilityExecutionResult> behavior, string stepTitle)
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Text("Chat with Alice Smith"), Button("Voice call"), Button("Open chat"));
        h.Device.OnPress = (_, app, el) => { if (el.Title == "Open chat") app.Elements.Add(Text("Chat opened")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Call Alice Smith", "call_contact", new() { ["recipient"] = "Alice Smith" }));
        h.Capabilities.Capability = new CapabilityDefinition
        {
            Id = "chat.call_contact", Application = "ChatApp", Action = "call_contact", ExecutionMethod = "mac.accessibility",
            AccessibilitySteps = new()
            {
                new AccessibilityCapabilityStep { CommandType = "computer.find_and_press", Arguments = { ["role"] = "AXButton", ["titleEquals"] = stepTitle } },
                new AccessibilityCapabilityStep { CommandType = "computer.query_accessibility", Arguments = { ["valueContains"] = "{{recipient}}" }, RequireMatch = true }
            }
        };
        h.Executor.Behavior = behavior;
        return h;
    }

    [Fact]
    public void StaleRecipe_ThatFailedAfterASideEffect_DoesNotLetTheLivePlannerRepeatIt()
    {
        var h = WithRecipe(_ => CapabilityExecutionResult.Fail("Accessibility step 2 failed", completedSteps: 1), "Voice call");
        h.Ai.Say(Reply.Press("Voice call"), Reply.Raw("{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"stuck\"}"));

        var result = h.Run("Call Alice Smith");

        Assert.Equal(1, h.Executor.Executions);
        Assert.Equal(0, h.Device.Presses);                         // the recipe's call press is in the ledger; never re-sent live
        Assert.Empty(h.Capabilities.Saved);                        // nothing is learned from a mixed recipe/live run
        Assert.Contains(result.Actions, a => a.Description.StartsWith("saved recipe") && a.Outcome == "Succeeded");
        Assert.Contains(result.Actions, a => a.Failure == "NonIdempotentRepeat");
        Assert.Contains("saved recipe failed", h.Ai.Calls[0].Feedback);
    }

    [Fact]
    public void RecipeThatThrows_IsContained_AndUncertainSideEffectsStayBlocked()
    {
        var h = WithRecipe(_ => throw new TimeoutException("device did not answer"), "Voice call");
        h.Ai.Say(Reply.Press("Voice call"), Reply.Raw("{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"stuck\"}"));

        var result = h.Run("Call Alice Smith");

        Assert.Equal(TerminationReason.NeedsClarification, result.Status); // reached the planner: no crash
        Assert.Equal(0, h.Device.Presses);                                  // a call that MAY have started is not re-sent
    }

    [Fact]
    public void StaleRecipe_WithABenignStep_FallsBackToLiveDiscovery_AndSucceeds()
    {
        var h = WithRecipe(_ => CapabilityExecutionResult.Fail("Accessibility step 1 failed: element gone", completedSteps: 0), "Open chat");
        h.Ai.Say(Reply.Press("Open chat"), Reply.Done("Chat opened"));

        var result = h.Run("Call Alice Smith");

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, h.Device.PressesOf("Open chat"));         // live discovery did the work
        Assert.Single(h.Capabilities.Saved);                       // a clean live run heals the stale recipe
    }
}
