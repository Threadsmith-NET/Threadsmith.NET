namespace Threadsmith.CoreRuntime.Tests.SessionStatus;

using Threadsmith.Core;
using Threadsmith.Models;
using Xunit;

/// <summary>Regression checks for agent usage tests.</summary>
public static class AgentUsageTests
{
    /// <summary>Latest per-request counters are isolated by owner and missing reports never reuse earlier cache observations.</summary>
    [Fact]
    public static void LatestRequestRetainsIdentityAndMissingCounters()
    {
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var root = RunId.New();
        var child = RunId.New();
        projection.RegisterChild(session, child);
        var rootId = new ModelRequestUsageId(root, "conversation", 0, Guid.NewGuid());
        var childId = new ModelRequestUsageId(child, "delegate-agent", 0, Guid.NewGuid());
        var reported = new ModelUsage(1000, 20, Cache: new ModelCacheUsage
        {
            Availability = CacheUsageAvailability.Reported,
            CacheReadTokens = 800,
            CacheWriteTokens = 200,
            ReadInputSemantics = CacheReadInputSemantics.IncludedInInput,
        });
        projection.Observe(session, rootId, reported);
        projection.Observe(session, childId, reported with { InputTokens = 2000 });
        Assert.Equal(80, projection.GetOwnerSnapshot(session).LatestRequest?.CacheHitPercentage);
        Assert.Equal(40, projection.GetOwnerSnapshot(session, child).LatestRequest?.CacheHitPercentage);
        Assert.Equal(rootId, projection.GetOwnerSnapshot(session).LatestRequest?.RequestId);

        // Replace the latest request without carrying forward its earlier cache report.
        var nextId = rootId with { Round = 1, InvocationId = Guid.NewGuid() };
        projection.Observe(session, nextId, new ModelUsage(1200, 5));
        Assert.Null(projection.GetOwnerSnapshot(session).LatestRequest?.CacheHitPercentage);
        Assert.Equal(800, projection.GetOwnerSnapshot(session).CachedInputTokens);
        projection.ObserveMissing(session, nextId);
        Assert.Null(projection.GetOwnerSnapshot(session).LatestRequest?.Usage);
        projection.Observe(session, nextId, reported);
        projection.Observe(session, nextId, reported);
        Assert.Equal(2000, projection.GetOwnerSnapshot(session).InputTokens);
        Assert.Equal(1600, projection.GetOwnerSnapshot(session).CachedInputTokens);

        // Restore durable totals without retaining request-local status.
        projection.Restore(session, projection.GetDurableSnapshot(session));
        Assert.Null(projection.GetOwnerSnapshot(session).LatestRequest);
    }

    /// <summary>Verifies root and children reuse deduplicated usage without changing session totals.</summary>
    [Fact]
    public static void RootAndChildrenReuseDeduplicatedUsageWithoutChangingSessionTotals()
    {
        var usage = new SessionUsageProjection();
        var session = SessionId.New();
        var root = RunId.New();
        var child = RunId.New();
        usage.RegisterChild(session, child);
        var childRequest = new ModelRequestUsageId(child, "delegate-agent", 0, Guid.NewGuid());
        usage.Observe(session, new(root, "mutation", 0, Guid.NewGuid()), new ModelUsage(10, 2));
        usage.Observe(session, childRequest, new ModelUsage(5, 1));
        usage.Observe(session, childRequest, new ModelUsage(7, 3));
        usage.ObserveMissing(session, new(child, "compaction", 0, Guid.NewGuid()));
        Assert.Equal(10, usage.GetOwnerSnapshot(session).InputTokens);
        Assert.Equal(7, usage.GetOwnerSnapshot(session, child).InputTokens);
        Assert.True(usage.GetOwnerSnapshot(session, child).HasUnknownUsage);
        Assert.Equal(17, usage.GetSnapshot(session).InputTokens);
        Assert.Equal(5, usage.GetSnapshot(session).OutputTokens);
        usage.RetireRequestStatus(session, child);
        Assert.Equal(17, usage.GetSnapshot(session).InputTokens);
        Assert.Equal(10, usage.GetOwnerSnapshot(session).InputTokens);
    }

    /// <summary>Breakdowns are deduplicated by request and hidden whenever a contributing request is unknown.</summary>
    [Fact]
    public static void ReasoningBreakdownsRemainCompleteAndNeverIncreaseTotals()
    {
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var root = RunId.New();
        var child = RunId.New();
        projection.RegisterChild(session, child);
        var first = new ModelRequestUsageId(root, "conversation", 0, Guid.NewGuid());
        var second = first with { Round = 1, InvocationId = Guid.NewGuid() };
        var usage = new ModelUsage(100, 10) { ReasoningTokens = 7 };
        Assert.Null(projection.GetSnapshot(session).ReasoningTokens);
        projection.Observe(session, first, usage);
        projection.Observe(session, first, usage);
        Assert.Equal(7, projection.GetOwnerSnapshot(session).ReasoningTokens);
        Assert.Equal(110, projection.GetSnapshot(session).TotalTokens);
        projection.Observe(session, second, usage with { ReasoningTokens = 0 });
        Assert.Equal(7, projection.GetOwnerSnapshot(session).ReasoningTokens);
        Assert.Equal(0, projection.GetOwnerSnapshot(session).LatestRequest?.Usage?.ReasoningTokens);
        projection.Observe(session, second, usage with { ReasoningTokens = null });
        Assert.Null(projection.GetOwnerSnapshot(session).ReasoningTokens);
        projection.Observe(session, second, usage);
        Assert.Equal(14, projection.GetSnapshot(session).ReasoningTokens);

        // Check missing request and child metadata independently of complete root observations.
        projection.ObserveMissing(session, second);
        Assert.Null(projection.GetSnapshot(session).ReasoningTokens);
        projection.Observe(session, second, usage);
        projection.Observe(session, new(child, "delegate-agent", 0, Guid.NewGuid()), new ModelUsage(20, 2));
        Assert.Null(projection.GetSnapshot(session).ReasoningTokens);
        Assert.Null(projection.GetOwnerSnapshot(session, child).ReasoningTokens);
        Assert.Equal(14, projection.GetOwnerSnapshot(session).ReasoningTokens);
        Assert.Equal(242, projection.GetSnapshot(session).TotalTokens);

        // Restore durable totals without reconstructing inherited reasoning detail.
        projection.Restore(session, projection.GetDurableSnapshot(session));
        projection.Observe(session, second with { InvocationId = Guid.NewGuid() }, usage);
        Assert.Null(projection.GetSnapshot(session).ReasoningTokens);
        Assert.Equal(7, projection.GetOwnerSnapshot(session).ReasoningTokens);
    }

    /// <summary>Replacement recovers from saturation and incomplete usage without losing deduplication.</summary>
    [Fact]
    public static void ReplacementRecoversCompleteTotals()
    {
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var run = RunId.New();
        var first = new ModelRequestUsageId(run, "conversation", 0, Guid.NewGuid());
        var second = first with { Round = 1, InvocationId = Guid.NewGuid() };
        var complete = new ModelUsage(10, 4) { ReportedCost = 3, ReasoningTokens = 2 };
        projection.Observe(session, first, complete);
        projection.Observe(session, second, complete with { InputTokens = long.MaxValue, ReportedCost = decimal.MaxValue });
        Assert.Equal(long.MaxValue, projection.GetSnapshot(session).InputTokens);
        Assert.Null(projection.GetSnapshot(session).ReportedCost);
        projection.ObserveMissing(session, second);
        Assert.True(projection.GetSnapshot(session).HasUnknownUsage);
        projection.Observe(session, second, complete);
        projection.Observe(session, second, complete);

        var sessionTotal = projection.GetSnapshot(session);
        var ownerTotal = projection.GetOwnerSnapshot(session);
        Assert.Equal(20, sessionTotal.InputTokens);
        Assert.Equal(8, ownerTotal.OutputTokens);
        Assert.Equal(6, sessionTotal.ReportedCost);
        Assert.Equal(4, ownerTotal.ReasoningTokens);
        Assert.False(sessionTotal.HasUnknownUsage);
    }

    /// <summary>Late ownership registration and restore keep owner and session totals distinct.</summary>
    [Fact]
    public static void LateChildRegistrationAndRestorePreserveOwnership()
    {
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var root = RunId.New();
        var child = RunId.New();
        projection.Observe(session, new(root, "root", 0, Guid.NewGuid()), new ModelUsage(5, 1));
        projection.Observe(session, new(child, "child", 0, Guid.NewGuid()), new ModelUsage(7, 2));
        Assert.Equal(12, projection.GetOwnerSnapshot(session).InputTokens);
        Assert.Equal(7, projection.GetOwnerSnapshot(session, child).InputTokens);

        // Register ownership late without changing the session's aggregate usage.
        projection.RegisterChild(session, child);
        projection.RegisterChild(session, child);
        Assert.Equal(5, projection.GetOwnerSnapshot(session).InputTokens);
        Assert.Equal(12, projection.GetSnapshot(session).InputTokens);

        // Restore aggregate totals before observing fresh owner-local usage.
        projection.Restore(session, new SessionDurableUsage(30, 4, false, false, true, 1, 2));
        Assert.False(projection.GetOwnerSnapshot(session).HasObservation);
        projection.Observe(session, new(root, "after", 0, Guid.NewGuid()), new ModelUsage(2, 1) { ReasoningTokens = 1 });
        Assert.Equal(32, projection.GetSnapshot(session).InputTokens);
        Assert.Null(projection.GetSnapshot(session).ReasoningTokens);
        Assert.Equal(2, projection.GetOwnerSnapshot(session).InputTokens);
        Assert.Equal(1, projection.GetOwnerSnapshot(session).ReasoningTokens);
        Assert.Equal(1, projection.GetDurableSnapshot(session).InheritedInputTokens);
    }

    /// <summary>Verifies context reflects latest request and explicit owner.</summary>
    [Fact]
    public static void ContextReflectsLatestRequestAndExplicitOwner()
    {
        var usage = new SessionUsageProjection();
        var session = SessionId.New();
        var root = RunId.New();
        var child = RunId.New();
        usage.RegisterChild(session, child);
        usage.ObserveRequest(session, root, new(null, ReasoningLevel.Low, 1000, 8000, 1));
        usage.ObserveRequest(session, child, new(null, ReasoningLevel.High, 7000, 16000, 2));
        usage.ObserveRequest(session, root, new(null, ReasoningLevel.Medium, 200, 8000, 3));
        Assert.Equal(200, usage.GetRequestStatus(session)!.ContextTokens);
        Assert.Equal(7000, usage.GetRequestStatus(session, child)!.ContextTokens);
        Assert.False(usage.GetSnapshot(session).HasObservation);
    }
}
