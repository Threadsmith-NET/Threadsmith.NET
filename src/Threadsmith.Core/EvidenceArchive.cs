namespace Threadsmith.Core;

/// <summary>Sanitized evidence prepared for storage; metadata is a versioned host-owned JSON document.</summary>
public sealed record EvidenceArchiveWrite(
    SessionId SessionId,
    EvidenceId EvidenceId,
    RunId? RunId,
    string Metadata,
    string Content,
    bool IsDecision,
    double Relevance,
    DateTimeOffset CollectedAt);

/// <summary>Payload-free archive lookup. Possession of this descriptor grants no recovery permission.</summary>
public sealed record EvidenceArchiveRecord(
    SessionId SessionId,
    EvidenceId EvidenceId,
    string Metadata,
    string ContentHash,
    int ByteLength,
    int TotalLines,
    EvidenceArchiveCursor Continuation);

/// <summary>Stable ordering keys for bounded traversal; remains valid if the preceding row is pruned.</summary>
public sealed record EvidenceArchiveCursor(bool IsDecision, double Relevance, DateTimeOffset CollectedAt, EvidenceId EvidenceId);

/// <summary>Ordering used by existing evidence selection paths.</summary>
public enum EvidenceArchiveOrder
{
    /// <summary>Stable identity order for maintenance and copy operations.</summary>
    Identity,

    /// <summary>Decisions first, then relevance, collection time, and identity.</summary>
    ParentContext,

    /// <summary>Relevance followed by identity.</summary>
    ChildContext,
}

/// <summary>Indexed session/run selection. A null run selects all runs only when AllRuns is true.</summary>
public sealed record EvidenceArchiveQuery(
    SessionId SessionId,
    RunId? RunId = null,
    bool AllRuns = false,
    bool IncludeRunNeutral = true,
    EvidenceArchiveOrder Order = EvidenceArchiveOrder.Identity);

/// <summary>
/// Storage only, implemented by the artifact store. Stages are invisible until activation;
/// callers own admission, freshness, and recovery authorization. Reads never grant access.
/// </summary>
public interface IEvidenceArchiveStore
{
    /// <summary>Writes a bounded invisible batch. Oversized or quota-rejected items are not retained.</summary>
    Task<Guid> StageEvidenceAsync(IReadOnlyList<EvidenceArchiveWrite> items, CancellationToken cancellationToken = default);

    /// <summary>Atomically replaces live identities with the staged batch, including unavailable replacements.</summary>
    Task ActivateEvidenceAsync(Guid stageId, CancellationToken cancellationToken = default);

    /// <summary>Removes an unused stage. Repeated removal is safe.</summary>
    Task DiscardEvidenceStageAsync(Guid stageId, CancellationToken cancellationToken = default);

    /// <summary>Returns one payload-free descriptor within the owning session.</summary>
    Task<EvidenceArchiveRecord?> FindEvidenceAsync(SessionId sessionId, EvidenceId evidenceId, CancellationToken cancellationToken = default);

    /// <summary>Returns at most 32 descriptors in the requested order, without reading payload bodies.</summary>
    Task<IReadOnlyList<EvidenceArchiveRecord>> QueryEvidenceAsync(EvidenceArchiveQuery query, EvidenceArchiveCursor? after = null, CancellationToken cancellationToken = default);

    /// <summary>Reads a bounded, integrity-checked page from the exact descriptor revision.</summary>
    Task<TextEvidenceReadResult?> ReadEvidencePageAsync(EvidenceArchiveRecord record, int startLine, int? endLine, int startColumn, int maximumCharacters = CapturedTextDocument.MaximumReadCharacters, CancellationToken cancellationToken = default);

    /// <summary>Updates host metadata without loading the payload. Identity and payload remain unchanged.</summary>
    Task UpdateEvidenceMetadataAsync(SessionId sessionId, EvidenceId evidenceId, string metadata, CancellationToken cancellationToken = default);

    /// <summary>Copies owned archive entries without reading payloads or copying receipt permissions.</summary>
    Task CopyEvidenceSessionAsync(SessionId sourceSessionId, SessionId destinationSessionId, CancellationToken cancellationToken = default);

    /// <summary>Removes session-owned archive associations, preserving independently owned bodies and receipts.</summary>
    Task ReleaseEvidenceSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default);

    /// <summary>Removes expired archive and staging associations through existing artifact retention.</summary>
    Task PruneEvidenceArchiveAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);
}
