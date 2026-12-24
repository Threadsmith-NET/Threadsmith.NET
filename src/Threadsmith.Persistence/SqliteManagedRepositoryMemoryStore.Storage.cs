namespace Threadsmith.Persistence;

using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;

/// <summary>SQLite mechanics shared by transactional CRUD, lexical retrieval and forward migration.</summary>
public sealed partial class SqliteManagedRepositoryMemoryStore
{
    /// <summary>Reads detached rows in the caller transaction for CRUD, migration and retrieval.</summary>
    internal static async Task<List<RepositoryMemoryEntry>> ReadEntriesAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string repositoryIdentity, List<string> warnings, bool includesMemoryType = true, RepositoryMemoryOwnership? ownership = null, RepositoryMemoryId? memoryId = null, bool automatic = false, DateTimeOffset? cutoff = null, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.Parameters.AddWithValue("$repo", repositoryIdentity);
        command.CommandText = includesMemoryType
            ? """
                SELECT memory_id, text, content_hash, content_revision, origin, memory_type, sensitivity,
                    created_at, updated_at, inclusion_count, last_included_at,
                    source_session_id, source_run_id, source_invocation_id,
                    embedding, embedding_space_id, embedding_dimensions, embedding_content_hash, embedding_revision, kind, ownership,
                    NULL AS automatic_turn_id
                FROM managed_memories WHERE repository_identity = $repo ORDER BY created_at, memory_id;
                """
            : """
                SELECT memory_id, text, content_hash, content_revision, origin, sensitivity,
                    created_at, updated_at, inclusion_count, last_included_at,
                    source_session_id, source_run_id, source_invocation_id,
                    embedding, embedding_space_id, embedding_dimensions, embedding_content_hash, embedding_revision
                FROM managed_memories WHERE repository_identity = $repo ORDER BY created_at, memory_id;
                """;
        ApplyReadFilters(command, ownership, memoryId);
        ScopeAutomaticCommand(command, automatic);

        // Read the original turn from provenance in the same snapshot, not from the memory or run ID.
        if (automatic && includesMemoryType)
        {
            command.CommandText = command.CommandText.Replace(
                "NULL AS automatic_turn_id",
                """
                (SELECT p.turn_id FROM automatic_turn_provenance p
                    WHERE p.repository_identity = automatic_memories.repository_identity
                        AND p.memory_id = automatic_memories.memory_id) AS automatic_turn_id
                """,
                StringComparison.Ordinal);
        }

        if (cutoff is not null)
        {
            command.CommandText = command.CommandText.Replace(" ORDER BY", " AND created_at >= $cutoff ORDER BY", StringComparison.Ordinal);
            BindRecallCutoff(command, cutoff);
        }

        var entries = new List<RepositoryMemoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var idText = reader.GetString(0);
            var hash = reader.GetString(2);
            var revision = reader.GetInt64(3);
            if (!Guid.TryParse(idText, out var id) || revision <= 0)
            {
                AddWarning(warnings, "A malformed memory identity or content revision was omitted.");
                continue;
            }

            // Withhold incompatible vectors while preserving the row for lexical retrieval.
            var typeOffset = includesMemoryType ? 1 : 0;
            var dimensions = await reader.IsDBNullAsync(15 + typeOffset, cancellationToken) ? 0 : reader.GetInt32(15 + typeOffset);
            var vectorHash = NullableString(reader, 16 + typeOffset);
            var vectorRevision = await reader.IsDBNullAsync(17 + typeOffset, cancellationToken) ? (long?)null : reader.GetInt64(17 + typeOffset);
            var space = NullableString(reader, 14 + typeOffset);
            var vector = await reader.IsDBNullAsync(13 + typeOffset, cancellationToken) ? [] : DecodeVector((byte[])reader[13 + typeOffset], dimensions);
            if (string.IsNullOrWhiteSpace(space) || vectorHash != hash || vectorRevision != revision
                || !IsValidVector(vector, dimensions))
            {
                vector = [];
                AddWarning(warnings, $"Memory {idText} has no compatible content-matched embedding; lexical retrieval remains available.");
            }

            var text = reader.GetString(1);
            if (ComputeHash(text) != hash)
            {
                vector = [];
                AddWarning(warnings, $"Memory {idText} has inconsistent content metadata; semantic retrieval is disabled.");
            }

            var memoryType = includesMemoryType ? (RepositoryMemoryType)reader.GetInt32(5) : RepositoryMemoryType.Situational;
            var sensitivity = (ConversationSensitivity)reader.GetInt32(5 + typeOffset);
            entries.Add(new RepositoryMemoryEntry
            {
                Id = new RepositoryMemoryId(id),
                RepositoryIdentity = repositoryIdentity,
                Text = text,
                ContentHash = hash,
                Revision = revision,
                Origin = reader.GetString(4) == "manual" ? RepositoryMemoryOrigin.Manual : RepositoryMemoryOrigin.Model,
                MemoryType = Enum.IsDefined(memoryType) ? memoryType : RepositoryMemoryType.Situational,
                Sensitivity = Enum.IsDefined(sensitivity) ? sensitivity : ConversationSensitivity.Sensitive,
                CreatedAt = ParseTimestamp(reader.GetString(6 + typeOffset)),
                UpdatedAt = ParseTimestamp(reader.GetString(7 + typeOffset)),
                InclusionCount = Math.Max(0, reader.GetInt64(8 + typeOffset)),
                LastIncludedAt = await reader.IsDBNullAsync(9 + typeOffset, cancellationToken) ? null : ParseTimestamp(reader.GetString(9 + typeOffset)),
                SourceSessionId = NullableString(reader, 10 + typeOffset),
                SourceRunId = NullableString(reader, 11 + typeOffset),
                SourceInvocationId = NullableString(reader, 12 + typeOffset),
                AutomaticTurnId = includesMemoryType ? NullableString(reader, 21) : null,
                Ownership = includesMemoryType ? (RepositoryMemoryOwnership)reader.GetInt32(20) : RepositoryMemoryOwnership.Ordinary,
                Kind = includesMemoryType ? (ManagedRepositoryMemoryKind)reader.GetInt32(19) : ManagedRepositoryMemoryKind.Unspecified,
                Embedding = vector,
                EmbeddingSpaceId = space,
                EmbeddingDimensions = dimensions,
                EmbeddingContentHash = vectorHash,
                EmbeddingRevision = vectorRevision,
            });
        }

        // Close the content reader before hydrating concepts in the same ownership and retention scope.
        await reader.DisposeAsync();
        if (includesMemoryType && entries.Count > 0)
        {
            await using var concepts = CreateCommand(connection, transaction, "SELECT memory_id, concept FROM managed_memory_concepts WHERE repository_identity = $repo ORDER BY concept;", repositoryIdentity);
            ApplyReadFilters(concepts, ownership, memoryId, cutoff);
            ScopeAutomaticCommand(concepts, automatic);
            await using var conceptReader = await concepts.ExecuteReaderAsync(cancellationToken);
            var byId = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            while (await conceptReader.ReadAsync(cancellationToken))
            {
                var id = conceptReader.GetString(0);
                if (!byId.TryGetValue(id, out var values))
                {
                    values = [];
                    byId.Add(id, values);
                }

                values.Add(conceptReader.GetString(1));
            }

            for (var index = 0; index < entries.Count; index++)
            {
                if (byId.TryGetValue(entries[index].Id.Value.ToString(), out var values))
                {
                    entries[index] = entries[index] with { Concepts = values.Order(StringComparer.Ordinal).ToArray() };
                }
            }
        }

        return entries;
    }

    /// <summary>Applies the same deterministic retention policy to additions, imports and capacity reductions.</summary>
    internal static async Task<IReadOnlyList<RepositoryMemoryId>> EvictAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string repositoryIdentity, List<RepositoryMemoryEntry> entries, int maximum, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var evicted = new List<RepositoryMemoryId>();
        while (entries.Count > maximum)
        {
            var unprotected = entries.Where(entry => now - entry.UpdatedAt >= TimeSpan.FromDays(7)).ToArray();
            var victim = unprotected.Length == 0
                ? entries.OrderBy(entry => entry.UpdatedAt).ThenBy(entry => entry.CreatedAt).ThenBy(entry => entry.Id.Value).First()
                : unprotected.OrderBy(entry => RetentionScore(entry, now))
                    .ThenBy(entry => entry.LastIncludedAt ?? entry.UpdatedAt)
                    .ThenBy(entry => entry.CreatedAt).ThenBy(entry => entry.Id.Value).First();
            await DeleteEntryAsync(connection, transaction, repositoryIdentity, victim.Id, cancellationToken);
            entries.Remove(victim);
            evicted.Add(victim.Id);
        }

        return evicted;
    }

    /// <summary>Inserts content and its complete vector within a caller-owned transaction.</summary>
    internal static async Task InsertEntryAsync(
        SqliteConnection connection, SqliteTransaction? transaction, RepositoryMemoryEntry entry, bool includesMemoryType = true, bool automatic = false, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.Parameters.AddWithValue("$repo", entry.RepositoryIdentity);
        command.CommandText = includesMemoryType
            ? """
                INSERT INTO managed_memories(memory_id, repository_identity, text, content_hash, content_revision,
                    origin, memory_type, kind, ownership, sensitivity, created_at, updated_at, source_session_id, source_run_id, source_invocation_id,
                    inclusion_count, last_included_at, embedding, embedding_space_id, embedding_dimensions,
                    embedding_content_hash, embedding_revision)
                VALUES($id, $repo, $text, $hash, $revision, $origin, $memoryType, $kind, $ownership, $sensitivity, $created, $updated,
                    $session, $run, $invocation, 0, NULL, $embedding, $space, $dimensions, $vectorHash, $vectorRevision);
                """
            : """
                INSERT INTO managed_memories(memory_id, repository_identity, text, content_hash, content_revision,
                    origin, sensitivity, created_at, updated_at, source_session_id, source_run_id, source_invocation_id,
                    inclusion_count, last_included_at, embedding, embedding_space_id, embedding_dimensions,
                    embedding_content_hash, embedding_revision)
                VALUES($id, $repo, $text, $hash, $revision, $origin, $sensitivity, $created, $updated,
                    $session, $run, $invocation, 0, NULL, $embedding, $space, $dimensions, $vectorHash, $vectorRevision);
                """;
        AddEntryParameters(command, entry);
        ScopeAutomaticCommand(command, automatic);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (includesMemoryType)
        {
            await ReplaceConceptsAsync(connection, transaction, entry, automatic, cancellationToken);
        }
    }

    /// <summary>Invalidates repository ranking caches after content or vector changes.</summary>
    internal static Task AdvanceRevisionAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string repositoryIdentity, CancellationToken cancellationToken)
    {
        return AdvanceRevisionAsync(connection, transaction, repositoryIdentity, false, cancellationToken);
    }

    private static async Task AdvanceRevisionAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string repositoryIdentity, bool automatic, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.Parameters.AddWithValue("$repo", repositoryIdentity);
        command.CommandText = """
            INSERT INTO managed_memory_repositories(repository_identity, revision) VALUES($repo, 1)
            ON CONFLICT(repository_identity) DO UPDATE SET revision = revision + 1;
            """;
        ScopeAutomaticCommand(command, automatic);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReplaceConceptsAsync(SqliteConnection connection, SqliteTransaction? transaction, RepositoryMemoryEntry entry, bool automatic, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, "DELETE FROM managed_memory_concepts WHERE repository_identity = $repo AND memory_id = $id;", entry.RepositoryIdentity);
        command.Parameters.AddWithValue("$id", entry.Id.Value.ToString());
        ScopeAutomaticCommand(command, automatic);
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "INSERT INTO managed_memory_concepts(repository_identity, memory_id, concept) VALUES($repo, $id, $concept);";
        ScopeAutomaticCommand(command, automatic);
        var conceptParameter = command.Parameters.Add("$concept", SqliteType.Text);
        foreach (var concept in entry.Concepts)
        {
            conceptParameter.Value = concept;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static SqliteCommand CreateCommand(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, string repositoryIdentity)
    {
        var command = connection.CreateCommand();
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.CommandText = sql;
        command.Parameters.AddWithValue("$repo", repositoryIdentity);
        return command;
    }

    private static async Task<IReadOnlyList<RepositoryMemoryLexicalMatch>> ReadLexicalMatchesAsync(
        SqliteConnection connection, SqliteTransaction transaction, string repositoryIdentity, IReadOnlyList<string> lexicalTerms, IReadOnlyList<MemoryTermMatch>? expansions, DateTimeOffset? automaticCutoff, CancellationToken cancellationToken)
    {
        var terms = lexicalTerms.Where(term => !string.IsNullOrWhiteSpace(term)
                && !term.Any(char.IsControl))
            .Select(term => term.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length == 0)
        {
            return [];
        }

        // Track matches by original query term so expansions cannot inflate qualification counts.
        var groups = terms.Select(term => new[] { term }
            .Concat(RepositoryMemoryLexicalTerms.IsCodeIdentifier(term) ? []
                : expansions?.Where(match => match.Query == term).Select(match => match.Term) ?? [])
            .Distinct(StringComparer.Ordinal).ToArray()).ToArray();
        var termMatches = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var identifierMatches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            await using var termCommand = connection.CreateCommand();
            termCommand.Transaction = transaction;
            termCommand.Parameters.AddWithValue("$repo", repositoryIdentity);
            termCommand.CommandText = """
                SELECT m.memory_id FROM managed_memories_fts
                JOIN managed_memories m ON m.rowid = managed_memories_fts.rowid
                WHERE managed_memories_fts MATCH $query AND m.repository_identity = $repo
                    AND ($cutoff IS NULL OR m.created_at >= $cutoff);
                """;
            ScopeAutomaticCommand(termCommand, automaticCutoff is not null);
            BindRecallCutoff(termCommand, automaticCutoff);
            termCommand.Parameters.AddWithValue("$query", string.Join(" OR ", group.Select(QuoteTerm)));
            await using var reader = await termCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetString(0);
                if (!termMatches.TryGetValue(id, out var matched))
                {
                    matched = [];
                    termMatches.Add(id, matched);
                }

                matched.Add(group[0]);
                if (RepositoryMemoryLexicalTerms.IsCodeIdentifier(group[0]))
                {
                    identifierMatches.Add(id);
                }
            }
        }

        await using var command = connection.CreateCommand();

        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.Parameters.AddWithValue("$repo", repositoryIdentity);

        command.CommandText = """
            SELECT m.memory_id, bm25(managed_memories_fts) FROM managed_memories_fts
            JOIN managed_memories m ON m.rowid = managed_memories_fts.rowid
            WHERE managed_memories_fts MATCH $query AND m.repository_identity = $repo
                AND ($cutoff IS NULL OR m.created_at >= $cutoff)
            ORDER BY bm25(managed_memories_fts), m.memory_id;
            """;
        ScopeAutomaticCommand(command, automaticCutoff is not null);
        BindRecallCutoff(command, automaticCutoff);
        command.Parameters.AddWithValue("$query", string.Join(" OR ", groups.SelectMany(group => group).Distinct(StringComparer.Ordinal).Select(QuoteTerm)));
        var matches = new List<RepositoryMemoryLexicalMatch>();
        await using var result = await command.ExecuteReaderAsync(cancellationToken);
        while (await result.ReadAsync(cancellationToken))
        {
            var id = result.GetString(0);
            if ((identifierMatches.Contains(id) || termMatches.GetValueOrDefault(id)?.Count >= Math.Min(2, terms.Length))
                && Guid.TryParse(id, out var guid))
            {
                matches.Add(new RepositoryMemoryLexicalMatch(new RepositoryMemoryId(guid), result.GetDouble(1)) { MatchedTerms = termMatches[id].ToArray() });
            }
        }

        return matches;
    }

    private static void AddEntryParameters(SqliteCommand command, RepositoryMemoryEntry entry)
    {
        command.Parameters.AddWithValue("$id", entry.Id.Value.ToString());
        command.Parameters.AddWithValue("$text", entry.Text);
        command.Parameters.AddWithValue("$hash", entry.ContentHash);
        command.Parameters.AddWithValue("$revision", entry.Revision);
        command.Parameters.AddWithValue("$origin", entry.Origin == RepositoryMemoryOrigin.Manual ? "manual" : "model");
        command.Parameters.AddWithValue("$memoryType", (int)entry.MemoryType);
        command.Parameters.AddWithValue("$kind", (int)entry.Kind);
        command.Parameters.AddWithValue("$ownership", (int)entry.Ownership);
        command.Parameters.AddWithValue("$sensitivity", (int)entry.Sensitivity);
        command.Parameters.AddWithValue("$created", entry.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated", entry.UpdatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$session", (object?)entry.SourceSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$run", (object?)entry.SourceRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("$invocation", (object?)entry.SourceInvocationId ?? DBNull.Value);
        command.Parameters.AddWithValue("$embedding", entry.Embedding.IsEmpty ? DBNull.Value : EncodeVector(entry.Embedding.Span));
        command.Parameters.AddWithValue("$space", (object?)entry.EmbeddingSpaceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$dimensions", entry.EmbeddingDimensions);
        command.Parameters.AddWithValue("$vectorHash", (object?)entry.EmbeddingContentHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$vectorRevision", (object?)entry.EmbeddingRevision ?? DBNull.Value);
    }

    private static async Task<bool> DeleteEntryAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string repositoryIdentity, RepositoryMemoryId id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.Parameters.AddWithValue("$repo", repositoryIdentity);
        command.CommandText = """
            DELETE FROM managed_memory_inclusions WHERE repository_identity = $repo AND memory_id = $id;
            DELETE FROM managed_memories WHERE repository_identity = $repo AND memory_id = $id;
            SELECT changes();
            """;
        command.Parameters.AddWithValue("$id", id.Value.ToString());
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0;
    }

    private static double RetentionScore(RepositoryMemoryEntry entry, DateTimeOffset now)
    {
        var age = Math.Max(0, (now - (entry.LastIncludedAt ?? entry.UpdatedAt)).TotalDays);
        return (1 + Math.Log2(1.0 + entry.InclusionCount)) * Math.Pow(2, -age / 30);
    }

    private static string QuoteTerm(string term)
    {
        return "\"" + term.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTimeOffset ParseTimestamp(string text)
    {
        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture).ToUniversalTime();
    }

    private static byte[] EncodeVector(ReadOnlySpan<float> vector)
    {
        var bytes = new byte[checked(vector.Length * sizeof(float))];
        for (var i = 0; i < vector.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), vector[i]);
        }

        return bytes;
    }

    private static float[] DecodeVector(byte[] bytes, int dimensions)
    {
        if (dimensions <= 0 || bytes.Length != (long)dimensions * sizeof(float))
        {
            return [];
        }

        var vector = new float[dimensions];
        for (var i = 0; i < dimensions; i++)
        {
            vector[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
        }

        return vector;
    }

    private static bool IsValidVector(ReadOnlySpan<float> vector, int dimensions)
    {
        if (dimensions <= 0 || vector.Length != dimensions)
        {
            return false;
        }

        var squaredLength = 0.0;
        foreach (var value in vector)
        {
            if (!float.IsFinite(value))
            {
                return false;
            }

            squaredLength += (double)value * value;
        }

        return Math.Abs(squaredLength - 1) <= 0.002;
    }

    private static void AddWarning(List<string> warnings, string warning)
    {
        if (warnings.Count < 32)
        {
            warnings.Add(warning);
        }
    }

    private static void BindRecallCutoff(SqliteCommand command, DateTimeOffset? cutoff)
    {
        command.Parameters.AddWithValue("$cutoff", cutoff is { } minimum ? minimum.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
    }

    private static void ApplyReadFilters(SqliteCommand command, RepositoryMemoryOwnership? ownership, RepositoryMemoryId? memoryId, DateTimeOffset? cutoff = null)
    {
        // Scope related rows through their parent memories, keeping ownership and cutoff in one lookup.
        var filter = string.Empty;
        if (ownership is not null || cutoff is not null)
        {
            filter = " AND memory_id IN (SELECT memory_id FROM managed_memories WHERE repository_identity = $repo";
            if (ownership is { } partition)
            {
                filter += " AND ownership = $ownership";
                command.Parameters.AddWithValue("$ownership", (int)partition);
            }

            if (cutoff is not null)
            {
                filter += " AND created_at >= $cutoff";
                BindRecallCutoff(command, cutoff);
            }

            filter += ")";
        }

        // Standalone ID reads must also scope the related rows to that ID.
        if (memoryId is { } id)
        {
            filter += " AND memory_id = $memoryId";
            command.Parameters.AddWithValue("$memoryId", id.Value.ToString());
        }

#pragma warning disable S2077 // Only the literal filter clauses above are inserted; ownership and memory IDs remain parameters.
        command.CommandText = command.CommandText.Replace(" ORDER BY", filter + " ORDER BY", StringComparison.Ordinal);
#pragma warning restore S2077
    }
}
