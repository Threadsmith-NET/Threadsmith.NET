namespace Threadsmith.CoreRuntime.Tests.Planning;

using Threadsmith.Context;
using Threadsmith.Execution;
using Xunit;

/// <summary>Optional summary economics and hard admission are independent.</summary>
public static class ActiveTurnPressureTests
{
    /// <summary>Rearming respects the ordinary floor and the last accepted replacement.</summary>
    [Fact]
    public static void OptionalSummariesRearmOnlyAfterGrowthAndRequireNetSavings()
    {
        // Model a successful replacement that left pressure above the original target.
        var policy = new ActiveTurnCompactionPolicy();
        var deferred = ActiveTurnPressure.Assess(policy, 100_000, 90_000, 80_999, 76_000, false, false);
        var ready = ActiveTurnPressure.Assess(policy, 100_000, 90_000, 81_000, 76_000, false, false);
        var deepCut = ActiveTurnPressure.Assess(policy, 100_000, 90_000, 74_999, 40_000, false, false);

        // Do not rearm early or lower the ordinary trigger after a larger reduction.
        Assert.False(deferred.HasContextPressure);
        Assert.True(ready.HasContextPressure);
        Assert.Equal(75_000, deepCut.TargetTokens);
        Assert.False(deepCut.HasContextPressure);
        Assert.False(ready.Accepts(1_999, 78_000));
        Assert.False(ready.Accepts(3_000, 79_001));
        Assert.True(ready.Accepts(2_000, 79_000));
    }

    /// <summary>Required compaction can use a small reduction but never a non-saving rewrite.</summary>
    [Theory]
    [InlineData(100_001, false, false)]
    [InlineData(90_000, true, false)]
    [InlineData(90_000, false, true)]
    public static void HardLimitsBypassOptionalSavingsAndGrowth(int wire, bool retention, bool budget)
    {
        var assessment = ActiveTurnPressure.Assess(new(), 100_000, wire, 10_000, 90_000, retention, budget);

        Assert.True(assessment.IsRequired);
        Assert.True(assessment.HasContextPressure || budget);
        Assert.True(assessment.Accepts(1, 10_010));
        Assert.False(assessment.Accepts(0, 9_000));
    }

    /// <summary>Child triggers and eligible activity use the child's own tuning.</summary>
    [Fact]
    public static void SmallPrefixesAvoidProviderCallsEvenAboveAnAbsoluteChildTrigger()
    {
        // The child's independent optional trigger and minimum override the main defaults.
        var child = new ChildAgentCompactionOptions { TriggerTokens = 5000, TriggerPercent = 0, MinimumSavingsTokens = 300 };
        var group = new ActiveTurnContinuationGroup
        {
            Sequence = 1,
            CompletedModelRound = 1,
            EstimatedTokens = 299,
            Messages = [],
            Sources = [],
            FilesRead = [],
            FilesChanged = [],
        };

        // Use pressure, not conservative capacity occupancy, for the absolute trigger.
        var below = ActiveTurnPressure.Assess(child.Summary, 100_000, 90_000, 4999, null, false, false, child);
        var due = ActiveTurnPressure.Assess(child.Summary, 100_000, 90_000, 5000, null, false, false, child);

        // Assert that only sufficient eligible activity permits a summary.
        Assert.False(below.HasContextPressure);
        Assert.True(due.HasContextPressure);
        Assert.False(due.CanSummarize([group], null));
        Assert.True(due.CanSummarize([group, group with { Sequence = 2 }], null));
    }
}
