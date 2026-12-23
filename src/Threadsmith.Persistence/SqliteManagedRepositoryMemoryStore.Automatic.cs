namespace Threadsmith.Persistence;

using System.Globalization;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;

/// <content>Append-only history uses the same storage mechanics as curated memory in separate tables.</content>
public sealed partial class SqliteManagedRepositoryMemoryStore : IAutomaticMemoryStore
{
    private DateTimeOffset? _automaticCutoff;

    /// <inheritdoc />
    public object RevisionScope { get; private init; } = new();

    /// <inheritdoc />
    public Task<bool> AppendAsync(AutomaticTurnSummary summary, TextEmbeddingResult embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embedding);

        // The interface does not carry model identity. Never claim compatibility with a known space.
        var unknownModel = new TextEmbeddingModelDescriptor("automatic-memory:unknown-space", embedding.Vector.Length, 256);
        return AppendAsync(summary, unknownModel, embedding, cancellationToken);
    }

    /// <summary>Appends a summary with an explicit embedding space, avoiding a first-recall rebuild.</summary>
    public async Task<bool> AppendAsync(AutomaticTurnSummary summary, TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding, CancellationToken cancellationToken = default)
    {
        EnsureOrdinaryStore();
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary.TurnId);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary.ModelProfileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary.PromptVersion);
        var write = new RepositoryMemoryWrite
        {
            Text = summary.Summary,
            Kind = summary.Kind,
            Concepts = summary.Concepts,
            Origin = RepositoryMemoryOrigin.Model,
            SourceSessionId = summary.SessionId,
        };
        ValidateWrite(summary.RepositoryIdentity, write, model, embedding, new RepositoryMemoryOptions());
        ArgumentOutOfRangeException.ThrowIfGreaterThan(embedding.InputTokenCount, 256);
        cancellationToken.ThrowIfCancellationRequested();

        // Serialize the clear fence, turn identity check, and insertion in one write transaction.
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        const string findTurn = """
            SELECT 1 FROM automatic_memory_repositories
            WHERE repository_identity = $repo AND cleared_through_utc_ticks >= $completed
            UNION ALL
            SELECT 1 FROM automatic_turn_provenance WHERE repository_identity = $repo AND turn_id = $turn;
            """;
        await using var command = CreateCommand(connection, transaction, findTurn, summary.RepositoryIdentity);
        command.Parameters.AddWithValue("$completed", summary.CompletedUtc.UtcTicks);
        command.Parameters.AddWithValue("$turn", summary.TurnId);
        if (await command.ExecuteScalarAsync(cancellationToken) is not null)
        {
            return false;
        }

        // CreatedAt is completion time for shared chronological retrieval; UpdatedAt is persistence time.
        var entry = CreateEntry(summary.RepositoryIdentity, RepositoryMemoryId.New(), write, ComputeHash(write.Text), summary.CompletedUtc.ToUniversalTime(), _timeProvider.GetUtcNow(), 1, model, embedding);
        await InsertEntryAsync(connection, transaction, entry, automatic: true, cancellationToken: cancellationToken);
        command.CommandText = """
            INSERT INTO automatic_turn_provenance(repository_identity, memory_id, turn_id, model_profile_id, prompt_version)
            VALUES($repo, $id, $turn, $profile, $prompt);
            """;
        command.Parameters.AddWithValue("$id", entry.Id.Value.ToString());
        command.Parameters.AddWithValue("$profile", summary.ModelProfileId);
        command.Parameters.AddWithValue("$prompt", summary.PromptVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AdvanceRevisionAsync(connection, transaction, summary.RepositoryIdentity, true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task DeleteBeforeAsync(string repositoryIdentity, DateTimeOffset? cutoff, CancellationToken cancellationToken = default)
    {
        EnsureOrdinaryStore();
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);

        // FTS deletion and foreign-key cascades remove derived data in the same transaction.
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        const string delete = "DELETE FROM automatic_memories WHERE repository_identity = $repo AND ($cutoff IS NULL OR created_at < $cutoff);";
        await using var command = CreateCommand(connection, transaction, delete, repositoryIdentity);
        var minimum = cutoff?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        command.Parameters.AddWithValue("$cutoff", (object?)minimum ?? DBNull.Value);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);

        // A full clear also rejects pending turns, even when no rows exist. Retention does not move this fence.
        if (cutoff is null)
        {
            command.CommandText = """
                INSERT INTO automatic_memory_repositories(repository_identity, revision, cleared_through_utc_ticks)
                VALUES($repo, 0, $cleared)
                ON CONFLICT(repository_identity) DO UPDATE SET cleared_through_utc_ticks =
                    max(coalesce(cleared_through_utc_ticks, excluded.cleared_through_utc_ticks), excluded.cleared_through_utc_ticks);
                """;
            command.Parameters.AddWithValue("$cleared", _timeProvider.GetUtcNow().UtcTicks);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (deleted > 0 || cutoff is null)
        {
            await AdvanceRevisionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AutomaticTurnSummary>> ListAsync(string repositoryIdentity, DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        return (await ReadHistoryPageAsync(repositoryIdentity, cutoff, null, int.MaxValue, cancellationToken)).Entries;
    }

    /// <summary>Seeks through the completion index without materializing search or embedding metadata.</summary>
    public async Task<AutomaticHistoryPage> ReadHistoryPageAsync(string repositoryIdentity, DateTimeOffset cutoff, AutomaticHistoryCursor? cursor, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        cancellationToken.ThrowIfCancellationRequested();

        // Keep the range predicate indexable in both directions. Only fixed SQL fragments vary.
        var newer = cursor?.Newer == true;
        const string projection = """
            SELECT m.memory_id, m.created_at, coalesce(m.source_session_id, ''), m.kind, m.text,
                   p.turn_id, p.model_profile_id, p.prompt_version,
                   (SELECT group_concat(c.concept, char(10) ORDER BY c.concept) FROM automatic_memory_concepts c
                    WHERE c.repository_identity = m.repository_identity AND c.memory_id = m.memory_id)
            FROM automatic_memories m INDEXED BY ix_automatic_memories_completed
            CROSS JOIN automatic_turn_provenance p ON p.repository_identity = m.repository_identity AND p.memory_id = m.memory_id
            WHERE m.repository_identity = $repo AND m.created_at >= $cutoff
            """;
        const string forward = projection + " AND (m.created_at, m.memory_id) < ($time, $id) ORDER BY m.created_at DESC, m.memory_id DESC LIMIT $limit;";
        const string backward = projection + " AND (m.created_at, m.memory_id) > ($time, $id) ORDER BY m.created_at ASC, m.memory_id ASC LIMIT $limit;";

        // One statement keeps the displayed labels and provenance consistent with each summary.
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = newer ? backward : forward;
        command.Parameters.AddWithValue("$repo", repositoryIdentity);
        command.Parameters.AddWithValue("$cutoff", cutoff.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$limit", (long)pageSize + 1);

        // All stored UTC timestamps begin with a digit, between the empty string and Z.
        var endpoint = newer ? string.Empty : "Z";
        var time = cursor?.MemoryId is null ? endpoint : cursor.CompletedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        command.Parameters.AddWithValue("$time", time);
        command.Parameters.AddWithValue("$id", cursor?.MemoryId ?? string.Empty);

        // Probe one extra row instead of counting the entire retained history on each navigation.
        var entries = new List<AutomaticTurnSummary>();
        string? first = null;
        string? last = null;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (entries.Count < pageSize && await reader.ReadAsync(cancellationToken))
        {
            last = reader.GetString(0);
            first ??= last;
            entries.Add(new AutomaticTurnSummary(
                repositoryIdentity,
                reader.GetString(2),
                reader.GetString(5),
                ParseTimestamp(reader.GetString(1)),
                reader.GetString(6),
                reader.GetString(7),
                (ManagedRepositoryMemoryKind)reader.GetInt32(3),
                reader.GetString(4),
                await reader.IsDBNullAsync(8, cancellationToken) ? [] : reader.GetString(8).Split('\n')));
        }

        // Reverse only the bounded page so the frontend always receives newest-first entries.
        var more = entries.Count == pageSize && await reader.ReadAsync(cancellationToken);
        if (newer)
        {
            entries.Reverse();
            (first, last) = (last, first);
        }

        var anchored = cursor?.MemoryId is not null && entries.Count > 0;
        var hasNewer = newer ? more : anchored;
        var hasOlder = newer ? anchored : more;
        return new AutomaticHistoryPage(
            entries,
            hasNewer ? new(true, entries[0].CompletedUtc, first) : null,
            hasOlder ? new(false, entries[^1].CompletedUtc, last) : null);
    }

    /// <inheritdoc />
    public IManagedRepositoryMemoryStore ForRecall(DateTimeOffset cutoff)
    {
        return new SqliteManagedRepositoryMemoryStore(_connectionString, _timeProvider, _termResolver)
        {
            _automaticCutoff = cutoff.ToUniversalTime(),
            RevisionScope = RevisionScope,
        };
    }

    private static void ScopeAutomaticCommand(SqliteCommand command, bool automatic)
    {
        if (!automatic)
        {
            return;
        }

        // Only fixed host-owned table names are substituted. Values remain SQL parameters.
        command.CommandText = command.CommandText
            .Replace("managed_memories", "automatic_memories", StringComparison.Ordinal)
            .Replace("managed_memory_repositories", "automatic_memory_repositories", StringComparison.Ordinal)
            .Replace("managed_memory_concepts", "automatic_memory_concepts", StringComparison.Ordinal);
    }

    private void EnsureWritableMemoryView()
    {
        if (_automaticCutoff is not null)
        {
            throw new InvalidOperationException("Automatic recall views permit reads and embedding repair only.");
        }
    }

    private void EnsureOrdinaryStore()
    {
        if (_automaticCutoff is not null)
        {
            throw new InvalidOperationException("Automatic history can be changed only through its append and retention APIs on the owning store.");
        }
    }
}
