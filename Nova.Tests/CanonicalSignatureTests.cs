using System.Text.Json;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Xunit;

namespace Nova.Tests;

public class CanonicalSignatureTests
{
    private static NovaAgentAction A(string type, params (string Key, string Value)[] args)
    {
        var action = new NovaAgentAction { Type = type };
        foreach (var (key, value) in args) action.Arguments[key] = JsonSerializer.SerializeToElement(value);
        return action;
    }

    [Fact]
    public void SameTarget_ReachedThroughDifferentJsonShapes_HasOneSignature()
    {
        var baseline = ActionCanonicalizer.Signature(A("computer.find_and_press", ("role", "AXButton"), ("titleEquals", "Voice call")));

        // different argument order, casing, extra default/irrelevant arguments, alias command name,
        // and the same text carried by a different selector field
        Assert.Equal(baseline, ActionCanonicalizer.Signature(A("computer.press_accessibility", ("maxDepth", "8"), ("titleContains", "voice CALL"), ("role", "axbutton"), ("action", "AXPress"), ("app", "X"))));
        Assert.Equal(baseline, ActionCanonicalizer.Signature(A("computer.find_and_press", ("descriptionContains", "  Voice   Call "), ("role", "AXButton"))));
    }

    [Fact]
    public void PayloadActions_UseTheirPayloadAsTheTarget()
    {
        // Regression: every computer.type shared one target key, so "type apple" made the later
        // "type apple apple" look like a duplicate and it was never sent.
        var one = A("computer.type", ("text", "apple"));
        var two = A("computer.type", ("text", "apple apple"));

        Assert.NotEqual(ActionCanonicalizer.TargetKey(one, null, -1), ActionCanonicalizer.TargetKey(two, null, -1));
        Assert.Equal(ActionCanonicalizer.TargetKey(one, null, -1), ActionCanonicalizer.TargetKey(one, null, -1));
    }

    [Fact]
    public void DifferentTargetsOrPayloads_HaveDifferentSignatures()
    {
        var call = ActionCanonicalizer.Signature(A("computer.find_and_press", ("role", "AXButton"), ("titleEquals", "Voice call")));
        Assert.NotEqual(call, ActionCanonicalizer.Signature(A("computer.find_and_press", ("role", "AXButton"), ("titleEquals", "Video call"))));
        Assert.NotEqual(call, ActionCanonicalizer.Signature(A("computer.find_and_press", ("role", "AXRow"), ("titleEquals", "Voice call"))));
        Assert.NotEqual(call, ActionCanonicalizer.Signature(A("computer.find_and_press", ("role", "AXButton"), ("titleEquals", "Voice call"), ("action", "AXShowMenu"))));

        // typed text is exact: case matters, surrounding whitespace does not
        Assert.NotEqual(ActionCanonicalizer.Signature(A("computer.type", ("text", "Hello"))), ActionCanonicalizer.Signature(A("computer.type", ("text", "hello"))));
        Assert.Equal(ActionCanonicalizer.Signature(A("computer.type", ("text", "Hello"))), ActionCanonicalizer.Signature(A("computer.type", ("text", " Hello "))));
        Assert.NotEqual(ActionCanonicalizer.Signature(A("computer.scroll", ("amount", "3"))), ActionCanonicalizer.Signature(A("computer.scroll", ("amount", "-3"))));
    }

    [Fact]
    public void KeyAliases_DiacriticsAndEditModes_Canonicalize()
    {
        Assert.Equal(ActionCanonicalizer.Signature(A("computer.press_key", ("key", "return"))), ActionCanonicalizer.Signature(A("computer.press_key", ("key", "Enter"))));
        Assert.Equal(
            ActionCanonicalizer.Signature(A("computer.find_and_press", ("role", "AXRow"), ("titleEquals", "José"))),
            ActionCanonicalizer.Signature(A("computer.find_and_press", ("role", "AXRow"), ("titleEquals", "jose"))));

        // "replace" edit and set-value are the same operation
        Assert.Equal(
            ActionCanonicalizer.Signature(A("computer.set_accessibility_value", ("role", "AXTextField"), ("titleEquals", "To"), ("value", "x"))),
            ActionCanonicalizer.Signature(A("computer.edit_accessibility_value", ("role", "AXTextField"), ("titleEquals", "To"), ("text", "x"), ("mode", "replace"))));
        Assert.NotEqual(
            ActionCanonicalizer.Signature(A("computer.edit_accessibility_value", ("role", "AXTextField"), ("text", "x"), ("mode", "append"))),
            ActionCanonicalizer.Signature(A("computer.edit_accessibility_value", ("role", "AXTextField"), ("text", "x"), ("mode", "replace"))));
    }

    [Fact]
    public void RiskClassification_FlagsSideEffectsGenerically()
    {
        ActionRisk R(NovaAgentAction a) => ActionCanonicalizer.Classify(a);
        Assert.Equal(ActionRisk.NonIdempotent, R(A("computer.find_and_press", ("role", "AXButton"), ("titleEquals", "Voice call"))));
        Assert.Equal(ActionRisk.NonIdempotent, R(A("computer.find_and_press", ("role", "AXButton"), ("descriptionContains", "Send message"))));
        Assert.Equal(ActionRisk.NonIdempotent, R(A("computer.find_and_press", ("role", "AXButton"), ("titleEquals", "Place order")))); // via "order"
        Assert.Equal(ActionRisk.NonIdempotent, R(A("computer.press_key", ("key", "return"))));

        // whole-word match: a "Calls" tab or "Recall" is navigation, not a call
        Assert.Equal(ActionRisk.Interaction, R(A("computer.find_and_press", ("role", "AXTab"), ("titleEquals", "Calls"))));
        Assert.Equal(ActionRisk.Interaction, R(A("computer.find_and_press", ("role", "AXButton"), ("titleEquals", "Recall"))));
        Assert.Equal(ActionRisk.Navigation, R(A("computer.press_key", ("key", "down"))));
        Assert.Equal(ActionRisk.Input, R(A("computer.type", ("text", "hi"))));
    }
}
