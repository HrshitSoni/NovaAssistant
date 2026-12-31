using Nova.Server.AI.Agent;
using Xunit;

namespace Nova.Tests;

public class StableObservationTests
{
    [Fact]
    public async Task WaitUntilStable_ReturnsEarlyOnceTwoConsecutiveFingerprintsMatch()
    {
        var now = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        var sequence = new Queue<string>(new[] { "fp-1", "fp-2", "fp-2", "fp-3" });
        var delays = 0;

        var polls = await NovaAgent.WaitUntilStableAsync(
            () => Task.FromResult(sequence.Dequeue()),
            () => false,
            () => now,
            (span, _) => { delays++; now += span; return Task.CompletedTask; },
            timeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(100),
            CancellationToken.None);

        Assert.Equal(3, polls);
        Assert.Equal(2, delays);
    }

    [Fact]
    public async Task WaitUntilStable_StopsCleanlyAtTimeoutWhenFingerprintNeverStabilizes()
    {
        var now = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        var counter = 0;

        var polls = await NovaAgent.WaitUntilStableAsync(
            () => Task.FromResult($"fp-{++counter}"),
            () => false,
            () => now,
            (span, _) => { now += span; return Task.CompletedTask; },
            timeout: TimeSpan.FromMilliseconds(350),
            pollInterval: TimeSpan.FromMilliseconds(100),
            CancellationToken.None);

        Assert.Equal(5, polls);
    }
}
