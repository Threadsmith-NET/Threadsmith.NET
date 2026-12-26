namespace Threadsmith.Workspaces;

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;

/// <summary>Repository-aware copy-on-write staging, conflict detection, commit, and rollback.</summary>
public sealed class TransactionalWorkspace : ITransactionalWorkspace
{
    private const long _defaultMaximumBaselineContentBytes = 256L * 1024 * 1024;
    private static readonly Histogram<long> _mutationSize = WorkspaceMutationMetrics.Meter.CreateHistogram<long>(
        "threadsmith.workspace.mutation.characters");

    private static readonly Counter<long> _conflicts = WorkspaceMutationMetrics.Meter.CreateCounter<long>(
        "threadsmith.workspace.mutation.conflicts");

    private static readonly Counter<long> _recoveryBytes = WorkspaceMutationMetrics.Meter.CreateCounter<long>(
        "threadsmith.workspace.recovery.bytes",
        "By",
        "Cumulative bytes successfully materialized after registration; materialization is first or refresh, not retained size.");

    private static readonly Counter<long> _rollbacks = WorkspaceMutationMetrics.Meter.CreateCounter<long>(
        "threadsmith.workspace.mutation.rollbacks");

    private readonly IDomainEventStream _events;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<TransactionalWorkspace> _logger;
    private readonly long _maximumBaselineContentBytes;
    private readonly WorkspaceResourceLimits _resourceLimits;
    private readonly StringComparison _pathComparison;
    private readonly StringComparer _pathComparer;
    private readonly IMutationApprovalPolicy _mutationApprovalPolicy;
    private readonly ISemanticHostMutationAttribution? _semanticMutationAttribution;
    private readonly Dictionary<MutationSetId, StagingState> _staging = [];
    private readonly IMutationTransactionObserver _transactionObserver;
    private readonly EffectiveSessionPolicy? _baselineSecurityPolicy;
    private Dictionary<string, BaselineFileSnapshot> _baselineFiles;
    private Dictionary<string, WorkspaceFileHash> _baselineIdentities;
    private bool _disposed;
    private MutationSetId? _lastCommittedMutationSetId;

    private TransactionalWorkspace(
        WorkspaceBaseline baseline,
        IDomainEventStream events,
        WorkspaceIsolation? isolation = null,
        ILogger<TransactionalWorkspace>? logger = null,
        long maximumBaselineContentBytes = _defaultMaximumBaselineContentBytes,
        IMutationApprovalPolicy? mutationApprovalPolicy = null,
        IMutationTransactionObserver? transactionObserver = null,
        ISemanticHostMutationAttribution? semanticMutationAttribution = null,
        WorkspaceResourceLimits? resourceLimits = null)
    {
        // Validate required baseline services before configuring workspace ownership.
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(events);

        // Reject an invalid baseline storage limit.
        if (maximumBaselineContentBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumBaselineContentBytes));
        }

        // Require a workspace identity for the baseline.
        if (baseline.WorkspaceId == default)
        {
            throw new ArgumentException("A transactional baseline requires a workspace id.", nameof(baseline));
        }

        // Resolve resource, path, and policy ownership for this baseline.
        Baseline = baseline;
        _events = events;
        _logger = logger ?? NullLogger<TransactionalWorkspace>.Instance;
        _resourceLimits = resourceLimits ?? new WorkspaceResourceLimits { MaximumBaselineContentBytes = maximumBaselineContentBytes };
        _resourceLimits.Validate();
        _maximumBaselineContentBytes = _resourceLimits.MaximumBaselineContentBytes;
        var caseSensitiveFileSystem = IsCaseSensitiveFileSystem(baseline.RepositoryPath);
        _pathComparison = caseSensitiveFileSystem
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        _pathComparer = caseSensitiveFileSystem
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;
        _mutationApprovalPolicy = mutationApprovalPolicy ?? new MutationApprovalPolicyService();
        _baselineSecurityPolicy = baseline.SecurityPolicy ?? _mutationApprovalPolicy.SecurityPolicy;
        _semanticMutationAttribution = semanticMutationAttribution;
        _transactionObserver = transactionObserver ?? NullMutationTransactionObserver.Instance;
        Isolation = isolation ?? new WorkspaceIsolation(
            WorkspaceIsolationMode.TrackedInPlace,
            baseline.RepositoryPath,
            baseline.GitRevision);
        _baselineFiles = new Dictionary<string, BaselineFileSnapshot>(_pathComparer);
        _baselineIdentities = new Dictionary<string, WorkspaceFileHash>(_pathComparer);
    }

    /// <summary>Captures immutable baseline content without blocking a caller thread.</summary>
    public static Task<TransactionalWorkspace> CreateAsync(
        WorkspaceBaseline baseline,
        IDomainEventStream events,
        WorkspaceIsolation? isolation = null,
        ILogger<TransactionalWorkspace>? logger = null,
        long maximumBaselineContentBytes = _defaultMaximumBaselineContentBytes,
        IMutationApprovalPolicy? mutationApprovalPolicy = null,
        ISemanticHostMutationAttribution? semanticMutationAttribution = null,
        WorkspaceResourceLimits? resourceLimits = null,
        CancellationToken cancellationToken = default)
    {
        // Use the shared creation path with immediate recovery capture.
        return CreateAsync(
            baseline,
            events,
            isolation,
            logger,
            maximumBaselineContentBytes,
            mutationApprovalPolicy,
            semanticMutationAttribution,
            resourceLimits,
            capturedFiles: null,
            deferRecovery: false,
            cancellationToken);
    }

    /// <inheritdoc />
    public WorkspaceBaseline Baseline { get; private set; }

    /// <inheritdoc />
    public WorkspaceIsolation Isolation { get; }

    /// <inheritdoc />
    public bool AllowsExternalEditPaths => _mutationApprovalPolicy.BypassesMutationPermissions;

    /// <inheritdoc />
    public async Task VerifyBaselineAsync(
        IReadOnlyList<string> additionalPaths,
        CancellationToken cancellationToken = default)
    {
        // Validate requested paths and acquire exclusive baseline admission.
        ArgumentNullException.ThrowIfNull(additionalPaths);
        await _gate.WaitAsync(cancellationToken);

        // Verify repository inputs against one retained baseline generation.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Reject added inputs before checking retained baseline identities.
            foreach (var fullPath in RepositoryLifecycle.EnumerateBaselineFiles(
                Isolation.RepositoryPath,
                Baseline.ApprovedRoots ?? ["."],
                Baseline.ProhibitedPaths ?? [],
                requireComplete: true,
                cancellationToken))
            {
                var path = Path.GetRelativePath(Isolation.RepositoryPath, fullPath).Replace('\\', '/');

                // Reject files that were not in the captured baseline.
                if (!_baselineIdentities.ContainsKey(path))
                {
                    throw new InvalidDataException(
                        $"Repository input '{path}' was added since the validation baseline. Previous validation evidence cannot be reused; fresh validation is required.");
                }
            }

            // After excluding added inputs, verify retained and explicitly requested endpoint identities.
            var paths = _baselineIdentities.Keys.Concat(additionalPaths.Select(NormalizeRelativePath))
                .Distinct(_pathComparer);

            // Compare each retained input with its current file identity.
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var expected = _baselineIdentities.GetValueOrDefault(path)?.Sha256;
                var fullPath = ResolveConfinedPath(path, mustExist: false);
                var actual = File.Exists(fullPath)
                    ? await HashFileAsync(fullPath, cancellationToken)
                    : null;

                // Require fresh validation when a baseline input changes.
                if (!HashesEqual(expected, actual))
                {
                    throw new InvalidDataException(
                        $"Repository file '{path}' changed since the validation baseline. Previous validation evidence cannot be reused; fresh validation is required.");
                }
            }
        }

        // Release the gate after all baseline checks finish.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<string?> ReadBaselineTextAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        // Serialize baseline reads with capture and promotion.
        await _gate.WaitAsync(cancellationToken);

        // Capture recovery content before returning immutable baseline text.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var normalized = NormalizeRelativePath(relativePath);
            await HydrateBaselinesAsync([normalized], cancellationToken);
            return _baselineFiles.GetValueOrDefault(normalized)?.Text;
        }

        // Release the gate after reading baseline text.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<string?> ReadStagedTextAsync(
        MutationSetId mutationSetId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        // Normalize the endpoint and acquire consistent staging access.
        var normalized = NormalizeRelativePath(relativePath);
        await _gate.WaitAsync(cancellationToken);

        // Read the requested staged endpoint while its state is locked.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Require the requested staged mutation set.
            if (!_staging.TryGetValue(mutationSetId, out var state))
            {
                throw new KeyNotFoundException($"Mutation set '{mutationSetId}' is not staged.");
            }

            return state.Files.TryGetValue(normalized, out var file) ? file.FinalText : null;
        }

        // Release the gate after reading staged text.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<StagedMutationSet> StageAsync(
        MutationSet mutationSet,
        CancellationToken cancellationToken = default)
    {
        return StageCoreAsync(mutationSet, publishReviewEvents: true, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<MutationPreview> SetPreviewEnabledAsync(
        MutationSetId mutationSetId,
        MutationId mutationId,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        // Serialize preview changes with other staged mutation operations.
        await _gate.WaitAsync(cancellationToken);

        // Update preview flags within one consistent staging state.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Change preview settings only before the staged set is committed.
            if (!_staging.TryGetValue(mutationSetId, out var state) || state.IsCommitted)
            {
                throw new InvalidOperationException("Only an uncommitted staged set can change preview settings.");
            }

            // Update only the requested mutation preview flag.
            var found = false;
            Mutation[] mutations = [.. state.MutationSet.Mutations.Select(item =>
            {
                // Preserve preview settings for other mutations.
                if (item.MutationId != mutationId)
                {
                    return item;
                }

                found = true;
                return item with { PreviewEnabled = isEnabled };
            })];

            // Reject a mutation that is not in this staged set.
            if (!found)
            {
                throw new KeyNotFoundException($"Mutation '{mutationId}' is not in the staged set.");
            }

            // Retain the revised preview before publishing its review event.
            var mutationSet = state.MutationSet with { Mutations = mutations };
            state.MutationSet = mutationSet;
            MutationDiff[] changes = [.. state.Preview.Changes.Select(change =>
                change.MutationId == mutationId
                    ? change with { PreviewEnabled = isEnabled }
                    : change)];
            state.Preview = state.Preview with { Changes = changes };
            await _events.PublishAsync(
                new MutationSetProposed(
                    mutationSet.SessionId,
                    DateTimeOffset.UtcNow,
                    mutationSet.MutationSetId,
                    state.Preview,
                    mutationSet.RequiredApproval,
                    state.ApprovalId,
                    Isolation.Mode)
                {
                    SchemaVersion = 2,
                    RunId = mutationSet.RunId,
                },
                cancellationToken);
            return state.Preview;
        }

        // Release the gate after updating and publishing preview state.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<MutationEffectSnapshot> CaptureEffectAsync(
        MutationSetId mutationSetId,
        MutationApproval approval,
        CancellationToken cancellationToken = default)
    {
        // Validate approval and serialize effect capture with workspace writes.
        ArgumentNullException.ThrowIfNull(approval);
        await _gate.WaitAsync(cancellationToken);

        // Capture authorized endpoint identities under exclusive workspace admission.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Record effect intent only for an uncommitted staged set.
            if (!_staging.TryGetValue(mutationSetId, out var state) || state.IsCommitted)
            {
                throw new InvalidOperationException("Only an uncommitted staged set can record new effect intent.");
            }

            var approved = SelectAuthorizedMutations(state, approval);
            var conflicts = await DetectConflictsAsync(approved, captureRecovery: false, cancellationToken);

            // Reject effect capture when approved endpoints have changed.
            if (conflicts.Count > 0)
            {
                throw new WorkspaceConflictException(new ConflictReport(mutationSetId, conflicts));
            }

            // Build the authorized final endpoints and identify move paths.
            var files = approved.Length == state.MutationSet.Mutations.Count ? state.Files : BuildStagedFiles(approved);
            var movedPaths = approved.Where(mutation => mutation.Type == MutationType.MoveFile)
                .SelectMany(mutation => new[] { mutation.RelativePath, mutation.DestinationRelativePath ?? mutation.RelativePath })
                .Select(NormalizeRelativePath).ToHashSet(_pathComparer);
            var lastCreations = new Dictionary<string, Mutation>(_pathComparer);

            // Keep the last approved creation for each endpoint.
            foreach (var mutation in approved.Where(mutation => mutation.Type == MutationType.CreateFile))
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastCreations[NormalizeRelativePath(mutation.RelativePath)] = mutation;
            }

            // Retain replay bytes only for new creations, excluding endpoints involved in moves.
            var creations = new List<MutationCreationContent>();

            // Collect replay content for new final files.
            foreach (var file in files.Values.Where(file => file.Original is null && file.FinalText is not null))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Exclude moved endpoints from creation replay.
                if (!movedPaths.Contains(file.RelativePath) && lastCreations.TryGetValue(file.RelativePath, out var mutation))
                {
                    var bytes = file.EncodeFinal();
                    creations.Add(new(mutation.MutationId, file.RelativePath, bytes.LongLength, Hash(bytes), bytes));
                }
            }

            // Capture approved endpoint identities and replay bytes together.
            var snapshot = new MutationEffectSnapshot(
                mutationSetId,
                approved.Select(item => item.MutationId).ToArray(),
                files.Values.Select(file => new MutationEndpointSnapshot(
                    file.RelativePath,
                    file.Original?.Sha256,
                    file.FinalSha256)
                {
                    FinalBytes = file.FinalText is null ? null : file.EncodeFinal(),
                }).ToArray())
            {
                CreationContent = creations,
            };
            ValidateCreationContent(snapshot, creations, cancellationToken);
            return snapshot;
        }

        // Release the gate after capturing effect intent.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void ValidateEditPaths(IEnumerable<string> relativePaths)
    {
        _mutationApprovalPolicy.ValidatePaths(relativePaths, Isolation.RepositoryPath);
    }

    /// <inheritdoc />
    public async Task<MutationEffectReconciliation> ReconcileEffectAsync(
        MutationEffectSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        // Validate effect evidence before reading endpoint identities.
        ArgumentNullException.ThrowIfNull(snapshot);

        // Reject effects with no endpoints or too many endpoints.
        if (snapshot.Endpoints.Count == 0 || snapshot.Endpoints.Count > _resourceLimits.MaximumMutations * 2)
        {
            throw new InvalidDataException("The effect contains no bounded endpoint identities.");
        }

        await _gate.WaitAsync(cancellationToken);

        // Compare current endpoints with original and applied effect states.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var original = true;
            var applied = true;

            // Compare all current endpoints with both complete effect states.
            foreach (var endpoint in snapshot.Endpoints)
            {
                var current = await ReadCurrentHashAsync(endpoint.RelativePath, cancellationToken);
                original &= HashesEqual(endpoint.BeforeSha256, current);
                applied &= HashesEqual(endpoint.AfterSha256, current);
            }

            return applied && !original ? MutationEffectReconciliation.Applied
                : original ? MutationEffectReconciliation.Original : MutationEffectReconciliation.Indeterminate;
        }

        // Release the gate after effect reconciliation.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task ValidateRecoveryAuthorityAsync(MutationEffectSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        // Validate the snapshot and acquire consistent recovery policy access.
        ArgumentNullException.ThrowIfNull(snapshot);
        await _gate.WaitAsync(cancellationToken);

        // Check recovery authority against current workspace policy.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CheckRecoveryAuthority(snapshot, requireDistinctDestinations: false, cancellationToken);
        }

        // Release the gate after recovery authority validation.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<MutationEffectReconciliation> RecoverMissingCreationsAsync(
        MutationEffectSnapshot snapshot,
        IReadOnlyList<MutationCreationContent> creations,
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        // Validate replay inputs before acquiring workspace recovery admission.
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(creations);
        await _gate.WaitAsync(cancellationToken);

        // Validate the partial effect before publishing missing creation content.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Require bounded creation evidence and an owning session.
            if (sessionId == default || snapshot.Endpoints.Count == 0
                || snapshot.Endpoints.Count > _resourceLimits.MaximumMutations * 2
                || creations.Count == 0 || creations.Count > _resourceLimits.MaximumMutations)
            {
                throw new InvalidDataException("Recovery lacks bounded approved creation evidence.");
            }

            // Bind replay content to current authority and exact approved endpoints.
            CheckRecoveryAuthority(snapshot, requireDistinctDestinations: true, cancellationToken);
            var content = ValidateCreationContent(snapshot, creations, cancellationToken);

            // Admit only a partial effect whose remaining work consists of approved missing creations.
            var missing = new List<MutationCreationContent>();
            var changedFinal = false;

            // Find missing approved creations without accepting other unfinished operations.
            foreach (var endpoint in snapshot.Endpoints)
            {
                var current = await ReadCurrentHashAsync(endpoint.RelativePath, cancellationToken);

                // Accept an endpoint that already has its final identity.
                if (HashesEqual(current, endpoint.AfterSha256))
                {
                    changedFinal |= !HashesEqual(endpoint.BeforeSha256, endpoint.AfterSha256);
                }

                // Retain an absent endpoint only when approved creation bytes exist.
                else if (current is null && endpoint.BeforeSha256 is null
                    && content.TryGetValue(NormalizeRelativePath(endpoint.RelativePath), out var creation))
                {
                    missing.Add(creation);
                }

                // Preserve unexpected endpoint states instead of replaying them.
                else
                {
                    throw new InvalidDataException("Recovery is blocked by unexpected bytes or a remaining operation other than an approved missing creation.");
                }
            }

            // Recover only a partial effect with missing creations.
            if (!changedFinal || missing.Count == 0)
            {
                throw new InvalidDataException("Recovery requires a partially applied effect with at least one changed endpoint already final and a missing approved creation.");
            }

            // Track expected recovery writes and successfully published paths.
            SemanticHostMutationRegistration? attribution = null;
            var published = new List<string>();

            // Publish missing creations with expected-write attribution.
            try
            {
                // Register expected recovery writes before publication.
                if (_semanticMutationAttribution is not null)
                {
                    var expectations = missing.Select(creation =>
                    {
                        using var stream = new MemoryStream(creation.Bytes, writable: false);
                        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                        return new SemanticHostWriteExpectation(creation.RelativePath, GetSemanticContentIdentity(reader.ReadToEnd()), false, null, false);
                    }).ToArray();

                    // Register decoded final identities before recovery writes begin.
                    attribution = await _semanticMutationAttribution.RegisterExpectedWritesAsync(
                        sessionId, Baseline.WorkspaceId, snapshot.MutationSetId, expectations, cancellationToken);
                }

                // Publish each missing creation without overwriting a current file.
                foreach (var creation in missing)
                {
                    await _transactionObserver.ObserveAsync(MutationTransactionPoint.BeforeFinalPublication, creation.RelativePath, cancellationToken);
                    var destination = ResolveConfinedPath(NormalizeRelativePath(creation.RelativePath), mustExist: false);
                    await AtomicFileWriter.WriteAsync(
                        destination,
                        creation.Bytes,
                        overwrite: false,
                        () =>
                        {
                            ValidateLiveRecoveryAuthority(cancellationToken);
                            ValidateRecoveryDestination(creation.RelativePath, cancellationToken);
                        },
                        cancellationToken);
                    published.Add(creation.RelativePath);
                    await _transactionObserver.ObserveAsync(MutationTransactionPoint.AfterFinalPublication, creation.RelativePath, cancellationToken);
                }

                // Verify the whole effect, not just the creations published during this recovery.
                foreach (var endpoint in snapshot.Endpoints)
                {
                    // Require every recovered endpoint to have its final identity.
                    if (!HashesEqual(await ReadCurrentHashAsync(endpoint.RelativePath, cancellationToken), endpoint.AfterSha256))
                    {
                        throw new IOException("Recovery final verification failed; current files were preserved and the original intent remains unresolved.");
                    }
                }

                return MutationEffectReconciliation.Applied;
            }

            // Complete attribution for the recovery files that were published.
            finally
            {
                await CompleteSemanticWriteAttributionAsync(attribution, published, snapshot.MutationSetId);
            }
        }

        // Release workspace admission after recovery processing.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<MutationCommitResult> CommitAsync(
        MutationSetId mutationSetId,
        MutationApproval approval,
        CancellationToken cancellationToken = default)
    {
        // Validate approval and acquire exclusive commit admission.
        ArgumentNullException.ThrowIfNull(approval);
        await _gate.WaitAsync(cancellationToken);

        // Commit only the authorized subset while workspace state is locked.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Require the staged set before selecting commit authority.
            if (!_staging.TryGetValue(mutationSetId, out var state))
            {
                throw new KeyNotFoundException($"Mutation set '{mutationSetId}' is not staged.");
            }

            // Prevent a second commit of the same set.
            if (state.IsCommitted)
            {
                throw new InvalidOperationException("The mutation set is already committed.");
            }

            var approved = SelectAuthorizedMutations(state, approval);

            var conflicts = await DetectConflictsAsync(approved, captureRecovery: false, cancellationToken);

            // Reject commit before any write when current endpoints conflict.
            if (conflicts.Count > 0)
            {
                _conflicts.Add(conflicts.Count);
                throw new WorkspaceConflictException(new ConflictReport(mutationSetId, conflicts));
            }

            // Prepare endpoint state and ownership tracking for commit compensation.
            var files = approved.Length == state.MutationSet.Mutations.Count
                ? state.Files
                : BuildStagedFiles(approved);
            var temporaryFiles = new Dictionary<string, string>(_pathComparer);
            var changed = new List<string>();
            var ownedEndpoints = new Dictionary<string, string?>(StringComparer.Ordinal);
            SemanticHostMutationRegistration? semanticAttributionRegistration = null;
            state.CommitAttempted = true;

            // Prepare and publish the commit with compensation on failure.
            try
            {
                // Materialize every final payload in temporary files before removing baseline endpoints.
                foreach (var file in files.Values.Where(item => item.FinalText is not null))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullPath = ResolveConfinedPath(file.RelativePath, mustExist: false);
                    var directory = Path.GetDirectoryName(fullPath)
                        ?? throw new InvalidOperationException("A mutation target has no parent directory.");
                    _mutationApprovalPolicy.ValidatePolicyGeneration(state.SecurityPolicy);
                    Directory.CreateDirectory(directory);
                    var temporaryPath = Path.Combine(
                        directory,
                        $".{Path.GetFileName(fullPath)}.threadsmith-{Guid.NewGuid():N}.tmp");
                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.BeforeTemporaryWrite,
                        file.RelativePath,
                        cancellationToken);
                    _mutationApprovalPolicy.ValidatePolicyGeneration(state.SecurityPolicy);
                    temporaryFiles[file.RelativePath] = temporaryPath;
                    await File.WriteAllBytesAsync(
                        temporaryPath,
                        file.EncodeFinal(),
                        cancellationToken);
                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.AfterTemporaryWrite,
                        file.RelativePath,
                        cancellationToken);
                }

                // Register commit writes and their compensation identities.
                if (_semanticMutationAttribution is not null)
                {
                    SemanticHostWriteExpectation[] writes =
                        [.. files.Values.Select(CreateCommitSemanticWriteExpectation)];
                    semanticAttributionRegistration = await _semanticMutationAttribution.RegisterExpectedWritesAsync(
                        state.MutationSet.SessionId,
                        Baseline.WorkspaceId,
                        mutationSetId,
                        writes,
                        cancellationToken);
                }

                // Remove all baseline identities before publishing any final identity. This makes
                // case-only moves and move chains deterministic on case-insensitive filesystems.
                foreach (var file in files.Values.Where(item => item.Original is not null))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.BeforeBaselineRemoval,
                        file.RelativePath,
                        cancellationToken);

                    // A mismatch is a proven rejection only until the first target has been modified.
                    await VerifyCurrentIdentityAsync(file.RelativePath, file.Original?.Sha256, ownedEndpoints.Count == 0 ? mutationSetId : null, cancellationToken);
                    _mutationApprovalPolicy.ValidatePolicyGeneration(state.SecurityPolicy);
                    File.Delete(ResolveConfinedPath(file.RelativePath, mustExist: false));
                    ownedEndpoints[file.RelativePath] = null;
                    changed.Add(file.RelativePath);
                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.AfterBaselineRemoval,
                        file.RelativePath,
                        cancellationToken);
                }

                // Publish prepared final files after baseline removal.
                foreach (var file in files.Values.Where(item => item.FinalText is not null))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullPath = ResolveConfinedPath(file.RelativePath, mustExist: false);
                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.BeforeFinalPublication,
                        file.RelativePath,
                        cancellationToken);
                    _mutationApprovalPolicy.ValidatePolicyGeneration(state.SecurityPolicy);
                    File.Move(temporaryFiles[file.RelativePath], fullPath, overwrite: false);
                    temporaryFiles.Remove(file.RelativePath);
                    ownedEndpoints[file.RelativePath] = file.FinalSha256;

                    // Record each changed endpoint only once.
                    if (!changed.Contains(file.RelativePath, StringComparer.Ordinal))
                    {
                        changed.Add(file.RelativePath);
                    }

                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.AfterFinalPublication,
                        file.RelativePath,
                        cancellationToken);
                }

                // Verify all final identities before declaring the commit complete.
                foreach (var file in files.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullPath = ResolveConfinedPath(file.RelativePath, mustExist: false);

                    // Observe the verification boundary before reading the final identity.
                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.BeforeFinalVerification,
                        file.RelativePath,
                        cancellationToken);
                    var actualHash = FileExistsAsSpecified(fullPath)
                        ? await HashFileAsync(fullPath, cancellationToken)
                        : null;

                    // Stop commit completion when a final identity is not correct.
                    if (!string.Equals(actualHash, file.FinalSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException(
                            $"Mutation target '{file.RelativePath}' did not reach its expected final identity.");
                    }

                    await _transactionObserver.ObserveAsync(
                        MutationTransactionPoint.AfterFinalVerification,
                        file.RelativePath,
                        cancellationToken);
                }
            }

            // Keep untouched conflicts eligible for ordinary staging cleanup.
            catch (WorkspaceConflictException exception) when (ownedEndpoints.Count == 0)
            {
                // No target changed. Allow ordinary abandoned-stage cleanup after temporary files are removed.
                state.CommitAttempted = false;
                _conflicts.Add(exception.Report.Conflicts.Count);
                throw;
            }

            // Compensate failed writes while preserving endpoints changed by another owner.
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Mutation set {MutationSetId} failed during commit; restoring changed files",
                    mutationSetId);

                // Track compensation attempts and retain each independent failure.
                state.CompensationAttempted = true;
                var compensationFailures = new List<Exception>();

                // Remove new files still owned by this failed transaction.
                foreach (var file in files.Values.Where(item => item.Original is null && ownedEndpoints.ContainsKey(item.RelativePath)))
                {
                    // Remove this transaction-created file only after checking ownership.
                    try
                    {
                        await _transactionObserver.ObserveAsync(
                            MutationTransactionPoint.BeforeCompensationRemoval,
                            file.RelativePath,
                            CancellationToken.None);
                        await VerifyCurrentIdentityAsync(file.RelativePath, ownedEndpoints[file.RelativePath], null, CancellationToken.None);
                        File.Delete(ResolveConfinedPath(file.RelativePath, mustExist: false));
                        await _transactionObserver.ObserveAsync(
                            MutationTransactionPoint.AfterCompensationRemoval,
                            file.RelativePath,
                            CancellationToken.None);
                    }

                    // Retain removal failures and continue compensation for other endpoints.
                    catch (Exception compensationException)
                    {
                        compensationFailures.Add(compensationException);
                    }
                }

                // Restore original bytes only at endpoints still owned by this transaction.
                foreach (var file in files.Values.Where(item => item.Original is not null && ownedEndpoints.ContainsKey(item.RelativePath)))
                {
                    // Restore this original endpoint without losing other compensation failures.
                    try
                    {
                        var fullPath = ResolveConfinedPath(file.RelativePath, mustExist: false);
                        var directory = Path.GetDirectoryName(fullPath)
                            ?? throw new InvalidOperationException("A compensation target has no parent directory.");
                        Directory.CreateDirectory(directory);

                        // Deliberately ignore caller cancellation so a failed commit restores prior content.
                        await _transactionObserver.ObserveAsync(
                            MutationTransactionPoint.BeforeCompensationRestore,
                            file.RelativePath,
                            CancellationToken.None);
                        await VerifyCurrentIdentityAsync(file.RelativePath, ownedEndpoints[file.RelativePath], null, CancellationToken.None);
                        await File.WriteAllBytesAsync(
                            fullPath,
                            file.Original?.Bytes ?? [],
                            CancellationToken.None);
                        await _transactionObserver.ObserveAsync(
                            MutationTransactionPoint.AfterCompensationRestore,
                            file.RelativePath,
                            CancellationToken.None);
                    }

                    // Retain restoration failures for the combined compensation report.
                    catch (Exception compensationException)
                    {
                        compensationFailures.Add(compensationException);
                    }
                }

                // Report incomplete compensation with the original commit failure.
                if (compensationFailures.Count > 0)
                {
                    state.CompensationIncomplete = true;
                    throw new AggregateException(
                        "Mutation commit failed and one or more compensation effects were incomplete.",
                        [exception, .. compensationFailures]);
                }

                throw;
            }

            // Remove temporary files and complete semantic attribution on every outcome.
            finally
            {
                // Delete prepared payloads that were not published.
                foreach (var temporaryPath in temporaryFiles.Values)
                {
                    File.Delete(temporaryPath);
                }

                await CompleteSemanticWriteAttributionAsync(
                    semanticAttributionRegistration,
                    [.. files.Keys],
                    mutationSetId);
            }

            // Retain verified commit state before publishing mutation and approval events.
            state.IsCommitted = true;
            _lastCommittedMutationSetId = mutationSetId;
            state.Files = files;
            state.AppliedMutations = approved.Select(item => item.MutationId).ToArray();

            // Publish one applied event for each authorized mutation.
            foreach (var mutation in approved)
            {
                await _events.PublishAsync(
                    new MutationApplied(
                        state.MutationSet.SessionId,
                        DateTimeOffset.UtcNow,
                        mutation.MutationId,
                        mutationSetId,
                        NormalizeRelativePath(mutation.RelativePath))
                    {
                        SchemaVersion = 3,
                        RunId = state.MutationSet.RunId,
                        Type = mutation.Type,
                        DestinationRelativePath = mutation.DestinationRelativePath is null
                            ? null
                            : NormalizeRelativePath(mutation.DestinationRelativePath),
                    },
                    cancellationToken);
            }

            // Record granted approval after all mutation events are published.
            await _events.PublishAsync(
                new ApprovalGranted(
                    state.MutationSet.SessionId,
                    DateTimeOffset.UtcNow,
                    state.ApprovalId)
                {
                    RunId = state.MutationSet.RunId,
                },
                cancellationToken);

            // Return verified endpoint and lifecycle results for the committed subset.
            return new MutationCommitResult(
                mutationSetId,
                state.AppliedMutations,
                files.Keys.OrderBy(item => item, StringComparer.Ordinal).ToArray(),
                CreateCommittedRevision(files),
                approval.Level == MutationApprovalLevel.ApplyThenAccept)
            {
                LifecycleReconciliations = approved
                    .Where(mutation => mutation.Type is MutationType.CreateFile
                        or MutationType.DeleteFile
                        or MutationType.MoveFile)
                    .Select(CreateAppliedReconciliation)
                    .ToArray(),
            };
        }

        // Release workspace admission after the commit outcome is recorded.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FileLifecycleReconciliation>> ReconcileLifecycleAsync(
        MutationSetId mutationSetId,
        CancellationToken cancellationToken = default)
    {
        // Serialize lifecycle inspection with commit and rollback.
        await _gate.WaitAsync(cancellationToken);

        // Inspect lifecycle endpoints against one retained transaction state.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Require a staged set before inspecting lifecycle endpoints.
            if (!_staging.TryGetValue(mutationSetId, out var state))
            {
                throw new KeyNotFoundException($"Mutation set '{mutationSetId}' is not staged.");
            }

            // Compare lifecycle pairs with original and final identities.
            var results = new List<FileLifecycleReconciliation>();

            // Reconcile each create, delete, or move operation.
            foreach (var mutation in state.MutationSet.Mutations.Where(item =>
                item.Type is MutationType.CreateFile or MutationType.DeleteFile or MutationType.MoveFile))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = NormalizeRelativePath(mutation.RelativePath);
                var destination = mutation.DestinationRelativePath is null
                    ? null
                    : NormalizeRelativePath(mutation.DestinationRelativePath);
                var sourceHash = await ReadCurrentHashAsync(source, cancellationToken);
                var destinationHash = destination is null
                    ? null
                    : await ReadCurrentHashAsync(destination, cancellationToken);

                // Derive legal original and final identities for this lifecycle pair.
                var baselineSourceHash = mutation.Type == MutationType.CreateFile
                    ? null
                    : mutation.ExpectedIdentity?.Sha256 ?? mutation.BaselineSha256;
                var finalSourceHash = mutation.Type == MutationType.CreateFile
                    ? GetLifecycleContentHash(mutation, source, baselineSourceHash)
                    : null;
                const string? baselineDestinationHash = null;
                var finalDestinationHash = mutation.Type == MutationType.MoveFile
                    ? GetLifecycleContentHash(mutation, destination ?? source, baselineSourceHash)
                    : null;

                // Classify the pair against complete states and unexpected identities.
                var matchesBaseline = HashesEqual(sourceHash, baselineSourceHash)
                    && (destination is null || HashesEqual(destinationHash, baselineDestinationHash));
                var matchesFinal = HashesEqual(sourceHash, finalSourceHash)
                    && (destination is null || HashesEqual(destinationHash, finalDestinationHash));
                var unexpectedIdentity = !IsExpectedHash(sourceHash, baselineSourceHash, finalSourceHash)
                    || (destination is not null
                        && !IsExpectedHash(destinationHash, baselineDestinationHash, finalDestinationHash));
                var reconciliationState = matchesFinal && state.CommitAttempted
                    ? FileLifecycleReconciliationState.Applied
                    : matchesBaseline && !state.CommitAttempted
                        ? FileLifecycleReconciliationState.NotStarted
                        : matchesBaseline && state.CompensationAttempted
                            ? FileLifecycleReconciliationState.Compensated
                            : unexpectedIdentity
                                ? FileLifecycleReconciliationState.Conflicted
                                : FileLifecycleReconciliationState.Indeterminate;

                // Explain the complete or partial endpoint state.
                var reason = reconciliationState switch
                {
                    FileLifecycleReconciliationState.NotStarted => "Exact baseline identities remain present.",
                    FileLifecycleReconciliationState.Applied => "Exact final identities are present.",
                    FileLifecycleReconciliationState.Compensated => "Compensation restored the exact baseline identities.",
                    FileLifecycleReconciliationState.Conflicted => "At least one endpoint has an unexpected identity.",
                    _ => state.CompensationIncomplete
                        ? "Compensation was incomplete and endpoint identities do not form a legal complete state."
                        : "Endpoint identities represent a partial lifecycle effect.",
                };
                results.Add(new FileLifecycleReconciliation(
                    mutation.MutationId,
                    reconciliationState,
                    source,
                    destination,
                    reason));
            }

            return results;
        }

        // Release the gate after lifecycle inspection.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<MutationRollbackResult> RollbackAsync(
        MutationSetId mutationSetId,
        CancellationToken cancellationToken = default)
    {
        // Acquire exclusive admission before inspecting rollback state.
        await _gate.WaitAsync(cancellationToken);

        // Check and restore transaction endpoints under exclusive workspace admission.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Require a known transaction before rollback.
            if (!_staging.TryGetValue(mutationSetId, out var state))
            {
                throw new KeyNotFoundException($"Mutation set '{mutationSetId}' is not staged or committed.");
            }

            // Discard an uncommitted proposal without changing files.
            if (!state.IsCommitted)
            {
                _staging.Remove(mutationSetId);
                await PublishStagingDiscardedAsync(state, cancellationToken);
                return new MutationRollbackResult(
                    mutationSetId,
                    [],
                    new ConflictReport(mutationSetId, []));
            }

            // Protect newer user changes before altering rollback endpoints.
            var conflicts = new List<MutationConflict>();

            // Compare rollback endpoints with their committed identities.
            foreach (var file in state.Files.Values)
            {
                var fullPath = ResolveConfinedPath(file.RelativePath, mustExist: false);
                var actualHash = FileExistsAsSpecified(fullPath)
                    ? await HashFileAsync(fullPath, cancellationToken)
                    : null;

                // Preserve user changes made after commit.
                if (!string.Equals(actualHash, file.FinalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    conflicts.Add(new MutationConflict(
                        null,
                        file.RelativePath,
                        "The file changed after commit; rollback would destroy a newer user change.",
                        file.FinalSha256,
                        actualHash));
                }
            }

            var report = new ConflictReport(mutationSetId, conflicts);

            // Return conflicts before modifying rollback endpoints.
            if (report.HasConflicts)
            {
                _conflicts.Add(conflicts.Count);
                return new MutationRollbackResult(mutationSetId, [], report);
            }

            // Track rollback writes for attribution and completion events.
            var restored = new List<string>();
            var removedEndpoints = new HashSet<string>(_pathComparer);
            SemanticHostMutationRegistration? semanticAttributionRegistration = null;

            // Apply rollback writes with semantic attribution and final cleanup.
            try
            {
                // Register expected original identities for rollback.
                if (_semanticMutationAttribution is not null)
                {
                    SemanticHostWriteExpectation[] writes =
                        [.. state.Files.Values.Select(CreateRollbackSemanticWriteExpectation)];
                    semanticAttributionRegistration = await _semanticMutationAttribution.RegisterExpectedWritesAsync(
                        state.MutationSet.SessionId,
                        Baseline.WorkspaceId,
                        mutationSetId,
                        writes,
                        cancellationToken);
                }

                // Remove transaction-created endpoints before restoring original content.
                foreach (var file in state.Files.Values.Where(item => item.Original is null && item.FinalText is not null))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await VerifyCurrentIdentityAsync(file.RelativePath, file.FinalSha256, null, cancellationToken);
                    File.Delete(ResolveConfinedPath(file.RelativePath, mustExist: false));
                    removedEndpoints.Add(file.RelativePath);
                    restored.Add(file.RelativePath);
                }

                // Restore retained original bytes after checking current ownership.
                foreach (var file in state.Files.Values.Where(item => item.Original is not null))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullPath = ResolveConfinedPath(file.RelativePath, mustExist: false);
                    var directory = Path.GetDirectoryName(fullPath)
                        ?? throw new InvalidOperationException("A rollback target has no parent directory.");
                    Directory.CreateDirectory(directory);
                    await VerifyCurrentIdentityAsync(
                        file.RelativePath,
                        removedEndpoints.Contains(file.RelativePath) ? null : file.FinalSha256,
                        null,
                        cancellationToken);
                    await File.WriteAllBytesAsync(
                        fullPath,
                        file.Original?.Bytes ?? [],
                        cancellationToken);
                    restored.Add(file.RelativePath);
                }
            }

            // Reconcile rollback attribution even if restoration fails.
            finally
            {
                await CompleteSemanticWriteAttributionAsync(
                    semanticAttributionRegistration,
                    [.. state.Files.Keys],
                    mutationSetId);
            }

            // Remove completed staging and publish the restored endpoint list.
            _staging.Remove(mutationSetId);
            _rollbacks.Add(1);
            await _events.PublishAsync(
                new MutationSetRolledBack(
                    state.MutationSet.SessionId,
                    DateTimeOffset.UtcNow,
                    mutationSetId,
                    restored)
                {
                    RunId = state.MutationSet.RunId,
                },
                cancellationToken);
            return new MutationRollbackResult(mutationSetId, restored, report);
        }

        // Release workspace admission after rollback processing.
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Wait for active workspace operations before releasing retained content.
        await _gate.WaitAsync();

        // Clear all retained transaction and baseline content during disposal.
        try
        {
            _disposed = true;
            _staging.Clear();
            _baselineFiles.Clear();
            _baselineIdentities.Clear();
        }

        // Release the gate after clearing retained workspace state.
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Gets retained original content size for bounded-work verification between operations.</summary>
    internal long RetainedBaselineBytes => _baselineFiles.Values.Sum(snapshot => snapshot.Bytes.LongLength);

    /// <summary>Uses the same capture admission for repository-owned snapshots and metadata-only callers.</summary>
    internal static async Task<TransactionalWorkspace> CreateAsync(
        WorkspaceBaseline baseline,
        IDomainEventStream events,
        WorkspaceIsolation? isolation,
        ILogger<TransactionalWorkspace>? logger,
        long maximumBaselineContentBytes,
        IMutationApprovalPolicy? mutationApprovalPolicy,
        ISemanticHostMutationAttribution? semanticMutationAttribution,
        WorkspaceResourceLimits? resourceLimits,
        IReadOnlyDictionary<string, BaselineFileSnapshot>? capturedFiles,
        bool deferRecovery,
        CancellationToken cancellationToken)
    {
        // Construct the workspace before admitting its baseline capture.
        var workspace = new TransactionalWorkspace(
            baseline,
            events,
            isolation,
            logger,
            maximumBaselineContentBytes,
            mutationApprovalPolicy,
            semanticMutationAttribution: semanticMutationAttribution,
            resourceLimits: resourceLimits);
        await workspace.CaptureBaselineAsync(capturedFiles, deferRecovery, cancellationToken);
        return workspace;
    }

    /// <summary>Creates a workspace with an internal deterministic transaction observer.</summary>
    internal static async Task<TransactionalWorkspace> CreateObservedAsync(
        WorkspaceBaseline baseline,
        IDomainEventStream events,
        IMutationTransactionObserver transactionObserver,
        WorkspaceIsolation? isolation = null,
        ILogger<TransactionalWorkspace>? logger = null,
        long maximumBaselineContentBytes = _defaultMaximumBaselineContentBytes,
        IMutationApprovalPolicy? mutationApprovalPolicy = null,
        bool deferRecovery = false,
        CancellationToken cancellationToken = default)
    {
        // Require a transaction observer before constructing the observed workspace.
        ArgumentNullException.ThrowIfNull(transactionObserver);
        var workspace = new TransactionalWorkspace(
            baseline,
            events,
            isolation,
            logger,
            maximumBaselineContentBytes,
            mutationApprovalPolicy,
            transactionObserver);
        await workspace.CaptureBaselineAsync(null, deferRecovery, cancellationToken);
        return workspace;
    }

    /// <summary>Creates the next immutable generation by rereading only the specified paths.</summary>
    internal async Task<(WorkspaceBaseline Baseline, IReadOnlyList<MutationSetId> Invalidated)> PromoteBaselineAsync(
        IReadOnlyList<string> changedFiles,
        CancellationToken cancellationToken)
    {
        // Serialize generation changes with staging and recovery reads.
        await _gate.WaitAsync(cancellationToken);

        // Build and publish the next baseline under exclusive workspace admission.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Build a new generation without changing published baseline snapshots.
            var snapshots = new Dictionary<string, BaselineFileSnapshot>(_baselineFiles, _pathComparer);
            var identities = new Dictionary<string, WorkspaceFileHash>(_baselineIdentities, _pathComparer);
            var totalBytes = identities.Values.Sum(identity => identity.Length);
            var paths = changedFiles.Select(NormalizeRelativePath).Distinct(_pathComparer).ToArray();
            long firstBytes = 0;
            long refreshedBytes = 0;

            // Remove changed identities before calculating replacement storage.
            foreach (var path in paths)
            {
                snapshots.Remove(path);

                // Release the previous file size from the new generation total.
                if (identities.Remove(path, out var previous))
                {
                    totalBytes -= previous.Length;
                }
            }

            // Capture only changed files that still exist.
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPath = ResolveConfinedPath(path, mustExist: false);

                // Leave removed paths absent from the new baseline.
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                var remaining = _maximumBaselineContentBytes - totalBytes;
                var length = new FileInfo(fullPath).Length;

                // Enforce the remaining storage limit before capture.
                if (length > remaining)
                {
                    throw new InvalidOperationException("Promoted workspace content exceeds the configured baseline-byte limit.");
                }

                var snapshot = await BaselineFileSnapshot.CaptureAsync(fullPath, length, cancellationToken);
                totalBytes += snapshot.Bytes.LongLength;

                // Reject captures that exceed the aggregate storage limit.
                if (totalBytes > _maximumBaselineContentBytes)
                {
                    throw new InvalidOperationException("Promoted workspace content exceeds the configured baseline-byte limit.");
                }

                var spelling = GetExistingPathSpelling(path);
                snapshots[spelling] = snapshot;
                identities[spelling] = new WorkspaceFileHash(spelling, snapshot.Sha256, snapshot.Bytes.LongLength);

                // Count replacement recovery content separately from first captures.
                if (_baselineFiles.ContainsKey(spelling))
                {
                    refreshedBytes += snapshot.Bytes.LongLength;
                }

                // Count content that was not retained in the previous generation.
                else
                {
                    firstBytes += snapshot.Bytes.LongLength;
                }
            }

            // Build immutable metadata from the admitted endpoint identities.
            var baseline = Baseline with
            {
                CapturedAt = DateTimeOffset.UtcNow,
                Files = identities.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Value)
                    .ToArray(),
            };

            // Promotion invalidates old uncommitted authorization. Retain only the latest committed
            // transaction for exact rollback; a conversation must not retain every full-file version.
            var rollback = _lastCommittedMutationSetId is { } committedId
                && _staging.TryGetValue(committedId, out var committed) ? committed : null;
            var invalidated = _staging.Keys.Where(id => id != rollback?.MutationSet.MutationSetId).ToArray();
            _staging.Clear();

            // Keep the latest committed set available for exact rollback.
            if (rollback is not null)
            {
                _staging.Add(rollback.MutationSet.MutationSetId, rollback);
            }

            // Publish captured content and identity metadata as one generation.
            _baselineFiles = snapshots;
            _baselineIdentities = identities;
            Baseline = baseline;

            // Count only published snapshots, not temporary captures from a failed promotion.
            if (firstBytes > 0)
            {
                _recoveryBytes.Add(firstBytes, new KeyValuePair<string, object?>("materialization", "first"));
            }

            // Record only replacement snapshots published by this promotion.
            if (refreshedBytes > 0)
            {
                _recoveryBytes.Add(refreshedBytes, new KeyValuePair<string, object?>("materialization", "refresh"));
            }

            return (baseline, invalidated);
        }

        // Release the gate after publishing or rejecting the new generation.
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Releases abandoned staging without undoing or losing any attempted write.</summary>
    internal async Task<bool> DiscardUnattemptedAsync(MutationSetId mutationSetId, CancellationToken cancellationToken)
    {
        // Serialize discarded staging with commit attempts.
        await _gate.WaitAsync(cancellationToken);

        // Remove only staging with no attempted writes.
        try
        {
            // Discard only a proposal with no attempted commit.
            if (!_staging.TryGetValue(mutationSetId, out var state) || state.CommitAttempted)
            {
                return false;
            }

            _staging.Remove(mutationSetId);
            await PublishStagingDiscardedAsync(state, cancellationToken);
            return true;
        }

        // Release the gate after the discard decision.
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stages without publishing until the coordinator has registered review ownership.</summary>
    internal Task<StagedMutationSet> StageForCoordinatorAsync(
        MutationSet mutationSet,
        CancellationToken cancellationToken = default)
    {
        return StageCoreAsync(mutationSet, publishReviewEvents: false, cancellationToken);
    }

    /// <summary>Gets the current private staging state for an already authorized review.</summary>
    internal async Task<StagedMutationSet> GetStagedMutationSetAsync(
        MutationSetId mutationSetId,
        CancellationToken cancellationToken = default)
    {
        // Acquire consistent access to the private review state.
        await _gate.WaitAsync(cancellationToken);

        // Read staged review data from one consistent workspace state.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Expose review state only for an uncommitted proposal.
            if (!_staging.TryGetValue(mutationSetId, out var state) || state.IsCommitted)
            {
                throw new KeyNotFoundException($"Mutation set '{mutationSetId}' is not staged for review.");
            }

            return new StagedMutationSet(
                state.MutationSet,
                state.Preview,
                state.Conflicts,
                state.ApprovalId);
        }

        // Release the gate after reading review state.
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Publishes one staged set only after its owning review boundary is ready.</summary>
    internal static async Task PublishReviewEventsAsync(
        IDomainEventStream events,
        StagedMutationSet staged,
        WorkspaceIsolationMode isolationMode,
        CancellationToken cancellationToken = default)
    {
        // Validate event inputs before exposing the staged proposal.
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(staged);
        await events.PublishAsync(
            new MutationSetProposed(
                staged.MutationSet.SessionId,
                DateTimeOffset.UtcNow,
                staged.MutationSet.MutationSetId,
                staged.Preview,
                staged.MutationSet.RequiredApproval,
                staged.ApprovalId,
                isolationMode)
            {
                SchemaVersion = 2,
                RunId = staged.MutationSet.RunId,
            },
            cancellationToken);

        // Request review only when host policy did not approve the proposal.
        if (staged.MutationSet.RequiredApproval != MutationApprovalLevel.PolicyAutoApproved)
        {
            await events.PublishAsync(
                new ApprovalRequested(
                    staged.MutationSet.SessionId,
                    DateTimeOffset.UtcNow,
                    staged.ApprovalId,
                    $"Approve {staged.MutationSet.Mutations.Count} mutations: {staged.MutationSet.Rationale}",
                    ApprovalRequestKind.MutationSet)
                {
                    SchemaVersion = 2,
                },
                cancellationToken);
        }
    }

    /// <summary>Only a mismatch before any target modification proves the edit was not applied.</summary>
    internal static void VerifyTargetIdentity(string relativePath, string? expectedHash, string? actualHash, MutationSetId? untouchedCommit)
    {
        // Accept only the expected current endpoint identity.
        if (HashesEqual(actualHash, expectedHash))
        {
            return;
        }

        var reason = $"Mutation target '{relativePath}' changed outside this transaction; its current bytes were preserved.";

        // Report a conflict when no target has yet changed.
        if (untouchedCommit is { } id)
        {
            throw new WorkspaceConflictException(new ConflictReport(id, [new(null, relativePath, reason)]));
        }

        throw new IOException(reason);
    }

    /// <summary>Limits concurrent recovery capture to the measured large-batch workload.</summary>
    internal static bool ShouldCaptureRecoveryInParallel(int fileCount, long totalBytes, int maximumConcurrency)
    {
        return maximumConcurrency > 1 && fileCount >= 100 && totalBytes >= 100L * 1024 * 1024;
    }

    private async Task<StagedMutationSet> StageCoreAsync(
        MutationSet mutationSet,
        bool publishReviewEvents,
        CancellationToken cancellationToken)
    {
        // Validate the proposal and acquire exclusive staging admission.
        ArgumentNullException.ThrowIfNull(mutationSet);
        await _gate.WaitAsync(cancellationToken);

        // Validate and retain the proposal while workspace state is locked.
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Require read trust unless mutation permissions are bypassed.
            if (!_mutationApprovalPolicy.BypassesMutationPermissions && Baseline.TrustLevel < RepositoryTrustLevel.TrustedRead)
            {
                throw new UnauthorizedAccessException(
                    "Mutation staging requires TrustedRead. Reopen the repository after granting read trust.");
            }

            // Require the exact baseline and bounded mutation inputs.
            if (mutationSet.MutationSetId == default
                || mutationSet.SessionId == default
                || mutationSet.WorkspaceId != Baseline.WorkspaceId
                || mutationSet.BaselineCapturedAt != Baseline.CapturedAt
                || (mutationSet.Mutations.Count < 1 || mutationSet.Mutations.Count > _resourceLimits.MaximumMutations)
                || string.IsNullOrWhiteSpace(mutationSet.Rationale)
                || mutationSet.Rationale.Length > _resourceLimits.MaximumRationaleCharacters
                || mutationSet.Mutations.Sum(item =>
                    (long)(item.Content?.Text.Length ?? item.ReplacementText.Length))
                    > _resourceLimits.MaximumMutationCharacters)
            {
                throw new ArgumentException(
                    $"A mutation set must target this exact baseline and contain 1..{_resourceLimits.MaximumMutations} mutations within the configured content and rationale limits.",
                    nameof(mutationSet));
            }

            // Prevent duplicate staging under the same identity.
            if (_staging.ContainsKey(mutationSet.MutationSetId))
            {
                throw new InvalidOperationException(
                    $"Mutation set '{mutationSet.MutationSetId}' is already staged.");
            }

            // Capture policy generation before validating proposal content.
            var securityPolicy = _mutationApprovalPolicy.SecurityPolicy;
            _mutationApprovalPolicy.Validate(mutationSet, Isolation.RepositoryPath);
            var mutationIds = new HashSet<MutationId>();

            // Validate lifecycle content and unique mutation identities.
            foreach (var mutation in mutationSet.Mutations)
            {
                // Restrict explicit content to operations that own lifecycle bytes.
                if (mutation.Content is not null
                    && mutation.Type is not MutationType.CreateFile and not MutationType.MoveFile)
                {
                    throw new ArgumentException(
                        "Explicit lifecycle content is accepted only for create-file and move-file mutations.",
                        nameof(mutationSet));
                }

                // Reject missing or repeated mutation identities.
                if (mutation.MutationId == default || !mutationIds.Add(mutation.MutationId))
                {
                    throw new ArgumentException("Mutation ids must be non-default and unique.", nameof(mutationSet));
                }
            }

            // Check current endpoints and retain recovery content before building previews.
            var conflicts = await DetectConflictsAsync(mutationSet.Mutations, captureRecovery: true, cancellationToken);

            // Build final content and review diffs only for conflict-free endpoints.
            var files = conflicts.Count == 0
                ? BuildStagedFiles(mutationSet.Mutations)
                : new Dictionary<string, StagedFile>(_pathComparer);
            var preview = conflicts.Count == 0
                ? CreatePreview(mutationSet, files, cancellationToken)
                : new MutationPreview(mutationSet.MutationSetId, string.Empty, [], 0, 0);

            // Derive review requirements from the staged preview and lifecycle risk.
            var risk = MutationRiskCalculator.Calculate(
                mutationSet,
                preview,
                Isolation.RepositoryPath,
                _mutationApprovalPolicy.LargeDiffThreshold);
            var requiresApproval = !_mutationApprovalPolicy.BypassesMutationPermissions
                && (mutationSet.RequireExplicitReview || _mutationApprovalPolicy.RequiresApproval(risk));
            mutationSet = mutationSet with
            {
                RequiredApproval = requiresApproval
                    ? MutationApprovalLevel.EntireSet
                    : MutationApprovalLevel.PolicyAutoApproved,
            };

            // Recheck policy generation before retaining the proposal and its approval identity.
            var approvalId = ApprovalId.New();
            var report = new ConflictReport(mutationSet.MutationSetId, conflicts);
            _mutationApprovalPolicy.ValidatePolicyGeneration(securityPolicy);
            var state = new StagingState(mutationSet, files, preview, report, approvalId) { SecurityPolicy = securityPolicy };
            _staging.Add(mutationSet.MutationSetId, state);
            _mutationSize.Record(mutationSet.Mutations.Sum(item =>
                (long)(item.Content?.Text.Length ?? item.ReplacementText.Length)));

            // Record conflicts retained with this proposal.
            if (conflicts.Count > 0)
            {
                _conflicts.Add(conflicts.Count);
            }

            var staged = new StagedMutationSet(mutationSet, preview, report, approvalId);

            // Publish review events only when this caller owns publication.
            if (publishReviewEvents)
            {
                await PublishReviewEventsAsync(
                    _events,
                    staged,
                    Isolation.Mode,
                    cancellationToken);
            }

            return staged;
        }

        // Release staging admission for the next workspace operation.
        finally
        {
            _gate.Release();
        }
    }

    private async Task HydrateBaselinesAsync(IReadOnlyList<string> relativePaths, CancellationToken cancellationToken)
    {
        // Select known baseline files whose original content is not yet retained.
        var paths = relativePaths.Distinct(_pathComparer)
            .Where(path => !_baselineFiles.ContainsKey(path) && _baselineIdentities.ContainsKey(path))
            .ToArray();

        // Skip capture when all requested recovery content is already retained.
        if (paths.Length == 0)
        {
            return;
        }

        var capturePolicy = GetRecoveryCapturePolicy();

        // The workspace gate fixes identities and aggregate admitted bytes throughout capture.
        // Workers own separate result slots; no worker mutates the baseline or publishes metrics.
        var snapshots = new BaselineFileSnapshot[paths.Length];

        // Use sequential capture for batches below the parallel threshold.
        if (!ShouldCaptureRecoveryInParallel(paths.Length, paths.Sum(path => _baselineIdentities[path].Length), _resourceLimits.MaximumConcurrentBaselineHashes))
        {
            // Capture each original identity into its result slot.
            for (var index = 0; index < paths.Length; index++)
            {
                var captured = await CaptureRecoverySnapshotAsync(paths[index], capturePolicy, cancellationToken);
                snapshots[index] = captured.Snapshot ?? throw new InvalidOperationException($"Workspace baseline file '{paths[index]}' changed before recovery capture. A fresh baseline is required.");
            }
        }

        // Bound concurrent capture for large recovery batches.
        else
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, paths.Length),
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = _resourceLimits.MaximumConcurrentBaselineHashes,
                },
                async (index, token) =>
                {
                    var captured = await CaptureRecoverySnapshotAsync(paths[index], capturePolicy, token);
                    snapshots[index] = captured.Snapshot ?? throw new InvalidOperationException($"Workspace baseline file '{paths[index]}' changed before recovery capture. A fresh baseline is required.");
                });
        }

        // Publish captured content only after every recovery slot is complete.
        PublishRecoverySnapshots(paths, snapshots, capturePolicy, cancellationToken);
    }

    private EffectiveSessionPolicy? GetRecoveryCapturePolicy()
    {
        // Baseline authority is generation-bound; mutation consent belongs to this read, not startup.
        var capturePolicy = _baselineSecurityPolicy is { } baselinePolicy && _mutationApprovalPolicy.SecurityPolicy is { } currentPolicy
            ? baselinePolicy with { MutationConsentRevision = currentPolicy.MutationConsentRevision }
            : _baselineSecurityPolicy;
        _mutationApprovalPolicy.ValidatePolicyGeneration(capturePolicy);

        // Require baseline read authority before retaining recovery bytes.
        if (!_mutationApprovalPolicy.BypassesMutationPermissions && Baseline.TrustLevel < RepositoryTrustLevel.TrustedRead)
        {
            throw new UnauthorizedAccessException("Recovery capture requires TrustedRead.");
        }

        return capturePolicy;
    }

    private void PublishRecoverySnapshots(
        string[] paths,
        BaselineFileSnapshot[] snapshots,
        EffectiveSessionPolicy? capturePolicy,
        CancellationToken cancellationToken)
    {
        _mutationApprovalPolicy.ValidatePolicyGeneration(capturePolicy);

        // Recheck every endpoint before publishing captured content.
        foreach (var path in paths)
        {
            _ = ResolveConfinedPath(path, mustExist: true);
        }

        // Honor cancellation before publishing any captured recovery snapshots.
        cancellationToken.ThrowIfCancellationRequested();
        long materializedBytes = 0;

        // Retain all admitted snapshots and count their actual bytes.
        for (var index = 0; index < paths.Length; index++)
        {
            _baselineFiles.Add(paths[index], snapshots[index]);
            materializedBytes += snapshots[index].Bytes.LongLength;
        }

        // Count only recovery bytes successfully retained by the workspace.
        _recoveryBytes.Add(materializedBytes, new KeyValuePair<string, object?>("materialization", "first"));
    }

    private async Task<(BaselineFileSnapshot? Snapshot, string Sha256)> CaptureRecoverySnapshotAsync(
        string relativePath,
        EffectiveSessionPolicy? capturePolicy,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _mutationApprovalPolicy.ValidatePolicyGeneration(capturePolicy);

        // Capture bytes against the retained baseline length and identity.
        var identity = _baselineIdentities[relativePath];
        var fullPath = ResolveConfinedPath(relativePath, mustExist: true);
        var (bytes, sha256) = await BaselineFileSnapshot.CaptureBytesAsync(fullPath, identity.Length, cancellationToken);

        // Recheck policy and endpoint confinement after the capture boundary.
        await _transactionObserver.ObserveAsync(MutationTransactionPoint.AfterRecoveryCapture, relativePath, cancellationToken);
        _mutationApprovalPolicy.ValidatePolicyGeneration(capturePolicy);
        _ = ResolveConfinedPath(relativePath, mustExist: true);
        cancellationToken.ThrowIfCancellationRequested();

        // Changed bytes are conflicts even when they are not valid text. Decode only originals.
        var snapshot = HashesEqual(sha256, identity.Sha256)
            ? BaselineFileSnapshot.FromBytes(bytes, sha256)
            : null;
        return (snapshot, sha256);
    }

    private async Task CaptureBaselineAsync(
        IReadOnlyDictionary<string, BaselineFileSnapshot>? capturedFiles,
        bool deferRecovery,
        CancellationToken cancellationToken)
    {
        // Admit aggregate baseline storage before capturing file content.
        var totalBytes = Baseline.Files.Sum(file => file.Length);

        // Reject a baseline that exceeds retained storage limits.
        if (totalBytes > _maximumBaselineContentBytes)
        {
            throw new InvalidOperationException(
                $"Workspace baseline content ({totalBytes} bytes) exceeds the configured {_maximumBaselineContentBytes}-byte limit.");
        }

        // Register baseline identities and capture recovery content when requested.
        foreach (var file in Baseline.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = NormalizeRelativePath(file.RelativePath);
            var fullPath = ResolveConfinedPath(relativePath, mustExist: true);
            _baselineIdentities.Add(relativePath, file);

            // Keep only identity metadata when recovery capture is deferred.
            if (deferRecovery)
            {
                continue;
            }

            var snapshot = capturedFiles is null
                ? await BaselineFileSnapshot.CaptureAsync(fullPath, file.Length, cancellationToken)
                : capturedFiles[file.RelativePath];

            // Retain content only when it matches the captured baseline identity.
            if (snapshot.Bytes.LongLength != file.Length
                || !string.Equals(snapshot.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Workspace baseline file '{relativePath}' changed before transactional capture completed.");
            }

            _baselineFiles[relativePath] = snapshot;
        }
    }

    private async Task<List<MutationConflict>> DetectConflictsAsync(
        IEnumerable<Mutation> mutations,
        bool captureRecovery,
        CancellationToken cancellationToken)
    {
        // Allocate ordered conflict results and shared endpoint check state.
        Mutation[] mutationArray = [.. mutations];
        var conflicts = new MutationConflict?[mutationArray.Length];
        var checks = new List<ConflictHashCheck>();
        var present = new Dictionary<string, bool>(_pathComparer);
        var checkedPaths = new HashSet<string>(_pathComparer);

        // Simulate operation order while collecting one disk-identity check per endpoint.
        for (var index = 0; index < mutationArray.Length; index++)
        {
            var mutation = mutationArray[index];

            // Validate one operation against the simulated endpoint state.
            try
            {
                var relativePath = NormalizeRelativePath(mutation.RelativePath);
                var baseline = _baselineIdentities.GetValueOrDefault(relativePath);
                var exists = present.GetValueOrDefault(relativePath, baseline is not null);

                // Require the source state expected by this ordered operation.
                if (exists == (mutation.Type == MutationType.CreateFile))
                {
                    throw new InvalidOperationException($"Operation '{mutation.Type}' has an invalid source state at '{relativePath}' in the selected operation order.");
                }

                // Reject mutations proposed against another baseline identity.
                if ((mutation.BaselineSha256 is { } expected && !HashesEqual(expected, baseline?.Sha256))
                    || (mutation.ExpectedIdentity is { } identity
                        && (!HashesEqual(identity.Sha256, baseline?.Sha256) || identity.ByteLength != baseline?.Length)))
                {
                    throw new InvalidOperationException("The mutation was proposed against a different baseline identity.");
                }

                // Schedule one disk check for each distinct source endpoint.
                if (checkedPaths.Add(relativePath))
                {
                    var diskPath = relativePath;
                    checks.Add(new ConflictHashCheck(index, mutation, diskPath, ResolveConfinedPath(diskPath, mustExist: false), baseline?.Sha256));
                }

                // Validate and track both endpoints of a move.
                if (mutation.Type == MutationType.MoveFile)
                {
                    var destination = NormalizeRelativePath(mutation.DestinationRelativePath
                        ?? throw new ArgumentException("A move-file mutation requires a destination path."));
                    var destinationBaseline = _baselineIdentities.GetValueOrDefault(destination);
                    var caseOnlyMove = _pathComparer.Equals(relativePath, destination)
                        && !string.Equals(relativePath, destination, StringComparison.Ordinal);

                    // Permit only an absent destination or a case-only move.
                    if (string.Equals(relativePath, destination, StringComparison.Ordinal)
                        || (!caseOnlyMove && present.GetValueOrDefault(destination, destinationBaseline is not null)))
                    {
                        throw new InvalidOperationException($"Move destination '{destination}' must be absent in the selected operation order.");
                    }

                    // Schedule a disk check for a previously unseen destination.
                    if (checkedPaths.Add(destination))
                    {
                        var diskPath = destination;
                        checks.Add(new ConflictHashCheck(index, mutation, diskPath, ResolveConfinedPath(diskPath, mustExist: false), destinationBaseline?.Sha256));
                    }

                    present[relativePath] = false;
                    present[destination] = true;
                }

                // Track the final source presence for other operation types.
                else
                {
                    present[relativePath] = mutation.Type != MutationType.DeleteFile;
                }
            }

            // Convert invalid operation order or endpoint access into a conflict.
            catch (Exception exception) when (exception is ArgumentException
                or InvalidOperationException or UnauthorizedAccessException or IOException)
            {
                conflicts[index] = new MutationConflict(mutation.MutationId, mutation.RelativePath, exception.Message);
            }
        }

        // Share one read per endpoint and select missing recovery captures.
        ConflictHashTarget[] targets = [.. checks
            .GroupBy(check => check.RelativePath, _pathComparer)
            .Select(group => new ConflictHashTarget(group.Key, group.First().FullPath))];
        var recoveryTargets = captureRecovery
            ? targets.Where(target => !_baselineFiles.ContainsKey(target.RelativePath) && _baselineIdentities.ContainsKey(target.RelativePath)).ToArray()
            : [];
        var capturePolicy = recoveryTargets.Length > 0 ? GetRecoveryCapturePolicy() : null;

        // Mark targets that must retain original bytes as well as hashes.
        foreach (var target in recoveryTargets)
        {
            target.CaptureRecovery = true;
        }

        // Small recovery batches avoid parallel scheduling entirely. Large captures remain bounded
        // by both the conflict-read limit and the recovery-capture limit.
        var parallelRecovery = ShouldCaptureRecoveryInParallel(
            recoveryTargets.Length,
            recoveryTargets.Sum(target => _baselineIdentities[target.RelativePath].Length),
            _resourceLimits.MaximumConcurrentBaselineHashes);

        // Read small recovery batches without parallel scheduling.
        if (recoveryTargets.Length > 0 && !parallelRecovery)
        {
            // Read each endpoint under the same capture policy.
            foreach (var target in targets)
            {
                await ReadConflictTargetAsync(target, capturePolicy, cancellationToken);
            }
        }

        // Bound concurrent reads for hash-only or large recovery batches.
        else
        {
            await Parallel.ForEachAsync(
                targets,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = parallelRecovery
                        ? Math.Min(_resourceLimits.MaximumConcurrentConflictHashes, _resourceLimits.MaximumConcurrentBaselineHashes)
                        : _resourceLimits.MaximumConcurrentConflictHashes,
                },
                async (target, token) => await ReadConflictTargetAsync(target, capturePolicy, token));
        }

        // Map shared endpoint reads back to mutation conflicts before retaining recovery snapshots.
        var targetsByPath = targets.ToDictionary(target => target.RelativePath, _pathComparer);

        // Associate each shared read result with its proposed mutation.
        foreach (var check in checks)
        {
            // Require a scheduled target for every conflict check.
            if (!targetsByPath.TryGetValue(check.RelativePath, out var target))
            {
                throw new InvalidOperationException("A conflict hash target was not created.");
            }

            // Report endpoint read failures as mutation conflicts.
            if (target.Error is not null)
            {
                conflicts[check.Index] = new MutationConflict(
                    check.Mutation.MutationId,
                    check.RelativePath,
                    target.Error);
            }

            // Report content changes against the registered baseline.
            else if (!string.Equals(target.ActualHash, check.BaselineHash, StringComparison.OrdinalIgnoreCase))
            {
                conflicts[check.Index] = new MutationConflict(
                    check.Mutation.MutationId,
                    check.RelativePath,
                    "The on-disk file changed after baseline capture.",
                    check.BaselineHash,
                    target.ActualHash);
            }
        }

        // Retain recovery content only after all endpoint checks succeed.
        if (recoveryTargets.Length > 0 && conflicts.All(conflict => conflict is null))
        {
            PublishRecoverySnapshots(
                [.. recoveryTargets.Select(target => target.RelativePath)],
                [.. recoveryTargets.Select(target => target.Snapshot ?? throw new InvalidOperationException("A recovery snapshot was not captured."))],
                capturePolicy,
                cancellationToken);
        }

        return [.. conflicts.OfType<MutationConflict>()];
    }

    private async Task ReadConflictTargetAsync(
        ConflictHashTarget target,
        EffectiveSessionPolicy? capturePolicy,
        CancellationToken cancellationToken)
    {
        // Capture original bytes when the endpoint needs recovery content.
        if (target.CaptureRecovery)
        {
            // Retain the captured original bytes and their current identity together.
            try
            {
                var captured = await CaptureRecoverySnapshotAsync(target.RelativePath, capturePolicy, cancellationToken);
                target.Snapshot = captured.Snapshot;
                target.ActualHash = captured.Sha256;
            }

            // Keep recovery capture failures as endpoint conflict evidence.
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                target.Error = exception.Message;
            }

            return;
        }

        // Read only the current hash when recovery content is not needed.
        try
        {
            // Hash only a current file; an absent endpoint keeps a null identity.
            if (File.Exists(target.FullPath))
            {
                await _transactionObserver.ObserveAsync(MutationTransactionPoint.BeforeConflictHash, target.RelativePath, cancellationToken);
                target.ActualHash = await HashFileAsync(target.FullPath, cancellationToken);
            }
        }

        // Preserve read failures for the mutation conflict report.
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            target.Error = exception.Message;
        }
    }

    private async Task PublishStagingDiscardedAsync(StagingState state, CancellationToken cancellationToken)
    {
        // Close the pending approval before reporting discarded staging.
        await _events.PublishAsync(
            new ApprovalDenied(
                state.MutationSet.SessionId,
                DateTimeOffset.UtcNow,
                state.ApprovalId,
                "Mutation staging was discarded."),
            cancellationToken);

        // Publish rollback with no restored files for an uncommitted proposal.
        await _events.PublishAsync(
            new MutationSetRolledBack(
                state.MutationSet.SessionId,
                DateTimeOffset.UtcNow,
                state.MutationSet.MutationSetId,
                [])
            {
                RunId = state.MutationSet.RunId,
            },
            cancellationToken);
    }

    private Mutation[] SelectAuthorizedMutations(StagingState state, MutationApproval approval)
    {
        // Reject stale proposal policy before evaluating approval.
        _mutationApprovalPolicy.ValidatePolicyGeneration(state.SecurityPolicy);

        // Reject approval levels outside the host contract.
        if (!Enum.IsDefined(approval.Level))
        {
            throw new UnauthorizedAccessException("The mutation approval level is invalid.");
        }

        // Require mutation trust before selecting a commit subset.
        if (!_mutationApprovalPolicy.BypassesMutationPermissions && Baseline.TrustLevel < RepositoryTrustLevel.TrustedMutation)
        {
            throw new UnauthorizedAccessException(
                "Mutation commit requires TrustedMutation. Reopen the repository with mutation trust and recapture the baseline.");
        }

        // Revalidate endpoint policy before interpreting the approval mode.
        _mutationApprovalPolicy.Validate(state.MutationSet, Isolation.RepositoryPath);

        // Do not treat preview authority as permission to write.
        if (approval.Level == MutationApprovalLevel.PreviewOnly
            || state.MutationSet.RequiredApproval == MutationApprovalLevel.PreviewOnly)
        {
            throw new UnauthorizedAccessException("Preview-only authorization cannot commit mutations.");
        }

        // Require an independently policy-approved proposal for automatic approval.
        if (approval.Level == MutationApprovalLevel.PolicyAutoApproved
            && state.MutationSet.RequiredApproval != MutationApprovalLevel.PolicyAutoApproved)
        {
            throw new UnauthorizedAccessException(
                "Policy auto-approval requires an independently authorized policy proposal.");
        }

        // Keep policy approval separate from interactive approval modes.
        if (approval.Level != MutationApprovalLevel.PolicyAutoApproved
            && state.MutationSet.RequiredApproval == MutationApprovalLevel.PolicyAutoApproved)
        {
            throw new UnauthorizedAccessException(
                "A policy-authorized proposal must use host policy approval.");
        }

        // Bind approval to this exact staged request.
        if (approval.ApprovalId != state.ApprovalId)
        {
            throw new UnauthorizedAccessException("The mutation approval does not match the staged request.");
        }

        // Select only approved files or mutation identities.
        var selectedFiles = approval.SelectedFiles
            .Select(NormalizeRelativePath)
            .ToHashSet(_pathComparer);
        var selectedMutations = approval.SelectedMutations.ToHashSet();

        // Filter the proposal by the approved file or mutation identities.
        Mutation[] approved = [.. state.MutationSet.Mutations.Where(mutation => approval.Level switch
        {
            MutationApprovalLevel.SelectedFiles => selectedFiles.Contains(
                NormalizeRelativePath(mutation.RelativePath)),
            MutationApprovalLevel.SelectedMutations => selectedMutations.Contains(mutation.MutationId),
            _ => true,
        })];

        // Require at least one authorized mutation to commit.
        if (approved.Length == 0)
        {
            throw new UnauthorizedAccessException("The approval selected no mutations to commit.");
        }

        return approved;
    }

    private Dictionary<string, StagedFile> BuildStagedFiles(IEnumerable<Mutation> mutations)
    {
        // Apply mutations in order with one original owner per endpoint.
        var files = new Dictionary<string, StagedFile>(StringComparer.Ordinal);
        var originalOwners = new HashSet<string>(_pathComparer);

        // Apply each operation to its current staged endpoint state.
        foreach (var mutation in mutations)
        {
            var relativePath = NormalizeRelativePath(mutation.RelativePath);

            // Initialize an endpoint from its retained original content.
            if (!files.TryGetValue(relativePath, out var staged))
            {
                _baselineFiles.TryGetValue(relativePath, out var original);

                // Assign original content to one endpoint owner only.
                if (original is not null && !originalOwners.Add(relativePath))
                {
                    original = null;
                }

                staged = new StagedFile(relativePath, original, original?.Text);
                files.Add(relativePath, staged);
            }

            // Transfer staged content and encoding to the move destination.
            if (mutation.Type == MutationType.MoveFile)
            {
                var destination = NormalizeRelativePath(
                    mutation.DestinationRelativePath
                        ?? throw new ArgumentException("A move-file mutation requires a destination path."));

                // Require source text before creating a moved endpoint.
                if (staged.FinalText is null)
                {
                    throw new InvalidOperationException($"File '{relativePath}' does not exist.");
                }

                var movedText = mutation.Content?.Text ?? staged.FinalText;
                var exactMovedBytes = mutation.Content is null ? staged.EncodeFinal() : null;
                var destinationOriginal = _baselineFiles.GetValueOrDefault(destination);

                // Avoid retaining the same original under two endpoint owners.
                if (destinationOriginal is not null && !originalOwners.Add(destination))
                {
                    destinationOriginal = null;
                }

                // Reject a move onto an existing staged destination.
                if (files.TryGetValue(destination, out var priorDestination) && priorDestination.FinalText is not null)
                {
                    throw new InvalidOperationException($"File '{destination}' already exists.");
                }

                // Transfer destination ownership before marking the source absent.
                files[destination] = new StagedFile(
                    destination,
                    priorDestination?.Original ?? destinationOriginal,
                    movedText,
                    mutation.Content ?? staged.Content,
                    staged.EncodingSource ?? staged.Original,
                    exactMovedBytes);
                staged.FinalText = null;
                staged.ExactFinalBytes = null;
                continue;
            }

            // Apply non-move edits and invalidate any previously encoded final bytes.
            staged.FinalText = ApplyMutationToText(mutation, staged.FinalText, relativePath);
            staged.ExactFinalBytes = null;
            staged.Content = mutation.Content ?? staged.Content;
        }

        // Hash the completed endpoint states before checking declared lifecycle content identities.
        foreach (var file in files.Values)
        {
            file.FinalSha256 = file.FinalText is null ? null : Hash(file.EncodeFinal());
        }

        // Verify declared lifecycle hashes against final encoded content.
        foreach (var mutation in mutations.Where(item => item.Content?.Sha256 is not null))
        {
            var contentPath = mutation.Type == MutationType.MoveFile
                ? NormalizeRelativePath(mutation.DestinationRelativePath ?? string.Empty)
                : NormalizeRelativePath(mutation.RelativePath);
            var actualHash = files[contentPath].FinalSha256 ?? string.Empty;

            // Reject lifecycle content that differs from its declared identity.
            if (!string.Equals(
                mutation.Content?.Sha256,
                actualHash,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Lifecycle content for '{contentPath}' does not match its declared SHA-256.");
            }
        }

        return files;
    }

    private MutationPreview CreatePreview(
        MutationSet mutationSet,
        IReadOnlyDictionary<string, StagedFile> files,
        CancellationToken cancellationToken)
    {
        // Build operation previews against the preceding staged text.
        var changes = new List<MutationDiff>();
        var rolling = new Dictionary<string, string?>(_pathComparer);

        // Build each operation diff from the preceding staged text.
        foreach (var mutation in mutationSet.Mutations)
        {
            var relativePath = NormalizeRelativePath(mutation.RelativePath);

            // Use baseline text until an earlier operation changes this endpoint.
            if (!rolling.TryGetValue(relativePath, out var before))
            {
                before = _baselineFiles.GetValueOrDefault(relativePath)?.Text;
            }

            var after = mutation.Type == MutationType.MoveFile
                ? null
                : files.ContainsKey(relativePath)
                    ? ApplyMutationToText(mutation, before, relativePath)
                    : before;
            var destination = mutation.DestinationRelativePath is null
                ? null
                : NormalizeRelativePath(mutation.DestinationRelativePath);
            var operationDiff = CreateUnifiedDiff(relativePath, before, after, out _, out _, cancellationToken);

            // Include destination creation in the move operation diff.
            if (destination is not null)
            {
                var movedText = mutation.Content?.Text ?? before;
                operationDiff += CreateUnifiedDiff(destination, null, movedText, out _, out _, cancellationToken);
            }

            // Retain ordered operation metadata and lifecycle risk with its diff.
            changes.Add(new MutationDiff(
                mutation.MutationId,
                relativePath,
                operationDiff,
                mutation.PreviewEnabled)
            {
                Type = mutation.Type,
                DestinationRelativePath = destination,
                IsCaseOnlyMove = destination is not null
                    && string.Equals(relativePath, destination, _pathComparison)
                    && !string.Equals(relativePath, destination, StringComparison.Ordinal),
                LifecycleRisk = CalculateLifecycleRisk(mutation),
            });
            rolling[relativePath] = after;

            // Make moved content available to later operations.
            if (destination is not null)
            {
                rolling[destination] = mutation.Content?.Text ?? before;
            }
        }

        // Build the net baseline-to-final diff separately from the ordered per-mutation previews.
        var aggregate = new StringBuilder();
        var added = 0;
        var removed = 0;

        // Combine endpoint diffs and count net added and removed lines.
        foreach (var file in files.Values.OrderBy(item => item.RelativePath, StringComparer.Ordinal))
        {
            aggregate.Append(CreateUnifiedDiff(
                file.RelativePath,
                file.Original?.Text,
                file.FinalText,
                out var fileAdded,
                out var fileRemoved,
                cancellationToken));
            added += fileAdded;
            removed += fileRemoved;
        }

        // Project net diffs and lifecycle risk into the review result.
        var aggregateText = aggregate.ToString();
        return new MutationPreview(mutationSet.MutationSetId, aggregateText, changes, added, removed)
        {
            LifecycleChanges = mutationSet.Mutations
                .Where(mutation => mutation.Type is MutationType.CreateFile
                    or MutationType.DeleteFile
                    or MutationType.MoveFile)
                .Select(mutation =>
                {
                    var source = NormalizeRelativePath(mutation.RelativePath);
                    var destination = mutation.DestinationRelativePath is null
                        ? null
                        : NormalizeRelativePath(mutation.DestinationRelativePath);
                    var caseOnlyMove = destination is not null
                        && string.Equals(source, destination, _pathComparison)
                        && !string.Equals(source, destination, StringComparison.Ordinal);
                    return new FileLifecycleChange(
                        mutation.MutationId,
                        mutation.Type,
                        source,
                        destination,
                        caseOnlyMove,
                        CalculateLifecycleRisk(mutation) ?? FileLifecycleRisk.Additive);
                })
                .ToArray(),
        };
    }

    private static string? ApplyMutationToText(
        Mutation mutation,
        string? current,
        string relativePath)
    {
        // Apply supported text operations and reject unsupported mutation types.
        switch (mutation.Type)
        {
            // Create only an absent file.
            case MutationType.CreateFile:

                // Preserve an existing file instead of replacing it.
                if (current is not null)
                {
                    throw new InvalidOperationException($"File '{relativePath}' already exists.");
                }

                return mutation.ReplacementText;

            // Delete only a current file.
            case MutationType.DeleteFile:

                // Require existing content before deletion.
                if (current is null)
                {
                    throw new InvalidOperationException($"File '{relativePath}' does not exist.");
                }

                return null;

            // Apply typed replacements through the same range validation.
            case MutationType.ReplaceText:
            case MutationType.ReplaceSyntaxNode:
            case MutationType.RenameSymbol:

                // Reject ranges outside the current file content.
                if (current is null
                    || mutation.StartOffset < 0
                    || mutation.Length < 0
                    || mutation.StartOffset > current.Length - mutation.Length)
                {
                    throw new InvalidOperationException(
                        $"Mutation '{mutation.MutationId}' has an invalid range for '{relativePath}'.");
                }

                var actual = current.Substring(mutation.StartOffset, mutation.Length);

                // Require the selected text to match the supplied expectation.
                if (mutation.ExpectedText is not null
                    && !string.Equals(actual, mutation.ExpectedText, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Mutation '{mutation.MutationId}' expected different text in '{relativePath}'.");
                }

                return string.Concat(
                    current.AsSpan(0, mutation.StartOffset),
                    mutation.ReplacementText,
                    current.AsSpan(mutation.StartOffset + mutation.Length));

            // Keep moves on the paired endpoint lifecycle path.
            case MutationType.MoveFile:
                throw new InvalidOperationException(
                    "Move-file mutations are applied as one source/destination lifecycle pair.");

            // Reject untyped diff application at the text mutation boundary.
            case MutationType.ApplyUnifiedDiff:
                throw new NotSupportedException(
                    "Raw unified-diff application is not accepted in M5; propose typed text ranges instead.");

            // Reject mutation types outside the supported contract.
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation.Type));
        }
    }

    private FileLifecycleReconciliation CreateAppliedReconciliation(Mutation mutation)
    {
        // Project the verified lifecycle endpoints into the host-owned result.
        var destination = mutation.DestinationRelativePath is null
            ? null
            : NormalizeRelativePath(mutation.DestinationRelativePath);
        return new FileLifecycleReconciliation(
            mutation.MutationId,
            FileLifecycleReconciliationState.Applied,
            NormalizeRelativePath(mutation.RelativePath),
            destination,
            "The expected final file identities were verified by the transaction.");
    }

    private static FileLifecycleRisk? CalculateLifecycleRisk(Mutation mutation)
    {
        // Exclude ordinary text edits from lifecycle risk classification.
        if (mutation.Type is not MutationType.CreateFile
            and not MutationType.DeleteFile
            and not MutationType.MoveFile)
        {
            return null;
        }

        // Classify project-system changes before ordinary lifecycle risk.
        var affectedPath = mutation.DestinationRelativePath ?? mutation.RelativePath;
        var fileName = Path.GetFileName(affectedPath);
        var extension = Path.GetExtension(affectedPath);
        var projectSystem = extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".config", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase);

        // Give project-system changes priority over operation-specific lifecycle risk.
        return projectSystem
            ? FileLifecycleRisk.ProjectSystem

            // Select operation-specific risk for other lifecycle paths.
            : mutation.Type switch
            {
                MutationType.CreateFile => FileLifecycleRisk.Additive,
                MutationType.MoveFile => FileLifecycleRisk.Relocation,
                MutationType.DeleteFile => FileLifecycleRisk.Destructive,
                _ => throw new ArgumentOutOfRangeException(nameof(mutation.Type)),
            };
    }

    private string CreateUnifiedDiff(
        string relativePath,
        string? before,
        string? after,
        out int addedLines,
        out int removedLines,
        CancellationToken cancellationToken)
    {
        return UnifiedTextDiff.Create(
            relativePath,
            before,
            after,
            _resourceLimits.MaximumDiffLinesForLcs,
            out addedLines,
            out removedLines,
            cancellationToken);
    }

    private string NormalizeRelativePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        // YOLO changes endpoint admission, not staging or writer ownership. Keep one canonical key per endpoint.
        if (_mutationApprovalPolicy.BypassesMutationPermissions)
        {
            return Path.GetRelativePath(Isolation.RepositoryPath, Path.GetFullPath(relativePath.Replace('\\', '/'), Isolation.RepositoryPath)).Replace('\\', '/');
        }

        // Reject absolute paths when endpoint admission is confined to the repository.
        if (Path.IsPathRooted(relativePath))
        {
            throw new UnauthorizedAccessException("Mutation paths must be repository-relative.");
        }

        // Normalize endpoint separators before checking path policy.
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');

        // Reject parent traversal before checking repository policy.
        if (normalized.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Contains("..", StringComparer.Ordinal))
        {
            throw new UnauthorizedAccessException("Mutation paths cannot traverse outside the repository.");
        }

        // Preserve repository-prohibited paths.
        if (RepositoryPathPolicy.IsProhibited(normalized, Baseline.ProhibitedPaths ?? [], Isolation.RepositoryPath))
        {
            throw new UnauthorizedAccessException($"Path '{normalized}' is prohibited by repository policy.");
        }

        // Match normalized endpoints to the immutable approved-root set.
        var approved = (Baseline.ApprovedRoots ?? ["."])
            .Select(root => root.Replace('\\', '/').Trim('/'))
            .Any(root => root is "." || string.IsNullOrEmpty(root)
                || string.Equals(normalized, root, _pathComparison)
                || normalized.StartsWith($"{root}/", _pathComparison));

        // Permit only endpoints inside an approved mutation root.
        if (!approved)
        {
            throw new UnauthorizedAccessException($"Path '{normalized}' is outside approved mutation roots.");
        }

        return normalized;
    }

    private string ResolveConfinedPath(string relativePath, bool mustExist)
    {
        // Resolve endpoint and repository paths before applying confinement checks.
        var root = Path.GetFullPath(Isolation.RepositoryPath);
        var fullPath = Path.GetFullPath(
            relativePath.Replace('/', Path.DirectorySeparatorChar),
            root);
        var relative = Path.GetRelativePath(root, fullPath);

        // Reject resolved paths outside the repository when confinement is required.
        if (!_mutationApprovalPolicy.BypassesMutationPermissions
            && (relative == ".."
                || relative.StartsWith($"..{Path.DirectorySeparatorChar}", _pathComparison)
                || Path.IsPathRooted(relative)))
        {
            throw new UnauthorizedAccessException($"Path '{relativePath}' escapes the repository root.");
        }

        // Start segment inspection from the repository root.
        var current = root;

        // Inspect each existing path segment for links or junctions.
        foreach (var segment in relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);

            // Stop inspection at the first absent path segment.
            if (!File.Exists(current) && !Directory.Exists(current))
            {
                break;
            }

            // Prevent confined mutation paths from crossing filesystem links.
            if (!_mutationApprovalPolicy.BypassesMutationPermissions
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Path '{relativePath}' crosses a symbolic link or junction.");
            }
        }

        // Require a current file when the caller needs baseline content.
        if (mustExist && !File.Exists(fullPath))
        {
            throw new FileNotFoundException("A baseline file no longer exists.", fullPath);
        }

        return fullPath;
    }

    private string GetExistingPathSpelling(string relativePath)
    {
        // External paths may traverse parents or use another volume; enumerate spelling from their own root.
        var normalized = NormalizeRelativePath(relativePath);
        var external = Path.IsPathRooted(normalized) || normalized == ".." || normalized.StartsWith("../", StringComparison.Ordinal);
        var fullPath = ResolveConfinedPath(normalized, mustExist: true);
        var current = external
            ? Path.GetPathRoot(fullPath) ?? throw new IOException("The mutation endpoint has no filesystem root.")
            : Isolation.RepositoryPath;
        var parts = Path.GetRelativePath(current, fullPath).Replace('\\', '/').Split('/');
        var actual = new List<string>(parts.Length);

        // Resolve the exact spelling of each filesystem entry.
        foreach (var part in parts)
        {
            var entry = new DirectoryInfo(current).EnumerateFileSystemInfos(part, new EnumerationOptions
            {
                MatchCasing = _pathComparer.Equals("a", "A") ? MatchCasing.CaseInsensitive : MatchCasing.CaseSensitive,
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
            }).SingleOrDefault(item => _pathComparer.Equals(item.Name, part))
                ?? throw new FileNotFoundException("A baseline endpoint changed while capturing its exact spelling.");
            actual.Add(entry.Name);
            current = entry.FullName;
        }

        // Return a repository-relative key with the exact endpoint spelling.
        return external
            ? Path.GetRelativePath(Isolation.RepositoryPath, current).Replace('\\', '/')
            : string.Join('/', actual);
    }

    private static bool FileExistsAsSpecified(string fullPath)
    {
        // Return absence before checking the exact endpoint spelling.
        if (!File.Exists(fullPath))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        return directory is not null
            && Directory.EnumerateFileSystemEntries(directory)
                .Any(entry => string.Equals(Path.GetFileName(entry), fileName, StringComparison.Ordinal));
    }

    private static bool IsCaseSensitiveFileSystem(string repositoryPath)
    {
        // Prepare the repository name for a filesystem case probe.
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        var parent = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileName(fullPath);
        var letterIndex = -1;

        // Find a letter whose case can probe filesystem path matching.
        for (var index = 0; index < name.Length; index++)
        {
            // Use the first letter as the case probe.
            if (char.IsLetter(name[index]))
            {
                letterIndex = index;
                break;
            }
        }

        // Use the platform default when the path cannot support a case probe.
        if (parent is null || letterIndex < 0)
        {
            return !OperatingSystem.IsWindows();
        }

        // Distinguish case aliases from separate filesystem entries.
        var toggledNameCharacters = name.ToCharArray();
        var letter = toggledNameCharacters[letterIndex];
        toggledNameCharacters[letterIndex] = char.IsUpper(letter)
            ? char.ToLowerInvariant(letter)
            : char.ToUpperInvariant(letter);
        string toggledName = new(toggledNameCharacters);
        var distinctToggledEntryExists = Directory.EnumerateFileSystemEntries(parent)
            .Select(Path.GetFileName)
            .Any(entry => string.Equals(entry, toggledName, StringComparison.Ordinal));
        return distinctToggledEntryExists
            || !Directory.Exists(Path.Combine(parent, toggledName));
    }

    private static async Task<string> HashFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static string? GetLifecycleContentHash(
        Mutation mutation,
        string relativePath,
        string? unchangedHash)
    {
        // Preserve the source identity for a move with unchanged content.
        if (mutation.Content is null && mutation.Type == MutationType.MoveFile)
        {
            return unchangedHash;
        }

        var text = mutation.Content?.Text ?? mutation.ReplacementText;
        var staged = new StagedFile(relativePath, null, text, mutation.Content);
        return Hash(staged.EncodeFinal());
    }

    private async Task<string?> ReadCurrentHashAsync(
        string relativePath,
        CancellationToken cancellationToken)
    {
        var fullPath = ResolveConfinedPath(NormalizeRelativePath(relativePath), mustExist: false);

        // Reject link traversal before reading a confined recovery endpoint.
        if (!_mutationApprovalPolicy.BypassesMutationPermissions)
        {
            ScopedFilePaths.RejectLinks(fullPath, Isolation.RepositoryPath);
        }

        FileAttributes attributes;

        // Inspect endpoint attributes before reading file content.
        try
        {
            attributes = File.GetAttributes(fullPath);
        }

        // Represent a missing file with no content identity.
        catch (FileNotFoundException)
        {
            return null;
        }

        // Treat a missing parent directory as an absent endpoint.
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        // Do not treat a directory as an absent recovery file.
        if ((attributes & FileAttributes.Directory) != 0)
        {
            throw new IOException("A recovery endpoint is a directory, not an absent file.");
        }

        return FileExistsAsSpecified(fullPath) ? await HashFileAsync(fullPath, cancellationToken) : null;
    }

    private async Task VerifyCurrentIdentityAsync(string relativePath, string? expectedHash, MutationSetId? untouchedCommit, CancellationToken cancellationToken)
    {
        var fullPath = ResolveConfinedPath(relativePath, mustExist: false);
        var actualHash = File.Exists(fullPath) ? await HashFileAsync(fullPath, cancellationToken) : null;
        VerifyTargetIdentity(relativePath, expectedHash, actualHash, untouchedCommit);
    }

    private static bool HashesEqual(string? left, string? right)
    {
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExpectedHash(string? actual, string? baseline, string? final)
    {
        return HashesEqual(actual, baseline) || HashesEqual(actual, final);
    }

    private void ValidateLiveRecoveryAuthority(CancellationToken cancellationToken)
    {
        // Read live authority only after honoring caller cancellation.
        cancellationToken.ThrowIfCancellationRequested();
        var policy = _mutationApprovalPolicy.SecurityPolicy;

        // Require current mutation trust and source-edit permission for recovery.
        if ((!_mutationApprovalPolicy.BypassesMutationPermissions
                && (Baseline.TrustLevel < RepositoryTrustLevel.TrustedMutation
                    || policy is { MaximumTrust: < RepositoryTrustLevel.TrustedMutation }))
            || policy?.AllowsTool("edit_source") == false)
        {
            throw new UnauthorizedAccessException("Interrupted effect recovery requires current source-edit mutation authority.");
        }

        _mutationApprovalPolicy.ValidatePolicyGeneration(_baselineSecurityPolicy);
        _mutationApprovalPolicy.ValidatePolicyGeneration(policy);
    }

    private void ValidateRecoveryDestination(string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEditPaths([relativePath]);
        var path = NormalizeRelativePath(relativePath);
        var fullPath = ResolveConfinedPath(path, mustExist: false);

        // Recheck links before publishing to a confined recovery destination.
        if (!_mutationApprovalPolicy.BypassesMutationPermissions)
        {
            ScopedFilePaths.RejectLinks(fullPath, Isolation.RepositoryPath);
        }
    }

    private void CheckRecoveryAuthority(MutationEffectSnapshot snapshot, bool requireDistinctDestinations, CancellationToken cancellationToken)
    {
        // Require a bounded set of recovery endpoints.
        if (snapshot.Endpoints.Count == 0 || snapshot.Endpoints.Count > _resourceLimits.MaximumMutations * 2)
        {
            throw new InvalidDataException("The effect contains no bounded endpoint identities.");
        }

        ValidateLiveRecoveryAuthority(cancellationToken);

        // Inspection distinguishes exact spellings for case-only moves. Forward creation replay
        // remains conservative and requires distinct destinations under filesystem semantics.
        var paths = new HashSet<string>(requireDistinctDestinations ? _pathComparer : StringComparer.Ordinal);

        // Validate distinct endpoint paths under the required spelling rules.
        foreach (var endpoint in snapshot.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Reject duplicate paths before checking destination authority.
            if (!paths.Add(NormalizeRelativePath(endpoint.RelativePath)))
            {
                throw new InvalidDataException("Recovery contains ambiguous endpoint paths.");
            }

            ValidateRecoveryDestination(endpoint.RelativePath, cancellationToken);
        }
    }

    private Dictionary<string, MutationCreationContent> ValidateCreationContent(
        MutationEffectSnapshot snapshot, IReadOnlyList<MutationCreationContent> creations, CancellationToken cancellationToken)
    {
        // Match replay bytes to approved creation endpoints and identities.
        var endpoints = snapshot.Endpoints.Where(endpoint => endpoint.BeforeSha256 is null && endpoint.AfterSha256 is not null)
            .ToDictionary(endpoint => NormalizeRelativePath(endpoint.RelativePath), _pathComparer);
        var content = new Dictionary<string, MutationCreationContent>(_pathComparer);
        var mutationIds = new HashSet<MutationId>();
        var approvedIds = snapshot.AppliedMutations.ToHashSet();
        long totalBytes = 0;

        // Check each replay payload against the approved creation subset.
        foreach (var creation in creations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = NormalizeRelativePath(creation.RelativePath);

            // Require unique approved content with the exact length and hash.
            if (!content.TryAdd(path, creation) || !mutationIds.Add(creation.MutationId)
                || !approvedIds.Contains(creation.MutationId)
                || !endpoints.TryGetValue(path, out var endpoint)
                || endpoint.BeforeSha256 is not null || endpoint.AfterSha256 is null
                || creation.Bytes is null || creation.Length != creation.Bytes.LongLength
                || !HashesEqual(creation.Sha256, endpoint.AfterSha256)
                || !HashesEqual(Hash(creation.Bytes), creation.Sha256))
            {
                throw new InvalidDataException("Recovery creation content does not match the exact approved subset, length, or hash.");
            }

            // Supported UTF-8 candidates use at most four bytes per character plus an encoding mark per file.
            totalBytes = checked(totalBytes + creation.Length);

            // Enforce the aggregate encoded-content limit.
            if (totalBytes > checked((_resourceLimits.MaximumMutationCharacters * 4) + (creations.Count * 3L)))
            {
                throw new InvalidDataException("Recovery creation content exceeds the edit-size limit.");
            }
        }

        return content;
    }

    private static string Hash(byte[] bytes)
    {
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static string CreateCommittedRevision(IReadOnlyDictionary<string, StagedFile> files)
    {
        var value = string.Join(
            '\n',
            files.Values.OrderBy(item => item.RelativePath, StringComparer.Ordinal)
                .Select(item => $"{item.RelativePath}:{item.FinalSha256 ?? "deleted"}"));
        return Hash(Encoding.UTF8.GetBytes(value));
    }

    private static string GetSemanticContentIdentity(StagedFile file)
    {
        // Represent an absent final file without decoding content.
        if (file.FinalText is null)
        {
            return "missing";
        }

        // Decode final bytes with their encoding mark before computing semantic identity.
        using var stream = new MemoryStream(file.EncodeFinal(), writable: false);
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        return GetSemanticContentIdentity(text);
    }

    private static string GetSemanticContentIdentity(string text)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static SemanticHostWriteExpectation CreateCommitSemanticWriteExpectation(StagedFile file)
    {
        // Describe final and compensation identities for one committed endpoint.
        var allowMissingTransition = file.Original is not null
            && file.FinalText is not null;
        var compensationIdentity = file.Original?.Text is { } originalText
            ? GetSemanticContentIdentity(originalText)
            : null;
        return new SemanticHostWriteExpectation(
            file.RelativePath,
            GetSemanticContentIdentity(file),
            allowMissingTransition,
            compensationIdentity,
            file.Original is not null);
    }

    private static SemanticHostWriteExpectation CreateRollbackSemanticWriteExpectation(StagedFile file)
    {
        var originalIdentity = file.Original?.Text is { } originalText
            ? GetSemanticContentIdentity(originalText)
            : "missing";
        return new SemanticHostWriteExpectation(
            file.RelativePath,
            originalIdentity,
            AllowMissingTransition: false,
            CompensationContentIdentity: GetSemanticContentIdentity(file),
            ExistedBefore: file.FinalText is not null);
    }

    private async Task CompleteSemanticWriteAttributionAsync(
        SemanticHostMutationRegistration? registration,
        IReadOnlyList<string> relativePaths,
        MutationSetId mutationSetId)
    {
        // Skip completion when no semantic write registration exists.
        if (registration is null || _semanticMutationAttribution is null)
        {
            return;
        }

        // Complete attribution even when caller cancellation has been requested.
        try
        {
            await _semanticMutationAttribution.CompleteExpectedWritesAsync(
                registration,
                relativePaths,
                CancellationToken.None);
        }

        // Report attribution failure without replacing the transaction outcome.
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Semantic host-write reconciliation failed for mutation set {MutationSetId}",
                mutationSetId);
        }
    }

    private sealed class StagingState
    {
        public StagingState(
            MutationSet mutationSet,
            Dictionary<string, StagedFile> files,
            MutationPreview preview,
            ConflictReport conflicts,
            ApprovalId approvalId)
        {
            MutationSet = mutationSet;
            Files = files;
            Preview = preview;
            Conflicts = conflicts;
            ApprovalId = approvalId;
        }

        public ApprovalId ApprovalId { get; }

        public EffectiveSessionPolicy? SecurityPolicy { get; init; }

        public IReadOnlyList<MutationId> AppliedMutations { get; set; } = [];

        public bool CommitAttempted { get; set; }

        public bool CompensationAttempted { get; set; }

        public bool CompensationIncomplete { get; set; }

        public ConflictReport Conflicts { get; }

        public Dictionary<string, StagedFile> Files { get; set; }

        public bool IsCommitted { get; set; }

        public MutationSet MutationSet { get; set; }

        public MutationPreview Preview { get; set; }
    }

    private sealed record ConflictHashCheck(
        int Index,
        Mutation Mutation,
        string RelativePath,
        string FullPath,
        string? BaselineHash);

    private sealed class ConflictHashTarget
    {
        public ConflictHashTarget(string relativePath, string fullPath)
        {
            RelativePath = relativePath;
            FullPath = fullPath;
        }

        public string? ActualHash { get; set; }

        public bool CaptureRecovery { get; set; }

        public BaselineFileSnapshot? Snapshot { get; set; }

        public string? Error { get; set; }

        public string FullPath { get; }

        public string RelativePath { get; }
    }

    private sealed class StagedFile
    {
        public StagedFile(
            string relativePath,
            BaselineFileSnapshot? original,
            string? finalText,
            FileContentDescriptor? content = null,
            BaselineFileSnapshot? encodingSource = null,
            byte[]? exactFinalBytes = null)
        {
            RelativePath = relativePath;
            Original = original;
            FinalText = finalText;
            Content = content;
            EncodingSource = encodingSource;
            ExactFinalBytes = exactFinalBytes;
        }

        public FileContentDescriptor? Content { get; set; }

        public BaselineFileSnapshot? EncodingSource { get; }

        public byte[]? ExactFinalBytes { get; set; }

        public string? FinalSha256 { get; set; }

        public string? FinalText { get; set; }

        public BaselineFileSnapshot? Original { get; }

        public string RelativePath { get; }

        public byte[] EncodeFinal()
        {
            // Preserve exact bytes for content transferred without modification.
            if (ExactFinalBytes is not null)
            {
                return ExactFinalBytes;
            }

            // Emit no bytes for an absent final file.
            if (FinalText is null)
            {
                return [];
            }

            // Preserve declared newline and encoding choices for final bytes.
            var normalizedText = Content?.Newline switch
            {
                FileNewline.Lf => FinalText.ReplaceLineEndings("\n"),
                FileNewline.CrLf => FinalText.ReplaceLineEndings("\r\n"),
                _ => FinalText,
            };

            // Use the declared encoding or preserve the original encoding.
            var encoding = Content?.Encoding switch
            {
                FileTextEncoding.Utf8 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                FileTextEncoding.Utf8Bom => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
                _ => (EncodingSource ?? Original)?.Encoding
                    ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            };

            // Encode normalized text and decide whether to retain an encoding mark.
            var content = encoding.GetBytes(normalizedText);
            var includePreamble = Content?.Encoding == FileTextEncoding.Utf8Bom
                || (Content?.Encoding is null && (EncodingSource ?? Original)?.HasPreamble == true);

            // Return encoded content directly when no encoding mark is required.
            if (!includePreamble)
            {
                return content;
            }

            // Add an encoding mark only when the descriptor or original requires it.
            var preamble = encoding.GetPreamble();
            return [.. preamble, .. content];
        }
    }

    private static class WorkspaceMutationMetrics
    {
        public static readonly Meter Meter = new("Threadsmith.Workspaces.Mutations");
    }
}

/// <summary>Registers repository baselines and exposes mutation lifecycle commands.</summary>
public sealed class TransactionalWorkspaceCoordinator :
    ICommandHandler<StageMutationSetCommand, StagedMutationSet>,
    ICommandHandler<GetMutationReviewCommand, StagedMutationSet>,
    ICommandHandler<SetMutationPreviewCommand, MutationPreview>,
    ICommandHandler<CommitMutationSetCommand, MutationCommitResult>,
    ICommandHandler<RollbackMutationSetCommand, MutationRollbackResult>,
    ITransactionalWorkspaceResolver,
    IAsyncDisposable
{
    private readonly IDomainEventStream _events;
    private readonly IHookCoordinator? _hooks;
    private readonly long _maximumBaselineContentBytes;
    private readonly WorkspaceResourceLimits _resourceLimits;
    private readonly IMutationApprovalPolicy _mutationApprovalPolicy;
    private readonly ISemanticHostMutationAttribution? _semanticMutationAttribution;
    private readonly Lock _registrationGate = new();
    private readonly ConcurrentDictionary<WorkspaceId, TransactionalWorkspace> _workspaces = new();
    private readonly ConcurrentDictionary<MutationSetId, MutationOwner> _mutationWorkspaces = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _editGates = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="TransactionalWorkspaceCoordinator"/> class.</summary>
    public TransactionalWorkspaceCoordinator(
        IDomainEventStream events,
        long maximumBaselineContentBytes = 256L * 1024 * 1024,
        IMutationApprovalPolicy? mutationApprovalPolicy = null,
        IHookCoordinator? hooks = null,
        ISemanticHostMutationAttribution? semanticMutationAttribution = null,
        WorkspaceResourceLimits? resourceLimits = null)
    {
        ArgumentNullException.ThrowIfNull(events);

        // Require a positive baseline storage limit.
        if (maximumBaselineContentBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumBaselineContentBytes));
        }

        // Retain coordinator services and validated resource limits.
        _events = events;
        _hooks = hooks;
        _resourceLimits = resourceLimits ?? new WorkspaceResourceLimits { MaximumBaselineContentBytes = maximumBaselineContentBytes };
        _resourceLimits.Validate();
        _maximumBaselineContentBytes = _resourceLimits.MaximumBaselineContentBytes;
        _mutationApprovalPolicy = mutationApprovalPolicy ?? new MutationApprovalPolicyService();
        _semanticMutationAttribution = semanticMutationAttribution;
    }

    /// <summary>Registers a newly captured immutable baseline for mutation staging.</summary>
    public Task RegisterBaselineAsync(
        WorkspaceBaseline baseline,
        WorkspaceIsolation? isolation = null,
        CancellationToken cancellationToken = default)
    {
        return RegisterBaselineAsync(baseline, isolation, capturedFiles: null, cancellationToken);
    }

    /// <summary>Gets the transactional workspace registered for one baseline.</summary>
    public ITransactionalWorkspace GetWorkspace(WorkspaceId workspaceId)
    {
        return _workspaces.TryGetValue(workspaceId, out var workspace)
                ? workspace
                : throw new KeyNotFoundException($"Workspace '{workspaceId}' has no mutation baseline.");
    }

    /// <inheritdoc />
    public async Task<IAsyncDisposable> AcquireEditLeaseAsync(WorkspaceId workspaceId, CancellationToken cancellationToken = default)
    {
        // Share edit admission by physical repository identity across workspaces.
        var workspace = GetWorkspace(workspaceId);
        var identity = RepositoryIdentity.Create(workspace.Isolation.RepositoryPath);
        var gate = _editGates.GetOrAdd(identity, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        // Recheck workspace ownership after waiting for edit admission.
        lock (_registrationGate)
        {
            // Grant a lease only while the original workspace remains registered.
            if (_workspaces.TryGetValue(workspaceId, out var current) && ReferenceEquals(current, workspace))
            {
                return new EditLease(gate);
            }
        }

        gate.Release();
        throw new InvalidOperationException("The workspace changed while waiting for edit admission.");
    }

    /// <summary>Releases an unowned workspace after any complete edit using its repository lease finishes.</summary>
    /// <remarks>The caller must not hold an edit lease for this repository. Shared session ownership is resolved by the lifecycle owner.</remarks>
    public async Task ReleaseWorkspaceAsync(WorkspaceId workspaceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Ignore release requests for an unregistered workspace.
        if (!_workspaces.TryGetValue(workspaceId, out var workspace))
        {
            return;
        }

        var identity = RepositoryIdentity.Create(workspace.Isolation.RepositoryPath);
        var gate = _editGates.GetOrAdd(identity, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        // Remove registration state before disposing the workspace.
        try
        {
            // Remove only the workspace whose edit gate was acquired.
            lock (_registrationGate)
            {
                // Preserve a replacement workspace registered while admission was pending.
                if (!_workspaces.TryGetValue(workspaceId, out var current) || !ReferenceEquals(current, workspace))
                {
                    return;
                }

                _workspaces.TryRemove(workspaceId, out _);
                RemoveMutationOwnersLocked(workspaceId);
            }

            await workspace.DisposeAsync();
        }

        // Release repository edit admission after workspace disposal.
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DiscardUnattemptedEditAsync(WorkspaceId workspaceId, MutationSetId mutationSetId, CancellationToken cancellationToken = default)
    {
        var workspace = (TransactionalWorkspace)GetWorkspace(workspaceId);

        // Remove review ownership only after staging is discarded.
        if (await workspace.DiscardUnattemptedAsync(mutationSetId, cancellationToken))
        {
            _mutationWorkspaces.TryRemove(mutationSetId, out _);
        }
    }

    /// <inheritdoc />
    public Task<StagedMutationSet> StageAsync(
        MutationSet mutationSet,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutationSet);
        return HandleAsync(new StageMutationSetCommand(mutationSet), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<WorkspaceBaseline> PromoteBaselineAsync(
        WorkspaceId workspaceId,
        IReadOnlyList<string> changedFiles,
        CancellationToken cancellationToken = default)
    {
        // Promote through the registered workspace before updating review ownership.
        ArgumentNullException.ThrowIfNull(changedFiles);
        var workspace = (TransactionalWorkspace)GetWorkspace(workspaceId);
        var promoted = await workspace.PromoteBaselineAsync(changedFiles, cancellationToken);

        // Remove invalidated review owners under the registration lock.
        lock (_registrationGate)
        {
            // Reject promotion results from a workspace that was replaced.
            if (!_workspaces.TryGetValue(workspaceId, out var current) || !ReferenceEquals(current, workspace))
            {
                throw new InvalidOperationException("The workspace changed while its baseline was being promoted.");
            }

            // Remove review authority invalidated by the new baseline.
            foreach (var mutationSetId in promoted.Invalidated)
            {
                _mutationWorkspaces.TryRemove(mutationSetId, out _);
            }
        }

        return promoted.Baseline;
    }

    /// <inheritdoc />
    public async Task<StagedMutationSet> HandleAsync(
        StageMutationSetCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Stage through the existing workspace before running lifecycle policy.
        var workspace = (TransactionalWorkspace)GetWorkspace(command.MutationSet.WorkspaceId);
        var staged = await workspace.StageForCoordinatorAsync(
            command.MutationSet,
            cancellationToken);

        // Run trusted lifecycle policy before registering review authority.
        if (_hooks is not null)
        {
            var hookDecision = await _hooks.InvokeAsync(
                HookPoint.MutationStaged,
                command.MutationSet.SessionId,
                null,
                workspace.Baseline.RepositoryPath,
                command.MutationSet.MutationSetId.Value,
                0,
                new Dictionary<string, string>
                {
                    ["changeCount"] = command.MutationSet.Mutations.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["diffLength"] = staged.Preview.UnifiedDiff.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken);

            // Discard a proposal blocked by trusted lifecycle policy.
            if (hookDecision.Decision == HookDecisionKind.Block)
            {
                _ = await workspace.RollbackAsync(command.MutationSet.MutationSetId, cancellationToken);
                throw new UnauthorizedAccessException("A trusted managed lifecycle policy blocked the staged mutation.");
            }
        }

        // Bind review ownership to the still-registered workspace.
        lock (_registrationGate)
        {
            // Do not register review ownership for a replaced workspace.
            if (!_workspaces.TryGetValue(command.MutationSet.WorkspaceId, out var current) || !ReferenceEquals(current, workspace))
            {
                throw new InvalidOperationException("The workspace changed while its mutation was being staged.");
            }

            // Register review ownership before publishing any review or approval request.
            _mutationWorkspaces[command.MutationSet.MutationSetId] = new MutationOwner(
                command.MutationSet.WorkspaceId,
                command.MutationSet.SessionId);
        }

        // Publish review requests only for a conflict-free proposal.
        if (!staged.Conflicts.HasConflicts)
        {
            await TransactionalWorkspace.PublishReviewEventsAsync(
                _events,
                staged,
                workspace.Isolation.Mode,
                cancellationToken);
        }

        return staged;
    }

    /// <inheritdoc />
    public Task<StagedMutationSet> HandleAsync(
        GetMutationReviewCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var workspace = (TransactionalWorkspace)GetOwnedWorkspace(
            command.SessionId,
            command.MutationSetId);
        return workspace.GetStagedMutationSetAsync(command.MutationSetId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<MutationPreview> HandleAsync(
        SetMutationPreviewCommand command,
        CancellationToken cancellationToken = default)
    {
        return GetOwnedWorkspace(command.SessionId, command.MutationSetId)
                .SetPreviewEnabledAsync(
                    command.MutationSetId,
                    command.MutationId,
                    command.IsEnabled,
                    cancellationToken);
    }

    /// <inheritdoc />
    public Task<MutationCommitResult> HandleAsync(
        CommitMutationSetCommand command,
        CancellationToken cancellationToken = default)
    {
        return GetOwnedWorkspace(command.SessionId, command.MutationSetId)
                .CommitAsync(command.MutationSetId, command.Approval, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<MutationRollbackResult> HandleAsync(
        RollbackMutationSetCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await GetOwnedWorkspace(command.SessionId, command.MutationSetId)
            .RollbackAsync(command.MutationSetId, cancellationToken);

        // Release review ownership after rollback succeeds without conflicts.
        if (!result.Conflicts.HasConflicts)
        {
            _mutationWorkspaces.TryRemove(command.MutationSetId, out _);
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Dispose each registered workspace before clearing ownership.
        foreach (var workspace in _workspaces.Values)
        {
            await workspace.DisposeAsync();
        }

        // Clear workspace and review ownership after all disposals finish.
        _workspaces.Clear();
        _mutationWorkspaces.Clear();
    }

    private sealed class EditLease : IAsyncDisposable
    {
        private SemaphoreSlim? _gate;

        public EditLease(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Registers captured content through the ordinary transactional admission and replacement path.</summary>
    internal Task RegisterBaselineAsync(
        WorkspaceBaseline baseline,
        WorkspaceIsolation? isolation,
        IReadOnlyDictionary<string, BaselineFileSnapshot>? capturedFiles,
        CancellationToken cancellationToken)
    {
        return RegisterBaselineAsync(baseline, isolation, capturedFiles, deferRecovery: false, cancellationToken);
    }

    /// <summary>Adopts lifecycle-owned hashes, or an existing complete capture, through the same replacement path.</summary>
    internal async Task RegisterBaselineAsync(
        WorkspaceBaseline baseline,
        WorkspaceIsolation? isolation,
        IReadOnlyDictionary<string, BaselineFileSnapshot>? capturedFiles,
        bool deferRecovery,
        CancellationToken cancellationToken)
    {
        // Validate registration input and capture through ordinary workspace admission.
        ArgumentNullException.ThrowIfNull(baseline);
        cancellationToken.ThrowIfCancellationRequested();
        var workspace = await TransactionalWorkspace.CreateAsync(
            baseline,
            _events,
            isolation,
            logger: null,
            maximumBaselineContentBytes: _maximumBaselineContentBytes,
            mutationApprovalPolicy: _mutationApprovalPolicy,
            semanticMutationAttribution: _semanticMutationAttribution,
            resourceLimits: _resourceLimits,
            capturedFiles: capturedFiles,
            deferRecovery: deferRecovery,
            cancellationToken: cancellationToken);

        // Publish replacement state and invalidate prior review ownership together.
        TransactionalWorkspace? previous;

        // Replace the workspace and invalidate old review owners under one lock.
        lock (_registrationGate)
        {
            _workspaces.TryGetValue(baseline.WorkspaceId, out previous);
            _workspaces[baseline.WorkspaceId] = workspace;
            RemoveMutationOwnersLocked(baseline.WorkspaceId);
        }

        // Release the previous workspace after replacement state is visible.
        if (previous is not null)
        {
            await previous.DisposeAsync();
        }
    }

    private void RemoveMutationOwnersLocked(WorkspaceId workspaceId)
    {
        // Remove review owners associated with this workspace.
        foreach (var mutationSetId in _mutationWorkspaces
            .Where(item => item.Value.WorkspaceId == workspaceId)
            .Select(item => item.Key))
        {
            _mutationWorkspaces.TryRemove(mutationSetId, out _);
        }
    }

    private TransactionalWorkspace GetOwnedWorkspace(
        SessionId sessionId,
        MutationSetId mutationSetId)
    {
        var owner = GetMutationOwner(sessionId, mutationSetId);
        return _workspaces.TryGetValue(owner.WorkspaceId, out var workspace)
            ? workspace
            : throw new KeyNotFoundException($"Mutation set '{mutationSetId}' has no registered workspace.");
    }

    private MutationOwner GetMutationOwner(SessionId sessionId, MutationSetId mutationSetId)
    {
        // Require a registered owner before checking session authority.
        if (!_mutationWorkspaces.TryGetValue(mutationSetId, out var owner))
        {
            throw new KeyNotFoundException($"Mutation set '{mutationSetId}' is not registered.");
        }

        // Review authority belongs to the session that staged this set.
        if (sessionId == default || sessionId != owner.SessionId)
        {
            throw new UnauthorizedAccessException(
                "The mutation set does not belong to the requesting session.");
        }

        return owner;
    }

    private sealed record MutationOwner(WorkspaceId WorkspaceId, SessionId SessionId);
}
