using Nova.Server.AI.Agent.Engine;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

/// <summary>
/// One matching rule for every name: accessibility labels decorate the same entity per control
/// ("Mamma", "Mamma Rossi", "Start voice call with Mamma") and macOS adds invisible bidi marks.
/// Nothing here may depend on a particular app or a particular name.
/// </summary>
public class NameMatcherTests
{
    [Theory]
    [InlineData("Mamma", "Mamma")]
    [InlineData("\u200eMamma", "Mamma")]           // WhatsApp's leading LEFT-TO-RIGHT MARK
    [InlineData("Mamma\u200e", "Mamma")]
    [InlineData("\u202aMamma\u202c", "Mamma")]     // bidi embedding
    [InlineData("Mamma\u00ad", "Mamma")]           // soft hyphen
    [InlineData("MAMMA", "mamma")]
    [InlineData("  Mamma  ", "Mamma")]
    [InlineData("José", "Jose")]
    [InlineData("Zoë", "Zoe")]
    [InlineData("李雷", "李雷")]
    public void TheSameName_MatchesRegardlessOfInvisibleMarksCaseOrDiacritics(string label, string name) =>
        Assert.True(NameMatcher.IsExact(label, name), $"'{label}' should equal '{name}'");

    [Theory]
    [InlineData("Mammarella", "Mamma")]            // no partial-word matches
    [InlineData("Mamma Mia", "Mamma Mia")]         // sanity: multi-word equality still works
    [InlineData("NotMamma", "Mamma")]
    [InlineData("xtest@example.com", "test@example.com")]
    public void WordBoundaries_AreRespected(string label, string name) =>
        Assert.Equal(label == name, NameMatcher.IsExact(label, name));

    [Theory]
    [InlineData("Mamma Rossi", "Mamma")]
    [InlineData("Mamma's iPhone", "Mamma")]
    [InlineData("Alice Smith", "Alice")]
    [InlineData("Alice Smith", "ALICE")]
    public void ALongerSpelling_OfTheNameIsAVariant(string label, string name)
    {
        Assert.True(NameMatcher.IsNameVariant(label, name));
        Assert.False(NameMatcher.IsExact(label, name));
    }

    [Theory]
    [InlineData("Start voice call with Mamma", "Mamma")]
    [InlineData("Chat with Alice", "Alice")]
    [InlineData("给李雷打电话", "李雷")]           // no spaces between CJK words
    public void TheNameInsideALongerPhrase_IsAMentionNotAVariant(string label, string name)
    {
        Assert.True(NameMatcher.Mentions(label, name));
        Assert.False(NameMatcher.IsNameVariant(label, name));
    }

    [Fact]
    public void AnUnrelatedLabel_MatchesNothing()
    {
        Assert.Equal(0, NameMatcher.Rank("Call voicemail", "Mamma"));
        Assert.Equal(0, NameMatcher.Rank("", "Mamma"));
        Assert.Equal(0, NameMatcher.Rank("Mamma", ""));
    }

    [Fact]
    public void BestRank_PrefersTheStrongestLabelField()
    {
        Assert.Equal(3, NameMatcher.BestRank(new[] { "Call Mamma", "Mamma" }, "Mamma"));
        Assert.Equal(2, NameMatcher.BestRank(new[] { "Call Mamma", "Mamma Rossi" }, "Mamma"));
        Assert.Equal(1, NameMatcher.BestRank(new[] { "Start voice call with Mamma" }, "Mamma"));
    }

    [Fact]
    public void BidiMarkedExactName_IsPreferredOverALongerName()
    {
        // A contact list where the exact row carries an invisible bidi mark and a longer row
        // exists too: the longer one must still be recognised as the wrong choice.
        var h = new Harness("ChatApp");
        h.Device.Add("ChatApp", Window("Chat"), Row("\u200eMamma"), Row("Mamma Rossi"));
        h.Device.OnPress = (_, app, el) => { app.Elements.Add(Text("Conversation with " + el.Title, 1)); return PressResult.Ok; };
        h.Ai.IntentResponses.Enqueue(IntentJson.Single("ChatApp", "Select the conversation with Mamma", "open_conversation", new() { ["recipient"] = "Mamma" }));
        h.Ai.Say(Reply.Press("Mamma Rossi"), Reply.Press("\u200eMamma"), Reply.Done("Conversation with"));

        var result = h.Run("Select the conversation with Mamma");

        Assert.True(result.Success, result.Message);
        Assert.Equal("\u200eMamma", h.Device.Log.Single(c => c.Type == "computer.find_and_press").Args["titleEquals"]);
    }
}
