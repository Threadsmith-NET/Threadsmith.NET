namespace Threadsmith.CoreRuntime.Tests.ConversationContext;

using System.Text.Json;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;
using Threadsmith.Persistence;
using Threadsmith.Telemetry;
using Xunit;

/// <summary>Plan 33 conversation archive, provenance, persistence, and tolerance tests.</summary>
public static class Plan33ConversationArchiveTests
{
    /// <summary>Catalog previews exclude receipts and follow the latest retained inline body.</summary>
    [Fact]
    public static async Task CatalogPreviewsStayCurrentThroughUpgradeArchiveAndRetention()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connectionString = $"Data Source=preview-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await new MigrationRunner(connectionString, DefaultMigrations.All.Where(migration => migration.Version < 21)).RunAsync(cancellationToken);
        var sanitizer = new SecretOutputSanitizer();
        var store = new SqliteConversationStore(connectionString, new ArtifactStore(connectionString, Path.GetTempPath(), sanitizer), sanitizer);
        var catalog = new SqliteSessionLifecycleStore(connectionString);
        var session = SessionId.New();
        var origin = DateTimeOffset.UnixEpoch;
        var entry = new SessionCatalogEntry
        {
            SessionId = session,
            RepositoryIdentity = "preview-repository",
            RepositoryDisplayName = "Preview fixture",
            CreatedAt = origin,
            UpdatedAt = origin,
            State = SessionLifecycleState.Idle,
            Preview = "internal receipt",
        };
        var first = CreateMessage(session, RunId.New(), ConversationRole.User, "visible before upgrade") with { OccurredAt = origin };
        var receipt = CreateMessage(session, first.RunId, ConversationRole.Assistant, "internal receipt") with
        {
            OccurredAt = origin,
            Receipt = new ConversationReceiptProvenance(1, session, first.RunId, first.Id),
        };
        await store.ArchiveMessageAsync(first, cancellationToken);
        await store.ArchiveMessageAsync(receipt, cancellationToken);
        await catalog.CreateAsync(entry, new SessionDurableUsage(0, 0, false, false, false), cancellationToken);

        // Upgrade the historical catalog and rebuild its preview from visible archived content.
        await new MigrationRunner(connectionString, DefaultMigrations.All).RunAsync(cancellationToken);
        Assert.Equal(first.Content, await GetListedPreviewAsync());

        // Append out of timestamp order to distinguish sequence-based previews from age-based retention.
        var retained = CreateMessage(session, RunId.New(), ConversationRole.User, "retained preview") with { OccurredAt = origin.AddDays(2) };
        var expired = CreateMessage(session, RunId.New(), ConversationRole.User, "latest by sequence") with { OccurredAt = origin.AddDays(1) };
        await store.ArchiveMessageAsync(retained, cancellationToken);
        await store.ArchiveMessageAsync(expired, cancellationToken);
        var laterReceipt = receipt with
        {
            Id = ConversationMessageId.New(),
            RunId = expired.RunId,
            Receipt = new ConversationReceiptProvenance(1, session, expired.RunId, expired.Id),
        };
        await store.ArchiveMessageAsync(laterReceipt, cancellationToken);
        Assert.Equal(expired.Content, await GetListedPreviewAsync());

        var other = entry with { SessionId = SessionId.New(), RepositoryIdentity = "other", Preview = "unchanged" };
        var otherRun = RunId.New();
        var otherReceipt = receipt with
        {
            SessionId = other.SessionId,
            Id = ConversationMessageId.New(),
            RunId = otherRun,
            Receipt = new ConversationReceiptProvenance(1, other.SessionId, otherRun, ConversationMessageId.New()),
        };
        await store.ArchiveMessageAsync(otherReceipt, cancellationToken);
        await catalog.CreateAsync(other, new SessionDurableUsage(0, 0, false, false, false), cancellationToken);

        // Prune bodies in stages while preserving the unrelated receipt-only catalog entry.
        Assert.Equal(5, await store.RemoveMessageBodiesOlderThanAsync(origin.AddDays(2), cancellationToken));
        Assert.Equal(retained.Content, await GetListedPreviewAsync());
        Assert.Equal(other.Preview, (await catalog.GetAsync(other.SessionId, cancellationToken))?.Preview);
        Assert.Equal(1, await store.RemoveMessageBodiesOlderThanAsync(origin.AddDays(3), cancellationToken));
        Assert.Null(await GetListedPreviewAsync());

        async Task<string?> GetListedPreviewAsync() =>
            Assert.Single(await catalog.ListAsync(entry.RepositoryIdentity, 1, cancellationToken)).Preview;
    }

    private static ConversationMessage CreateMessage(
        SessionId sessionId,
        RunId runId,
        ConversationRole role,
        string content)
    {
        return new ConversationMessage
        {
            Id = ConversationMessageId.New(),
            SessionId = sessionId,
            RunId = runId,
            Sequence = 0,
            Role = role,
            Content = content,
            ContentHash = "pending",
            EstimatedTokens = 1,
            OccurredAt = DateTimeOffset.UtcNow,
        };
    }
}

internal sealed class ConversationFixture : IAsyncDisposable
{
    private readonly string _directory;
    private readonly SqliteConnection _database;

    private ConversationFixture(
        string directory,
        string connectionString,
        ArtifactStore artifacts,
        SqliteConversationStore store,
        SqliteConnection database)
    {
        _directory = directory;
        _database = database;
        ConnectionString = connectionString;
        Artifacts = artifacts;
        Store = store;
    }

    internal string ConnectionString { get; }

    internal string DirectoryPath => _directory;

    internal ArtifactStore Artifacts { get; }

    internal SqliteConversationStore Store { get; }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    internal static async Task<ConversationFixture> CreateAsync(int artifactThreshold = 16_384, bool inMemoryDatabase = false)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), $"threadsmith-m74-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = inMemoryDatabase ? Guid.NewGuid().ToString("N") : Path.Combine(directory, "state.db"),
            Mode = inMemoryDatabase ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString();

        // Keep the isolated database alive across the production store's short-lived connections.
        var database = new SqliteConnection(connectionString);
        try
        {
            await database.OpenAsync(cancellationToken);
            await new MigrationRunner(connectionString, DefaultMigrations.All).RunAsync(cancellationToken);
            var sanitizer = new SecretOutputSanitizer();
            var artifacts = new ArtifactStore(
                connectionString,
                Path.Combine(directory, "artifacts"),
                sanitizer);
            await artifacts.InitializeAsync(cancellationToken);
            var store = new SqliteConversationStore(
                connectionString,
                artifacts,
                sanitizer,
                artifactThresholdCharacters: artifactThreshold);
            return new ConversationFixture(directory, connectionString, artifacts, store, database);
        }
        catch
        {
            await database.DisposeAsync();
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    internal async Task<SqliteConversationStore> ReopenStoreAsync(int artifactThreshold = 16_384)
    {
        var sanitizer = new SecretOutputSanitizer();
        var artifacts = new ArtifactStore(
            ConnectionString,
            Path.Combine(_directory, "artifacts"),
            sanitizer);
        await artifacts.InitializeAsync();
        return new SqliteConversationStore(
            ConnectionString,
            artifacts,
            sanitizer,
            artifactThresholdCharacters: artifactThreshold);
    }

    internal async Task SeedHistoricalMemoryAsync(
        SessionId sessionId,
        IReadOnlyList<ConversationMemoryItem> items,
        ConversationSummarySnapshot summary)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        foreach (var item in items)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO conversation_memory(
                    memory_id, session_id, kind, content, repository_revision,
                    repository_dependent, supersedes_id, validity, created_at, updated_at, schema_version)
                VALUES($id, $session, $kind, $content, $revision, $dependent, NULL, $validity, $created, $updated, $schema);
                """;
            command.Parameters.AddWithValue("$id", item.Id.Value.ToString("D"));
            command.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
            command.Parameters.AddWithValue("$kind", (int)item.Kind);
            command.Parameters.AddWithValue("$content", item.Content);
            command.Parameters.AddWithValue("$revision", (object?)item.RepositoryRevision ?? DBNull.Value);
            command.Parameters.AddWithValue("$dependent", item.RepositoryDependent ? 1 : 0);
            command.Parameters.AddWithValue("$validity", (int)item.Validity);
            command.Parameters.AddWithValue("$created", item.CreatedAt.ToString("O"));
            command.Parameters.AddWithValue("$updated", item.UpdatedAt.ToString("O"));
            command.Parameters.AddWithValue("$schema", item.SchemaVersion);
            await command.ExecuteNonQueryAsync();

            // Persist each provenance category with its own source ordering.
            (string Kind, IEnumerable<string> Ids)[] sources =
            [
                ("message", item.SourceMessageIds.Select(id => id.Value.ToString("D"))),
                ("run", item.SourceRunIds.Select(id => id.Value.ToString("D"))),
                ("evidence", item.SourceEvidenceIds.Select(id => id.Value.ToString("D"))),
                ("artifact", item.SourceArtifactIds),
            ];
            foreach (var source in sources)
            {
                var ordinal = 0;
                foreach (var sourceId in source.Ids)
                {
                    await using var sourceCommand = connection.CreateCommand();
                    sourceCommand.Transaction = transaction;
                    sourceCommand.CommandText = """
                        INSERT INTO conversation_memory_sources(memory_id, source_kind, source_id, ordinal)
                        VALUES($memory, $kind, $source, $ordinal);
                        """;
                    sourceCommand.Parameters.AddWithValue("$memory", item.Id.Value.ToString("D"));
                    sourceCommand.Parameters.AddWithValue("$kind", source.Kind);
                    sourceCommand.Parameters.AddWithValue("$source", sourceId);
                    sourceCommand.Parameters.AddWithValue("$ordinal", ordinal++);
                    await sourceCommand.ExecuteNonQueryAsync();
                }
            }
        }

        // Seed the summary index in the same transaction as its historical memory rows.
        await using var summaryCommand = connection.CreateCommand();
        summaryCommand.Transaction = transaction;
        summaryCommand.CommandText = """
            INSERT INTO conversation_summaries(
                session_id, version, through_message_sequence, repository_revision,
                memory_index_json, created_at, schema_version)
            VALUES($session, $version, $through, $revision, $index, $created, $schema);
            """;
        summaryCommand.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
        summaryCommand.Parameters.AddWithValue("$version", summary.Version);
        summaryCommand.Parameters.AddWithValue("$through", summary.ThroughMessageSequence);
        summaryCommand.Parameters.AddWithValue("$revision", (object?)summary.RepositoryRevision ?? DBNull.Value);
        summaryCommand.Parameters.AddWithValue("$index", JsonSerializer.Serialize(summary.MemoryIdsByKind));
        summaryCommand.Parameters.AddWithValue("$created", summary.CreatedAt.ToString("O"));
        summaryCommand.Parameters.AddWithValue("$schema", summary.SchemaVersion);
        await summaryCommand.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    internal async Task InsertFutureMemoryAsync(SessionId sessionId, int schemaVersion)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO conversation_memory(
                memory_id, session_id, kind, content, repository_revision,
                repository_dependent, supersedes_id, validity, created_at, updated_at, schema_version)
            VALUES($id, $session, 0, 'future', NULL, 0, NULL, 0, $now, $now, $schema);
            """;
        command.Parameters.AddWithValue("$id", ConversationMemoryId.New().Value.ToString("D"));
        command.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$schema", schemaVersion);
        await command.ExecuteNonQueryAsync();
    }
}
