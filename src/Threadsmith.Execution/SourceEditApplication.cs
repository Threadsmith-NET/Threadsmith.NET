namespace Threadsmith.Execution;

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Tools;

/// <summary>Owns direct edit admission, exact review and durable effects without model-provider or plan dependencies.</summary>
public sealed class SourceEditApplication :
    ICommandHandler<ApplySourceEditCommand, SourceEditReceipt>,
    ICommandHandler<AuthorizeSourceEditCommand, MutationCommitResult>,
    ICommandHandler<RejectSourceEditCommand, bool>,
    ICommandHandler<RollbackMutationSetCommand, MutationRollbackResult>,
    ICommandHandler<GetMutationReviewCommand, StagedMutationSet>,
    ICommandHandler<SetMutationPreviewCommand, MutationPreview>
{
    private readonly ITransactionalWorkspaceResolver _workspaces;
    private readonly SessionPolicyBinding? _policyBinding;
    private readonly ICommandHandler<GetMutationReviewCommand, StagedMutationSet>? _reviews;
    private readonly ICommandHandler<SetMutationPreviewCommand, MutationPreview>? _previews;
    private readonly ICommandHandler<RollbackMutationSetCommand, MutationRollbackResult> _rollbacks;
    private readonly MutationMaterializer _materializer;
    private readonly MutationEffectJournal _effects;
    private readonly MutationDiffEvidence _diffs;
    private readonly WorkspaceResourceLimits _workspaceLimits;
    private readonly IMutationEffectStore _effectStore;
    private readonly IExecutionCheckpointStore _checkpoints;
    private readonly IDomainEventStream _events;
    private readonly IExecutionArtifactPublisher _artifacts;
    private readonly IOutputSanitizer _sanitizer;
    private readonly IPromptLoader _prompts;
    private readonly ILogger<SourceEditApplication> _logger;
    private readonly ConcurrentDictionary<RunId, (SessionId SessionId, WorkspaceId WorkspaceId)> _runs = new();
    private readonly ConcurrentDictionary<WorkspaceId, (SessionId SessionId, RunId RunId, MutationSetId MutationSetId, Guid EffectId)> _rollbackEdits = new();
    private readonly ISourceEditAnalyzer? _analyzer;
    private readonly ISemanticRefreshCoordinator? _semanticRefresh;
    private readonly TimeSpan _immediateAllowance;
    private readonly TimeSpan _preEditCheckWait;
    private readonly TimeSpan _finalFeedbackWait;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<SessionId, FeedbackDelivery> _feedback = new();
    private readonly ConcurrentDictionary<MutationSetId, PendingEdit> _pending = new();

    /// <summary>Initializes a new instance of the <see cref="SourceEditApplication"/> class.</summary>
    public SourceEditApplication(
        ITransactionalWorkspaceResolver workspaces,
        ICommandHandler<CommitMutationSetCommand, MutationCommitResult> commits,
        ICommandHandler<RollbackMutationSetCommand, MutationRollbackResult> rollbacks,
        IExecutionCheckpointStore checkpoints,
        IMutationEffectStore effects,
        IExecutionArtifactPublisher artifacts,
        IDomainEventStream events,
        IPromptLoader prompts,
        IOutputSanitizer sanitizer,
        ISemanticMutationEngine? semanticMutations = null,
        WorkspaceResourceLimits? limits = null,
        ISourceEditAnalyzer? analyzer = null,
        ISemanticRefreshCoordinator? semanticRefresh = null,
        TimeSpan? immediateAllowance = null,
        ICommandHandler<GetMutationReviewCommand, StagedMutationSet>? reviews = null,
        ICommandHandler<SetMutationPreviewCommand, MutationPreview>? previews = null,
        EditAnalysisOptions? editAnalysisOptions = null,
        TimeProvider? timeProvider = null,
        ILogger<SourceEditApplication>? logger = null,
        SessionPolicyBinding? policyBinding = null)
    {
        // Validate required owners before creating the shared edit services.
        ArgumentNullException.ThrowIfNull(workspaces);
        ArgumentNullException.ThrowIfNull(rollbacks);
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(prompts);

        // Reuse materialization, journal, and diff owners for edits and rollback.
        _prompts = prompts;
        _workspaces = workspaces;
        _policyBinding = policyBinding;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reviews = reviews;
        _previews = previews;
        _rollbacks = rollbacks;
        _materializer = new(prompts, sanitizer, events, semanticMutations, limits);
        _effects = new(commits, workspaces, checkpoints, events, effects, artifacts, prompts, RefreshRecoveredSemanticsAsync);
        _workspaceLimits = limits ?? new WorkspaceResourceLimits();
        _diffs = new(artifacts, _workspaceLimits);
        _effectStore = effects;
        _checkpoints = checkpoints;
        _events = events;
        _artifacts = artifacts;
        _sanitizer = sanitizer;
        _logger = logger ?? NullLogger<SourceEditApplication>.Instance;
        _analyzer = analyzer;
        _semanticRefresh = semanticRefresh;

        // Resolve bounded waits for candidate analysis and final feedback.
        var editOptions = editAnalysisOptions ?? new EditAnalysisOptions();
        editOptions.Validate();
        _immediateAllowance = immediateAllowance ?? TimeSpan.FromMilliseconds(editOptions.ImmediateObservationMilliseconds);
        _preEditCheckWait = TimeSpan.FromMilliseconds(editOptions.PreEditCheckWaitMilliseconds);
        _finalFeedbackWait = TimeSpan.FromMilliseconds(editOptions.FinalFeedbackWaitMilliseconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(_immediateAllowance, TimeSpan.Zero);
    }

    /// <inheritdoc />
    public async Task<SourceEditReceipt> HandleAsync(ApplySourceEditCommand command, CancellationToken cancellationToken = default)
    {
        // Require stable host identities and one owning session and workspace per run.
        ArgumentNullException.ThrowIfNull(command);

        // Reject edits without stable host identities.
        if (command.SessionId == default || command.RunId == default || command.WorkspaceId == default || command.EffectId == Guid.Empty)
        {
            throw new ArgumentException("Direct editing requires non-default host-owned identities.", nameof(command));
        }

        _materializer.ValidateInstructions(command.Instructions);
        var owner = _runs.GetOrAdd(command.RunId, (command.SessionId, command.WorkspaceId));

        // Reject changes to the recorded run owner.
        if (owner != (command.SessionId, command.WorkspaceId))
        {
            throw new UnauthorizedAccessException("A direct edit run cannot change its owning session or workspace.");
        }

        // Serialize repository editing and resolve retries before preparing a new candidate.
        await using var lease = await _workspaces.AcquireEditLeaseAsync(command.WorkspaceId, cancellationToken);

        // Return the recorded outcome for repeated invocations.
        if (await _effects.ReplayEditAsync(command, cancellationToken) is { } previous)
        {
            // A retry reuses the journaled disk outcome and observes the current checks for that exact effect.
            var pendingFeedback = previous.Status == SourceEditStatus.Applied
                && _feedback.TryGetValue(command.SessionId, out var ownerFeedback)
                && ownerFeedback.EffectId == previous.EffectId && ownerFeedback.WorkspaceId == command.WorkspaceId
                && HasPendingFeedback(ownerFeedback, command.RunId);
            return previous with
            {
                Detail = "Previously recorded edit outcome; this invocation did not write again. " + previous.Detail,
                PostEditFeedbackPending = pendingFeedback,
            };
        }

        // Enforce mutation trust before recovering prior effects or reading a candidate.
        var workspace = _workspaces.GetWorkspace(command.WorkspaceId);

        // Require mutation trust unless host YOLO mode is active.
        if (_policyBinding?.YoloMode.IsEnabled != true && workspace.Baseline.TrustLevel < RepositoryTrustLevel.TrustedMutation)
        {
            throw new UnauthorizedAccessException("Source editing requires mutation trust.");
        }

        await _effects.ReconcileRepositoryAsync(workspace, command.SessionId, command.MutationScope, cancellationToken);

        // Check the entire authorized batch under the lease, before materializing or staging any operation.
        var (paths, rejection) = await CheckProposalAsync(command, workspace, _workspaces, _prompts, cancellationToken);

        // Record proposal rejection before materializing operations.
        if (rejection is not null)
        {
            return await _effects.RecordRejectionAsync(command, rejection, CancellationToken.None);
        }

        workspace = _workspaces.GetWorkspace(command.WorkspaceId);
        var mutations = await _materializer.MaterializeOperationsAsync(command.Instructions, command.SessionId, command.RunId, workspace, cancellationToken);
        MutationPathScopePolicy.ValidatePaths(
            command.MutationScope,
            workspace.Isolation.RepositoryPath,
            mutations.Mutations.SelectMany(mutation => mutation.DestinationRelativePath is null
                ? [mutation.RelativePath] : new[] { mutation.RelativePath, mutation.DestinationRelativePath }));

        // Capture only newly discovered endpoints; proposal paths were already refreshed before expansion.
        var comparer = RepositoryPathPolicy.GetPathComparer(workspace.Isolation.RepositoryPath);
        var expandedPaths = mutations.Mutations.Select(mutation => mutation.RelativePath).Except(paths, comparer).ToHashSet(comparer);

        // Capture baseline identities for newly expanded endpoints.
        if (expandedPaths.Count > 0)
        {
            await _workspaces.PromoteBaselineAsync(command.WorkspaceId, [.. expandedPaths], cancellationToken);
            workspace = _workspaces.GetWorkspace(command.WorkspaceId);
            var expandedIdentities = workspace.Baseline.Files
                .Where(file => expandedPaths.Contains(file.RelativePath))
                .ToDictionary(file => file.RelativePath, file => file.Sha256, comparer);

            // Reject expanded endpoints that differ from observed source.
            if (SourceEditObservationPolicy.FindStaleObservation(command.ObservedFileHashes, expandedIdentities, expandedPaths) is { } stalePath)
            {
                var conflict = SourceEditObservationPolicy.CreateRejection(_prompts, command.EffectId, mutations.MutationSetId, stalePath);
                return await _effects.RecordRejectionAsync(command, conflict, CancellationToken.None);
            }

            // Bind expanded operations to the refreshed baseline.
            mutations = mutations with
            {
                BaselineCapturedAt = workspace.Baseline.CapturedAt,
                BaselineRevision = workspace.Baseline.GitRevision,
                Mutations =
                [
                    .. mutations.Mutations.Select(mutation => expandedIdentities.TryGetValue(mutation.RelativePath, out var sha256)
                        ? mutation with { BaselineSha256 = sha256 }
                        : mutation),
                ],
            };
        }

        // Exact anchors must still match the freshly captured text before staging any write.
        mutations = await _materializer.ResolveTextRangesAsync(mutations, workspace, cancellationToken);
        mutations = mutations with { RequireExplicitReview = command.RequireReview };
        var pending = new PendingEdit(command.SessionId);

        // Reserve one pending owner for this mutation identity.
        if (!_pending.TryAdd(mutations.MutationSetId, pending))
        {
            throw new InvalidOperationException("The mutation identity is already pending.");
        }

        // Keep candidate lifetime tied to the authoritative disk outcome.
        var applied = false;
        try
        {
            // Stage once and reject conflicting source preconditions.
            var staged = await _workspaces.StageAsync(mutations, cancellationToken);

            // Reject staging conflicts before authorization.
            if (staged.Conflicts.HasConflicts)
            {
                await _rollbacks.HandleAsync(new(command.SessionId, mutations.MutationSetId), CancellationToken.None);
                pending.Completion.TrySetException(new InvalidOperationException("Source preconditions changed before authorization."));
                var conflict = SourceEditObservationPolicy.CreateConflict(
                    _prompts, workspace.Isolation.RepositoryPath, command.EffectId, mutations.MutationSetId, staged.Conflicts);
                return await _effects.RecordRejectionAsync(command, conflict, CancellationToken.None);
            }

            // Resolve exact authorization before capturing candidate bytes or invoking advisory analysis.
            MutationApproval? approval;

            // Reuse policy approval when exact review is not required.
            if (staged.MutationSet.RequiredApproval == MutationApprovalLevel.PolicyAutoApproved)
            {
                approval = new() { Level = MutationApprovalLevel.PolicyAutoApproved, ApprovalId = staged.ApprovalId };
            }

            // Wait for exact authorization from the review owner.
            else
            {
#pragma warning disable VSTHRD003 // This application owns the exact review promise resolved by its command handler.
                approval = await pending.Authorization.Task.WaitAsync(cancellationToken);
#pragma warning restore VSTHRD003
            }

            // Roll back staging when review declines the change.
            if (approval is null)
            {
                await _rollbacks.HandleAsync(new(command.SessionId, mutations.MutationSetId), CancellationToken.None);
                return await _effects.RecordRejectionAsync(command, new(command.EffectId, mutations.MutationSetId, SourceEditStatus.Denied, [], "The exact change was declined."), CancellationToken.None);
            }

            // Bind the admission decision to the exact authorized endpoints.
            var snapshot = await workspace.CaptureEffectAsync(mutations.MutationSetId, approval, cancellationToken);
            MutationPathScopePolicy.ValidatePaths(command.MutationScope, workspace.Isolation.RepositoryPath, snapshot.Endpoints.Select(endpoint => endpoint.RelativePath));
            var analysis = await AnalyzeCandidateAsync(command, workspace.Isolation.RepositoryPath, snapshot, cancellationToken);

            // Reject candidates that fail semantic admission.
            if (analysis is not null && SourceEditAnalysisPolicy.GetAdmissionIssue(analysis) is { } detail)
            {
                // Persist rejection before write intent and retire the candidate in finally.
                var rejected = await _effects.RecordRejectionAsync(
                    command,
                    new(command.EffectId, mutations.MutationSetId, SourceEditStatus.NotApplied, [], detail) { Analysis = analysis },
                    CancellationToken.None);
                pending.Completion.TrySetException(new SourceEditReviewUnavailableException(detail));
                return rejected;
            }

            // Retain original evidence before the journal records intent and invokes the transaction writer.
            var originals = await _diffs.CaptureAsync(command.SessionId, workspace, snapshot.Endpoints.Select(endpoint => endpoint.RelativePath), new Dictionary<string, ExecutionArtifactReference?>(), cancellationToken);
            var receipt = await _effects.CommitEditAsync(command, staged, approval, snapshot, originals, cancellationToken);

            // Publish baseline and feedback only for proven disk effects.
            if (receipt.Status == SourceEditStatus.Applied)
            {
                applied = true;
                _rollbackEdits[command.WorkspaceId] = (command.SessionId, command.RunId, mutations.MutationSetId, command.EffectId);
                receipt = receipt with { WrittenEndpoints = [.. snapshot.Endpoints.Select(endpoint => endpoint with { FinalBytes = null })] };

                // Disk effects and durable outcome already exist. Caller cancellation must not turn promotion into a false non-write report.
                try
                {
                    await _workspaces.PromoteBaselineAsync(command.WorkspaceId, receipt.ChangedFiles, CancellationToken.None);
                }
                catch (Exception)
                {
                    receipt = receipt with { Detail = receipt.Detail + " Transactional baseline publication is unavailable; refresh is required before further editing." };
                }

                // Observe committed semantics without changing the disk receipt.
                try
                {
                    // Confirm admitted candidates before refreshing semantic state.
                    if (analysis is not null || _analyzer is null)
                    {
                        _analyzer?.ConfirmApplied(command.WorkspaceId, command.EffectId);
                        await RefreshSemanticsAsync(command.SessionId, CancellationToken.None);
                    }

                    analysis = _analyzer?.GetLatestAnalysis(command.SessionId, command.RunId, command.WorkspaceId, command.EffectId) ?? analysis;
                }
                catch (Exception)
                {
                    analysis = new SourceEditAnalysis { EffectId = command.EffectId, Omissions = ["The edit was applied; committed semantic feedback is unavailable."] };
                }

                // Retain current analysis for later feedback delivery.
                if (analysis is not null)
                {
                    // Report the post-edit state at the time the disk receipt is handed to the caller.
                    var delivery = new FeedbackDelivery(command.SessionId, command.RunId, command.WorkspaceId, command.EffectId, analysis.Revision, analysis);
                    _feedback[command.SessionId] = delivery;
                    receipt = receipt with { PostEditFeedbackPending = HasPendingFeedback(delivery, command.RunId) };
                }
            }

            // Resolve review completion from the final receipt, not attempted work.
            receipt = receipt with { Analysis = analysis };

            // Complete review with the durable commit.
            if (receipt.Commit is { } committed)
            {
                pending.Completion.TrySetResult(committed);
            }

            // Report a non-commit outcome to the review owner.
            else
            {
                pending.Completion.TrySetException(new InvalidOperationException(receipt.Detail));
            }

            return receipt;
        }
        catch (WorkspaceConflictException exception)
        {
            pending.Completion.TrySetException(exception);
            var conflict = SourceEditObservationPolicy.CreateConflict(
                _prompts, workspace.Isolation.RepositoryPath, command.EffectId, mutations.MutationSetId, exception.Report);
            return await _effects.RecordRejectionAsync(command, conflict, CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            pending.Completion.TrySetCanceled(cancellationToken);
            throw;
        }
        catch (Exception exception)
        {
            pending.Completion.TrySetException(exception);
            throw;
        }
        finally
        {
            // Retire analysis for candidates that did not reach disk.
            if (!applied)
            {
                _analyzer?.DiscardCandidate(command.WorkspaceId, command.EffectId);
            }

            _pending.TryRemove(mutations.MutationSetId, out _);
            await _workspaces.DiscardUnattemptedEditAsync(command.WorkspaceId, mutations.MutationSetId, CancellationToken.None);
        }
    }

    /// <summary>Consumes a newer bounded advisory result at an ordinary provider boundary.</summary>
    public SourceEditAnalysis? TakeFeedback(SessionId sessionId, RunId runId) => TakeFeedback(sessionId, runId, retainGoalFeedback: false);

    /// <summary>Claims actionable goal feedback through provider dispatch when requested.</summary>
    public SourceEditAnalysis? TakeFeedback(SessionId sessionId, RunId runId, bool retainGoalFeedback) =>
        TakeFeedbackDelivery(sessionId, runId, retainGoalFeedback)?.Analysis;

    /// <summary>Observes pending compiler and enabled analyzer work once per applied effect before model continuation or final completion.</summary>
    public Task<SourceEditAnalysis?> WaitForFinalFeedbackAsync(SessionId sessionId, RunId runId, CancellationToken cancellationToken = default) =>
        WaitForFinalFeedbackAsync(sessionId, runId, retainGoalFeedback: false, cancellationToken);

    /// <summary>Retains newly actionable goal feedback until a receiving work round succeeds.</summary>
    public async Task<SourceEditAnalysis?> WaitForFinalFeedbackAsync(SessionId sessionId, RunId runId, bool retainGoalFeedback, CancellationToken cancellationToken) =>
        (await WaitForFinalFeedbackDeliveryAsync(sessionId, runId, retainGoalFeedback, cancellationToken))?.Analysis;

    /// <summary>Releases delivery bookkeeping when its ordinary conversation run ends.</summary>
    public void CompleteRun(RunId runId, bool cancelled = false, SessionId? sessionId = null)
    {
        // Retire the run owner and release any goal-feedback claim it holds.
        var ownedEdit = _runs.TryRemove(runId, out var owner);

        // Recover the session identity from this run's edit owner.
        if (ownedEdit)
        {
            sessionId = owner.SessionId;
        }

        // Release this run's paused review claim atomically.
        while (sessionId is { } session && _feedback.TryGetValue(session, out var claimed)
            && claimed.PausedGoalReview is { } review && review.ClaimedBy == runId)
        {
            // Stop after the claim is released successfully.
            if (_feedback.TryUpdate(session, claimed with { PausedGoalReview = review with { ClaimedBy = null } }, claimed))
            {
                break;
            }
        }

        // Runs without edit ownership need no candidate cleanup.
        if (!ownedEdit)
        {
            return;
        }

        // Discard cancelled candidates unless an active review needs their feedback.
        if (cancelled)
        {
            _feedback.TryGetValue(owner.SessionId, out var cancelledDelivery);
            var retainedEffect = cancelledDelivery?.PausedGoalReview is null ? (Guid?)null : cancelledDelivery.EffectId;

            // Discard rollback analysis unless a review still needs it.
            if (_rollbackEdits.TryGetValue(owner.WorkspaceId, out var applied) && applied.RunId == runId && applied.EffectId != retainedEffect)
            {
                _analyzer?.DiscardCandidate(owner.WorkspaceId, applied.EffectId);
            }

            // Remove cancelled feedback with no retained review obligation.
            if (cancelledDelivery?.RunId == runId && cancelledDelivery.EffectId != retainedEffect)
            {
                _analyzer?.DiscardCandidate(cancelledDelivery.WorkspaceId, cancelledDelivery.EffectId);
                _feedback.TryRemove(new KeyValuePair<SessionId, FeedbackDelivery>(owner.SessionId, cancelledDelivery));
            }

            return;
        }

        // Carry forward optional newer feedback, or retire the completed delivery.
        while (_feedback.TryGetValue(owner.SessionId, out var delivery) && delivery.RunId == runId && !delivery.CarryForward)
        {
            bool optionalPending;
            try
            {
                var latest = _analyzer?.GetLatestAnalysis(owner.SessionId, runId, delivery.WorkspaceId, delivery.EffectId);
                optionalPending = latest is { Obsolete: false } && (latest.Analyzers.Status == "pending" || latest.Revision > delivery.Revision);
            }
            catch (Exception)
            {
                // A retired owner needs no retained feedback reference.
                optionalPending = false;
            }

            // Carry newer optional feedback into a later turn.
            if (optionalPending)
            {
                // Stop after the carry-forward update succeeds.
                if (_feedback.TryUpdate(owner.SessionId, delivery with { CarryForward = true }, delivery))
                {
                    return;
                }
            }

            // Retire completed feedback with no newer result pending.
            else if (_feedback.TryRemove(new KeyValuePair<SessionId, FeedbackDelivery>(owner.SessionId, delivery)))
            {
                return;
            }
        }
    }

    /// <summary>Records cumulative disk effects independently of model claims and plan progression.</summary>
    public async Task<ExecutionOutcomeProjection?> RecordRunOutcomeAsync(SessionId sessionId, RunId runId, ExecutionCheckpointPhase status, CancellationToken cancellationToken = default)
    {
        // Only the recorded edit owner can publish a cumulative run outcome.
        if (!_runs.TryGetValue(runId, out var owner) || owner.SessionId != sessionId)
        {
            return null;
        }

        // A cancelled run must not wait behind another run's pending exact approval.
        // Its durable receipts remain authoritative; current-disk evidence requires the lease.
        var reconcileDisk = status != ExecutionCheckpointPhase.Cancelled;
        await using var lease = reconcileDisk
            ? await _workspaces.AcquireEditLeaseAsync(owner.WorkspaceId, cancellationToken) : null;
        var workspace = _workspaces.GetWorkspace(owner.WorkspaceId);
        var comparer = RepositoryPathPolicy.GetPathComparer(workspace.Isolation.RepositoryPath);
        var originals = new Dictionary<string, ExecutionArtifactReference?>(comparer);
        var changed = new HashSet<string>(comparer);
        var reconciliations = new List<FileLifecycleReconciliation>();
        var finalEndpoints = new Dictionary<string, MutationEndpointSnapshot>(comparer);
        var lastMutation = default(MutationSetId);
        var continuous = true;
        var requestedStatus = status;
        var risks = new List<string>();

        // Reconstruct this run's endpoint history, retaining the earliest originals and checking continuity.
        await foreach (var effect in _effectStore.ReadRunEffectsAsync(sessionId, runId, cancellationToken))
        {
            // Reject effect records from another repository.
            if (effect.RepositoryIdentity != RepositoryIdentity.Create(workspace.Isolation.RepositoryPath))
            {
                throw new InvalidDataException("Run effect history belongs to another repository.");
            }

            // Exclude unapplied effects from cumulative disk evidence.
            if (effect.Receipt is not { Status: SourceEditStatus.Applied } receipt)
            {
                // Retain explicit risk for unresolved disk effects.
                if (effect.Receipt is null or { Status: SourceEditStatus.RecoveryRequired })
                {
                    risks.Add("An edit has unresolved disk effects; explicit recovery is required before further edits.");

                    // Do not report completion with unresolved disk effects.
                    if (status == ExecutionCheckpointPhase.Completed)
                    {
                        status = ExecutionCheckpointPhase.Failed;
                    }
                }

                continue;
            }

            // Retain the earliest original content for each changed path.
            foreach (var path in receipt.ChangedFiles)
            {
                // Capture originals on the first occurrence of a path.
                if (changed.Add(path) && effect.OriginalFiles.TryGetValue(path, out var original))
                {
                    originals.Add(path, original);
                }
            }

            // Load exact endpoint evidence for this applied effect.
            var snapshotJson = await _artifacts.ReadAsync(effect.SnapshotArtifact ?? throw new InvalidDataException("An applied edit has no exact snapshot."), cancellationToken);
            var snapshot = (snapshotJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<MutationEffectSnapshot>(snapshotJson))
                ?? throw new InvalidDataException("Applied edit identities are unavailable for cumulative evidence.");

            lastMutation = snapshot.MutationSetId;

            // Join endpoint transitions and detect changes between effects.
            foreach (var group in snapshot.Endpoints.GroupBy(endpoint => endpoint.RelativePath, comparer))
            {
                var existingBefore = group.FirstOrDefault(endpoint => endpoint.BeforeSha256 is not null);
                var survivingAfter = group.FirstOrDefault(endpoint => endpoint.AfterSha256 is not null);
                var endpoint = new MutationEndpointSnapshot((survivingAfter ?? group.First()).RelativePath, existingBefore?.BeforeSha256, survivingAfter?.AfterSha256);

                // Detect hashes that do not match consecutive effects.
                if (finalEndpoints.TryGetValue(endpoint.RelativePath, out var prior)
                    && !string.Equals(prior.AfterSha256, endpoint.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    continuous = false;
                }

                finalEndpoints[endpoint.RelativePath] = endpoint;
            }

            // Retain lifecycle evidence from each durable commit.
            if (receipt.Commit is { } commit)
            {
                reconciliations.AddRange(commit.LifecycleReconciliations);
            }
        }

        // Verify the final endpoint identities against current disk before attributing a cumulative diff.
        var matches = reconcileDisk;

        // Reconcile final endpoints in bounded batches.
        foreach (var chunk in finalEndpoints.Values.Chunk(checked(_workspaceLimits.MaximumMutations * 2)))
        {
            // Skip current-disk checks for cancellation outcomes.
            if (!reconcileDisk)
            {
                break;
            }

            var reconciliation = await workspace.ReconcileEffectAsync(new(lastMutation, [], chunk), cancellationToken);

            // Equal pre/post bytes are ambiguous for interrupted-write recovery, but prove the final state.
            var unchanged = reconciliation == MutationEffectReconciliation.Original
                && chunk.All(endpoint => string.Equals(endpoint.BeforeSha256, endpoint.AfterSha256, StringComparison.OrdinalIgnoreCase));

            // Stop when current source does not prove the final state.
            if (reconciliation != MutationEffectReconciliation.Applied && !unchanged)
            {
                matches = false;
                break;
            }
        }

        // Publish a cumulative diff only when history, disk, and baseline agree.
        var baselineHashes = reconcileDisk ? workspace.Baseline.Files.ToDictionary(file => file.RelativePath, file => file.Sha256, comparer) : null;
        var baselineMatches = baselineHashes is not null && finalEndpoints.Values.All(endpoint => string.Equals(endpoint.AfterSha256, baselineHashes.GetValueOrDefault(endpoint.RelativePath), StringComparison.OrdinalIgnoreCase));
        var diff = matches && continuous && baselineMatches
            ? await _diffs.PublishAsync(sessionId, workspace, changed, originals, cancellationToken) : new MutationDiffEvidenceResult(null, false);

        // Disclose the missing current-disk check for cancellation.
        if (!reconcileDisk)
        {
            risks.Add("Cancellation outcome records durable edit receipts without acquiring the repository edit lease; current disk state, cumulative diff, and rollback availability were not verified.");
        }

        // Disclose source changes that prevent cumulative attribution.
        else if (!matches)
        {
            risks.Add("Current source differs from this run's last proven effects; cumulative diff evidence is omitted to avoid attributing other changes to the run.");
        }

        // Disclose changes outside this run between its edits.
        if (!continuous)
        {
            risks.Add("Source changed outside this run between edits; cumulative diff evidence is omitted to avoid including those changes.");
        }

        // Disclose baseline differences that prevent cumulative diff evidence.
        if (reconcileDisk && !baselineMatches)
        {
            risks.Add("The transactional baseline does not match final edit identities; cumulative diff text is unavailable.");
        }

        // Assess semantic-review obligations separately from the already established disk outcome.
        var completionReasons = new List<string>(risks);
        SourceEditAnalysis? completionAnalysis = null;

        // Include this run's outstanding semantic review obligations.
        if (_feedback.TryGetValue(sessionId, out var delivery) && delivery.RunId == runId)
        {
            var latest = GetLatestFeedback(delivery);
            completionAnalysis = latest;
            var completionIssue = SourceEditAnalysisProjection.GetCompletionIssue(latest, delivery.EffectId);

            // Report final diagnostics that did not receive review.
            if (delivery.FinalFeedbackRevision is not null)
            {
                const string reason = "Validation incomplete: final semantic feedback was not reviewed before the run ended.";
                risks.Add(reason);
                completionReasons.Add(reason);

                // Fail completion while final feedback review is still due.
                if (status == ExecutionCheckpointPhase.Completed)
                {
                    status = ExecutionCheckpointPhase.Failed;
                }
            }

            // Include incomplete semantic checks in completion risks.
            if (completionIssue is not null)
            {
                risks.Add(completionIssue);
                completionReasons.Add(completionIssue);

                // Fail completion when semantic checks have an unresolved issue.
                if (status == ExecutionCheckpointPhase.Completed)
                {
                    status = ExecutionCheckpointPhase.Failed;
                }
            }

            // Retain omissions and the current semantic summary.
            if (latest is not null)
            {
                risks.AddRange(latest.Omissions);
                risks.AddRange(latest.Analyzers.Omissions);

                // Include the analyzer failure reason when available.
                if (latest.Analyzers.FailureReason is { } failureReason)
                {
                    risks.Add(failureReason);
                }

                risks.Add(SourceEditAnalysisProjection.CreateDisplaySummary(latest));
            }
        }

        risks.Add("Advisory compiler feedback does not establish build or test success. Build and test results require explicit tool invocations; completing this run does not execute validation.");

        // Save the outcome before notifying consumers of completion or failure.
        var outcome = new ExecutionOutcomeProjection
        {
            Key = new("executionOutcome", runId.Value.ToString("D")),
            SessionId = sessionId,
            RunId = runId,
            Status = status,
            ChangedFiles = [.. changed.Order(StringComparer.Ordinal)],
            LifecycleReconciliations = reconciliations,
            FinalDiff = diff.Artifact,
            RollbackAvailable = matches && _rollbackEdits.TryGetValue(owner.WorkspaceId, out var rollback)
                && rollback.SessionId == sessionId && rollback.RunId == runId,
            ApprovalProvenance = "Each applied edit passed mutation policy and exact authorization through the transactional writer.",
            ResidualRisks = [.. risks.Distinct(StringComparer.Ordinal)],
        };
        await _checkpoints.SaveOutcomeAsync(outcome, cancellationToken);

        // Explain when final checks change completion to failure.
        if (status == ExecutionCheckpointPhase.Failed && requestedStatus != ExecutionCheckpointPhase.Failed)
        {
            var detail = _sanitizer.Sanitize(SourceEditAnalysisProjection.CreateCompletionFailureDisplay(completionAnalysis, completionReasons, changed.Count));
            await _events.PublishAsync(
                new DiagnosticObserved(sessionId, DateTimeOffset.UtcNow, "SourceEditCompletionFailed", detail[..Math.Min(detail.Length, 2048)]),
                cancellationToken);
        }

        await _events.PublishAsync(new ExecutionOutcomeRecorded(sessionId, DateTimeOffset.UtcNow, runId, status), cancellationToken);
        return outcome;
    }

    /// <inheritdoc />
    public async Task<MutationRollbackResult> HandleAsync(RollbackMutationSetCommand command, CancellationToken cancellationToken = default)
    {
        // Locate the latest retained edit before admitting rollback.
        ArgumentNullException.ThrowIfNull(command);
        var owned = _rollbackEdits.SingleOrDefault(item => item.Value.SessionId == command.SessionId
            && item.Value.MutationSetId == command.MutationSetId);

        // Reject rollback without a retained latest edit.
        if (owned.Key == default)
        {
            throw new InvalidOperationException("Only the latest retained committed edit can be rolled back. Read current source before submitting a new inverse edit.");
        }

        // Serialize rollback and recheck ownership against the durable snapshot.
        MutationRollbackResult result;
        await using (var lease = await _workspaces.AcquireEditLeaseAsync(owned.Key, cancellationToken))
        {
            // Recheck rollback ownership after acquiring the lease.
            if (!_rollbackEdits.TryGetValue(owned.Key, out var current) || current != owned.Value)
            {
                throw new InvalidOperationException("The retained rollback changed before admission.");
            }

            // Load durable effect evidence under the rollback lease.
            var workspace = _workspaces.GetWorkspace(owned.Key);
            await _effects.ReconcileRepositoryAsync(workspace, command.SessionId, null, cancellationToken);
            var original = await _effectStore.GetEffectAsync(current.EffectId, cancellationToken)
                ?? throw new InvalidDataException("The applied edit has no durable effect record.");
            var reference = original.SnapshotArtifact ?? throw new InvalidDataException("The applied edit has no exact snapshot.");
            var json = await _artifacts.ReadAsync(reference, cancellationToken)
                ?? throw new InvalidDataException("The applied edit snapshot is unavailable.");
            var snapshot = JsonSerializer.Deserialize<MutationEffectSnapshot>(json)
                ?? throw new InvalidDataException("The applied edit snapshot is unreadable.");

            // Require matching mutation, session, and repository identities.
            if (snapshot.MutationSetId != command.MutationSetId || original.SessionId != command.SessionId
                || original.RepositoryIdentity != RepositoryIdentity.Create(workspace.Isolation.RepositoryPath))
            {
                throw new UnauthorizedAccessException("The rollback does not own the recorded edit.");
            }

            // Reverse exact endpoint identities and reject rollback if newer source would be overwritten.
            var reverse = snapshot with
            {
                Endpoints = snapshot.Endpoints.Select(endpoint => new MutationEndpointSnapshot(
                    endpoint.RelativePath, endpoint.AfterSha256, endpoint.BeforeSha256)).ToArray(),
            };

            // Reject rollback that would overwrite newer source.
            if (await workspace.ReconcileEffectAsync(reverse, cancellationToken) != MutationEffectReconciliation.Original)
            {
                return new(command.MutationSetId, [], new ConflictReport(
                    command.MutationSetId,
                    [new MutationConflict(null, string.Empty, "Source changed after the edit; rollback would overwrite newer changes.")]));
            }

            // Journal rollback as a new exact effect through the existing writer path.
            var originals = await _diffs.CaptureAsync(
                command.SessionId,
                workspace,
                reverse.Endpoints.Select(endpoint => endpoint.RelativePath),
                new Dictionary<string, ExecutionArtifactReference?>(),
                cancellationToken);
            var record = original with
            {
                EffectId = Guid.NewGuid(),
                RequestIdentity = "rollback:" + original.EffectId.ToString("D"),
                CreationContent = null,
                HasCreationContent = false,
                SnapshotArtifact = null,
                OriginalFiles = originals,
                Receipt = null,
            };
            MutationRollbackResult? written = null;
            var receipt = await _effects.CommitEffectAsync(
                record,
                reverse,
                async token =>
                {
                    written = await _rollbacks.HandleAsync(command, token);

                    // Stop the journal commit if the writer reports conflicts.
                    if (written.Conflicts.HasConflicts)
                    {
                        throw new WorkspaceConflictException(written.Conflicts);
                    }

                    return new MutationCommitResult(command.MutationSetId, snapshot.AppliedMutations, written.RestoredFiles, string.Empty, false);
                },
                cancellationToken);

            // Return only proven rollback results or explicit failures.
            if (receipt.Status != SourceEditStatus.Applied || !receipt.DurableOutcomeRecorded)
            {
                return written is { Conflicts.HasConflicts: true } conflict ? conflict
                    : throw new InvalidOperationException(receipt.Detail);
            }

            // Publish restored baseline and semantic state only after proven rollback.
            result = written ?? new(command.MutationSetId, receipt.ChangedFiles, new ConflictReport(command.MutationSetId, []));
            _rollbackEdits.TryRemove(owned.Key, out _);
            var requiresSemanticRefresh = _analyzer?.HasSemanticInputs(owned.Key, workspace.Isolation.RepositoryPath, reverse) != false;

            // Remove feedback for semantic source that rollback replaced.
            if (requiresSemanticRefresh)
            {
                _feedback.TryRemove(current.SessionId, out _);
            }

            _runs.TryAdd(current.RunId, (current.SessionId, owned.Key));
            await _workspaces.PromoteBaselineAsync(owned.Key, result.RestoredFiles, CancellationToken.None);

            // Refresh semantic state after the restored baseline is published.
            if (requiresSemanticRefresh)
            {
                await RefreshSemanticsAsync(command.SessionId, CancellationToken.None);
            }
        }

        // Record cumulative evidence after releasing the repository edit lease.
        _ = await RecordRunOutcomeAsync(command.SessionId, owned.Value.RunId, ExecutionCheckpointPhase.RolledBack, CancellationToken.None);
        return result;
    }

    /// <inheritdoc />
    public async Task<MutationCommitResult> HandleAsync(AuthorizeSourceEditCommand command, CancellationToken cancellationToken = default)
    {
        // Direct edits require final authorization rather than trial application.
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();

        // Reject trial authorization for direct edits.
        if (command.Approval.Level == MutationApprovalLevel.ApplyThenAccept)
        {
            throw new NotSupportedException("Direct edits require final exact-diff authorization; trial application is not supported.");
        }

        // Resolve review once and await the original edit command's outcome.
        var pending = GetPending(command.SessionId, command.MutationSetId);

        // Reject a second decision for the same exact review.
        if (!pending.Authorization.TrySetResult(command.Approval))
        {
            throw new InvalidOperationException("The exact edit review has already been resolved.");
        }

#pragma warning disable VSTHRD003 // The initiating edit command owns completion; review waits for its authoritative writer result.
        return await pending.Completion.Task.WaitAsync(cancellationToken);
#pragma warning restore VSTHRD003
    }

    /// <inheritdoc />
    public Task<bool> HandleAsync(RejectSourceEditCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GetPending(command.SessionId, command.MutationSetId).Authorization.TrySetResult(null));
    }

    /// <inheritdoc />
    public async Task<StagedMutationSet> HandleAsync(GetMutationReviewCommand command, CancellationToken cancellationToken = default)
    {
        // Bind review access to a live pending edit owned by this session.
        var pending = GetPending(command.SessionId, command.MutationSetId, readingReview: true);
        try
        {
            return await (_reviews ?? throw new InvalidOperationException("Mutation review is unavailable.")).HandleAsync(command, cancellationToken);
        }
        catch (KeyNotFoundException) when (pending.Authorization.Task.IsCompleted || !_pending.ContainsKey(command.MutationSetId))
        {
            throw new SourceEditReviewUnavailableException();
        }
    }

    /// <inheritdoc />
    public async Task<MutationPreview> HandleAsync(SetMutationPreviewCommand command, CancellationToken cancellationToken = default)
    {
        // Bind preview changes to a live pending edit owned by this session.
        var pending = GetPending(command.SessionId, command.MutationSetId, readingReview: true);
        try
        {
            return await (_previews ?? throw new InvalidOperationException("Mutation preview is unavailable.")).HandleAsync(command, cancellationToken);
        }
        catch (KeyNotFoundException) when (pending.Authorization.Task.IsCompleted || !_pending.ContainsKey(command.MutationSetId))
        {
            throw new SourceEditReviewUnavailableException();
        }
    }

    /// <summary>Checks scope before capturing and comparing named endpoints under the caller's edit lease.</summary>
    internal static async Task<(string[] Paths, SourceEditReceipt? Rejection)> CheckProposalAsync(
        ApplySourceEditCommand command,
        ITransactionalWorkspace workspace,
        ITransactionalWorkspaceResolver workspaces,
        IPromptLoader prompts,
        CancellationToken cancellationToken)
    {
        // Authorize both endpoints of moves before asking the workspace to read any bytes.
        var repository = workspace.Isolation.RepositoryPath;
        var paths = command.Instructions.Mutations
            .SelectMany(change => change is MoveFileMutationProposal move
                ? new[] { change.RelativePath, move.DestinationRelativePath }
                : [change.RelativePath])
            .Select(path => MutationMaterializer.NormalizeEndpoint(repository, path, workspace.AllowsExternalEditPaths))
            .Distinct(RepositoryPathPolicy.GetPathComparer(repository))
            .ToArray();
        MutationPathScopePolicy.ValidatePaths(command.MutationScope, repository, paths);
        workspace.ValidateEditPaths(paths);

        // Compare only with the generation returned by this capture, not an earlier workspace snapshot.
        var baseline = await workspaces.PromoteBaselineAsync(command.WorkspaceId, paths, cancellationToken);
        return (paths, SourceEditObservationPolicy.CheckBeforeStaging(command, baseline, paths, prompts, workspace.AllowsExternalEditPaths));
    }

    /// <summary>Reads existing baseline identity without acquiring an edit lease or scanning files.</summary>
    internal WorkspaceBaseline? GetReceiptBaseline(WorkspaceId? workspaceId)
    {
        // An absent or retired workspace has no receipt baseline to expose.
        if (workspaceId is null)
        {
            return null;
        }

        try
        {
            return _workspaces.GetWorkspace(workspaceId.Value).Baseline;
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Releases a review obligation after delivery or when an active goal receives only informational feedback.</summary>
    internal void ReleaseFeedbackReview(SessionId sessionId, RunId runId, SourceEditAnalysis analysis)
    {
        // Release only the same effect and claimed review revision.
        if (!_feedback.TryGetValue(sessionId, out var delivery) || delivery.EffectId != analysis.EffectId)
        {
            return;
        }

        // Leave another owner's review or a newer revision unchanged.
        if (delivery.PausedGoalReview is { } review && (review.ClaimedBy != runId || review.Revision != analysis.Revision))
        {
            return;
        }

        // Acknowledge the received revision and release its review claim.
        if (delivery.FinalFeedbackRevision <= analysis.Revision || delivery.PausedGoalReview is not null)
        {
            // A resumed worker only acknowledges the snapshot it received. Keep the original
            // edit owner available for a newer publication, even if this snapshot was complete.
            var carryForward = delivery.CarryForward && (delivery.PausedGoalReview is null || delivery.RunId != runId
                || analysis.Pending || analysis.Analyzers.Status == "pending");
            var acknowledged = delivery with
            {
                FinalFeedbackRevision = delivery.FinalFeedbackRevision > analysis.Revision ? delivery.FinalFeedbackRevision : null,
                PausedGoalReview = null,
                CarryForward = carryForward,
                Reviewed = analysis,
            };
            _feedback.TryUpdate(sessionId, acknowledged, delivery);
        }
    }

    /// <summary>Tracks undelivered goal diagnostics for the next work round or a later resumed run.</summary>
    internal void DeferFeedbackReview(SessionId sessionId, RunId runId, SourceEditAnalysis analysis, bool keepClaim = false)
    {
        // Retain only feedback owned by this run at the same revision.
        if (_feedback.TryGetValue(sessionId, out var delivery)
            && (delivery.PausedGoalReview is { } review ? review.ClaimedBy : delivery.RunId) == runId
            && delivery.EffectId == analysis.EffectId && delivery.FinalFeedbackRevision == analysis.Revision && delivery.Revision <= analysis.Revision)
        {
            _feedback.TryUpdate(sessionId, delivery with { CarryForward = true, PausedGoalReview = new(analysis.Revision, keepClaim ? runId : null) }, delivery);
        }
    }

    /// <summary>Identifies rounds whose closing answer must pass through the edit feedback decision.</summary>
    internal bool HasFeedbackForRound(SessionId sessionId, RunId runId) =>
        _feedback.TryGetValue(sessionId, out var delivery) && (delivery.RunId == runId || delivery.CarryForward);

    /// <summary>Reports whether another worker still owes delivery of this goal's edit diagnostics.</summary>
    internal bool IsGoalFeedbackClaimedByAnotherRun(SessionId sessionId, RunId runId) =>
        _feedback.TryGetValue(sessionId, out var delivery) && delivery.PausedGoalReview?.ClaimedBy is { } owner && owner != runId;

    /// <summary>Checks for actionable changes since the worker received the edit receipt or a later diagnostic update.</summary>
    internal bool NeedsGoalFeedbackReview(SessionId sessionId, SourceEditAnalysis analysis) =>
        _feedback.TryGetValue(sessionId, out var delivery) && delivery.EffectId == analysis.EffectId
        && analysis.Revision >= delivery.Revision && SourceEditAnalysisProjection.HasNewActionableFindings(analysis, delivery.Reviewed);

    /// <summary>Checks for actionable analysis published after the closing round's feedback check, without claiming delivery.</summary>
    internal bool HasUnreviewedGoalFeedback(SessionId sessionId, RunId runId) =>
        _feedback.TryGetValue(sessionId, out var delivery) && (delivery.RunId == runId || delivery.CarryForward)
        && GetLatestFeedback(delivery, out var replacementPending) is { Obsolete: false, CommittedGeneration: not null } latest
        && !replacementPending && NeedsGoalFeedbackReview(sessionId, latest);

    /// <summary>Captures the exact analyzer owner with the result before consuming delivery bookkeeping.</summary>
    internal async Task<SourceEditFeedbackDelivery?> WaitForFinalFeedbackDeliveryAsync(SessionId sessionId, RunId runId, bool retainGoalFeedback, CancellationToken cancellationToken)
    {
        // Claim feedback and allow at most one final wait per applied effect.
        cancellationToken.ThrowIfCancellationRequested();
        var feedback = TakeFeedbackDelivery(sessionId, runId, retainGoalFeedback);

        // Skip a final wait already attempted or no longer owned by this run.
        if (!_feedback.TryGetValue(sessionId, out var delivery) || delivery.SessionId != sessionId
            || delivery.FinalWaitAttempted || !HasPendingFeedback(delivery, runId)
            || !_feedback.TryUpdate(sessionId, delivery with { FinalWaitAttempted = true }, delivery))
        {
            return RequireFinalFeedbackReview(sessionId, feedback);
        }

        // Zero is an immediate final decision with the same visible incomplete outcome as an expired wait.
        if (_finalFeedbackWait == TimeSpan.Zero)
        {
            await _events.PublishAsync(
                new DiagnosticObserved(sessionId, DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", "Validation incomplete: post-edit feedback was still pending at the final-feedback boundary.") { IncompleteSemanticEffectId = delivery.EffectId },
                cancellationToken);
            var available = TakeFeedbackDelivery(sessionId, runId, retainGoalFeedback)
                ?? (retainGoalFeedback ? feedback : GetLatestFeedbackDelivery(delivery) ?? feedback);
            return RequireFinalFeedbackReview(sessionId, available);
        }

        // Bound the wait while preserving caller cancellation and feedback ownership.
        using var deadline = new CancellationTokenSource(_finalFeedbackWait, _timeProvider);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        // Return if checks finished before the wait began.
        if (!HasPendingFeedback(delivery, runId))
        {
            return RequireFinalFeedbackReview(sessionId, TakeFeedbackDelivery(sessionId, runId, retainGoalFeedback) ?? feedback);
        }

        // Report pending checks before observing their existing owner.
        var pending = GetLatestFeedback(delivery);
        var checks = pending is { Pending: true, Analyzers.Status: "pending" } ? "compiler analysis and analyzers"
            : pending?.Analyzers.Status == "pending" ? "analyzers" : "compiler analysis";
        await _events.PublishAsync(
            new DiagnosticObserved(sessionId, DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", $"Waiting for {checks} to finish.") { PendingSemanticEffectId = delivery.EffectId },
            cancellationToken);
        try
        {
            // Observe the same effect until pending checks finish.
            while (HasPendingFeedback(delivery, runId))
            {
                _ = GetLatestFeedback(delivery, out var replacementPending);

                // Wait for replacement semantic state through its existing owner.
                if (replacementPending && _semanticRefresh is not null)
                {
                    await _semanticRefresh.EnsureCurrentAsync(sessionId, SemanticRefreshReason.HostMutation, waiting.Token);
                    continue;
                }

                // Observe the existing semantic owner, including replacement snapshots and retirement.
                // Polling also handles promotion after the compiler completion event has already fired.
                await Task.Delay(TimeSpan.FromMilliseconds(100), waiting.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Preserve timed-out feedback for a later turn.
            if (_feedback.TryGetValue(sessionId, out var timedOut) && timedOut.EffectId == delivery.EffectId)
            {
                _feedback.TryUpdate(sessionId, timedOut with { CarryForward = true }, timedOut);
            }

            await _events.PublishAsync(
                new DiagnosticObserved(sessionId, DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", "Validation incomplete: semantic checks did not finish before the final-feedback deadline. Still-current results may reach a future turn.") { IncompleteSemanticEffectId = delivery.EffectId },
                cancellationToken);
            var available = TakeFeedbackDelivery(sessionId, runId, retainGoalFeedback)
                ?? (retainGoalFeedback ? feedback : GetLatestFeedbackDelivery(delivery) ?? feedback);
            return RequireFinalFeedbackReview(sessionId, available);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var failure = ReportFeedbackFailure(delivery, "Replacement semantic refresh", exception);
            await _events.PublishAsync(
                new DiagnosticObserved(sessionId, DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", failure.Omissions[0]),
                cancellationToken);
            var current = _feedback.GetValueOrDefault(sessionId) ?? delivery;
            var unavailable = TakeUnavailableFeedback(current, failure);
            return RequireFinalFeedbackReview(sessionId, unavailable is null ? feedback : new SourceEditFeedbackDelivery(current.RunId, unavailable));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return RequireFinalFeedbackReview(sessionId, TakeFeedbackDelivery(sessionId, runId, retainGoalFeedback) ?? feedback);
    }

    private SourceEditFeedbackDelivery? TakeFeedbackDelivery(SessionId sessionId, RunId runId, bool retainGoalFeedback)
    {
        // Read only feedback owned by this run or retained for a later run.
        if (!_feedback.TryGetValue(sessionId, out var delivered) || (delivered.RunId != runId && !delivered.CarryForward))
        {
            return null;
        }

        var latest = GetLatestFeedback(delivered, out var replacementPending);

        // A failed lookup may have recorded its first failure on this delivery.
        if (!_feedback.TryGetValue(sessionId, out var current) || current.EffectId != delivered.EffectId
            || (current.Revision > delivered.Revision && (latest is null || latest.Revision < current.Revision)))
        {
            return null;
        }

        delivered = current;

        // Do not deliver snapshots while replacement publication is pending.
        if (replacementPending)
        {
            // Refresh may still be publishing a completed candidate or installing
            // replacement analysis for a retired snapshot of the same applied effect.
            return null;
        }

        // Report unavailable analysis instead of retired coverage.
        if (latest?.Obsolete != false || (latest.CommittedGeneration is null && !latest.Pending && latest.Analyzers.Status != "pending"))
        {
            var unavailable = TakeUnavailableFeedback(delivered, latest);
            return unavailable is null ? null : new SourceEditFeedbackDelivery(delivered.RunId, unavailable);
        }

        // Deliver only a newer committed snapshot or an unclaimed paused review.
        var resumeReview = delivered.PausedGoalReview is { ClaimedBy: null } review && latest.Revision == review.Revision;

        // Deliver only newer committed snapshots or unclaimed reviews.
        if (latest.Revision < delivered.Revision || (latest.Revision == delivered.Revision && !resumeReview) || latest.CommittedGeneration is null)
        {
            return null;
        }

        // Keep actionable goal feedback claimed until the receiving round succeeds.
        if (delivered.PausedGoalReview is not null || (retainGoalFeedback
            && SourceEditAnalysisProjection.HasNewActionableFindings(latest, delivered.Reviewed)))
        {
            return _feedback.TryUpdate(sessionId, delivered with { Revision = latest.Revision, CarryForward = true, PausedGoalReview = new(latest.Revision, runId) }, delivered) ? new SourceEditFeedbackDelivery(delivered.RunId, latest) : null;
        }

        // Retire delivered carry-forward feedback when no goal review is required.
        if (!retainGoalFeedback && delivered.RunId != runId && !latest.Pending && latest.Analyzers.Status != "pending")
        {
            return _feedback.TryRemove(new KeyValuePair<SessionId, FeedbackDelivery>(sessionId, delivered)) ? new SourceEditFeedbackDelivery(delivered.RunId, latest) : null;
        }

        return _feedback.TryUpdate(sessionId, delivered with { Revision = latest.Revision }, delivered) ? new SourceEditFeedbackDelivery(delivered.RunId, latest) : null;
    }

    private SourceEditFeedbackDelivery? GetLatestFeedbackDelivery(FeedbackDelivery delivery) =>
        GetLatestFeedback(delivery) is { } analysis ? new SourceEditFeedbackDelivery(delivery.RunId, analysis) : null;

    private SourceEditFeedbackDelivery? RequireFinalFeedbackReview(SessionId sessionId, SourceEditFeedbackDelivery? feedback)
    {
        // Retain the delivered revision as a final-review obligation.
        var analysis = feedback?.Analysis;

        // Record review obligations only for the current effect revision.
        if (analysis is not null && _feedback.TryGetValue(sessionId, out var delivery) && delivery.EffectId == analysis.EffectId
            && delivery.Revision <= analysis.Revision)
        {
            _feedback.TryUpdate(sessionId, delivery with { FinalFeedbackRevision = analysis.Revision }, delivery);
        }

        return feedback;
    }

    private SourceEditAnalysis? TakeUnavailableFeedback(FeedbackDelivery delivery, SourceEditAnalysis? latest)
    {
        // Explain unavailable coverage without changing the recorded disk outcome.
        var reason = latest switch
        {
            null => "No analysis was found for the applied edit; current validation is incomplete.",
            { Obsolete: true } => "The applied edit's analysis was superseded without a pending replacement; current validation is incomplete.",
            _ => "No committed generation is available for the applied edit; current validation is incomplete.",
        };

        // Retain the validation obligation even after its one-time unavailable notice is consumed.
        // Preserve omissions, but never present retired coverage as current coverage.
        return !delivery.UnavailableDelivered
            && _feedback.TryUpdate(delivery.SessionId, delivery with { UnavailableDelivered = true, PausedGoalReview = null }, delivery)
            ? new SourceEditAnalysis
            {
                EffectId = delivery.EffectId,
                Revision = delivery.Revision + 1,
                Omissions = [reason, .. latest?.Omissions ?? []],
            }
            : null;
    }

    private SourceEditAnalysis? GetLatestFeedback(FeedbackDelivery delivery) => GetLatestFeedback(delivery, out _);

    private SourceEditAnalysis? GetLatestFeedback(FeedbackDelivery delivery, out bool replacementPending)
    {
        replacementPending = false;
        try
        {
            // Replacement installation precedes the coordinator becoming current. Read that
            // state FIRST: reading an old analysis before a now-current refresh can otherwise
            // misclassify a replacement that was installed between the two observations.
            var refreshPending = _semanticRefresh is not null
                && _semanticRefresh.TryGetWorkspaceId(delivery.SessionId, out var workspaceId)
                && workspaceId == delivery.WorkspaceId && !_semanticRefresh.IsCurrent(delivery.SessionId);
            var latest = _analyzer?.GetLatestAnalysis(delivery.SessionId, delivery.RunId, delivery.WorkspaceId, delivery.EffectId);
            replacementPending = refreshPending && latest is null or { Obsolete: true } or { CommittedGeneration: null };
            return latest;
        }
        catch (Exception exception)
        {
            return ReportFeedbackFailure(delivery, "Semantic feedback lookup", exception);
        }
    }

    private SourceEditAnalysis ReportFeedbackFailure(FeedbackDelivery delivery, string operation, Exception exception)
    {
        // Multiple completion/gating reads may encounter the same failure. Log it once per
        // effect, including its stack and host identities, while returning the reason each time.
        while (_feedback.TryGetValue(delivery.SessionId, out var current)
            && current.EffectId == delivery.EffectId && !current.FailureLogged)
        {
            // Log once after this reader claims the failure flag.
            if (_feedback.TryUpdate(delivery.SessionId, current with { FailureLogged = true }, current))
            {
                _logger.LogWarning(
                    exception,
                    "{Operation} failed for edit {EffectId}, workspace {WorkspaceId}, session {SessionId}, run {RunId}.",
                    operation,
                    delivery.EffectId,
                    delivery.WorkspaceId.Value,
                    delivery.SessionId.Value,
                    delivery.RunId.Value);
                break;
            }
        }

        // Bound failure detail returned with the incomplete-validation notice.
        var detail = _sanitizer.Sanitize($"{exception.GetType().Name}: {exception.Message}");

        // Truncate safe failure detail at the disclosure limit.
        if (detail.Length > 1024)
        {
            detail = detail[..1024] + "…";
        }

        return new SourceEditAnalysis
        {
            EffectId = delivery.EffectId,
            Revision = delivery.Revision + 1,
            Omissions = [$"{operation} failed ({detail}); current validation is incomplete. The edit's recorded disk outcome is unchanged."],
        };
    }

    private bool HasPendingFeedback(FeedbackDelivery delivery, RunId runId)
    {
        // Only the edit owner waits for pending analysis of this effect.
        if (delivery.RunId != runId)
        {
            return false;
        }

        var latest = GetLatestFeedback(delivery, out var replacementPending);
        return replacementPending || (latest is { Obsolete: false } && (latest.Pending || latest.Analyzers.Status == "pending"));
    }

    private async Task<SourceEditAnalysis?> AnalyzeCandidateAsync(ApplySourceEditCommand command, string repositoryPath, MutationEffectSnapshot snapshot, CancellationToken cancellationToken)
    {
        // Skip analysis when no semantic owner is configured.
        if (_analyzer is null)
        {
            return null;
        }

        try
        {
            // Establish current inputs before admitting the exact candidate.
            if (!_analyzer.HasSemanticInputs(command.WorkspaceId, repositoryPath, snapshot))
            {
                return null;
            }

            // Leave admission pending when current semantic inputs are unavailable.
            if (!await RefreshSemanticsAsync(command.SessionId, cancellationToken))
            {
                return new SourceEditAnalysis { EffectId = command.EffectId, Pending = true, Omissions = ["Pre-edit checks could not establish the current semantic generation."] };
            }

            // Zero observes only work that has already completed.
            var observation = _preEditCheckWait;
            var analysis = await _analyzer.AnalyzeCandidateAsync(command, repositoryPath, snapshot, observation, cancellationToken);
            return analysis is not null && analysis.EffectId != command.EffectId
                ? new SourceEditAnalysis { EffectId = command.EffectId, Obsolete = true, Omissions = ["The pre-edit result belongs to a different candidate."] }
                : analysis;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new SourceEditAnalysis { EffectId = command.EffectId, Obsolete = true, Omissions = ["The pre-edit observation failed before its completion could be verified."] };
        }
    }

    private async Task<bool> RefreshRecoveredSemanticsAsync(SessionId sessionId, IReadOnlyList<SemanticFileChange> changes, CancellationToken cancellationToken)
    {
        // Recovery needs no semantic wait when no coordinator is configured.
        if (_semanticRefresh is null)
        {
            return true;
        }

        // Recovery is an admission prerequisite, not an optional immediate-feedback observation.
        // The semantic owner supplies its lifecycle bounds; only caller cancellation limits this wait.
        foreach (var change in changes)
        {
            await _semanticRefresh.ObserveChangeAsync(change, cancellationToken);
        }

        await _semanticRefresh.EnsureCurrentAsync(sessionId, SemanticRefreshReason.HostMutation, cancellationToken);
        return true;
    }

    private async Task<bool> RefreshSemanticsAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        // Skip optional feedback when no coordinator is configured.
        if (_semanticRefresh is null)
        {
            return true;
        }

        // Bound observation without changing the semantic lifecycle.
        using var deadline = new CancellationTokenSource(_immediateAllowance, _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await _semanticRefresh.EnsureCurrentAsync(sessionId, SemanticRefreshReason.HostMutation, budget.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private PendingEdit GetPending(SessionId sessionId, MutationSetId mutationSetId, bool readingReview = false)
    {
        // Require an active edit before checking session ownership.
        if (!_pending.TryGetValue(mutationSetId, out var pending))
        {
            throw readingReview ? new SourceEditReviewUnavailableException()
                : new UnauthorizedAccessException("This session has no pending authorization for the edit.");
        }

        // Never expose another session's pending authorization.
        if (pending.SessionId != sessionId)
        {
            throw new UnauthorizedAccessException("This session has no pending authorization for the edit.");
        }

        return pending;
    }

    private sealed record PausedReview(long Revision, RunId? ClaimedBy);

    private sealed record FeedbackDelivery(SessionId SessionId, RunId RunId, WorkspaceId WorkspaceId, Guid EffectId, long Revision, SourceEditAnalysis Reviewed)
    {
        public bool FinalWaitAttempted { get; init; }

        public long? FinalFeedbackRevision { get; init; }

        public PausedReview? PausedGoalReview { get; init; }

        public bool UnavailableDelivered { get; init; }

        public bool FailureLogged { get; init; }

        public bool CarryForward { get; init; }
    }

    private sealed class PendingEdit
    {
        public PendingEdit(SessionId sessionId)
        {
            SessionId = sessionId;
        }

        public SessionId SessionId { get; }

        public TaskCompletionSource<MutationApproval?> Authorization { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<MutationCommitResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>One consumed feedback snapshot and the original run required by its semantic owner.</summary>
internal sealed record SourceEditFeedbackDelivery(RunId RunId, SourceEditAnalysis Analysis);
