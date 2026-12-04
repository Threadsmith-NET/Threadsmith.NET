namespace Threadsmith.Context;

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;

/// <summary>Shared explicit-operation policy; inference always finishes before transactional persistence.</summary>
public sealed class RepositoryMemoryService : IManagedRepositoryMemoryService
{
    private readonly ILogger<RepositoryMemoryService> _logger;
    private readonly ITextEmbeddingGenerator _generator;
    private readonly IOutputSanitizer _sanitizer;
    private readonly IManagedRepositoryMemoryStore _store;
    private readonly IRepositoryMemorySearch? _search;

    /// <summary>Initializes a new instance of the <see cref="RepositoryMemoryService"/> class.</summary>
    public RepositoryMemoryService(
        IManagedRepositoryMemoryStore store,
        ITextEmbeddingGenerator generator,
        IOutputSanitizer sanitizer,
        ILogger<RepositoryMemoryService>? logger = null,
        IRepositoryMemorySearch? search = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentNullException.ThrowIfNull(sanitizer);
        _store = store;
        _search = search;
        _generator = generator;
        _sanitizer = sanitizer;
        _logger = logger ?? NullLogger<RepositoryMemoryService>.Instance;
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryEntry?> GetEntryAsync(string repositoryIdentity, RepositoryMemoryId id, CancellationToken cancellationToken = default)
    {
        return _store.GetEntryAsync(repositoryIdentity, id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RepositoryMemoryOperationResult> ExecuteAsync(
        RepositoryMemoryOperationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Collection is not null && request.Ownership != RepositoryMemoryOwnership.Intelligence)
        {
            throw new InvalidOperationException("Collection may only mutate intelligence memories.");
        }

        var result = await ExecuteCoreAsync(request, cancellationToken);
        request.Collection?.Accept(result);
        if (result.Entry is { } accepted && result.Outcome is "added" or "updated" or "unchanged" or "duplicate")
        {
            request.Collection?.CompleteReconciliation(accepted.Text);
        }

        return result;
    }

    /// <inheritdoc />
    public Task<long?> GetRevisionAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return _store.GetRevisionAsync(repositoryIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(
        string repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        return _store.GetSnapshotAsync(repositoryIdentity, [], cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RepositoryMemoryId>> EnforceCapacityAsync(
        string repositoryIdentity,
        RepositoryMemoryOptions options,
        CancellationToken cancellationToken = default)
    {
        var evicted = await _store.EnforceCapacityAsync(repositoryIdentity, options, cancellationToken);
        LogEvictions(evicted);
        return evicted;
    }

    /// <inheritdoc />
    public Task RecordInclusionsAsync(
        string repositoryIdentity,
        RunId runId,
        IReadOnlyList<RepositoryMemoryInclusion> inclusions,
        CancellationToken cancellationToken = default)
    {
        return _store.RecordInclusionsAsync(repositoryIdentity, runId, inclusions, cancellationToken);
    }

    private async Task<RepositoryMemoryOperationResult> ExecuteCoreAsync(
        RepositoryMemoryOperationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RepositoryIdentity);
        request.Options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateArguments(request);
        var store = request.Collection is null ? _store : _store.ForCollection(request.Collection);
        var snapshot = request.Action == "remove" ? null : await store.GetSnapshotAsync(request.RepositoryIdentity, [], cancellationToken);
        var target = request.Id is { } targetId
            ? snapshot is null ? await store.GetEntryAsync(request.RepositoryIdentity, targetId, cancellationToken) : snapshot.Entries.FirstOrDefault(entry => entry.Id == targetId)
            : null;
        if (target is not null && target.Ownership != request.Ownership)
        {
            throw new InvalidOperationException("This operation cannot mutate memories owned by another partition.");
        }

        if (request.Action == "remove" && request.Id is { } removeId)
        {
            var removed = await store.RemoveAsync(request.RepositoryIdentity, removeId, cancellationToken);
            return new RepositoryMemoryOperationResult(removed is null ? "absent" : "removed", removeId, removed, [], []);
        }

        ArgumentNullException.ThrowIfNull(snapshot);
        if (request.Action == "list")
        {
            return new RepositoryMemoryOperationResult("listed", null, null, snapshot.Entries, []);
        }

        // Admit sanitized content and current revision before resolving duplicate and metadata semantics.
        var text = Normalize(_sanitizer.Sanitize(request.Text ?? string.Empty));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > request.Options.MaximumTextCharacters)
        {
            throw new ArgumentException($"Memory text must fit {request.Options.MaximumTextCharacters.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} characters after sanitization. Shorten the memory and retry.");
        }

        var existing = request.Id is { } id ? snapshot.Entries.FirstOrDefault(entry => entry.Id == id) : null;
        if (request.Action == "update" && existing is null)
        {
            return new RepositoryMemoryOperationResult("notFound", request.Id, null, [], []);
        }

        if (existing is not null && request.ExpectedRevision is { } expected && existing.Revision != expected)
        {
            return new RepositoryMemoryOperationResult("conflict", existing.Id, existing, [], []);
        }

        var duplicate = snapshot.Entries.FirstOrDefault(entry => entry.Ownership == request.Ownership && string.Equals(entry.Text, text, StringComparison.Ordinal));
        if (request.Action == "add" && duplicate is { Ownership: RepositoryMemoryOwnership.Intelligence })
        {
            existing = duplicate;
        }

        var kind = request.Kind ?? existing?.Kind ?? ManagedRepositoryMemoryKind.Unspecified;
        var concepts = request.Concepts is null ? existing?.Concepts ?? [] : MemoryConcepts.Normalize(request.Concepts.Select(_sanitizer.Sanitize).ToArray());
        var memoryType = request.MemoryType ?? existing?.MemoryType ?? RepositoryMemoryType.Situational;
        var supports = request.Supports ?? existing?.Supports ?? [];
        if (request.Ownership == RepositoryMemoryOwnership.Intelligence && supports.Count == 0
            && (request.Origin != RepositoryMemoryOrigin.Manual || request.Collection is not null))
        {
            throw new ArgumentException("An intelligence assertion requires at least one observed primary support.");
        }

        if (duplicate is not null && (request.Ownership != RepositoryMemoryOwnership.Intelligence || duplicate.Supports.SequenceEqual(supports))
            && (duplicate.Id != request.Id || (duplicate.MemoryType == memoryType && duplicate.Kind == kind
                && duplicate.Concepts.SequenceEqual(concepts, StringComparer.Ordinal))))
        {
            return new RepositoryMemoryOperationResult(
                duplicate.Id == request.Id ? "unchanged" : "duplicate", duplicate.Id, duplicate, [], []);
        }

        var write = new RepositoryMemoryWrite
        {
            Text = text,
            Ownership = request.Ownership,
            Supports = supports,
            Origin = request.Origin,
            Sensitivity = request.Sensitivity,
            SourceSessionId = request.SourceSessionId,
            SourceRunId = request.SourceRunId,
            SourceInvocationId = request.SourceInvocationId,
            MemoryType = memoryType,
            Kind = kind,
            Concepts = concepts,
        };

        // Run inference only for changed content, completing vector validation before any write.
        RepositoryMemoryWriteResult result;
        RepositoryMemorySearchDetails? searchDetails = null;
        if (existing is not null && existing.Text == text)
        {
            // A metadata-only change retains the complete stored vector without running inference.
            result = await store.UpdateAsync(request.RepositoryIdentity, existing.Id, existing.Revision, write, null, null, request.Options, cancellationToken);
        }
        else
        {
            var model = _generator.Model;
            var embedding = await _generator.GenerateAsync(text, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (embedding.WasTruncated || embedding.InputTokenCount > model.MaxInputTokens)
            {
                throw new ArgumentException(
                    $"Memory uses {embedding.InputTokenCount} tokens; the embedding limit is {model.MaxInputTokens} including boundary tokens. Shorten the memory and retry.");
            }

            if (!EmbeddingValidation.IsValid(model, embedding))
            {
                throw new InvalidOperationException("Embedding generation returned an invalid vector. No memory was changed; retry after fixing local embeddings.");
            }

            if (existing is null && (request.Ownership == RepositoryMemoryOwnership.Intelligence ? request.Options.Intelligence.ReconciliationEnabled : request.Options.ReconciliationEnabled))
            {
                var search = _search ?? throw new InvalidOperationException("Memory reconciliation search is unavailable. No memory was added.");
                result = new RepositoryMemoryWriteResult(RepositoryMemoryWriteStatus.Conflict, null, []);

                // Retry reconciliation against a fresh search revision if another writer wins admission.
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var matches = await search.SearchAsync(
                        new RepositoryMemorySearchRequest
                        {
                            RepositoryIdentity = request.RepositoryIdentity,
                            Collection = request.Collection,
                            Query = text,
                            Concepts = concepts,
                            IncludeStandingPreferences = true,
                            PreparedEmbedding = embedding,
                            PreparedEmbeddingSpaceId = model.SpaceId,
                            Options = request.Ownership == RepositoryMemoryOwnership.Intelligence ? request.Options.Intelligence.Reconciliation : RepositoryMemorySearchOptions.ForReconciliation(request.Options),
                        },
                        cancellationToken);
                    searchDetails = matches.SearchDetails;
                    if (!matches.IsComplete || matches.MemorySetRevision is null)
                    {
                        var overflow = matches.SearchDetails?.RerankerInputFailure;
                        throw new InvalidOperationException("Memory reconciliation could not compare complete inputs. No memory was added. Check local inference and shorten oversized memories before retrying."
                            + (overflow is null ? string.Empty : " " + overflow));
                    }

                    var proposalKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        text,
                        memoryType,
                        kind,
                        concepts,
                        request.Sensitivity,
                    })));
                    var confirmations = request.Collection?.ConfirmReconciliation(proposalKey, text, request.ConfirmDistinctFrom, snapshot.Entries, write)
                        ?? request.ConfirmDistinctFrom;
                    var collisions = matches.Selected.Where(candidate => !confirmations.Contains(
                        new RepositoryMemoryInclusion(candidate.Entry.Id, candidate.Entry.Revision))).Select(candidate => candidate.Entry).ToArray();
                    if (collisions.Length > 0)
                    {
                        return new RepositoryMemoryOperationResult("reconciliationRequired", null, null, collisions, [])
                        {
                            ReconciliationKey = request.Collection is null ? null : proposalKey,
                            Diagnostics = matches.Diagnostics,
                            SearchDetails = searchDetails,
                        };
                    }

                    result = await store.AddAsync(request.RepositoryIdentity, write with { ExpectedRepositoryRevision = matches.MemorySetRevision }, model, embedding, request.Options, cancellationToken);
                    if (result.Status != RepositoryMemoryWriteStatus.Conflict)
                    {
                        break;
                    }
                }
            }
            else
            {
                result = existing is null
                    ? await store.AddAsync(request.RepositoryIdentity, write, model, embedding, request.Options, cancellationToken)
                    : await store.UpdateAsync(request.RepositoryIdentity, existing.Id, existing.Revision, write, model, embedding, request.Options, cancellationToken);
            }
        }

        // Merge changed supports through revision-checked update when a concurrent intelligence add becomes a duplicate.
        if (request.Action == "add" && result is { Status: RepositoryMemoryWriteStatus.Duplicate, Entry: { Ownership: RepositoryMemoryOwnership.Intelligence } concurrent }
            && request.Supports is not null && !concurrent.Supports.SequenceEqual(request.Supports))
        {
            return await ExecuteAsync(
            request with
            {
                Action = "update",
                Id = concurrent.Id,
                ExpectedRevision = concurrent.Revision,
                ConfirmDistinctFrom = [],
            },
            cancellationToken);
        }

        if (request.Collection is null)
        {
            LogEvictions(result.EvictedIds);
        }

        return new RepositoryMemoryOperationResult(
            result.Status.ToString().ToLowerInvariant(), result.Entry?.Id ?? request.Id, result.Entry, [], result.EvictedIds)
        {
            StandingPreferenceCount = result.StandingPreferenceCount,
            SearchDetails = searchDetails,
        };
    }

    private void LogEvictions(IReadOnlyList<RepositoryMemoryId> evictedIds)
    {
        foreach (var id in evictedIds)
        {
            _logger.LogDebug("Repository memory {MemoryId} evicted by the configured capacity and deterministic recency/frequency policy.", id.Value);
        }
    }

    private static string Normalize(string text)
    {
        return text.ReplaceLineEndings("\n").Trim();
    }

    private static void ValidateArguments(RepositoryMemoryOperationRequest request)
    {
        if (!Enum.IsDefined(request.Ownership)
            || (request.Ownership == RepositoryMemoryOwnership.Intelligence && request.MemoryType == RepositoryMemoryType.StandingPreference)
            || (request.Ownership == RepositoryMemoryOwnership.Ordinary && request.Supports is { Count: > 0 }))
        {
            throw new ArgumentException("Intelligence ownership cannot be assigned to ordinary preferences or provenance.");
        }

        var validType = (request.MemoryType is null || Enum.IsDefined(request.MemoryType.Value))
            && (request.Kind is null || Enum.IsDefined(request.Kind.Value));
        if (request.ExpectedRevision is <= 0 || (request.ExpectedRevision is not null && request.Action != "update")
            || request.ConfirmDistinctFrom.Count > (long)request.Options.MaxNumberOfRepoMemories + request.Options.Intelligence.MaximumStoredMemories
            || (request.ConfirmDistinctFrom.Count > 0 && request.Action != "add")
            || request.ConfirmDistinctFrom.Any(item => item.Id.Value == Guid.Empty || item.Revision <= 0))
        {
            throw new ArgumentException("Distinctness confirmations require valid IDs/revisions on add; expectedRevision is valid only on update.");
        }

        if (request.Concepts is not null)
        {
            _ = MemoryConcepts.Normalize(request.Concepts);
        }

        var valid = request.Action switch
        {
            "add" => request.Id is null && request.Text is not null && validType,
            "update" => request.Id is not null && request.Text is not null && validType,
            "remove" => request.Id is not null && request.Text is null && request.MemoryType is null && request.Kind is null && request.Concepts is null,
            "list" => request.Id is null && request.Text is null && request.MemoryType is null && request.Kind is null && request.Concepts is null,
            _ => false,
        };
        if (!valid)
        {
            throw new ArgumentException("Use add with text; update with id and text; remove with id; or list with neither id nor text.");
        }
    }
}

/// <summary>Validates detached vectors without depending on an inference implementation.</summary>
internal static class EmbeddingValidation
{
    /// <summary>Checks finite nonzero vector components and model dimensions.</summary>
    internal static bool IsValid(TextEmbeddingModelDescriptor model, TextEmbeddingResult result)
    {
        if (string.IsNullOrWhiteSpace(model.SpaceId) || model.Dimensions <= 0 || model.MaxInputTokens <= 0
            || result.InputTokenCount < 0 || result.Vector.Length != model.Dimensions)
        {
            return false;
        }

        var norm = 0d;
        foreach (var value in result.Vector.Span)
        {
            if (!float.IsFinite(value))
            {
                return false;
            }

            norm += (double)value * value;
        }

        return norm > 0 && double.IsFinite(norm);
    }
}
