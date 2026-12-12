namespace Threadsmith.Persistence;

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;

/// <content>Bounded storage for admitted tool evidence, separate from recovery grants.</content>
public sealed partial class ArtifactStore
{
    private const int _maximumArchiveItemBytes = 8 * 1024 * 1024;
    private const int _maximumArchiveMetadataBytes = 256 * 1024;
    private const int _maximumStageBytes = 32 * 1024 * 1024;
    private const int _maximumLiveBytes = 224 * 1024 * 1024;
    private const int _maximumStageItems = 256;
    private const int _maximumLiveItems = 7936;

    /// <inheritdoc />
    public async Task<Guid> StageEvidenceAsync(IReadOnlyList<EvidenceArchiveWrite> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count > _maximumStageItems || items.Select(item => (item.SessionId, item.EvidenceId)).Distinct().Count() != items.Count)
        {
            throw new ArgumentException("Evidence archive batch exceeds its item bound or repeats an identity.", nameof(items));
        }

        var sizes = items.Select(item => (Text: Encoding.UTF8.GetByteCount(item.Content), Metadata: Encoding.UTF8.GetByteCount(item.Metadata))).ToArray();
        var bytes = sizes.Sum(size => (long)size.Text + size.Metadata);
        if (bytes > _maximumStageBytes)
        {
            throw new ArgumentException("Evidence archive batch exceeds its byte bound.", nameof(items));
        }

        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        // Admit aggregate staging capacity before reserving ownership for this batch.
        var stageCount = await EvidenceScalarAsync(connection, transaction, "SELECT COUNT(*) FROM evidence_archive_stages;", cancellationToken);
        var stagedItems = await EvidenceScalarAsync(connection, transaction, "SELECT COUNT(*) FROM evidence_archive WHERE stage_id <> '';", cancellationToken);
        var stagedBytes = await EvidenceScalarAsync(connection, transaction, "SELECT COALESCE(SUM(length + metadata_length), 0) FROM evidence_archive WHERE stage_id <> '';", cancellationToken);
        if (stageCount >= 64 || stagedItems + items.Count > _maximumStageItems || stagedBytes + bytes > _maximumStageBytes)
        {
            throw new IOException("Evidence archive staging capacity is unavailable.");
        }

        var stage = Guid.NewGuid();
        var stageText = stage.ToString("D");
        var now = _timeProvider.GetUtcNow().ToString("O");
        await EvidenceCommandAsync(connection, transaction, "INSERT INTO evidence_archive_stages VALUES($stage, $time);", cancellationToken, ("$stage", stageText), ("$time", now));
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var size = sizes[index];
            var retained = size.Text is > 0 and <= _maximumArchiveItemBytes && size.Metadata <= _maximumArchiveMetadataBytes;
            string? hash = null;
            if (retained)
            {
                var body = DescribeTextArtifact(Encoding.UTF8.GetBytes(item.Content), "tool-evidence", item.SessionId);
                hash = body.ContentHash;
                await RegisterTextArtifactAsync(body, connection, transaction, cancellationToken);
            }

            await EvidenceCommandAsync(
                connection,
                transaction,
                """
                INSERT INTO evidence_archive(stage_id, session_id, evidence_id, run_id, metadata, metadata_length,
                    content_hash, length, total_lines, is_decision, relevance, collected_at, recorded_at)
                VALUES($stage, $session, $evidence, $run, $metadata, $metadataLength, $hash, $length, $lines, $decision, $relevance, $collected, $time);
                """,
                cancellationToken,
                ("$stage", stageText),
                ("$session", item.SessionId.Value.ToString("D")),
                ("$evidence", item.EvidenceId.Value.ToString("D")),
                ("$run", item.RunId?.Value.ToString("D")),
                ("$metadata", retained ? item.Metadata : string.Empty),
                ("$metadataLength", retained ? size.Metadata : 0),
                ("$hash", hash),
                ("$length", retained ? size.Text : 0),
                ("$lines", retained ? item.Content.Count(character => character == '\n') + 1 : 0),
                ("$decision", item.IsDecision ? 1 : 0),
                ("$relevance", item.Relevance),
                ("$collected", item.CollectedAt.UtcDateTime.ToString("O")),
                ("$time", now));
        }

        // Reserve ownership and artifact metadata durably before any file write. If a body
        // write is abandoned, retention can still find it; no rollback can orphan its path.
        // The stage identity is returned only after all bodies and indexes are complete.
        await transaction.CommitAsync(cancellationToken);
        await using var population = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        for (var index = 0; index < items.Count; index++)
        {
            var size = sizes[index];
            if (size.Text is <= 0 or > _maximumArchiveItemBytes || size.Metadata > _maximumArchiveMetadataBytes)
            {
                continue;
            }

            var item = items[index];
            var body = await StoreTextBytesAsync(Encoding.UTF8.GetBytes(item.Content), "tool-evidence", item.SessionId, connection, population, cancellationToken);
            await IndexEvidenceAsync(connection, population, body.ContentHash, item.Content, cancellationToken);
        }

        await population.CommitAsync(cancellationToken);
        return stage;
    }

    /// <inheritdoc />
    public async Task ActivateEvidenceAsync(Guid stageId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT COUNT(*) FROM evidence_archive_stages WHERE stage_id = $stage;";
        exists.Parameters.AddWithValue("$stage", stageId.ToString("D"));
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
        {
            throw new InvalidOperationException("Evidence archive stage is unavailable.");
        }

        await EvidenceCommandAsync(
            connection,
            transaction,
            """
            DELETE FROM evidence_archive AS live WHERE stage_id = '' AND EXISTS (
                SELECT 1 FROM evidence_archive AS staged WHERE staged.stage_id = $stage
                    AND staged.session_id = live.session_id AND staged.evidence_id = live.evidence_id);
            DELETE FROM evidence_archive WHERE stage_id = $stage AND content_hash IS NULL;
            UPDATE evidence_archive SET stage_id = '' WHERE stage_id = $stage;
            DELETE FROM evidence_archive_stages WHERE stage_id = $stage;
            """,
            cancellationToken,
            ("$stage", stageId.ToString("D")));
        await TrimEvidenceArchiveAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task DiscardEvidenceStageAsync(Guid stageId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await EvidenceCommandAsync(connection, transaction, "DELETE FROM evidence_archive WHERE stage_id = $stage; DELETE FROM evidence_archive_stages WHERE stage_id = $stage;", cancellationToken, ("$stage", stageId.ToString("D")));
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<EvidenceArchiveRecord?> FindEvidenceAsync(SessionId sessionId, EvidenceId evidenceId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id, evidence_id, metadata, content_hash, length, total_lines, is_decision, relevance, collected_at FROM evidence_archive WHERE stage_id = '' AND session_id = $session AND evidence_id = $evidence;";
        command.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
        command.Parameters.AddWithValue("$evidence", evidenceId.Value.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEvidenceDescriptor(reader) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EvidenceArchiveRecord>> QueryEvidenceAsync(EvidenceArchiveQuery query, EvidenceArchiveCursor? after = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var (order, continuation) = query.Order switch
        {
            EvidenceArchiveOrder.Identity => ("evidence_id", "evidence_id > $id"),
            EvidenceArchiveOrder.ParentContext => (
                "is_decision DESC, relevance DESC, collected_at, evidence_id",
                "is_decision < $decision OR (is_decision = $decision AND (relevance < $relevance OR (relevance = $relevance AND (collected_at > $collected OR (collected_at = $collected AND evidence_id > $id)))))"),
            EvidenceArchiveOrder.ChildContext => ("relevance DESC, evidence_id", "relevance < $relevance OR (relevance = $relevance AND evidence_id > $id)"),
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };
#pragma warning disable S2077 // Only enum-selected literal ordering/continuation clauses are interpolated; all query values remain parameters.
        command.CommandText = $"""
            SELECT session_id, evidence_id, metadata, content_hash, length, total_lines, is_decision, relevance, collected_at FROM evidence_archive
            WHERE stage_id = '' AND session_id = $session
                AND ($all = 1 OR run_id = $run OR ($neutral = 1 AND run_id IS NULL))
                AND ($first = 1 OR ({continuation}))
            ORDER BY {order} LIMIT 32;
            """;
#pragma warning restore S2077
        command.Parameters.AddWithValue("$session", query.SessionId.Value.ToString("D"));
        command.Parameters.AddWithValue("$run", (object?)query.RunId?.Value.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$all", query.AllRuns ? 1 : 0);
        command.Parameters.AddWithValue("$neutral", query.IncludeRunNeutral ? 1 : 0);
        command.Parameters.AddWithValue("$first", after is null ? 1 : 0);
        command.Parameters.AddWithValue("$id", after?.EvidenceId.Value.ToString("D") ?? string.Empty);
        command.Parameters.AddWithValue("$decision", after?.IsDecision == true ? 1 : 0);
        command.Parameters.AddWithValue("$relevance", after?.Relevance ?? 0);
        command.Parameters.AddWithValue("$collected", after?.CollectedAt.UtcDateTime.ToString("O") ?? string.Empty);
        var page = new List<EvidenceArchiveRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            page.Add(ReadEvidenceDescriptor(reader));
        }

        return page;
    }

    /// <inheritdoc />
    public async Task<TextEvidenceReadResult?> ReadEvidencePageAsync(EvidenceArchiveRecord record, int startLine, int? endLine, int startColumn, int maximumCharacters = CapturedTextDocument.MaximumReadCharacters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        // Require the same live descriptor before and after reading its indexed body.
        var current = await FindEvidenceAsync(record.SessionId, record.EvidenceId, cancellationToken);
        if (current != record)
        {
            return null;
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var reference = new ReceiptEvidenceReference(record.EvidenceId, null, string.Empty, record.ContentHash, record.ByteLength, record.TotalLines, "Evidence", false);
        var page = await ReadIndexedEvidenceAsync(connection, reference, startLine, endLine, startColumn, maximumCharacters, cancellationToken);
        return await FindEvidenceAsync(record.SessionId, record.EvidenceId, cancellationToken) == record ? page : null;
    }

    /// <inheritdoc />
    public async Task UpdateEvidenceMetadataAsync(SessionId sessionId, EvidenceId evidenceId, string metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM evidence_archive WHERE stage_id = '' AND session_id = $session AND evidence_id = $evidence);";
        exists.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
        exists.Parameters.AddWithValue("$evidence", evidenceId.Value.ToString("D"));
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
        {
            // Activation removes unavailable replacements. Their final metadata is not retained.
            return;
        }

        var length = Encoding.UTF8.GetByteCount(metadata);
        if (length > _maximumArchiveMetadataBytes)
        {
            throw new InvalidDataException("Evidence metadata exceeds its archive bound.");
        }

        await EvidenceCommandAsync(connection, transaction, "UPDATE evidence_archive SET metadata = $metadata, metadata_length = $length WHERE stage_id = '' AND session_id = $session AND evidence_id = $evidence;", cancellationToken, ("$metadata", metadata), ("$length", length), ("$session", sessionId.Value.ToString("D")), ("$evidence", evidenceId.Value.ToString("D")));
        if (await EvidenceScalarAsync(connection, transaction, "SELECT COALESCE(SUM(length + metadata_length), 0) FROM evidence_archive WHERE stage_id = '';", cancellationToken) > _maximumLiveBytes)
        {
            throw new IOException("Evidence metadata update exceeds archive capacity.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task CopyEvidenceSessionAsync(SessionId sourceSessionId, SessionId destinationSessionId, CancellationToken cancellationToken = default)
    {
        if (sourceSessionId == destinationSessionId)
        {
            return;
        }

        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        // SQLite performs the copy without materializing source descriptors or payloads in managed memory.
        await EvidenceCommandAsync(
            connection,
            transaction,
            """
            INSERT OR REPLACE INTO evidence_archive
            SELECT '', $destination, evidence_id, run_id,
                json_set(metadata, '$.Evidence.SessionId', json($identity)),
                length(CAST(json_set(metadata, '$.Evidence.SessionId', json($identity)) AS BLOB)),
                content_hash, length, total_lines, is_decision, relevance, collected_at, $time
            FROM evidence_archive WHERE stage_id = '' AND session_id = $source;
            """,
            cancellationToken,
            ("$destination", destinationSessionId.Value.ToString("D")),
            ("$identity", JsonSerializer.Serialize(destinationSessionId)),
            ("$source", sourceSessionId.Value.ToString("D")),
            ("$time", _timeProvider.GetUtcNow().ToString("O")));
        await TrimEvidenceArchiveAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task ReleaseEvidenceSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await EvidenceCommandAsync(connection, null, "DELETE FROM evidence_archive WHERE stage_id = '' AND session_id = $session;", cancellationToken, ("$session", sessionId.Value.ToString("D")));
    }

    /// <inheritdoc />
    public async Task PruneEvidenceArchiveAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await EvidenceCommandAsync(
            connection,
            transaction,
            """
            DELETE FROM evidence_archive WHERE recorded_at < $cutoff;
            DELETE FROM evidence_archive_stages WHERE recorded_at < $cutoff;
            """,
            cancellationToken,
            ("$cutoff", cutoff.ToString("O")));
        await transaction.CommitAsync(cancellationToken);
    }

    private static EvidenceArchiveRecord ReadEvidenceDescriptor(SqliteDataReader reader)
    {
        var identity = new EvidenceId(Guid.Parse(reader.GetString(1)));
        var cursor = new EvidenceArchiveCursor(reader.GetBoolean(6), reader.GetDouble(7), DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal), identity);
        return new(new SessionId(Guid.Parse(reader.GetString(0))), identity, reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5), cursor);
    }

    private static async Task EvidenceCommandAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> EvidenceScalarAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task TrimEvidenceArchiveAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        // Remove oldest ownership records, not bodies. Existing retention owns shared-body cleanup.
        await EvidenceCommandAsync(
            connection,
            transaction,
            """
            DELETE FROM evidence_archive WHERE stage_id = '' AND (session_id, evidence_id) IN (
                SELECT session_id, evidence_id FROM (
                    SELECT session_id, evidence_id,
                        ROW_NUMBER() OVER (ORDER BY recorded_at DESC, session_id DESC, evidence_id DESC) AS item_number,
                        SUM(length + metadata_length) OVER (ORDER BY recorded_at DESC, session_id DESC, evidence_id DESC) AS retained_bytes
                    FROM evidence_archive WHERE stage_id = '')
                WHERE item_number > $items OR retained_bytes > $bytes);
            """,
            cancellationToken,
            ("$items", _maximumLiveItems),
            ("$bytes", _maximumLiveBytes));
    }
}
