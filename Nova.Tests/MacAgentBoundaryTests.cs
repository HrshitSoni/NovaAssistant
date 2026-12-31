using Nova.MacAgent.Computer.Accessibility;
using Xunit;

namespace Nova.Tests;

/// <summary>Semantics of the Nova.MacAgent result/argument boundary that can be verified without a Mac.</summary>
public class MacAgentBoundaryTests
{
    [Fact]
    public void OpeningAMissingApplication_FailsFastInsteadOfHanging()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var launcher = new Nova.MacAgent.Tools.MacAppLauncher();
        var started = System.Diagnostics.Stopwatch.StartNew();

        var error = Assert.ThrowsAny<Exception>(
            () => launcher.OpenApp("ZzzNotARealApp-" + Guid.NewGuid().ToString("N")));

        started.Stop();
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"launch took {started.Elapsed.TotalSeconds:0.#}s");
        Assert.Contains("ZzzNotARealApp", error.Message);
    }

    [Fact]
    public void PressOutput_FailedAttemptThenSuccess_IsSuccess()
    {
        // A hidden duplicate rejects AXPress and the helper keeps walking; a later match succeeds.
        var output = "{\"success\":false,\"error\":\"cannotComplete\"}\n{\"success\":true,\"error\":\"success\",\"role\":\"AXButton\"}";
        var outcome = AccessibilityResultInterpreter.Interpret(output);
        Assert.True(outcome.Success);
        Assert.Equal(2, outcome.Attempts);
    }

    [Fact]
    public void PressOutput_AllAttemptsFailed_IsFailure()
    {
        var output = "{\"success\":false,\"error\":\"cannotComplete\"}\n{\"success\":false,\"error\":\"No matching accessibility element was pressed.\"}";
        var outcome = AccessibilityResultInterpreter.Interpret(output);
        Assert.False(outcome.Success);
        Assert.Contains("No matching", outcome.Error);
    }

    [Fact]
    public void SetValueOutput_SkippedIsReportedAsNotApplied_AndGarbageIsFailure()
    {
        var skipped = AccessibilityResultInterpreter.Interpret("{\"success\":true,\"applied\":false,\"reason\":\"only_if_empty\"}");
        Assert.True(skipped.Success);
        Assert.False(skipped.Applied);

        Assert.False(AccessibilityResultInterpreter.Interpret("swift: error: no such module").Success);
        Assert.False(AccessibilityResultInterpreter.Interpret("").Success);
        Assert.False(AccessibilityResultInterpreter.Interpret(null).Success);
    }

    [Fact]
    public void ValueSetter_ForwardsTitleEquals_SoAnExactSelectorIsNotWidened()
    {
        var args = new Dictionary<string, string>
        {
            ["app"] = "Mail", ["role"] = "AXTextField", ["titleEquals"] = "To", ["value"] = "x", ["ignored"] = "y"
        };
        var list = MacAccessibilityValueSetter.BuildArgumentList(args);
        Assert.Contains("titleEquals=To", list);
        Assert.Contains("role=AXTextField", list);
        Assert.DoesNotContain(list, a => a.StartsWith("ignored"));
    }
}
