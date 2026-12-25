namespace Threadsmith.Core;

using System.Collections.Immutable;
using System.Text.Json.Serialization;

/// <summary>Applies one ordered set of source instructions through exact authorization and the transactional writer.</summary>
public sealed record ApplySourceEditCommand(
    SessionId SessionId,
    RunId RunId,
    WorkspaceId WorkspaceId,
    Guid EffectId,
    MutationProposalSet Instructions,
    bool RequireReview = false) : ICommand<SourceEditReceipt>
{
    /// <summary>Optional invocation-local restriction; never replaces shared workspace or session policy.</summary>
    public MutationPathScope? MutationScope { get; init; }

    /// <summary>
    /// Host-tracked full-file SHA-256 digests the requesting agent last read, keyed by canonical repository-relative path (or absolute path on another volume).
    /// Differing endpoint identities reject the edit before staging, including files discovered by semantic expansion. Excluded from retry identity and persistence.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? ObservedFileHashes { get; init; }

    /// <summary>Whether a shared-workspace child must have observed each existing explicitly named edit source.</summary>
    [JsonIgnore]
    public bool RequireCurrentFileObservation { get; init; }
}

/// <summary>Immutable host-owned repository mutation ceiling; an empty root set denies every endpoint.</summary>
public sealed record MutationPathScope(string RepositoryPath, ImmutableArray<string> AllowedRoots);

/// <summary>Resolves an exact pending edit review without starting another execution workflow.</summary>
public sealed record AuthorizeSourceEditCommand(
    SessionId SessionId,
    MutationSetId MutationSetId,
    MutationApproval Approval) : ICommand<MutationCommitResult>;

/// <summary>Declines an exact pending edit.</summary>
public sealed record RejectSourceEditCommand(
    SessionId SessionId,
    MutationSetId MutationSetId) : ICommand<bool>;

/// <summary>Durable disk outcome, independent of advisory compiler findings.</summary>
public enum SourceEditStatus
{
    /// <summary>Exact final bytes were verified.</summary>
    Applied,

    /// <summary>No effect was applied, or compensation restored the exact original bytes.</summary>
    NotApplied,

    /// <summary>The exact change was not authorized.</summary>
    Denied,

    /// <summary>The repository no longer satisfies the source preconditions.</summary>
    Conflict,

    /// <summary>The effect remains unresolved; only explicitly supported reconciliation may complete it.</summary>
    RecoveryRequired,
}

/// <summary>Bounded model-visible result of an edit.</summary>
public sealed record SourceEditReceipt(
    Guid EffectId,
    MutationSetId MutationSetId,
    SourceEditStatus Status,
    IReadOnlyList<string> ChangedFiles,
    string Detail)
{
    /// <summary>Whether the proven outcome was durably recorded; false blocks admission of later edits.</summary>
    public bool DurableOutcomeRecorded { get; init; } = true;

    /// <summary>Authoritative writer result when available.</summary>
    public MutationCommitResult? Commit { get; init; }

    /// <summary>Versioned advisory analysis; compiler findings never change the disk outcome.</summary>
    public SourceEditAnalysis? Analysis { get; init; }

    /// <summary>Whether committed-source feedback was pending when the disk outcome was returned.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PostEditFeedbackPending { get; init; }

    /// <summary>Whether transport omitted details; never changes the disk outcome.</summary>
    public bool OutputTruncated { get; init; }

    /// <summary>Original changed-file count when transport omits paths.</summary>
    public int? OriginalChangedFileCount { get; init; }

    /// <summary>Safe repository-relative path used to compact a verified non-write recovery instruction; omitted from model JSON.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecoveryPath { get; init; }

    /// <summary>Host-only verified endpoint identities of an applied edit, without candidate bytes; never model-visible or persisted.</summary>
    [JsonIgnore]
    public IReadOnlyList<MutationEndpointSnapshot>? WrittenEndpoints { get; init; }
}

/// <summary>Exact byte identities owned by the writer for one touched endpoint.</summary>
public sealed record MutationEndpointSnapshot(
    string RelativePath,
    string? BeforeSha256,
    string? AfterSha256)
{
    /// <summary>Ephemeral exact encoded candidate, never persisted in effect artifacts.</summary>
    [JsonIgnore]
    public byte[]? FinalBytes { get; init; }
}

/// <summary>Exact authorized subset and its endpoint pre/post identities.</summary>
public sealed record MutationEffectSnapshot(
    MutationSetId MutationSetId,
    IReadOnlyList<MutationId> AppliedMutations,
    IReadOnlyList<MutationEndpointSnapshot> Endpoints)
{
    /// <summary>Exact approved creations, transferred only to the durable intent, never snapshot projections.</summary>
    [JsonIgnore]
    public IReadOnlyList<MutationCreationContent>? CreationContent { get; init; }
}

/// <summary>Exact encoded bytes of an approved creation, retained with its original write intent.</summary>
public sealed record MutationCreationContent(
    MutationId MutationId,
    string RelativePath,
    long Length,
    string Sha256,
    byte[] Bytes);

/// <summary>Conservative comparison of durable intent with current disk bytes.</summary>
public enum MutationEffectReconciliation
{
    /// <summary>Every original identity remains present.</summary>
    Original,

    /// <summary>Every authorized final identity is present.</summary>
    Applied,

    /// <summary>Neither complete identity set can be established.</summary>
    Indeterminate,
}

/// <summary>Plan-independent durable write intent and terminal receipt.</summary>
public sealed record MutationEffectRecord
{
    /// <summary>Approved forward creations only; absent on legacy intents and rollback effects.</summary>
    public IReadOnlyList<MutationCreationContent>? CreationContent { get; init; }

    /// <summary>Whether separately retained creation evidence must be available for recovery.</summary>
    public bool HasCreationContent { get; init; }

    /// <summary>Original text evidence for the authorized endpoints, retained before the write for cumulative diff reporting.</summary>
    public IReadOnlyDictionary<string, ExecutionArtifactReference?> OriginalFiles { get; init; } = new Dictionary<string, ExecutionArtifactReference?>();

    /// <summary>Version of this record, independent of historical plan checkpoints.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Host-derived retry identity, stable across replay of the same invocation.</summary>
    public required Guid EffectId { get; init; }

    /// <summary>Owning session.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Owning conversation run.</summary>
    public required RunId RunId { get; init; }

    /// <summary>Workspace at admission.</summary>
    public required WorkspaceId WorkspaceId { get; init; }

    /// <summary>Canonical repository identity for recovery across workspace bindings.</summary>
    public required string RepositoryIdentity { get; init; }

    /// <summary>Digest of the exact instructions; retry identity cannot authorize different arguments.</summary>
    public required string RequestIdentity { get; init; }

    /// <summary>Transaction identifier.</summary>
    public required MutationSetId MutationSetId { get; init; }

    /// <summary>Content-addressed exact before/after snapshot, published before write intent.</summary>
    public ExecutionArtifactReference? SnapshotArtifact { get; init; }

    /// <summary>Whether this record admitted a writer invocation; false records only an immutable rejection.</summary>
    public bool HasWriteIntent { get; init; } = true;

    /// <summary>Verified terminal outcome; null means intent was written but delivery remains uncertain.</summary>
    public SourceEditReceipt? Receipt { get; init; }
}

/// <summary>Extends the execution checkpoint owner with independently keyed edit intents.</summary>
public interface IMutationEffectStore
{
    /// <summary>Streams one owner's effects in durable insertion order for cumulative evidence without loading other runs.</summary>
    IAsyncEnumerable<MutationEffectRecord> ReadRunEffectsAsync(SessionId sessionId, RunId runId, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Run effect history is unavailable.");
    }

    /// <summary>Loads exact creation bytes only for an effect needing mixed-state recovery.</summary>
    Task<IReadOnlyList<MutationCreationContent>?> GetCreationContentAsync(Guid effectId, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Recovery creation evidence is unavailable.");
    }

    /// <summary>Streams unresolved metadata in bounded pages, releasing persistence readers before yielding.</summary>
    IAsyncEnumerable<MutationEffectRecord> ReadUnresolvedEffectsAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Unresolved effect streaming is unavailable.");
    }

    /// <summary>Atomically inserts immutable intent; false means the identity already exists.</summary>
    Task<bool> TryBeginEffectAsync(MutationEffectRecord record, CancellationToken cancellationToken = default);

    /// <summary>Gets the exact durable effect identity.</summary>
    Task<MutationEffectRecord?> GetEffectAsync(Guid effectId, CancellationToken cancellationToken = default);

    /// <summary>Persists the terminal outcome of an existing intent.</summary>
    Task CompleteEffectAsync(Guid effectId, SourceEditReceipt receipt, CancellationToken cancellationToken = default);

    /// <summary>Gets unresolved intents for a repository before allowing further writes.</summary>
    Task<IReadOnlyList<MutationEffectRecord>> GetUnresolvedEffectsAsync(string repositoryIdentity, CancellationToken cancellationToken = default);
}
