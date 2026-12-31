using Nova.Core.Computer;
using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class SelectorAndObservationTests
{
    private static ObservationIndex Index(params AccessibilityElement[] elements) =>
        ObservationIndex.Create(new AccessibilityObservation { Application = "App", Elements = elements.ToList() }, 1, 1000);

    [Fact]
    public void TitleContains_UsesTheDevicesWholeWordRule()
    {
        // The Swift press helper and the C# query engine require whole-word matches for a single token.
        Assert.True(TextNormalizer.ContainsTitle("Find in page", "Find"));
        Assert.False(TextNormalizer.ContainsTitle("Finder", "Find"));
        Assert.True(TextNormalizer.ContainsTitle("Open Finder", "Finder"));
        Assert.True(TextNormalizer.ContainsTitle("Alice Smith", "alice smith"));   // multi-word: substring
        Assert.True(TextNormalizer.ContainsTitle("José Álvarez", "jose alvarez")); // diacritic-insensitive
    }

    [Fact]
    public void Server_AndDevice_AgreeOnWhichElementsMatch()
    {
        var idx = Index(Window("W"), Button("Finder"), Button("Find"), E("AXButton", "Search", enabled: false, actions: "AXPress"));
        var r = AccessibilityMatcher.Resolve(idx, new SelectorQuery { Role = "AXButton", TitleContains = "Find", RequiredAction = "AXPress" });
        Assert.Equal(MatchStatus.Unique, r.Status);
        Assert.Equal(2, r.Target); // "Find", not "Finder"

        var disabled = AccessibilityMatcher.Resolve(idx, new SelectorQuery { Role = "AXButton", TitleEquals = "Search", RequiredAction = "AXPress" });
        Assert.Equal(MatchStatus.NotActionable, disabled.Status);

        var absent = AccessibilityMatcher.Resolve(idx, new SelectorQuery { Role = "AXButton", TitleEquals = "Teleport", RequiredAction = "AXPress" });
        Assert.Equal(MatchStatus.Absent, absent.Status);
    }

    [Fact]
    public void DistinctMatches_AreAmbiguous_IdenticalCopies_AreNot()
    {
        var two = Index(Window("W"), Row("Alice Smith"), Row("Alice Jones"));
        Assert.Equal(MatchStatus.Ambiguous, AccessibilityMatcher.Resolve(two, new SelectorQuery { Role = "AXRow", TitleContains = "Alice", RequiredAction = "AXPress" }).Status);

        var copies = Index(Window("W"), Button("Close"), Button("Close"));
        var r = AccessibilityMatcher.Resolve(copies, new SelectorQuery { Role = "AXButton", TitleEquals = "Close", RequiredAction = "AXPress" });
        Assert.Equal(MatchStatus.DuplicateIdentical, r.Status);
        Assert.Equal(1, r.Target); // the device acts on the first one
    }

    [Fact]
    public void Hierarchy_IsDerivedFromDepthOrder_AndFingerprintTracksChange()
    {
        var idx = Index(Window("W"), E("AXGroup", "Sidebar", depth: 1), Row("Alice", depth: 2), Button("Call", depth: 3), E("AXGroup", "Header", depth: 1), Button("Info", depth: 2));
        Assert.Equal(new[] { -1, 0, 1, 2, 0, 4 }, idx.Parent);
        Assert.Equal("AXRow 'Alice'", idx.LabelOf(2));
        Assert.Equal("AXRow 'Alice'", idx.AncestorLabel(3));

        var changed = Index(Window("W"), E("AXGroup", "Sidebar", depth: 1), Row("Alice", depth: 2), Button("Call", depth: 3), E("AXGroup", "Header", depth: 1), Button("Info", depth: 2), Text("Calling…"));
        Assert.NotEqual(idx.Fingerprint, changed.Fingerprint);
        Assert.Equal(new[] { 6 }, changed.NewOrChangedSince(idx).ToArray());
        Assert.Equal(idx.Fingerprint, Index(Window("W"), E("AXGroup", "Sidebar", depth: 1), Row("Alice", depth: 2), Button("Call", depth: 3), E("AXGroup", "Header", depth: 1), Button("Info", depth: 2)).Fingerprint);
    }

    [Fact]
    public void AFocusedTextField_IsNotFlaggedBlocked_AfterItWasPressed()
    {
        // Live Phone run: after pressing the search field it was listed as "blocked", so the
        // planner concluded it could not type there and scrolled instead.
        var h = new Harness("TestApp");
        h.Device.Add("TestApp", Window("Search"),
            E("AXTextField", description: "Search", actions: "AXPress"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("TestApp", "type hello", "type_text",
            new() { ["text"] = "hello" }));
        h.Ai.Say(Reply.Press("Search"), _ => Reply.Refresh);

        h.Run("type hello", maxSteps: 2);

        Assert.False(h.Ai.Calls[1].HasFlag("Search", "blocked"));
    }

    [Fact]
    public void Projection_AlwaysShowsTheFocusedField_EvenInACrowdedTree()
    {
        // Live Phone run: after pressing the search field the planner scrolled instead of
        // typing. A focused field must never be crowded out: it is where typing goes.
        var items = new List<AccessibilityElement> { Window("Phone") };
        for (var i = 0; i < 40; i++) items.Add(Button($"Papa Ji, Outgoing phone, {i} calls, Call", depth: 2));
        items.Add(E("AXTextField", description: "Search", depth: 2, focused: true, actions: "AXPress"));
        var search = items.FindIndex(e => e.Description == "Search");

        var view = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = Index(items.ToArray()),
            RelevanceTexts = new[] { "call papa ji" },   // the rows match; the search field does not
            CharBudget = 700
        });

        Assert.Contains(search, view.ShownIndexes);
    }

    [Fact]
    public void Observation_IsDeepEnoughToIncludeAPanesControls()
    {
        // Live Phone app: the contact pane's Call button sits 10 levels down, so the old depth
        // of 8 never listed it and the run could open a contact but never call it.
        var h = new Harness("Phone");
        h.Device.Add("Phone", Window("Phone"), Button("Papa Ji"));
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Phone", "open phone", "open_app"));
        h.Ai.Say(_ => Reply.Refresh);

        h.Run("open phone", maxSteps: 1);

        var inspect = h.Device.Log.First(c => c.Type == "computer.inspect_accessibility");
        Assert.True(int.Parse(inspect.Args["maxDepth"]) >= 10, inspect.Args["maxDepth"]);
    }

    [Fact]
    public void Projection_ShowsThePaneAPressJustOpened_EvenWhenTheListIsCrowded()
    {
        // Live Phone app: after pressing a recents row the contact pane offered usable buttons,
        // but 20 highly relevant recents rows filled the view first and the planner re-proposed
        // the row it had already pressed instead of using the pane.
        var items = new List<AccessibilityElement> { Window("Phone") };
        for (var i = 0; i < 20; i++) items.Add(E("AXButton", $"Papa Ji, Outgoing phone, {i} calls, Call", depth: 2, actions: "AXPress"));
        var baseline = Index(items.ToArray());

        items.Add(Text("Papa Ji", depth: 1));
        items.Add(E("AXButton", "Call", depth: 2, actions: "AXPress"));
        var after = Index(items.ToArray());
        var call = items.FindIndex(e => e.Title == "Call");

        var view = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = after,
            RelevanceTexts = new[] { "call papa ji" },
            InputValues = new[] { "papa ji" },
            NewElements = after.NewOrChangedSince(baseline),
            CharBudget = 900
        });

        Assert.Contains(call, view.ShownIndexes);
    }

    [Fact]
    public void Projection_IsRelevanceBased_NotAPrefixOfTheTree()
    {
        // 200 menu items come first in traversal order; the element the goal is about is at index ~230.
        var items = new List<AccessibilityElement> { Window("Chat"), E("AXMenuBar", depth: 1) };
        for (var i = 0; i < 200; i++) items.Add(E("AXMenuItem", $"Menu command {i}", depth: 3, actions: "AXPress"));
        for (var i = 0; i < 25; i++) items.Add(Row($"Contact {i}"));
        items.Add(Row("Zed Zimmerman"));
        items.Add(Button("Send"));
        var idx = Index(items.ToArray());

        var view = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = idx,
            RelevanceTexts = new[] { "Select the conversation with Zed Zimmerman" },
            InputValues = new[] { "Zed Zimmerman" },
            CharBudget = 2500
        });

        var target = items.FindIndex(e => e.Title == "Zed Zimmerman");
        Assert.True(target > 200);
        Assert.Contains(target, view.ShownIndexes);
        Assert.True(view.SerializedChars <= 2500, $"serialized {view.SerializedChars}");
        Assert.True(view.ShownIndexes.Count < idx.Elements.Count / 3);
        Assert.Contains("menu items", view.Omitted);
    }

    [Fact]
    public void Projection_HidesAppMenuItems_UnlessTheGoalMentionsAMenu()
    {
        // The app's menu bar contains the app's name (Apple menu, recent items), so with the app
        // name as a goal term the menu item scores above the app's own buttons. Menu items are
        // hidden unless the goal actually asks for a menu.
        var items = new List<AccessibilityElement>
        {
            Window("Calculator"),
            E("AXMenuBar", depth: 1),
            E("AXMenuItem", "Calculator", depth: 2, actions: "AXPress"),
            E("AXMenuItem", "Show \u201cOpenCode\u201d in Finder", depth: 2, actions: "AXPress"),
            Button("1"),
            Button("Multiply")
        };
        var idx = Index(items.ToArray());

        var normal = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = idx,
            RelevanceTexts = new[] { "Open Calculator and compute 12 times 8" },
            CharBudget = 4000
        });

        Assert.DoesNotContain(normal.Elements, e => (e["role"] as string) == "AXMenuItem");
        Assert.DoesNotContain(normal.Elements, e => (e["role"] as string) == "AXMenuBar");
        Assert.Contains(normal.Elements, e => (e["role"] as string) == "AXButton");
        Assert.Contains("menu items", normal.Omitted);

        var menuGoal = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = idx,
            RelevanceTexts = new[] { "Open the Calculator menu" },
            CharBudget = 4000
        });
        Assert.Contains(menuGoal.Elements, e => (e["role"] as string) == "AXMenuItem");
    }

    [Fact]
    public void Projection_OmitsUnselectableLayoutContainers_EvenWhenFocused()
    {
        var idx = Index(
            Window("Calculator"),
            E("AXGroup", depth: 1, focused: true),
            E("AXSplitGroup", depth: 2),
            E("AXButton", description: "1", depth: 2, actions: "AXPress"),
            E("AXStaticText", description: "Edit field", depth: 2));

        var view = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = idx,
            RelevanceTexts = new[] { "compute 12 times 8" },
            CharBudget = 4000
        });

        Assert.DoesNotContain(view.Elements, e => (e["role"] as string) is "AXGroup" or "AXSplitGroup");
        Assert.Contains(view.Elements, e => e.TryGetValue("description", out var d) && (d as string) == "1");
        Assert.Contains("unlabelled containers", view.Omitted);
    }
}
