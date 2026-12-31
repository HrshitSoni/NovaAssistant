using System.Text.Json;
using Nova.Core.Computer;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Xunit;

namespace Nova.Tests;

public class DomRefGateTests
{
    private static ObservationIndex DuplicateDomLinks()
    {
        var elements = new List<AccessibilityElement>
        {
            new() { Role = "AXWindow", Title = "Results - Brave Browser", Value = "https://example.com/results", Enabled = true, Depth = 0 },
            new() { Role = "AXLink", SubRole = "dom:12", Title = "Laavan", Description = "/watch?v=1", Enabled = true, Depth = 2, Actions = { "AXPress" } },
            new() { Role = "AXLink", SubRole = "dom:19", Title = "Laavan", Description = "/watch?v=2", Enabled = true, Depth = 2, Actions = { "AXPress" } }
        };
        return ObservationIndex.Create(new AccessibilityObservation { Elements = elements }, generation: 1, requestedMax: 80);
    }

    [Fact]
    public void Resolve_WithUniqueDomSubRole_IsUnique_WhileTitleAloneRemainsAmbiguous()
    {
        var obs = DuplicateDomLinks();

        var byDomId = AccessibilityMatcher.Resolve(obs, new SelectorQuery
        {
            Role = "AXLink",
            SubRole = "dom:12",
            TitleEquals = "Laavan",
            RequiredAction = "AXPress"
        });
        Assert.Equal(MatchStatus.Unique, byDomId.Status);
        Assert.Equal(1, byDomId.Target);

        // Non-DOM title-only selector must remain ambiguous (safety preserved).
        var titleOnly = AccessibilityMatcher.Resolve(obs, new SelectorQuery
        {
            Role = "AXLink",
            TitleEquals = "Laavan",
            RequiredAction = "AXPress"
        });
        Assert.Equal(MatchStatus.Ambiguous, titleOnly.Status);
    }

    [Fact]
    public void TryExpandRef_PreservesDomSubRole_AndBuildsWebClickWithExactId()
    {
        var obs = DuplicateDomLinks();
        var action = new NovaAgentAction
        {
            Type = "computer.find_and_press",
            Arguments = { ["ref"] = JsonSerializer.SerializeToElement(2) }
        };

        var err = NovaAgent.TryExpandRef(action, obs);
        Assert.Null(err);
        Assert.Equal("dom:19", action.Arguments["subrole"].GetString());

        var resolution = AccessibilityMatcher.Resolve(obs, SelectorQuery.FromAction(action));
        Assert.Equal(MatchStatus.Unique, resolution.Status);
        Assert.Equal(2, resolution.Target);

        var built = WebDomAdapter.TryBuildWebCommand(action, obs.Elements[resolution.Target], "play Laavan", out var cmd);
        Assert.True(built);
        Assert.Equal("web.click", cmd.Type);
        Assert.Equal("19", cmd.Arguments["id"]);
    }

    [Fact]
    public void TryExpandRef_AllowsUnlabeledComboBoxAndSearchField()
    {
        var obs = ObservationIndex.Create(
            new AccessibilityObservation
            {
                Elements =
                {
                    new AccessibilityElement { Role = "AXWindow", Title = "Browser", Enabled = true, Depth = 0 },
                    new AccessibilityElement { Role = "AXComboBox", Title = "", Description = "", Enabled = true, Depth = 2, Actions = { "AXPress" } },
                    new AccessibilityElement { Role = "AXSearchField", Title = "", Description = "", Enabled = true, Depth = 2, Actions = { "AXPress" } }
                }
            },
            generation: 1,
            requestedMax: 80);

        var comboAction = new NovaAgentAction
        {
            Type = "computer.edit_accessibility_value",
            Arguments = { ["ref"] = JsonSerializer.SerializeToElement(1), ["text"] = JsonSerializer.SerializeToElement("laavan") }
        };
        Assert.Null(NovaAgent.TryExpandRef(comboAction, obs));
        Assert.Equal("AXComboBox", comboAction.Arguments["role"].GetString());

        var searchAction = new NovaAgentAction
        {
            Type = "computer.find_and_press",
            Arguments = { ["ref"] = JsonSerializer.SerializeToElement(2) }
        };
        Assert.Null(NovaAgent.TryExpandRef(searchAction, obs));
        Assert.Equal("AXSearchField", searchAction.Arguments["role"].GetString());
    }
}
