namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Models;
using Xunit;

/// <summary>Context diagnostics join existing usage without changing capacity or cumulative accounting.</summary>
public static class ContextUsageProjectionTests
{
    /// <summary>Late observations cannot overwrite the current owner or mutate an open viewer.</summary>
    [Fact]
    public static void ReportsStayWithCapturedInvocationAndOwner()
    {
        // Arrange root and child snapshots with independent usage identities.
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var root = new ModelRequestUsageId(RunId.New(), "conversation", 0, Guid.NewGuid());
        var child = new ModelRequestUsageId(RunId.New(), "delegate-agent", 0, Guid.NewGuid());
        projection.RegisterChild(session, child.RunId);
        projection.ObserveRequest(session, root.RunId, Status(root));
        projection.ObserveRequest(session, child.RunId, Status(child));
        projection.Observe(session, root, new ModelUsage(40, 2));
        var frozen = Assert.IsType<ContextUsageSnapshot>(projection.GetRequestStatus(session)?.ContextUsage);
        var next = root with { Round = 1, InvocationId = Guid.NewGuid() };
        projection.ObserveRequest(session, next.RunId, Status(next));

        // Act: complete a child and replace the old root report after the next preparation.
        projection.Observe(session, child, new ModelUsage(30, 1));
        projection.Observe(session, root, new ModelUsage(45, 2));
        projection.Observe(SessionId.New(), next, new ModelUsage(99, 1));

        // Assert: neither a late report, another owner nor another session supplies the new input count.
        var pending = Assert.IsType<ContextUsageSnapshot>(projection.GetRequestStatus(session)?.ContextUsage);
        Assert.Equal(next.InvocationId, pending.InvocationId);
        Assert.False(pending.HasUsageObservation);
        Assert.Null(pending.ObservedInputTokens);
        Assert.Equal(40, frozen.ObservedInputTokens);
        Assert.Equal(30, projection.GetRequestStatus(session, child.RunId)?.ContextUsage?.ObservedInputTokens);

        // Complete the current request and check cumulative accounting.
        projection.Observe(session, next, new ModelUsage(50, 3));
        var completed = Assert.IsType<AgentRequestStatus>(projection.GetRequestStatus(session));
        Assert.Equal(50, completed.ContextUsage?.ObservedInputTokens);
        Assert.Same(completed, projection.GetRequestStatus(session));
        Assert.Equal(100, completed.ContextTokens);
        Assert.Equal(100, completed.ContextUsage?.InputTokens);
        Assert.Equal(125, projection.GetSnapshot(session).InputTokens);
    }

    /// <summary>Each identity field independently prevents an incorrect usage match.</summary>
    [Fact]
    public static void FullRequestIdentityIsRequired()
    {
        // Arrange a captured request and reports that each differ in one identity field.
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var id = new ModelRequestUsageId(RunId.New(), "conversation", 2, Guid.NewGuid());
        projection.ObserveRequest(session, id.RunId, Status(id));
        ModelRequestUsageId[] otherRequests =
        [
            id with { RunId = RunId.New() },
            id with { Stage = "active-turn-compaction" },
            id with { Round = 3 },
            id with { InvocationId = Guid.NewGuid() },
        ];

        // Act and assert: no partial identity match can supply a provider input count.
        foreach (var other in otherRequests)
        {
            projection.Observe(session, other, new ModelUsage(40, 1));
            var context = Assert.IsType<ContextUsageSnapshot>(projection.GetRequestStatus(session)?.ContextUsage);
            Assert.False(context.HasUsageObservation);
            Assert.Null(context.ObservedInputTokens);
        }
    }

    /// <summary>Missing, estimated and zero usage are different observations.</summary>
    [Fact]
    public static void MissingAndEstimatedUsageRemainDistinctAndReplaceable()
    {
        // Arrange without clocks or provider calls.
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var id = new ModelRequestUsageId(RunId.New(), "conversation", 0, Guid.NewGuid());
        projection.ObserveRequest(session, id.RunId, Status(id));
        var pending = Assert.IsType<ContextUsageSnapshot>(projection.GetRequestStatus(session)?.ContextUsage);

        // Act: replace missing usage with an estimate and then a valid zero provider report.
        projection.ObserveMissing(session, id);
        var missing = Assert.IsType<ContextUsageSnapshot>(projection.GetRequestStatus(session)?.ContextUsage);
        projection.Observe(session, id, new ModelUsage(70, 5, IsEstimate: true));
        var estimated = Assert.IsType<ContextUsageSnapshot>(projection.GetRequestStatus(session)?.ContextUsage);
        projection.Observe(session, id, new ModelUsage(0, 2));
        projection.Observe(session, id, new ModelUsage(0, 2));
        var reported = Assert.IsType<ContextUsageSnapshot>(projection.GetRequestStatus(session)?.ContextUsage);

        // Assert detached states and unchanged deduplication semantics.
        Assert.False(pending.HasUsageObservation);
        Assert.True(missing.HasUsageObservation);
        Assert.Null(missing.ObservedInputTokens);
        Assert.False(missing.UsageIsEstimate);
        Assert.Equal(70, estimated.ObservedInputTokens);
        Assert.True(estimated.UsageIsEstimate);
        Assert.Equal(0, reported.ObservedInputTokens);
        Assert.True(reported.HasUsageObservation);
        Assert.False(reported.UsageIsEstimate);
        Assert.Equal(100, reported.InputTokens);
        Assert.Equal(0, projection.GetSnapshot(session).InputTokens);
        Assert.Equal(2, projection.GetSnapshot(session).OutputTokens);
        Assert.False(projection.GetSnapshot(session).HasUnknownUsage);
    }

    /// <summary>Retirement and restore cannot resurrect request detail from counters.</summary>
    [Fact]
    public static void EarlierUsageIsJoinedWithoutRestoringRetiredDetail()
    {
        // Arrange a completed child before its request detail is published.
        var projection = new SessionUsageProjection();
        var session = SessionId.New();
        var id = new ModelRequestUsageId(RunId.New(), "delegate-agent", 0, Guid.NewGuid());
        projection.RegisterChild(session, id.RunId);
        projection.Observe(session, id, new ModelUsage(40, 2));
        projection.ObserveRequest(session, id.RunId, Status(id));
        Assert.Equal(40, projection.GetRequestStatus(session, id.RunId)?.ContextUsage?.ObservedInputTokens);

        // Act and assert: late corrections preserve totals, not retired or restored detail.
        projection.RetireRequestStatus(session, id.RunId);
        projection.Observe(session, id, new ModelUsage(45, 2));
        Assert.Null(projection.GetRequestStatus(session, id.RunId));
        projection.Restore(session, projection.GetDurableSnapshot(session));
        Assert.Null(projection.GetRequestStatus(session));
        Assert.Null(projection.GetRequestStatus(session, id.RunId));
        Assert.Equal(45, projection.GetSnapshot(session).InputTokens);
    }

    private static AgentRequestStatus Status(ModelRequestUsageId id)
    {
        // Build request detail with the same complete usage identity.
        return new(null, ReasoningLevel.Low, 100, 1000, 1)
        {
            ContextUsage = new ContextUsageSnapshot
            {
                RunId = id.RunId,
                InvocationId = id.InvocationId,
                Stage = id.Stage,
                Round = id.Round,
                CapturedAt = DateTimeOffset.UnixEpoch,
                InputTokens = 100,
                EstimationBasis = "Test estimate.",
                Components = [new("input", "Conversation", "User", "Messages", 100)],
            },
        };
    }
}
