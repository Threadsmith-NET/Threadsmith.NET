namespace Threadsmith.CoreRuntime.Tests.ConversationContext;

using Microsoft.Data.Sqlite;
using Threadsmith.Core;
using Threadsmith.Persistence;
using Xunit;

/// <summary>Checks migration compatibility and independent goal revision ownership in SQLite.</summary>
public static class SessionGoalPersistenceTests
{
    /// <summary>SQLite rejection becomes a safe command failure without clearing accepted state or swallowing cancellation.</summary>
    [Fact]
    public static async Task RejectedGoalWritePreservesStateAndTranslatesStorageFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = $"Data Source=goal-failure-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync(ct);
        await new MigrationRunner(connectionString, DefaultMigrations.All).RunAsync(ct);
        var catalog = new SqliteSessionLifecycleStore(connectionString);
        var session = SessionId.New();
        await catalog.CreateAsync(
            new SessionCatalogEntry
            {
                SessionId = session,
                RepositoryIdentity = "goal-repository",
                RepositoryDisplayName = "Goal fixture",
                CreatedAt = DateTimeOffset.UnixEpoch,
                UpdatedAt = DateTimeOffset.UnixEpoch,
                State = SessionLifecycleState.Idle,
            },
            new SessionDurableUsage(0, 0, false, false, false),
            ct);
        Assert.True(await catalog.TryUpdateGoalAsync(session, 0, "accepted goal", ct));

        // Force an immediate storage failure, not contention against a real-time SQLite busy deadline.
        await using var reject = anchor.CreateCommand();
        reject.CommandText = """
            CREATE TRIGGER reject_goal_write BEFORE UPDATE OF goal_text ON session_catalog
            BEGIN
                SELECT RAISE(ABORT, 'fixture storage failure');
            END;
            """;
        await reject.ExecuteNonQueryAsync(ct);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => catalog.TryUpdateGoalAsync(session, 1, null, ct));

        Assert.Equal("The goal could not be saved. The goal operation was not accepted.", failure.Message);
        Assert.IsType<SqliteException>(failure.InnerException);
        var saved = Assert.IsType<SessionCatalogEntry>(await catalog.GetAsync(session, ct));
        Assert.Equal("accepted goal", saved.Goal);
        Assert.Equal(1, saved.GoalRevision);

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => catalog.TryUpdateGoalAsync(session, 1, null, cancelled.Token));
    }

    /// <summary>Stale lifecycle metadata and assessments cannot undo accepted transitions.</summary>
    [Fact]
    public static async Task UpgradeAndStaleCheckpointsPreserveRevisionOwnedGoals()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = $"Data Source=goals-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync(ct);
        await new MigrationRunner(connectionString, DefaultMigrations.All.Where(migration => migration.Version < 24)).RunAsync(ct);
        var catalog = new SqliteSessionLifecycleStore(connectionString);
        var entry = new SessionCatalogEntry
        {
            SessionId = SessionId.New(),
            RepositoryIdentity = "goal-repository",
            RepositoryDisplayName = "Goal fixture",
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            State = SessionLifecycleState.Idle,
        };
        var usage = new SessionDurableUsage(0, 0, false, false, false);
        await catalog.CreateAsync(entry, usage, ct);

        // Historical sessions start without goals. Each transition has one revision owner.
        await new MigrationRunner(connectionString, DefaultMigrations.All).RunAsync(ct);
        var upgraded = Assert.IsType<SessionCatalogEntry>(await catalog.GetAsync(entry.SessionId, ct));
        Assert.Null(upgraded.Goal);
        Assert.Equal(0, upgraded.GoalRevision);
        Assert.True(await catalog.TryUpdateGoalAsync(entry.SessionId, 0, "first", ct));
        Assert.True(await catalog.TryUpdateGoalAsync(entry.SessionId, 1, "replacement", ct));
        Assert.False(await catalog.TryUpdateGoalAsync(entry.SessionId, 1, null, ct));
        var checkpoint = await catalog.CheckpointAsync(entry, usage, ct);
        Assert.Equal("replacement", checkpoint.Goal);
        Assert.Equal(2, checkpoint.GoalRevision);

        // Completion cannot be undone by a previously captured lifecycle snapshot.
        Assert.True(await catalog.TryUpdateGoalAsync(entry.SessionId, 2, null, ct));
        var saved = await catalog.CheckpointAsync(checkpoint, usage, ct);
        Assert.Null(saved.Goal);
        Assert.Equal(3, saved.GoalRevision);
        var reopened = new SqliteSessionLifecycleStore(connectionString);
        Assert.Null((await reopened.GetAsync(entry.SessionId, ct))?.Goal);
        Assert.False(await reopened.TryUpdateGoalAsync(SessionId.New(), 0, "missing", ct));
    }
}
