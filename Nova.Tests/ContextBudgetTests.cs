using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class ContextBudgetTests
{
    private static Harness LongList(out List<Nova.Core.Computer.AccessibilityElement> elements)
    {
        var h = new Harness("ChatApp");
        elements = new List<Nova.Core.Computer.AccessibilityElement> { Window("Chat") };
        for (var i = 0; i < 200; i++) elements.Add(Row($"Contact number {i}"));
        elements.Add(Row("Zed Zimmerman"));         // far beyond the default 120-element observation
        elements.Add(Button("Info"));
        h.Device.Add("ChatApp", elements.ToArray());
        h.Device.OnPress = (_, app, el) => { if (el.Title == "Zed Zimmerman") app.Elements.Add(Text("Conversation with Zed Zimmerman", 1)); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Zed Zimmerman", "open_conversation", new() { ["recipient"] = "Zed Zimmerman" }));
        return h;
    }

    [Fact]
    public void ATargetBeyondTheFirstNElements_IsFound_ByEscalatingTheObservationOnce()
    {
        var h = LongList(out _);
        h.Ai.Say(Reply.Press("Zed Zimmerman"), Reply.Done("Conversation with"));

        var result = h.Run("Select the conversation with Zed Zimmerman");

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { h.Options.InspectMaxElements, h.Options.InspectEscalatedMaxElements }, h.Device.InspectMax.Take(2).ToArray());
        Assert.True(h.Device.InspectMax.Skip(2).All(m => m == h.Options.InspectEscalatedMaxElements)); // sticky: no flapping
    }

    [Fact]
    public void EveryPrompt_StaysInsideTheLocalModelsContextBudget()
    {
        var h = LongList(out _);
        h.Ai.Say(Reply.Press("Zed Zimmerman"), Reply.Done("Conversation with"));
        h.Run("Select the conversation with Zed Zimmerman");

        Assert.Equal(4096, h.Options.PlannerContextTokens); // the established window is not raised
        foreach (var call in h.Ai.Calls)
        {
            var chars = call.System.Length + call.Message.Length;
            Assert.True(chars <= h.Options.MaxPromptChars, $"prompt was {chars} chars, budget {h.Options.MaxPromptChars}");
            Assert.True(call.Elements.Count() < 100);                  // 200+ element tree, compact view
        }
        Assert.True(h.Ai.Calls[0].Shows("Zed Zimmerman"));              // the relevant element survived selection
        Assert.Contains("moreMayExist", h.Ai.Calls[0].Message);
    }

    [Fact]
    public void ASmallerContextWindow_ShrinksThePrompt_InsteadOfOverflowing()
    {
        var h = LongList(out _);
        h.Options.PlannerContextTokens = 2048;
        h.Ai.Say(Reply.Press("Zed Zimmerman"), Reply.Done("Conversation with"));
        h.Run("Select the conversation with Zed Zimmerman");
        Assert.True(h.Ai.Calls[0].System.Length + h.Ai.Calls[0].Message.Length <= h.Options.MaxPromptChars);
        Assert.True(h.Ai.Calls[0].Shows("Zed Zimmerman"));
    }

    [Fact]
    public void APromptFullOfLongLabels_StillStaysInsideTheBudget()
    {
        // Live Phone run: "Planner prompt: 6786 chars (budget 6720)". The omitted-roles summary is
        // only known after projecting, so measuring must include it.
        var h = new Harness("BigApp");
        var elements = new List<Nova.Core.Computer.AccessibilityElement> { Window("Big") };
        for (var i = 0; i < 180; i++) elements.Add(Row($"Contact number {i}"));
        for (var i = 0; i < 40; i++) elements.Add(E("AXGroup"));                            // unlabelled containers
        for (var i = 0; i < 25; i++) elements.Add(E("AXMenuItem", $"Item {i}", depth: 3));   // hidden menu bar
        elements.Add(Row("Zed Zimmerman"));
        h.Device.Add("BigApp", elements.ToArray());
        h.Device.OnPress = (_, app, el) => { if (el.Title == "Zed Zimmerman") app.Elements.Add(Text("Conversation with Zed Zimmerman", 1)); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("BigApp", "Select the conversation with Zed Zimmerman", "open_conversation", new() { ["recipient"] = "Zed Zimmerman" }));
        h.Options.PlannerContextTokens = 2800;
        h.Ai.Say(Reply.Press("Zed Zimmerman"), Reply.Done("Conversation with"));

        var result = h.Run("Select the conversation with Zed Zimmerman");

        Assert.True(result.Success, result.Message);
        foreach (var call in h.Ai.Calls)
        {
            var chars = call.System.Length + call.Message.Length;
            Assert.True(chars <= h.Options.MaxPromptChars, $"prompt was {chars} chars, budget {h.Options.MaxPromptChars}");
        }
        Assert.True(h.Ai.Calls[0].Shows("Zed Zimmerman"));
    }

    [Fact]
    public void CloudTierBudget_StillShowsEnoughElementsToAct()
    {
        // Groq's free tier allows 8K tokens/minute, so each step must cost roughly 2K prompt
        // tokens. At 2800 context the prompt has to stay small without starving the planner.
        var h = LongList(out _);
        h.Options.PlannerContextTokens = 2800;
        h.Ai.Say(Reply.Press("Zed Zimmerman"), Reply.Done("Conversation with"));

        var result = h.Run("Select the conversation with Zed Zimmerman");

        Assert.True(result.Success, result.Message);
        foreach (var call in h.Ai.Calls)
        {
            var chars = call.System.Length + call.Message.Length;
            Assert.True(chars <= h.Options.MaxPromptChars, $"prompt was {chars} chars, budget {h.Options.MaxPromptChars}");
            Assert.True(call.Elements.Count() >= 8, $"only {call.Elements.Count()} elements were offered");
        }
        Assert.True(h.Ai.Calls[0].Shows("Zed Zimmerman"));
    }

    [Fact]
    public void PlannerElements_UseTheCompactPayload()
    {
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Test"), Button("Continue"));
        h.Device.OnPress = (_, app, _) => { app.Elements.Add(Text("Done")); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "press Continue", "press"));
        h.Ai.Say(Reply.Press("Continue"), Reply.Done("Done"));

        h.Run("press Continue");

        var elements = h.Ai.Calls[0].Elements.ToList();
        Assert.DoesNotContain(elements, e => e.TryGetProperty("depth", out _));
        Assert.DoesNotContain(elements, e => e.TryGetProperty("parent", out _));
        Assert.DoesNotContain(elements, e => e.TryGetProperty("actions", out _));
        Assert.Contains(elements, e => e.TryGetProperty("press", out var press) && press.GetBoolean());
    }

    [Fact]
    public void Prompt_NamesTheFocusedTextFieldAtTheTopLevel()
    {
        // Live Phone run: the planner pressed the search field, then scrolled looking for a
        // "usable search field" although the focused field was listed among the elements.
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Search"),
            E("AXTextField", description: "Search", focused: true, actions: "AXPress"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "type hello", "type_text",
            new() { ["text"] = "hello" }));
        h.Ai.Say(_ => Reply.Refresh);

        h.Run("type hello", maxSteps: 1);

        Assert.Contains("\"focused\":{", h.Ai.Calls[0].Message);
        Assert.Contains("Search", h.Ai.Calls[0].Message);
    }
}
