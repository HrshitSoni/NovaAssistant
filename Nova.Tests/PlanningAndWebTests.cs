using System.Text.Json;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class PlanningAndWebTests
{
    [Fact]
    public void MultipleSubgoals_RunInOrder_AcrossApplications_AndAnEarlyDoneCannotSkipAhead()
    {
        var h = new Harness("AppOne", "AppTwo");
        h.Device.Add("AppOne", Window("One"), Button("Start"));
        h.Device.Add("AppTwo", Window("Two"), Button("Finish"));
        h.Device.Foreground = "AppOne";
        h.Device.OnPress = (_, app, el) =>
        {
            if (el.Title == "Start") app.Elements.Add(Text("Started"));
            if (el.Title == "Finish") app.Elements.Add(Text("Finished"));
            return PressResult.Ok;
        };
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("In AppOne press Start, then in AppTwo press Finish",
            ("Press Start in AppOne", "AppOne", null), ("Press Finish in AppTwo", "AppTwo", null)));
        h.Ai.Say(
            Reply.Press("Start"),
            // "agent.done" while a subgoal remains verifies ONLY the active subgoal
            c => $"{{\"type\":\"agent.done\",\"arguments\":{{\"evidence\":[{c.IdOf("Started")}]}}}}",
            Reply.Press("Finish"),
            Reply.Done("Finished"));

        var result = h.Run("In AppOne press Start, then in AppTwo press Finish");

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { "Completed", "Completed" }, result.Subgoals.Select(s => s.Status).ToArray());
        var order = h.Device.Log
            .Where(c => c.Type is "computer.find_and_press" or "computer.press_accessibility" or "computer.activate_app" or "mac.open_app")
            .Select(c => c.Args.GetValueOrDefault("titleEquals") ?? c.Args.GetValueOrDefault("titleContains") ?? c.Args.GetValueOrDefault("app"))
            .ToList();
        Assert.True(order.IndexOf("Start") < order.IndexOf("AppTwo"));
        Assert.True(order.IndexOf("AppTwo") < order.IndexOf("Finish"));
        Assert.Equal("AppTwo", h.Device.Foreground);
        Assert.Equal(4, h.Ai.Calls.Count);

        // The planner is told which subgoal is active, what is done, and what remains.
        var second = h.Ai.Calls[2].Root;
        Assert.Equal(2, second.GetProperty("subgoal").GetProperty("n").GetInt32());
        Assert.Contains("Press Start", second.GetProperty("done").ToString());
        Assert.Equal(0, h.Device.PressesOf("Start") - 1);
    }

    [Fact]
    public void RepeatedIdenticalBlockedProposal_StopsAfterThree_InsteadOfBurningTheBudget()
    {
        var h = new Harness("AppOne");
        h.Device.Add("AppOne", Window("One"), Text("Idle", depth: 2));
        // A static text matches the selector but cannot be pressed: the gate blocks it every turn.
        var blocked = "{\"type\":\"computer.find_and_press\",\"arguments\":{\"role\":\"AXStaticText\",\"valueContains\":\"Idle\"},\"message\":\"press\"}";
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("Do the thing", ("Do the thing", "AppOne", null)));
        h.Ai.SayRaw(blocked, blocked, blocked, blocked, blocked);

        var result = h.Run("Do the thing");

        Assert.False(result.Success);
        Assert.Equal("RecoveryExhausted", result.Status.ToString());
        Assert.Contains("same blocked action 3 times", result.Message);
        Assert.Equal(3, h.Ai.Calls.Count);
        Assert.Equal(0, h.Device.Presses);
    }

    [Fact]
    public void SubgoalLedgers_AreIndependent_ThePreviousStepsActionDoesNotBlockTheNextStep()
    {
        var h = new Harness("AppOne");
        h.Device.Add("AppOne", Window("One"), Button("Next"));
        var n = 0;
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text($"Page {++n + 1}")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("Go to the next page twice",
            ("Go to the next page", "AppOne", null), ("Go to the next page again", "AppOne", null)));
        h.Ai.Say(Reply.Press("Next"), Reply.Done("Page 2"), Reply.Press("Next"), Reply.Done("Page 3"));

        var result = h.Run("Go to the next page twice");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, h.Device.Presses);
    }

    [Fact]
    public void AConfirmationAboutALaterSubgoal_IsCorrectedNotObeyed()
    {
        var h = new Harness("TextApp", "CalcApp");
        h.Device.Add("TextApp", Window("Notes"), Button("New Document"));
        h.Device.Add("CalcApp", Window("CalcApp"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text("Done")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("Type Done in TextApp, then open CalcApp",
            ("Type Done in TextApp", "TextApp", new() { ["text"] = "Done" }),
            ("Open CalcApp", "CalcApp", null)));

        h.Ai.Say(
            Reply.Raw("{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"Multiple ways to open CalcApp (Spotlight, Dock, or menu). Choose a method.\"}"),
            Reply.Press("New Document"),
            Reply.Done("Done"));

        var result = h.Run("Type Done in TextApp, then open CalcApp");

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { "Completed", "Completed" }, result.Subgoals.Select(s => s.Status).ToArray());
        Assert.Contains("later step", h.Ai.Calls[1].Feedback);
    }

    [Fact]
    public void RepeatedOffTaskConfirmations_EndTheRunInsteadOfLooping()
    {
        var h = new Harness("TextApp", "CalcApp");
        h.Device.Add("TextApp", Window("Notes"), Button("New Document"));
        h.Device.Add("CalcApp", Window("CalcApp"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("Type Done in TextApp, then open CalcApp",
            ("Type Done in TextApp", "TextApp", new() { ["text"] = "Done" }),
            ("Open CalcApp", "CalcApp", null)));

        h.Ai.SayRaw(
            "{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"Multiple ways to open CalcApp. Choose a method.\"}",
            "{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"Multiple ways to open CalcApp. Choose a method.\"}");

        var result = h.Run("Type Done in TextApp, then open CalcApp");

        Assert.Equal(TerminationReason.NeedsClarification, result.Status);
        Assert.Equal(2, h.Ai.Calls.Count);
        Assert.Equal(0, h.Device.Presses);
    }

    [Fact]
    public void WebNavigation_OpensEachDestinationInItsOwnTab_AndPreservesExistingTabs()
    {
        var h = new Harness("Google Chrome");
        var browser = new FakeBrowser();
        browser.Attach(h.Device);
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("Open example.com and wikipedia.org in separate tabs",
            ("Open example.com", "Google Chrome", null), ("Open wikipedia.org", "Google Chrome", null)));

        var result = h.Run("Open example.com and wikipedia.org in separate tabs");

        Assert.True(result.Success, result.Message);
        Assert.Equal(3, browser.Tabs.Count);                                   // start page + one per destination
        Assert.Equal("about:start", browser.Tabs[0].Url);                       // original tab untouched
        Assert.Contains("example.com", browser.Tabs[1].Url);
        Assert.Contains("wikipedia.org", browser.Tabs[2].Url);
        Assert.Equal(2, browser.NewTabPresses);                                 // exactly one New Tab per destination
        Assert.Equal(2, browser.EnterPresses);                                  // each URL submitted exactly once
        Assert.Empty(h.Ai.Calls);                                               // grounded: no planner needed
        Assert.Equal(new[] { "Completed", "Completed" }, result.Subgoals.Select(s => s.Status).ToArray());
        Assert.Contains("title contains", result.Subgoals[0].Evidence);
    }

    [Fact]
    public void GenericBrowserPlaceholder_DoesNotSwitchAwayFromTheBrowserChosenAtStart()
    {
        var h = new Harness("Google Chrome", "Safari");
        h.Device.Add("Google Chrome", Window("Chrome"), Text("Page", depth: 2));
        h.Device.Add("Safari", Window("Safari"));
        // The real model maps the vague "web browser" to Safari through the alias prompt.
        h.Ai.AliasResponse = "{\"application\":\"Safari\"}";
        h.Ai.IntentResponses.Enqueue(IntentJson.Steps("Open Google Chrome, then click the next link",
            ("Open Google Chrome", "Google Chrome", null),
            ("Click the next link", "web browser", null)));
        h.Ai.Say(Reply.Done("Page"));

        var result = h.Run("Open Google Chrome, then click the next link");

        Assert.True(result.Success, result.Message);
        Assert.Equal("Google Chrome", h.Device.Foreground);
        Assert.DoesNotContain(h.Device.Of("mac.open_app"),
            c => c.Args.GetValueOrDefault("app") == "Safari");
        Assert.Single(h.Device.Of("mac.open_app"),
            c => c.Args.GetValueOrDefault("app") == "Google Chrome");
    }

    [Fact]
    public void WebNavigation_NeverResubmits_WhenTheDestinationCannotBeVerified()
    {
        var h = new Harness("Google Chrome");
        var browser = new FakeBrowser();
        browser.Attach(h.Device);
        // Enter is accepted but the page never loads: the tab title and field never reflect the URL.
        h.Device.OnKey = (_, _, _) => Ok();
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Google Chrome", "Open example.com in a new tab", "open_website"));

        var result = h.Run("Open example.com in a new tab");

        Assert.Equal(TerminationReason.OutcomeUnconfirmed, result.Status);
        Assert.Single(h.Device.Of("computer.press_key"));                       // submitted once, never again
        Assert.Contains("repeating the submission", result.Message);
    }

    [Fact]
    public void CompoundPlan_DoesNotCopyIrrelevantRootInputsIntoEverySubgoal()
    {
        var intent = new NovaAgent.TaskIntent
        {
            Inputs = new() { ["problem"] = JsonSerializer.SerializeToElement("2000A") }
        };
        var open = new NovaAgent.TaskStep { Goal = "open codeforces website", Action = "open_url" };
        var navigate = new NovaAgent.TaskStep { Goal = "navigate to problem 2000A", Action = "open_url" };

        Assert.Empty(NovaAgent.StepInputs(open, intent, inheritAll: false));
        Assert.Equal("2000A",
            NovaAgent.StepInputs(navigate, intent, inheritAll: false)["problem"].GetString());
    }

    [Fact]
    public void WebsiteNameAsApplication_FallsBackToTheBrowser_InsteadOfFailing()
    {
        var h = new Harness("Google Chrome");
        h.Device.Add("Google Chrome", Window("Chrome"));
        h.Ai.WebDestinationResponse = "{\"web\":true}";
        h.Ai.IntentResponses.Enqueue(
            IntentJson.Single("Codeforces", "Submit codeforces problem 2000A", "submit_solution"));
        h.Ai.Say(Reply.Done("Chrome"));

        var result = h.Run("Submit codeforces problem 2000A");

        Assert.True(result.Success, result.Message);
        Assert.Equal("Google Chrome", h.Device.Foreground);
        Assert.DoesNotContain("Could not resolve", result.Message);
    }

    private static Nova.Core.Commands.NovaCommandResult Ok() => new() { Success = true, Message = "pressed" };
}
