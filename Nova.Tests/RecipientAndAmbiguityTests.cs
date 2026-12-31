using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class RecipientAndAmbiguityTests
{
    // The same general logic must work for any name - no name is special.
    [Theory]
    [InlineData("Alice")]
    [InlineData("Ravi Kumar")]
    [InlineData("Zoë O'Connor-Smith")]
    [InlineData("José Álvarez")]
    [InlineData("李雷")]
    public void ExactNames_AreCarriedUnchangedFromTheUserToTheDevice(string name)
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row(name), Row("Someone Else"));
        h.Device.OnPress = (_, app, el) => { if (el.Title == name) app.Elements.Add(Text("Conversation with " + name, 1)); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", $"Select the conversation with {name}", "open_conversation", new() { ["recipient"] = name }));
        h.Ai.Say(Reply.Press(name), Reply.Done("Conversation with"));

        var result = h.Run($"Select the conversation with {name}");

        Assert.True(result.Success, result.Message);
        var press = h.Device.Log.Single(c => c.Type == "computer.find_and_press");
        Assert.Equal(name, press.Args["titleEquals"]);                         // exact, not paraphrased
        Assert.Equal(name, h.Ai.Calls[0].Root.GetProperty("subgoal").GetProperty("inputs").GetProperty("recipient").GetString());
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void AnInputTheModelChangedOrInvented_IsDroppedNotTrusted()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row("Alice"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text("Conversation with Alice", 1)); return PressResult.Ok; };
        // the parser "corrected" Alice into Alicia
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Alice", "open_conversation", new() { ["recipient"] = "Alicia" }));
        h.Ai.Say(Reply.Press("Alice"), Reply.Done("Conversation with"));

        var result = h.Run("Select the conversation with Alice");

        Assert.True(result.Success, result.Message);
        Assert.Contains(result.Warnings, w => w.Contains("Alicia"));
        Assert.DoesNotContain("Alicia", h.Ai.Calls[0].Root.GetProperty("subgoal").GetProperty("inputs").ToString());
        Assert.Contains("does not appear", h.Ai.Calls[0].Feedback); // the planner was told to use the user's exact wording
    }

    [Fact]
    public void SeveralCandidates_AreNeverGuessed_TheUserIsAsked()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row("Alice Smith"), Row("Alice Jones"), Row("Bob"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Alice", "open_conversation", new() { ["recipient"] = "Alice" }));
        h.Ai.Say(Reply.Press("Alice Smith")); // the planner picked one of two equally plausible people

        var result = h.Run("Select the conversation with Alice");

        Assert.Equal(TerminationReason.NeedsClarification, result.Status);
        Assert.Equal(0, h.Device.Presses);
        Assert.Contains(result.Candidates, c => c.Contains("Alice Smith"));
        Assert.Contains(result.Candidates, c => c.Contains("Alice Jones"));
        Assert.DoesNotContain(result.Candidates, c => c.Contains("Bob"));
    }

    [Fact]
    public void AnAmbiguousSelector_IsAlsoNeverSent()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row("Alice Smith"), Row("Alice Jones"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Alice", "open_conversation", new() { ["recipient"] = "Alice" }));
        h.Ai.Say(Reply.Raw("{\"type\":\"computer.find_and_press\",\"arguments\":{\"role\":\"AXRow\",\"titleContains\":\"Alice\"}}"));

        var result = h.Run("Select the conversation with Alice");

        Assert.Equal(TerminationReason.NeedsClarification, result.Status);
        Assert.Equal(0, h.Device.Presses);
        Assert.Equal(2, result.Candidates.Count);
    }

    [Fact]
    public void AnExactMatch_BeatsPartialMatches_AndIsNotTreatedAsAmbiguous()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row("Alice"), Row("Alice Smith"));
        h.Device.OnPress = (_, app, el) => { app.Elements.Add(Text("Conversation with " + el.Title, 1)); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Alice", "open_conversation", new() { ["recipient"] = "Alice" }));
        // first the planner reaches for the longer name; the controller points at the exact match, then it is used
        h.Ai.Say(Reply.Press("Alice Smith"), Reply.Press("Alice"), Reply.Done("Conversation with Alice"));

        var result = h.Run("Select the conversation with Alice");

        Assert.True(result.Success, result.Message);
        Assert.Equal("Alice", h.Device.Log.Single(c => c.Type == "computer.find_and_press").Args["titleEquals"]);
    }

    [Fact]
    public void CallButton_ForTheRecipient_IsNotReplacedByTheBareNameButton()
    {
        // Live WhatsApp: planner picked "Start voice call with Mamma", the entity-exact guard
        // found a separate "Mamma" button (contact info) and refused the call control 3 times.
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"),
            Button("Mamma"),
            Button("\u200eStart voice call with Mamma"));
        h.Device.OnPress = (_, app, el) =>
        {
            app.Elements.Add(Text(el.Title.Contains("voice call", StringComparison.OrdinalIgnoreCase)
                ? "Calling Mamma"
                : "Contact info for Mamma"));
            return PressResult.Ok;
        };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Call Mamma", "call", new() { ["recipient"] = "Mamma" }));
        h.Ai.Say(
            Reply.Raw("{\"type\":\"computer.find_and_press\",\"arguments\":{\"role\":\"AXButton\",\"titleContains\":\"Start voice call\"}}"),
            Reply.Done("Calling Mamma"));

        var result = h.Run("Call Mamma");

        Assert.True(result.Success, result.Message);
        Assert.Equal("Start voice call",
            h.Device.Of("computer.find_and_press").Single().Args["titleContains"]);
        Assert.DoesNotContain(result.Actions, a => a.Failure == "SelectorAmbiguous");
    }

    [Fact]
    public void ADecoratedRow_LosesToThePlainContactRow_InsteadOfAsking()
    {
        // Live Phone app: search results listed the contact row plus call-history rows, and every
        // label opened with the same name ("Papa Ji, ..."). Asking "which Papa Ji?" blocked a call
        // that had one obvious target: the plainest label.
        var h = new Harness("Phone");
        h.Device.Add("Phone", Window("Phone"),
            Button("Papa Ji, Call"),
            Button("Papa Ji, Outgoing phone, Yesterday , Call"),
            Button("Papa Ji, Outgoing phone, 2 calls, Yesterday , Call"));
        h.Device.OnPress = (_, app, el) =>
        {
            if (el.Title.StartsWith("Papa Ji, Call", StringComparison.Ordinal))
                app.Elements.Add(Text("Calling Papa Ji", 1));
            return PressResult.Ok;
        };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Phone", "call papa ji", "place_call", new() { ["contact"] = "papa ji" }));
        h.Ai.Say(
            Reply.Press("Papa Ji, Outgoing phone, 2 calls, Yesterday , Call"), // decorated history row first
            Reply.Press("Papa Ji, Call"),
            Reply.Done("Calling Papa Ji"));

        var result = h.Run("call papa ji");

        Assert.True(result.Success, result.Message);
        Assert.Equal("Papa Ji, Call",
            h.Device.Log.Single(c => c.Type == "computer.find_and_press").Args["titleEquals"]);
        Assert.NotEqual(TerminationReason.NeedsClarification, result.Status);
    }

    [Fact]
    public void ThePlannerCanAskTheUserDirectly()
    {
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row("Alice Smith"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Alice", "open_conversation"));
        h.Ai.SayRaw("{\"type\":\"agent.confirmation_required\",\"arguments\":{},\"message\":\"Which Alice?\"}");
        var result = h.Run("Select the conversation with Alice");
        Assert.Equal(TerminationReason.NeedsClarification, result.Status);
        Assert.Contains("Which Alice?", result.Message);
    }
}
