namespace Threadsmith.Context;

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <content>Archive storage remains behind the store's admission and freshness boundary.</content>
public sealed partial class EvidenceStore
{
    private readonly SemaphoreSlim _archiveGate = new(1, 1);
    private readonly Guid _archiveScopeId = Guid.NewGuid();
    private readonly IEvidenceArchiveStore? _archive;
    private readonly ILogger<EvidenceStore> _logger;
    private bool _archiveUnavailable;

    /// <inheritdoc />
    public Task<Evidence?> FindAsync(SessionId sessionId, EvidenceId evidenceId, CancellationToken cancellationToken = default) =>
        FindCoreAsync(sessionId, evidenceId, null, cancellationToken);

    /// <inheritdoc />
    public Task<Evidence?> FindCandidateAsync(EvidenceCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return FindCoreAsync(candidate.Metadata.SessionId, candidate.Metadata.EvidenceId, candidate, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Evidence?> FindMetadataAsync(SessionId sessionId, EvidenceId evidenceId, CancellationToken cancellationToken = default)
    {
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            if (FindResident(sessionId, evidenceId) is { } resident)
            {
                return resident with { Content = string.Empty };
            }

            if (_archive is null || _archiveUnavailable)
            {
                return null;
            }

            var record = await _archive.FindEvidenceAsync(sessionId, evidenceId, cancellationToken);
            return record is null ? null : DecodeMetadata(record);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DisableArchive(exception);
            return null;
        }
        finally
        {
            _archiveGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<EvidencePage?> ReadPageAsync(
        SessionId sessionId,
        EvidenceId evidenceId,
        Func<Evidence, bool> shouldRead,
        int startLine,
        int? endLine,
        int startColumn,
        int maximumCharacters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shouldRead);
        var evaluatingCallerPredicate = false;
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            if (FindResident(sessionId, evidenceId) is { } resident)
            {
                var metadata = resident with { Content = string.Empty };
                evaluatingCallerPredicate = true;
                var allowed = shouldRead(metadata);
                evaluatingCallerPredicate = false;
                var page = allowed
                    ? new CapturedTextDocument(resident.Content).Read(startLine, endLine, startColumn, maximumCharacters)
                    : null;
                return new(metadata, page);
            }

            if (_archive is null || _archiveUnavailable)
            {
                return null;
            }

            var record = await _archive.FindEvidenceAsync(sessionId, evidenceId, cancellationToken);
            if (record is null)
            {
                return null;
            }

            var archived = DecodeMetadata(record);
            if (archived is null)
            {
                return null;
            }

            evaluatingCallerPredicate = true;
            var archivedAllowed = shouldRead(archived);
            evaluatingCallerPredicate = false;
            var archivedPage = archivedAllowed
                ? await _archive.ReadEvidencePageAsync(record, startLine, endLine, startColumn, maximumCharacters, cancellationToken)
                : null;
            return new(archived, archivedPage);
        }
        catch (Exception exception) when (!evaluatingCallerPredicate && exception is not (OperationCanceledException or ArgumentException))
        {
            DisableArchive(exception);
            return null;
        }
        finally
        {
            _archiveGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task CopySessionAsync(SessionId sourceSessionId, SessionId destinationSessionId, CancellationToken cancellationToken = default)
    {
        if (sourceSessionId == default || destinationSessionId == default)
        {
            throw new ArgumentException("Session copy requires non-default identities.");
        }

        await ApplyInvalidationsAsync(sourceSessionId, cancellationToken);
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            if (_archive is not null && !_archiveUnavailable)
            {
                try
                {
                    await _archive.CopyEvidenceSessionAsync(sourceSessionId, destinationSessionId, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    DisableArchive(exception);
                }
            }

            CopyResidentSession(sourceSessionId, destinationSessionId);
        }
        finally
        {
            _archiveGate.Release();
        }
    }

    private async Task<Evidence?> FindCoreAsync(SessionId sessionId, EvidenceId evidenceId, EvidenceCandidate? expected, CancellationToken cancellationToken)
    {
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            var resident = FindResident(sessionId, evidenceId);
            if (resident is not null)
            {
                if (expected is not null)
                {
                    var current = EvidenceSelection.Candidate(resident);
                    if (!EvidenceSelection.Matches(expected, current.Metadata, current.ContentHash))
                    {
                        return null;
                    }
                }

                return resident;
            }

            if (_archive is null || _archiveUnavailable)
            {
                return null;
            }

            var record = await _archive.FindEvidenceAsync(sessionId, evidenceId, cancellationToken);
            if (record is null)
            {
                return null;
            }

            var metadata = DecodeMetadata(record);
            if (metadata is null || (expected is not null && !EvidenceSelection.Matches(expected, metadata, record.ContentHash)))
            {
                return null;
            }

            // Hydrate the admitted descriptor through bounded pages, checking size and cursor progress.
            var content = new StringBuilder();
            var line = 1;
            var column = 1;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await _archive.ReadEvidencePageAsync(record, line, null, column, cancellationToken: cancellationToken);
                if (page is null)
                {
                    return null;
                }

                if ((long)content.Length + page.Content.Length > record.ByteLength)
                {
                    throw new InvalidDataException("Retained evidence exceeds its declared size.");
                }

                content.Append(page.Content);
                if (page.NextLine is not { } nextLine)
                {
                    return metadata with { Content = content.ToString() };
                }

                var nextColumn = page.NextColumn ?? 1;
                if (nextLine < line || (nextLine == line && nextColumn <= column))
                {
                    throw new InvalidDataException("Retained evidence did not advance its read cursor.");
                }

                line = nextLine;
                column = nextColumn;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DisableArchive(exception);
            return null;
        }
        finally
        {
            _archiveGate.Release();
        }
    }

    private string EncodeMetadata(Evidence evidence) =>
        JsonSerializer.Serialize(new ArchiveMetadata(1, _archiveScopeId, EvidenceSelection.Metadata(evidence)));

    private Evidence? DecodeMetadata(EvidenceArchiveRecord record)
    {
        var envelope = JsonSerializer.Deserialize<ArchiveMetadata>(record.Metadata);
        if (envelope is not { Version: 1, Item: { } item } || item.EvidenceId != record.EvidenceId)
        {
            throw new InvalidDataException("Retained evidence metadata is invalid or unsupported.");
        }

        // Raw evidence has the same lifetime as its originating store, just as before displacement.
        // A new store cannot establish whether an earlier failed write replaced or invalidated it.
        // Historical receipt recovery has its own durable authorization and is not affected.
        if (envelope.ScopeId != _archiveScopeId)
        {
            return null;
        }

        // Copying associations does not rewrite shared metadata or grant receipt/image permissions.
        lock (_gate)
        {
            return ApplyOverflowInvalidation(item with { SessionId = record.SessionId, Content = string.Empty });
        }
    }

    private EvidenceArchiveWrite ToArchiveWrite(Evidence evidence) => new(
        evidence.SessionId,
        evidence.EvidenceId,
        evidence.RunId,
        EncodeMetadata(evidence with { IsStale = true, StaleReason = "Evidence admission metadata is not finalized." }),
        evidence.Content,
        evidence.Kind == EvidenceKind.Decision,
        evidence.Relevance,
        evidence.CollectedAt);

    private static (Evidence Incoming, Evidence Previous) ReconcilePair(
        Evidence incoming, Evidence previous, Dictionary<string, FileObservation>? byPath)
    {
        if (byPath is null || previous.IsStale || incoming.SessionId != previous.SessionId)
        {
            return (incoming, previous);
        }

        const string superseded = "Superseded by a different source file version.";
        var supersedesPrevious = false;
        foreach (var old in previous.FileDependencies)
        {
            if (!byPath.TryGetValue(old.Path, out var current)
                || string.Equals(old.Sha256, current.Digest, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var at = old.ObservedAt ?? previous.CollectedAt;
            supersedesPrevious |= current.Latest >= at;
            if (!incoming.IsStale && old.Sha256 is not null && current.Earliest < at)
            {
                incoming = incoming with { IsStale = true, StaleReason = superseded };
            }
        }

        return (incoming, supersedesPrevious ? previous with { IsStale = true, StaleReason = superseded } : previous);
    }

    // The async gate serializes archive visibility. No archive I/O runs under the resident monitor.
    private async Task CommitPreparedAsync(
        Evidence[] prepared,
        (Dictionary<string, FileObservation>? ByPath, bool Conflicting)[] observations,
        Dictionary<string, DateTimeOffset>?[] invalidationPaths,
        Guid? stage,
        CancellationToken cancellationToken)
    {
        if (_archive is not null && !_archiveUnavailable && stage is { } stageId)
        {
            try
            {
                Dictionary<(SessionId SessionId, EvidenceId EvidenceId), Evidence> working;
                lock (_gate)
                {
                    // Only the bounded resident set is copied; archived descriptors remain paged.
                    working = new(_items);
                }

                for (var index = 0; index < prepared.Length; index++)
                {
                    prepared[index] = ApplyConflict(prepared[index], observations[index].Conflicting);
                }

                // Reconcile displaced archive records before comparing the batch with resident versions.
                await ReconcileArchivedBatchAsync(_archive, prepared, observations, working, cancellationToken);
                for (var index = 0; index < prepared.Length; index++)
                {
                    var incoming = prepared[index];
                    foreach (var previous in working.Values.ToArray())
                    {
                        var pair = ReconcilePair(incoming, previous, observations[index].ByPath);
                        incoming = pair.Incoming;
                        working[(previous.SessionId, previous.EvidenceId)] = pair.Previous;
                    }

                    prepared[index] = incoming;
                    working[(incoming.SessionId, incoming.EvidenceId)] = incoming;
                }

                // Activate staged bodies, then apply invalidations queued during I/O before resident publication.
                await _archive.ActivateEvidenceAsync(stageId, cancellationToken);
                List<Evidence> updates = [];
                lock (_gate)
                {
                    for (var index = 0; index < prepared.Length; index++)
                    {
                        var key = (prepared[index].SessionId, prepared[index].EvidenceId);
                        working[key] = ApplyWatermarks(working[key], invalidationPaths[index]);
                    }

                    foreach (var (key, item) in working)
                    {
                        if (!_items.TryGetValue(key, out var previous) || !ReferenceEquals(previous, item))
                        {
                            Store(item);
                            updates.Add(item);
                        }
                    }

                    TrimResident();
                }

                // Readers still wait on the async gate; persist freshness before notifying subscribers.
                foreach (var item in updates)
                {
                    await _archive.UpdateEvidenceMetadataAsync(item.SessionId, item.EvidenceId, EncodeMetadata(item), cancellationToken);
                }

                return;
            }
            catch (Exception exception)
            {
                // Admission is already claimed. Hide all potentially partial archive state and use
                // bounded resident retention, never an unbounded fallback or a partial delivery.
                DisableArchive(exception);
            }
        }

        lock (_gate)
        {
            for (var index = 0; index < prepared.Length; index++)
            {
                var item = ApplyConflict(prepared[index], observations[index].Conflicting);
                item = ApplyWatermarks(item, invalidationPaths[index]);
                if (_archiveUnavailable && item.FileDependencies.Count != 0)
                {
                    item = item with { IsStale = true, StaleReason = "Evidence retention is unavailable; source freshness cannot be established." };
                }

                Store(ReconcileObservations(item, observations[index].ByPath));
            }

            TrimResident();
        }
    }

    // Only incoming items and one archive page are retained. Reconciliation makes staleness
    // monotonic, so archived pairs can precede resident pairs without changing their outcome.
    private async Task ReconcileArchivedBatchAsync(
        IEvidenceArchiveStore archive,
        Evidence[] prepared,
        (Dictionary<string, FileObservation>? ByPath, bool Conflicting)[] observations,
        Dictionary<(SessionId SessionId, EvidenceId EvidenceId), Evidence> resident,
        CancellationToken cancellationToken)
    {
        foreach (var session in Enumerable.Range(0, prepared.Length).GroupBy(index => prepared[index].SessionId))
        {
            var indices = session.ToArray();
            if (!indices.Any(index => observations[index].ByPath is not null))
            {
                continue;
            }

            EvidenceArchiveCursor? cursor = null;
            while (true)
            {
                var page = await archive.QueryEvidenceAsync(new(session.Key, AllRuns: true), cursor, cancellationToken);
                if (page.Count == 0)
                {
                    break;
                }

                foreach (var record in page)
                {
                    if (resident.ContainsKey((record.SessionId, record.EvidenceId)))
                    {
                        continue;
                    }

                    var original = DecodeMetadata(record);
                    if (original?.IsStale != false)
                    {
                        continue;
                    }

                    var previous = original;
                    foreach (var index in indices)
                    {
                        var pair = ReconcilePair(prepared[index], previous, observations[index].ByPath);
                        prepared[index] = pair.Incoming;
                        previous = pair.Previous;

                        // Later items see this batch's replacement through the resident working set,
                        // not the obsolete archived revision, even if the replacement has no dependencies.
                        if (prepared[index].EvidenceId == record.EvidenceId || previous.IsStale)
                        {
                            break;
                        }
                    }

                    if (!ReferenceEquals(original, previous))
                    {
                        await archive.UpdateEvidenceMetadataAsync(record.SessionId, record.EvidenceId, EncodeMetadata(previous), cancellationToken);
                    }
                }

                cursor = page[^1].Continuation;
            }
        }
    }

    private static Evidence ApplyConflict(Evidence item, bool conflicting) => conflicting
        ? item with { IsStale = true, StaleReason = "Contains different versions of the same source file." }
        : item;

    // Caller holds the resident monitor. Invalidations queued while archive I/O ran are included.
    private Evidence ApplyWatermarks(Evidence item, Dictionary<string, DateTimeOffset>? paths)
    {
        item = ApplyOverflowInvalidation(item);
        return !item.IsStale && paths is not null
            && _invalidationWatermarks.TryGetValue(item.SessionId, out var watermarks)
            && watermarks.FindMatch(item, paths) is { } change
                ? item with { IsStale = true, StaleReason = change.Reason }
                : item;
    }

    private void DisableArchive(Exception exception)
    {
        if (!_archiveUnavailable)
        {
            _archiveUnavailable = true;
            _logger.LogWarning("Evidence archive is unavailable; recovery will use bounded resident evidence only ({FailureType}).", exception.GetType().Name);
        }

        lock (_gate)
        {
            foreach (var item in _items.Values.ToArray())
            {
                if (!item.IsStale && item.FileDependencies.Count != 0)
                {
                    Store(item with { IsStale = true, StaleReason = "Evidence retention is unavailable; source freshness cannot be established." });
                }
            }

            TrimResident();
        }
    }

    private sealed record ArchiveMetadata(int Version, Guid ScopeId, Evidence Item);
}
