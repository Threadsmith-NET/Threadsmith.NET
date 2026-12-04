namespace Threadsmith.Persistence;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;

/// <summary>Stores explicit memories in SQLite with atomic bounded writes and portable little-endian float32 vectors.</summary>
public sealed partial class SqliteManagedRepositoryMemoryStore : IManagedRepositoryMemoryStore
{
    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;
    private readonly IRepositoryMemoryTermResolver _termResolver;
    private RepositoryMemoryCollection? _collection;

    /// <summary>Initializes a new instance of the <see cref="SqliteManagedRepositoryMemoryStore"/> class.</summary>
    public SqliteManagedRepositoryMemoryStore(string connectionString, TimeProvider? timeProvider = null, IRepositoryMemoryTermResolver? termResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _termResolver = termResolver ?? this;
    }

    /// <inheritdoc />
    public async Task<RepositoryMemoryEntry?> GetEntryAsync(string repositoryIdentity, RepositoryMemoryId id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: _collection is null);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        var entries = await ReadEntriesAsync(connection, transaction, repositoryIdentity, [], memoryId: id, cancellationToken: cancellationToken);
        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, false, cancellationToken);
        return entries.FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<long?> GetRevisionAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        cancellationToken.ThrowIfCancellationRequested();
        if (_collection is not null)
        {
            return null;
        }

        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var command = CreateCommand(connection, null, "SELECT revision FROM managed_memory_repositories WHERE repository_identity = $repo;", repositoryIdentity);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(
        string repositoryIdentity,
        IReadOnlyList<string> lexicalTerms,
        CancellationToken cancellationToken = default)
    {
        return GetSnapshotAsync(repositoryIdentity, lexicalTerms, new RepositoryMemoryLexicalOptions(), cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(
        string repositoryIdentity,
        IReadOnlyList<string> lexicalTerms,
        RepositoryMemoryLexicalOptions lexicalOptions,
        CancellationToken cancellationToken = default)
    {
        return GetSnapshotAsync(repositoryIdentity, lexicalTerms, lexicalOptions, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(
        string repositoryIdentity,
        IReadOnlyList<string> lexicalTerms,
        RepositoryMemoryLexicalOptions lexicalOptions,
        RepositoryMemoryOwnership? ownership,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentNullException.ThrowIfNull(lexicalTerms);
        ArgumentNullException.ThrowIfNull(lexicalOptions);
        lexicalOptions.Validate();
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: _collection is null);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        var warnings = new List<string>();
        var entries = await ReadEntriesAsync(connection, transaction, repositoryIdentity, warnings, ownership: ownership, cancellationToken: cancellationToken);

        await using var generation = CreateCommand(connection, transaction, "SELECT revision FROM managed_memory_repositories WHERE repository_identity = $repo;", repositoryIdentity);
        var revision = Convert.ToInt64(await generation.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        var matches = await ReadLexicalMatchesAsync(connection, transaction, repositoryIdentity, lexicalTerms, null, cancellationToken);
        var snapshot = new RepositoryMemoryReadSnapshot(repositoryIdentity, revision, entries, matches, warnings);
        if (lexicalOptions.FuzzyEnabled)
        {
            snapshot = await ExpandLexicalSnapshotAsync(connection, transaction, snapshot, lexicalTerms, lexicalOptions, ownership, cancellationToken);
        }

        // Restrict exact and expanded matches to the entries admitted by this snapshot's ownership scope.
        var ids = entries.Select(entry => entry.Id).ToHashSet();
        snapshot = snapshot with { LexicalMatches = snapshot.LexicalMatches.Where(match => ids.Contains(match.Id)).ToArray() };

        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, false, cancellationToken);
        return snapshot;
    }

    /// <inheritdoc />
    public async Task<RepositoryMemoryWriteResult> AddAsync(
        string repositoryIdentity,
        RepositoryMemoryWrite write,
        TextEmbeddingModelDescriptor model,
        TextEmbeddingResult embedding,
        RepositoryMemoryOptions options,
        CancellationToken cancellationToken = default)
    {
        ValidateWrite(repositoryIdentity, write, model, embedding, options);
        var hash = ComputeHash(write.Text);
        var now = _timeProvider.GetUtcNow();
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        var entries = await ReadEntriesAsync(connection, transaction, repositoryIdentity, [], cancellationToken: cancellationToken);
        var duplicate = entries.FirstOrDefault(entry => entry.Ownership == write.Ownership && entry.ContentHash == hash && entry.Text == write.Text);
        if (duplicate is not null)
        {
            return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Duplicate, duplicate, []);
        }

        if (write.ExpectedRepositoryRevision is { } expected)
        {
            await using var generation = CreateCommand(connection, transaction, "SELECT revision FROM managed_memory_repositories WHERE repository_identity = $repo;", repositoryIdentity);
            var current = Convert.ToInt64(await generation.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            if (current != expected)
            {
                return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Conflict, null, []);
            }
        }

        // Reserve capacity within this ownership partition before inserting and committing the new memory.
        var evicted = await EvictAsync(connection, transaction, repositoryIdentity, [.. entries.Where(entry => entry.Ownership == write.Ownership)], Capacity(options, write.Ownership) - 1, now, cancellationToken);
        var entry = CreateEntry(repositoryIdentity, RepositoryMemoryId.New(), write, hash, now, now, 1, model, embedding);
        await InsertEntryAsync(connection, transaction, entry, cancellationToken: cancellationToken);
        List<RepositoryMemoryEntry> committed = [entry];
        await ReadSupportsAsync(connection, transaction, repositoryIdentity, committed, entry.Id, null, cancellationToken);
        entry = committed[0];
        await AdvanceRevisionAsync(connection, transaction, repositoryIdentity, cancellationToken);
        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
        return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Added, entry, evicted)
        {
            StandingPreferenceCount = entries.Count(candidate => candidate.MemoryType == RepositoryMemoryType.StandingPreference && !evicted.Contains(candidate.Id)) +
                (entry.MemoryType == RepositoryMemoryType.StandingPreference ? 1 : 0),
        };
    }

    /// <inheritdoc />
    public async Task<RepositoryMemoryWriteResult> UpdateAsync(
        string repositoryIdentity,
        RepositoryMemoryId id,
        long expectedRevision,
        RepositoryMemoryWrite write,
        TextEmbeddingModelDescriptor? model,
        TextEmbeddingResult? embedding,
        RepositoryMemoryOptions options,
        CancellationToken cancellationToken = default)
    {
        ValidateWrite(repositoryIdentity, write, options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedRevision);
        var hash = ComputeHash(write.Text);
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        var entries = await ReadEntriesAsync(connection, transaction, repositoryIdentity, [], cancellationToken: cancellationToken);
        var existing = entries.FirstOrDefault(entry => entry.Id == id);
        if (existing is null)
        {
            return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.NotFound, null, []);
        }

        if (existing.Ownership != write.Ownership)
        {
            throw new InvalidOperationException("Memory ownership cannot be changed by an update.");
        }

        if (existing.Revision != expectedRevision)
        {
            return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Conflict, existing, []);
        }

        var sameText = existing.ContentHash == hash && existing.Text == write.Text;
        if (sameText && existing.MemoryType == write.MemoryType && existing.Kind == write.Kind
            && existing.Concepts.SequenceEqual(write.Concepts, StringComparer.Ordinal)
            && existing.Supports.SequenceEqual(write.Supports))
        {
            return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Unchanged, existing, []);
        }

        // Reuse a compatible embedding for metadata-only changes; require a complete replacement for changed text.
        RepositoryMemoryEntry updated;
        if (sameText)
        {
            updated = CreateTypeUpdatedEntry(existing, write, _timeProvider.GetUtcNow());
        }
        else
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(embedding);
            ValidateEmbedding(model, embedding);
            var duplicate = entries.FirstOrDefault(entry => entry.Id != id && entry.Ownership == write.Ownership && entry.ContentHash == hash && entry.Text == write.Text);
            if (duplicate is not null)
            {
                return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Duplicate, duplicate, []);
            }

            updated = CreateEntry(repositoryIdentity, id, write, hash, existing.CreatedAt, _timeProvider.GetUtcNow(), checked(existing.Revision + 1), model, embedding);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$repo", repositoryIdentity);
        command.CommandText = """
            UPDATE managed_memories SET text = $text, content_hash = $hash, content_revision = $revision,
                origin = $origin, memory_type = $memoryType, kind = $kind, sensitivity = $sensitivity, updated_at = $updated,
                source_session_id = $session, source_run_id = $run, source_invocation_id = $invocation,
                inclusion_count = 0, last_included_at = NULL, embedding = $embedding,
                embedding_space_id = $space, embedding_dimensions = $dimensions,
                embedding_content_hash = $vectorHash, embedding_revision = $vectorRevision
            WHERE repository_identity = $repo AND memory_id = $id;
            DELETE FROM managed_memory_inclusions WHERE repository_identity = $repo AND memory_id = $id;
            """;
        AddEntryParameters(command, updated);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ReplaceConceptsAsync(connection, transaction, updated, cancellationToken);
        await ReplaceSupportsAsync(connection, transaction, updated, cancellationToken);
        List<RepositoryMemoryEntry> committed = [updated];
        await ReadSupportsAsync(connection, transaction, repositoryIdentity, committed, updated.Id, null, cancellationToken);
        updated = committed[0];
        entries.Remove(existing);
        entries.Add(updated);
        var evicted = await EvictAsync(connection, transaction, repositoryIdentity, [.. entries.Where(entry => entry.Ownership == write.Ownership)], Capacity(options, write.Ownership), _timeProvider.GetUtcNow(), cancellationToken);
        await AdvanceRevisionAsync(connection, transaction, repositoryIdentity, cancellationToken);
        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
        return new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Updated, updated, evicted)
        {
            StandingPreferenceCount = entries.Count(candidate => candidate.MemoryType == RepositoryMemoryType.StandingPreference && !evicted.Contains(candidate.Id)),
        };
    }

    /// <inheritdoc />
    public async Task<RepositoryMemoryEntry?> RemoveAsync(string repositoryIdentity, RepositoryMemoryId id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        var entries = await ReadEntriesAsync(connection, transaction, repositoryIdentity, [], memoryId: id, cancellationToken: cancellationToken);
        var existing = entries.FirstOrDefault(entry => entry.Id == id);
        if (existing is null)
        {
            await CompleteTransactionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
            return null;
        }

        await DeleteEntryAsync(connection, transaction, repositoryIdentity, id, cancellationToken);
        await AdvanceRevisionAsync(connection, transaction, repositoryIdentity, cancellationToken);
        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
        return existing;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RepositoryMemoryId>> EnforceCapacityAsync(
        string repositoryIdentity,
        RepositoryMemoryOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        var entries = await ReadEntriesAsync(connection, transaction, repositoryIdentity, [], cancellationToken: cancellationToken);
        var evicted = new List<RepositoryMemoryId>();
        foreach (var ownership in Enum.GetValues<RepositoryMemoryOwnership>())
        {
            evicted.AddRange(await EvictAsync(connection, transaction, repositoryIdentity, [.. entries.Where(entry => entry.Ownership == ownership)], Capacity(options, ownership), _timeProvider.GetUtcNow(), cancellationToken));
        }

        if (evicted.Count > 0)
        {
            await AdvanceRevisionAsync(connection, transaction, repositoryIdentity, cancellationToken);
        }

        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
        return evicted;
    }

    /// <inheritdoc />
    public async Task<bool> AttachEmbeddingAsync(
        string repositoryIdentity,
        RepositoryMemoryId id,
        long expectedRevision,
        string expectedContentHash,
        TextEmbeddingModelDescriptor model,
        TextEmbeddingResult embedding,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedContentHash);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedRevision);
        ValidateEmbedding(model, embedding);
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        var attached = await AttachStoredEmbeddingAsync(connection, transaction, repositoryIdentity, id, expectedRevision, expectedContentHash, model.SpaceId, model.Dimensions, embedding.Vector, cancellationToken);
        if (attached)
        {
            await AdvanceRevisionAsync(connection, transaction, repositoryIdentity, cancellationToken);
        }

        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
        return attached;
    }

    /// <inheritdoc />
    public async Task RecordInclusionsAsync(
        string repositoryIdentity,
        RunId runId,
        IReadOnlyList<RepositoryMemoryInclusion> inclusions,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentNullException.ThrowIfNull(inclusions);
        var now = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ApplyCollectionAsync(connection, transaction, cancellationToken);
        foreach (var inclusion in inclusions.Distinct())
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$repo", repositoryIdentity);
            command.CommandText = """
                INSERT OR IGNORE INTO managed_memory_inclusions(repository_identity, run_id, memory_id, content_revision)
                SELECT repository_identity, $run, memory_id, content_revision FROM managed_memories
                WHERE repository_identity = $repo AND memory_id = $id AND content_revision = $revision;
                UPDATE managed_memories SET inclusion_count = inclusion_count + changes(),
                    last_included_at = CASE WHEN last_included_at IS NULL OR last_included_at < $now THEN $now ELSE last_included_at END
                WHERE repository_identity = $repo AND memory_id = $id AND content_revision = $revision;
                """;
            command.Parameters.AddWithValue("$run", runId.Value.ToString());
            command.Parameters.AddWithValue("$id", inclusion.Id.Value.ToString());
            command.Parameters.AddWithValue("$revision", inclusion.Revision);
            command.Parameters.AddWithValue("$now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await CompleteTransactionAsync(connection, transaction, repositoryIdentity, true, cancellationToken);
    }

    /// <inheritdoc />
    public async Task PruneInclusionsAsync(string repositoryIdentity, RunId runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        using var collectionLease = await EnterCollectionAsync(repositoryIdentity, cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await OpenConnectionAsync(connection, cancellationToken);
        await using var command = CreateCommand(connection, null, "DELETE FROM managed_memory_inclusions WHERE repository_identity = $repo AND run_id = $run;", repositoryIdentity);
        command.Parameters.AddWithValue("$run", runId.Value.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Hashes complete normalized text for content and vector revision fencing.</summary>
    internal static string ComputeHash(string text)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static async Task OpenConnectionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void ValidateWrite(
        string repositoryIdentity,
        RepositoryMemoryWrite write,
        TextEmbeddingModelDescriptor model,
        TextEmbeddingResult embedding,
        RepositoryMemoryOptions options)
    {
        ValidateWrite(repositoryIdentity, write, options);
        ValidateEmbedding(model, embedding);
    }

    private static void ValidateWrite(string repositoryIdentity, RepositoryMemoryWrite write, RepositoryMemoryOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ArgumentException.ThrowIfNullOrWhiteSpace(write.Text);
        if (!MemoryConcepts.Normalize(write.Concepts).SequenceEqual(write.Concepts, StringComparer.Ordinal))
        {
            throw new ArgumentException("Memory concepts must be normalized before persistence.", nameof(write));
        }

        if (write.Text.Length > options.MaximumTextCharacters || write.Text != write.Text.ReplaceLineEndings("\n").Trim())
        {
            throw new ArgumentException($"Memory text must be normalized and contain at most {options.MaximumTextCharacters} characters; normalize before embedding.", nameof(write));
        }

        if (!Enum.IsDefined(write.Kind) || !Enum.IsDefined(write.Origin) || !Enum.IsDefined(write.MemoryType) || !Enum.IsDefined(write.Sensitivity))
        {
            throw new ArgumentException("Memory origin, type and sensitivity must be host-owned supported values.", nameof(write));
        }

        if (!Enum.IsDefined(write.Ownership)
            || (write.Ownership == RepositoryMemoryOwnership.Intelligence && write.MemoryType != RepositoryMemoryType.Situational)
            || (write.Ownership == RepositoryMemoryOwnership.Ordinary && write.Supports.Count != 0))
        {
            throw new ArgumentException("Memory ownership and provenance are inconsistent.", nameof(write));
        }

        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var support in write.Supports)
        {
            if (string.IsNullOrWhiteSpace(support.Path) || support.Path.Contains('\\') || support.Path.Contains(':')
                || support.Path.Any(char.IsControl) || support.Path.Split('/').Any(segment => segment is "" or "." or "..")
                || RepositoryObservationPaths.IsHostStatePath(support.Path)
                || support.ContentHash.Length != 64 || support.ContentHash.Any(character => !Uri.IsHexDigit(character))
                || support.ObservedChangeSequence < 0 || !paths.Add(support.Path))
            {
                throw new ArgumentException("Primary supports require unique normalized repository-relative paths and complete SHA-256 identities.", nameof(write));
            }
        }
    }

    private static void ValidateEmbedding(TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(embedding);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.SpaceId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(model.Dimensions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(model.MaxInputTokens);
        if (embedding.WasTruncated || embedding.InputTokenCount <= 0 || embedding.InputTokenCount > model.MaxInputTokens
            || !IsValidVector(embedding.Vector.Span, model.Dimensions))
        {
            throw new ArgumentException("Memory embedding must represent the complete input and be finite, normalized and dimensionally compatible.", nameof(embedding));
        }
    }

    private static async Task<bool> AttachStoredEmbeddingAsync(
        SqliteConnection connection, SqliteTransaction transaction, string repositoryIdentity, RepositoryMemoryId id, long expectedRevision, string expectedContentHash, string spaceId, int dimensions, ReadOnlyMemory<float> vector, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$repo", repositoryIdentity);
        command.CommandText = """
            UPDATE managed_memories SET embedding = $embedding, embedding_space_id = $space,
                embedding_dimensions = $dimensions, embedding_content_hash = $hash, embedding_revision = $revision
            WHERE repository_identity = $repo AND memory_id = $id
                AND content_revision = $revision AND content_hash = $hash;
            """;
        command.Parameters.AddWithValue("$id", id.Value.ToString());
        command.Parameters.AddWithValue("$revision", expectedRevision);
        command.Parameters.AddWithValue("$hash", expectedContentHash);
        command.Parameters.AddWithValue("$embedding", EncodeVector(vector.Span));
        command.Parameters.AddWithValue("$space", spaceId);
        command.Parameters.AddWithValue("$dimensions", dimensions);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static int Capacity(RepositoryMemoryOptions options, RepositoryMemoryOwnership ownership)
    {
        return ownership == RepositoryMemoryOwnership.Intelligence ? options.Intelligence.MaximumStoredMemories : options.MaxNumberOfRepoMemories;
    }

    private static RepositoryMemoryEntry CreateEntry(
        string repositoryIdentity, RepositoryMemoryId id, RepositoryMemoryWrite write, string hash, DateTimeOffset createdAt, DateTimeOffset updatedAt, long revision, TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding)
    {
        return new()
        {
            Id = id,
            RepositoryIdentity = repositoryIdentity,
            Text = write.Text,
            ContentHash = hash,
            Revision = revision,
            Origin = write.Origin,
            MemoryType = write.MemoryType,
            Kind = write.Kind,
            Concepts = write.Concepts.ToArray(),
            Ownership = write.Ownership,
            Supports = write.Supports.ToArray(),
            Sensitivity = write.Sensitivity,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            SourceSessionId = write.SourceSessionId,
            SourceRunId = write.SourceRunId,
            SourceInvocationId = write.SourceInvocationId,
            Embedding = embedding.Vector.ToArray(),
            EmbeddingSpaceId = model.SpaceId,
            EmbeddingDimensions = model.Dimensions,
            EmbeddingContentHash = hash,
            EmbeddingRevision = revision,
        };
    }

    private static RepositoryMemoryEntry CreateTypeUpdatedEntry(
        RepositoryMemoryEntry existing, RepositoryMemoryWrite write, DateTimeOffset updatedAt)
    {
        var revision = checked(existing.Revision + 1);
        var hasCompatibleEmbedding = !existing.Embedding.IsEmpty;
        return existing with
        {
            Revision = revision,
            Origin = write.Origin,
            MemoryType = write.MemoryType,
            Kind = write.Kind,
            Concepts = write.Concepts.ToArray(),
            Ownership = write.Ownership,
            Supports = write.Supports.ToArray(),
            Sensitivity = write.Sensitivity,
            UpdatedAt = updatedAt,
            InclusionCount = 0,
            LastIncludedAt = null,
            SourceSessionId = write.SourceSessionId,
            SourceRunId = write.SourceRunId,
            SourceInvocationId = write.SourceInvocationId,
            Embedding = hasCompatibleEmbedding ? existing.Embedding : ReadOnlyMemory<float>.Empty,
            EmbeddingSpaceId = hasCompatibleEmbedding ? existing.EmbeddingSpaceId : null,
            EmbeddingDimensions = hasCompatibleEmbedding ? existing.EmbeddingDimensions : 0,
            EmbeddingContentHash = hasCompatibleEmbedding ? existing.ContentHash : null,
            EmbeddingRevision = hasCompatibleEmbedding ? revision : null,
        };
    }
}
