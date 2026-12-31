using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class DuplicateAndSafetyTests
{
    [Fact]
    public void ACommitPress_IsNotSent_WhenTheNamedEntityIsNotOnScreen()
    {
        // Live Phone run: the pane still showed another person, and "Call" was pressed anyway.
        var h = new Harness("Phone");
        h.Device.Add("Phone", Window("Phone"), Button("Call"), Text("Jaydeep Soni"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Phone", "call papa ji", "place_call",
            new() { ["contact"] = "papa ji" }));
        h.Ai.Say(Reply.Press("Call"), _ => Reply.Refresh);

        h.Run("call papa ji", maxSteps: 2);

        Assert.Equal(0, h.Device.Presses);
        Assert.Contains(h.Ai.Calls, c => c.Feedback.Contains("nothing on screen names"));
    }

    [Fact]
    public void ACommitPress_IsSent_WhenTheNamedEntityIsOnScreen()
    {
        var h = new Harness("Phone");
        h.Device.Add("Phone", Window("Phone"), Button("Papa Ji, Contact"), Button("Call"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Phone", "call papa ji", "place_call",
            new() { ["contact"] = "papa ji" }));
        h.Ai.Say(Reply.Press("Call"), _ => Reply.Refresh);

        h.Run("call papa ji", maxSteps: 2);

        Assert.Equal(1, h.Device.Presses);
    }

    [Fact]
    public void SuccessfulAction_ProposedAgain_IsNotResent_AndFreshStateIsObserved()
    {
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Pager"), Button("Next"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text("Page 2")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Go to the next page", "next_page"));
        h.Ai.Say(
            Reply.Press("Next"),
            // same target, different JSON shape (alias, casing, extra args) - must still be recognised
            Reply.Raw("{\"type\":\"computer.press_accessibility\",\"arguments\":{\"role\":\"axbutton\",\"titleContains\":\"next\",\"maxDepth\":3}}"),
            Reply.Done("Page 2"));

        var before = 0;
        var result = h.Run("Go to the next page");

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, h.Device.Presses);
        Assert.Contains(result.Actions, a => a.Outcome == "Blocked" && a.Failure == "RepeatedSuccess");
        // The block was followed by an observation, and the planner saw the new page content flagged as new.
        Assert.True(h.Ai.Calls[2].HasFlag("Page 2", "new") || h.Ai.Calls[2].Shows("Page 2"));
        Assert.True(h.Device.InspectCount > before + 2);
        Assert.Contains("already succeeded", h.Ai.Calls[2].Feedback);
    }

    [Fact]
    public void ActionWhoseEffectWasUndone_IsAllowedToRunAgain()
    {
        // "Genuinely needed again": the first press changed the UI, then the UI returned to its earlier state.
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Panel"), Button("Show details"));
        var presses = 0;
        h.Device.OnPress = (_, app, _) =>
        {
            presses++;
            if (presses == 1) app.Elements.Add(Text("Details"));
            else { app.Elements.Add(Text("Details again")); }
            return PressResult.Ok;
        };
        h.Device.OnInspect = (_, app, n) =>
        {
            // after the first post-press observation the panel collapses by itself
            if (n == 2) app.Elements.RemoveAll(e => e.Value == "Details");
        };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Show the details", "show"));
        // 1st press opens the panel. The immediate repeat is blocked (panel still open, nothing to redo);
        // after the panel collapses on its own the press is "needed again" and is allowed.
        h.Ai.Say(Reply.Press("Show details"), Reply.Press("Show details"), Reply.Press("Show details"), Reply.Done("Details again"));

        var result = h.Run("Show the details");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, h.Device.Presses);
        Assert.Contains(result.Actions, a => a.Outcome == "Blocked" && a.Failure == "RepeatedSuccess");
    }

    [Fact]
    public void SideEffectingAction_IsNeverRepeated_WhileAConfirmationIsDelayed()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Text("Chat with Alice Smith"), Button("Voice call"));
        var pressed = false;
        h.Device.OnPress = (_, _, _) => { pressed = true; return PressResult.Ok; };
        // The call screen appears one observation AFTER the press (delayed UI transition).
        var seenSincePress = 0;
        h.Device.OnInspect = (_, app, _) =>
        {
            if (pressed && ++seenSincePress == 1)
            {
                app.Elements.Add(Button("End call"));
                app.Elements.Add(Text("Calling Alice Smith"));
            }
        };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Call Alice Smith", "call", new() { ["recipient"] = "Alice Smith" }));
        h.Ai.Say(Reply.Press("Voice call"), Reply.Press("Voice call"), Reply.Done("End call"));

        var result = h.Run("Call Alice Smith");

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, h.Device.PressesOf("Voice call"));
        Assert.Contains(result.Actions, a => a.Failure == "NonIdempotentRepeat");
        Assert.Contains("sent", h.Ai.Calls[1].Message);          // planner was told it was sent once
        Assert.Contains("End call", result.Subgoals[0].Evidence); // and completion cites the new element
    }

    [Fact]
    public void SideEffectingAction_WithNoObservableOutcome_EndsAsUnconfirmed_NotAsSuccess_AndNotRetried()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Text("Chat with Alice Smith"), Button("Voice call"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Call Alice Smith", "call", new() { ["recipient"] = "Alice Smith" }));
        h.Ai.Say(Reply.Press("Voice call"), Reply.Press("Voice call"),
            Reply.Done("Chat with"), Reply.Done("Chat with"));

        var result = h.Run("Call Alice Smith");

        Assert.Equal(TerminationReason.OutcomeUnconfirmed, result.Status);
        Assert.False(result.Success);
        Assert.Equal(1, h.Device.PressesOf("Voice call"));
        Assert.Contains("did not repeat", result.Message);
        Assert.Equal("Unconfirmed", result.Subgoals[0].Status);
    }

    [Fact]
    public void TwoDifferentTextsInOneSubgoal_AreBothTyped()
    {
        var h = new Harness("NoteApp");
        h.Device.Add("NoteApp", Window("Note"), E("AXTextArea", "Body", focused: true));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("NoteApp", "Type hello then world", "type_text"));
        h.Ai.Say(
            Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"hello\"}}"),
            Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"world\"}}"),
            Reply.Done("helloworld"));

        var result = h.Run("Type hello then world");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, h.Device.Of("computer.type").Count());
        Assert.DoesNotContain(result.Actions, a => a.Failure == "RepeatedSuccess");
    }

    [Fact]
    public void TypingTheSameTextTwice_IsAllowedWhenTheGoalAsksForIt()
    {
        var h = new Harness("NoteApp");
        h.Device.Add("NoteApp", Window("Note"), E("AXTextArea", "Body", focused: true));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("NoteApp", "Type apple twice", "type_text", new() { ["text"] = "apple" }));
        var type = Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"apple\"}}");
        h.Ai.Say(type, type, Reply.Done("appleapple"));

        var result = h.Run("Type apple twice");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, h.Device.Of("computer.type").Count());
    }

    [Fact]
    public void TypingWithNoFocusedTextField_IsBlocked_InsteadOfDisappearing()
    {
        var h = new Harness("NoteApp");
        h.Device.Add("NoteApp", Window("Note"), E("AXTextArea", "Body")); // listed but not focused
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("NoteApp", "Type hello into the note", "type_text", new() { ["text"] = "hello" }));
        var type = Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"hello\"}}");
        h.Ai.Say(type, type, type);

        var result = h.Run("Type hello into the note");

        Assert.Empty(h.Device.Of("computer.type"));
        Assert.Contains(result.Actions, a => a.Failure == "FocusLost");
        Assert.Contains("focused", h.Ai.Calls[1].Feedback);
    }

    [Fact]
    public void RepeatedTyping_IsBlocked_SoTextIsNeverDoubled()    {
        var h = new Harness("NoteApp");
        h.Device.Add("NoteApp", Window("Note"), E("AXTextArea", "Body", focused: true));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("NoteApp", "Type hello world into the note", "type_text", new() { ["text"] = "hello world" }));
        var type = Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"hello world\"}}");
        h.Ai.Say(type, type, Reply.Raw("{\"type\":\"agent.subtask_done\",\"arguments\":{}}"));

        var result = h.Run("Type hello world into the note");

        Assert.True(result.Success, result.Message);
        Assert.Single(h.Device.Of("computer.type"));
        Assert.Equal("hello world", h.Device.Apps["NoteApp"].Elements[1].Value);
        Assert.Contains("visible", result.Subgoals[0].Evidence);
    }

    [Fact]
    public void ConsequentialControls_StillRequireExplicitConfirmation()
    {
        var h = new Harness("ShopApp");
        h.Device.Add("ShopApp", Window("Cart"), Button("Delete account"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ShopApp", "Tidy up", "tidy"));
        h.Ai.Say(Reply.Press("Delete account"));

        var result = h.Run("Tidy up");

        Assert.Equal(TerminationReason.NeedsConfirmation, result.Status);
        Assert.Equal(0, h.Device.Presses);
    }
}
