namespace Threadsmith.Execution;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Persistence;

/// <summary>Serializes safe-boundary creation, restoration, and independent cloning of active sessions.</summary>
public sealed class SessionLifecycleApplication :
    ICommandHandler<CreateNewSessionCommand, SessionTransitionResult>,
    ICommandHandler<ListResumableSessionsCommand, IReadOnlyList<SessionCatalogEntry>>,
    ICommandHandler<ResumeSessionCommand, SessionTransitionResult>,
    ICommandHandler<CloneSessionCommand, SessionTransitionResult>,
    ICommandHandler<GetActiveSessionCommand, SessionCatalogEntry>
{
    private readonly ActiveModelSelectionService? _activeModels;
    private readonly IContextAssembler _contextAssembler;
    private readonly IEvidenceStore _evidenceStore;
    private readonly ILogger<SessionLifecycleApplication> _logger;
    private readonly IDomainEventStream _events;
    private readonly ISessionLifecycleStore _lifecycleStore;
    private readonly JsonlModelExchangeLog? _modelExchangeLog;
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>>? _prepareNewSession;
    private readonly Action<SessionCatalogEntry>? _sessionActivated;
    private readonly Func<SessionId, CancellationToken, Task>? _releaseSessionWorkspaces;
    private readonly InMemoryProjectionStore _projections;
    private readonly ISessionRestorer _restorer;
    private readonly IExecutionCheckpointStore? _executionCheckpoints;
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly SessionApplication _sessions;
    private readonly SessionUsageProjection _usage;
    private readonly TimeProvider _timeProvider;
    private SessionCatalogEntry? _active;
    private SessionId? _preparedWorkspaceSession;
    private string _repositoryDisplayName;
    private string _repositoryIdentity;

    /// <summary>Initializes a new instance of the <see cref="SessionLifecycleApplication"/> class.</summary>
    public SessionLifecycleApplication(
        string repositoryPath,
        ISessionLifecycleStore lifecycleStore,
        ISessionRestorer restorer,
        SessionApplication sessions,
        InMemoryProjectionStore projections,
        IDomainEventStream events,
        IEvidenceStore evidenceStore,
        IContextAssembler contextAssembler,
        SessionUsageProjection usage,
        ActiveModelSelectionService? activeModels = null,
        TimeProvider? timeProvider = null,
        JsonlModelExchangeLog? modelExchangeLog = null,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? prepareNewSession = null,
        IExecutionCheckpointStore? executionCheckpoints = null,
        Action<SessionCatalogEntry>? sessionActivated = null,
        ILogger<SessionLifecycleApplication>? logger = null,
        Func<SessionId, CancellationToken, Task>? releaseSessionWorkspaces = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentNullException.ThrowIfNull(lifecycleStore);
        ArgumentNullException.ThrowIfNull(restorer);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(projections);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(evidenceStore);
        ArgumentNullException.ThrowIfNull(contextAssembler);
        ArgumentNullException.ThrowIfNull(usage);
        (_repositoryIdentity, _repositoryDisplayName) = CreateRepositoryBinding(repositoryPath);

        _lifecycleStore = lifecycleStore;
        _modelExchangeLog = modelExchangeLog;
        _prepareNewSession = prepareNewSession;
        _sessionActivated = sessionActivated;
        _releaseSessionWorkspaces = releaseSessionWorkspaces;
        _restorer = restorer;
        _executionCheckpoints = executionCheckpoints;
        _sessions = sessions;
        _projections = projections;
        _events = events;
        _evidenceStore = evidenceStore;
        _logger = logger ?? NullLogger<SessionLifecycleApplication>.Instance;
        _contextAssembler = contextAssembler;
        _usage = usage;
        _activeModels = activeModels;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets the last activated durable session, or null before a successful transition.</summary>
    public SessionCatalogEntry? ActiveSession => Volatile.Read(ref _active);

    /// <inheritdoc />
    public Task<SessionTransitionResult> HandleAsync(
        CreateNewSessionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return TransitionAsync(SessionTransitionKind.New, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionCatalogEntry>> HandleAsync(
        ListResumableSessionsCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.MaximumCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(command));
        }

        return await _lifecycleStore.ListAsync(_repositoryIdentity, command.MaximumCount, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SessionTransitionResult> HandleAsync(
        ResumeSessionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return TransitionAsync(SessionTransitionKind.Resume, command.SessionId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SessionTransitionResult> HandleAsync(
        CloneSessionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return TransitionAsync(SessionTransitionKind.Clone, null, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SessionCatalogEntry> HandleAsync(
        GetActiveSessionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ActiveSession
            ?? throw new InvalidOperationException("No active session has been initialized."));
    }

    /// <summary>Persists the current session model snapshot after a successful model/reasoning change.</summary>
    public async Task CheckpointActiveSelectionAsync(CancellationToken cancellationToken = default)
    {
        await _transitionGate.WaitAsync(cancellationToken);
        try
        {
            if (_active is null)
            {
                return;
            }

            if (!_active.IsWritable && _active.State == SessionLifecycleState.Unavailable)
            {
                _sessions.RegisterRestoredSession(_active.SessionId);
                _active = _active with { IsWritable = true };
            }

            _active = await CheckpointAsync(_active, SessionLifecycleState.Active, cancellationToken);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    /// <summary>Rebinds lifecycle creation and selection to a newly opened repository.</summary>
    public Task BindRepositoryAsync(string repositoryPath, CancellationToken cancellationToken = default)
    {
        return BindRepositoryCoreAsync(repositoryPath, null, cancellationToken);
    }

    /// <summary>Commits prepared repository services after lifecycle preparation and before activating the new session.</summary>
    /// <param name="repositoryPath">The host-selected repository root.</param>
    /// <param name="commitRepositoryBinding">The last fallible binding step; it must not throw after committing destructive changes.</param>
    /// <param name="cancellationToken">Cancels preparation and the final binding operation.</param>
    public Task BindRepositoryAsync(
        string repositoryPath,
        Func<CancellationToken, Task> commitRepositoryBinding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commitRepositoryBinding);
        return BindRepositoryCoreAsync(repositoryPath, commitRepositoryBinding, cancellationToken);
    }

    /// <summary>Persists current usage and selector metadata after a terminal turn boundary.</summary>
    public async Task CheckpointCompletedTurnAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        await _transitionGate.WaitAsync(cancellationToken);
        try
        {
            if (_active is not { } active || active.SessionId != sessionId)
            {
                return;
            }

            _active = await CheckpointAsync(active, active.State, cancellationToken);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    /// <summary>Records and persists background usage in one lifecycle transition without changing the active session or its model selection.</summary>
    public async Task CheckpointBackgroundUsageAsync(
        string repositoryIdentity,
        SessionId sessionId,
        ModelRequestUsageId requestId,
        ModelUsage? usage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentNullException.ThrowIfNull(requestId);

        // Serialize with foreground checkpoints and repository/session transitions.
        await _transitionGate.WaitAsync(cancellationToken);
        try
        {
            var entry = await _lifecycleStore.GetAsync(sessionId, cancellationToken)
                ?? throw new InvalidOperationException("The originating usage session is missing.");
            if (!string.Equals(entry.RepositoryIdentity, repositoryIdentity, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The originating usage repository does not match the session.");
            }

            // Resume must not restore an old subtotal between observation and persistence.
            if (usage is null)
            {
                _usage.ObserveMissing(sessionId, requestId);
            }
            else
            {
                _usage.Observe(sessionId, requestId, usage);
            }

            // Use durable source metadata, not the current repository, state, or selector.
            var checkpoint = await CheckpointAsync(entry, entry.State, cancellationToken, preserveModelSelection: true);
            if (_active?.SessionId == sessionId)
            {
                _active = checkpoint;
            }
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    /// <summary>Rejects repository changes while session work is active.</summary>
    public void EnsureIdle()
    {
        if (_sessions.HasActiveWork)
        {
            throw new InvalidOperationException("Repository rebinding requires a complete safe boundary. Cancel or finish active work first.");
        }
    }

    /// <summary>Drains session work before application resource disposal.</summary>
    public Task StopRunsAsync(CancellationToken cancellationToken = default) => _sessions.StopRunsAsync(cancellationToken);

    private async Task BindRepositoryCoreAsync(
        string repositoryPath,
        Func<CancellationToken, Task>? commitRepositoryBinding,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        (var nextIdentity, var nextDisplayName) = CreateRepositoryBinding(repositoryPath);
        await _transitionGate.WaitAsync(cancellationToken);
        try
        {
            var sameRepository = string.Equals(nextIdentity, _repositoryIdentity, StringComparison.Ordinal);
            if (sameRepository && commitRepositoryBinding is null)
            {
                return;
            }

            if (_sessions.HasActiveWork)
            {
                throw new InvalidOperationException(
                    "Repository rebinding requires a complete safe boundary. Cancel or finish active work first.");
            }

            if (sameRepository)
            {
                if (commitRepositoryBinding is not null)
                {
                    await commitRepositoryBinding(cancellationToken);
                }

                return;
            }

            // Checkpoint the source and prepare the new binding, restoring source identity if preparation fails.
            var previousIdentity = _repositoryIdentity;
            var previousDisplayName = _repositoryDisplayName;
            var source = _active;
            try
            {
                if (source is not null)
                {
                    _active = source = await CheckpointAsync(
                        source,
                        SessionLifecycleState.Idle,
                        cancellationToken,
                        preserveModelSelection: true);
                }

                _repositoryIdentity = nextIdentity;
                _repositoryDisplayName = nextDisplayName;
                var result = await CreateNewAsync(source, commitRepositoryBinding, cancellationToken);
                _sessionActivated?.Invoke(result.ActiveSession);
            }
            catch (Exception bindingFailure)
            {
                await ReleasePreparedWorkspacesAsync(source?.SessionId);
                _active = source;
                _repositoryIdentity = previousIdentity;
                _repositoryDisplayName = previousDisplayName;
                if (source is not null)
                {
                    try
                    {
                        _active = await CheckpointAsync(
                            source,
                            SessionLifecycleState.Active,
                            CancellationToken.None,
                            preserveModelSelection: true);
                    }
                    catch (Exception rollbackFailure)
                    {
                        throw new AggregateException("Repository binding failed and its source session checkpoint could not be restored.", bindingFailure, rollbackFailure);
                    }
                }

                throw;
            }

            await ReleaseSourceEvidenceAsync(source, CancellationToken.None);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    private async Task<SessionTransitionResult> TransitionAsync(
        SessionTransitionKind kind,
        SessionId? requestedSessionId,
        CancellationToken cancellationToken)
    {
        await _transitionGate.WaitAsync(cancellationToken);
        try
        {
            if (_sessions.HasActiveWork)
            {
                throw new InvalidOperationException(
                    "Session transition requires a complete safe boundary. Cancel or finish active work first.");
            }

            var source = _active;
            var sourceSelection = CaptureModelSelection();
            if (kind == SessionTransitionKind.Resume
                && source is { IsWritable: true } current
                && current.SessionId == requestedSessionId)
            {
                _sessionActivated?.Invoke(current);
                return CreateResult(
                    kind,
                    current,
                    current.SessionId,
                    [],
                    _usage.GetDurableSnapshot(current.SessionId));
            }

            SessionTransitionResult result;
            try
            {
                if (kind == SessionTransitionKind.New && source is not null && _modelExchangeLog is not null)
                {
                    await _modelExchangeLog.RotateAsync(cancellationToken);
                }

                if (source is not null)
                {
                    _active = source = await CheckpointAsync(
                        source,
                        SessionLifecycleState.Idle,
                        cancellationToken);
                }

                result = kind switch
                {
                    SessionTransitionKind.New => await CreateNewAsync(source, cancellationToken),
                    SessionTransitionKind.Resume => await ResumeAsync(
                        requestedSessionId ?? throw new ArgumentException("A session id is required."),
                        source,
                        cancellationToken),
                    SessionTransitionKind.Clone => await CloneAsync(
                        source ?? throw new InvalidOperationException("No active session is available to clone."),
                        cancellationToken),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind)),
                };
                _sessionActivated?.Invoke(result.ActiveSession);
            }
            catch
            {
                await ReleasePreparedWorkspacesAsync(source?.SessionId);
                if (source is not null)
                {
                    if (sourceSelection is not null && _activeModels is not null)
                    {
                        _ = await _activeModels.RestoreSessionSelectionAsync(
                            sourceSelection,
                            CancellationToken.None);
                    }

                    _active = await CheckpointAsync(
                        source,
                        SessionLifecycleState.Active,
                        CancellationToken.None);
                }

                throw;
            }

            // Cleanup is outside the rollback region. A committed activation must not be undone.
            await ReleaseSourceEvidenceAsync(source, CancellationToken.None);
            return result;
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    private async Task ReleasePreparedWorkspacesAsync(SessionId? sourceSessionId)
    {
        if (_preparedWorkspaceSession is { } prepared)
        {
            _preparedWorkspaceSession = null;
            if (prepared != sourceSessionId)
            {
                await ReleaseWorkspaceBindingsAsync(prepared, CancellationToken.None);
            }
        }
    }

    private async Task ReleaseWorkspaceBindingsAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        if (_releaseSessionWorkspaces is not null)
        {
            try
            {
                await _releaseSessionWorkspaces(sessionId, cancellationToken);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Workspace cleanup failed for inactive session {SessionId}", sessionId.Value);
            }
        }
    }

    private async Task ReleaseSourceEvidenceAsync(SessionCatalogEntry? source, CancellationToken cancellationToken)
    {
        _preparedWorkspaceSession = null;
        if (source is null || source.SessionId == _active?.SessionId)
        {
            return;
        }

        try
        {
            await _evidenceStore.ReleaseSessionAsync(source.SessionId, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Evidence residency cleanup failed for inactive session {SessionId}", source.SessionId.Value);
        }

        await ReleaseWorkspaceBindingsAsync(source.SessionId, cancellationToken);
    }

    private Task<SessionTransitionResult> CreateNewAsync(SessionCatalogEntry? source, CancellationToken cancellationToken)
    {
        return CreateNewAsync(source, null, cancellationToken);
    }

    private async Task<SessionTransitionResult> CreateNewAsync(
        SessionCatalogEntry? source,
        Func<CancellationToken, Task>? commitRepositoryBinding,
        CancellationToken cancellationToken)
    {
        var preparationWarnings = _prepareNewSession is null
            ? []
            : await _prepareNewSession(cancellationToken);

        // Register and persist the destination before seeding repository state or committing external bindings.
        var now = _timeProvider.GetUtcNow();
        var sessionId = await _sessions.CreateRegisteredSessionAsync("Interactive", cancellationToken);
        _preparedWorkspaceSession = sessionId;
        var entry = new SessionCatalogEntry
        {
            SessionId = sessionId,
            RepositoryIdentity = _repositoryIdentity,
            RepositoryDisplayName = _repositoryDisplayName,
            CreatedAt = now,
            UpdatedAt = now,
            State = SessionLifecycleState.Active,
            ConversationMode = ConversationContextMode.ConversationAware,
            ModelSelection = CaptureModelSelection(),
        };
        entry = await _lifecycleStore.CreateAsync(
            entry,
            new SessionDurableUsage(0, 0, false, false, false),
            cancellationToken);

        // Only /new within the same repository inherits workspace/solution state.
        // A repository switch receives its authoritative state from RepositoryOpened.
        var sourceProjection = source?.RepositoryIdentity == entry.RepositoryIdentity
            ? _projections.GetSession(source.SessionId)
            : null;
        await SeedRepositoryProjectionAsync(sourceProjection, entry.SessionId, false, cancellationToken);
        _contextAssembler.InvalidateInspections();
        _projections.InvalidateContextInspections();
        if (commitRepositoryBinding is not null)
        {
            try
            {
                await commitRepositoryBinding(cancellationToken);
            }
            catch (Exception bindingFailure)
            {
                _sessions.UnregisterPreparedSession(entry.SessionId);
                try
                {
                    await _lifecycleStore.CheckpointAsync(
                        entry with { State = SessionLifecycleState.Unavailable, IsWritable = false },
                        new SessionDurableUsage(0, 0, false, false, false),
                        CancellationToken.None);
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException(
                        "Repository binding failed; the prepared session was revoked but its durable state could not be marked unavailable.",
                        bindingFailure,
                        cleanupFailure);
                }

                throw;
            }
        }

        _active = entry;
        return CreateResult(
            SessionTransitionKind.New,
            entry,
            source?.SessionId,
            preparationWarnings,
            new SessionDurableUsage(0, 0, false, false, false));
    }

    private async Task<SessionTransitionResult> ResumeAsync(
        SessionId sessionId,
        SessionCatalogEntry? source,
        CancellationToken cancellationToken)
    {
        var entry = await _lifecycleStore.GetAsync(sessionId, cancellationToken)
            ?? throw new KeyNotFoundException($"Session {sessionId.Value:D} was not found.");
        if (!string.Equals(entry.RepositoryIdentity, _repositoryIdentity, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Session {sessionId.Value:D} belongs to repository '{entry.RepositoryDisplayName}'. Open that repository before resuming it.");
        }

        // Re-evaluate durable history with the current reader. An earlier host may
        // have marked supported events legacy; catalog state must not make that permanent.
        var candidate = new InMemoryProjectionStore();
        var restoration = await _restorer.RestoreAsync(sessionId, candidate, cancellationToken);
        var key = new ProjectionKey("session", sessionId.Value.ToString("D"));
        var restoredProjection = await candidate.GetAsync<SessionProjection>(key, cancellationToken);
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(restoration.Warnings))
        {
            warnings.Add(restoration.Warnings);
        }

        if (_executionCheckpoints is not null
            && await _executionCheckpoints.HasUnresolvedLegacyEffectsAsync(_repositoryIdentity, cancellationToken))
        {
            warnings.Add("Legacy execution has unproven disk effects. History remains readable and ordinary conversation is available, but source edits require explicit repository recovery. Old plans cannot be resumed.");
        }

        var selectionRequired = false;
        if (entry.ModelSelection is { } selection && _activeModels is not null)
        {
            var modelWarning = await _activeModels.RestoreSessionSelectionAsync(selection, cancellationToken);
            if (modelWarning is not null)
            {
                warnings.Add(modelWarning);
                selectionRequired = modelWarning.Contains("Run /models", StringComparison.Ordinal);
            }
        }

        // Restore durable usage and checkpoint current writability before publishing the resumed session.
        var usage = await _lifecycleStore.GetUsageAsync(sessionId, cancellationToken);
        _usage.Restore(sessionId, usage);
        entry = entry with
        {
            State = restoration.IsLegacy
                ? SessionLifecycleState.Legacy
                : selectionRequired
                    ? SessionLifecycleState.Unavailable
                    : SessionLifecycleState.Active,
            IsWritable = !restoration.IsLegacy && !selectionRequired,
            UpdatedAt = _timeProvider.GetUtcNow(),
            ModelSelection = selectionRequired
                ? entry.ModelSelection
                : CaptureModelSelection() ?? entry.ModelSelection,
        };
        entry = await _lifecycleStore.CheckpointAsync(entry, usage, cancellationToken);
        var currentRepository = source is null ? null : _projections.GetSession(source.SessionId);
        if (restoredProjection is not null)
        {
            _projections.ReplaceSession(restoredProjection with
            {
                WorkspaceId = null,
                RepositoryTrust = null,
                SolutionPath = null,
                TargetFrameworks = [],
                SemanticConfidence = SemanticConfidenceLevel.None,
                IsSemanticLoadComplete = false,
            });
        }

        await SeedRepositoryProjectionAsync(currentRepository, sessionId, restoredProjection is null, cancellationToken);
        _sessions.RegisterRestoredSession(entry);
        Publish(entry);
        return CreateResult(SessionTransitionKind.Resume, entry, source?.SessionId, warnings, usage);
    }

    private async Task<SessionTransitionResult> CloneAsync(
        SessionCatalogEntry source,
        CancellationToken cancellationToken)
    {
        var sourceUsage = _usage.GetDurableSnapshot(source.SessionId);
        var now = _timeProvider.GetUtcNow();
        var destinationId = SessionId.New();
        var destination = source with
        {
            SessionId = destinationId,
            CreatedAt = now,
            UpdatedAt = now,
            State = SessionLifecycleState.Active,
            CloneSourceSessionId = source.SessionId,
            Goal = null,
            GoalRevision = 0,
            Preview = null,
            MessageCount = 0,
            IsWritable = true,
            ModelSelection = CaptureModelSelection() ?? source.ModelSelection,
        };
        var cloneUsage = new SessionDurableUsage(
            0,
            0,
            false,
            false,
            false,
            SaturatingAdd(sourceUsage.InheritedInputTokens, sourceUsage.InputTokens),
            SaturatingAdd(sourceUsage.InheritedOutputTokens, sourceUsage.OutputTokens));
        destination = await _lifecycleStore.CloneAsync(
            source.SessionId,
            destination,
            cloneUsage,
            cancellationToken);

        // Attach independent evidence, usage, and repository projections after the durable clone succeeds.
        await _evidenceStore.CopySessionAsync(source.SessionId, destinationId, cancellationToken);
        _sessions.RegisterRestoredSession(destinationId);
        _usage.Restore(destinationId, cloneUsage);
        await SeedRepositoryProjectionAsync(_projections.GetSession(source.SessionId), destinationId, true, cancellationToken);
        Publish(destination);
        return CreateResult(SessionTransitionKind.Clone, destination, source.SessionId, [], cloneUsage);
    }

    private async Task<SessionCatalogEntry> CheckpointAsync(
        SessionCatalogEntry entry,
        SessionLifecycleState state,
        CancellationToken cancellationToken,
        bool preserveModelSelection = false)
    {
        var checkpoint = entry with
        {
            State = state,
            UpdatedAt = _timeProvider.GetUtcNow(),
            ModelSelection = preserveModelSelection
                ? entry.ModelSelection
                : CaptureModelSelection() ?? entry.ModelSelection,
        };
        return await _lifecycleStore.CheckpointAsync(
            checkpoint,
            _usage.GetDurableSnapshot(entry.SessionId),
            cancellationToken);
    }

    private SessionModelSelectionRecord? CaptureModelSelection()
    {
        if (_activeModels is null)
        {
            return null;
        }

        var selection = _activeModels.Current;
        return new SessionModelSelectionRecord
        {
            ProviderId = selection.ProviderId,
            ProfileId = selection.Profile.Id,
            ReasoningLevel = selection.ReasoningLevel.ToString(),
            Generation = selection.Generation,
        };
    }

    private async Task SeedRepositoryProjectionAsync(
        SessionProjection? source,
        SessionId destinationSessionId,
        bool createBaseProjection,
        CancellationToken cancellationToken)
    {
        _preparedWorkspaceSession = destinationSessionId;
        var now = _timeProvider.GetUtcNow();
        if (createBaseProjection)
        {
            await _events.PublishAsync(
                new SessionCreated(destinationSessionId, now, "Interactive"),
                cancellationToken);
        }

        if (source?.RepositoryPath is { } repositoryPath)
        {
            await _events.PublishAsync(
                new RepositoryOpened(
                    destinationSessionId,
                    now,
                    repositoryPath,
                    source.WorkspaceId ?? default,
                    source.RepositoryTrust ?? RepositoryTrustLevel.UntrustedInspection),
                cancellationToken);
        }

        if (source?.SolutionPath is { } solutionPath)
        {
            await _events.PublishAsync(
                new SolutionLoaded(
                    destinationSessionId,
                    now,
                    solutionPath,
                    source.WorkspaceId ?? default,
                    source.TargetFrameworks.ToArray()),
                cancellationToken);
        }

        if (source is not null && source.SemanticConfidence != SemanticConfidenceLevel.None)
        {
            await _events.PublishAsync(
                new SemanticConfidenceChanged(
                    destinationSessionId,
                    now,
                    source.SemanticConfidence.ToString()),
                cancellationToken);
        }

        if (source is { IsSemanticLoadComplete: true, WorkspaceId: { } workspaceId })
        {
            await _events.PublishAsync(
                new SemanticLoadCompleted(
                    destinationSessionId,
                    now,
                    workspaceId,
                    source.SemanticConfidence.ToString()),
                cancellationToken);
        }
    }

    private void Publish(SessionCatalogEntry entry)
    {
        _contextAssembler.InvalidateInspections();
        _projections.InvalidateContextInspections();
        _active = entry;
    }

    private static SessionTransitionResult CreateResult(
        SessionTransitionKind kind,
        SessionCatalogEntry entry,
        SessionId? sourceSessionId,
        IReadOnlyList<string> warnings,
        SessionDurableUsage usage)
    {
        return new SessionTransitionResult
        {
            Kind = kind,
            ActiveSession = entry,
            SourceSessionId = sourceSessionId,
            Warnings = warnings,
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            UsageIsEstimate = usage.IsEstimate,
            InheritedInputTokens = usage.InheritedInputTokens,
            InheritedOutputTokens = usage.InheritedOutputTokens,
        };
    }

    private static long SaturatingAdd(long left, long right)
    {
        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }

    private static (string Identity, string DisplayName) CreateRepositoryBinding(string repositoryPath)
    {
        var canonicalRepository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        var identity = RepositoryIdentity.Create(canonicalRepository);
        var displayName = Path.GetFileName(canonicalRepository);
        return (identity, string.IsNullOrWhiteSpace(displayName) ? canonicalRepository : displayName);
    }
}
