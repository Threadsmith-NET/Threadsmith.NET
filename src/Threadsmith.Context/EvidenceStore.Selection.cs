namespace Threadsmith.Context;

using System.Runtime.CompilerServices;
using Threadsmith.Core;

/// <content>Combines bounded resident metadata with ordered archive pages for context selection.</content>
public sealed partial class EvidenceStore
{
    /// <inheritdoc />
    public async IAsyncEnumerable<EvidenceCandidate> QueryCandidatesAsync(
        SessionId sessionId,
        RunId runId,
        EvidenceArchiveOrder order,
        bool includeRunNeutral = true,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        EvidenceCandidate[] residents;
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            residents =
            [
                .. EvidenceSelection.Order(
                    SnapshotForRun(sessionId, runId, includeRunNeutral).Select(EvidenceSelection.Candidate), order),
            ];
        }
        finally
        {
            _archiveGate.Release();
        }

        // Bound traversal as well as residency: concurrent replacement can move a row behind the cursor.
        // The artifact archive admits fewer than 8,192 live rows. Never retain an unbounded identity set.
        const int maximumArchivedCandidates = 8192;
        var scanned = 0;
        var emittedIds = new HashSet<EvidenceId>();
        var residentIds = residents.Select(item => item.Metadata.EvidenceId).ToHashSet();
        var residentIndex = 0;
        var query = new EvidenceArchiveQuery(sessionId, runId, IncludeRunNeutral: includeRunNeutral, Order: order);
        EvidenceArchiveCursor? cursor = null;

        // Merge ordered archive pages with the resident snapshot, preferring residents for shared identities.
        while (scanned < maximumArchivedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (candidates, next, count) = await ReadCandidatePageAsync(query, cursor, cancellationToken);
            scanned += count;
            foreach (var candidate in candidates)
            {
                if (residentIds.Contains(candidate.Metadata.EvidenceId) || !emittedIds.Add(candidate.Metadata.EvidenceId))
                {
                    continue;
                }

                while (residentIndex < residents.Length
                    && EvidenceSelection.Compare(residents[residentIndex].Metadata, candidate.Metadata, order) <= 0)
                {
                    yield return residents[residentIndex++];
                }

                yield return candidate;
            }

            if (next is null)
            {
                break;
            }

            cursor = next;
        }

        while (residentIndex < residents.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return residents[residentIndex++];
        }
    }

    private async Task<(EvidenceCandidate[] Candidates, EvidenceArchiveCursor? Next, int Count)> ReadCandidatePageAsync(
        EvidenceArchiveQuery query,
        EvidenceArchiveCursor? after,
        CancellationToken cancellationToken)
    {
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            if (_archive is null || _archiveUnavailable)
            {
                return ([], null, 0);
            }

            var page = await _archive.QueryEvidenceAsync(query, after, cancellationToken);
            List<EvidenceCandidate> candidates = [];
            foreach (var record in page)
            {
                if (DecodeMetadata(record) is { } metadata)
                {
                    candidates.Add(new(metadata, record.ContentHash));
                }
            }

            return ([.. candidates], page.Count == 0 ? null : page[^1].Continuation, page.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DisableArchive(exception);
            return ([], null, 0);
        }
        finally
        {
            _archiveGate.Release();
        }
    }
}
