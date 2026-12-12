namespace Threadsmith.Execution;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Persistence;
using Threadsmith.Tools;

/// <summary>Coordinates scripted sessions through application commands.</summary>
public sealed partial class SessionApplication :
    ICommandHandler<CreateSessionCommand, SessionId>,
    ICommandHandler<SubmitRequestCommand, RunId>,
    ICommandHandler<WaitForRunCommand, bool>,
    ICommandHandler<CancelRunCommand, bool>,
    ICommandHandler<RequestRunSteeringPauseCommand, RunSteeringPauseRequestResult>,
    ICommandHandler<WaitForRunSteeringPauseCommand, RunSteeringPauseWaitResult>,
    ICommandHandler<SubmitRunSteeringCommand, RunSteeringSubmissionResult>,
    ICommandHandler<SetConversationContextModeCommand, bool>,
    ICommandHandler<GetConversationStateCommand, ConversationStateSnapshot>,
    ICommandHandler<SessionGoalCommand, SessionGoalResult>,
    ISemanticRefreshPublicationGate
{
    private static readonly Meter _meter = new("Threadsmith.Execution");
    private static readonly Histogram<double> _semanticAdmissionWait = _meter.CreateHistogram<double>(
        "threadsmith.semantic.refresh.admission_wait.duration",
        "ms");

    private readonly Func<IBudget> _budgetFactory;
    private readonly IContextAssembler? _contextAssembler;
    private readonly IConversationStore? _conversationStore;
    private readonly IManagedRepositoryMemoryService? _repositoryMemories;
    private readonly IRepositoryMemoryOptionsProvider? _repositoryMemoryOptions;
    private readonly IRepositoryIntelligenceStatusProvider? _repositoryIntelligence;
    private readonly IRepositoryIntelligenceOperations? _intelligenceOperations;
    private readonly IConversationToolSnapshotStore? _conversationToolSnapshots;
    private readonly CorrectiveMessageFactory _correctiveMessages;
    private readonly IPromptLoader _prompts;
    private readonly ConversationContextMode _defaultConversationMode;
    private readonly ModelProfileId? _defaultModelProfileId;
    private readonly IEvidenceStore? _evidenceStore;
    private readonly IHookCoordinator? _hooks;
    private readonly ISemanticRefreshCoordinator? _semanticRefreshCoordinator;
    private readonly SourceEditApplication? _sourceEdits;
    private readonly IActiveTurnCompactor? _activeTurnCompactor;
    private readonly ActiveTurnCompactionPolicy _activeTurnCompactionPolicy;
    private readonly ActiveTurnCompactionCandidateProfile? _activeTurnCompactionProfile;
    private readonly IDomainEventStream _events;
    private readonly ILogger<SessionApplication> _logger;
    private readonly ExecutionLimits _limits;
    private readonly IModelProvider _model;
    private readonly IModelProvider? _goalAssessmentProvider;
    private readonly IImageArtifactStore? _imageArtifacts;
    private readonly IReceiptEvidenceStore? _receiptEvidenceStore;
    private readonly SessionYoloMode? _yoloMode;

    private readonly ConcurrentDictionary<RunId, RunRegistration> _runs = new();
    private readonly ConcurrentDictionary<SemanticAdmissionKey, SemaphoreSlim> _semanticAdmissionGates = new();
    private readonly RunSteeringCoordinator _steering;
    private readonly UserQuestionCoordinator? _userQuestions;
    private readonly IOutputSanitizer _sanitizer;
    private readonly ConcurrentDictionary<SessionId, LiveSession> _sessions = new();
    private readonly ConcurrentDictionary<SessionId, SemaphoreSlim> _goalGates = new();
    private readonly ISessionLifecycleStore? _sessionLifecycleStore;
    private readonly Func<SessionId, CancellationToken, Task<ToolInvocationContext>>?
        _toolContextFactory;

    private readonly Func<SessionId, RunId, ConversationMessageId, string, CancellationToken, Task<IReadOnlyList<UserUrlReference>>>?
        _userUrlIntake;

    private readonly TimeProvider _outputClock;
    private readonly IToolInvocationPipeline? _toolPipeline;
    private readonly IToolRegistry? _toolRegistry;
    private readonly SessionModelPreferences? _sessionPreferences;
    private readonly SessionUsageProjection? _sessionUsage;
    private readonly Func<ModelProfileId, CancellationToken, Task<ActiveModelSelectionResult>>?
        _selectActiveModel;

    /// <summary>Gets whether any model or governed run is still active.</summary>
    public bool HasActiveWork => _runs.Values.Any(registration => !registration.Completion.Task.IsCompleted);

    /// <summary>Cancels and joins registered runs before their dependencies and scratchpad are disposed.</summary>
    public async Task StopRunsAsync(CancellationToken cancellationToken = default)
    {
        var runs = _runs.ToArray();
        foreach (var (_, registration) in runs)
        {
            await registration.CancellationLifetime.CancelAsync();
        }

        foreach (var (runId, registration) in runs)
        {
            try
            {
                await registration.Completion.Task.WaitAsync(cancellationToken);
            }
            catch (Exception) when (registration.Completion.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
            {
                // Terminal failure/cancellation was already published by the run; it is now joined.
            }
            finally
            {
                if (registration.Completion.Task.IsCompleted && _runs.TryRemove(new KeyValuePair<RunId, RunRegistration>(runId, registration)))
                {
                    registration.CancellationLifetime.Dispose();
                }
            }
        }

        await JoinGoalAssessmentsAsync(cancellationToken);
    }

    /// <summary>Creates and registers one session using the ordinary durable event boundary.</summary>
    public Task<SessionId> CreateRegisteredSessionAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        return HandleAsync(new CreateSessionCommand(name), cancellationToken);
    }

    /// <summary>Registers restored session availability without treating read-only history as a missing session.</summary>
    public void RegisterRestoredSession(SessionId sessionId, bool isWritable = true)
    {
        if (sessionId == default)
        {
            throw new ArgumentException("The session id cannot be default.", nameof(sessionId));
        }

        _sessions.AddOrUpdate(sessionId, new LiveSession(isWritable), (_, existing) => existing with { IsWritable = isWritable });
    }

    /// <summary>Hydrates durable goal state before the resumed session is published.</summary>
    public void RegisterRestoredSession(SessionCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        RegisterRestoredSession(entry.SessionId, entry.IsWritable);
        var restored = new LiveSession(
            entry.IsWritable,
            entry.Goal,
            entry.GoalRevision,
            entry.Goal is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var previous = _sessions[entry.SessionId];
        _sessions[entry.SessionId] = restored;
        previous.GoalReplaced?.TrySetResult();
    }

    /// <inheritdoc />
    public async Task<TResult> PublishAsync<TResult>(
        SessionId sessionId,
        WorkspaceId workspaceId,
        Func<CancellationToken, Task<TResult>> publication,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == default)
        {
            throw new ArgumentException("The session id cannot be default.", nameof(sessionId));
        }

        ArgumentNullException.ThrowIfNull(publication);
        var admissionGate = _semanticAdmissionGates.GetOrAdd(
            SemanticAdmissionKey.Create(sessionId, workspaceId),
            static _ => new SemaphoreSlim(1, 1));
        await admissionGate.WaitAsync(cancellationToken);
        try
        {
            // Compiler operations retain their source generation and actual resource lifetime.
            // Waiting for this run here would deadlock an edit that publishes its own next generation.
            return await publication(cancellationToken);
        }
        finally
        {
            admissionGate.Release();
        }
    }

    /// <summary>Initializes a new instance of the <see cref="SessionApplication"/> class.</summary>
    public SessionApplication(
        IDomainEventStream events,
        IModelProvider model,
        IBudget budget,
        IOutputSanitizer sanitizer,
        ILogger<SessionApplication> logger,
        IToolInvocationPipeline? toolPipeline = null,
        Func<SessionId, CancellationToken, Task<ToolInvocationContext>>?
            toolContextFactory = null,
        IContextAssembler? contextAssembler = null,
        IEvidenceStore? evidenceStore = null,
        IToolRegistry? toolRegistry = null,
        ModelProfileId? defaultModelProfileId = null,
        ExecutionLimits? limits = null,
        SessionModelPreferences? sessionPreferences = null,
        SessionUsageProjection? sessionUsage = null,
        IConversationStore? conversationStore = null,
        ConversationContextMode defaultConversationMode = ConversationContextMode.ConversationAware,
        IHookCoordinator? hooks = null,
        Func<IBudget>? budgetFactory = null,
        Func<SessionId, RunId, ConversationMessageId, string, CancellationToken, Task<IReadOnlyList<UserUrlReference>>>?
            userUrlIntake = null,
        IActiveTurnCompactor? activeTurnCompactor = null,
        ActiveTurnCompactionPolicy? activeTurnCompactionPolicy = null,
        ActiveTurnCompactionCandidateProfile? activeTurnCompactionProfile = null,
        Func<ModelProfileId, CancellationToken, Task<ActiveModelSelectionResult>>? selectActiveModel = null,
        IConversationToolSnapshotStore? conversationToolSnapshots = null,
        RunSteeringCoordinator? steering = null,
        CorrectiveMessageFactory? correctiveMessages = null,
        IPromptLoader? prompts = null,
        ISemanticRefreshCoordinator? semanticRefreshCoordinator = null,
        IManagedRepositoryMemoryService? repositoryMemories = null,
        IRepositoryMemoryOptionsProvider? repositoryMemoryOptions = null,
        SourceEditApplication? sourceEdits = null,
        IRepositoryIntelligenceStatusProvider? repositoryIntelligence = null,
        IRepositoryIntelligenceOperations? intelligenceOperations = null,
        IImageArtifactStore? imageArtifacts = null,
        UserQuestionCoordinator? userQuestions = null,
        IReceiptEvidenceStore? receiptEvidenceStore = null,
        IModelProvider? goalAssessmentProvider = null,
        TimeProvider? outputClock = null,
        ISessionLifecycleStore? sessionLifecycleStore = null,
        SessionYoloMode? yoloMode = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        _receiptEvidenceStore = receiptEvidenceStore;
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(correctiveMessages);
        ArgumentNullException.ThrowIfNull(prompts);
        if ((toolPipeline is null) != (toolContextFactory is null))
        {
            throw new ArgumentException(
                "The tool pipeline and invocation-context factory must be configured together.",
                nameof(toolPipeline));
        }

        _events = events;
        _sessionLifecycleStore = sessionLifecycleStore;
        _yoloMode = yoloMode;
        _outputClock = outputClock ?? TimeProvider.System;
        _userQuestions = userQuestions;
        _model = model;
        _goalAssessmentProvider = goalAssessmentProvider ?? (activeTurnCompactionProfile is null ? model : null);
        _imageArtifacts = imageArtifacts;
        _budgetFactory = budgetFactory ?? budget switch
        {
            ExecutionBudget executionBudget => executionBudget.CreateScope,
            _ => () => budget,
        };
        _sanitizer = sanitizer;
        _logger = logger;
        _toolPipeline = toolPipeline;
        _toolContextFactory = toolContextFactory;
        _contextAssembler = contextAssembler;
        _evidenceStore = evidenceStore;
        _sourceEdits = sourceEdits;
        _hooks = hooks;
        _activeTurnCompactor = activeTurnCompactor;
        _activeTurnCompactionPolicy = activeTurnCompactionPolicy ?? new ActiveTurnCompactionPolicy();
        _activeTurnCompactionPolicy.Validate();
        _activeTurnCompactionProfile = activeTurnCompactionProfile;
        _userUrlIntake = userUrlIntake;
        _toolRegistry = toolRegistry;
        _defaultModelProfileId = defaultModelProfileId;
        _limits = limits ?? ExecutionLimits.Default;
        _sessionPreferences = sessionPreferences;
        _sessionUsage = sessionUsage;
        _selectActiveModel = selectActiveModel;
        _conversationStore = conversationStore;
        _repositoryMemories = repositoryMemories;
        _repositoryMemoryOptions = repositoryMemoryOptions;
        _repositoryIntelligence = repositoryIntelligence;
        _intelligenceOperations = intelligenceOperations;
        _conversationToolSnapshots = conversationToolSnapshots;
        _steering = steering ?? new RunSteeringCoordinator(_limits);
        _correctiveMessages = correctiveMessages;
        _prompts = prompts;
        _semanticRefreshCoordinator = semanticRefreshCoordinator;
        if (!Enum.IsDefined(defaultConversationMode))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultConversationMode));
        }

        _defaultConversationMode = defaultConversationMode;
    }

    /// <inheritdoc />
    public async Task<SessionId> HandleAsync(
        CreateSessionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Name);
        var id = SessionId.New();
        if (!_sessions.TryAdd(id, new LiveSession(true)))
        {
            throw new InvalidOperationException("The session identifier already exists.");
        }

        await _events.PublishAsync(
            new SessionCreated(id, DateTimeOffset.UtcNow, _sanitizer.Sanitize(command.Name)),
            cancellationToken);
        if (_conversationStore is not null)
        {
            await _conversationStore.SetModeAsync(id, _defaultConversationMode, cancellationToken);
        }

        return id;
    }

    /// <inheritdoc />
    public async Task<RunId> HandleAsync(
        SubmitRequestCommand command,
        CancellationToken cancellationToken = default)
    {
        // Freeze before semantic admission; the registration takes an overlapping lease before this one ends.
        using var admissionLease = _yoloMode?.EnterTurn();
        if (command.Images.Count == 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(command.Request);
        }
        else if (command.Images.Count > ImageArtifactLimits.MaximumCount)
        {
            throw new ArgumentException("A submission supports at most eight images.", nameof(command));
        }

        if (command.Images.Count > 0 && _contextAssembler is null)
        {
            throw new InvalidOperationException("Image submissions require the conversation context service.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_sessions.TryGetValue(command.SessionId, out var session))
        {
            throw new InvalidOperationException($"Session {command.SessionId.Value:D} does not exist.");
        }

        if (!session.IsWritable)
        {
            throw new InvalidOperationException($"Session {command.SessionId.Value:D} is read-only or awaiting model selection. Review the resume warnings; use /models to restore an unavailable model or /new to start a writable session.");
        }

        if (_semanticRefreshCoordinator is null)
        {
            return AdmitRun(command, default, cancellationToken);
        }

        // Serialize run registration with semantic publication, retrying if the refreshed workspace changes.
        var admissionStarted = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                var refreshResult = await _semanticRefreshCoordinator.EnsureCurrentAsync(
                    command.SessionId,
                    SemanticRefreshReason.UserAdmission,
                    cancellationToken);

                var expectedWorkspaceId = refreshResult.WorkspaceId;
                var admissionGate = _semanticAdmissionGates.GetOrAdd(
                    SemanticAdmissionKey.Create(command.SessionId, expectedWorkspaceId),
                    static _ => new SemaphoreSlim(1, 1));
                var runId = default(RunId);
                RunRegistration? registration = null;
                var admitted = false;
                await admissionGate.WaitAsync(cancellationToken);
                try
                {
                    admitted = _semanticRefreshCoordinator.TryAdmitCurrent(
                        command.SessionId,
                        expectedWorkspaceId,
                        () => TryRegisterRun(
                            command,
                            expectedWorkspaceId,
                            cancellationToken,
                            out runId,
                            out registration));
                }
                finally
                {
                    admissionGate.Release();
                }

                if (!admitted)
                {
                    continue;
                }

                if (registration is null)
                {
                    throw new InvalidOperationException(
                        "Semantic admission completed without registering a run.");
                }

                _ = ExecuteRunAsync(command, runId, registration);
                return runId;
            }
        }
        finally
        {
            _semanticAdmissionWait.Record(
                Stopwatch.GetElapsedTime(admissionStarted).TotalMilliseconds);
        }
    }

    /// <inheritdoc />
    public async Task<bool> HandleAsync(
        WaitForRunCommand command,
        CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(command.RunId, out var registration))
        {
            throw new InvalidOperationException($"Run {command.RunId.Value:D} does not exist.");
        }

        try
        {
            return await registration.Completion.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            if (registration.Completion.Task.IsCompleted
                && _runs.TryRemove(new KeyValuePair<RunId, RunRegistration>(command.RunId, registration)))
            {
                registration.CancellationLifetime.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> HandleAsync(
        CancelRunCommand command,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_runs.TryGetValue(command.RunId, out var registration)
            || registration.SessionId != command.SessionId
            || registration.Completion.Task.IsCompleted)
        {
            return false;
        }

        return await registration.CancellationLifetime.CancelAsync();
    }

    /// <inheritdoc />
    public async Task<RunSteeringPauseRequestResult> HandleAsync(
        RequestRunSteeringPauseCommand command,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = _steering.RequestPause(command.SessionId, command.RunId);
        if (result.Status == RunSteeringPauseRequestStatus.Accepted)
        {
            await _events.PublishAsync(
                new RunSteeringPauseRequested(
                    command.SessionId,
                    DateTimeOffset.UtcNow,
                    command.RunId,
                    result.PauseId),
                cancellationToken);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<RunSteeringPauseWaitResult> HandleAsync(
        WaitForRunSteeringPauseCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await _steering.WaitForPauseAsync(
            command.SessionId,
            command.RunId,
            command.PauseId,
            cancellationToken);
        if (result.Status == RunSteeringPauseWaitStatus.Ready
            && _steering.TryMarkPausedPublished(command.SessionId, command.RunId, command.PauseId))
        {
            await _events.PublishAsync(
                new RunSteeringPaused(
                    command.SessionId,
                    DateTimeOffset.UtcNow,
                    command.RunId,
                    command.PauseId),
                cancellationToken);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<RunSteeringSubmissionResult> HandleAsync(
        SubmitRunSteeringCommand command,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sanitized = string.IsNullOrWhiteSpace(command.Text)
            ? null
            : _sanitizer.Sanitize(command.Text);
        var result = _steering.Submit(
            command.SessionId,
            command.RunId,
            command.PauseId,
            sanitized);
        if (result.Status is RunSteeringSubmissionStatus.Accepted
            or RunSteeringSubmissionStatus.Dismissed)
        {
            await _events.PublishAsync(
                new RunSteeringSubmitted(
                    command.SessionId,
                    DateTimeOffset.UtcNow,
                    command.RunId,
                    command.PauseId,
                    result.Sequence,
                    result.Status == RunSteeringSubmissionStatus.Accepted),
                cancellationToken);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<bool> HandleAsync(
        SetConversationContextModeCommand command,
        CancellationToken cancellationToken = default)
    {
        if (_conversationStore is null || !_sessions.TryGetValue(command.SessionId, out var session) || !session.IsWritable)
        {
            return false;
        }

        await _conversationStore.SetModeAsync(command.SessionId, command.Mode, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public Task<ConversationStateSnapshot> HandleAsync(
        GetConversationStateCommand command,
        CancellationToken cancellationToken = default)
    {
        return _conversationStore is null
            ? Task.FromResult(new ConversationStateSnapshot
            {
                SessionId = command.SessionId,
                Warnings = ["Conversation storage is not configured."],
            })
            : _conversationStore.GetSnapshotAsync(
                command.SessionId,
                command.IncludeBodies,
                command.HistoryWindow,
                cancellationToken);
    }

    /// <inheritdoc />
    public async Task<SessionGoalResult> HandleAsync(SessionGoalCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Action == SessionGoalAction.Set)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(command.Text);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(command.Text.Length, SessionGoalCommand.MaximumGoalLength);
        }
        else if (command.Text is not null || command.Action is not (SessionGoalAction.Show or SessionGoalAction.Cancel))
        {
            throw new ArgumentException("Invalid goal operation.", nameof(command));
        }

        var gate = _goalGates.GetOrAdd(command.SessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!_sessions.TryGetValue(command.SessionId, out var session))
            {
                throw new InvalidOperationException("The session does not exist.");
            }

            if (command.Action == SessionGoalAction.Show)
            {
                return new SessionGoalResult(session.Goal is null ? null : _sanitizer.Sanitize(session.Goal));
            }

            if (!session.IsWritable && command.Action == SessionGoalAction.Set)
            {
                throw new InvalidOperationException("Cannot set a goal in a read-only session.");
            }

            var next = session with { Goal = command.Text, GoalRevision = checked(session.GoalRevision + 1), GoalReplaced = command.Text is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
            await PersistGoalAsync(command.SessionId, session.GoalRevision, next.Goal, cancellationToken);
            _sessions[command.SessionId] = next;
            session.GoalReplaced?.TrySetResult();
            return new SessionGoalResult(
                next.Goal is null ? null : _sanitizer.Sanitize(next.Goal),
                WasCancelled: next.Goal is null && session.Goal is not null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Revokes admission for a newly created session whose repository binding failed.</summary>
    internal void UnregisterPreparedSession(SessionId sessionId)
    {
        _sessions.TryRemove(sessionId, out _);
    }

    private async Task PersistGoalAsync(SessionId sessionId, long revision, string? goal, CancellationToken cancellationToken)
    {
        if (_sessionLifecycleStore is not null
            && !await _sessionLifecycleStore.TryUpdateGoalAsync(sessionId, revision, goal is null ? null : _sanitizer.Sanitize(goal), cancellationToken))
        {
            // Reject stale writers rather than applying their decision to a newer goal.
            var current = await _sessionLifecycleStore.GetAsync(sessionId, cancellationToken);
            if (current is not null)
            {
                RegisterRestoredSession(current);
            }

            throw new InvalidOperationException("The durable goal changed or its session is missing. The goal operation was not accepted.");
        }
    }

    private sealed record LiveSession(bool IsWritable, string? Goal = null, long GoalRevision = 0, TaskCompletionSource? GoalReplaced = null);

    private CorrectiveMessageFactory RequireCorrectiveMessages()
    {
        return _correctiveMessages;
    }

    private IPromptLoader RequirePrompts()
    {
        return _prompts;
    }

    private RunId AdmitRun(
        SubmitRequestCommand command,
        WorkspaceId workspaceId,
        CancellationToken cancellationToken)
    {
        if (!TryRegisterRun(
            command,
            workspaceId,
            cancellationToken,
            out var runId,
            out var registration))
        {
            throw new InvalidOperationException("The run identifier already exists.");
        }

        _ = ExecuteRunAsync(command, runId, registration);
        return runId;
    }

    private bool TryRegisterRun(
        SubmitRequestCommand command,
        WorkspaceId workspaceId,
        CancellationToken cancellationToken,
        out RunId runId,
        [NotNullWhen(true)] out RunRegistration? registration)
    {
        runId = RunId.New();
        var criteria = command.AcceptanceCriteria?.Select(criterion =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(criterion.Description);
            return criterion with
            {
                Description = _sanitizer.Sanitize(criterion.Description),
            };
        }).ToArray() ?? [];
        var task = new TaskSpecification(
            string.IsNullOrWhiteSpace(command.Request) && command.Images.Count > 0
                ? RequirePrompts().Get(PromptFileNames.ContextImageOnlyUserMessage)
                : _sanitizer.Sanitize(command.Request),
            criteria);
        registration = CreateRunRegistration(command.SessionId, runId, workspaceId, task, RunPhase.Intake, cancellationToken);
        registration.IntelligenceOperation = command.IntelligenceOperation;
        registration.IntelligenceHistoryDepth = command.IntelligenceHistoryDepth;
        if (!_runs.TryAdd(runId, registration))
        {
            registration.TurnLease?.Dispose();
            registration.CancellationLifetime.Dispose();
            registration = null;
            return false;
        }

        _steering.RegisterRun(command.SessionId, runId);
        return true;
    }

    private RunRegistration CreateRunRegistration(
        SessionId sessionId,
        RunId runId,
        WorkspaceId workspaceId,
        TaskSpecification task,
        RunPhase phase,
        CancellationToken cancellationToken)
    {
        var budget = _budgetFactory()
            ?? throw new InvalidOperationException("The execution budget factory returned no budget.");
        return new RunRegistration(
            sessionId,
            workspaceId,
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken),
            task,
            new RunStateMachine(sessionId, runId, _events, phase),
            budget)
        {
            TurnLease = _yoloMode?.EnterTurn(),
        };
    }

    private async Task ExecuteRunAsync(
        SubmitRequestCommand command,
        RunId runId,
        RunRegistration registration)
    {
        var stopwatch = registration.RunStopwatch;
        stopwatch.Start();
        Exception? failure = null;
        var cancelled = false;
        var succeeded = false;
        try
        {
            using var imageLease = _imageArtifacts is null ? null
                : await _imageArtifacts.PinSessionImagesAsync(command.SessionId, registration.Cancellation.Token);
            var userMessage = await ArchiveVisibleMessageAsync(
                command.SessionId,
                runId,
                ConversationRole.User,
                registration.Task.Intent,
                registration.Cancellation.Token,
                command.Images);
            registration.CurrentMessageId = userMessage?.Id;
            registration.SourceMessage = userMessage;
            if (userMessage is not null && _userUrlIntake is not null)
            {
                var userUrlReferences = await _userUrlIntake(
                    command.SessionId,
                    runId,
                    userMessage.Id,
                    command.Request,
                    registration.Cancellation.Token);
                registration.CurrentTurnHostContext =
                [
                    .. userUrlReferences.Select(reference =>
                        _prompts.Render(
                            PromptFileNames.ContextCurrentTurnHostAuthorizedUserUrl,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["Ordinal"] = reference.Ordinal.ToString(
                                    System.Globalization.CultureInfo.CurrentCulture),
                                ["UserUrlId"] = reference.Id,
                            })),
                ];
            }

            if (_conversationStore is not null)
            {
                registration.ConversationMode = await _conversationStore.GetModeAsync(
                    command.SessionId, registration.Cancellation.Token);
            }

            // Publish admitted intent and criteria before entering the conversation loop.
            await _events.PublishAsync(
                new TaskIntentRecorded(
                    command.SessionId,
                    DateTimeOffset.UtcNow,
                    registration.Task.Intent),
                registration.Cancellation.Token);
            await _events.PublishAsync(
                new AcceptanceCriteriaRecorded(
                    command.SessionId,
                    DateTimeOffset.UtcNow,
                    registration.Task.AcceptanceCriteria),
                registration.Cancellation.Token);
            await registration.Machine.TransitionAsync(
                RunPhase.EvidenceCollection,
                "request accepted",
                registration.Cancellation.Token);

            await RunConversationAsync(
                runId,
                registration,
                registration.Machine.Phase,
                registration.Cancellation.Token);
            stopwatch.Stop();

            // Admission limits stop further work; final accounting must not discard completed results.
            _ = AccrueUnchargedWallClock(registration, stopwatch.Elapsed);

            var completionToken = registration.GoalResultCommitted ? CancellationToken.None : registration.Cancellation.Token;
            completionToken.ThrowIfCancellationRequested();

            if (registration.IntelligenceRun is { } intelligenceRun)
            {
                if (registration.IntelligenceOperation is RepositoryIntelligenceOperation.Onboard or RepositoryIntelligenceOperation.Refresh)
                {
                    var completionContext = await CreateToolInvocationContextAsync(registration, registration.Cancellation.Token)
                        ?? throw new InvalidOperationException("Repository intelligence execution is unavailable.");
                    ValidateIntelligenceCollectionTools(registration.IntelligenceOperation, ConversationToolAvailability.CreateSnapshot(
                        _toolPipeline, _toolRegistry, registration.SessionId, runId, completionContext, toolsWithheld: false));
                }

                await intelligenceRun.CompleteAsync(registration.Cancellation.Token);
            }

            // Once the terminal state commits, publish its outcome and release waiters even
            // if cancellation arrives while subscribers are processing that final publication.
            var editSucceeded = await RecordConversationOutcomeAsync(command.SessionId, runId, ExecutionCheckpointPhase.Completed, completionToken);
            await registration.Machine.TransitionAsync(
                editSucceeded ? RunPhase.Completion : RunPhase.Failed,
                "scripted activity completed",
                CancellationToken.None);
            await _events.PublishAsync(
                new RunCompleted(command.SessionId, DateTimeOffset.UtcNow, runId, editSucceeded),
                CancellationToken.None);
            succeeded = editSucceeded;
        }
        catch (OperationCanceledException)
        {
            if (registration.Completion.Task.IsCompleted)
            {
                return;
            }

            await RecordConversationOutcomeAsync(command.SessionId, runId, ExecutionCheckpointPhase.Cancelled);
            await registration.Machine.TransitionAsync(
                RunPhase.Cancelled,
                "cancellation requested",
                CancellationToken.None);
            await _events.PublishAsync(
                new RunCompleted(command.SessionId, DateTimeOffset.UtcNow, runId, false),
                CancellationToken.None);
            cancelled = true;
        }
        catch (Exception exception)
        {
            var sanitizedMessage = _sanitizer.Sanitize(exception.Message);
            _logger.LogError(
                "Run {RunId} failed for session {SessionId}: {Classification}: {Message}",
                runId.Value,
                command.SessionId.Value,
                ModelFailureClassifier.Classify(exception),
                sanitizedMessage);
            var classification = ModelFailureClassifier.Classify(exception);
            await RecordConversationOutcomeAsync(command.SessionId, runId, ExecutionCheckpointPhase.Failed);
            await registration.Machine.TransitionAsync(
                RunPhase.Failed,
                "run failed",
                CancellationToken.None);
            var diagnosticCode = registration.EvaluatingGoal
                && _sessions.TryGetValue(command.SessionId, out var live)
                && live.GoalReplaced is not null && live.GoalReplaced == registration.RoundGoal?.GoalReplaced
                ? "GoalAssessmentFailed"
                : classification.ToString();
            await _events.PublishAsync(
                new DiagnosticObserved(
                    command.SessionId,
                    DateTimeOffset.UtcNow,
                    diagnosticCode,
                    sanitizedMessage),
                CancellationToken.None);
            await _events.PublishAsync(
                new RunCompleted(command.SessionId, DateTimeOffset.UtcNow, runId, false),
                CancellationToken.None);
            failure = exception;
        }
        finally
        {
            try
            {
                _sourceEdits?.CompleteRun(runId, cancelled || registration.Cancellation.IsCancellationRequested, command.SessionId);
                _steering.CompleteRun(command.SessionId, runId);
                if (_userQuestions is not null)
                {
                    try
                    {
                        await _userQuestions.EndRunAsync(command.SessionId, runId, CancellationToken.None);
                    }
                    catch (Exception exception)
                    {
                        failure ??= exception;
                        _logger.LogError(exception, "Question cleanup failed for {RunId}", runId.Value);
                    }
                }

                try
                {
                    if (registration.IntelligenceRun is { } intelligenceRun)
                    {
                        await intelligenceRun.DisposeAsync();
                    }
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                    _logger.LogError(exception, "Intelligence run cleanup failed for {RunId}", runId.Value);
                    await _events.PublishAsync(new DiagnosticObserved(command.SessionId, DateTimeOffset.UtcNow, "intelligence.cleanup.failed", "Repository intelligence cleanup failed; the run did not complete cleanly."), CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                failure ??= exception;
                _logger.LogError(exception, "Run finalization failed for {RunId}", runId.Value);
            }
            finally
            {
                try
                {
                    // Receipt capture and producer cleanup precede residency release and completion waiters.
                    if (_evidenceStore is not null)
                    {
                        await _evidenceStore.ReleaseRunAsync(command.SessionId, runId, CancellationToken.None);
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Evidence residency cleanup failed for run {RunId}", runId.Value);
                }
                finally
                {
                    // Release only after all cleanup attempts, even if cleanup reporting fails.
                    registration.TurnLease?.Dispose();
                }

                if (failure is not null)
                {
                    registration.Completion.TrySetException(failure);
                }
                else if (cancelled)
                {
                    registration.Completion.TrySetCanceled(registration.Cancellation.Token);
                }
                else
                {
                    registration.Completion.TrySetResult(succeeded);
                }
            }
        }
    }

    private async Task<bool> RecordConversationOutcomeAsync(SessionId sessionId, RunId runId, ExecutionCheckpointPhase status, CancellationToken cancellationToken = default)
    {
        using var promptScope = _prompts.BeginModelScope(_sessionPreferences?.Capture().ProfileId ?? _defaultModelProfileId);
        ExecutionOutcomeProjection? outcome = null;
        var editEvidenceUnavailable = false;
        try
        {
            outcome = _sourceEdits is null ? null : await _sourceEdits.RecordRunOutcomeAsync(sessionId, runId, status, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            editEvidenceUnavailable = true;
            _logger.LogWarning(exception, "Cumulative direct-edit evidence is unavailable for run {RunId}", runId.Value);
            await _events.PublishAsync(new DiagnosticObserved(sessionId, DateTimeOffset.UtcNow, "SourceEditOutcomeUnavailable", "Cumulative edit evidence is unavailable; individual durable edit receipts remain authoritative."), CancellationToken.None);
        }

        var checks = _runs.TryGetValue(runId, out var registration) ? registration.ReceiptChecks : new ConversationReceiptChecks();
        if ((outcome is not null || checks.HasObservations || editEvidenceUnavailable) && _conversationStore is not null)
        {
            try
            {
                var messageId = new ConversationMessageId(new Guid(SHA256.HashData(
                    Encoding.UTF8.GetBytes($"receipt-v1:{sessionId.Value}:{runId.Value}"))[..16]));
                var provenance = new ConversationReceiptProvenance(1, sessionId, runId, messageId);
                if (_receiptEvidenceStore is not null)
                {
                    try
                    {
                        var captures = checks.EvidenceSnapshot().ToList();
                        if (outcome?.FinalDiff is { Length: <= 1024 * 1024 } diff && captures.Count < 8
                            && registration?.ReceiptRepositoryIdentity is { } repository && _receiptEvidenceStore is IArtifactStore artifacts)
                        {
                            var text = await artifacts.ReadAsync(diff.ContentHash, cancellationToken);
                            if (text is not null)
                            {
                                captures.Add(new ReceiptEvidenceCapture(new EvidenceId(messageId.Value), null, repository, "Applied diff", text, false));
                            }
                        }

                        provenance = provenance with { Evidence = await _receiptEvidenceStore.CaptureAsync(provenance, captures, cancellationToken) };
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        _logger.LogWarning(exception, "Historical evidence capture is unavailable for run {RunId}", runId.Value);
                    }
                }

                // Render the cumulative receipt after optional evidence capture, preserving unavailable-evidence status.
                var rendered = ConversationReceiptRenderer.RenderReceipt(
                    provenance, status == ExecutionCheckpointPhase.Completed && (editEvidenceUnavailable || outcome is { Status: not ExecutionCheckpointPhase.Completed }) ? ExecutionCheckpointPhase.Failed : status, outcome, checks, _prompts, _sanitizer, _sourceEdits?.GetReceiptBaseline(registration?.ReceiptWorkspaceId), editEvidenceUnavailable);
                await ArchiveVisibleMessageAsync(sessionId, runId, ConversationRole.Assistant, rendered.Content, CancellationToken.None, receipt: rendered.Provenance);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "The conversation receipt for run {RunId} could not be archived", runId.Value);
            }
        }

        return !editEvidenceUnavailable && (outcome is null || outcome.Status == ExecutionCheckpointPhase.Completed);
    }

    private static BudgetStatus AccrueUnchargedWallClock(
        RunRegistration registration,
        TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var chargedModelWallClock = registration.ModelRequestWallClockAccrued
            - registration.ModelRequestWallClockSettled;
        if (chargedModelWallClock < TimeSpan.Zero)
        {
            chargedModelWallClock = TimeSpan.Zero;
        }

        var unsettledWallClock = elapsed - registration.RunWallClockSettled;
        var unchargedWallClock = unsettledWallClock > chargedModelWallClock
            ? unsettledWallClock - chargedModelWallClock
            : TimeSpan.Zero;
        registration.RunWallClockSettled = elapsed;
        registration.ModelRequestWallClockSettled = registration.ModelRequestWallClockAccrued;
        return registration.Budget.Accrue(new BudgetDimensions(
            0,
            0,
            unchargedWallClock));
    }

    private static void CheckRunWallClockBudget(RunRegistration registration)
    {
        var status = AccrueUnchargedWallClock(registration, registration.RunStopwatch.Elapsed);
        if (status.IsExhausted)
        {
            throw new BudgetExceededException(status.Reason ?? "Execution budget exhausted before further work.");
        }
    }

    private static string RenderLegacyContinuation(
        string modelInput,
        IReadOnlyList<ModelMessage> continuationMessages)
    {
        if (continuationMessages.Count == 0)
        {
            return modelInput;
        }

        return modelInput + "\n\n" + string.Join(
            "\n",
            continuationMessages.Select(message =>
                $"<continuation role=\"{message.Role}\" tool=\"{message.ToolName}\" call=\"{message.ToolCallId}\">"
                + $"{System.Security.SecurityElement.Escape(message.GetModelVisibleContent())}"
                + "</continuation>"));
    }

    private static bool BoundContinuationMessages(
        List<ModelMessage> continuationMessages,
        ContextAssemblyResult context,
        IReadOnlyList<ModelToolDefinition> tools,
        ModelRequestLayout layout,
        int? firstNeverDeliveredMessageIndex)
    {
        if (continuationMessages.Count == 0)
        {
            return false;
        }

        var tokenBudget = context.Inspection.TokenBudget;
        var reductionApplied = false;
        ModelWireEstimate Estimate() => ModelWireEstimator.Estimate(
            [.. context.Messages ?? [], .. continuationMessages],
            tools,
            ToolTransportMode.Native,
            layout.StablePrefixMessageCount,
            context.ModelResolution?.EffectiveRequestOutputTokenReserve ?? 0,
            context.ProviderInstructions);
        var estimate = Estimate();
        foreach (var index in continuationMessages
            .Select((message, index) => (message, index))
            .Where(item => item.message.Role == ModelMessageRole.Tool)
            .Where(item => firstNeverDeliveredMessageIndex is null
                || item.index < firstNeverDeliveredMessageIndex.Value)
            .OrderByDescending(item => item.message.GetModelVisibleContentLength())
            .Select(item => item.index))
        {
            if (estimate.WireInputTokens <= tokenBudget)
            {
                return reductionApplied;
            }

            var original = continuationMessages[index];
            var content = original.GetModelVisibleContent();
            var low = 0;
            var high = Math.Max(0, content.Length - 1);
            var smallest = CreateReducedToolResultMessage(original, content, 0);
            continuationMessages[index] = smallest;
            reductionApplied = true;
            estimate = Estimate();
            if (estimate.WireInputTokens > tokenBudget)
            {
                continue;
            }

            // Recover the largest fitting preview after establishing that the minimal result fits.
            var best = smallest;
            while (low <= high)
            {
                var middle = low + ((high - low) / 2);
                var candidate = CreateReducedToolResultMessage(original, content, middle);
                continuationMessages[index] = candidate;
                estimate = Estimate();
                if (estimate.WireInputTokens <= tokenBudget)
                {
                    best = candidate;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            continuationMessages[index] = best;
            return true;
        }

        if (estimate.WireInputTokens > tokenBudget)
        {
            throw new BudgetExceededException(
                $"Tool continuation requires {estimate.WireInputTokens} input tokens but the selected model budget is {tokenBudget}.");
        }

        return reductionApplied;
    }

    private static ModelMessage CreateReducedToolResultMessage(
        ModelMessage original,
        string content,
        int previewCharacters)
    {
        var reduced = previewCharacters == 0
            ? "{\"isTruncated\":true}"
            : JsonSerializer.Serialize(new
            {
                isTruncated = true,
                preview = content[..previewCharacters],
            });
        return original with { Content = [CreateJsonContentPart(reduced), .. original.Content.Where(part => part.Kind == ModelContentPartKind.Image)] };
    }

    private static ModelContentPart CreateJsonContentPart(string content, bool isModelVisible = true)
    {
        return new ModelContentPart
        {
            Kind = ModelContentPartKind.Json,
            Content = content,
            IsModelVisible = isModelVisible,
        };
    }

    private static ModelContentPart CreateTextContentPart(string content)
    {
        return new ModelContentPart
        {
            Kind = ModelContentPartKind.Text,
            Content = content,
        };
    }

    private static ModelMessage CreateToolCallMessage(
        string toolCallId,
        string toolName,
        string argumentsJson)
    {
        return new ModelMessage
        {
            Role = ModelMessageRole.Assistant,
            SectionId = "tool-call",
            ToolCallId = toolCallId,
            ToolName = toolName,
            Content = [CreateJsonContentPart(argumentsJson)],
        };
    }

    private static ModelMessage CreateToolResultMessage(
        string toolCallId,
        string toolName,
        string content,
        bool isJson,
        string? structuredContent,
        int? modelRound = null,
        bool? isError = null,
        IReadOnlyList<ImageArtifact>? images = null)
    {
        List<ModelContentPart> contentParts = [isJson ? CreateJsonContentPart(content) : CreateTextContentPart(content)];
        if (!isJson && !string.IsNullOrWhiteSpace(structuredContent))
        {
            contentParts.Add(CreateJsonContentPart(structuredContent, isModelVisible: false));
        }

        return new ModelMessage
        {
            Role = ModelMessageRole.Tool,
            SectionId = "tool-result",
            ToolCallId = toolCallId,
            ToolName = toolName,
            Content = ModelImages.Append(contentParts, images),
            ModelRound = modelRound,
            IsError = isError,
        };
    }

    private static ReasoningLevel ResolveRequestReasoning(
        SessionModelPreferenceSnapshot? preference,
        ModelResolution? resolution)
    {
        var fallback = resolution?.SupportsReasoningOff == false
            ? resolution.DefaultReasoningLevel
            : (ReasoningLevel?)null;
        return preference?.ResolveFor(resolution?.ProfileId, fallback) ?? fallback ?? ReasoningLevel.None;
    }

    private async Task<ConversationMessage?> ArchiveVisibleMessageAsync(
        SessionId sessionId,
        RunId runId,
        ConversationRole role,
        string content,
        CancellationToken cancellationToken,
        IReadOnlyList<ImageArtifact>? images = null,
        ConversationReceiptProvenance? receipt = null)
    {
        if (_conversationStore is null)
        {
            return null;
        }

        var sanitized = _sanitizer.Sanitize(content);
        var hash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(sanitized)));
        return await _conversationStore.ArchiveMessageAsync(
            new ConversationMessage
            {
                Id = receipt?.OriginMessageId ?? ConversationMessageId.New(),
                Receipt = receipt,
                SessionId = sessionId,
                RunId = runId,
                Sequence = 0,
                Role = role,
                Content = sanitized,
                Images = images ?? [],
                ContentHash = hash,
                EstimatedTokens = Math.Max(1, (sanitized.Length + 3) / 4),

                // Repository-session conversation can retain source, paths, or derived findings
                // after secret redaction, so classify it before context assembly/model selection.
                Sensitivity = ConversationSensitivity.Sensitive,
                OccurredAt = DateTimeOffset.UtcNow,
            },
            cancellationToken);
    }

    private static void AddRetainedOutputCharacters(
        int additionalCharacters,
        int maximumCharacters,
        ref int retainedCharacters)
    {
        if (maximumCharacters > 0 && additionalCharacters > maximumCharacters - retainedCharacters)
        {
            throw new MalformedModelOutputException(
                "The model exceeded the host's maximum retained output size.");
        }

        retainedCharacters = checked(retainedCharacters + additionalCharacters);
    }

    private readonly record struct SemanticAdmissionKey(
        WorkspaceId WorkspaceId,
        SessionId SessionId)
    {
        public static SemanticAdmissionKey Create(SessionId sessionId, WorkspaceId workspaceId)
        {
            return workspaceId == default
                ? new SemanticAdmissionKey(default, sessionId)
                : new SemanticAdmissionKey(workspaceId, default);
        }
    }

    private sealed class RunRegistration
    {
        public RunRegistration(
            SessionId sessionId,
            WorkspaceId workspaceId,
            CancellationTokenSource cancellation,
            TaskSpecification task,
            RunStateMachine machine,
            IBudget budget)
        {
            SessionId = sessionId;
            WorkspaceId = workspaceId;
            CancellationLifetime = new RunCancellationLifetime(cancellation);
            Task = task;
            Machine = machine;
            Budget = new RunRequestBudget(budget);
        }

        public IDisposable? TurnLease { get; init; }

        public LiveSession? RoundGoal { get; set; }

        public bool EvaluatingGoal { get; set; }

        public bool GoalResultCommitted { get; set; }

        public int GoalContinuations { get; set; }

        public bool ContinueUnfinishedGoal { get; set; }

        public WorkspaceId? ReceiptWorkspaceId { get; set; }

        public string? ReceiptRepositoryIdentity { get; set; }

        public ConversationReceiptChecks ReceiptChecks { get; } = new();

        public RunRequestBudget Budget { get; }

        public CancellationTokenSource Cancellation => CancellationLifetime.Source;

        public RunCancellationLifetime CancellationLifetime { get; }

        public ConversationMessageId? CurrentMessageId { get; set; }

        public IReadOnlyList<string> CurrentTurnHostContext { get; set; } = [];

        public ConversationContextMode ConversationMode { get; set; } = ConversationContextMode.ConversationAware;

        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RunStateMachine Machine { get; }

        public TimeSpan ModelRequestWallClockAccrued { get; set; }

        public TimeSpan ModelRequestWallClockSettled { get; set; }

        public TimeSpan RunWallClockSettled { get; set; }

        public Stopwatch RunStopwatch { get; } = new();

        public string? RepositoryIdentity { get; set; }

        public RepositoryMemoryOptions? MemoryOptions { get; set; }

        public bool IntelligenceEnabled { get; set; }

        public RepositoryIntelligenceOperation IntelligenceOperation { get; set; }

        public int? IntelligenceHistoryDepth { get; set; }

        public IRepositoryIntelligenceRun? IntelligenceRun { get; set; }

        public string? MemoryCurrentInstruction { get; set; }

        public long? MemorySetRevision { get; set; }

        public MemoryIntentState MemoryIntent { get; } = new();

        public SortedSet<string> MemoryConcepts { get; } = new(StringComparer.Ordinal);

        public string? MemoryRepositoryIdentity { get; set; }

        public int ConceptResolutionRetries { get; set; }

        public bool ConceptOverflowReported { get; set; }

        public bool MemoriesEnabled { get; set; }

        public bool UsesConceptDiscovery => MemoriesEnabled
            && (MemoryOptions?.ConceptRecallEnabled == true
                || (IntelligenceEnabled && MemoryOptions?.Intelligence.AutomaticRecallEnabled == true && MemoryOptions.Intelligence.Recall.ConceptRecallEnabled));

        public bool UsesMemoryConcepts => UsesConceptDiscovery
            || (MemoriesEnabled && MemoryOptions?.SituationalConceptFilterMode is SituationalConceptFilterMode.Shadow or SituationalConceptFilterMode.Enforce);

        public SessionId SessionId { get; }

        public ConversationMessage? SourceMessage { get; set; }

        public TaskSpecification Task { get; set; }

        public WorkspaceId WorkspaceId { get; }
    }
}

/// <summary>Indicates that a run cannot continue within its configured budget.</summary>
public sealed class BudgetExceededException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="BudgetExceededException"/> class.</summary>
    public BudgetExceededException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="BudgetExceededException"/> class.</summary>
    public BudgetExceededException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="BudgetExceededException"/> class.</summary>
    public BudgetExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
