namespace Threadsmith.ModelTooling.Tests.PersistenceMcpHardening;

using Microsoft.Data.Sqlite;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Persistence;
using Xunit;

/// <summary>Small SQLite/filesystem contract tests; each case owns its database and body directory.</summary>
[Trait("Category", "Integration")]
public static class EvidenceArchiveBackendTests
{
    /// <summary>Staged revisions are hidden until activation and cannot recover obsolete content afterward.</summary>
    [Fact]
    public static async Task StagingIsInvisibleAndActivationReplacesExactRevision()
    {
        // Arrange: no pooling, shared database, background work, or wall-clock deadlines.
        var ct = TestContext.Current.CancellationToken;
        using var directory = DirectoryFixture.Create();
        var archive = CreateArchive(directory.Path);
        var item = CreateWrite(SessionId.New(), "first\nsecond\nthird");

        var stage = await archive.StageEvidenceAsync([item], ct);
        Assert.Null(await archive.FindEvidenceAsync(item.SessionId, item.EvidenceId, ct));
        Assert.Empty(await archive.QueryEvidenceAsync(new(item.SessionId, AllRuns: true), cancellationToken: ct));
        await archive.ActivateEvidenceAsync(stage, ct);
        var original = Assert.IsType<EvidenceArchiveRecord>(await archive.FindEvidenceAsync(item.SessionId, item.EvidenceId, ct));
        Assert.Equal(original, Assert.Single(await archive.QueryEvidenceAsync(new(item.SessionId, AllRuns: true), cancellationToken: ct)));
        var page = Assert.IsType<TextEvidenceReadResult>(await archive.ReadEvidencePageAsync(original, 2, 2, 1, cancellationToken: ct));
        Assert.Equal("second", page.Content);

        // The old revision remains available until replacement activation.
        var replacement = item with { Content = "replacement" };
        var replacementStage = await archive.StageEvidenceAsync([replacement], ct);
        Assert.Equal(original, await archive.FindEvidenceAsync(item.SessionId, item.EvidenceId, ct));
        await archive.ActivateEvidenceAsync(replacementStage, ct);
        Assert.Null(await archive.ReadEvidencePageAsync(original, 1, null, 1, cancellationToken: ct));
        var current = Assert.IsType<EvidenceArchiveRecord>(await archive.FindEvidenceAsync(item.SessionId, item.EvidenceId, ct));
        Assert.Equal(replacement.Content, (await archive.ReadEvidencePageAsync(current, 1, null, 1, cancellationToken: ct))?.Content);
    }

    /// <summary>Per-item metadata rejection does not disable recovery of unrelated archived evidence.</summary>
    [Fact]
    public static async Task UnavailableMetadataReplacementDoesNotDisableUnrelatedStoreRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        using var directory = DirectoryFixture.Create();
        var archive = CreateArchive(directory.Path);
        await using var events = new DomainEventStream();
        var store = new EvidenceStore(events, new PassthroughSanitizer(), new() { MaximumItems = 1 }, archive);
        var original = new Evidence
        {
            SessionId = SessionId.New(),
            EvidenceId = EvidenceId.New(),
            RunId = RunId.New(),
            Content = "original",
            Provenance = new() { Source = "test" },
            CollectedAt = DateTimeOffset.UnixEpoch,
        };
        var unrelated = original with
        {
            EvidenceId = EvidenceId.New(),
            Content = "unrelated",
            FileDependencies = [new("unrelated.cs", "hash")],
        };
        await store.AddBatchAsync([original, unrelated], ct);
        var oldDescriptor = Assert.IsType<EvidenceArchiveRecord>(await archive.FindEvidenceAsync(original.SessionId, original.EvidenceId, ct));

        // Admission-valid metadata exceeds only the archive's per-item 256 KiB limit.
        var oversized = original with { Provenance = new() { Source = new string('x', (256 * 1024) + 1) } };
        await store.AddAsync(oversized, ct);
        Assert.False((await store.FindMetadataAsync(unrelated.SessionId, unrelated.EvidenceId, ct))?.IsStale);
        await store.ReleaseRunAsync(original.SessionId, original.RunId.Value, ct);

        Assert.Null(await store.FindAsync(original.SessionId, original.EvidenceId, ct));
        Assert.Null(await archive.ReadEvidencePageAsync(oldDescriptor, 1, null, 1, cancellationToken: ct));
        Assert.Equal(unrelated.Content, (await store.FindAsync(unrelated.SessionId, unrelated.EvidenceId, ct))?.Content);
        var retained = Assert.IsType<EvidenceArchiveRecord>(await archive.FindEvidenceAsync(unrelated.SessionId, unrelated.EvidenceId, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => archive.UpdateEvidenceMetadataAsync(unrelated.SessionId, unrelated.EvidenceId, oversized.Provenance.Source, ct));
        Assert.Equal(retained, await archive.FindEvidenceAsync(unrelated.SessionId, unrelated.EvidenceId, ct));
    }

    /// <summary>Removing one session association cannot delete a body still owned by another session.</summary>
    [Fact]
    public static async Task ReleasingAssociationPreservesSeparatelyOwnedSharedBody()
    {
        var ct = TestContext.Current.CancellationToken;
        using var directory = DirectoryFixture.Create();
        var archive = CreateArchive(directory.Path);
        var first = CreateWrite(SessionId.New(), "alpha\nbeta\ngamma");
        var second = first with { SessionId = SessionId.New(), EvidenceId = EvidenceId.New() };
        await archive.ActivateEvidenceAsync(await archive.StageEvidenceAsync([first, second], ct), ct);
        var firstRecord = Assert.IsType<EvidenceArchiveRecord>(await archive.FindEvidenceAsync(first.SessionId, first.EvidenceId, ct));
        var secondRecord = Assert.IsType<EvidenceArchiveRecord>(await archive.FindEvidenceAsync(second.SessionId, second.EvidenceId, ct));
        Assert.Equal(firstRecord.ContentHash, secondRecord.ContentHash);

        await archive.ReleaseEvidenceSessionAsync(first.SessionId, ct);

        Assert.Null(await archive.FindEvidenceAsync(first.SessionId, first.EvidenceId, ct));
        Assert.False(await archive.DeleteAsync(firstRecord.ContentHash, ct));
        Assert.Equal("beta", (await archive.ReadEvidencePageAsync(secondRecord, 2, 2, 1, cancellationToken: ct))?.Content);

        // Release the final owner before checking that the shared body can be deleted.
        await archive.ReleaseEvidenceSessionAsync(second.SessionId, ct);
        Assert.True(await archive.DeleteAsync(secondRecord.ContentHash, ct));
    }

    private static ArtifactStore CreateArchive(string root)
    {
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "archive.db"),
            Pooling = false,
        };
        return new(connection.ToString(), Path.Combine(root, "bodies"), new PassthroughSanitizer(), new FixedTimeProvider(DateTimeOffset.UnixEpoch));
    }

    private static EvidenceArchiveWrite CreateWrite(SessionId session, string content) =>
        new(session, EvidenceId.New(), RunId.New(), "{}", content, false, 1, DateTimeOffset.UnixEpoch);

    private sealed class PassthroughSanitizer : IOutputSanitizer
    {
        public string Sanitize(string value) => value;
    }
}
