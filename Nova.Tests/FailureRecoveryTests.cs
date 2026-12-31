using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class FailureRecoveryTests
{
    private static Harness ChatWithStaleRow()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row("Alice Smith"), Button("Open chat"));
        h.Device.OnPress = (_, app, el) =>
        {
            if (el.Title == "Alice Smith") return PressResult.NotFound; // looks pressable, but the device cannot press it
            if (el.Title == "Open chat") app.Elements.Add(E("AXStaticText", "Chat with Alice Smith", depth: 1));
            return PressResult.Ok;
        };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Alice Smith", "open_chat",
            new() { ["recipient"] = "Alice Smith" }));
        return h;
    }

    [Fact]
    public void AConfirmationClaimingNothingIsListed_IsCorrectedFromTheObservation()
    {
        // Live Phone run: the planner asked "Only a blocked button for 'Papa Ji' is listed. No
        // other selectable contact appears." while the contact pane offered usable buttons.
        var h = new Harness("Phone");
        h.Device.Add("Phone", Window("Phone"),
            Button("Papa Ji, Contact"),
            Button("Call"),
            Text("Papa Ji"));
        h.Device.OnPress = (_, app, el) =>
        {
            if (el.Title == "Call") app.Elements.Add(Text("Calling Papa Ji", 1));
            return PressResult.Ok;
        };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Phone", "call papa ji", "place_call", new() { ["contact"] = "papa ji" }));
        h.Ai.Say(
            Reply.Press("Papa Ji, Contact"),
            c => "{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"The only matching contact button (id 13) is flagged as blocked. Do you want to attempt using this blocked element or try another approach?\"}",
            Reply.Press("Call"),
            Reply.Done("Calling Papa Ji"));

        var result = h.Run("call papa ji");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, h.Device.Presses);
        Assert.Contains(h.Ai.Calls, c => c.Feedback.Contains("not accurate")); // the false premise was corrected
        Assert.Contains(h.Ai.Calls, c => c.Feedback.Contains("id "));          // with concrete listed elements
    }

    [Fact]
    public void FailedSelector_IsNeverResent_AndTheRunRecoversWithADifferentGroundedElement()
    {
        var h = ChatWithStaleRow();
        h.Ai.Say(Reply.Press("Alice Smith"), Reply.Press("Alice Smith"), Reply.Press("Open chat"), Reply.Done("Chat with"));

        var result = h.Run("Select the conversation with Alice Smith");

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, h.Device.PressesOf("Alice Smith"));            // the failing selector reached the device once
        Assert.Equal(2, h.Device.Presses);                              // + the alternative
        Assert.Contains(result.Actions, a => a.Outcome == "Blocked" && a.Failure == "RepeatedFailure");

        // The planner was given structured evidence: the failure, why, and the blocked element.
        var afterFailure = h.Ai.Calls[1];
        Assert.Contains("TargetNotFound", afterFailure.Message);
        Assert.True(afterFailure.HasFlag("Alice Smith", "blocked"));
        // ...and a fresh observation was taken after the failure (initial + post-failure + after block).
        Assert.True(h.Device.InspectCount >= 3);
    }

    [Fact]
    public void RepeatingTheSameFailure_ExhaustsTheRecoveryBudget_AndStopsSafely()
    {
        var h = ChatWithStaleRow();
        h.Ai.PlannerDefault = Reply.Press("Alice Smith");

        var result = h.Run("Select the conversation with Alice Smith");

        Assert.Equal(TerminationReason.RecoveryExhausted, result.Status);
        Assert.False(result.Success);
        Assert.Equal(1, h.Device.Presses);                              // never re-sent
        Assert.True(h.Ai.Calls.Count <= h.Options.MaxRecoveryPerSubgoal + 2);
        Assert.Contains("Recent problems", result.Message);
        Assert.Contains("RepeatedFailure", result.Message);
        Assert.Equal("Failed", result.Subgoals[0].Status);
    }

    [Fact]
    public void AlternatingBetweenTwoFailingSelectors_IsStillBounded()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Button("Alpha"), Button("Beta"));
        h.Device.OnPress = (_, _, _) => PressResult.NotFound;
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Press a button", "press"));
        var toggle = false;
        h.Ai.PlannerDefault = c => Reply.Press((toggle = !toggle) ? "Alpha" : "Beta")(c);

        var result = h.Run("Press a button");

        Assert.Equal(TerminationReason.RecoveryExhausted, result.Status);
        Assert.Equal(2, h.Device.Presses); // one attempt per distinct target, then only blocked proposals
    }

    [Fact]
    public void SameSelector_IsAllowedAgain_OnlyWhenTheRefreshedTreeResolvesItToSomethingNew()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Button("Open chat"));
        var attempts = 0;
        h.Device.OnPress = (_, app, el) =>
        {
            if (++attempts == 1) return PressResult.NotFound;                      // first press: stale
            app.Elements.Add(E("AXStaticText", "Chat opened", depth: 1));
            return PressResult.Ok;
        };
        // After the failure, the app finishes loading: the same button is now a different element (its value changed).
        h.Device.OnInspect = (_, app, n) => { if (n == 2) app.Elements[1].Value = "ready"; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Open the chat", "open_chat"));
        h.Ai.Say(Reply.Press("Open chat"), Reply.Press("Open chat"), Reply.Done("Chat opened"));

        var result = h.Run("Open the chat");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, h.Device.Presses);
    }

    [Fact]
    public void UnchangedSelector_AfterTheSameFailure_IsNotAllowed_EvenWithAFreshTree()
    {
        var h = ChatWithStaleRow();
        h.Ai.Say(Reply.Press("Alice Smith"), Reply.Press("Alice Smith"), Reply.Press("Alice Smith"), Reply.Raw("{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"stuck\"}"));
        var result = h.Run("Select the conversation with Alice Smith");
        Assert.Equal(1, h.Device.Presses);
        Assert.Equal(TerminationReason.NeedsClarification, result.Status);
    }

    [Fact]
    public void ActionsRejectedByTheOs_AreRecordedAsEffectUnknown_NotAsNotFound()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Button("Voice call"));
        h.Device.OnPress = (_, _, _) => PressResult.Rejected; // helper printed cannotComplete, then "No matching ..."
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Call", "call"));
        h.Ai.PlannerDefault = Reply.Press("Voice call");

        var result = h.Run("Call");

        // cannotComplete can mean the app acted anyway, so a rejected call press is never retried even if the tree changes.
        Assert.Equal(1, h.Device.Presses);
        Assert.Contains(result.Actions, a => a.Failure == "ActionRejected");
        Assert.False(result.Success);
    }

    [Fact]
    public void FocusLost_BlocksKeyboardInput_InsteadOfTypingIntoTheWrongApp()
    {
        var h = new Harness("NoteApp");
        h.Device.Add("NoteApp", Window("Note"), E("AXTextArea", "Body", focused: true));
        h.Device.Foreground = "OtherApp";
        h.Device.Intercept = (d, type, _) => type is "computer.activate_app" or "mac.open_app" ? new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "ok" } : null; // refuses to come forward
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("NoteApp", "Type hello into the note", "type_text", new() { ["text"] = "hello" }));
        h.Ai.PlannerDefault = Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"hello\"}}");

        var result = h.Run("Type hello into the note");

        Assert.Empty(h.Device.Of("computer.type"));
        Assert.Contains(result.Actions, a => a.Failure == "FocusLost");
        Assert.False(result.Success);
    }
}
