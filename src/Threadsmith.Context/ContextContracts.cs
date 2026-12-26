namespace Threadsmith.Context;

using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Typed evidence categories used by phase-specific context policy.</summary>
public enum EvidenceKind
{
    /// <summary>Repository structure and project inventory.</summary>
    RepositoryMap,

    /// <summary>Bounded source or configuration excerpt.</summary>
    SourceExcerpt,

    /// <summary>Compiler-aware symbol or project fact.</summary>
    SemanticFact,

    /// <summary>Normalized result from a governed tool.</summary>
    ToolResult,

    /// <summary>User constraint or acceptance-related fact.</summary>
    UserConstraint,

    /// <summary>Accepted decision that must survive reduction.</summary>
    Decision,

    /// <summary>Diagnostic or validation result.</summary>
    Diagnostic,

    /// <summary>Failure and attempted remedy.</summary>
    Failure,
}

/// <summary>Sensitivity classification carried into model-selection policy.</summary>
public enum EvidenceSensitivity
{
    /// <summary>No sensitive content is known.</summary>
    None,

    /// <summary>Repository content requires a profile that permits sensitive data.</summary>
    Sensitive,
}

/// <summary>Host-owned provenance for one evidence item.</summary>
public sealed record EvidenceProvenance
{
    /// <summary>Repository root used to normalize file dependencies.</summary>
    public string? RepositoryPath { get; init; }

    /// <summary>Repository-relative source path when applicable.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Optional one-based source range.</summary>
    public SourceRange? SourceRange { get; init; }

    /// <summary>Repository revision or baseline hash.</summary>
    public string? RepositoryRevision { get; init; }

    /// <summary>Tool invocation that produced the evidence.</summary>
    public ToolInvocationId? ToolInvocationId { get; init; }

    /// <summary>Compiler-awareness confidence at collection time.</summary>
    public SemanticConfidenceLevel SemanticConfidence { get; init; }

    /// <summary>Stable source description for non-file evidence.</summary>
    public required string Source { get; init; }

    /// <summary>Child run that produced joined evidence.</summary>
    public RunId? ChildRunId { get; init; }

    /// <summary>Child assignment that produced joined evidence.</summary>
    public AgentAssignmentId? AgentAssignmentId { get; init; }

    /// <summary>Configured model profile used by the child.</summary>
    public ModelProfileId? ModelProfileId { get; init; }

    /// <summary>Immutable baseline identity observed by the child.</summary>
    public string? BaselineIdentity { get; init; }
}

/// <summary>File version and optional range on which source evidence depends.</summary>
public sealed record EvidenceFileDependency(string Path, string? Sha256, SourceRange? Range = null, DateTimeOffset? ObservedAt = null);

/// <summary>One governed evidence item with provenance, relevance, and invalidation state.</summary>
public sealed record Evidence
{
    /// <summary>Stable evidence identity.</summary>
    public required EvidenceId EvidenceId { get; init; }

    /// <summary>Owning session.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Owning run when evidence is run-specific.</summary>
    public RunId? RunId { get; init; }

    /// <summary>Typed evidence category.</summary>
    public EvidenceKind Kind { get; init; }

    /// <summary>Sanitized, bounded content supplied to governed context.</summary>
    public required string Content { get; init; }

    /// <summary>Admitted raster references accompanying this evidence, without binary payloads.</summary>
    public IReadOnlyList<ImageArtifact> Images { get; init; } = [];

    /// <summary>Source and confidence metadata.</summary>
    public required EvidenceProvenance Provenance { get; init; }

    /// <summary>Collection timestamp.</summary>
    public DateTimeOffset CollectedAt { get; init; }

    /// <summary>Selection score from zero to one.</summary>
    public double Relevance { get; init; }

    /// <summary>Estimated content tokens.</summary>
    public int EstimatedTokens { get; init; }

    /// <summary>Sensitivity used by model-selection policy.</summary>
    public EvidenceSensitivity Sensitivity { get; init; }

    /// <summary>All source file dependencies; missing digests are not verified baseline evidence.</summary>
    public IReadOnlyList<EvidenceFileDependency> FileDependencies { get; init; } = [];

    /// <summary>Earliest host observation boundary of the semantic results used by this evidence.</summary>
    public DateTimeOffset? SemanticObservedAt { get; init; }

    /// <summary>Keys whose invalidation makes this evidence stale.</summary>
    public IReadOnlyList<string> InvalidationKeys { get; init; } = [];

    /// <summary>Whether the item is stale and excluded from new requests.</summary>
    public bool IsStale { get; init; }

    /// <summary>Inspectable stale reason.</summary>
    public string? StaleReason { get; init; }
}

/// <summary>Metadata and an optional bounded page from the same evidence revision.</summary>
public sealed record EvidencePage(Evidence Metadata, TextEvidenceReadResult? Page);

/// <summary>Stores governed evidence and applies queued invalidations at turn boundaries.</summary>
public interface IEvidenceStore
{
    /// <summary>Adds or replaces one evidence item.</summary>
    Task AddAsync(Evidence evidence, CancellationToken cancellationToken = default);

    /// <summary>
    /// Prepares every admission event, then adds or replaces the complete batch at one commit gate before
    /// subscribers observe it. Pre-commit failure or cancellation leaves the store unchanged; cancellation
    /// after commit does not roll producer state back.
    /// </summary>
    Task AddBatchAsync(
        IReadOnlyList<Evidence> evidence,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a complete batch only when the caller's synchronous commit arbiter succeeds at the same commit gate.
    /// Callers must keep inputs unchanged until completion. Host admission limits reject oversized batches
    /// before claiming the caller disposition; archive storage failure after that claim does not reject it.
    /// </summary>
    /// <exception cref="InvalidDataException">The batch exceeds host admission limits or repeats an identity.</exception>
    /// <returns>Whether both the caller disposition and evidence batch committed.</returns>
    Task<bool> TryAddBatchAsync(
        IReadOnlyList<Evidence> evidence,
        Func<bool> tryCommit,
        CancellationToken cancellationToken = default);

    /// <summary>Gets a detached session evidence snapshot.</summary>
    IReadOnlyList<Evidence> Snapshot(SessionId sessionId);

    /// <summary>Gets detached evidence for one run, optionally including run-neutral evidence, in collection order.</summary>
    IReadOnlyList<Evidence> SnapshotForRun(SessionId sessionId, RunId runId, bool includeRunNeutral = true);

    /// <summary>Streams ordered, payload-free context candidates from the selected run and optional run-neutral evidence.</summary>
    IAsyncEnumerable<EvidenceCandidate> QueryCandidatesAsync(
        SessionId sessionId,
        RunId runId,
        EvidenceArchiveOrder order,
        bool includeRunNeutral = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return EvidenceSelection.Order(
            SnapshotForRun(sessionId, runId, includeRunNeutral).Select(EvidenceSelection.Candidate),
            order).ToAsyncEnumerable();
    }

    /// <summary>Gets one detached evidence item without enumerating the session.</summary>
    Evidence? Find(SessionId sessionId, EvidenceId evidenceId)
    {
        return Snapshot(sessionId).FirstOrDefault(item => item.EvidenceId == evidenceId);
    }

    /// <summary>Gets one detached item, reading archived content only when necessary. This grants no recovery permission.</summary>
    Task<Evidence?> FindAsync(SessionId sessionId, EvidenceId evidenceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Find(sessionId, evidenceId));
    }

    /// <summary>Recovers a selected candidate only if its content and context eligibility remain unchanged. Grants no permission.</summary>
    Task<Evidence?> FindCandidateAsync(EvidenceCandidate candidate, CancellationToken cancellationToken = default)
    {
        // Validate the candidate before consulting resident evidence.
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(FindMatchingResident());

        // Return resident evidence only when its identity still matches.
        Evidence? FindMatchingResident()
        {
            var item = Find(candidate.Metadata.SessionId, candidate.Metadata.EvidenceId);

            // Compare only evidence that remains resident.
            if (item is not null)
            {
                var current = EvidenceSelection.Candidate(item);

                // Require the same content and eligibility revision.
                if (EvidenceSelection.Matches(candidate, current.Metadata, current.ContentHash))
                {
                    return item;
                }
            }

            return null;
        }
    }

    /// <summary>Gets payload-free metadata before an authorized bounded read.</summary>
    async Task<Evidence?> FindMetadataAsync(SessionId sessionId, EvidenceId evidenceId, CancellationToken cancellationToken = default)
    {
        var item = await FindAsync(sessionId, evidenceId, cancellationToken);
        return item is null ? null : item with { Content = string.Empty };
    }

    /// <summary>
    /// Checks payload-free metadata through the caller's predicate before reading a bounded page.
    /// The caller must check request authority before calling. A null page means the predicate rejected
    /// the item or its exact payload revision is unavailable; storage never grants recovery permission.
    /// </summary>
    async Task<EvidencePage?> ReadPageAsync(
        SessionId sessionId,
        EvidenceId evidenceId,
        Func<Evidence, bool> shouldRead,
        int startLine,
        int? endLine,
        int startColumn,
        int maximumCharacters,
        CancellationToken cancellationToken = default)
    {
        // Validate the read predicate and resolve the evidence item.
        ArgumentNullException.ThrowIfNull(shouldRead);
        var item = await FindAsync(sessionId, evidenceId, cancellationToken);

        // Return no page when the evidence item is absent.
        if (item is null)
        {
            return null;
        }

        // Apply the predicate to metadata before reading a bounded page.
        var metadata = item with { Content = string.Empty };
        var page = shouldRead(metadata)
            ? new CapturedTextDocument(item.Content).Read(startLine, endLine, startColumn, maximumCharacters)
            : null;
        return new EvidencePage(metadata, page);
    }

    /// <summary>Copies one session's detached governed evidence into another session.</summary>
    void CopySession(SessionId sourceSessionId, SessionId destinationSessionId);

    /// <summary>Copies owned evidence without loading the complete archived session.</summary>
    Task CopySessionAsync(SessionId sourceSessionId, SessionId destinationSessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CopySession(sourceSessionId, destinationSessionId);
        return Task.CompletedTask;
    }

    /// <summary>Releases resident run-owned resources after producers and dependent admission have stopped.</summary>
    Task ReleaseRunAsync(SessionId sessionId, RunId runId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Releases resident session evidence and local invalidation state after producers stop; archive associations remain intact.</summary>
    Task ReleaseSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Queues a session-scoped invalidation without changing the current turn snapshot.</summary>
    void QueueInvalidation(SessionId sessionId, string key, string reason);

    /// <summary>Invalidates only evidence collected before the authoritative change boundary.</summary>
    void QueueInvalidation(SessionId sessionId, string key, string reason, DateTimeOffset changedAt)
    {
        QueueInvalidation(sessionId, key, reason);
    }

    /// <summary>Applies one session's queued invalidations and returns the newly stale item count.</summary>
    Task<int> ApplyInvalidationsAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default);
}

/// <summary>One model-visible tool contract included in governed context.</summary>
public sealed record ContextToolSchema(
    string Id,
    string Description,
    string JsonSchema,
    bool PreferStrictArguments = false)
{
    /// <summary>Host-only renderer used when governed model selection changes the receiving profile.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string>? DescriptionResolver { get; init; }
}

/// <summary>Input state for one phase-specific context assembly.</summary>
public sealed record ContextAssemblyRequest
{
    /// <summary>Owning session.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Owning run.</summary>
    public required RunId RunId { get; init; }

    /// <summary>Current execution phase.</summary>
    public RunPhase Phase { get; init; }

    /// <summary>Explicit task state.</summary>
    public required TaskSpecification Task { get; init; }

    /// <summary>Normalized repository root used to resolve append files.</summary>
    public required string RepositoryPath { get; init; }

    /// <summary>Stable repository identity used for repository-scoped local memory.</summary>
    public string? RepositoryIdentity { get; init; }

    /// <summary>Whether host tool enable/deny policy permits automatic memory injection.</summary>
    public bool RepositoryMemoriesEnabled { get; init; } = true;

    /// <summary>Immutable effective memory limits for the current turn.</summary>
    public RepositoryMemoryOptions? RepositoryMemoryOptions { get; init; }

    /// <summary>Current user request including steering, when more recent than the archived user message.</summary>
    public string? RepositoryMemoryCurrentInstruction { get; init; }

    /// <summary>Normalized applicability hints observed during this user turn.</summary>
    public IReadOnlyList<string> RepositoryMemoryConcepts { get; init; } = [];

    /// <summary>Provenance of current instruction eligibility hints.</summary>
    public MemoryIntentSnapshot? MemoryIntentConcepts { get; init; }

    /// <summary>Current instruction revision.</summary>
    public long MemoryIntentEpoch { get; init; }

    /// <summary>Configured prohibited repository paths.</summary>
    public IReadOnlyList<string> ProhibitedPaths { get; init; } = [];

    /// <summary>Repository-relative file or directory scope used for hierarchical instructions.</summary>
    public string? WorkingScope { get; init; }

    /// <summary>Monotonic trust/policy generation included in instruction identity.</summary>
    public long TrustGeneration { get; init; }

    /// <summary>How canonical tool schemas are transported to the selected adapter.</summary>
    public ToolTransportMode ToolTransportMode { get; init; } = ToolTransportMode.Native;

    /// <summary>Tool contracts currently available to the model.</summary>
    public IReadOnlyList<ContextToolSchema> ToolSchemas { get; init; } = [];

    /// <summary>Optional tool advertised and budgeted only for surviving owned historical receipts.</summary>
    public ContextToolSchema? ReceiptRecoveryTool { get; init; }

    /// <summary>Required model features for this request.</summary>
    public ModelCapabilitySet RequiredCapabilities { get; init; } = new();

    /// <summary>Hard model-selection constraints.</summary>
    public ModelSelectionConstraints ModelConstraints { get; init; } = new();

    /// <summary>User or session default model, which takes precedence over advisory hints.</summary>
    public ModelProfileId? DefaultModelProfileId { get; init; }

    /// <summary>Transient host context visible only to the current assembled request.</summary>
    public IReadOnlyList<string> CurrentTurnHostContext { get; init; } = [];

    /// <summary>Request-local host-owned model messages appended to the assembled request.</summary>
    public IReadOnlyList<ModelMessage> AdditionalMessages { get; init; } = [];

    /// <summary>Images appended by the active turn after frozen context; reserve capacity without duplicating their messages.</summary>
    public IReadOnlyList<ImageArtifact> ContinuationImages { get; init; } = [];

    /// <summary>Evidence already represented by this turn's continuation groups or successfully compacted summaries.</summary>
    public IReadOnlyList<EvidenceId> ActiveTurnEvidenceIds { get; init; } = [];

    /// <summary>Authoritative archived current user message.</summary>
    public ConversationMessageId? CurrentMessageId { get; init; }

    /// <summary>Session override for future conversation selection.</summary>
    public ConversationContextMode? ConversationModeOverride { get; init; }

    /// <summary>Layer supplying the optional mode override.</summary>
    public string? ConversationModeSource { get; init; }

    /// <summary>Receiving profile used for this provisional rendering attempt.</summary>
    internal ModelProfileId? PromptProfileId { get; init; }

    /// <summary>Profiles already rendered while resolving model-specific capacity.</summary>
    internal IReadOnlySet<ModelProfileId> AttemptedPromptProfiles { get; init; } = new HashSet<ModelProfileId>();
}

/// <summary>Governed model input and its inspectable execution record.</summary>
public sealed record ContextAssemblyResult(
    string ModelInput,
    WorkloadClass WorkloadClass,
    ModelCapabilitySet RequiredCapabilities,
    ModelSelectionConstraints ModelConstraints,
    ModelResolution? ModelResolution,
    ContextInspectionProjection Inspection,
    IReadOnlyList<ModelMessage>? Messages = null,
    ModelRequestLayout? Layout = null,
    ModelWireEstimate? WireEstimate = null,
    string? ToolInventoryDigest = null,
    string? InstructionBundleDigest = null,
    ModelProviderInstructions? ProviderInstructions = null,
    IReadOnlyList<RepositoryMemoryInclusion>? RepositoryMemoryInclusions = null,
    bool MemoryConceptResolutionPending = false);

/// <summary>Assembles model input from explicit state rather than transcript replay.</summary>
public interface IContextAssembler
{
    /// <summary>Builds one governed request and records its inspection snapshot.</summary>
    Task<ContextAssemblyResult> AssembleAsync(
        ContextAssemblyRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Gets the most recent detached inspection record for a run.</summary>
    ContextInspectionProjection? GetInspection(RunId runId);

    /// <summary>Records one bounded pre-sampling active-turn assessment.</summary>
    Task UpdateActiveTurnInspectionAsync(
        SessionId sessionId,
        RunId runId,
        ActiveTurnCompactionInspectionProjection activeTurn,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>Records request-local visible source frontier counts without source content.</summary>
    Task UpdateVisibleSourceFrontierInspectionAsync(
        SessionId sessionId,
        RunId runId,
        VisibleSourceFrontierInspectionProjection visibleSourceFrontier,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>Records the receipt outcome only after a provider submission has proceeded.</summary>
    Task UpdateRepositoryMemoryDispatchInspectionAsync(
        SessionId sessionId,
        RunId runId,
        RepositoryMemoryDispatchInspection dispatch,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>Invalidates every cached inspection after a shared model-selection change.</summary>
    void InvalidateInspections();
}

/// <summary>One configured prompt-append asset after sanitization and versioning.</summary>
public sealed record PromptAppendSegment(
    string Id,
    string Version,
    string ContentHash,
    string SourcePath,
    int Position,
    string Content);

/// <summary>Parameters for safe project prompt-append loading.</summary>
public sealed record PromptAppendLoadRequest(
    string RepositoryPath,
    IReadOnlyList<string> ConfiguredPaths,
    IReadOnlyList<string> ProhibitedPaths);

/// <summary>Kind of repository instruction source.</summary>
public enum RepositoryInstructionSourceKind
{
    /// <summary>Applicable hierarchical AGENTS.md file.</summary>
    Agents,

    /// <summary>Configured prompt-append asset.</summary>
    PromptAppend,
}

/// <summary>One confined normalized source in an instruction bundle.</summary>
public sealed record RepositoryInstructionSource(
    RepositoryInstructionSourceKind Kind,
    string Id,
    string RelativePath,
    string Version,
    string Content,
    int Position);

/// <summary>Deterministic repository instruction bundle resolved at a turn boundary.</summary>
public sealed record RepositoryInstructionBundle
{
    /// <summary>Canonical repository root.</summary>
    public required string RepositoryRoot { get; init; }

    /// <summary>Canonical repository-relative working scope.</summary>
    public required string WorkingScope { get; init; }

    /// <summary>Ordered parent-to-child AGENTS.md and configured append sources.</summary>
    public IReadOnlyList<RepositoryInstructionSource> Sources { get; init; } = [];

    /// <summary>Exact bundle identity and content digest.</summary>
    public required string Digest { get; init; }
}

/// <summary>Resolves confined hierarchical repository instructions at each turn boundary.</summary>
public interface IRepositoryInstructionResolver
{
    /// <summary>Resolves and fingerprints the applicable source chain.</summary>
    Task<RepositoryInstructionBundle> ResolveAsync(
        string repositoryPath,
        string? workingScope,
        IReadOnlyList<PromptAppendSegment> promptAppends,
        IReadOnlyList<string> prohibitedPaths,
        long trustGeneration,
        CancellationToken cancellationToken = default);

    /// <summary>Invalidates cached bundles after watcher loss or repository-wide change.</summary>
    void InvalidateRepository(string repositoryPath);
}

/// <summary>Loads ordered, bounded, versioned project prompt-append assets.</summary>
public interface IPromptAppendLoader
{
    /// <summary>Loads the current turn-boundary snapshot.</summary>
    Task<IReadOnlyList<PromptAppendSegment>> LoadAsync(
        PromptAppendLoadRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Queues one repository-relative or absolute append path for next-boundary refresh.</summary>
    void QueueInvalidation(string repositoryPath, string path);

    /// <summary>Queues all cached append paths for a repository for next-boundary refresh.</summary>
    void QueueRepositoryInvalidation(string repositoryPath);
}

/// <summary>Outcome of one advisory model-preference hint.</summary>
public sealed record ModelHintResolution(string Source, ModelProfileId ProfileId, string Reason);

/// <summary>Host-owned per-request model resolution and rationale.</summary>
public sealed record ModelResolution(
    ModelProfileId ProfileId,
    int ContextWindow,
    int MaximumOutputTokens,
    IReadOnlyList<ModelHintResolution> AppliedHints,
    IReadOnlyList<ModelHintResolution> IgnoredHints,
    IReadOnlyList<string> Rationale,
    int RequestOutputTokenReserve = 0)
{
    /// <summary>Provider model identifier used for advisory image estimates, not the profile alias.</summary>
    public string? ModelId { get; init; }

    /// <summary>Validated model default used when reasoning cannot be disabled.</summary>
    public ReasoningLevel DefaultReasoningLevel { get; init; } = ReasoningLevel.None;

    /// <summary>Whether the resolved model permits reasoning off; null retains legacy behavior.</summary>
    public bool? SupportsReasoningOff { get; init; }

    /// <summary>Reviewed pricing used for conservative execution-budget admission.</summary>
    public ModelCostMetadata? Cost { get; init; }

    /// <summary>Whether the provider enforces the request-specific output ceiling.</summary>
    public bool EnforcesRequestOutputTokenLimit { get; init; } = true;

    /// <summary>Gets the effective per-request reserve, including compatibility for older callers.</summary>
    public int EffectiveRequestOutputTokenReserve => RequestOutputTokenReserve > 0
        ? RequestOutputTokenReserve
        : MaximumOutputTokens;
}

/// <summary>Provides a turn-boundary snapshot of active advisory model hints.</summary>
public interface IModelPreferenceSnapshotProvider
{
    /// <summary>Gets detached hints for a workload.</summary>
    IReadOnlyList<ModelPreferenceHint> Snapshot(WorkloadClass workloadClass);
}

/// <summary>Resolves a configured model under host policy and advisory hints.</summary>
public interface IModelResolver
{
    /// <summary>Gets the largest configured input capacity available for provisional evidence admission.</summary>
    int MaximumInputTokenBudget { get; }

    /// <summary>Resolves a configured model and records applied and ignored hints.</summary>
    ModelResolution Resolve(
        WorkloadClass workloadClass,
        ModelCapabilitySet requiredCapabilities,
        ModelSelectionConstraints constraints,
        ModelProfileId? defaultModelProfileId = null);
}
