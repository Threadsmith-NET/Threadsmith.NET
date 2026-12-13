namespace Threadsmith.Persistence;

using System.Globalization;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;

/// <summary>SQLite-backed repository-scoped session catalog and atomic governed clone store.</summary>
public sealed class SqliteSessionLifecycleStore : ISessionLifecycleStore
{
    /// <summary>Maximum stored preview length.</summary>
    internal const int MaximumPreviewCharacters = 240;

    /// <summary>Only inline conversation bodies, not execution receipts, contribute previews.</summary>
    internal const string VisiblePreviewPredicate = "body IS NOT NULL AND receipt_json IS NULL";

    /// <summary>Finds the latest retained, visible body for a catalog row.</summary>
    internal const string LatestVisiblePreviewSql = $"""
        (SELECT substr(body, 1, $previewCharacters) FROM conversation_messages
         WHERE session_id = catalog.session_id AND {VisiblePreviewPredicate}
         ORDER BY sequence DESC LIMIT 1)
        """;

    private const int MaximumRepositoryDisplayCharacters = 128;

    private readonly string _connectionString;

    /// <summary>Initializes a new instance of the <see cref="SqliteSessionLifecycleStore"/> class.</summary>
    public SqliteSessionLifecycleStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<SessionCatalogEntry> CreateAsync(
        SessionCatalogEntry entry,
        SessionDurableUsage usage,
        CancellationToken cancellationToken = default)
    {
        ValidateEntry(entry);
        ValidateUsage(usage);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await UpsertAsync(connection, transaction, entry, usage, insertOnly: true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return entry;
    }

    /// <inheritdoc />
    public async Task<SessionCatalogEntry?> GetAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        ValidateSessionId(sessionId);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateSelectCommand(connection);
        command.CommandText += " WHERE session_id = $session LIMIT 1;";
        command.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEntry(reader) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionCatalogEntry>> ListAsync(
        string repositoryIdentity,
        int maximumCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        if (maximumCount is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumCount));
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateSelectCommand(connection);
        command.CommandText += " WHERE repository_identity = $repository ORDER BY updated_at DESC, session_id LIMIT $limit;";
        command.Parameters.AddWithValue("$repository", repositoryIdentity);
        command.Parameters.AddWithValue("$limit", maximumCount);
        var entries = new List<SessionCatalogEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    /// <inheritdoc />
    public async Task<SessionCatalogEntry> CheckpointAsync(
        SessionCatalogEntry entry,
        SessionDurableUsage usage,
        CancellationToken cancellationToken = default)
    {
        ValidateEntry(entry);
        ValidateUsage(usage);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var enriched = await EnrichFromConversationAsync(connection, transaction, entry, cancellationToken);
        await UpsertAsync(connection, transaction, enriched, usage, insertOnly: false, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetAsync(entry.SessionId, cancellationToken)
            ?? throw new InvalidOperationException("The checkpointed session is missing.");
    }

    /// <inheritdoc />
    public async Task<bool> TryUpdateGoalAsync(
        SessionId sessionId,
        long expectedRevision,
        string? goal,
        CancellationToken cancellationToken = default)
    {
        ValidateSessionId(sessionId);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        var nextRevision = checked(expectedRevision + 1);
        if (goal is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(goal);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(goal.Length, SessionGoalCommand.MaximumGoalLength);
        }

        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE session_catalog SET goal_text = $goal, goal_revision = $next
                WHERE session_id = $session AND goal_revision = $expected;
                """;
            command.Parameters.AddWithValue("$goal", (object?)goal ?? DBNull.Value);
            command.Parameters.AddWithValue("$next", nextRevision);
            command.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
            command.Parameters.AddWithValue("$expected", expectedRevision);
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (SqliteException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                "The goal could not be saved. The goal operation was not accepted.",
                exception);
        }
    }

    /// <inheritdoc />
    public async Task<SessionDurableUsage> GetUsageAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        ValidateSessionId(sessionId);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT input_tokens, output_tokens, usage_is_estimate, has_unknown_usage,
                   has_usage_observation, inherited_input_tokens, inherited_output_tokens
            FROM session_catalog WHERE session_id = $session;
            """;
        command.Parameters.AddWithValue("$session", sessionId.Value.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new SessionDurableUsage(0, 0, false, false, false);
        }

        return new SessionDurableUsage(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetBoolean(2),
            reader.GetBoolean(3),
            reader.GetBoolean(4),
            reader.GetInt64(5),
            reader.GetInt64(6));
    }

    /// <inheritdoc />
    public async Task<SessionCatalogEntry> CloneAsync(
        SessionId sourceSessionId,
        SessionCatalogEntry destination,
        SessionDurableUsage usage,
        CancellationToken cancellationToken = default)
    {
        ValidateSessionId(sourceSessionId);
        ValidateEntry(destination);
        ValidateUsage(usage);
        if (destination.CloneSourceSessionId != sourceSessionId)
        {
            throw new ArgumentException("Clone provenance must identify the source session.", nameof(destination));
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        // Publish the copied conversation, derived catalog metadata, and supplied usage in one transaction.
        await CopyConversationAsync(connection, transaction, sourceSessionId, destination.SessionId, cancellationToken);
        var enriched = await EnrichFromConversationAsync(connection, transaction, destination, cancellationToken);
        await UpsertAsync(connection, transaction, enriched, usage, insertOnly: true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return enriched;
    }

    private static async Task CopyConversationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId source,
        SessionId destination,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TEMP TABLE clone_message_map(old_id TEXT PRIMARY KEY, new_id TEXT NOT NULL);
            INSERT INTO clone_message_map(old_id, new_id)
                SELECT message_id, lower(hex(randomblob(16))) FROM conversation_messages WHERE session_id = $source;
            CREATE TEMP TABLE clone_run_map(old_id TEXT PRIMARY KEY, new_id TEXT NOT NULL);
            INSERT INTO clone_run_map(old_id, new_id)
                SELECT run_id, lower(hex(randomblob(16)))
                FROM (SELECT DISTINCT run_id FROM conversation_messages WHERE session_id = $source);
            INSERT INTO conversation_sessions(session_id, mode, updated_at)
                SELECT $destination, mode, $updatedAt FROM conversation_sessions WHERE session_id = $source;
            INSERT INTO conversation_messages(
                message_id, session_id, run_id, sequence, role, body, artifact_id, content_hash,
                estimated_tokens, sensitivity, repository_revision, occurred_at, schema_version, images_json, receipt_json)
                SELECT map.new_id, $destination, runs.new_id, source.sequence, source.role,
                       source.body, source.artifact_id, source.content_hash, source.estimated_tokens,
                       source.sensitivity, source.repository_revision, source.occurred_at, source.schema_version, source.images_json, source.receipt_json
                FROM conversation_messages source JOIN clone_message_map map ON map.old_id = source.message_id
                JOIN clone_run_map runs ON runs.old_id = source.run_id;
            INSERT OR IGNORE INTO image_artifact_refs(id, session_id, content_hash, descriptor)
                SELECT refs.id, $destination, refs.content_hash, refs.descriptor
                FROM image_artifact_refs refs WHERE refs.session_id = $source
                AND EXISTS (SELECT 1 FROM conversation_messages messages, json_each(messages.images_json) image
                    WHERE messages.session_id = $source AND json_extract(image.value, '$.Id') = refs.id);
            """;
        command.Parameters.AddWithValue("$source", source.Value.ToString("D"));
        command.Parameters.AddWithValue("$destination", destination.Value.ToString("D"));
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var cleanup = connection.CreateCommand();
        cleanup.Transaction = transaction;
        cleanup.CommandText = "DROP TABLE clone_message_map; DROP TABLE clone_run_map;";
        await cleanup.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<SessionCatalogEntry> EnrichFromConversationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionCatalogEntry entry,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT (SELECT COUNT(*) FROM conversation_messages WHERE session_id = catalog.session_id),
                   {LatestVisiblePreviewSql},
                   COALESCE((SELECT mode FROM conversation_sessions WHERE session_id = catalog.session_id), $mode)
            FROM (SELECT $session AS session_id) AS catalog;
            """;
        command.Parameters.AddWithValue("$previewCharacters", MaximumPreviewCharacters);
        command.Parameters.AddWithValue("$session", entry.SessionId.Value.ToString("D"));
        command.Parameters.AddWithValue("$mode", (int)entry.ConversationMode);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        _ = await reader.ReadAsync(cancellationToken);
        var preview = await reader.IsDBNullAsync(1, cancellationToken) ? null : Bound(reader.GetString(1), MaximumPreviewCharacters);
        var mode = reader.GetInt32(2);
        return entry with
        {
            MessageCount = reader.GetInt64(0),
            Preview = preview,
            ConversationMode = Enum.IsDefined((ConversationContextMode)mode)
                ? (ConversationContextMode)mode
                : ConversationContextMode.ConversationAware,
        };
    }

    private static SqliteCommand CreateSelectCommand(SqliteConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT session_id, repository_identity, repository_display_name, created_at, updated_at,
                   state, preview, message_count, conversation_mode, clone_source_session_id,
                   provider_id, profile_id, reasoning_level, selection_generation,
                   selection_schema_version, is_writable, schema_version, goal_text, goal_revision FROM session_catalog
            """;
        return command;
    }

    private static SessionCatalogEntry ReadEntry(SqliteDataReader reader)
    {
        var selection = reader.IsDBNull(10) ? null : new SessionModelSelectionRecord
        {
            ProviderId = reader.GetString(10),
            ProfileId = new ModelProfileId(Guid.Parse(reader.GetString(11))),
            ReasoningLevel = reader.GetString(12),
            Generation = reader.GetInt64(13),
            SchemaVersion = reader.GetInt32(14),
        };
        return new SessionCatalogEntry
        {
            SessionId = new SessionId(Guid.Parse(reader.GetString(0))),
            RepositoryIdentity = reader.GetString(1),
            RepositoryDisplayName = reader.GetString(2),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
            State = (SessionLifecycleState)reader.GetInt32(5),
            Preview = reader.IsDBNull(6) ? null : Bound(reader.GetString(6), MaximumPreviewCharacters),
            MessageCount = reader.GetInt64(7),
            ConversationMode = (ConversationContextMode)reader.GetInt32(8),
            CloneSourceSessionId = reader.IsDBNull(9) ? null : new SessionId(Guid.Parse(reader.GetString(9))),
            ModelSelection = selection,
            IsWritable = reader.GetBoolean(15),
            SchemaVersion = reader.GetInt32(16),
            Goal = reader.IsDBNull(17) ? null : reader.GetString(17),
            GoalRevision = reader.GetInt64(18),
        };
    }

    private static async Task UpsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionCatalogEntry entry,
        SessionDurableUsage usage,
        bool insertOnly,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable S2077 // Only a Boolean-selected literal suffix is concatenated; all catalog and usage values are parameters.
        command.CommandText = """
            INSERT INTO session_catalog(
                session_id, repository_identity, repository_display_name, created_at, updated_at,
                state, preview, message_count, conversation_mode, clone_source_session_id,
                provider_id, profile_id, reasoning_level, selection_generation, selection_schema_version,
                is_writable, input_tokens, output_tokens, usage_is_estimate, has_unknown_usage,
                has_usage_observation, inherited_input_tokens, inherited_output_tokens, schema_version)
            VALUES($session, $repository, $display, $created, $updated, $state, $preview, $count, $mode,
                $source, $provider, $profile, $reasoning, $generation, $selectionSchema, $writable,
                $input, $output, $estimate, $unknown, $observed, $inheritedInput, $inheritedOutput, $schema)
            ON CONFLICT(session_id) DO UPDATE SET
                repository_identity=excluded.repository_identity, repository_display_name=excluded.repository_display_name,
                updated_at=excluded.updated_at, state=excluded.state, preview=excluded.preview,
                message_count=excluded.message_count, conversation_mode=excluded.conversation_mode,
                provider_id=excluded.provider_id, profile_id=excluded.profile_id,
                reasoning_level=excluded.reasoning_level, selection_generation=excluded.selection_generation,
                selection_schema_version=excluded.selection_schema_version, is_writable=excluded.is_writable,
                input_tokens=excluded.input_tokens, output_tokens=excluded.output_tokens,
                usage_is_estimate=excluded.usage_is_estimate, has_unknown_usage=excluded.has_unknown_usage,
                has_usage_observation=excluded.has_usage_observation,
                inherited_input_tokens=excluded.inherited_input_tokens,
                inherited_output_tokens=excluded.inherited_output_tokens, schema_version=excluded.schema_version
            """ + (insertOnly ? " WHERE false;" : ";");
#pragma warning restore S2077
        var selection = entry.ModelSelection;
        command.Parameters.AddWithValue("$session", entry.SessionId.Value.ToString("D"));
        command.Parameters.AddWithValue("$repository", entry.RepositoryIdentity);
        command.Parameters.AddWithValue("$display", Bound(entry.RepositoryDisplayName, MaximumRepositoryDisplayCharacters));
        command.Parameters.AddWithValue("$created", entry.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updated", entry.UpdatedAt.ToString("O"));
        command.Parameters.AddWithValue("$state", (int)entry.State);
        command.Parameters.AddWithValue("$preview", (object?)entry.Preview ?? DBNull.Value);
        command.Parameters.AddWithValue("$count", entry.MessageCount);
        command.Parameters.AddWithValue("$mode", (int)entry.ConversationMode);
        command.Parameters.AddWithValue("$source", entry.CloneSourceSessionId is { } source ? source.Value.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$provider", (object?)selection?.ProviderId ?? DBNull.Value);
        command.Parameters.AddWithValue("$profile", selection is null ? DBNull.Value : selection.ProfileId.Value.ToString("D"));
        command.Parameters.AddWithValue("$reasoning", selection is null ? DBNull.Value : selection.ReasoningLevel);
        command.Parameters.AddWithValue("$generation", selection is null ? DBNull.Value : selection.Generation);
        command.Parameters.AddWithValue("$selectionSchema", selection is null ? DBNull.Value : selection.SchemaVersion);
        command.Parameters.AddWithValue("$writable", entry.IsWritable);
        command.Parameters.AddWithValue("$input", usage.InputTokens);
        command.Parameters.AddWithValue("$output", usage.OutputTokens);
        command.Parameters.AddWithValue("$estimate", usage.IsEstimate);
        command.Parameters.AddWithValue("$unknown", usage.HasUnknownUsage);
        command.Parameters.AddWithValue("$observed", usage.HasObservation);
        command.Parameters.AddWithValue("$inheritedInput", usage.InheritedInputTokens);
        command.Parameters.AddWithValue("$inheritedOutput", usage.InheritedOutputTokens);
        command.Parameters.AddWithValue("$schema", entry.SchemaVersion);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected != 1)
        {
            throw new InvalidOperationException($"Session {entry.SessionId.Value:D} already exists.");
        }
    }

    private static string Bound(string value, int maximumCharacters)
    {
        var safe = string.Concat(value.Take(maximumCharacters).Select(character => char.IsControl(character) ? ' ' : character));
        return safe.Trim();
    }

    private static void ValidateEntry(SessionCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ValidateSessionId(entry.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.RepositoryIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.RepositoryDisplayName);
        if (!Enum.IsDefined(entry.State) || !Enum.IsDefined(entry.ConversationMode) || entry.MessageCount < 0)
        {
            throw new ArgumentException("Session metadata contains invalid values.", nameof(entry));
        }
    }

    private static void ValidateSessionId(SessionId sessionId)
    {
        if (sessionId == default)
        {
            throw new ArgumentException("The session id cannot be default.", nameof(sessionId));
        }
    }

    private static void ValidateUsage(SessionDurableUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (usage.InputTokens < 0 || usage.OutputTokens < 0
            || usage.InheritedInputTokens < 0 || usage.InheritedOutputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(usage));
        }
    }
}
