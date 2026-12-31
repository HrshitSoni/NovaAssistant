using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class VerificationTests
{
    [Fact]
    public void ClickSucceeding_AndTheModelSayingDone_IsNotCompletion()
    {
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Prefs"), Button("Settings")); // pressing changes nothing observable
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Open the settings pane", "open_settings"));
        h.Ai.Say(Reply.Press("Settings"));
        h.Ai.PlannerDefault = Reply.Raw("{\"type\":\"agent.subtask_done\",\"arguments\":{},\"message\":\"done\"}");

        var result = h.Run("Open the settings pane");

        Assert.False(result.Success);
        Assert.Equal(TerminationReason.RecoveryExhausted, result.Status);
        Assert.Equal(1, h.Device.Presses);
        Assert.Contains("Completion NOT proven", h.Ai.Calls[^1].Feedback);
    }

    [Fact]
    public void Completion_NeedsEvidenceThatActuallyChanged()
    {
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Prefs"), Text("Welcome"), Button("Settings"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(E("AXGroup", "Settings pane", depth: 1)); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Open the settings pane", "open_settings"));
        h.Ai.Say(
            Reply.Press("Settings"),
            Reply.Done("Welcome"),         // existed before the click: proves nothing
            Reply.Done("Settings pane"));  // new element: proves the outcome

        var result = h.Run("Open the settings pane");

        Assert.True(result.Success, result.Message);
        Assert.Contains("Settings pane", result.Subgoals[0].Evidence);
        Assert.Contains("do not show its result", h.Ai.Calls[2].Feedback);
    }

    [Fact]
    public void EvidenceThatIsNotInTheObservation_IsRejected()
    {
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Prefs"), Button("Settings"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text("Pane")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Open the settings pane", "open_settings"));
        h.Ai.Say(Reply.Press("Settings"), Reply.Raw("{\"type\":\"agent.subtask_done\",\"arguments\":{\"evidence\":[999]}}"), Reply.Done("Pane"));

        var result = h.Run("Open the settings pane");

        Assert.True(result.Success, result.Message);
        Assert.Equal(3, h.Ai.Calls.Count); // the fabricated id bought nothing
    }

    [Fact]
    public void ActivatingAnApp_IsNotLaunchCompletion_ARealWindowIs()
    {
        var withWindow = new Harness("TestApp");
        withWindow.Device.Add("TestApp", Window("Main"), Button("Go"));
        withWindow.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Open TestApp", "open_app"));
        var ok = withWindow.Run("Open TestApp");
        Assert.True(ok.Success, ok.Message);
        Assert.Empty(withWindow.Ai.Calls);
        Assert.Contains("AXWindow", ok.Subgoals[0].Evidence);

        var noWindow = new Harness("TestApp");
        noWindow.Device.Add("TestApp", E("AXMenuBar", depth: 0), E("AXMenuBarItem", "File", depth: 1, actions: "AXPress"));
        noWindow.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "Open TestApp", "open_app"));
        var bad = noWindow.Run("Open TestApp");
        Assert.Equal(TerminationReason.OutcomeUnconfirmed, bad.Status);
        Assert.Empty(noWindow.Ai.Calls);
    }

    [Fact]
    public void TypedText_IsVerifiedFromTheField_NotFromTheCommandResult()
    {
        var h = new Harness("NoteApp");
        h.Device.Add("NoteApp", Window("Note"), E("AXTextArea", "Body", focused: true));
        // the app silently drops the keystrokes
        h.Device.Intercept = (d, type, args) => type == "computer.type" ? new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "typed" } : null;
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("NoteApp", "Type hello world into the note", "type_text", new() { ["text"] = "hello world" }));
        h.Ai.Say(Reply.Raw("{\"type\":\"computer.type\",\"arguments\":{\"text\":\"hello world\"}}"));
        h.Ai.PlannerDefault = Reply.Raw("{\"type\":\"agent.subtask_done\",\"arguments\":{}}");

        var result = h.Run("Type hello world into the note");

        Assert.False(result.Success);
        Assert.Contains("not visible", string.Join(" ", h.Ai.Calls.Select(c => c.Feedback)));
    }

    [Fact]
    public void ALaunchDialog_IsReportedAsADialog_NotAsAMainWindow()
    {
        var dialogOnly = ObservationIndex.Create(new Nova.Core.Computer.AccessibilityObservation
        {
            Elements = new() { Window("Open"), Button("Cancel", depth: 1), Button("Open", depth: 1) }
        }, generation: 1, requestedMax: 100);

        var dialog = SubgoalVerifier.VerifyLaunch(true, dialogOnly, "TextEdit");

        Assert.True(dialog.Verified);                        // TextEdit's startup dialog still proves it opened
        Assert.Contains("dialog", dialog.Evidence);
        Assert.DoesNotContain("exposes AXWindow", dialog.Evidence);

        var withMainWindow = ObservationIndex.Create(new Nova.Core.Computer.AccessibilityObservation
        {
            Elements = new() { Window("Open"), Window("Untitled") }
        }, generation: 1, requestedMax: 100);

        var accepted = SubgoalVerifier.VerifyLaunch(true, withMainWindow, "TextEdit");

        Assert.True(accepted.Verified);
        Assert.Contains("Untitled", accepted.Evidence);      // the real window wins over the dialog
        Assert.DoesNotContain("dialog", accepted.Evidence);
    }

    [Fact]
    public void Verifier_RejectsAnObservationOlderThanTheLastAction()
    {
        var state = new AgentExecutionState();
        var sub = new SubgoalState { Index = 0, Status = SubgoalStatus.Active };
        state.Subgoals.Add(sub);
        state.Ledger.Add(new ActionRecord { SubgoalIndex = 0, Outcome = ActionOutcome.Succeeded, Risk = ActionRisk.Interaction, GenerationBefore = 5 });
        var stale = ObservationIndex.Create(new Nova.Core.Computer.AccessibilityObservation { Elements = new() { Window("W") } }, generation: 5, requestedMax: 100);
        var verdict = SubgoalVerifier.Verify(state, sub, stale, new EvidenceClaim(), Array.Empty<string>());
        Assert.False(verdict.Verified);
        Assert.Contains("older", verdict.Reason);
    }
}
