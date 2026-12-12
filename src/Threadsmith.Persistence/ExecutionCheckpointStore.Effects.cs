namespace Threadsmith.Persistence;

using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;

/// <summary>Persists direct edit intents alongside the existing execution checkpoint store.</summary>
public sealed partial class ExecutionCheckpointStore
{
    /// <inheritdoc />
    public IAsyncEnumerable<MutationEffectRecord> ReadRunEffectsAsync(SessionId sessionId, RunId runId, CancellationToken cancellationToken = default)
    {
        return ReadEffectsAsync(
            "session_id = $session AND run_id = $run",
            [("$session", sessionId.Value.ToString("D")), ("$run", runId.Value.ToString("D"))],
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TryBeginEffectAsync(MutationEffectRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateEffect(record);
        if (record.HasWriteIntent && record.Receipt is not null)
        {
            throw new ArgumentException("New intent cannot already have a terminal receipt.", nameof(record));
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO mutation_effects(effect_id, repository_identity, session_id, run_id, intent_json, receipt_json, resolved)
            VALUES($effect, $repository, $session, $run, $intent, $receipt, $resolved)
            ON CONFLICT(effect_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$effect", record.EffectId.ToString("D"));
        command.Parameters.AddWithValue("$repository", record.RepositoryIdentity);
        command.Parameters.AddWithValue("$session", record.SessionId.Value.ToString("D"));
        command.Parameters.AddWithValue("$run", record.RunId.Value.ToString("D"));
        var metadata = record with { CreationContent = null, HasCreationContent = record.CreationContent is not null };
        command.Parameters.AddWithValue("$intent", JsonSerializer.Serialize(metadata, JsonOptions));
        command.Parameters.AddWithValue("$receipt", record.Receipt is null ? DBNull.Value : JsonSerializer.Serialize(record.Receipt, JsonOptions));
        command.Parameters.AddWithValue("$resolved", record.HasWriteIntent ? 0 : 1);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            return false;
        }

        // Retain creation bytes separately from intent metadata, committing both atomically.
        if (record.CreationContent is not null)
        {
            await using var payload = connection.CreateCommand();
            payload.Transaction = transaction;
            payload.CommandText = "INSERT INTO mutation_creation_content(effect_id, content_json) VALUES($effect, $content);";
            payload.Parameters.AddWithValue("$effect", record.EffectId.ToString("D"));
            payload.Parameters.AddWithValue("$content", JsonSerializer.Serialize(record.CreationContent, JsonOptions));
            await payload.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<MutationEffectRecord?> GetEffectAsync(Guid effectId, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT intent_json, receipt_json FROM mutation_effects WHERE effect_id = $effect;";
        command.Parameters.AddWithValue("$effect", effectId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEffect(reader) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MutationCreationContent>?> GetCreationContentAsync(Guid effectId, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT content_json FROM mutation_creation_content WHERE effect_id = $effect;";
        command.Parameters.AddWithValue("$effect", effectId.ToString("D"));
        var json = await command.ExecuteScalarAsync(cancellationToken) as string
            ?? throw new InvalidDataException("Required recovery creation evidence is missing.");

        try
        {
            return JsonSerializer.Deserialize<MutationCreationContent[]>(json, JsonOptions)
                ?? throw new InvalidDataException("Recovery creation evidence is unreadable.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Recovery creation evidence is corrupt.", exception);
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<MutationEffectRecord> ReadUnresolvedEffectsAsync(
        string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        return ReadEffectsAsync("repository_identity = $repository AND resolved = 0", [("$repository", repositoryIdentity)], cancellationToken);
    }

    /// <inheritdoc />
    public async Task CompleteEffectAsync(Guid effectId, SourceEditReceipt receipt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.EffectId != effectId)
        {
            throw new ArgumentException("The effect and receipt identities differ.", nameof(receipt));
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE mutation_effects SET receipt_json = $receipt, resolved = $resolved
            WHERE effect_id = $effect AND resolved = 0;
            """;
        command.Parameters.AddWithValue("$effect", effectId.ToString("D"));
        command.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt, JsonOptions));
        command.Parameters.AddWithValue("$resolved", receipt.Status == SourceEditStatus.RecoveryRequired ? 0 : 1);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The mutation effect has no unresolved durable intent.");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MutationEffectRecord>> GetUnresolvedEffectsAsync(
        string repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        var effects = new List<MutationEffectRecord>();
        await foreach (var record in ReadUnresolvedEffectsAsync(repositoryIdentity, cancellationToken))
        {
            effects.Add(record);
        }

        return effects;
    }

    /// <summary>Returns evidence still required by unresolved effects or unfinished run outcomes.</summary>
    public async Task<IReadOnlySet<string>> GetRequiredEffectArtifactsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH required AS (
                SELECT e.intent_json FROM mutation_effects e
                LEFT JOIN execution_runs r ON r.run_id = e.run_id
                WHERE e.resolved = 0 OR r.outcome_json IS NULL
            )
            SELECT json_extract(intent_json, '$.SnapshotArtifact.ContentHash') FROM required
            UNION
            SELECT json_extract(f.value, '$.ContentHash') FROM required,
                json_each(required.intent_json, '$.OriginalFiles') f WHERE f.type = 'object';
            """;
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!await reader.IsDBNullAsync(0, cancellationToken))
            {
                hashes.Add(reader.GetString(0));
            }
        }

        return hashes;
    }

    private async IAsyncEnumerable<MutationEffectRecord> ReadEffectsAsync(
        string filter,
        IReadOnlyList<(string Name, string Value)> parameters,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long after = 0;
        while (true)
        {
            // Release the reader before caller work can open another connection or wait for a writer.
            var page = new List<MutationEffectRecord>();
            await using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
#pragma warning disable S2077 // Both private-helper callers supply literal filters; repository/session/run values and the cursor are parameters.
                command.CommandText = $"""
                    SELECT intent_json, receipt_json, rowid FROM mutation_effects
                    WHERE {filter} AND rowid > $after
                    ORDER BY rowid LIMIT 32;
                    """;
#pragma warning restore S2077
                foreach (var (name, value) in parameters)
                {
                    command.Parameters.AddWithValue(name, value);
                }

                command.Parameters.AddWithValue("$after", after);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    page.Add(ReadEffect(reader));
                    after = reader.GetInt64(2);
                }
            }

            if (page.Count == 0)
            {
                yield break;
            }

            foreach (var record in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return record;
            }
        }
    }

    private static MutationEffectRecord ReadEffect(SqliteDataReader reader)
    {
        var record = JsonSerializer.Deserialize<MutationEffectRecord>(reader.GetString(0), JsonOptions)
            ?? throw new InvalidDataException("The mutation effect intent is unreadable.");
        ValidateEffect(record);
        var receipt = reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<SourceEditReceipt>(reader.GetString(1), JsonOptions)
            ?? throw new InvalidDataException("The mutation effect receipt is unreadable.");
        if (receipt is not null && (receipt.EffectId != record.EffectId || receipt.MutationSetId != record.MutationSetId))
        {
            throw new InvalidDataException("The stored mutation receipt does not match its intent.");
        }

        return record with { Receipt = receipt };
    }

    private static void ValidateEffect(MutationEffectRecord record)
    {
        if (record.SchemaVersion != 1 || record.EffectId == Guid.Empty || record.SessionId == default
            || record.RunId == default || record.WorkspaceId == default || record.MutationSetId == default)
        {
            throw new InvalidDataException("The mutation effect has unsupported schema or invalid host identities.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(record.RepositoryIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.RequestIdentity);
        if (record.HasWriteIntent)
        {
            ArgumentNullException.ThrowIfNull(record.SnapshotArtifact);
        }
        else if (record.SnapshotArtifact is not null || record.Receipt is not { Status: SourceEditStatus.Denied or SourceEditStatus.Conflict or SourceEditStatus.NotApplied, Commit: null } receipt
            || receipt.ChangedFiles.Count != 0 || receipt.EffectId != record.EffectId || receipt.MutationSetId != record.MutationSetId)
        {
            throw new InvalidDataException("A rejected edit must contain only a matching terminal non-write receipt.");
        }
    }
}
