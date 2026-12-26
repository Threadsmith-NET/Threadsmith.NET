namespace Threadsmith.Execution;

using System.Security.Cryptography;
using System.Text.Json;
using Threadsmith.Core;

/// <summary>Owns write-ahead recording and failure reconciliation independently of plan progression.</summary>
internal sealed class MutationEffectJournal
{
    private readonly ICommandHandler<CommitMutationSetCommand, MutationCommitResult> _commits;
    private readonly ITransactionalWorkspaceResolver _workspaces;
    private readonly IExecutionCheckpointStore _checkpoints;
    private readonly IDomainEventStream _events;
    private readonly IMutationEffectStore? _effectStore;
    private readonly IExecutionArtifactPublisher? _artifacts;
    private readonly IPromptLoader _prompts;
    private readonly Func<SessionId, IReadOnlyList<SemanticFileChange>, CancellationToken, Task<bool>>? _refreshSemantics;

    /// <summary>Initializes a new instance of the <see cref="MutationEffectJournal"/> class.</summary>
    public MutationEffectJournal(
        ICommandHandler<CommitMutationSetCommand, MutationCommitResult> commits,
        ITransactionalWorkspaceResolver workspaces,
        IExecutionCheckpointStore checkpoints,
        IDomainEventStream events,
        IMutationEffectStore? effectStore,
        IExecutionArtifactPublisher? artifacts,
        IPromptLoader prompts,
        Func<SessionId, IReadOnlyList<SemanticFileChange>, CancellationToken, Task<bool>>? refreshSemantics = null)
    {
        // Validate required owners before retaining journal dependencies.
        ArgumentNullException.ThrowIfNull(commits);
        ArgumentNullException.ThrowIfNull(workspaces);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentNullException.ThrowIfNull(events);

        // Use the existing writer, stores, and event stream for every effect.
        _commits = commits;
        _workspaces = workspaces;
        _checkpoints = checkpoints;
        _events = events;
        _effectStore = effectStore;
        _artifacts = artifacts;
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _refreshSemantics = refreshSemantics;
    }

    /// <summary>Returns an existing outcome without replaying its side effect.</summary>
    public async Task<SourceEditReceipt?> ReplayEditAsync(ApplySourceEditCommand command, CancellationToken cancellationToken)
    {
        // Look up the durable outcome before considering another write.
        var store = _effectStore ?? throw new InvalidOperationException("The direct effect store is unavailable.");
        var record = await store.GetEffectAsync(command.EffectId, cancellationToken);

        // Return when no durable outcome exists for this edit.
        if (record is null)
        {
            return null;
        }

        // Bind a retry to the same owner, repository, and instructions.
        var workspace = _workspaces.GetWorkspace(command.WorkspaceId);

        // Reject retry identities that do not match the original owner and request.
        if (record.SessionId != command.SessionId || record.RunId != command.RunId
            || record.RepositoryIdentity != RepositoryIdentity.Create(workspace.Isolation.RepositoryPath)
            || record.RequestIdentity != GetEditRequestIdentity(command))
        {
            throw new UnauthorizedAccessException("An edit retry identity cannot authorize different instructions or another owner.");
        }

        // Reconcile only an outcome that is not yet final.
        return record.Receipt is { Status: not SourceEditStatus.RecoveryRequired } receipt
            ? receipt : await ReconcileEditAsync(record, workspace, command.SessionId, command.MutationScope, cancellationToken);
    }

    /// <summary>Reconciles prior interrupted effects before admitting a subsequent edit.</summary>
    public async Task ReconcileRepositoryAsync(ITransactionalWorkspace workspace, SessionId sessionId, MutationPathScope? requestingScope, CancellationToken cancellationToken)
    {
        // Block legacy effects whose disk state cannot be proved by this journal.
        var store = _effectStore ?? throw new InvalidOperationException("The direct effect store is unavailable.");

        // Require explicit recovery for unresolved legacy disk effects.
        if (await _checkpoints.HasUnresolvedLegacyEffectsAsync(RepositoryIdentity.Create(workspace.Isolation.RepositoryPath), cancellationToken))
        {
            throw new InvalidOperationException("Legacy execution has unproven disk effects. Explicit repository recovery is required; old plans cannot be resumed.");
        }

        // Resolve every earlier effect before admitting another edit.
        await foreach (var record in store.ReadUnresolvedEffectsAsync(
            RepositoryIdentity.Create(workspace.Isolation.RepositoryPath), cancellationToken))
        {
            var receipt = await ReconcileEditAsync(record, workspace, sessionId, requestingScope, cancellationToken);

            // Block new edits until the earlier outcome is final and recorded.
            if (receipt.Status == SourceEditStatus.RecoveryRequired || !receipt.DurableOutcomeRecorded)
            {
                throw new InvalidOperationException("An earlier edit blocks further source editing. " + receipt.Detail);
            }
        }
    }

    /// <summary>Records an immutable non-write decision atomically, without inventing a pending write intent.</summary>
    public async Task<SourceEditReceipt> RecordRejectionAsync(ApplySourceEditCommand command, SourceEditReceipt receipt, CancellationToken cancellationToken)
    {
        // Record the rejection with the same immutable request identity as a write.
        var store = _effectStore ?? throw new InvalidOperationException("The direct effect store is unavailable.");
        var workspace = _workspaces.GetWorkspace(command.WorkspaceId);
        var record = new MutationEffectRecord
        {
            EffectId = command.EffectId,
            SessionId = command.SessionId,
            RunId = command.RunId,
            WorkspaceId = command.WorkspaceId,
            RepositoryIdentity = RepositoryIdentity.Create(workspace.Isolation.RepositoryPath),
            RequestIdentity = GetEditRequestIdentity(command),
            MutationSetId = receipt.MutationSetId,
            HasWriteIntent = false,
            Receipt = receipt,
        };

        // A repeated request receives its existing outcome instead of a second record.
        return await store.TryBeginEffectAsync(record, cancellationToken) ? receipt
            : await ReplayEditAsync(command, cancellationToken) ?? throw new InvalidDataException("The recorded rejection disappeared.");
    }

    /// <summary>Persists exact approved byte identities before invoking the sole transaction writer.</summary>
    public async Task<SourceEditReceipt> CommitEditAsync(
        ApplySourceEditCommand command,
        StagedMutationSet staged,
        MutationApproval approval,
        MutationEffectSnapshot? authorizedSnapshot = null,
        IReadOnlyDictionary<string, ExecutionArtifactReference?>? originals = null,
        CancellationToken cancellationToken = default)
    {
        // Reject a staged transaction owned by a different edit.
        if (staged.MutationSet.SessionId != command.SessionId || staged.MutationSet.RunId != command.RunId
            || staged.MutationSet.WorkspaceId != command.WorkspaceId)
        {
            throw new UnauthorizedAccessException("The edit and transaction owners differ.");
        }

        // Bind durable intent to the exact approved endpoints and original evidence.
        var workspace = _workspaces.GetWorkspace(command.WorkspaceId);
        var snapshot = authorizedSnapshot ?? await workspace.CaptureEffectAsync(staged.MutationSet.MutationSetId, approval, cancellationToken);
        MutationPathScopePolicy.ValidatePaths(command.MutationScope, workspace.Isolation.RepositoryPath, snapshot.Endpoints.Select(endpoint => endpoint.RelativePath));
        var record = new MutationEffectRecord
        {
            EffectId = command.EffectId,
            SessionId = command.SessionId,
            RunId = command.RunId,
            WorkspaceId = command.WorkspaceId,
            RepositoryIdentity = RepositoryIdentity.Create(workspace.Isolation.RepositoryPath),
            RequestIdentity = GetEditRequestIdentity(command),
            MutationSetId = staged.MutationSet.MutationSetId,
            OriginalFiles = originals ?? new Dictionary<string, ExecutionArtifactReference?>(),
            CreationContent = snapshot.CreationContent,
        };

        // Delegate intent recording and writer reconciliation to the shared effect path.
        return await CommitEffectAsync(
            record,
            snapshot,
            token => _commits.HandleAsync(new(command.SessionId, staged.MutationSet.MutationSetId, approval), token),
            cancellationToken);
    }

    /// <summary>Records exact intent and reconciles the existing writer's outcome for edits and explicit rollback.</summary>
    public async Task<SourceEditReceipt> CommitEffectAsync(
        MutationEffectRecord record,
        MutationEffectSnapshot snapshot,
        Func<CancellationToken, Task<MutationCommitResult>> write,
        CancellationToken cancellationToken)
    {
        // Retain and read back exact effect identities before recording write intent.
        var store = _effectStore ?? throw new InvalidOperationException("The direct effect store is unavailable.");
        var artifacts = _artifacts ?? throw new InvalidOperationException("The effect artifact owner is unavailable.");
        var workspace = _workspaces.GetWorkspace(record.WorkspaceId);
        var snapshotJson = JsonSerializer.Serialize(snapshot);
        var artifact = await artifacts.PublishAsync(record.SessionId, "mutationEffectSnapshot", snapshotJson, cancellationToken);

        // Verify retained intent bytes before any write can occur.
        if (await artifacts.ReadAsync(artifact, cancellationToken) != snapshotJson)
        {
            throw new InvalidDataException("Exact effect identities could not be retained safely; no edit was applied.");
        }

        // Reserve the effect identity durably before admitting activity or invoking the writer.
        record = record with { SnapshotArtifact = artifact };

        // Reuse the existing outcome when this effect was already reserved.
        if (!await store.TryBeginEffectAsync(record, cancellationToken))
        {
            var previous = await store.GetEffectAsync(record.EffectId, cancellationToken)
                ?? throw new InvalidDataException("The existing edit intent disappeared.");

            // Reject an effect identity assigned to another operation.
            if (previous.SessionId != record.SessionId || previous.RunId != record.RunId
                || previous.RepositoryIdentity != record.RepositoryIdentity || previous.RequestIdentity != record.RequestIdentity)
            {
                throw new UnauthorizedAccessException("An effect identity cannot be reused by another operation.");
            }

            return previous.Receipt is { Status: not SourceEditStatus.RecoveryRequired } replayReceipt
                ? replayReceipt : await ReconcileEditAsync(previous, workspace, record.SessionId, null, cancellationToken);
        }

        // Admit pending activity before the sole writer can change disk state.
        var operation = new ExecutionOperationRecord
        {
            OperationId = record.EffectId,
            Kind = "source-edit",
            State = ExecutionOperationState.Pending,
            ExpectedPreState = artifact.ContentHash,
        };
        try
        {
            await PublishOperationAsync(record.SessionId, record.RunId, operation, cancellationToken);
        }
        catch (Exception)
        {
            return await RecordEditOutcomeAsync(record, new(record.EffectId, record.MutationSetId, SourceEditStatus.NotApplied, [], "Edit activity could not be admitted; the writer was not invoked."), CancellationToken.None);
        }

        // Invoke the sole writer only after intent and pending activity have been retained.
        SourceEditReceipt receipt;
        try
        {
            receipt = await InvokeWriterAsync(_prompts, workspace.Isolation.RepositoryPath, record.EffectId, snapshot, write, cancellationToken);
        }
        catch (Exception)
        {
            // After write intent, caller cancellation cannot abandon recording the proven disk outcome.
            return await ReconcileEditAsync(record, workspace, record.SessionId, null, CancellationToken.None, cancellationToken);
        }

        return await RecordEditOutcomeAsync(record, receipt, CancellationToken.None);
    }

    /// <summary>Publishes the bounded durable effect identity and status.</summary>
    public Task PublishOperationAsync(
        SessionId sessionId,
        RunId runId,
        ExecutionOperationRecord operation,
        CancellationToken cancellationToken)
    {
        // Project durable operation identity and state without exposing writer internals.
        return _events.PublishAsync(
            new ExecutionSideEffectRecorded(
                sessionId,
                DateTimeOffset.UtcNow,
                runId,
                operation.OperationId,
                operation.Kind,
                operation.State),
            cancellationToken);
    }

    /// <summary>Returns only proven writer outcomes. Other failures propagate to durable reconciliation.</summary>
    internal static async Task<SourceEditReceipt> InvokeWriterAsync(
        IPromptLoader prompts,
        string repositoryPath,
        Guid effectId,
        MutationEffectSnapshot snapshot,
        Func<CancellationToken, Task<MutationCommitResult>> write,
        CancellationToken cancellationToken)
    {
        // Translate only conflicts that the writer proves occurred before any write.
        MutationCommitResult committed;
        try
        {
            committed = await write(cancellationToken);
        }
        catch (WorkspaceConflictException exception)
        {
            // The sole writer establishes this rejection before modifying any target.
            return SourceEditObservationPolicy.CreateConflict(prompts, repositoryPath, effectId, snapshot.MutationSetId, exception.Report);
        }

        // A successful writer has verified the exact authorized identities.
        var detail = "The authorized changes were applied and their exact bytes verified. " + FormatVerifiedEffects(snapshot);
        return new(effectId, committed.MutationSetId, SourceEditStatus.Applied, committed.ChangedFiles, detail) { Commit = committed };
    }

    private static string GetEditRequestIdentity(ApplySourceEditCommand command)
    {
        // Preserve historical parent retry identities; child retries additionally bind their frozen authority.
        var bytes = command.MutationScope is null
            ? JsonSerializer.SerializeToUtf8Bytes(command.Instructions)
            : JsonSerializer.SerializeToUtf8Bytes(new { command.Instructions, command.MutationScope });
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>Describes verified endpoint effects without inferring success from the model's rationale.</summary>
    private static string FormatVerifiedEffects(MutationEffectSnapshot snapshot)
    {
        // Describe each endpoint from its verified before and after identities.
        return "Verified disk effects: " + string.Join("; ", snapshot.Endpoints.Select(endpoint =>
        {
            var path = JsonSerializer.Serialize(endpoint.RelativePath);

            // Describe unchanged endpoints without claiming a write.
            if (endpoint.BeforeSha256 == endpoint.AfterSha256)
            {
                return $"Unchanged {path} (file remains {(endpoint.AfterSha256 is null ? "absent" : "present")})";
            }

            return endpoint.AfterSha256 is null
                ? $"Deleted entire file {path} (file is absent)"
                : endpoint.BeforeSha256 is null
                    ? $"Created file {path} (file is present)"
                    : $"Updated file {path} (file is present)";
        })) + ".";
    }

    private async Task<SourceEditReceipt> ReconcileEditAsync(
        MutationEffectRecord record,
        ITransactionalWorkspace workspace,
        SessionId refreshSessionId,
        MutationPathScope? requestingScope,
        CancellationToken cancellationToken,
        CancellationToken? publicationToken = null)
    {
        // Load the durable snapshot and verify its transaction identity.
        var recoveryToken = publicationToken ?? cancellationToken;
        var artifacts = _artifacts ?? throw new InvalidOperationException("The effect artifact owner is unavailable.");
        var reference = record.SnapshotArtifact ?? throw new InvalidDataException("A write intent has no exact snapshot.");
        var json = await artifacts.ReadAsync(reference, cancellationToken)
            ?? throw new InvalidDataException("The durable mutation snapshot is missing or corrupt; no write may be replayed.");
        var snapshot = JsonSerializer.Deserialize<MutationEffectSnapshot>(json)
            ?? throw new InvalidDataException("The durable mutation snapshot is unreadable.");

        // Reject a retained snapshot for a different transaction.
        if (snapshot.MutationSetId != record.MutationSetId)
        {
            throw new InvalidDataException("The durable mutation snapshot has a different effect identity.");
        }

        // A child cannot use unrelated interrupted effects to recover creations outside its assignment.
        MutationPathScopePolicy.ValidatePaths(requestingScope, workspace.Isolation.RepositoryPath, snapshot.Endpoints.Select(endpoint => endpoint.RelativePath));

        // Inspect disk state and recover only approved missing creations.
        MutationEffectReconciliation reconciliation;
        var recovered = false;
        string? blockedReason = null;
        try
        {
            reconciliation = await workspace.ReconcileEffectAsync(snapshot, cancellationToken);

            // Limit cancelled requests to inspection when disk state is uncertain.
            if (recoveryToken.IsCancellationRequested && reconciliation == MutationEffectReconciliation.Indeterminate)
            {
                reconciliation = MutationEffectReconciliation.Indeterminate;
                blockedReason = "The caller cancelled; only disk inspection was performed. A later admitted invocation must complete recovery.";
            }

            // Recover missing creations only from approved retained content.
            else if (reconciliation == MutationEffectReconciliation.Indeterminate)
            {
                var creations = record.CreationContent;

                // Load creation bytes only when the effect records their presence.
                if (creations is null && record.HasCreationContent)
                {
                    var store = _effectStore ?? throw new InvalidOperationException("The direct effect store is unavailable.");
                    creations = await store.GetCreationContentAsync(record.EffectId, recoveryToken);
                }

                // Restore only the missing files covered by approved creation bytes.
                if (creations is { Count: > 0 })
                {
                    reconciliation = await workspace.RecoverMissingCreationsAsync(snapshot, creations, record.SessionId, recoveryToken);
                    recovered = reconciliation == MutationEffectReconciliation.Applied;
                }

                // Keep inspection-only effects blocked when no creation bytes exist.
                else
                {
                    blockedReason = "The mixed effect lacks approved creation content; legacy and rollback intents are inspection-only.";
                }
            }

            // Publish recovered final state only with valid recovery authority.
            if (reconciliation == MutationEffectReconciliation.Applied)
            {
                // Failure inspection and recording survive cancellation, but recovery publication must not.
                recoveryToken.ThrowIfCancellationRequested();
                await workspace.ValidateRecoveryAuthorityAsync(snapshot, recoveryToken);

                // Keep intent unresolved until every affected path is visible to dependent work,
                // even when it lies outside the next requesting edit.
                await _workspaces.PromoteBaselineAsync(workspace.Baseline.WorkspaceId, snapshot.Endpoints.Select(endpoint => endpoint.RelativePath).ToArray(), recoveryToken);
                var changes = snapshot.Endpoints.Select(endpoint =>
                {
                    var kind = endpoint switch
                    {
                        { AfterSha256: null } => SemanticFileChangeKind.Deleted,
                        { BeforeSha256: null } => SemanticFileChangeKind.Created,
                        _ => SemanticFileChangeKind.Changed,
                    };
                    return new SemanticFileChange(refreshSessionId, Path.GetFullPath(endpoint.RelativePath, workspace.Isolation.RepositoryPath), kind, SemanticRefreshReason.HostMutation);
                }).ToArray();

                // Keep recovery unresolved if dependent semantic state cannot refresh.
                if (_refreshSemantics is not null && !await _refreshSemantics(refreshSessionId, changes, recoveryToken))
                {
                    throw new IOException("Recovered disk effects are final, but workspace semantic refresh is unavailable.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (recoveryToken.IsCancellationRequested)
        {
            reconciliation = MutationEffectReconciliation.Indeterminate;
            blockedReason = "The caller cancelled recovery publication; the existing intent remains unresolved.";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or MutationPolicyException or NotSupportedException)
        {
            reconciliation = MutationEffectReconciliation.Indeterminate;
            blockedReason = exception.Message;
        }

        // Derive the receipt from proven disk state and any blocked publication, not the attempted operation.
        var status = reconciliation switch
        {
            MutationEffectReconciliation.Applied => SourceEditStatus.Applied,
            MutationEffectReconciliation.Original => SourceEditStatus.NotApplied,
            _ => SourceEditStatus.RecoveryRequired,
        };
        var changed = status == SourceEditStatus.Applied ? snapshot.Endpoints.Select(item => item.RelativePath).ToArray() : [];
        var detail = "Editing remains blocked: " + (blockedReason ?? "The repository matches neither the complete original nor final byte identities; unsupported remaining operations require explicit recovery.");

        // Report verified final bytes and whether missing creations were restored.
        if (status == SourceEditStatus.Applied)
        {
            detail = recovered
                ? "The interrupted edit's missing approved creations were recovered and all final bytes verified."
                : "The interrupted edit's exact final bytes were verified; the effect was not replayed.";
            detail += " " + FormatVerifiedEffects(snapshot);
        }

        // Report original bytes without replaying the edit.
        else if (status == SourceEditStatus.NotApplied)
        {
            detail = "The edit's exact original bytes remain present; the effect was not replayed.";
        }

        // Persist the proven result through the ordinary edit completion path.
        var receipt = new SourceEditReceipt(record.EffectId, record.MutationSetId, status, changed, detail)
        {
            Commit = status == SourceEditStatus.Applied
                ? new MutationCommitResult(record.MutationSetId, snapshot.AppliedMutations, changed, string.Empty, false)
                : null,
        };
        return await RecordEditOutcomeAsync(record, receipt, cancellationToken);
    }

    private async Task<SourceEditReceipt> RecordEditOutcomeAsync(MutationEffectRecord record, SourceEditReceipt receipt, CancellationToken cancellationToken)
    {
        // Persist the outcome before publishing completion activity.
        var store = _effectStore ?? throw new InvalidOperationException("The direct effect store is unavailable.");
        try
        {
            await store.CompleteEffectAsync(record.EffectId, receipt, cancellationToken);
        }
        catch (Exception)
        {
            // Retain the write-ahead intent for reconciliation. Never turn proven disk effects into a non-write report.
            return receipt with
            {
                DurableOutcomeRecorded = false,
                Detail = receipt.Detail + " Durable outcome recording is pending; the existing intent must be reconciled before another edit.",
            };
        }

        // Completion delivery failure does not change the recorded disk outcome.
        try
        {
            await PublishEditCompletionAsync(record, receipt, cancellationToken);
        }
        catch (Exception)
        {
            return receipt with { Detail = receipt.Detail + " The durable outcome was recorded, but completion activity delivery failed." };
        }

        return receipt;
    }

    private Task PublishEditCompletionAsync(MutationEffectRecord record, SourceEditReceipt receipt, CancellationToken cancellationToken)
    {
        // Map the disk receipt to durable completion activity.
        var operation = new ExecutionOperationRecord
        {
            OperationId = record.EffectId,
            Kind = "source-edit",
            State = receipt.Status == SourceEditStatus.RecoveryRequired ? ExecutionOperationState.RecoveryRequired
                : receipt.Status == SourceEditStatus.NotApplied ? ExecutionOperationState.RolledBack : ExecutionOperationState.Completed,
            ExpectedPreState = (record.SnapshotArtifact ?? throw new InvalidDataException("A write intent has no exact snapshot.")).ContentHash,
            Reconciliation = receipt.Detail,
        };
        return PublishOperationAsync(record.SessionId, record.RunId, operation, cancellationToken);
    }
}
