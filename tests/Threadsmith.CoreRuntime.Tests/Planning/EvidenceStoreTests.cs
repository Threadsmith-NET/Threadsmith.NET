namespace Threadsmith.CoreRuntime.Tests.Planning;

using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Xunit;

/// <summary>Indexed evidence queries preserve ownership and detached snapshots.</summary>
public static class EvidenceStoreTests
{
    /// <summary>Run selection includes only eligible records in stable order.</summary>
    [Fact]
    public static async Task RunSelectionFiltersBeforeReturningOrderedDetachedEvidence()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var store = new EvidenceStore(events, new PassthroughSanitizer());
        var session = SessionId.New();
        var run = RunId.New();
        var neutral = CreateEvidence(session, null, 1);
        var first = CreateEvidence(session, run, 2);
        var second = CreateEvidence(session, run, 3);
        var otherRun = CreateEvidence(session, RunId.New(), 4);
        var otherSession = CreateEvidence(SessionId.New(), run, 5);
        await store.AddBatchAsync([otherSession, second, otherRun, first, neutral], cancellationToken);

        // Act
        var selected = store.SnapshotForRun(session, run);
        var withoutNeutral = store.SnapshotForRun(session, run, includeRunNeutral: false);
        var detached = selected[1];
        Assert.IsType<string[]>(detached.InvalidationKeys)[0] = "modified";
        Assert.IsType<EvidenceFileDependency[]>(detached.FileDependencies)[0] = new("changed.txt", null);

        // Assert
        Assert.Equal(new[] { neutral.EvidenceId, first.EvidenceId, second.EvidenceId }, selected.Select(item => item.EvidenceId));
        Assert.Equal(new[] { first.EvidenceId, second.EvidenceId }, withoutNeutral.Select(item => item.EvidenceId));
        Assert.Empty(store.SnapshotForRun(SessionId.New(), run));
        var retained = Assert.IsType<Evidence>(await store.FindAsync(session, first.EvidenceId, cancellationToken));
        Assert.Equal("source", Assert.Single(retained.InvalidationKeys));
        Assert.Equal("source.txt", Assert.Single(retained.FileDependencies).Path);
        Assert.Null(await store.FindAsync(otherSession.SessionId, first.EvidenceId, cancellationToken));
    }

    /// <summary>All existing write paths preserve session and run index membership.</summary>
    [Fact]
    public static async Task RunIndexTracksReplacementCopyInvalidationAndRejectedAdmission()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var store = new EvidenceStore(events, new PassthroughSanitizer());
        var session = SessionId.New();
        var run = RunId.New();
        var destination = SessionId.New();
        var original = CreateEvidence(session, run, 1);
        await store.AddAsync(original, cancellationToken);
        await store.CopySessionAsync(session, destination, cancellationToken);

        // Act
        await store.AddAsync(original with { RunId = null }, cancellationToken);
        var rejected = await store.TryAddBatchAsync([original], static () => false, cancellationToken);
        store.QueueInvalidation(session, "source", "Changed", DateTimeOffset.UnixEpoch.AddSeconds(2));
        await store.ApplyInvalidationsAsync(session, cancellationToken);

        // Assert
        Assert.False(rejected);
        Assert.Empty(store.SnapshotForRun(session, run, includeRunNeutral: false));
        Assert.True(Assert.Single(store.SnapshotForRun(session, run)).IsStale);
        var copied = Assert.Single(store.SnapshotForRun(destination, run, includeRunNeutral: false));
        Assert.Equal(destination, copied.SessionId);
        Assert.False(copied.IsStale);
        await store.AddAsync(original, cancellationToken);
        Assert.Single(store.SnapshotForRun(session, run));
        Assert.Single(store.Snapshot(session));
    }

    /// <summary>Rejected metadata prevents page parsing; accepted reads obey the caller's page budget.</summary>
    [Fact]
    public static async Task BoundedRecoveryChecksMetadataBeforeReadingAndPreservesContinuation()
    {
        // Arrange: no subscribers, external sanitizer, deadlines, or filesystem access.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        IEvidenceStore store = new EvidenceStore(events, new PassthroughSanitizer());
        var item = CreateEvidence(SessionId.New(), RunId.New(), 1) with { Content = "alpha\nbeta" };
        await store.AddAsync(item, ct);

        // Act
        var first = await store.ReadPageAsync(
            item.SessionId,
            item.EvidenceId,
            metadata =>
            {
                Assert.Empty(metadata.Content);
                return !metadata.IsStale;
            },
            1,
            null,
            1,
            3,
            ct);
        var firstPage = Assert.IsType<TextEvidenceReadResult>(first?.Page);
        var rest = await store.ReadPageAsync(item.SessionId, item.EvidenceId, metadata => !metadata.IsStale, firstPage.NextLine!.Value, null, firstPage.NextColumn!.Value, 20, ct);

        // Invalidate the item before retrying with a line request that must never be parsed.
        store.QueueInvalidation(item.SessionId, "source", "changed", DateTimeOffset.UnixEpoch.AddSeconds(1));
        await store.ApplyInvalidationsAsync(item.SessionId, ct);
        var stale = await store.ReadPageAsync(item.SessionId, item.EvidenceId, metadata => !metadata.IsStale, 99, null, 1, 20, ct);

        // Assert
        Assert.Equal("alp", firstPage.Content);
        Assert.Equal(item.Content, firstPage.Content + rest?.Page?.Content);
        Assert.Null(rest?.Page?.NextLine);
        Assert.True(stale?.Metadata.IsStale);
        Assert.Null(stale?.Page);
    }

    /// <summary>Stale records leave first; live records use access order, and oversized replacements bypass residency.</summary>
    [Fact]
    public static async Task ResidentLimitsUseStalenessAccessOrderAndReplacementAccounting()
    {
        // Arrange: tiny policy limits exercise overflow without large allocations or I/O.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var store = new EvidenceStore(events, new PassthroughSanitizer(), new() { MaximumItems = 2, MaximumBytes = 8192 });
        var session = SessionId.New();
        var run = RunId.New();
        var first = CreateEvidence(session, run, 1) with { IsStale = true };
        var second = CreateEvidence(session, run, 2);
        var third = CreateEvidence(session, run, 3);
        var fourth = CreateEvidence(session, run, 4);
        await store.AddBatchAsync([first, second], ct);
        Assert.NotNull(await store.FindAsync(session, first.EvidenceId, ct));

        // Act and assert: staleness takes precedence even when the stale record was accessed last.
        await store.AddAsync(third, ct);
        Assert.Null(await store.FindAsync(session, first.EvidenceId, ct));
        Assert.NotNull(await store.FindAsync(session, second.EvidenceId, ct));
        await store.AddAsync(fourth, ct);
        Assert.Null(await store.FindAsync(session, third.EvidenceId, ct));
        Assert.NotNull(await store.FindAsync(session, second.EvidenceId, ct));

        // An oversized replacement removes the old revision without displacing unrelated evidence.
        await store.AddAsync(second with { Content = new string('x', 4096) }, ct);
        Assert.Null(await store.FindAsync(session, second.EvidenceId, ct));
        Assert.Equal(fourth.EvidenceId, Assert.Single(store.Snapshot(session)).EvidenceId);
        await store.AddAsync(first with { IsStale = false }, ct);
        Assert.Equal(2, store.SnapshotForRun(session, run).Count);
        Assert.False(await store.TryAddBatchAsync([third], static () => false, ct));
        Assert.Equal(2, store.Snapshot(session).Count);
    }

    /// <summary>Run release preserves neutral and copied owners; session release clears pending invalidation state.</summary>
    [Fact]
    public static async Task ReleaseUsesOwnershipAndDropsSessionInvalidationState()
    {
        // Arrange: no event subscribers or deadlines run in this fixture.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var store = new EvidenceStore(events, new PassthroughSanitizer());
        var source = SessionId.New();
        var destination = SessionId.New();
        var run = RunId.New();
        var owned = CreateEvidence(source, run, 1);
        var neutral = CreateEvidence(source, null, 2);
        await store.AddBatchAsync([owned, neutral], ct);
        await store.CopySessionAsync(source, destination, ct);
        store.QueueInvalidation(source, "source", "changed", DateTimeOffset.UnixEpoch.AddSeconds(1));

        // Act
        await store.ReleaseRunAsync(source, run, ct);
        Assert.Equal(neutral.EvidenceId, Assert.Single(store.Snapshot(source)).EvidenceId);
        Assert.Equal(2, store.Snapshot(destination).Count);
        await store.ReleaseSessionAsync(source, ct);
        await store.AddAsync(owned, ct);
        Assert.Equal(0, await store.ApplyInvalidationsAsync(source, ct));

        // Assert
        Assert.False(Assert.Single(store.Snapshot(source)).IsStale);
        Assert.Equal(2, store.Snapshot(destination).Count);
    }

    private static Evidence CreateEvidence(SessionId session, RunId? run, int ordinal) => new()
    {
        EvidenceId = new EvidenceId(new Guid(ordinal, 0, 0, new byte[8])),
        SessionId = session,
        RunId = run,
        Content = "Evidence",
        Provenance = new EvidenceProvenance { Source = "test" },
        CollectedAt = DateTimeOffset.UnixEpoch,
        InvalidationKeys = ["source"],
        FileDependencies = [new("source.txt", null)],
    };

    private sealed class PassthroughSanitizer : IOutputSanitizer
    {
        public string Sanitize(string value) => value;
    }
}
