namespace Threadsmith.Interaction.Coordination;

using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Agents;
using Threadsmith.Interaction.Commands;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Markdown;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Runs;
using Threadsmith.Interaction.Sessions;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <summary>Represents a pending review transferred from event rendering to the input loop.</summary>
/// <param name="MutationSetId">Mutation set when the review concerns a mutation.</param>
/// <param name="ApprovalId">Approval identity when the review concerns a mutation.</param>
/// <param name="RequiredApproval">Host-classified approval mode for the staged mutation.</param>
internal sealed record InteractiveDecision(
    MutationSetId? MutationSetId = null,
    ApprovalId? ApprovalId = null,
    MutationApprovalLevel RequiredApproval = MutationApprovalLevel.EntireSet);

/// <summary>Result of consuming one interactive host decision.</summary>
internal enum InteractiveDecisionResult
{
    /// <summary>The run remains foregrounded and waits for more events.</summary>
    ContinueWaiting,

    /// <summary>The run is waiting for a staged mutation review.</summary>
    AwaitingMutationReview,
}

/// <summary>
/// Runs Threadsmith as an inline conversational terminal whose transcript remains in
/// native terminal scrollback.
/// </summary>
public sealed partial class InteractionCoordinator
{
    private const string RetiredConversationCompactionGuidance =
        "Automatic conversation fact promotion has been retired. Model-generated active-turn compaction still runs when needed; "
        + "use /memory remember <text> for explicit repository recall.\n";

    private readonly AgentDisplayStream? _agentDisplay;
    private readonly AgentNameCatalog _agentNames;
    private readonly IDomainEventStream _events;
    private readonly bool _activeModelSelectionAvailable;
    private readonly bool _sessionLifecycleAvailable;
    private readonly SessionId? _startupSessionId;
    private readonly IClaudeSkillCompatibilityCatalog? _claudeSkills;
    private readonly ConfiguredModelCatalog? _modelCatalog;
    private readonly ModelProfileId? _startupProfileId;
    private readonly InteractionPresenter _presenter;
    private readonly SessionModelPreferences? _sessionPreferences;
    private readonly IReadOnlyList<string> _displayWarnings;
    private readonly InteractionDisplayOptions _displayOptions;
    private readonly TimeProvider _timeProvider;
    private readonly SessionUsageProjection? _sessionUsage;
    private readonly bool _showSessionStatus;
    private readonly InteractionSessionSurface _surface;
    private readonly IExtensionManager? _extensionManager;
    private readonly IMutationApprovalPolicy? _mutationApprovalPolicy;
    private readonly IToolStateManager? _toolStateManager;
    private readonly CodeExploreOutputOptions _codeExploreOutputOptions;
    private readonly int _standingPreferenceWarningThreshold;
    private readonly Func<string, int>? _standingPreferenceWarningThresholdProvider;
    private readonly IGitQueryService? _gitQueries;
    private readonly WebFetchAuthorizationAuthority? _webFetchAuthorization;
    private readonly DirectFetchApprovalPromptRouter? _directFetchApprovalPrompt;
    private readonly CommandPolicyCoordinator? _commandPolicies;
    private readonly SemaphoreSlim _modalGate = new(1, 1);
    private readonly IFrontendCommandContribution? _frontendCommands;
    private readonly SemanticStartupProgress? _semanticStartupProgress;

    /// <summary>Initializes a new instance of the <see cref="InteractionCoordinator" /> class.</summary>
    /// <param name="presenter">Command and projection adapter.</param>
    /// <param name="events">Live domain-event source.</param>
    /// <param name="surface">Frontend-neutral interaction surface.</param>
    /// <param name="modelCatalog">Configured model catalog, or <see langword="null" />.</param>
    /// <param name="activeProfileId">Active model profile identity, or <see langword="null" />.</param>
    /// <param name="sessionPreferences">Mutable session model preferences, or <see langword="null" />.</param>
    /// <param name="extensionManager">Extension manager, or <see langword="null" />.</param>
    /// <param name="sessionUsage">Provider-neutral session usage projection.</param>
    /// <param name="showSessionStatus">Whether status is presented before the ordinary composer.</param>
    /// <param name="toolStateManager">Repository-scoped tool availability state.</param>
    /// <param name="mutationApprovalPolicy">Session mutation approval policy.</param>
    /// <param name="activeModelSelectionAvailable">Whether active-model commands are composed.</param>
    /// <param name="claudeSkills">Claude-style compatibility catalog, or <see langword="null" />.</param>
    /// <param name="sessionLifecycleAvailable">Whether durable session commands are composed.</param>
    /// <param name="displayOptions">Immutable shared display behavior.</param>
    /// <param name="displayWarnings">Bounded frontend configuration warnings.</param>
    /// <param name="timeProvider">Clock used for monotonic activity timing.</param>
    /// <param name="gitQueries">Local Git query boundary.</param>
    /// <param name="webFetchAuthorization">Transient exact-URL authorization boundary.</param>
    /// <param name="directFetchApprovalPrompt">Serialized inline approval boundary.</param>
    /// <param name="frontendCommands">Fixed presentation-local command contribution.</param>
    /// <param name="codeExploreOutputOptions">Per-session code-explore output state.</param>
    /// <param name="standingPreferenceWarningThreshold">Fallback count above which saved preference advice is shown.</param>
    /// <param name="standingPreferenceWarningThresholdProvider">Live repository-specific preference warning threshold.</param>
    /// <param name="agentDisplay">Bounded transient child display stream.</param>
    /// <param name="agentNames">Validated immutable child name catalog.</param>
    /// <param name="semanticStartupProgress">Transient startup timings owned by semantic operations.</param>
    /// <param name="commandPolicies">Host-owned scoped command approval adapter.</param>
    /// <param name="startupSessionId">Exact durable session to resume instead of creating a new session.</param>
    public InteractionCoordinator(
        InteractionPresenter presenter,
        IDomainEventStream events,
        IInteractionSurface surface,
        ConfiguredModelCatalog? modelCatalog = null,
        ModelProfileId? activeProfileId = null,
        SessionModelPreferences? sessionPreferences = null,
        IExtensionManager? extensionManager = null,
        SessionUsageProjection? sessionUsage = null,
        bool showSessionStatus = true,
        IToolStateManager? toolStateManager = null,
        IMutationApprovalPolicy? mutationApprovalPolicy = null,
        bool activeModelSelectionAvailable = false,
        IClaudeSkillCompatibilityCatalog? claudeSkills = null,
        bool sessionLifecycleAvailable = false,
        InteractionDisplayOptions? displayOptions = null,
        IReadOnlyList<string>? displayWarnings = null,
        TimeProvider? timeProvider = null,
        IGitQueryService? gitQueries = null,
        WebFetchAuthorizationAuthority? webFetchAuthorization = null,
        DirectFetchApprovalPromptRouter? directFetchApprovalPrompt = null,
        IFrontendCommandContribution? frontendCommands = null,
        CodeExploreOutputOptions? codeExploreOutputOptions = null,
        int standingPreferenceWarningThreshold = 3,
        Func<string, int>? standingPreferenceWarningThresholdProvider = null,
        AgentDisplayStream? agentDisplay = null,
        AgentNameCatalog? agentNames = null,
        SemanticStartupProgress? semanticStartupProgress = null,
        CommandPolicyCoordinator? commandPolicies = null,
        SessionId? startupSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(presenter);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(surface);
        _agentDisplay = agentDisplay;
        _agentNames = agentNames ?? new AgentNameCatalog();
        _presenter = presenter;
        _events = events;
        _surface = new InteractionSessionSurface(surface);
        _modelCatalog = modelCatalog;
        _startupProfileId = activeProfileId;
        _sessionPreferences = sessionPreferences;
        _extensionManager = extensionManager;
        _sessionUsage = sessionUsage;
        _showSessionStatus = showSessionStatus;
        _toolStateManager = toolStateManager;
        _codeExploreOutputOptions = codeExploreOutputOptions ?? new CodeExploreOutputOptions();
        _mutationApprovalPolicy = mutationApprovalPolicy;
        _activeModelSelectionAvailable = activeModelSelectionAvailable;
        _claudeSkills = claudeSkills;
        _sessionLifecycleAvailable = sessionLifecycleAvailable;
        _startupSessionId = startupSessionId;
        _displayOptions = displayOptions ?? new InteractionDisplayOptions();
        _displayWarnings = displayWarnings ?? [];
        _timeProvider = timeProvider ?? TimeProvider.System;
        _gitQueries = gitQueries;
        _webFetchAuthorization = webFetchAuthorization;
        _directFetchApprovalPrompt = directFetchApprovalPrompt;
        _commandPolicies = commandPolicies;
        _frontendCommands = frontendCommands;
        _semanticStartupProgress = semanticStartupProgress;
        _standingPreferenceWarningThreshold = standingPreferenceWarningThreshold;
        _standingPreferenceWarningThresholdProvider = standingPreferenceWarningThresholdProvider;
    }

    /// <summary>Runs the interactive conversation until the user quits or cancellation is requested.</summary>
    /// <param name="repositoryPath">Repository opened before the first composer prompt.</param>
    /// <param name="requestedTrust">Optional trust supplied by the command line.</param>
    /// <param name="requestedSolutionPath">Optional solution supplied by the command line.</param>
    /// <param name="modelStatus">Effective default model shown in startup status.</param>
    /// <param name="repositoryConfigurationDirectoryExistedAtStartup">
    /// Whether the repository configuration directory existed before host runtime storage was initialized.
    /// </param>
    /// <param name="cancellationToken">Stops the interactive session.</param>
    public async Task RunAsync(
        string? repositoryPath = null,
        RepositoryTrustLevel? requestedTrust = null,
        string? requestedSolutionPath = null,
        string modelStatus = "Scripted demo (offline)",
        bool? repositoryConfigurationDirectoryExistedAtStartup = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelStatus);
        var starting = true;
        var controller = new InteractionController(
            _presenter,
            (label, operation, token) =>
                starting && _surface.Surface is IStartupProgressSurface startup
                    ? startup.ShowStartupAsync(StartupBanner.Text, label, operation, token)
                    : _surface.ShowStatusUntilAsync(label, operation(token), token));

        // Establish the conversation identity before attaching session-scoped projections.
        var startupResume = _startupSessionId is { } requestedSessionId
            ? await controller.ResumeSessionAsync(requestedSessionId, cancellationToken)
            : null;
        var resumeGoalPending = startupResume?.ActiveSession.IsWritable == true;
        var sessionId = startupResume?.ActiveSession.SessionId
            ?? (_sessionLifecycleAvailable
                ? (await controller.CreateNewSessionAsync(cancellationToken)).ActiveSession.SessionId
                : await controller.OpenAsync("Interactive", cancellationToken));
        var dispatcher = new InteractionEventDispatcher();
        var decisions = Channel.CreateUnbounded<InteractiveDecision>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        var steeringPauses = Channel.CreateUnbounded<RunSteeringPaused>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var agents = _surface.Surface is IAgentWorkspaceSurface
            ? new AgentWorkspaceProjection(_surface.Surface, _agentDisplay, _sessionUsage, _modelCatalog, _agentNames, _displayOptions.RenderMarkdown, _displayOptions.ShowOperationDurations, _displayOptions.Limits, lifetime.Token)
            : null;
        if (agents is not null)
        {
            await agents.AttachAsync(sessionId, lifetime.Token);
        }

        _agentDisplay?.IncludeReasoningText = _sessionPreferences?.IncludeReasoningText ?? false;
        using var commandApprovalLease = _commandPolicies?.Attach(PromptForCommandApprovalAsync, ReportCommandApprovalCompletionAsync);
        using var directFetchApprovalLease = _directFetchApprovalPrompt?.Attach(
            PromptForDirectFetchApprovalAsync,
            dispatcher.QueueAsync);
        var transcript = new ConversationTranscript(
            string.Empty,
            _displayOptions.ShowOperationDurations,
            () => _codeExploreOutputOptions.GetInspectCodeExploreOutput(sessionId),
            _displayOptions.Limits);
        var delegations = new DelegationActivityRegistry(_displayOptions.Limits);
        var runCompletionQueued = false;
        await using var subscription = _events.Subscribe(async (domainEvent, token) =>
        {
            await dispatcher.QueueAsync(domainEvent, token);
            if (domainEvent is RunCompleted && domainEvent.SessionId == sessionId)
            {
                runCompletionQueued = true;
            }
        });
        var semanticCompletion = new TaskCompletionSource<SemanticLoadCompleted>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var startupProgress = _surface.Surface is IStartupProgressSurface
            ? _semanticStartupProgress?.Observe(sessionId)
            : null;
        if (_surface.Surface is IStartupProgressSurface startupSurface && startupProgress is not null)
        {
            await startupSurface.SetStartupProgressAsync(() => startupProgress.Snapshot, lifetime.Token);
        }

        await using var semanticCompletionSubscription = _events.Subscribe((domainEvent, _) =>
        {
            if (domainEvent is SemanticLoadCompleted completion
                && completion.SessionId == sessionId)
            {
                semanticCompletion.TrySetResult(completion);
            }

            return Task.CompletedTask;
        });

        if (_surface.Surface is not IStartupProgressSurface)
        {
            await _surface.WriteAsync(
                StartupBanner.Text + Environment.NewLine + Environment.NewLine,
                PresentationTextRole.Brand,
                lifetime.Token);
        }

        foreach (var warning in _displayWarnings)
        {
            await _surface.WriteAsync(
                $"Warning: {warning}{Environment.NewLine}{Environment.NewLine}",
                PresentationTextRole.Warning,
                lifetime.Token);
        }

        // Resolve repository trust and solution selection before waiting for startup semantics.
        InteractionRepositoryOpenWorkflowResult? activeRepository = null;
        if (!string.IsNullOrWhiteSpace(repositoryPath))
        {
            activeRepository = await OpenRepositoryAsync(
                controller,
                repositoryPath,
                requestedTrust,
                requestedSolutionPath,
                repositoryConfigurationDirectoryExistedAtStartup,
                isStartup: true,
                lifetime.Token);

            var startupWasCancelled = activeRepository.Repository is null
                || (activeRepository.Repository.Trust.Level >= RepositoryTrustLevel.TrustedRead
                    && activeRepository.Repository.SolutionCandidates.Count > 1
                    && activeRepository.Solution is null);
            if (startupWasCancelled)
            {
                await _surface.WriteAsync(
                    "Startup cancelled.\n",
                    PresentationTextRole.Status,
                    lifetime.Token);
                dispatcher.Complete();
                decisions.Writer.TryComplete();
                steeringPauses.Writer.TryComplete();
                return;
            }
        }

        SemanticLoadCompleted? startupSemanticCompletion = null;
        if (activeRepository?.Solution is not null)
        {
            try
            {
                if (_surface.Surface is IStartupProgressSurface startup)
                {
                    await startup.ShowStartupAsync(StartupBanner.Text, "Semantic Loading ...", semanticCompletion.Task, lifetime.Token);
                }
                else
                {
                    await _surface.ShowStatusUntilAsync("Semantic confidence: Loading...", semanticCompletion.Task, lifetime.Token);
                }

                startupSemanticCompletion = await semanticCompletion.Task;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // Ctrl+C during the startup semantic-confidence spinner is a clean exit,
                // not an error. Tear down the dispatcher and decision channel (the drain
                // task has not been started yet) and return without surfacing a stack trace.
                await _surface.WriteAsync(
                    "Startup cancelled.\n",
                    PresentationTextRole.Status,
                    CancellationToken.None);
                dispatcher.Complete();
                decisions.Writer.TryComplete();
                steeringPauses.Writer.TryComplete();
                return;
            }
        }

        // Assemble initial status from the opened repository and completed semantic evidence.
        var snapshot = await controller.RenderAsync(lifetime.Token);
        var repositoryStatus = activeRepository?.Repository?.RepositoryPath
            ?? snapshot.RepositoryPath
            ?? "Not open";
        var trustStatus = activeRepository?.Repository?.Trust.Level.ToString()
            ?? snapshot.RepositoryTrust?.ToString()
            ?? "Not granted";
        var solutionStatus = activeRepository?.Solution?.SolutionPath
            ?? snapshot.SolutionPath
            ?? "Not selected";
        var hasSelectedSolution = activeRepository?.Solution is not null
            || snapshot.SolutionPath is not null;
        var semanticConfidence = snapshot.SemanticConfidence;
        if (startupSemanticCompletion is not null
            && Enum.TryParse<SemanticConfidenceLevel>(
                startupSemanticCompletion.Confidence,
                ignoreCase: false,
                out var completedConfidence))
        {
            semanticConfidence = completedConfidence;
        }

        var initialSemanticWasResolved = startupSemanticCompletion is not null
            || snapshot.IsSemanticLoadComplete
            || semanticConfidence != SemanticConfidenceLevel.None;
        var semanticStatus = initialSemanticWasResolved
            && semanticConfidence == SemanticConfidenceLevel.None
            ? "Unavailable"
            : !initialSemanticWasResolved && hasSelectedSolution
            ? "Loading..."
            : semanticConfidence.ToString();
        var startupStatus = new StringBuilder()
            .AppendLine()
            .AppendLine("Current status")
            .AppendLine($"  Model: {modelStatus}")
            .AppendLine($"  Repository: {repositoryStatus}")
            .AppendLine($"  Trust: {trustStatus}")
            .AppendLine($"  Solution: {solutionStatus}");
        if (!_surface.Surface.Capabilities.SupportsRetainedStatus)
        {
            startupStatus.AppendLine(_showSessionStatus
                ? "  Session status: Composer-adjacent"
                : "  Session status: Disabled by tui:footer:enabled");
        }

        if (snapshot.TargetFrameworks is { Count: > 0 } targetFrameworks)
        {
            startupStatus.AppendLine($"  Target frameworks: {string.Join(", ", targetFrameworks)}");
        }

        startupStatus.AppendLine($"  Semantic confidence: {semanticStatus}")
            .AppendLine("  Mode: Interactive");
        if (activeRepository?.Repository is { } resolverRepository)
        {
            var resolverStatus = resolverRepository.SemanticWorkloadResolverEnabled switch
            {
                true => "Enabled",
                false => "Disabled",
                null => "SDK default (SDK unavailable)",
            };
            startupStatus.AppendLine($"  Semantic workload resolver: {resolverStatus}");
        }

        startupStatus.AppendLine();
        await _surface.WriteAsync(
            startupStatus.ToString(),
            PresentationTextRole.Status,
            lifetime.Token);
        if (activeRepository?.Repository is { } startupRepository)
        {
            await SetRepositoryPromptAsync(startupRepository.RepositoryPath, lifetime.Token);
        }

        if (startupResume is not null)
        {
            var history = await GetResumedConversationHistoryAsync(sessionId, lifetime.Token);
            await PresentResumedConversationAsync(history, startupResume, lifetime.Token);
        }

        starting = false;
        _semanticStartupProgress?.MarkReady();
        startupProgress?.Dispose();
        if (_surface.Surface is IStartupProgressSurface completedStartup)
        {
            await completedStartup.SetStartupProgressAsync(null, lifetime.Token);
        }

        // Retain live activity and answer state separately from the completed startup presentation.
        var startupCompletedAt = DateTimeOffset.UtcNow;
        TaskCompletionSource? activityCompletion = null;
        TaskCompletionSource<string?>? renderedRunCompletion = null;
        string? latestRunDiagnostic = null;
        Task? activityDisplayTask = null;
        Task? contextMapPresentation = null;
        InteractionActivity? currentActivity = null;
        SemanticActivityKey? currentSemanticActivityKey = null;
        var semanticActivitiesByKey = new Dictionary<SemanticActivityKey, (InteractionActivity Activity, Guid? EffectId)>();
        var semanticActivityOrder = new List<SemanticActivityKey>();
        var handedOffSemanticEffects = new HashSet<Guid>();
        var toolSurface = _surface.Surface as IInteractionToolActivitySurface;
        var operationActivities = new InteractionOperationActivities(_timeProvider, _displayOptions.ShowOperationDurations);
        long? turnStartedTimestamp = null;
        var streamThinking = _sessionPreferences?.IncludeReasoningText ?? false;
        var retainActivityDuringOutput = _surface.Surface.Capabilities.SupportsRetainedActivity;
        ContextInspectionProjection? latestContextInspection = null;
        var modelAnswerCollector = new ModelAnswerCollector(_displayOptions.RenderMarkdown, limits: _displayOptions.Limits.Markdown);
        var streamingThinkingActive = false;
        var streamingThinkingEndedWithLineBreak = true;

        var drainTask = dispatcher.DrainAsync(
            async (batch, token) =>
            {
                var output = new List<PresentationItem>();
                var pendingDecisions = new List<InteractiveDecision>();
                var readySteeringPauses = new List<RunSteeringPaused>();
                var runCompletedInBatch = false;
                string? completedRunDiagnostic = null;
                var toolActivitiesChanged = false;
                var nextActivity = currentActivity;
                var nextSemanticActivityKey = currentSemanticActivityKey;

                // Project the batch in event order, deferring surface writes and input handoffs.
                foreach (var domainEvent in batch)
                {
                    var refreshWorkspace = domainEvent switch
                    {
                        SemanticRefreshStarted started => (WorkspaceId?)started.WorkspaceId,
                        SemanticRefreshModeChanged modeChanged => modeChanged.WorkspaceId,
                        SemanticRefreshCompleted refreshCompleted => refreshCompleted.WorkspaceId,
                        SemanticRefreshFailed failed => failed.WorkspaceId,
                        _ => null,
                    };
                    if (refreshWorkspace is { } workspace
                        && (workspace == activeRepository?.Repository?.WorkspaceId
                            || domainEvent is SemanticRefreshCompleted or SemanticRefreshFailed))
                    {
                        // Refresh ownership is the workspace, not the conversation session. A /new
                        // must not hide a refresh that began while the previous session was active.
                        toolActivitiesChanged |= operationActivities.Observe(domainEvent);
                    }

                    if (domainEvent.SessionId != sessionId)
                    {
                        continue;
                    }

                    // Review authority is session-owned even when the preview is displayed in a child pane.
                    if (domainEvent is MutationSetProposed { RequiredApproval: not MutationApprovalLevel.PolicyAutoApproved } proposedMutation)
                    {
                        pendingDecisions.Add(new InteractiveDecision(
                            proposedMutation.MutationSetId,
                            proposedMutation.ApprovalId,
                            proposedMutation.RequiredApproval));
                    }

                    delegations.Observe(domainEvent);
                    if (agents is not null && await agents.ObserveAsync(domainEvent, token))
                    {
                        toolActivitiesChanged = true;
                        continue;
                    }

                    if (refreshWorkspace is null)
                    {
                        toolActivitiesChanged |= operationActivities.Observe(domainEvent);
                    }

                    var occurredDuringStartup = domainEvent.OccurredAt <= startupCompletedAt;
                    if (occurredDuringStartup
                        && (domainEvent is RepositoryOpened or SolutionLoaded
                            || (initialSemanticWasResolved
                                && (domainEvent is SemanticConfidenceChanged or SemanticLoadCompleted))))
                    {
                        continue;
                    }

                    if (domainEvent is TaskIntentRecorded)
                    {
                        turnStartedTimestamp = _timeProvider.GetTimestamp();
                        handedOffSemanticEffects.Clear();
                        latestRunDiagnostic = null;
                    }

                    if (domainEvent is DiagnosticObserved diagnostic && diagnostic.Code != "ModelProviderBusy")
                    {
                        latestRunDiagnostic = diagnostic.Message;
                    }

                    var directFetchApprovalRequested = domainEvent is DirectFetchApprovalPromptStarted;
                    var directFetchApprovalGranted = domainEvent is DirectFetchApprovalPromptCompleted
                    {
                        Outcome: DirectFetchApprovalOutcome.Approved
                            or DirectFetchApprovalOutcome.ApprovedForSession
                            or DirectFetchApprovalOutcome.ApprovedForUser,
                    };
                    var directFetchApprovalDenied = domainEvent is DirectFetchApprovalPromptCompleted
                    {
                        Outcome: not (DirectFetchApprovalOutcome.Approved
                            or DirectFetchApprovalOutcome.ApprovedForSession
                            or DirectFetchApprovalOutcome.ApprovedForUser),
                    };
                    if (domainEvent is DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: { } feedback })
                    {
                        handedOffSemanticEffects.Add(feedback.EffectId);
                    }

                    // Resolve foreground activity while retaining independently tracked semantic checks.
                    SemanticActivityKey? incomingSemanticActivityKey = null;
                    InteractionActivity? incomingActivity;
                    if (domainEvent is SemanticCheckStarted semanticStarted)
                    {
                        var semanticKey = new SemanticActivityKey(
                            semanticStarted.RunId,
                            semanticStarted.SemanticCheckId);
                        incomingActivity = new InteractionActivity(
                            FormatActiveSemanticCheckLabel(semanticStarted),
                            _timeProvider.GetTimestamp(),
                            _displayOptions.ShowOperationDurations,
                            _timeProvider);
                        if (!semanticActivitiesByKey.ContainsKey(semanticKey))
                        {
                            semanticActivityOrder.Add(semanticKey);
                        }

                        semanticActivitiesByKey[semanticKey] = (incomingActivity, semanticStarted.EffectId);

                        // Graph-refresh replacements retain their effect identity. Keep tracking
                        // them, but do not let background work take over model continuation.
                        if (semanticStarted.EffectId is { } effectId && handedOffSemanticEffects.Contains(effectId))
                        {
                            incomingActivity = null;
                        }
                        else
                        {
                            incomingSemanticActivityKey = semanticKey;
                        }
                    }
                    else if (domainEvent is DiagnosticObserved { Code: "AdvisorySemanticFeedback", PendingSemanticEffectId: { } waitingEffect }
                        && semanticActivityOrder.LastOrDefault(key => semanticActivitiesByKey[key].EffectId == waitingEffect) is var waitingKey
                        && semanticActivitiesByKey.TryGetValue(waitingKey, out var waitingActivity)
                        && waitingActivity.EffectId == waitingEffect)
                    {
                        handedOffSemanticEffects.Remove(waitingEffect);
                        incomingActivity = waitingActivity.Activity;
                        incomingSemanticActivityKey = waitingKey;
                    }
                    else
                    {
                        incomingActivity = domainEvent switch
                        {
                            // Consolidated feedback is delivered after the host wait, even when
                            // its deadline leaves checks pending. Resume without reasoning tokens.
                            DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: not null }
                                when turnStartedTimestamp is { } feedbackTurnStart =>
                                new InteractionActivity(
                                    "THINKING",
                                    feedbackTurnStart,
                                    _displayOptions.ShowOperationDurations,
                                    _timeProvider),
                            TaskIntentRecorded when turnStartedTimestamp is { } turnStart =>
                                new InteractionActivity(
                                    "THINKING",
                                    turnStart,
                                    _displayOptions.ShowOperationDurations,
                                    _timeProvider),
                            ModelReasoningObserved when (!streamThinking || retainActivityDuringOutput)
                                && turnStartedTimestamp is { } turnStart =>
                                new InteractionActivity(
                                    "THINKING",
                                    turnStart,
                                    _displayOptions.ShowOperationDurations,
                                    _timeProvider),
                            GoalAssessmentActivity { Started: true } assessment => new InteractionActivity(
                                "Checking continuation", _timeProvider.GetTimestamp(), false, _timeProvider)
                            { GoalAssessmentId = assessment.AttemptId },
                            ActiveTurnCompactionStarted started => new InteractionActivity(
                                FormatActiveTurnCompactionActivity(started),
                                _timeProvider.GetTimestamp(),
                                _displayOptions.ShowOperationDurations,
                                _timeProvider),
                            _ when toolSurface is null && operationActivities.ActivityFor(domainEvent) is { } operationActivity => operationActivity,
                            MutationProposalStarted => new InteractionActivity(
                                "MUTATION PREVIEW",
                                _timeProvider.GetTimestamp(),
                                _displayOptions.ShowOperationDurations,
                                _timeProvider),
                            _ when directFetchApprovalGranted => new InteractionActivity(
                                "TOOLS: web_request",
                                _timeProvider.GetTimestamp(),
                                _displayOptions.ShowOperationDurations,
                                _timeProvider),
                            _ => null,
                        };
                    }

                    // Convert transcript deltas into ordered answer, reasoning, and event output.
                    var toolProgress = domainEvent is ToolInvocationCompleted completedTool && agents is not null
                        ? await agents.GetToolProgressAsync(completedTool.ToolInvocationId, true, token) : null;
                    var previousLength = transcript.Length;
                    var transcriptDelta = transcript.Apply(domainEvent, toolProgress)
                        ? transcript.GetTextSince(previousLength)
                        : string.Empty;
                    if (domainEvent is RunSteeringPauseRequested)
                    {
                        output.Add(new PresentationTextItem(
                        [
                            new PresentationTextSegment(
                                "Steering request received; waiting for the current model/tool boundary.\n",
                                PresentationTextRole.Status),
                        ]));
                    }

                    var emittedModelOutput = false;
                    if (streamingThinkingActive && domainEvent is not ModelReasoningObserved)
                    {
                        if (!streamingThinkingEndedWithLineBreak)
                        {
                            output.Add(new PresentationTextItem(
                            [
                                new PresentationTextSegment(Environment.NewLine, PresentationTextRole.Reasoning),
                            ]));
                        }

                        streamingThinkingActive = false;
                        streamingThinkingEndedWithLineBreak = true;
                    }

                    if (domainEvent is ModelOutputObserved)
                    {
                        var modelOutput = modelAnswerCollector.Append(transcriptDelta);
                        if (modelOutput is not null)
                        {
                            output.Add(modelOutput);
                            emittedModelOutput = true;
                        }
                    }
                    else
                    {
                        var pendingAnswer = modelAnswerCollector.Flush(token);
                        if (pendingAnswer is not null)
                        {
                            output.Add(pendingAnswer);
                            emittedModelOutput = true;
                        }

                        if (domainEvent is RunSteeringSubmitted submitted)
                        {
                            output.Add(new PresentationTextItem(
                            [
                                new PresentationTextSegment(
                                    submitted.HasText
                                        ? "\n\nSteering submitted; resuming the run.\n"
                                        : "Steering dismissed; resuming the run.\n",
                                    PresentationTextRole.Status),
                            ]));
                        }

                        output.AddRange(transcript.ChecksBeforeEvent);
                        var eventSegments = new List<PresentationTextSegment>();
                        if (domainEvent is ModelReasoningObserved reasoning && streamThinking)
                        {
                            var text = TerminalControlEncoder.Encode(reasoning.Text);
                            if (!streamingThinkingActive)
                            {
                                eventSegments.Add(new PresentationTextSegment(
                                    Environment.NewLine,
                                    PresentationTextRole.Reasoning));
                                streamingThinkingActive = true;
                            }

                            streamingThinkingEndedWithLineBreak = text.EndsWith('\n');
                            eventSegments.Add(new PresentationTextSegment(text, PresentationTextRole.Reasoning));
                        }
                        else
                        {
                            InteractionEventSegments.Append(
                                eventSegments,
                                domainEvent,
                                transcriptDelta,
                                _displayOptions.ShowOperationDurations,
                                toolProgress);
                        }

                        if (eventSegments.Count > 0)
                        {
                            output.Add(new PresentationTextItem(eventSegments)
                            {
                                EditFeedback = transcript.EditFeedback,
                                Notification = InteractionEventSegments.CreateNotification(domainEvent),
                                Disclosure = InteractionEventSegments.CreateDisclosure(domainEvent, eventSegments, transcript.ToolMemorySummary),
                                SourceDetail = InteractionEventSegments.GetSourceDetail(domainEvent),
                                EndsWithToolDetailPlaceholder = transcript.EndsWithToolDetailPlaceholder,
                                WakeIdleInput = domainEvent is DiagnosticObserved { Code: "intelligence.refresh.pending" },
                            });
                        }
                    }

                    // Reconcile foreground activity after determining whether this event emitted output.
                    var activityEnded = PresentationActivityRules.EndsTransientActivity(
                            domainEvent,
                            emittedModelOutput)
                        || (domainEvent is ModelReasoningObserved && streamThinking && !retainActivityDuringOutput)
                        || directFetchApprovalRequested
                        || directFetchApprovalDenied
                        || domainEvent is ActiveTurnCompactionCompleted
                        || (domainEvent is GoalAssessmentActivity { Started: false } ended && nextActivity?.GoalAssessmentId == ended.AttemptId);
                    if (incomingActivity is not null)
                    {
                        nextActivity = incomingActivity;
                        nextSemanticActivityKey = incomingSemanticActivityKey;
                    }
                    else if (domainEvent is SemanticCheckCompleted semanticCompleted)
                    {
                        var semanticKey = new SemanticActivityKey(
                            semanticCompleted.RunId,
                            semanticCompleted.SemanticCheckId);
                        _ = semanticActivitiesByKey.Remove(semanticKey);
                        semanticActivityOrder.Remove(semanticKey);
                        if (nextSemanticActivityKey == semanticKey)
                        {
                            if (TryGetLatestSemanticActivity(
                                semanticActivitiesByKey,
                                semanticActivityOrder,
                                handedOffSemanticEffects,
                                out var latestSemanticKey,
                                out var latestSemanticActivity))
                            {
                                nextActivity = latestSemanticActivity;
                                nextSemanticActivityKey = latestSemanticKey;
                            }
                            else
                            {
                                nextActivity = null;
                                nextSemanticActivityKey = null;
                            }
                        }
                    }
                    else if (PresentationActivityRules.EndsTransientActivity(domainEvent, false) && toolSurface is null && operationActivities.Activities.Count > 0)
                    {
                        nextActivity = operationActivities.Activities[^1];
                        nextSemanticActivityKey = null;
                    }
                    else if ((domainEvent is ToolInvocationCompleted or ActiveTurnCompactionCompleted)
                        && turnStartedTimestamp is { } continuationStart)
                    {
                        nextActivity = new InteractionActivity(
                            "THINKING",
                            continuationStart,
                            _displayOptions.ShowOperationDurations,
                            _timeProvider);
                        nextSemanticActivityKey = null;
                    }
                    else if (activityEnded)
                    {
                        nextActivity = null;
                        nextSemanticActivityKey = null;
                    }

                    if (domainEvent is RunCompleted completed)
                    {
                        RemoveSemanticActivitiesForRun(
                            semanticActivitiesByKey,
                            semanticActivityOrder,
                            completed.RunId);
                        turnStartedTimestamp = null;
                        handedOffSemanticEffects.Clear();
                    }

                    switch (domainEvent)
                    {
                        case ContextAssembled assembled:
                            latestContextInspection = assembled.Inspection;
                            break;
                        case RunSteeringPaused paused:
                            readySteeringPauses.Add(paused);
                            break;
                        case RunCompleted:
                            runCompletedInBatch = true;
                            completedRunDiagnostic = latestRunDiagnostic;
                            break;
                    }
                }

                // Join the outgoing activity display before publishing the batch's output.
                try
                {
                    if (activityCompletion is not null
                        && ((output.Count > 0 && !retainActivityDuringOutput) || currentActivity != nextActivity))
                    {
                        activityCompletion.TrySetResult();
                        var completedActivityDisplayTask = activityDisplayTask;
                        activityCompletion = null;
                        activityDisplayTask = null;
                        currentActivity = null;
                        currentSemanticActivityKey = null;
                        if (completedActivityDisplayTask is not null)
                        {
                            await completedActivityDisplayTask;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    await WriteCancellationSafeOutputAsync(_surface, output);
                    throw;
                }

                if (toolActivitiesChanged && toolSurface is not null)
                {
                    if (agents is not null)
                    {
                        foreach (var id in operationActivities.ToolIds.ToArray())
                        {
                            operationActivities.SetToolProgress(id, await agents.GetToolProgressAsync(id, false, token));
                        }
                    }

                    await toolSurface.PresentToolActivitiesAsync(
                        operationActivities.Activities.Where(activity => activity.SemanticWorkspaceId is null
                            || activity.SemanticWorkspaceId == activeRepository?.Repository?.WorkspaceId).ToArray(),
                        token);
                }

                if (output.Count > 0)
                {
                    await WriteOutputWithCancellationFallbackAsync(_surface, output, token);
                }

                foreach (var paused in readySteeringPauses)
                {
                    steeringPauses.Writer.TryWrite(paused);
                }

                if (nextActivity is not null && activityCompletion is null)
                {
                    activityCompletion = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    currentActivity = nextActivity;
                    currentSemanticActivityKey = nextSemanticActivityKey;
                    activityDisplayTask = _surface.ShowActivityUntilAsync(
                        nextActivity,
                        activityCompletion.Task,
                        token);
                }

                if (runCompletedInBatch)
                {
                    renderedRunCompletion?.TrySetResult(completedRunDiagnostic);
                }

                foreach (var decision in pendingDecisions)
                {
                    decisions.Writer.TryWrite(decision);
                }
            },
            lifetime.Token);

        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await using var statusRefresh = _surface.Surface.Capabilities.SupportsRetainedStatus
                    ? new RetainedStatusRefresh(lifetime.Token)
                    : null;
                while (decisions.Reader.TryRead(out var pendingDecision))
                {
                    _ = await HandleDecisionAsync(controller, pendingDecision, lifetime.Token);
                }

                InteractionInput input;
                try
                {
                    if (_showSessionStatus || _surface.Surface is IAgentWorkspaceSurface)
                    {
                        var activePath = activeRepository?.Repository?.RepositoryPath
                            ?? snapshot.RepositoryPath
                            ?? Directory.GetCurrentDirectory();
                        var repositoryName = activeRepository?.Repository is null
                            && snapshot.RepositoryPath is null
                            ? "Not open"
                            : SessionStatusAssembler.GetRepositoryDisplayName(activePath);
                        var currentProfileId = _sessionPreferences?.CurrentProfileId
                            ?? _startupProfileId;
                        var currentProfile = currentProfileId is { } profileId
                            && _modelCatalog is not null
                            ? _modelCatalog.Profiles.FirstOrDefault(profile => profile.Id == profileId)
                            : null;
                        var usage = _sessionUsage?.GetSnapshot(sessionId)
                            ?? new SessionUsageSnapshot(0, 0, false, HasObservation: false);
                        var branch = await ResolveCurrentBranchAsync(
                            _gitQueries,
                            activePath,
                            repositoryName != "Not open",
                            lifetime.Token);
                        var gitStatus = await ResolveWorkingTreeStatusAsync(activePath, lifetime.Token);
                        var gitRefreshedAt = _timeProvider.GetTimestamp();
                        var status = SessionStatusAssembler.Create(
                            Directory.GetCurrentDirectory(),
                            repositoryName,
                            modelStatus,
                            currentProfile,
                            _sessionPreferences?.Reasoning ?? ReasoningLevel.None,
                            latestContextInspection,
                            usage,
                            branch);
                        status = WithAgentStatus(status, sessionId) with { GitStatus = gitStatus };
                        await _surface.ShowSessionStatusAsync(status, lifetime.Token);
                        if (_surface.Surface.Capabilities.SupportsRetainedStatus)
                        {
                            // Publish only from this immutable identity; the scope is joined before
                            // another iteration or invalidated before switching repository/session.
                            var statusSessionId = sessionId;
                            var statusDirectory = Directory.GetCurrentDirectory();
                            statusRefresh!.Start(
                                async token =>
                            {
                                var refreshedProfileId = _sessionPreferences?.CurrentProfileId ?? _startupProfileId;
                                var refreshedProfile = _modelCatalog?.Profiles.FirstOrDefault(profile => profile.Id == refreshedProfileId);
                                token.ThrowIfCancellationRequested();
                                var refreshed = SessionStatusAssembler.Create(
                                    statusDirectory,
                                    repositoryName,
                                    modelStatus,
                                    refreshedProfile,
                                    _sessionPreferences?.Reasoning ?? ReasoningLevel.None,
                                    latestContextInspection,
                                    _sessionUsage?.GetSnapshot(statusSessionId) ?? new SessionUsageSnapshot(0, 0, false, HasObservation: false),
                                    branch);
                                _agentDisplay?.IncludeReasoningText = _sessionPreferences?.IncludeReasoningText ?? false;

                                if (_timeProvider.GetElapsedTime(gitRefreshedAt).TotalSeconds >= 2)
                                {
                                    gitStatus = await ResolveWorkingTreeStatusAsync(activePath, token);
                                    gitRefreshedAt = _timeProvider.GetTimestamp();
                                }

                                await _surface.ShowSessionStatusAsync(WithAgentStatus(refreshed, statusSessionId) with { GitStatus = gitStatus }, token);
                            },
                                lifetime);
                        }
                    }

                    _surface.SessionId = controller.SessionId;
                    var continueRestoredGoal = false;
                    if (resumeGoalPending)
                    {
                        // Consume once before admission: failures and cancellation return to the
                        // composer rather than starting an interaction-level retry loop.
                        resumeGoalPending = false;
                        var goal = await _presenter.ManageGoalAsync(new SessionGoalCommand(sessionId, SessionGoalAction.Show), lifetime.Token);
                        continueRestoredGoal = goal.DisplayText is not null;
                    }

                    if (continueRestoredGoal)
                    {
                        await _surface.WriteAsync("Continuing restored goal.\n", PresentationTextRole.Status, lifetime.Token);
                        input = new InteractionInput(true, "continue", lifetime.Token);
                    }
                    else
                    {
                        input = await _surface.ReadAsync(lifetime.Token);
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    break;
                }

                var automaticRefresh = input.Kind == InteractionInputKind.IdleOutputYield;
                if (automaticRefresh)
                {
                    var intelligencePath = activeRepository?.Repository?.RepositoryPath ?? snapshot.RepositoryPath;
                    if (intelligencePath is null || !await _presenter.TakeIntelligenceRefreshAsync(sessionId, intelligencePath, lifetime.Token))
                    {
                        continue;
                    }

                    input = new InteractionInput(true, "/intelligence refresh", lifetime.Token);
                }

                if (input.Kind == InteractionInputKind.ContextMap)
                {
                    await HandleContextCommandAsync(controller, "/context map", lifetime.Token);
                    continue;
                }

                if (!input.IsSubmitted)
                {
                    await _surface.WriteAsync(
                        "Input cancelled. Enter /quit to exit.\n",
                        PresentationTextRole.Status,
                        lifetime.Token);
                    continue;
                }

                var submittedText = input.Text;
                var commandText = submittedText.Trim();
                if (string.Equals(commandText, "/quit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (input.Images.Count > 0 && commandText.StartsWith('/'))
                {
                    await _surface.Surface.RestoreSubmissionAsync(input, lifetime.Token);
                    await _surface.WriteAsync("Images belong to conversation messages. Remove attachments before running a slash command.\n", PresentationTextRole.Error, lifetime.Token);
                    continue;
                }

                var thinkingCommand = input.Kind == InteractionInputKind.ToggleThinking
                    || (commandText.StartsWith("/thinking", StringComparison.OrdinalIgnoreCase)
                        && (commandText.Length == 9 || char.IsWhiteSpace(commandText[9])));
                if (thinkingCommand)
                {
                    var argument = input.Kind == InteractionInputKind.ToggleThinking || commandText.Length == 9
                        ? string.Empty
                        : commandText[9..].Trim();
                    if (argument.Length == 0)
                    {
                        streamThinking = !streamThinking;
                    }
                    else if (string.Equals(argument, "on", StringComparison.OrdinalIgnoreCase))
                    {
                        streamThinking = true;
                    }
                    else if (string.Equals(argument, "off", StringComparison.OrdinalIgnoreCase))
                    {
                        streamThinking = false;
                    }
                    else
                    {
                        await _surface.WriteAsync(
                            "Usage: /thinking [on|off]\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    _sessionPreferences?.SetIncludeReasoningText(streamThinking);
                    _agentDisplay?.IncludeReasoningText = streamThinking;
                    await _surface.WriteAsync(
                        $"Streaming thinking is {(streamThinking ? "on" : "off")}. Inclusion changes on the next model request; an in-flight request continues unchanged.\n",
                        PresentationTextRole.Status,
                        lifetime.Token);
                    continue;
                }

                if (string.IsNullOrEmpty(commandText) && input.Images.Count == 0)
                {
                    continue;
                }

                if (string.Equals(commandText, "/help", StringComparison.OrdinalIgnoreCase))
                {
                    if (_surface.Surface is IInteractionHelpSurface help)
                    {
                        await help.ShowCommandHelpAsync(InteractiveCommandCatalog.All, lifetime.Token);
                    }
                    else
                    {
                        await _surface.WriteAsync(
                            InteractiveCommandCatalog.FormatHelp(),
                            PresentationTextRole.Status,
                            lifetime.Token);
                    }

                    continue;
                }

                if (string.Equals(commandText, "/tips", StringComparison.OrdinalIgnoreCase))
                {
                    await _surface.WriteAsync(TipsCatalog.FormatBullets(), PresentationTextRole.Default, lifetime.Token);
                    continue;
                }

                if (_sessionLifecycleAvailable
                    && string.Equals(commandText, "/new", StringComparison.OrdinalIgnoreCase))
                {
                    if (statusRefresh is not null)
                    {
                        await statusRefresh.StopAsync();
                    }

                    var result = await controller.CreateNewSessionAsync(lifetime.Token);
                    _webFetchAuthorization?.RevokeAll();
                    sessionId = result.ActiveSession.SessionId;
                    if (agents is not null)
                    {
                        await agents.AttachAsync(sessionId, lifetime.Token);
                        await dispatcher.QueueWorkAsync(
                            restoreToken => toolSurface is null ? Task.CompletedTask : toolSurface.PresentToolActivitiesAsync(
                                operationActivities.Activities.Where(activity => activity.SemanticWorkspaceId is not null
                                    && activity.SemanticWorkspaceId == activeRepository?.Repository?.WorkspaceId).ToArray(),
                                restoreToken),
                            lifetime.Token);
                    }

                    latestContextInspection = null;
                    snapshot = await controller.RenderAsync(lifetime.Token);
                    await _surface.WriteAsync(
                        $"Threadsmith: New session {sessionId.Value:D}.\n",
                        PresentationTextRole.Status,
                        lifetime.Token);
                    foreach (var warning in result.Warnings)
                    {
                        await _surface.WriteAsync(
                            $"Warning: {warning}\n",
                            PresentationTextRole.Warning,
                            lifetime.Token);
                    }

                    continue;
                }

                if (_sessionLifecycleAvailable
                    && string.Equals(commandText, "/clone", StringComparison.OrdinalIgnoreCase))
                {
                    if (statusRefresh is not null)
                    {
                        await statusRefresh.StopAsync();
                    }

                    var result = await controller.CloneSessionAsync(lifetime.Token);
                    _webFetchAuthorization?.RevokeAll();
                    sessionId = result.ActiveSession.SessionId;
                    if (agents is not null)
                    {
                        await agents.AttachAsync(sessionId, lifetime.Token);
                        await dispatcher.QueueWorkAsync(
                            restoreToken => toolSurface is null ? Task.CompletedTask : toolSurface.PresentToolActivitiesAsync(
                                operationActivities.Activities.Where(activity => activity.SemanticWorkspaceId is not null
                                    && activity.SemanticWorkspaceId == activeRepository?.Repository?.WorkspaceId).ToArray(),
                                restoreToken),
                            lifetime.Token);
                    }

                    latestContextInspection = null;
                    snapshot = await controller.RenderAsync(lifetime.Token);
                    await _surface.WriteAsync(
                        $"Threadsmith: Cloned session {result.SourceSessionId?.Value:D} as {sessionId.Value:D}.\n"
                        + $"/resume {result.SourceSessionId?.Value:D}\n",
                        PresentationTextRole.Status,
                        lifetime.Token);
                    continue;
                }

                if (_sessionLifecycleAvailable
                    && commandText.StartsWith("/resume", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 7 || char.IsWhiteSpace(commandText[7])))
                {
                    var argument = commandText.Length == 7 ? string.Empty : commandText[7..].Trim();
                    SessionId target;
                    if (argument.Length == 0)
                    {
                        var sessions = await controller.ListResumableSessionsAsync(
                            cancellationToken: lifetime.Token);
                        if (sessions.Count == 0)
                        {
                            await _surface.WriteAsync(
                                "No resumable sessions exist for this repository.\n",
                                PresentationTextRole.Status,
                                lifetime.Token);
                            continue;
                        }

                        var request = new InteractionSelectionRequest(
                            "Resume session",
                            [.. sessions.Select(entry => FormatSessionChoice(entry, sessionId))])
                        {
                            SpaceBetweenOptions = true,
                        };
                        var selected = await _surface.SelectAsync(request, lifetime.Token);
                        if (selected < 0)
                        {
                            continue;
                        }

                        target = sessions[selected].SessionId;
                    }
                    else if (Guid.TryParse(argument, out var parsedSessionId))
                    {
                        target = new SessionId(parsedSessionId);
                    }
                    else
                    {
                        await _surface.WriteAsync(
                            "Usage: /resume [session-id]\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    if (statusRefresh is not null)
                    {
                        await statusRefresh.StopAsync();
                    }

                    var result = await controller.ResumeSessionAsync(target, lifetime.Token);
                    _webFetchAuthorization?.RevokeAll();
                    sessionId = result.ActiveSession.SessionId;
                    var history = await GetResumedConversationHistoryAsync(sessionId, lifetime.Token);
                    if (agents is not null)
                    {
                        await agents.AttachAsync(sessionId, lifetime.Token);
                        await dispatcher.QueueWorkAsync(
                            restoreToken => toolSurface is null ? Task.CompletedTask : toolSurface.PresentToolActivitiesAsync(
                                operationActivities.Activities.Where(activity => activity.SemanticWorkspaceId is not null
                                    && activity.SemanticWorkspaceId == activeRepository?.Repository?.WorkspaceId).ToArray(),
                                restoreToken),
                            lifetime.Token);
                    }

                    latestContextInspection = null;
                    snapshot = await controller.RenderAsync(lifetime.Token);
                    await PresentResumedConversationAsync(history, result, lifetime.Token);
                    resumeGoalPending = result.ActiveSession.IsWritable;
                    continue;
                }

                if (commandText.StartsWith("/auth", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 5 || char.IsWhiteSpace(commandText[5])))
                {
                    var arguments = commandText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (arguments.Length is < 2 or > 3
                        || !string.Equals(arguments[1], "openai-codex", StringComparison.OrdinalIgnoreCase)
                        || (arguments.Length == 3
                            && !Enum.TryParse(
                                arguments[2],
                                ignoreCase: true,
                                out ModelProviderAuthenticationAction _)))
                    {
                        await _surface.WriteAsync(
                            "Usage: /auth openai-codex [login|status|logout]\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    var action = arguments.Length == 3
                        ? Enum.Parse<ModelProviderAuthenticationAction>(arguments[2], ignoreCase: true)
                        : ModelProviderAuthenticationAction.Login;
                    if (action == ModelProviderAuthenticationAction.Login)
                    {
                        await _surface.WriteAsync(
                            "Signing in and getting latest Codex model list...\n",
                            PresentationTextRole.Status,
                            lifetime.Token);
                    }

                    var result = await _presenter
                        .ManageModelProviderAuthenticationAsync("openai-codex", action, lifetime.Token);
                    var resultRole = result.IsAuthenticated
                        || action == ModelProviderAuthenticationAction.Logout
                            ? PresentationTextRole.Status
                            : PresentationTextRole.Error;
                    await _surface.WriteAsync(
                        result.Message + "\n",
                        resultRole,
                        lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/models ", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var arguments = commandText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (arguments.Length == 3 && string.Equals(arguments[1], "status", StringComparison.OrdinalIgnoreCase))
                        {
                            var status = await _presenter.GetModelCatalogStatusAsync(arguments[2], lifetime.Token);
                            await _surface.WriteAsync(status.Status + "\n", PresentationTextRole.Status, lifetime.Token);
                        }
                        else if (arguments.Length == 3 && string.Equals(arguments[1], "refresh", StringComparison.OrdinalIgnoreCase))
                        {
                            var result = await _presenter.RefreshModelCatalogAsync(arguments[2], lifetime.Token);
                            await _surface.WriteAsync(
                                result.Status + "\n",
                                result.Refreshed ? PresentationTextRole.Status : PresentationTextRole.Error,
                                lifetime.Token);
                        }
                        else
                        {
                            await _surface.WriteAsync("Usage: /models [status|refresh <provider-id>]\n", PresentationTextRole.Error, lifetime.Token);
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(
                            FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                if (string.Equals(commandText, "/models", StringComparison.OrdinalIgnoreCase))
                {
                    if (await ManageModelsAsync(lifetime.Token))
                    {
                        latestContextInspection = null;
                    }

                    continue;
                }

                if (string.Equals(commandText, "/extensions", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await ManageExtensionsAsync(controller, lifetime.Token);
                    }
                    catch (UnauthorizedAccessException exception)
                    {
                        await _surface.WriteAsync(
                            exception.Message + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                if (string.Equals(commandText, "/tools", StringComparison.OrdinalIgnoreCase))
                {
                    await ManageToolsAsync(lifetime.Token);
                    continue;
                }

                if (TryGetCommandArgument(commandText, "/code_explore_output", out var codeExploreOutputArgument))
                {
                    await HandleCodeExploreOutputCommandAsync(
                        sessionId,
                        codeExploreOutputArgument,
                        lifetime.Token);
                    continue;
                }

                if (TryGetCommandArgument(commandText, "/code_explore_inspect", out var codeExploreInspectArgument))
                {
                    await HandleCodeExploreInspectCommandAsync(
                        sessionId,
                        codeExploreInspectArgument,
                        lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/fetch-authorize", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 16 || char.IsWhiteSpace(commandText[16])))
                {
                    await HandleFetchAuthorizationCommandAsync(
                        commandText,
                        activeRepository?.Repository?.RepositoryPath,
                        sessionId,
                        lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 4 || char.IsWhiteSpace(commandText[4])))
                {
                    await HandleMcpCommandAsync(controller, commandText, lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/command-policy", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 15 || char.IsWhiteSpace(commandText[15])))
                {
                    await HandleCommandPolicyAsync(commandText[15..].Trim(), lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/hooks", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 6 || char.IsWhiteSpace(commandText[6])))
                {
                    await HandleHooksCommandAsync(
                        controller,
                        activeRepository?.Repository?.RepositoryPath,
                        commandText,
                        lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/skills", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 7 || char.IsWhiteSpace(commandText[7])))
                {
                    var skillTrust = activeRepository?.Repository?.Trust.Level
                        ?? RepositoryTrustLevel.UntrustedInspection;
                    await HandleSkillsCommandAsync(
                        controller,
                        sessionId,
                        skillTrust,
                        commandText,
                        lifetime.Token);
                    continue;
                }

                if (InteractiveCommandRouter.TryParse(commandText, out var statisticsInvocation)
                    && statisticsInvocation is { } toolStatistics
                    && string.Equals(toolStatistics.Descriptor.Name, "/toolstats", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleToolStatisticsCommandAsync(sessionId, activeRepository?.Repository?.RepositoryPath, toolStatistics.Argument, lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/memory", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 7 || char.IsWhiteSpace(commandText[7])))
                {
                    await HandleMemoryCommandAsync(
                        sessionId,
                        activeRepository?.Repository?.RepositoryPath,
                        commandText,
                        lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/context", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 8 || char.IsWhiteSpace(commandText[8])))
                {
                    await HandleContextCommandAsync(controller, commandText, lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/agents", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 7 || char.IsWhiteSpace(commandText[7])))
                {
                    await HandleAgentsCommandAsync(
                        controller,
                        delegations,
                        sessionId,
                        commandText,
                        lifetime.Token);
                    continue;
                }

                if (commandText.StartsWith("/policy", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 7 || char.IsWhiteSpace(commandText[7])))
                {
                    await HandlePolicyCommandAsync(commandText, lifetime.Token);
                    continue;
                }

                if (InteractiveCommandRouter.TryParse(commandText, out var frontendInvocation)
                    && frontendInvocation is { Descriptor.IsFrontendLocal: true })
                {
                    if (_frontendCommands is null
                        || await _frontendCommands.HandleAsync(
                            frontendInvocation,
                            _surface.Surface,
                            lifetime.Token) != FrontendCommandOutcome.Handled)
                    {
                        await _surface.WriteAsync(
                            $"Unknown command: {commandText}. Enter /help for commands.\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                if (commandText.StartsWith("/open", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 5 || char.IsWhiteSpace(commandText[5])))
                {
                    var openPath = commandText.Length == 5
                        ? string.Empty
                        : commandText[5..].Trim();
                    if (string.IsNullOrWhiteSpace(openPath))
                    {
                        var pathInput = await InteractionInputReader.ReadSecondaryAsync(
                            _surface,
                            "Repository path:\n",
                            PresentationTextRole.Status,
                            ComposerPurpose.Secondary,
                            lifetime.Token);
                        openPath = pathInput.IsSubmitted ? pathInput.Text.Trim() : string.Empty;
                    }

                    if (string.IsNullOrWhiteSpace(openPath))
                    {
                        await _surface.WriteAsync(
                            "Repository open cancelled.\n",
                            PresentationTextRole.Status,
                            lifetime.Token);
                        continue;
                    }

                    try
                    {
                        if (statusRefresh is not null)
                        {
                            await statusRefresh.StopAsync();
                        }

                        var result = await OpenRepositoryAsync(
                            controller,
                            openPath,
                            requestedTrust: null,
                            requestedSolutionPath: null,
                            configurationDirectoryExistedBeforeRuntimeStorage: null,
                            isStartup: false,
                            lifetime.Token);
                        activeRepository = result.Repository is null
                            ? activeRepository
                            : result;
                        if (result.Repository is { } openedRepository)
                        {
                            sessionId = controller.SessionId ?? sessionId;
                            _webFetchAuthorization?.RevokeAll();
                            latestContextInspection = null;
                            snapshot = await controller.RenderAsync(lifetime.Token);
                            if (agents is not null)
                            {
                                await agents.AttachAsync(sessionId, lifetime.Token);
                                await dispatcher.QueueWorkAsync(
                                    restoreToken => toolSurface is null ? Task.CompletedTask : toolSurface.PresentToolActivitiesAsync(
                                        operationActivities.Activities.Where(activity => activity.SemanticWorkspaceId is not null
                                            && activity.SemanticWorkspaceId == activeRepository?.Repository?.WorkspaceId).ToArray(),
                                        restoreToken),
                                    lifetime.Token);
                            }

                            await SetRepositoryPromptAsync(
                                openedRepository.RepositoryPath,
                                lifetime.Token);
                        }

                        var status = result.Repository is null
                            ? "Repository open cancelled."
                            : result.Repository.SolutionCandidates.Count > 1
                                && result.Solution is null
                                ? "Repository opened; solution selection cancelled."
                                : $"Repository opened ({result.Repository.Trust.Level}).";
                        await _surface.WriteAsync(
                            status + Environment.NewLine,
                            PresentationTextRole.Status,
                            lifetime.Token);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(
                            FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                if (commandText.StartsWith("/trust", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 6 || char.IsWhiteSpace(commandText[6])))
                {
                    if (activeRepository?.Repository is not { } openRepository)
                    {
                        await _surface.WriteAsync(
                            "No repository is open. Use /open [path] first.\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    var trustText = commandText.Length == 6
                        ? string.Empty
                        : commandText[6..].Trim();
                    var trust = string.IsNullOrWhiteSpace(trustText)
                        ? await ReadTrustAsync(lifetime.Token)
                        : ParseInteractiveTrust(trustText);
                    if (trust is null)
                    {
                        await _surface.WriteAsync(
                            "Trust change cancelled or invalid. Enter /help for supported levels.\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    try
                    {
                        var previousTrust = openRepository.Trust.Level;
                        if (statusRefresh is not null)
                        {
                            await statusRefresh.StopAsync();
                        }

                        var result = await OpenRepositoryAsync(
                            controller,
                            openRepository.RepositoryPath,
                            trust,
                            activeRepository.Solution?.SolutionPath,
                            configurationDirectoryExistedBeforeRuntimeStorage: null,
                            isStartup: false,
                            lifetime.Token);
                        var updatedRepository = result.Repository ?? openRepository;
                        activeRepository = result.Repository is null ? activeRepository : result;
                        var effectiveTrust = updatedRepository.Trust.Level;
                        var status = effectiveTrust == previousTrust && trust < previousTrust
                            ? $"Trust remains {effectiveTrust}; persisted trust cannot be downgraded."
                            : $"Repository trust is now {effectiveTrust}.";
                        await _surface.WriteAsync(
                            status + Environment.NewLine,
                            PresentationTextRole.Status,
                            lifetime.Token);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(
                            FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                if (commandText.StartsWith("/reasoning", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 10 || char.IsWhiteSpace(commandText[10])))
                {
                    await HandleReasoningCommandAsync(commandText, lifetime.Token);
                    continue;
                }

                if (InteractiveCommandRouter.TryParse(commandText, out var resolverCommand)
                    && resolverCommand is { Descriptor.Name: "/workload_resolver" })
                {
                    try
                    {
                        var workspaceId = activeRepository?.Repository?.WorkspaceId ?? throw new InvalidOperationException("Open a repository first.");
                        bool? choice = resolverCommand.Argument.ToLowerInvariant() switch
                        {
                            "" or "status" => null,
                            "enable" => true,
                            "disable" => false,
                            _ => throw new ArgumentException(resolverCommand.Descriptor.Usage),
                        };
                        var saved = await _presenter.WorkloadResolverAsync(new(workspaceId, choice), lifetime.Token);
                        var state = saved switch { true => "enabled", false => "disabled", null => "SDK default" };
                        var effect = choice.HasValue ? " Applies on the next full semantic load." : string.Empty;
                        await _surface.WriteAsync($"Repository semantic workload resolver: {state}.{effect}\n", PresentationTextRole.Status, lifetime.Token);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(FormatStatusError(exception) + Environment.NewLine, PresentationTextRole.Error, lifetime.Token);
                    }

                    continue;
                }

                if (string.Equals(commandText, "/semantic_refresh", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        _ = await controller.ForceSemanticRefreshAsync(lifetime.Token);
                    }
                    catch (InvalidOperationException exception) when (string.Equals(
                        exception.Message,
                        "No repository solution is bound for semantic refresh.",
                        StringComparison.Ordinal))
                    {
                        await _surface.WriteAsync(
                            "Semantic refresh failed: " + FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }
                    catch (InvalidOperationException)
                    {
                        // The host publishes one bounded SemanticRefreshFailed event before the command faults.
                    }

                    continue;
                }

                if (InteractiveCommandRouter.TryParse(commandText, out var recoveryCommand)
                    && recoveryCommand is { Descriptor.Name: "/validation_recover" })
                {
                    // Reject arguments before asking the user to accept current diagnostics.
                    if (!string.IsNullOrEmpty(recoveryCommand.Argument))
                    {
                        await _surface.WriteAsync(recoveryCommand.Descriptor.Usage + Environment.NewLine, PresentationTextRole.Error, lifetime.Token);
                        continue;
                    }

                    // Keep No first so an unchanged selection cannot accept a new baseline.
                    await _surface.WriteAsync(
                        "Warning: recovery accepts current compiler and analyzer diagnostics as a new baseline for future edits. "
                        + "It does not validate earlier edits, restore their diagnostic origins, or establish build or test results.\n",
                        PresentationTextRole.Warning,
                        lifetime.Token);
                    var confirmation = await _surface.SelectAsync("Accept current diagnostics as a new baseline?", ["No", "Yes"], lifetime.Token);
                    if (confirmation != 1)
                    {
                        await _surface.WriteAsync("Validation baseline recovery cancelled.\n", PresentationTextRole.Status, lifetime.Token);
                        continue;
                    }

                    // Report acceptance separately from the fresh diagnostic evidence.
                    try
                    {
                        var result = await controller.RecoverValidationBaselineAsync(lifetime.Token);
                        await _surface.WriteAsync(
                            InteractionPresentationFormatter.FormatValidationBaselineRecovery(result, _displayOptions.Limits) + Environment.NewLine,
                            result.Established ? PresentationTextRole.Status : PresentationTextRole.Warning,
                            lifetime.Token);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync("Validation baseline recovery failed: " + FormatStatusError(exception) + Environment.NewLine, PresentationTextRole.Error, lifetime.Token);
                    }

                    continue;
                }

                var intelligenceOperation = RepositoryIntelligenceOperation.None;
                int? intelligenceDepth = null;
                if (commandText.Equals("/intelligence", StringComparison.OrdinalIgnoreCase)
                    || commandText.StartsWith("/intelligence ", StringComparison.OrdinalIgnoreCase))
                {
                    var argument = commandText.Length == 13 ? "status" : commandText[13..].Trim();
                    var parts = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    var action = parts[0].ToLowerInvariant();
                    if (action is "enable" or "disable" or "status" or "reset")
                    {
                        try
                        {
                            var path = activeRepository?.Repository?.RepositoryPath ?? throw new InvalidOperationException("Open a repository first.");
                            if (action == "reset")
                            {
                                var confirmation = await _surface.SelectAsync("Are you sure?", ["No", "Yes"], lifetime.Token);
                                if (confirmation != 1)
                                {
                                    await _surface.WriteAsync("Repository intelligence reset cancelled.\n", PresentationTextRole.Status, lifetime.Token);
                                    continue;
                                }
                            }

                            var status = await _presenter.ManageIntelligenceAsync(
                                new ManageRepositoryIntelligenceCommand(sessionId, path, action) { ResetConfirmed = action == "reset" }, lifetime.Token);
                            var description = status.Fault ?? (!status.Onboarded ? "Onboarding required; use /intelligence onboard."
                                : status.IsEffective ? "Ready." : "Disabled or monitoring is starting.");
                            await _surface.WriteAsync("Repository intelligence: " + description + "\n", PresentationTextRole.Status, lifetime.Token);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            await _surface.WriteAsync(FormatStatusError(exception) + "\n", PresentationTextRole.Error, lifetime.Token);
                        }

                        continue;
                    }

                    intelligenceOperation = action switch
                    {
                        "onboard" => RepositoryIntelligenceOperation.Onboard,
                        "refresh" => RepositoryIntelligenceOperation.Refresh,
                        "archeology" when parts.Length == 2 => RepositoryIntelligenceOperation.Archeology,
                        _ => RepositoryIntelligenceOperation.None,
                    };
                    if (intelligenceOperation != RepositoryIntelligenceOperation.None)
                    {
                        if (intelligenceOperation == RepositoryIntelligenceOperation.Onboard)
                        {
                            try
                            {
                                intelligenceDepth = RepositoryIntelligenceDepth.Parse(parts.Length == 2 ? parts[1] : null);
                            }
                            catch (ArgumentException exception)
                            {
                                await _surface.WriteAsync(FormatStatusError(exception) + "\n", PresentationTextRole.Error, lifetime.Token);
                                continue;
                            }
                        }

                        submittedText = action == "archeology" ? parts[1] : $"{action} repository intelligence.";
                    }
                }

                if (TryGetCommandArgument(commandText, "/goal", out var goalArgument))
                {
                    if (!await HandleGoalCommandAsync(sessionId, goalArgument, lifetime.Token))
                    {
                        continue;
                    }

                    submittedText = "continue";
                }
                else if (commandText.StartsWith('/') && intelligenceOperation == RepositoryIntelligenceOperation.None)
                {
                    await _surface.WriteAsync(
                        $"Unknown command: {commandText}. Enter /help for commands.\n",
                        PresentationTextRole.Error,
                        lifetime.Token);
                    continue;
                }

                // Submit conversation work only after host commands have been consumed or translated.
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                    lifetime.Token,
                    input.OperationCancellationToken);
                Task<bool>? waitTask = null;
                try
                {
                    await EnsureCurrentUserUrlConsentAsync(submittedText, operation.Token);
                    if (!automaticRefresh && _surface.Surface is IAgentWorkspaceSurface workspace)
                    {
                        await workspace.BeginUserTurnAsync(sessionId, operation.Token);
                    }

                    renderedRunCompletion = new TaskCompletionSource<string?>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    runCompletionQueued = false;
                    _ = await controller.SubmitAsync(submittedText, intelligenceOperation, intelligenceDepth, input.Images, operation.Token);
                    waitTask = controller.WaitForActiveRunAsync(operation.Token);
                    var awaitingMutationReview = false;
                    var activeInput = _surface.BeginActiveRunInput(_timeProvider);
                    var activeInputTask = activeInput?.ReadAsync(operation.Token);
                    Task<RunSteeringPauseWaitResult>? steeringWaitTask = null;
                    Task<RunSteeringPaused>? steeringRenderedTask = null;
                    CancellationTokenSource? steeringRenderedCancellation = null;
                    SteeringPauseId? pendingSteeringPauseId = null;
                    try
                    {
                        if (activeInput is not null && !_surface.Surface.Capabilities.SupportsRetainedRunHints)
                        {
                            await _surface.WriteAsync(
                                "ENTER to steer; ESC-ESC to cancel\n",
                                PresentationTextRole.Status,
                                operation.Token);
                        }

                        while (!waitTask.IsCompleted || awaitingMutationReview)
                        {
                            if (waitTask.IsFaulted)
                            {
                                _ = await waitTask;
                            }

                            // Capture the wakeup before consuming readiness. A completion between
                            // this check and Task.WhenAny must remain in the wait set.
                            var pendingSteeringTask = SteeringPauseWaitSnapshot.Capture(steeringWaitTask, steeringRenderedTask).PendingTask;
                            if (steeringWaitTask?.IsCompleted == true)
                            {
                                var pauseResult = await steeringWaitTask;
                                if (pauseResult.Status != RunSteeringPauseWaitStatus.Ready)
                                {
                                    await CancelAndDisposeAsync(steeringRenderedCancellation);
                                    steeringWaitTask = null;
                                    steeringRenderedTask = null;
                                    steeringRenderedCancellation = null;
                                    pendingSteeringPauseId = null;
                                }
                                else if (steeringRenderedTask?.IsCompleted == true
                                    && pendingSteeringPauseId is { } readyPauseId)
                                {
                                    _ = await steeringRenderedTask;
                                    await DisposeActiveRunInputAsync(activeInput, activeInputTask);
                                    activeInput = null;
                                    activeInputTask = null;
                                    string? steeringText = null;
                                    await _surface.SetPromptAsync("steer > ", operation.Token);
                                    try
                                    {
                                        while (true)
                                        {
                                            var steeringInput = await InteractionInputReader.ReadSecondaryAsync(
                                                _surface,
                                                null,
                                                PresentationTextRole.Status,
                                                ComposerPurpose.Steering,
                                                operation.Token);
                                            if (!steeringInput.IsSubmitted)
                                            {
                                                break;
                                            }

                                            if (steeringInput.Kind == InteractionInputKind.ToggleThinking)
                                            {
                                                continue;
                                            }

                                            var steeringCommand = steeringInput.Text.Trim();
                                            if (steeringCommand.StartsWith("/agents", StringComparison.OrdinalIgnoreCase)
                                                && (steeringCommand.Length == 7
                                                    || char.IsWhiteSpace(steeringCommand[7])))
                                            {
                                                await HandleAgentsCommandAsync(
                                                    controller,
                                                    delegations,
                                                    sessionId,
                                                    steeringCommand,
                                                    operation.Token);
                                                continue;
                                            }

                                            if (TryGetCommandArgument(steeringCommand, "/goal", out var activeGoalArgument))
                                            {
                                                if (await HandleGoalCommandAsync(sessionId, activeGoalArgument, operation.Token))
                                                {
                                                    break;
                                                }

                                                continue;
                                            }

                                            if (steeringCommand.StartsWith('/'))
                                            {
                                                await _surface.WriteAsync(
                                                    "Use /agents or /goal while steering is paused.\n",
                                                    PresentationTextRole.Warning,
                                                    operation.Token);
                                                continue;
                                            }

                                            steeringText = steeringInput.Text;
                                            break;
                                        }
                                    }
                                    finally
                                    {
                                        if (activeRepository?.Repository?.RepositoryPath is { } activePath)
                                        {
                                            await SetRepositoryPromptAsync(activePath, CancellationToken.None);
                                        }
                                        else
                                        {
                                            await _surface.SetPromptAsync(
                                                "threadsmith > ",
                                                CancellationToken.None);
                                        }
                                    }

                                    _ = await controller.SubmitActiveRunSteeringAsync(
                                        readyPauseId,
                                        steeringText,
                                        operation.Token);
                                    await CancelAndDisposeAsync(steeringRenderedCancellation);
                                    steeringWaitTask = null;
                                    steeringRenderedTask = null;
                                    steeringRenderedCancellation = null;
                                    pendingSteeringPauseId = null;
                                    if (!waitTask.IsCompleted)
                                    {
                                        activeInput = _surface.BeginActiveRunInput(_timeProvider);
                                        activeInputTask = activeInput?.ReadAsync(operation.Token);
                                    }

                                    continue;
                                }
                            }

                            var decisionAvailableTask = decisions.Reader
                                .WaitToReadAsync(operation.Token)
                                .AsTask();
                            var pendingTasks = new List<Task>
                            {
                                decisionAvailableTask,
                                drainTask,
                            };
                            if (!awaitingMutationReview)
                            {
                                pendingTasks.Add(waitTask);
                            }

                            if (activeInputTask is not null)
                            {
                                pendingTasks.Add(activeInputTask);
                            }

                            if (contextMapPresentation is not null)
                            {
                                pendingTasks.Add(contextMapPresentation);
                            }

                            if (pendingSteeringTask is not null)
                            {
                                pendingTasks.Add(pendingSteeringTask);
                            }

                            var completed = await Task.WhenAny(pendingTasks);
                            if (completed == contextMapPresentation)
                            {
                                await contextMapPresentation;
                                contextMapPresentation = null;
                                continue;
                            }

                            if (completed == drainTask)
                            {
                                await drainTask;
                            }

                            if (completed == waitTask)
                            {
                                break;
                            }

                            if (completed == activeInputTask && activeInput is not null)
                            {
                                var signal = await activeInputTask;
                                activeInputTask = activeInput.ReadAsync(operation.Token);
                                if (signal == ActiveRunInputSignal.ContextMap && contextMapPresentation is null)
                                {
                                    contextMapPresentation = HandleContextCommandAsync(controller, "/context map", lifetime.Token);
                                }

                                if (signal == ActiveRunInputSignal.CancellationRequested)
                                {
                                    await operation.CancelAsync();
                                    operation.Token.ThrowIfCancellationRequested();
                                }

                                if (signal == ActiveRunInputSignal.SteeringRequested
                                    && pendingSteeringPauseId is null)
                                {
                                    var request = await controller.RequestActiveRunSteeringPauseAsync(
                                        operation.Token);
                                    if (request.Status is RunSteeringPauseRequestStatus.Accepted
                                        or RunSteeringPauseRequestStatus.AlreadyPending)
                                    {
                                        pendingSteeringPauseId = request.PauseId;
                                        steeringRenderedCancellation =
                                            CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
                                        steeringWaitTask = controller.WaitForActiveRunSteeringPauseAsync(
                                            request.PauseId,
                                            operation.Token);
                                        steeringRenderedTask = WaitForSteeringPauseRenderedAsync(
                                            steeringPauses.Reader,
                                            request.PauseId,
                                            steeringRenderedCancellation.Token);
                                    }
                                }

                                continue;
                            }

                            if (completed == decisionAvailableTask)
                            {
                                if (!await decisionAvailableTask)
                                {
                                    break;
                                }

                                await DisposeActiveRunInputAsync(activeInput, activeInputTask);
                                activeInput = null;
                                activeInputTask = null;
                                while (decisions.Reader.TryRead(out var decision))
                                {
                                    var decisionResult = await HandleDecisionAsync(
                                        controller,
                                        decision,
                                        operation.Token);
                                    awaitingMutationReview = decisionResult
                                        == InteractiveDecisionResult.AwaitingMutationReview;
                                }

                                if (!waitTask.IsCompleted)
                                {
                                    activeInput = _surface.BeginActiveRunInput(_timeProvider);
                                    activeInputTask = activeInput?.ReadAsync(operation.Token);
                                }
                            }
                        }
                    }
                    finally
                    {
                        await DisposeActiveRunInputAsync(activeInput, activeInputTask);
                        await CancelAndDisposeAsync(steeringRenderedCancellation);
                    }

                    _ = await waitTask;

                    // Join terminal event rendering before returning control to the ordinary composer.
                    var renderingTask = renderedRunCompletion.Task.WaitAsync(operation.Token);
                    var completedTask = await Task.WhenAny(renderingTask, drainTask);
                    if (completedTask == drainTask)
                    {
                        await drainTask;
                    }

                    await renderingTask;
                    renderedRunCompletion = null;
                }
                catch (OperationCanceledException) when (operation.IsCancellationRequested)
                {
                    await _surface.Surface.RestoreSubmissionAsync(input, CancellationToken.None);
                    _ = await controller.CancelActiveRunAsync(CancellationToken.None);
                    if (renderedRunCompletion is not null)
                    {
                        var cancelledRendering = renderedRunCompletion.Task;
                        var cancellationDrain = await Task.WhenAny(cancelledRendering, drainTask);
                        if (cancellationDrain == drainTask)
                        {
                            await drainTask;
                        }

                        await cancelledRendering;
                        renderedRunCompletion = null;
                    }

                    await _surface.WriteAsync(
                        "Run cancelled.\n",
                        PresentationTextRole.Status,
                        CancellationToken.None);
                }
                catch (Exception exception) when (!drainTask.IsFaulted)
                {
                    await _surface.Surface.RestoreSubmissionAsync(input, lifetime.Token);
                    string? renderedDiagnostic = null;
                    if (waitTask?.IsFaulted == true
                        && runCompletionQueued
                        && renderedRunCompletion is not null)
                    {
                        // Normal engine failures queue their terminal events before faulting the waiter.
                        // Join rendering before deciding whether the exception needs a fallback message.
                        var renderingTask = renderedRunCompletion.Task.WaitAsync(lifetime.Token);
                        var completedTask = await Task.WhenAny(renderingTask, drainTask);
                        if (completedTask == drainTask)
                        {
                            await drainTask;
                        }

                        renderedDiagnostic = await renderingTask;
                        renderedRunCompletion = null;
                    }

                    if (!string.Equals(renderedDiagnostic, exception.Message, StringComparison.Ordinal))
                    {
                        await _surface.WriteAsync(
                            FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }
                }
            }
        }
        finally
        {
            if (controller.ActiveRunId is not null)
            {
                _ = await controller.CancelActiveRunAsync(CancellationToken.None);
            }

            // Complete presentation waiters and channels before joining the remaining display work.
            activityCompletion?.TrySetResult();
            renderedRunCompletion?.TrySetResult(null);
            var finalActivityDisplayTask = activityDisplayTask ?? Task.CompletedTask;
            dispatcher.Complete();
            decisions.Writer.TryComplete();
            steeringPauses.Writer.TryComplete();
            try
            {
                await Task.WhenAll(finalActivityDisplayTask, drainTask);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // Session cancellation intentionally ends the event-drain loop.
            }
            finally
            {
                try
                {
                    if (toolSurface is not null)
                    {
                        await toolSurface.PresentToolActivitiesAsync([], CancellationToken.None);
                    }

                    var finalAnswer = FlushFinalAnswerForShutdown(modelAnswerCollector);
                    if (finalAnswer is not null)
                    {
                        await _surface.WriteOutputAsync([finalAnswer], CancellationToken.None);
                    }
                }
                finally
                {
                    await lifetime.CancelAsync();
                    if (contextMapPresentation is not null)
                    {
                        try
                        {
                            await contextMapPresentation;
                        }
                        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                        {
                            // Shutdown closes the existing retained modal through its cancellation path.
                        }
                    }
                }
            }
        }
    }

    /// <summary>Cancels and disposes an optional one-use linked source.</summary>
    internal static async Task CancelAndDisposeAsync(CancellationTokenSource? source)
    {
        if (source is null)
        {
            return;
        }

        await source.CancelAsync();
        source.Dispose();
    }

    /// <summary>Releases one active-run input lease and observes its outstanding read.</summary>
    internal static async Task DisposeActiveRunInputAsync(
        IActiveRunInputLease? session,
        Task<ActiveRunInputSignal>? readTask)
    {
        if (session is null)
        {
            return;
        }

        await session.DisposeAsync();
        if (readTask is not null)
        {
            try
            {
#pragma warning disable VSTHRD003 // The shell started and owns the one active-input read task.
                _ = await readTask;
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Releasing the lease intentionally ends its one outstanding poll.
            }
        }
    }

    /// <summary>Waits until the event drain has rendered one exact steering pause.</summary>
    internal static async Task<RunSteeringPaused> WaitForSteeringPauseRenderedAsync(
        ChannelReader<RunSteeringPaused> reader,
        SteeringPauseId pauseId,
        CancellationToken cancellationToken)
    {
        await foreach (var paused in reader.ReadAllAsync(cancellationToken))
        {
            if (paused.PauseId == pauseId)
            {
                return paused;
            }
        }

        throw new InvalidOperationException("The steering-pause render channel completed unexpectedly.");
    }

    /// <summary>Writes one batch, terminalizing source with a non-cancelled token if admission is cancelled.</summary>
    /// <param name="surface">Serialized console surface.</param>
    /// <param name="output">Ordered output batch.</param>
    /// <param name="cancellationToken">Cancels admission to the surface gate.</param>
    internal static async Task WriteOutputWithCancellationFallbackAsync(
        InteractionSessionSurface surface,
        IReadOnlyList<PresentationItem> output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(output);
        try
        {
            await surface.WriteOutputAsync(output, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await WriteCancellationSafeOutputAsync(surface, output);
            throw;
        }
    }

    /// <summary>Converts semantic documents to source and writes the complete batch without cancellation.</summary>
    /// <param name="surface">Serialized console surface.</param>
    /// <param name="output">Ordered output batch.</param>
    internal static Task WriteCancellationSafeOutputAsync(
        InteractionSessionSurface surface,
        IReadOnlyList<PresentationItem> output)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(output);
        PresentationItem[] safeOutput =
        [
            .. output.Select(item => item is PresentationMarkdownItem markdownOutput
                ? new PresentationSourceItem(
                    markdownOutput.RawSource,
                    markdownOutput.SafeSource,
                    markdownOutput.StartsAnswerBlock)
                : item),
        ];
        return safeOutput.Length == 0
            ? Task.CompletedTask
            : surface.WriteOutputAsync(safeOutput, CancellationToken.None);
    }

    /// <summary>Flushes an incomplete shutdown answer through cancellation-safe source projection.</summary>
    /// <param name="collector">Answer collector owned by the current shell projection.</param>
    /// <returns>One terminal-safe source item, or <see langword="null"/> when no answer remains.</returns>
    internal static PresentationItem? FlushFinalAnswerForShutdown(ModelAnswerCollector collector)
    {
        ArgumentNullException.ThrowIfNull(collector);
        return collector.Flush(new CancellationToken(canceled: true));
    }

    /// <summary>Resolves the current branch for status display, or null when Git is unavailable.</summary>
    /// <param name="gitQueries">Git query boundary, or null when unavailable.</param>
    /// <param name="repositoryPath">Opened repository path.</param>
    /// <param name="repositoryIsOpen">Whether the repository is open.</param>
    /// <param name="cancellationToken">Stops the branch query.</param>
    /// <returns>The current branch, or null for detached or unavailable Git state.</returns>
    internal static async Task<string?> ResolveCurrentBranchAsync(
        IGitQueryService? gitQueries,
        string repositoryPath,
        bool repositoryIsOpen,
        CancellationToken cancellationToken)
    {
        if (gitQueries is null || !repositoryIsOpen)
        {
            return null;
        }

        try
        {
            return await gitQueries.GetCurrentBranchAsync(repositoryPath, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Validates and grants one interactive exact URL chain without allowing invalid input to escape.</summary>
    /// <param name="commandText">Complete host command text.</param>
    /// <param name="repositoryRoot">Active repository root, or null when none is open.</param>
    /// <param name="sessionId">Active session identity.</param>
    /// <param name="cancellationToken">Stops command output.</param>
    internal async Task HandleFetchAuthorizationCommandAsync(
        string commandText,
        string? repositoryRoot,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        var directUrls = commandText.Length == 16 ? string.Empty : commandText[16..].Trim();
        var authorizationChain = directUrls.Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (_webFetchAuthorization is null
            || string.IsNullOrWhiteSpace(repositoryRoot)
            || authorizationChain.Length == 0)
        {
            await _surface.WriteAsync(
                "Usage: /fetch-authorize <initial-public-https-url> [redirect-public-https-url ...]\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var maximumUrlCount = _webFetchAuthorization.MaximumDirectUrlCount;
        if (authorizationChain.Length > maximumUrlCount)
        {
            await _surface.WriteAsync(
                $"A direct fetch chain accepts at most {maximumUrlCount} URLs under current repository limits.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        try
        {
            _webFetchAuthorization.GrantDirectUrlChain(repositoryRoot, sessionId, authorizationChain);
            await _surface.WriteAsync(
                "Authorized one exact invocation-bound GET URL chain for one web_request invocation.\n",
                PresentationTextRole.Status,
                cancellationToken);
        }
        catch (WebFetchException exception)
        {
            await _surface.WriteAsync(exception.Message + "\n", PresentationTextRole.Error, cancellationToken);
        }
        catch (ArgumentException)
        {
            await _surface.WriteAsync(
                "The direct fetch authorization chain is outside current repository limits.\n",
                PresentationTextRole.Error,
                cancellationToken);
        }
    }

    /// <summary>Formats bounded transient active-turn candidate activity.</summary>
    internal static string FormatActiveTurnCompactionActivity(ActiveTurnCompactionStarted started)
    {
        ArgumentNullException.ThrowIfNull(started);
        return string.Format(
            CultureInfo.InvariantCulture,
            "COMPACTING CONTEXT: {0:N0} tokens; pressure threshold {1:N0}",
            started.BeforeInputTokens,
            started.PressureTargetTokens);
    }

    /// <summary>Formats one bounded active-turn completion notice with no summary or tool content.</summary>
    /// <param name="completed">Host-owned completed operation metadata.</param>
    /// <param name="showOperationDuration">Whether authoritative elapsed duration is displayed.</param>
    /// <returns>One terminal-neutral completion line.</returns>
    internal static string FormatActiveTurnCompactionCompletion(
        ActiveTurnCompactionCompleted completed,
        bool showOperationDuration = true)
    {
        ArgumentNullException.ThrowIfNull(completed);
        var savings = Math.Max(0, completed.BeforeInputTokens - completed.AfterInputTokens);
        var percentage = completed.BeforeInputTokens == 0
            ? 0
            : savings * 100d / completed.BeforeInputTokens;
        var label = completed.Status == ActiveTurnCompactionInspectionStatus.Completed
            ? "CONTEXT COMPACTED"
            : $"CONTEXT COMPACTION {completed.Status}";
        var duration = showOperationDuration
            && completed.DurationMilliseconds is { } milliseconds
            && OperationDurationFormatter.TryFormat(milliseconds, out var formatted)
                ? $"; {formatted}"
                : string.Empty;
        return Environment.NewLine + string.Format(
            CultureInfo.InvariantCulture,
            "{0}: {1:N0} → {2:N0} tokens; saved {3:N0} ({4:0.0}%); profile {5:D}{6}{7}",
            label,
            completed.BeforeInputTokens,
            completed.AfterInputTokens,
            savings,
            percentage,
            completed.CandidateProfileId.Value,
            duration,
            Environment.NewLine);
    }

    /// <summary>Formats bounded active-turn inspection metadata without summary or tool content.</summary>
    internal static string FormatActiveTurnInspection(
        ActiveTurnCompactionInspectionProjection? activeTurn)
    {
        return activeTurn is null
            ? string.Empty
            : $"  active-turn {activeTurn.Status}: input {activeTurn.BeforeInputTokens}"
                + (activeTurn.AfterInputTokens is { } afterTokens ? $" -> {afterTokens}" : string.Empty)
                + $"; pressure threshold/max input {activeTurn.PressureTargetTokens}/{activeTurn.MaximumInputTokens}; "
                + $"reserve {activeTurn.OutputReserveTokens}; retention target effective/configured "
                + $"{activeTurn.EffectiveRetentionTargetTokens}/{activeTurn.ConfiguredRetentionTargetTokens}; "
                + "groups eligible/compacted/retained "
                + $"{activeTurn.EligibleGroupCount}/{activeTurn.CompactedGroupCount}/{activeTurn.RetainedGroupCount}; "
                + $"retained tokens {activeTurn.RetainedGroupTokens}; summary/pruned/generation "
                + $"{activeTurn.SummaryVersion}/{activeTurn.PrunedPriorItemCount}/"
                + $"{activeTurn.HistoryRewriteGeneration}; "
                + (activeTurn.CandidateProfileId is { } candidateProfileId
                    ? $"candidate profile {candidateProfileId:D}; "
                    : string.Empty)
                + $"backoff {activeTurn.BackoffRoundsRemaining}: {activeTurn.Rationale}\n";
    }

    private static string GetOutboundConsentPrompt(string toolId)
    {
        return toolId.ToLowerInvariant() switch
        {
            "pr_fetch" => "Fetch Pull Request contacts the selected configured PR provider using host-managed credentials when configured. PR metadata, changed files and diff content are retrieved and supplied to the model as untrusted evidence. This tool cannot post reviews or modify repositories. Grant this repository-bound consent?",
            "jira" => "Jira contacts the selected configured Jira Cloud account using a host-managed API token. The requested issue identity, summary and description are retrieved and supplied to the model as untrusted evidence. This tool cannot search, edit, comment on or transition tickets. Grant this repository-bound consent?",
            _ => "Web Search may send query text to the configured provider. Selected results may be retrieved. An exact public HTTPS URL in your current request may be contacted only if the model invokes web_request with GET; model-proposed destinations require separate inline approval. Fetched content is untrusted and supplied to the model. Grant this repository-bound consent?",
        };
    }

    private async Task EnsureCurrentUserUrlConsentAsync(
        string rawMessage,
        CancellationToken cancellationToken)
    {
        if (_toolStateManager?.IsEnabled("web_request") != true
            || !_toolStateManager.RequiresCurrentMessageUrlConsent()
            || !_toolStateManager.HasCurrentMessageUrlCandidate(rawMessage))
        {
            return;
        }

        var decision = await _surface.SelectAsync(
            "Threadsmith may send search terms to the configured provider, retrieve selected results, and contact an exact public HTTPS URL in your current request only if the model invokes web_request with GET. Model-proposed destinations require separate inline approval. Fetched content is untrusted and supplied to the model. Enable this revised repository-bound consent?",
            ["No — continue without current-message URL authority", "Yes — enable the documented one-shot route"],
            cancellationToken);
        if (decision == 1)
        {
            await _toolStateManager.GrantConsentAndEnableAsync(
                "web_request",
                retrievalDisclosureAcknowledged: true,
                currentMessageUrlDisclosureAcknowledged: true,
                cancellationToken: cancellationToken);
        }
    }

    private async Task<DirectFetchApprovalOutcome> PromptForDirectFetchApprovalAsync(
        DirectFetchApprovalRequest request,
        CancellationToken cancellationToken)
    {
        await _modalGate.WaitAsync(cancellationToken);
        try
        {
            return await DirectFetchApprovalInteraction.RequestAsync(_surface, request, cancellationToken);
        }
        finally
        {
            _modalGate.Release();
        }
    }

    private async Task<bool> ManageModelsAsync(CancellationToken cancellationToken)
    {
        if (!_activeModelSelectionAvailable)
        {
            await _surface.WriteAsync(
                "Model selection is not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return false;
        }

        var current = await _presenter.GetActiveModelSelectionAsync(cancellationToken);
        var catalog = await _presenter.ListActiveModelsAsync(cancellationToken);
        var models = catalog
            .OrderBy(entry => entry.ProviderName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Profile.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var choices = models.Select(entry => new InteractionSelectionOption(
            entry.Profile.Id.Value.ToString("D"),
            entry.Profile.Name + (entry.Profile.Id == current.Profile.Id ? " [current]" : string.Empty))
        {
            Group = entry.ProviderName,
        }).ToArray();
        var selected = await _surface.SelectAsync(
            new InteractionSelectionRequest("Models (Up/Down, Enter; Esc to cancel):", choices),
            cancellationToken);
        if (selected < 0 || selected >= models.Length)
        {
            return false;
        }

        // Apply the selected model and report reasoning fallback separately from persistence failure.
        var result = await _presenter.SelectActiveModelAsync(
            models[selected].Profile.Id,
            cancellationToken);
        var selection = result.Selection;
        await _surface.WriteAsync(
            $"Model set to {selection.Profile.Name} ({selection.ProviderId}); "
            + $"context {selection.Profile.ContextWindow:N0}; reasoning "
            + $"{selection.ReasoningLevel.Value}.\n",
            result.Persisted ? PresentationTextRole.Status : PresentationTextRole.Error,
            cancellationToken);
        if (!result.ReasoningPreserved)
        {
            var choicesText = string.Join(
                ", ",
                selection.Profile.SupportedReasoningLevels
                    .Select(level => level.Value));
            await _surface.WriteAsync(
                "The selected model does not support an equivalent reasoning level. Reasoning was set to none.\n"
                + $"Use /reasoning <level> to select one of: {choicesText}.\n",
                PresentationTextRole.Status,
                cancellationToken);
        }

        if (!result.Persisted)
        {
            await _surface.WriteAsync(
                (result.Diagnostic ?? "Repository model persistence failed.") + Environment.NewLine,
                PresentationTextRole.Error,
                cancellationToken);
        }

        return result.Changed;
    }

    private async Task ManageToolsAsync(CancellationToken cancellationToken)
    {
        if (_toolStateManager is null)
        {
            await _surface.WriteAsync(
                "Tool management is not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        if (_surface.Surface is IInteractionToggleSurface toggles)
        {
            var catalog = _toolStateManager.GetAllStates();
            if (catalog.Count == 0)
            {
                return;
            }

            await toggles.SelectTogglesAsync(
                new InteractionToggleRequest("Tools", catalog.Select(state => new InteractionToggleOption(
                    state.Id,
                    state.DisplayName,
                    ToolCategoryLabel(state.Category),
                    state.Enabled,
                    state.Essential,
                    state.AvailabilityReason ?? (state.Essential ? "Essential: locked by host policy" : state.ConsentRequired ? "Enabling requires repository consent" : null))).ToArray()),
                ApplyToolToggleAsync,
                cancellationToken);
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            var states = _toolStateManager.GetAllStates();
            string[] choices =
            [
                .. states.Select(FormatToolChoice),
                "Back",
            ];
            var selected = await _surface.SelectAsync(
                "Tools (Up/Down, Enter; Back to return):",
                choices,
                cancellationToken);
            if (selected < 0 || selected >= states.Count)
            {
                return;
            }

            var state = states[selected];
            if (state.Essential)
            {
                await _surface.WriteAsync(
                    $"{state.DisplayName} is essential and cannot be disabled.{Environment.NewLine}",
                    PresentationTextRole.Status,
                    cancellationToken);
                continue;
            }

            try
            {
                if (state.Enabled)
                {
                    await _toolStateManager.DisableAsync(state.Id, cancellationToken);
                }
                else
                {
                    if (state.ConsentRequired)
                    {
                        var confirmation = await _surface.SelectAsync(
                            GetOutboundConsentPrompt(state.Id),
                            ["No — keep disabled", "Yes — grant consent and enable"],
                            cancellationToken);
                        if (confirmation != 1)
                        {
                            continue;
                        }

                        await _toolStateManager.GrantConsentAndEnableAsync(
                            state.Id,
                            retrievalDisclosureAcknowledged: true,
                            currentMessageUrlDisclosureAcknowledged: true,
                            cancellationToken: cancellationToken);
                    }
                    else
                    {
                        await _toolStateManager.EnableAsync(state.Id, cancellationToken);
                    }
                }

                await _surface.WriteAsync(
                    $"{state.DisplayName} {(state.Enabled ? "disabled" : "enabled")}.{Environment.NewLine}",
                    PresentationTextRole.Status,
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await _surface.WriteAsync(
                    $"Tool availability update failed: {exception.Message}{Environment.NewLine}",
                    PresentationTextRole.Error,
                    cancellationToken);
            }
        }
    }

    private async Task HandleCodeExploreOutputCommandAsync(
        SessionId sessionId,
        string argument,
        CancellationToken cancellationToken)
    {
        if (!CodeExploreOutputOptions.TryParseOutputFormat(argument, out var outputFormat))
        {
            await _surface.WriteAsync(
                "Usage: /code_explore_output {structured|markdown}\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var snapshot = await _presenter.SetCodeExploreOutputFormatAsync(
            sessionId,
            outputFormat,
            cancellationToken);
        await _surface.WriteAsync(
            $"code_explore output format is {snapshot.OutputFormat.ToString().ToLowerInvariant()} for this session.\n",
            PresentationTextRole.Status,
            cancellationToken);
    }

    private async Task HandleCodeExploreInspectCommandAsync(
        SessionId sessionId,
        string argument,
        CancellationToken cancellationToken)
    {
        bool inspect;
        if (string.Equals(argument, "on", StringComparison.OrdinalIgnoreCase))
        {
            inspect = true;
        }
        else if (string.Equals(argument, "off", StringComparison.OrdinalIgnoreCase))
        {
            inspect = false;
        }
        else
        {
            await _surface.WriteAsync(
                "Usage: /code_explore_inspect {on|off}\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var snapshot = await _presenter.SetCodeExploreOutputInspectionAsync(
            sessionId,
            inspect,
            cancellationToken);
        await _surface.WriteAsync(
            $"code_explore output inspection is {(snapshot.InspectCodeExploreOutput ? "on" : "off")} for this session.\n",
            PresentationTextRole.Status,
            cancellationToken);
    }

    private async Task<bool> HandleGoalCommandAsync(SessionId sessionId, string argument, CancellationToken cancellationToken)
    {
        var command = GoalCommandParser.Parse(sessionId, argument);
        if (command is null)
        {
            await _surface.WriteAsync($"Usage: {GoalCommandParser.Usage}\n", PresentationTextRole.Warning, cancellationToken);
            return false;
        }

        try
        {
            var result = await _presenter.ManageGoalAsync(command, cancellationToken);
            var status = result.DisplayText is { } text
                ? $"Current goal: {text}"
                : result.WasCancelled ? "Goal cancelled." : "No active goal.";
            await _surface.WriteAsync(status + "\n", PresentationTextRole.Status, cancellationToken);
            return command.Action == SessionGoalAction.Set;
        }
        catch (InvalidOperationException exception)
        {
            await _surface.WriteAsync(FormatStatusError(exception) + "\n", PresentationTextRole.Error, cancellationToken);
            return false;
        }
    }

    private static bool TryGetCommandArgument(
        string commandText,
        string command,
        out string argument)
    {
        if (string.Equals(commandText, command, StringComparison.OrdinalIgnoreCase))
        {
            argument = string.Empty;
            return true;
        }

        if (commandText.StartsWith(command, StringComparison.OrdinalIgnoreCase)
            && commandText.Length > command.Length
            && char.IsWhiteSpace(commandText[command.Length]))
        {
            argument = commandText[command.Length..].Trim();
            return true;
        }

        argument = string.Empty;
        return false;
    }

    private readonly record struct SemanticActivityKey(RunId RunId, SemanticCheckId SemanticCheckId);

    private static string FormatActiveSemanticCheckLabel(SemanticCheckStarted started)
    {
        ArgumentNullException.ThrowIfNull(started);
        return $"{InteractionPresentationFormatter.GetSemanticCheckCaption(started.CheckName)}: {InteractionPresentationFormatter.GetSemanticCheckTitle(started.Phase, started.CheckName)}";
    }

    private static bool TryGetLatestSemanticActivity(
        IReadOnlyDictionary<SemanticActivityKey, (InteractionActivity Activity, Guid? EffectId)> activitiesByKey,
        IReadOnlyList<SemanticActivityKey> activityOrder,
        IReadOnlySet<Guid> handedOffEffects,
        out SemanticActivityKey key,
        out InteractionActivity? activity)
    {
        for (var index = activityOrder.Count - 1; index >= 0; index--)
        {
            var candidate = activityOrder[index];
            if (activitiesByKey.TryGetValue(candidate, out var state)
                && (state.EffectId is not { } effectId || !handedOffEffects.Contains(effectId)))
            {
                activity = state.Activity;
                key = candidate;
                return true;
            }
        }

        key = default;
        activity = null;
        return false;
    }

    private static void RemoveSemanticActivitiesForRun(
        IDictionary<SemanticActivityKey, (InteractionActivity Activity, Guid? EffectId)> activitiesByKey,
        IList<SemanticActivityKey> activityOrder,
        RunId runId)
    {
        for (var index = activityOrder.Count - 1; index >= 0; index--)
        {
            var key = activityOrder[index];
            if (key.RunId == runId)
            {
                activityOrder.RemoveAt(index);
                activitiesByKey.Remove(key);
            }
        }
    }

    private static InteractionSelectionOption FormatSessionChoice(SessionCatalogEntry entry, SessionId activeSessionId)
    {
        var current = entry.SessionId == activeSessionId ? " (current)" : string.Empty;
        var clone = entry.CloneSourceSessionId is null ? string.Empty : " (clone)";
        var preview = string.IsNullOrWhiteSpace(entry.Preview) ? "no visible messages" : entry.Preview;
        var model = entry.ModelSelection is null
            ? "unknown model"
            : $"{entry.ModelSelection.ProviderId}/{entry.ModelSelection.ProfileId.Value:D} ({entry.ModelSelection.ReasoningLevel.ToLowerInvariant()})";
        var id = entry.SessionId.Value.ToString("D");
        return new InteractionSelectionOption(id, $"{entry.State}{current}{clone} · {entry.UpdatedAt:u} · {id}\nPreview: {preview}")
        {
            Details = $"Model: {model}",
        };
    }

    private static string FormatToolChoice(ToolStateEntry state)
    {
        var availability = state.Enabled
            ? state.ConsentRequired ? "enabled with user consent" : "enabled"
            : state.ConsentRequired ? "consent required" : "disabled";
        var essential = state.Essential ? " (essential)" : string.Empty;
        return $"[{availability}] {state.DisplayName} ({state.Id}) — {state.Category} — {state.Source}{essential}";
    }

    private async Task HandleMcpCommandAsync(
        InteractionController controller,
        string commandText,
        CancellationToken cancellationToken)
    {
        var argumentsText = commandText.Length == 4 ? string.Empty : commandText[4..].Trim();
        var parsedParts = SplitMcpArguments(argumentsText);
        if (parsedParts is null)
        {
            await _surface.WriteAsync(
                "MCP arguments contain an unmatched quote.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var parts = parsedParts;
        var actionText = parts.Length == 0 ? "list" : parts[0].ToLowerInvariant();
        McpManagementAction? action = actionText switch
        {
            "list" => McpManagementAction.List,
            "inspect" => McpManagementAction.Inspect,
            "connect" => McpManagementAction.Connect,
            "disconnect" => McpManagementAction.Disconnect,
            "reconnect" => McpManagementAction.Reconnect,
            "capabilities" => McpManagementAction.ListCapabilities,
            "capability" => McpManagementAction.InspectCapability,
            "enable" => McpManagementAction.EnableTool,
            "disable" => McpManagementAction.DisableTool,
            "resource" when parts.ElementAtOrDefault(1)?.Equals("read", StringComparison.OrdinalIgnoreCase) is true
                => McpManagementAction.ReadResource,
            "prompt" when parts.ElementAtOrDefault(1)?.Equals("get", StringComparison.OrdinalIgnoreCase) is true
                => McpManagementAction.GetPrompt,
            "auth" => McpManagementAction.Authenticate,
            "logout" => McpManagementAction.Logout,
            "revoke" => McpManagementAction.Revoke,
            "switch-account" => McpManagementAction.SwitchAccount,
            "diagnose" => McpManagementAction.Diagnose,
            _ => null,
        };
        if (action is null)
        {
            await _surface.WriteAsync(
                "Usage: /mcp [list|inspect|connect|disconnect|reconnect|capabilities|capability|enable|disable|resource read|prompt get|auth|logout|revoke|switch-account|diagnose] [profile] [capability] [key=value ...]\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        if (action == McpManagementAction.List && _surface.Surface is IInteractionToggleSurface connectionToggles)
        {
            if (parts.Length > 1)
            {
                await _surface.WriteAsync("Usage: /mcp [list]\n", PresentationTextRole.Error, cancellationToken);
                return;
            }

            var catalog = await controller.ManageMcpAsync(new McpManagementRequest { Action = McpManagementAction.List }, cancellationToken);
            if (catalog.Succeeded && catalog.Profiles.Count > 0)
            {
                await ManageMcpConnectionTogglesAsync(controller, connectionToggles, catalog.Profiles, cancellationToken);
            }
            else
            {
                await _surface.WriteAsync(FormatMcpResult(catalog), catalog.Succeeded ? PresentationTextRole.Status : PresentationTextRole.Error, cancellationToken);
            }

            return;
        }

        // Resolve exact profile and capability identities before constructing the management request.
        var profileIndex = action is McpManagementAction.ReadResource or McpManagementAction.GetPrompt ? 2 : 1;
        var profileId = parts.ElementAtOrDefault(profileIndex);
        if (action != McpManagementAction.List && string.IsNullOrWhiteSpace(profileId))
        {
            profileId = await SelectMcpProfileAsync(controller, cancellationToken);
            if (profileId is null)
            {
                return;
            }
        }

        var requiresCapability = action is McpManagementAction.InspectCapability
            or McpManagementAction.EnableTool
            or McpManagementAction.DisableTool
            or McpManagementAction.ReadResource
            or McpManagementAction.GetPrompt;
        var capabilityIndex = profileIndex + 1;
        McpManagedCapabilityKind? capabilityKind = null;
        if (action == McpManagementAction.ListCapabilities
            && parts.ElementAtOrDefault(capabilityIndex) is { } kindText)
        {
            capabilityKind = ParseMcpCapabilityKind(kindText);
            if (capabilityKind is null)
            {
                await _surface.WriteAsync(
                    $"Unknown MCP capability kind '{kindText}'.\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }
        }

        var capabilityId = requiresCapability ? parts.ElementAtOrDefault(capabilityIndex) : null;
        if (requiresCapability && string.IsNullOrWhiteSpace(capabilityId))
        {
            McpManagedCapabilityKind? kind = action switch
            {
                McpManagementAction.EnableTool or McpManagementAction.DisableTool => McpManagedCapabilityKind.Tool,
                McpManagementAction.ReadResource => null,
                McpManagementAction.GetPrompt => McpManagedCapabilityKind.Prompt,
                _ => null,
            };
            var exactProfileId = profileId
                ?? throw new InvalidOperationException("An exact MCP profile is required for capability selection.");
            capabilityId = await SelectMcpCapabilityAsync(
                controller,
                exactProfileId,
                kind,
                action == McpManagementAction.ReadResource,
                cancellationToken);
            if (capabilityId is null)
            {
                return;
            }
        }

        // Confirm identity-changing actions against the inspected profile's endpoint identity.
        var confirmed = false;
        const bool allowLocalCleanup = false;
        var revokeBeforeSwitch = false;
        if (action is McpManagementAction.Logout
            or McpManagementAction.Revoke
            or McpManagementAction.SwitchAccount)
        {
            var profileResult = await controller.ManageMcpAsync(
                new McpManagementRequest
                {
                    Action = McpManagementAction.Inspect,
                    ProfileId = profileId,
                },
                cancellationToken);
            if (!profileResult.Succeeded || profileResult.Profile is null)
            {
                await _surface.WriteAsync(
                    FormatMcpResult(profileResult),
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }

            var identity = profileResult.Profile.Summary.EndpointIdentity;
            if (action == McpManagementAction.SwitchAccount)
            {
                var switchMode = await _surface.SelectAsync(
                    $"Replace the MCP identity for '{profileId}' ({identity})",
                    ["Local logout, then authenticate", "Remote revoke, then authenticate", "Cancel"],
                    cancellationToken);
                if (switchMode is < 0 or 2)
                {
                    return;
                }

                revokeBeforeSwitch = switchMode == 1;
            }
            else
            {
                var confirmation = await _surface.SelectAsync(
                    $"Confirm {action} for MCP profile '{profileId}' ({identity})",
                    ["Confirm exact profile", "Cancel"],
                    cancellationToken);
                if (confirmation != 0)
                {
                    return;
                }
            }

            confirmed = true;
        }

        // Admit trailing arguments only for resource reads and prompt retrieval, rejecting duplicate keys.
        var argumentStart = action == McpManagementAction.ListCapabilities && capabilityKind is not null
            ? capabilityIndex + 1
            : requiresCapability ? capabilityIndex + 1 : profileIndex + 1;
        if (action is not (McpManagementAction.ReadResource or McpManagementAction.GetPrompt)
            && parts.Length > argumentStart)
        {
            await _surface.WriteAsync(
                "This MCP action does not accept additional arguments.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var argument in parts.Skip(argumentStart))
        {
            var pair = argument.Split('=', 2);
            if (pair.Length != 2 || string.IsNullOrWhiteSpace(pair[0]))
            {
                await _surface.WriteAsync(
                    "MCP resource and prompt arguments must use exact key=value syntax.\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }

            if (!arguments.TryAdd(pair[0], pair[1]))
            {
                await _surface.WriteAsync(
                    $"MCP argument '{pair[0]}' was supplied more than once.\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }
        }

        await _surface.WriteAsync(
            $"MCP: {action.Value} {profileId ?? "all"}\n",
            PresentationTextRole.Status,
            cancellationToken);
        var result = await controller.ManageMcpAsync(
            new McpManagementRequest
            {
                Action = action.Value,
                ProfileId = profileId,
                CapabilityId = capabilityId,
                CapabilityKind = capabilityKind,
                Arguments = arguments,
                Confirmed = confirmed,
                AllowLocalCleanupAfterUnconfirmedRevocation = allowLocalCleanup,
                RevokeCurrentIdentityBeforeSwitch = revokeBeforeSwitch,
            },
            cancellationToken);
        if (action is McpManagementAction.Revoke or McpManagementAction.SwitchAccount
            && result.FailureKind == McpManagementFailureKind.RemoteRevocationUnconfirmed)
        {
            var cleanup = await _surface.SelectAsync(
                "Remote revocation is unconfirmed",
                ["Keep local identity and retry later", "Clear local identity only"],
                cancellationToken);
            if (cleanup == 1)
            {
                result = await controller.ManageMcpAsync(
                    new McpManagementRequest
                    {
                        Action = action.Value,
                        ProfileId = profileId,
                        Confirmed = true,
                        AllowLocalCleanupAfterUnconfirmedRevocation = true,
                        RevokeCurrentIdentityBeforeSwitch = action == McpManagementAction.SwitchAccount,
                    },
                    cancellationToken);
            }
        }

        if (action == McpManagementAction.ListCapabilities && profileId is not null
            && _surface.Surface is IInteractionToggleSurface toggles
            && result.Capabilities.Any(capability => capability.Enabled is not null))
        {
            await ManageMcpTogglesAsync(controller, toggles, profileId, result.Capabilities, cancellationToken);
            return;
        }

        await _surface.WriteAsync(
            FormatMcpResult(result),
            result.Succeeded ? PresentationTextRole.Status : PresentationTextRole.Error,
            cancellationToken);
    }

    private async Task<string?> SelectMcpProfileAsync(
        InteractionController controller,
        CancellationToken cancellationToken)
    {
        var result = await controller.ManageMcpAsync(
            new McpManagementRequest { Action = McpManagementAction.List },
            cancellationToken);
        if (result.Profiles.Count == 0)
        {
            await _surface.WriteAsync("No trusted MCP profiles are configured.\n", PresentationTextRole.Status, cancellationToken);
            return null;
        }

        var selected = await _surface.SelectAsync(
            "Select MCP profile",
            [.. result.Profiles.Select(profile =>
                $"{profile.DisplayName} ({profile.ProfileId}) — {profile.State}; {profile.Transport}; {profile.EndpointIdentity}")],
            cancellationToken);
        return selected >= 0 && selected < result.Profiles.Count ? result.Profiles[selected].ProfileId : null;
    }

    private async Task<string?> SelectMcpCapabilityAsync(
        InteractionController controller,
        string profileId,
        McpManagedCapabilityKind? kind,
        bool resourcesOnly,
        CancellationToken cancellationToken)
    {
        var result = await controller.ManageMcpAsync(
            new McpManagementRequest
            {
                Action = McpManagementAction.ListCapabilities,
                ProfileId = profileId,
                CapabilityKind = kind,
            },
            cancellationToken);
        McpCapabilityDescriptor[] capabilities =
        [
            .. result.Capabilities.Where(capability => !resourcesOnly
                || capability.Kind is McpManagedCapabilityKind.Resource or McpManagedCapabilityKind.ResourceTemplate),
        ];
        if (capabilities.Length == 0)
        {
            await _surface.WriteAsync("No matching active MCP capabilities. Connect the profile first.\n", PresentationTextRole.Status, cancellationToken);
            return null;
        }

        var selected = await _surface.SelectAsync(
            "Select MCP capability",
            [.. capabilities.Select(capability =>
                $"{capability.Name} ({capability.CapabilityId}) — {capability.Kind}"
                + (capability.Enabled is null ? string.Empty : capability.Enabled.Value ? "; enabled" : "; disabled"))],
            cancellationToken);
        return selected >= 0 && selected < capabilities.Length ? capabilities[selected].CapabilityId : null;
    }

    private static string[]? SplitMcpArguments(string value)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }
                else if (character == '\\' && index + 1 < value.Length
                    && value[index + 1] is '\\' or '\'' or '"')
                {
                    current.Append(value[++index]);
                }
                else
                {
                    current.Append(character);
                }

                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
            }
            else if (char.IsWhiteSpace(character))
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(character);
            }
        }

        if (quote != '\0')
        {
            return null;
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        return [.. parts];
    }

    private static McpManagedCapabilityKind? ParseMcpCapabilityKind(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "tool" or "tools" => McpManagedCapabilityKind.Tool,
            "resource" or "resources" => McpManagedCapabilityKind.Resource,
            "resource-template" or "resource-templates" => McpManagedCapabilityKind.ResourceTemplate,
            "prompt" or "prompts" => McpManagedCapabilityKind.Prompt,
            _ => null,
        };
    }

    private string FormatMcpResult(McpManagementResult result)
    {
        var output = new StringBuilder();
        output.AppendLine(result.Message);
        if (_displayOptions.ShowOperationDurations && result.DurationMilliseconds is { } duration)
        {
            output.AppendLine($"Operation duration: {duration} ms");
        }

        foreach (var profile in result.Profiles)
        {
            output.AppendLine(
                $"[{profile.State}] {profile.DisplayName} ({profile.ProfileId}) — {profile.Transport}; "
                + $"{profile.EndpointIdentity}; auth {profile.AuthenticationState}; generation {profile.Generation}; "
                + $"capabilities {profile.CapabilityCounts.Values.Sum()}; enabled tools {profile.EnabledToolCount}");
        }

        if (result.Profile is { } detail)
        {
            var profile = detail.Summary;
            output.AppendLine($"Profile: {profile.DisplayName} ({profile.ProfileId})");
            output.AppendLine($"State: {profile.State}; eligible: {profile.Eligible}; source: {profile.ConfigurationSource}");
            output.AppendLine($"Endpoint: {profile.EndpointIdentity}; auth: {profile.AuthenticationState}");
            output.AppendLine(
                $"Timeouts ms: startup {detail.StartupTimeoutMilliseconds}; request {detail.RequestTimeoutMilliseconds}; drain {detail.DrainKillTimeoutMilliseconds}");
            foreach (var latency in detail.Latencies)
            {
                output.AppendLine(
                    $"Latency {latency.Measurement}: count {latency.SampleCount}; min {latency.MinimumMilliseconds?.ToString() ?? "--"}; "
                    + $"max {latency.MaximumMilliseconds?.ToString() ?? "--"}; mean {latency.MeanMilliseconds?.ToString("F1") ?? "--"} ms");
            }
        }

        foreach (var capability in result.Capabilities)
        {
            output.AppendLine(
                $"[{capability.Kind}] {capability.Name} ({capability.CapabilityId}) — digest {capability.Digest}"
                + (capability.Enabled is null ? string.Empty : capability.Enabled.Value ? "; enabled" : "; disabled"));
            if (!string.IsNullOrWhiteSpace(capability.Description))
            {
                output.AppendLine($"  {capability.Description}");
            }

            if (!string.IsNullOrWhiteSpace(capability.ResourceIdentity))
            {
                output.AppendLine($"  Resource: {capability.ResourceIdentity}; MIME: {capability.MimeType ?? "unknown"}");
            }

            foreach (var argument in capability.Arguments)
            {
                output.AppendLine($"  Argument {argument.Name}{(argument.Required ? " (required)" : string.Empty)}: {argument.Description}");
            }

            if (!string.IsNullOrWhiteSpace(capability.InputSchemaJson))
            {
                output.AppendLine($"  Input schema: {capability.InputSchemaJson}");
            }
        }

        foreach (var item in result.Content)
        {
            output.AppendLine($"[UNTRUSTED MCP {item.Label}; {item.MimeType ?? "text"}{(item.IsTruncated ? "; truncated" : string.Empty)}]");
            output.AppendLine(item.Text);
        }

        if (result.IsTruncated && result.Content.All(item => !item.IsTruncated))
        {
            output.AppendLine("[UNTRUSTED MCP content truncated by host bounds]");
        }

        foreach (var check in result.Diagnostics)
        {
            output.AppendLine(
                $"[{(check.Succeeded ? "pass" : "fail")}] {check.Name}: {check.Detail}"
                + (check.DurationMilliseconds is null ? string.Empty : $" ({check.DurationMilliseconds} ms)"));
        }

        return output.ToString();
    }

    private async Task HandleHooksCommandAsync(
        InteractionController controller,
        string? repositoryIdentity,
        string commandText,
        CancellationToken cancellationToken)
    {
        var arguments = commandText.Length == 6 ? string.Empty : commandText[6..].Trim();
        var parts = arguments.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var action = parts.Length == 0 ? "list" : parts[0].ToLowerInvariant();
        var id = parts.Length == 2 ? parts[1] : null;
        try
        {
            if (action == "list")
            {
                var handlers = await controller.ListHooksAsync(cancellationToken);
                if (handlers.Count > 0 && _surface.Surface is IInteractionToggleSurface toggles)
                {
                    await ManageHookTogglesAsync(controller, toggles, handlers, cancellationToken);
                    return;
                }

                var output = handlers.Count == 0
                    ? "No lifecycle hooks are configured.\n"
                    : string.Join(
                        Environment.NewLine,
                        handlers.Select(handler =>
                            $"[{(handler.Enabled ? "enabled" : "disabled")}] {handler.Identity.Id.Value} "
                            + $"({handler.Scope}; {handler.AdapterKind}; {string.Join(',', handler.HookPoints)})"))
                        + Environment.NewLine;
                await _surface.WriteAsync(output, PresentationTextRole.Status, cancellationToken);
                return;
            }

            if (action == "audit")
            {
                HookHandlerId? handlerId = string.IsNullOrWhiteSpace(id) ? null : new HookHandlerId(id);
                var records = await controller.QueryHookAuditAsync(
                    repositoryIdentity,
                    handlerId,
                    cancellationToken: cancellationToken);
                var output = records.Count == 0
                    ? "No lifecycle-hook audit records matched.\n"
                    : string.Join(
                        Environment.NewLine,
                        records.Select(record =>
                            $"{record.RecordedAt:O} {record.HookPoint} {record.HandlerIdentity.Id.Value}: "
                            + $"{record.Status}/{record.Decision} {record.Code}"))
                        + Environment.NewLine;
                await _surface.WriteAsync(output, PresentationTextRole.Status, cancellationToken);
                return;
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                await _surface.WriteAsync(
                    "Usage: /hooks [list|inspect <id>|enable <id>|disable <id>|test <id>|approve <id>|revoke <id>|audit [id]]\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }

            var selectedId = new HookHandlerId(id);
            var descriptor = await controller.InspectHookAsync(selectedId, cancellationToken);
            if (descriptor is null)
            {
                await _surface.WriteAsync($"Hook '{id}' was not found.\n", PresentationTextRole.Error, cancellationToken);
                return;
            }

            switch (action)
            {
                case "inspect":
                    await _surface.WriteAsync(
                        $"Hook: {descriptor.Identity.Id.Value}@{descriptor.Identity.Version}\n"
                        + $"Scope: {descriptor.Scope}\nAdapter: {descriptor.AdapterKind}\nTarget: {descriptor.Target}\n"
                        + $"Enabled: {descriptor.Enabled}\nPoints: {string.Join(", ", descriptor.HookPoints)}\n"
                        + $"Digest: {descriptor.Identity.ConfigurationDigest.Value}\n",
                        PresentationTextRole.Status,
                        cancellationToken);
                    break;
                case "enable":
                case "disable":
                    var enabled = action == "enable";
                    var changed = await controller.SetHookEnabledAsync(selectedId, enabled, cancellationToken);
                    await _surface.WriteAsync(
                        changed ? $"Hook '{id}' {(enabled ? "enabled" : "disabled")}.\n" : $"Hook '{id}' was not changed.\n",
                        changed ? PresentationTextRole.Status : PresentationTextRole.Error,
                        cancellationToken);
                    break;
                case "test":
                    var result = await controller.TestHookAsync(
                        selectedId,
                        repositoryIdentity,
                        cancellationToken);
                    await _surface.WriteAsync(
                        $"Hook '{id}' test: {result.Decision}; {result.AuditRecords.Count} invocation(s).\n",
                        PresentationTextRole.Status,
                        cancellationToken);
                    break;
                case "approve":
                    if (descriptor.Scope != HookHandlerScope.Repository || repositoryIdentity is null)
                    {
                        await _surface.WriteAsync(
                            "Approval requires an open repository and a repository-scoped hook.\n",
                            PresentationTextRole.Error,
                            cancellationToken);
                        break;
                    }

                    var approved = await controller.ApproveRepositoryHookAsync(
                        new HookRepositoryApproval
                        {
                            RepositoryIdentity = repositoryIdentity,
                            HandlerIdentity = descriptor.Identity,
                            Target = descriptor.Target,
                            HookPoints = descriptor.HookPoints,
                            SecretReferences = descriptor.SecretReferences,
                            ApprovedAt = DateTimeOffset.UtcNow,
                        },
                        cancellationToken);
                    await _surface.WriteAsync(
                        approved ? $"Hook '{id}' approved for this repository.\n" : $"Hook '{id}' approval was rejected.\n",
                        approved ? PresentationTextRole.Status : PresentationTextRole.Error,
                        cancellationToken);
                    break;
                case "revoke":
                    if (repositoryIdentity is null)
                    {
                        await _surface.WriteAsync("Revocation requires an open repository.\n", PresentationTextRole.Error, cancellationToken);
                        break;
                    }

                    _ = await controller.RevokeRepositoryHookAsync(repositoryIdentity, selectedId, cancellationToken);
                    await _surface.WriteAsync($"Hook '{id}' approval revoked.\n", PresentationTextRole.Status, cancellationToken);
                    break;
                default:
                    await _surface.WriteAsync("Unknown /hooks action. Enter /help for commands.\n", PresentationTextRole.Error, cancellationToken);
                    break;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await _surface.WriteAsync(
                $"Lifecycle-hook command failed: {exception.Message}{Environment.NewLine}",
                PresentationTextRole.Error,
                cancellationToken);
        }
    }

    private async Task HandleToolStatisticsCommandAsync(SessionId sessionId, string? repositoryPath, string argument, CancellationToken cancellationToken)
    {
        if (argument.Length > 0 && !string.Equals(argument, "reset", StringComparison.OrdinalIgnoreCase))
        {
            await _surface.WriteAsync("Usage: /toolstats [reset]\n", PresentationTextRole.Warning, cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            await _surface.WriteAsync("Tool statistics require an open repository.\n", PresentationTextRole.Error, cancellationToken);
            return;
        }

        var identity = RepositoryIdentity.Create(repositoryPath);
        try
        {
            if (argument.Length > 0)
            {
                var refreshed = await _presenter.ResetToolStatisticsAsync(sessionId, identity, cancellationToken);
                await _surface.WriteAsync("Tool statistics reset committed. Later completions can appear below.\n" + ToolStatisticsFormatter.Format(refreshed), PresentationTextRole.Status, cancellationToken);
            }
            else if (_surface.Surface is IToolStatisticsSurface statisticsSurface)
            {
                await statisticsSurface.ShowToolStatisticsAsync(
                    token => _presenter.ListToolStatisticsAsync(sessionId, identity, token),
                    token => _presenter.ResetToolStatisticsAsync(sessionId, identity, token),
                    cancellationToken);
            }
            else
            {
                var snapshot = await _presenter.ListToolStatisticsAsync(sessionId, identity, cancellationToken);
                await _surface.WriteAsync(ToolStatisticsFormatter.Format(snapshot), PresentationTextRole.Status, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await _surface.WriteAsync($"Tool statistics request failed; no successful reset or exact snapshot is confirmed: {exception.Message}\n", PresentationTextRole.Error, cancellationToken);
        }
    }

    private async Task HandleMemoryCommandAsync(
        SessionId sessionId,
        string? repositoryPath,
        string commandText,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            await _surface.WriteAsync(
                "Repository memory requires an open repository.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var repositoryIdentity = RepositoryIdentity.Create(repositoryPath);
        var argument = commandText.Length == 7 ? "list" : commandText[7..].Trim();
        var separator = argument.IndexOf(' ');
        var operation = separator < 0 ? argument : argument[..separator];
        var remainder = separator < 0 ? string.Empty : argument[(separator + 1)..].Trim();
        try
        {
            switch (operation.ToLowerInvariant())
            {
                case "remember":
                    var rememberText = remainder.StartsWith("repo ", StringComparison.OrdinalIgnoreCase)
                        ? remainder[5..].Trim()
                        : remainder;
                    var rememberOptions = ParseMemoryWriteOptions(rememberText);
                    if (rememberOptions.ExpectedRevision is not null)
                    {
                        throw new ArgumentException("expected-revision is valid only for update.");
                    }

                    var remembered = await _presenter.RememberRepositoryMemoryAsync(
                        new RememberRepositoryMemoryCommand(sessionId, repositoryIdentity, rememberOptions.Text, rememberOptions.MemoryType)
                        {
                            Kind = rememberOptions.Kind,
                            Concepts = rememberOptions.Concepts,
                            ConfirmDistinctFrom = rememberOptions.Confirmations,
                        },
                        cancellationToken);
                    if (remembered.Outcome == "reconciliationRequired")
                    {
                        var candidates = string.Concat(remembered.Entries.Take(20).Select(item =>
                            $"  {item.Id.Value:D}@{item.Revision}: {(item.Text.Length > 2000 ? item.Text[..2000] + " [excerpt; inspect full memory]" : item.Text)}\n"));
                        await _surface.WriteAsync(
                            $"Memory was not added. Related memories (showing {Math.Min(20, remembered.Entries.Count)} of {remembered.Entries.Count}):\n" + candidates
                            + $"The comparison window omitted {remembered.SearchDetails?.CandidateWindowOmissions ?? 0} discovered candidates; this is not exhaustive duplicate detection.\n"
                            + "Update an existing ID using --expected-revision <revision>, or retry remember with --confirm-distinct-from <id>@<revision> for each distinct candidate.\n",
                            PresentationTextRole.Warning,
                            cancellationToken);
                        return;
                    }

                    await _surface.WriteAsync(
                        remembered.Outcome == "added"
                            ? $"Remembered repository memory {remembered.Id?.Value:D}.\n"
                            : $"Repository memory {remembered.Outcome}: {remembered.Id}.\n",
                        remembered.Entry is null ? PresentationTextRole.Warning : PresentationTextRole.Status,
                        cancellationToken);
                    if (remembered.Outcome == "added")
                    {
                        await WriteStandingPreferenceWarningAsync(sessionId, repositoryIdentity, cancellationToken);
                    }

                    return;

                case "list":
                    if (remainder.Length > 0 && !string.Equals(remainder, "repo", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Memory category and validity filters have been retired. Use /memory list.");
                    }

                    var listed = await _presenter.ListRepositoryMemoryAsync(
                        sessionId,
                        repositoryIdentity,
                        cancellationToken);
                    if (_surface.Surface is IRepositoryMemoryListSurface memorySurface)
                    {
                        async Task<RepositoryMemoryListSnapshot> RefreshMemoriesAsync(CancellationToken token)
                        {
                            var refreshed = await _presenter.ListRepositoryMemoryAsync(sessionId, repositoryIdentity, token);
                            return new RepositoryMemoryListSnapshot(
                                refreshed.Entries.Select(entry => new RepositoryMemoryListItem(entry.Id, entry.Text, entry.Origin, entry.MemoryType, entry.Ownership) { Revision = entry.Revision }).ToArray(),
                                refreshed.Warnings.ToArray());
                        }

                        await memorySurface.ManageRepositoryMemoriesAsync(
                            new RepositoryMemoryListSnapshot(
                                listed.Entries.Select(item => new RepositoryMemoryListItem(item.Id, item.Text, item.Origin, item.MemoryType, item.Ownership) { Revision = item.Revision }).ToArray(),
                                listed.Warnings.ToArray()),
                            async (item, text, token) =>
                            {
                                if (text is null)
                                {
                                    await _presenter.ForgetRepositoryMemoryAsync(sessionId, repositoryIdentity, item.Id, token);
                                }
                                else
                                {
                                    await _presenter.UpdateRepositoryMemoryAsync(
                                        new UpdateRepositoryMemoryCommand(sessionId, repositoryIdentity, item.Id, text) { ExpectedRevision = item.Revision },
                                        token);
                                }

                                return await RefreshMemoriesAsync(token);
                            },
                            async (type, ownership, text, token) =>
                            {
                                var result = await _presenter.RememberRepositoryMemoryAsync(
                                    new RememberRepositoryMemoryCommand(sessionId, repositoryIdentity, text, type) { Ownership = ownership },
                                    token);
                                if (result.Outcome is not ("added" or "duplicate"))
                                {
                                    throw new InvalidOperationException(result.Outcome == "reconciliationRequired"
                                        ? "Memory was not added because related memories need reconciliation. Review or edit the existing memories before retrying."
                                        : $"Memory was not added: {result.Outcome}.");
                                }

                                return await RefreshMemoriesAsync(token);
                            },
                            cancellationToken);
                    }
                    else
                    {
                        await _surface.WriteAsync(
                            FormatRepositoryMemorySnapshot(listed),
                            PresentationTextRole.Status,
                            cancellationToken);
                    }

                    return;

                case "inspect":
                    if (!TryParseRepositoryMemoryId(remainder, out var inspectId))
                    {
                        await _surface.WriteAsync(
                            "Usage: /memory inspect <memory-id>\n",
                            PresentationTextRole.Warning,
                            cancellationToken);
                        return;
                    }

                    var inspected = await _presenter.InspectRepositoryMemoryAsync(
                        sessionId,
                        repositoryIdentity,
                        inspectId,
                        cancellationToken);
                    await _surface.WriteAsync(
                        inspected is null ? "Repository memory item was not found.\n" : FormatRepositoryMemoryItem(inspected),
                        inspected is null ? PresentationTextRole.Warning : PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "update":
                case "supersede":
                    var supersedeSeparator = remainder.IndexOf(' ');
                    if (supersedeSeparator < 0 || !TryParseRepositoryMemoryId(remainder[..supersedeSeparator], out var supersedeId))
                    {
                        throw new ArgumentException("Use /memory update <id> [--expected-revision <revision>] [--type standingPreference|situational] <text>.");
                    }

                    var replacementOptions = ParseMemoryWriteOptions(remainder[(supersedeSeparator + 1)..].Trim());
                    if (replacementOptions.Confirmations.Count > 0)
                    {
                        throw new ArgumentException("Distinctness confirmation is valid only for remember.");
                    }

                    var replacement = await _presenter.UpdateRepositoryMemoryAsync(
                        new UpdateRepositoryMemoryCommand(sessionId, repositoryIdentity, supersedeId, replacementOptions.Text, replacementOptions.MemoryType)
                        {
                            ExpectedRevision = replacementOptions.ExpectedRevision,
                            Kind = replacementOptions.Kind,
                            Concepts = replacementOptions.Concepts,
                        },
                        cancellationToken);
                    await _surface.WriteAsync(
                        $"Updated repository memory {replacement.Id.Value:D}.\n",
                        PresentationTextRole.Status,
                        cancellationToken);
                    if (replacementOptions.MemoryType == RepositoryMemoryType.StandingPreference)
                    {
                        await WriteStandingPreferenceWarningAsync(sessionId, repositoryIdentity, cancellationToken);
                    }

                    return;

                case "forget":
                    if (!TryParseRepositoryMemoryId(remainder, out var forgetId))
                    {
                        await _surface.WriteAsync(
                            "Usage: /memory forget <memory-id>\n",
                            PresentationTextRole.Warning,
                            cancellationToken);
                        return;
                    }

                    var forgotten = await _presenter.ForgetRepositoryMemoryAsync(
                        sessionId,
                        repositoryIdentity,
                        forgetId,
                        cancellationToken);
                    await _surface.WriteAsync(
                        forgotten ? "Repository memory item forgotten.\n" : "Repository memory item was not found.\n",
                        forgotten ? PresentationTextRole.Status : PresentationTextRole.Warning,
                        cancellationToken);
                    return;

                case "validate":
                    throw new InvalidOperationException("Memory validation has been retired. Use /memory inspect <id> and /memory update <id> <text> to correct an entry.");

                default:
                    await _surface.WriteAsync(
                        "Usage: /memory [remember [--type standingPreference|situational] <text>|list|inspect <id>|update <id> [--type standingPreference|situational] <text>|forget <id>]\n",
                        PresentationTextRole.Warning,
                        cancellationToken);
                    return;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await _surface.WriteAsync(
                $"Repository-memory command failed: {exception.Message}{Environment.NewLine}",
                PresentationTextRole.Error,
                cancellationToken);
        }
    }

    private async Task HandleContextCommandAsync(
        InteractionController controller,
        string commandText,
        CancellationToken cancellationToken)
    {
        if (controller.SessionId is not { } sessionId)
        {
            await _surface.WriteAsync("No active session.\n", PresentationTextRole.Status, cancellationToken);
            return;
        }

        var argument = commandText.Length == 8 ? "mode" : commandText[8..].Trim();
        if (string.Equals(argument, "map", StringComparison.OrdinalIgnoreCase))
        {
            var inspection = await _presenter.GetContextInspectionAsync(controller.LatestRunId ?? default, sessionId, cancellationToken);
            var usage = inspection?.RequestUsage;
            if (usage is not null && _modelCatalog?.Profiles.FirstOrDefault(profile => profile.Id == usage.ModelProfileId) is { } capturedProfile)
            {
                usage = usage with { ModelName = capturedProfile.Name };
            }

            if (_surface.Surface is IContextUsageSurface contextSurface)
            {
                await contextSurface.ShowContextUsageAsync(usage, cancellationToken);
            }
            else
            {
                await _surface.WriteAsync(ContextUsageFormatter.Format(usage), PresentationTextRole.Status, cancellationToken);
            }

            return;
        }

        if (string.Equals(argument, "mode", StringComparison.OrdinalIgnoreCase))
        {
            var state = await _presenter.GetConversationStateAsync(
                sessionId,
                cancellationToken);
            await _surface.WriteAsync(
                $"Conversation context mode: {FormatConversationMode(state.Mode)} (session-state)\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        if (argument.StartsWith("mode ", StringComparison.OrdinalIgnoreCase))
        {
            var value = argument[5..].Trim();
            if (!TryParseConversationMode(value, out var mode))
            {
                await _surface.WriteAsync(
                    "Usage: /context mode [conversation-aware|governed-memory|stateless]\n",
                    PresentationTextRole.Warning,
                    cancellationToken);
                return;
            }

            var changed = await _presenter.SetConversationModeAsync(
                sessionId,
                mode,
                cancellationToken);
            await _surface.WriteAsync(
                changed
                    ? $"Conversation context mode set to {FormatConversationMode(mode)} for the next turn.\n"
                    : "Conversation context mode could not be changed.\n",
                changed ? PresentationTextRole.Status : PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        if (string.Equals(argument, "inspect", StringComparison.OrdinalIgnoreCase))
        {
            if (controller.LatestRunId is not { } runId)
            {
                await _surface.WriteAsync("No run context is available to inspect.\n", PresentationTextRole.Status, cancellationToken);
                return;
            }

            var inspection = await _presenter.GetContextInspectionAsync(
                runId,
                cancellationToken);
            if (inspection is null)
            {
                await _surface.WriteAsync("No context inspection is available for the latest run.\n", PresentationTextRole.Status, cancellationToken);
                return;
            }

            var activeTurnOutput = FormatActiveTurnInspection(inspection.ActiveTurnCompaction);
            var output = $"Context logical {inspection.LogicalTokens}, wire "
                + $"{inspection.WireInputTokens}/{inspection.TokenBudget} tokens; "
                + $"stable prefix {inspection.StablePrefixTokens}; tools {inspection.ToolTransportMode}; "
                + $"mode {FormatConversationMode(inspection.ConversationMode)} ({inspection.ConversationModeSource}); "
                + $"pressure {inspection.ContextPressurePercent:F1}%\n"
                + activeTurnOutput
                + (inspection.RepositoryMemoryDispatch is { } dispatch
                    ? $"  memory submission: {dispatch.Outcome}; {dispatch.Inclusions.Count} revision receipts; {dispatch.ElapsedMilliseconds:F1} ms\n"
                    : string.Empty)
                + string.Concat(inspection.ConversationItems.Select(item =>
                        $"  {(item.Included ? "included" : "omitted")} {item.Kind} {item.Id}: {item.Rationale}\n"))
                + ContextUsageFormatter.FormatMemoryContext(inspection.RepositoryMemoryItems)
                + string.Concat(inspection.Reductions.Select(reduction => $"  reduced: {reduction}\n"));
            await _surface.WriteAsync(output, PresentationTextRole.Status, cancellationToken);
            return;
        }

        if (string.Equals(argument, "compact", StringComparison.OrdinalIgnoreCase))
        {
            await _surface.WriteAsync(
                RetiredConversationCompactionGuidance,
                PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        await _surface.WriteAsync(
            "Usage: /context [mode [conversation-aware|governed-memory|stateless]|inspect|map|compact (retired)]\n",
            PresentationTextRole.Warning,
            cancellationToken);
    }

    private async Task HandleSkillsCommandAsync(
        InteractionController controller,
        SessionId sessionId,
        RepositoryTrustLevel trust,
        string commandText,
        CancellationToken cancellationToken)
    {
        var arguments = commandText.Length == 7 ? string.Empty : commandText[7..].Trim();
        string operation;
        string remainder;
        var separator = arguments.IndexOf(' ');
        if (separator < 0)
        {
            operation = string.IsNullOrWhiteSpace(arguments) ? "manage" : arguments;
            remainder = string.Empty;
        }
        else
        {
            operation = arguments[..separator];
            remainder = arguments[(separator + 1)..].Trim();
        }

        try
        {
            switch (operation.ToLowerInvariant())
            {
                case "manage":
                    await ManageSkillsAsync(controller, cancellationToken);
                    return;

                case "list":
                    var candidates = await controller.ListSkillsAsync(
                        new SkillCatalogQuery
                        {
                            Text = string.IsNullOrWhiteSpace(remainder) ? null : remainder,
                        },
                        cancellationToken);
                    var listing = candidates.Count == 0
                        ? "No skills matched.\n"
                        : string.Concat(candidates.Select(candidate =>
                        {
                            var claude = candidate.Provenance.Source.StartsWith(
                                "claude:",
                                StringComparison.Ordinal);
                            var selector = claude
                                ? $"claude:{candidate.Provenance.Scope}:{candidate.Metadata.DisplayName}"
                                : $"native:{candidate.Provenance.Scope}:{candidate.Metadata.SkillId.Value}"
                                    + $"@{candidate.Metadata.Version}";
                            return $"{selector} [{candidate.Verification}] "
                                + $"{(candidate.Enabled ? "enabled" : "disabled")}\n";
                        }));
                    await _surface.WriteAsync(listing, PresentationTextRole.Status, cancellationToken);
                    return;

                case "refresh":
                    var refreshed = await controller.RefreshSkillsAsync(cancellationToken);
                    var claudeCount = refreshed.Candidates.Count(candidate =>
                        candidate.Provenance.Source.StartsWith("claude:", StringComparison.Ordinal));
                    await _surface.WriteAsync(
                        $"Skill catalog generation {refreshed.Generation}: "
                            + $"{refreshed.Candidates.Count - claudeCount} native and "
                            + $"{claudeCount} Claude-style candidate(s).\n",
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "inspect":
                case "provenance":
                    var inspectSelector = RequireSkillArgument(remainder);
                    var inspected = await controller.GetSkillAsync(
                        inspectSelector,
                        cancellationToken);
                    var compatibility = await controller.GetSkillCompatibilityAsync(
                        inspectSelector,
                        CreateSkillCompatibilityRequest(sessionId, trust, inspectSelector),
                        cancellationToken);
                    await _surface.WriteAsync(
                        FormatSkillCandidate(inspected, compatibility)
                            + (_claudeSkills is not null
                                && inspectSelector.StartsWith("claude:", StringComparison.OrdinalIgnoreCase)
                                ? FormatClaudeCompatibility(ResolveClaudeSkill(inspectSelector))
                                : string.Empty),
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "install":
                    (var archivePath, var source) = ParseSkillInstall(remainder);
                    var installed = await controller.InstallSkillAsync(
                        archivePath,
                        source,
                        cancellationToken);
                    await _surface.WriteAsync(
                        FormatSkillCandidate(installed),
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "uninstall":
                    var removed = await controller.UninstallSkillAsync(
                        RequireSkillArgument(remainder),
                        cancellationToken);
                    await _surface.WriteAsync(
                        removed ? "Skill package uninstalled.\n" : "Skill package was not installed.\n",
                        removed ? PresentationTextRole.Status : PresentationTextRole.Warning,
                        cancellationToken);
                    return;

                case "verify":
                    var verified = await controller.VerifySkillAsync(
                        RequireSkillArgument(remainder),
                        cancellationToken);
                    var verificationRole = verified.Verification == SkillVerificationState.Invalid
                        ? PresentationTextRole.Warning
                        : PresentationTextRole.Status;
                    await _surface.WriteAsync(
                        FormatSkillCandidate(verified),
                        verificationRole,
                        cancellationToken);
                    return;

                case "enable":
                case "disable":
                    var changed = await controller.SetSkillEnabledAsync(
                        RequireSkillArgument(remainder),
                        operation.Equals("enable", StringComparison.OrdinalIgnoreCase),
                        cancellationToken);
                    await _surface.WriteAsync(
                        FormatSkillCandidate(changed),
                        changed.Enabled ? PresentationTextRole.Status : PresentationTextRole.Warning,
                        cancellationToken);
                    return;

                case "pin":
                    var pinned = await controller.PinSkillAsync(
                        RequireSkillArgument(remainder),
                        cancellationToken);
                    await _surface.WriteAsync(
                        $"Pinned {pinned.SkillId.Value}@{pinned.Version} "
                            + $"sha256:{pinned.Digest.Value}.\n",
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "use":
                    (var selector, var input) = ParseSkillUse(remainder);
                    var invocationId = SkillInvocationId.New();
                    var invoked = await RunCancellableSkillOperationAsync(
                        token => controller.InvokeSkillAsync(
                            new SkillInvocationRequest
                            {
                                InvocationId = invocationId,
                                UseDefaultBudget = true,
                                SessionId = sessionId,
                                RunId = RunId.New(),
                                Selector = selector,
                                InputJson = input,
                                Trust = trust,
                                Phase = RunPhase.EvidenceCollection,
                                HostBudget = new SkillBudget(),
                            },
                            token),
                        cancellationToken);
                    if (invoked is null)
                    {
                        return;
                    }

                    var invocationRole = invoked.Status == SkillInvocationStatus.Failed
                        ? PresentationTextRole.Warning
                        : PresentationTextRole.Status;
                    await _surface.WriteAsync(
                        FormatSkillInvocation(invoked),
                        invocationRole,
                        cancellationToken);
                    return;

                case "continue":
                    (var continueId, var hostResult) = ParseSkillContinuation(remainder);
                    var continued = await RunCancellableSkillOperationAsync(
                        token => controller.ContinueSkillAsync(continueId, hostResult, token),
                        cancellationToken);
                    if (continued is null)
                    {
                        return;
                    }

                    await _surface.WriteAsync(
                        FormatSkillInvocation(continued),
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "resume":
                    if (!Guid.TryParse(remainder, out var resumeId))
                    {
                        throw new ArgumentException("Skill resume requires an invocation GUID.");
                    }

                    var resumed = await RunCancellableSkillOperationAsync(
                        token => controller.ResumeSkillAsync(new SkillInvocationId(resumeId), token),
                        cancellationToken);
                    if (resumed is null)
                    {
                        return;
                    }

                    await _surface.WriteAsync(
                        FormatSkillInvocation(resumed),
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "status":
                    if (!Guid.TryParse(remainder, out var statusId))
                    {
                        throw new ArgumentException("Skill status requires an invocation GUID.");
                    }

                    var checkpoint = await controller.GetSkillInvocationAsync(
                        new SkillInvocationId(statusId),
                        cancellationToken);
                    await _surface.WriteAsync(
                        checkpoint is null
                            ? "Skill invocation was not found.\n"
                            : $"Skill {checkpoint.InvocationId.Value:D}: {checkpoint.Status}; "
                                + $"{checkpoint.Package.SkillId.Value}@{checkpoint.Package.Version}; "
                                + $"next: {checkpoint.NextAction}\n",
                        checkpoint is null ? PresentationTextRole.Warning : PresentationTextRole.Status,
                        cancellationToken);
                    return;

                case "cancel":
                    if (!Guid.TryParse(remainder, out var cancelId))
                    {
                        throw new ArgumentException("Skill cancellation requires an invocation GUID.");
                    }

                    var cancelled = await controller.CancelSkillInvocationAsync(
                        new SkillInvocationId(cancelId),
                        cancellationToken);
                    await _surface.WriteAsync(
                        cancelled ? "Skill cancellation requested.\n" : "Skill invocation is not active.\n",
                        cancelled ? PresentationTextRole.Status : PresentationTextRole.Warning,
                        cancellationToken);
                    return;

                default:
                    await _surface.WriteAsync(
                        "Usage: /skills [list [text]|refresh|inspect <selector>|provenance <selector>|"
                            + "install <archive-path> <source>|uninstall <selector>|verify <selector>|"
                            + "enable <selector>|disable <selector>|pin <selector>|use <selector> <json>|continue <invocation-id> <json>|resume <invocation-id>|"
                            + "status <invocation-id>|cancel <invocation-id>]\n",
                        PresentationTextRole.Warning,
                        cancellationToken);
                    return;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await _surface.WriteAsync(
                $"Skill command failed: {exception.Message}\n",
                PresentationTextRole.Warning,
                cancellationToken);
        }
    }

    private ClaudeSkillCandidate ResolveClaudeSkill(string selector)
    {
        var parts = selector.Split(':', 3, StringSplitOptions.TrimEntries);
        if (parts.Length != 3
            || !Enum.TryParse(parts[1], true, out SkillScope scope)
            || _claudeSkills is null)
        {
            throw new ArgumentException(
                "Claude skill selectors use claude:<scope>:<name>.",
                nameof(selector));
        }

        return _claudeSkills.Candidates.SingleOrDefault(candidate =>
                candidate.Identity.Scope == scope
                && string.Equals(candidate.Identity.Name, parts[2], StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Claude-style skill '{selector}' was not found.");
    }

    private static string FormatClaudeCompatibility(ClaudeSkillCandidate candidate)
    {
        var mapped = candidate.MappedTools.Count == 0
            ? "none"
            : string.Join(", ", candidate.MappedTools);
        var unavailable = candidate.UnavailableTools.Count == 0
            ? "none"
            : string.Join(", ", candidate.UnavailableTools);
        var reasons = candidate.ReasonCodes.Count == 0
            ? "none"
            : string.Join(", ", candidate.ReasonCodes);
        return $"  Claude contract: {candidate.Version}\n"
            + $"  Claude compatibility: {candidate.Status}\n"
            + $"  mapped tools: {mapped}\n"
            + $"  unavailable tools: {unavailable}\n"
            + $"  restrictions: {reasons}\n";
    }

    private static string RequireSkillArgument(string argument)
    {
        return string.IsNullOrWhiteSpace(argument)
            ? throw new ArgumentException("The skill command requires an explicit selector.")
            : argument;
    }

    private static (string ArchivePath, string Source) ParseSkillInstall(string arguments)
    {
        var separator = arguments.LastIndexOf(' ');
        if (separator < 1 || separator == arguments.Length - 1)
        {
            throw new ArgumentException(
                "Skill install requires an archive path followed by a provenance source.");
        }

        return (arguments[..separator].Trim().Trim('"'), arguments[(separator + 1)..].Trim());
    }

    private static (string Selector, string InputJson) ParseSkillUse(string arguments)
    {
        var separator = arguments.IndexOf(' ');
        if (separator < 1 || separator == arguments.Length - 1)
        {
            throw new ArgumentException("Skill use requires an explicit selector and JSON input.");
        }

        return (arguments[..separator], arguments[(separator + 1)..].Trim());
    }

    private static (SkillInvocationId InvocationId, string HostResultJson) ParseSkillContinuation(
        string arguments)
    {
        var separator = arguments.IndexOf(' ');
        if (separator < 1
            || separator == arguments.Length - 1
            || !Guid.TryParse(arguments[..separator], out var invocationId))
        {
            throw new ArgumentException(
                "Skill continuation requires an invocation GUID and host-result JSON.");
        }

        return (new SkillInvocationId(invocationId), arguments[(separator + 1)..].Trim());
    }

    private static SkillInvocationRequest CreateSkillCompatibilityRequest(
        SessionId sessionId,
        RepositoryTrustLevel trust,
        string selector)
    {
        return new SkillInvocationRequest
        {
            InvocationId = SkillInvocationId.New(),
            SessionId = sessionId,
            RunId = RunId.New(),
            Selector = selector,
            InputJson = "{}",
            Trust = trust,
            Phase = RunPhase.EvidenceCollection,
            HostBudget = new SkillBudget(),
        };
    }

    private static string FormatSkillCandidate(
        SkillCatalogCandidate candidate,
        SkillCompatibilityResult? compatibility = null)
    {
        var requirements = $"  tools={string.Join(',', candidate.Metadata.Requirements.RequiredTools)}; "
            + $"trust={candidate.Metadata.Requirements.MinimumTrust}; "
            + $"models={string.Join(',', candidate.Metadata.Requirements.Model.Workloads)}\n";
        var compatibilityText = compatibility is null
            ? string.Empty
            : $"  compatible={compatibility.IsCompatible}; denials="
                + $"{string.Join(',', compatibility.DenialReasons)}\n";
        return $"{candidate.Provenance.Scope}:{candidate.Metadata.SkillId.Value}"
            + $"@{candidate.Metadata.Version}\n"
            + $"  {candidate.Metadata.DisplayName}: {candidate.Metadata.Description}\n"
            + $"  publisher={candidate.Metadata.Publisher}; source={candidate.Provenance.Source}\n"
            + $"  sha256={candidate.Identity.Digest.Value}; verification={candidate.Verification}; "
            + $"enabled={candidate.Enabled}\n"
            + $"  reason={candidate.VerificationReason}\n"
            + requirements
            + compatibilityText;
    }

    private static string FormatSkillInvocation(SkillInvocationResult result)
    {
        var response = InteractionPresentationFormatter.FormatSkillOutput(result);
        var output = string.IsNullOrWhiteSpace(response)
            ? string.Empty
            : $"\n{response}";
        var actions = result.HostActions.Count == 0
            ? string.Empty
            : "\n" + string.Join(
                "\n",
                result.HostActions.Select(item =>
                    $"  proposed {item.Kind} ({item.StepId}): {item.PayloadJson}"));
        return $"Skill invocation {result.InvocationId.Value:D}: {result.Status}; "
            + $"{result.Package.SkillId.Value}@{result.Package.Version}; "
            + $"{result.Reason}; next={result.Checkpoint.NextAction}{actions}{output}\n";
    }

    private async Task HandleAgentsCommandAsync(
        InteractionController controller,
        DelegationActivityRegistry delegations,
        SessionId sessionId,
        string commandText,
        CancellationToken cancellationToken)
    {
        var arguments = commandText[7..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (arguments.Length == 0)
        {
            await _surface.WriteAsync(
                delegations.FormatSummary(sessionId),
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        var verb = arguments[0].ToLowerInvariant();
        if (verb is "manage" or "verify" or "enable" or "disable")
        {
            await HandleAgentPackageCommandAsync(controller, verb, arguments, cancellationToken);
            return;
        }

        if (!Guid.TryParse(arguments[0], out var delegationValue))
        {
            await _surface.WriteAsync(
                "Usage: /agents manage | /agents {verify|enable|disable} <agentId> | /agents [<delegation-id> [cancel|cancel-child <assignment-id>]]\n",
                PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        var delegationId = new DelegationId(delegationValue);
        if (arguments.Length >= 2 && string.Equals(arguments[1], "cancel", StringComparison.OrdinalIgnoreCase))
        {
            var cancelled = await controller.CancelDelegationAsync(delegationId, cancellationToken);
            await _surface.WriteAsync(
                cancelled ? "Delegation cancellation requested.\n" : "Delegation is not active.\n",
                cancelled ? PresentationTextRole.Status : PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        if (arguments.Length == 3
            && string.Equals(arguments[1], "cancel-child", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(arguments[2], out var assignmentValue))
        {
            var cancelled = await controller.CancelAgentAssignmentAsync(
                delegationId,
                new AgentAssignmentId(assignmentValue),
                cancellationToken);
            await _surface.WriteAsync(
                cancelled ? "Child cancellation requested.\n" : "Child is not active.\n",
                cancelled ? PresentationTextRole.Status : PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        var checkpoint = await controller.GetDelegationAsync(
            delegationId,
            cancellationToken);
        if (checkpoint is null)
        {
            await _surface.WriteAsync("Delegation was not found.\n", PresentationTextRole.Warning, cancellationToken);
            return;
        }

        var output = $"Delegation {checkpoint.DelegationId.Value:D}: {checkpoint.Phase}; "
            + $"generation {checkpoint.Provenance.Generation}; next: {checkpoint.NextAction}\n"
            + string.Concat(checkpoint.ChildOutcomes.Select(outcome =>
                    $"  {outcome.AssignmentId.Value:D} {outcome.AgentId?.Value ?? AgentRoleNames.GetName(outcome.Role)} ({outcome.Role}) {outcome.Status}; "
                    + $"tools {outcome.Usage.ToolCalls}; tokens {outcome.Usage.ModelTokens}; {outcome.Reason}\n"
                    + FormatAgentModelSelection(outcome.ModelSelection)));
        await _surface.WriteAsync(output, PresentationTextRole.Status, cancellationToken);
    }

    private static string FormatAgentModelSelection(AgentModelProvenance? selection)
    {
        if (selection is null)
        {
            return string.Empty;
        }

        return $"    model {selection.EffectiveProviderId}/{selection.EffectiveProfileId.Value:D}; "
            + $"reasoning {selection.EffectiveReasoningLevel}; source {selection.Source}\n"
            + (selection.FallbackReason is null ? string.Empty : $"    fallback: {selection.FallbackReason}\n");
    }

    private static string FormatRepositoryMemorySnapshot(RepositoryMemoryReadSnapshot snapshot)
    {
        var warnings = string.Concat(snapshot.Warnings.Select(warning => $"  warning: {warning}\n"));
        var items = snapshot.Entries.Count == 0
            ? "  no repository memory entries\n"
            : string.Concat(snapshot.Entries.Select(FormatRepositoryMemorySummary));
        return $"Repository memory ({snapshot.Entries.Count} entries; best-effort recall):\n" + warnings + items;
    }

    private static string FormatRepositoryMemoryItem(RepositoryMemoryEntry item)
    {
        return FormatRepositoryMemorySummary(item)
            + $"  created: {item.CreatedAt:O}\n  updated: {item.UpdatedAt:O}\n"
            + $"  revision: {item.Revision}; kind: {item.Kind}; concepts: {string.Join(", ", item.Concepts)}\n"
            + $"  inclusions: {item.InclusionCount}; last included: {item.LastIncludedAt:O}\n"
            + $"  embedding: {(item.Embedding.IsEmpty ? "unavailable" : item.EmbeddingSpaceId)}\n";
    }

    private static string FormatRepositoryMemorySummary(RepositoryMemoryEntry item)
    {
        return $"  {item.Id.Value:D} [{item.Origin.ToString().ToLowerInvariant()}, {FormatRepositoryMemoryType(item.MemoryType)}]: {item.Text}\n";
    }

    private static string FormatRepositoryMemoryType(RepositoryMemoryType memoryType)
    {
        return memoryType switch
        {
            RepositoryMemoryType.StandingPreference => "standing preference",
            _ => "situational",
        };
    }

    private async Task WriteStandingPreferenceWarningAsync(
        SessionId sessionId,
        string repositoryIdentity,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _presenter.ListRepositoryMemoryAsync(
                sessionId,
                repositoryIdentity,
                cancellationToken);
            var count = snapshot.Entries.Count(entry => entry.MemoryType == RepositoryMemoryType.StandingPreference);
            var threshold = _standingPreferenceWarningThresholdProvider?.Invoke(repositoryIdentity)
                ?? _standingPreferenceWarningThreshold;
            if (count > threshold)
            {
                await _surface.WriteAsync(
                    $"\nYou now have {count} preference memories. You may want to consider adding some of these to AGENTS.md for the repo.\n\n",
                    PresentationTextRole.Warning,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            await _surface.WriteAsync(
                "Repository-memory preference count could not be checked.\n",
                PresentationTextRole.Warning,
                cancellationToken);
        }
    }

    private static bool TryParseRepositoryMemoryId(string value, out RepositoryMemoryId memoryId)
    {
        if (Guid.TryParse(value, out var guid))
        {
            memoryId = new RepositoryMemoryId(guid);
            return true;
        }

        memoryId = default;
        return false;
    }

    private static MemoryWriteOptions ParseMemoryWriteOptions(string value)
    {
        RepositoryMemoryType? memoryType = null;
        ManagedRepositoryMemoryKind? kind = null;
        IReadOnlyList<string>? concepts = null;
        long? revision = null;
        var confirmations = new List<RepositoryMemoryInclusion>();
        while (value.StartsWith("--", StringComparison.Ordinal))
        {
            if (value.StartsWith("-- ", StringComparison.Ordinal))
            {
                value = value[3..];
                break;
            }

            var split = value.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (split.Length != 3)
            {
                throw new ArgumentException("Memory options require a value followed by complete memory text. Use -- before literal option-like text.");
            }

            switch (split[0])
            {
                case "--type":
                    memoryType = split[1] switch
                    {
                        "standingPreference" => RepositoryMemoryType.StandingPreference,
                        "situational" => RepositoryMemoryType.Situational,
                        _ => throw new ArgumentException("Memory type is standingPreference or situational."),
                    };
                    break;
                case "--kind":
                    if (!Enum.TryParse<ManagedRepositoryMemoryKind>(split[1], true, out var parsedKind) || !Enum.IsDefined(parsedKind))
                    {
                        throw new ArgumentException("Memory kind is unspecified, constraint, decision, convention, requirement or finding.");
                    }

                    kind = parsedKind;
                    break;
                case "--concepts":
                    concepts = MemoryConcepts.Normalize(split[1] == "[]" ? [] : split[1].Split(','));
                    break;
                case "--expected-revision":
                    if (!long.TryParse(split[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedRevision) || parsedRevision <= 0)
                    {
                        throw new ArgumentException("Expected revision must be a positive integer.");
                    }

                    revision = parsedRevision;
                    break;
                case "--confirm-distinct-from":
                    var parts = split[1].Split('@');
                    if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id) || id == Guid.Empty
                        || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var confirmedRevision) || confirmedRevision <= 0)
                    {
                        throw new ArgumentException("Confirm distinctness using <id>@<revision>.");
                    }

                    confirmations.Add(new RepositoryMemoryInclusion(new RepositoryMemoryId(id), confirmedRevision));
                    break;
                default:
                    throw new ArgumentException("Unknown memory option. Use -- before literal option-like text.");
            }

            value = split[2].Trim();
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return new MemoryWriteOptions(value, memoryType, kind, concepts, revision, confirmations);
    }

    private sealed record MemoryWriteOptions(
        string Text,
        RepositoryMemoryType? MemoryType,
        ManagedRepositoryMemoryKind? Kind,
        IReadOnlyList<string>? Concepts,
        long? ExpectedRevision,
        IReadOnlyList<RepositoryMemoryInclusion> Confirmations);

    private static string FormatConversationMode(ConversationContextMode mode)
    {
        return mode switch
        {
            ConversationContextMode.ConversationAware => "conversation-aware",
            ConversationContextMode.GovernedMemoryOnly => "governed-memory",
            ConversationContextMode.Stateless => "stateless",
            _ => mode.ToString(),
        };
    }

    private static bool TryParseConversationMode(
        string value,
        out ConversationContextMode mode)
    {
        if (string.Equals(value, "conversation-aware", StringComparison.OrdinalIgnoreCase))
        {
            mode = ConversationContextMode.ConversationAware;
            return true;
        }

        if (string.Equals(value, "governed-memory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "governed-memory-only", StringComparison.OrdinalIgnoreCase))
        {
            mode = ConversationContextMode.GovernedMemoryOnly;
            return true;
        }

        if (string.Equals(value, "stateless", StringComparison.OrdinalIgnoreCase))
        {
            mode = ConversationContextMode.Stateless;
            return true;
        }

        mode = default;
        return false;
    }

    private async Task HandlePolicyCommandAsync(string commandText, CancellationToken cancellationToken)
    {
        if (_mutationApprovalPolicy is null)
        {
            await _surface.WriteAsync(
                "Mutation policy management is not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        var restriction = _mutationApprovalPolicy.SecurityPolicy is { HasExplicitMutationCeiling: true } authority
            ? $" Current permission restrictions limit this repository to {authority.MutationCeiling}."
                + " Per-repository choices cannot raise that limit; change the explicit trusted restriction and reopen."
            : string.Empty;
        var argument = commandText.Length == 7 ? string.Empty : commandText[7..].Trim();
        if (string.Equals(argument, "current", StringComparison.OrdinalIgnoreCase))
        {
            await _surface.WriteAsync(
                $"Mutation policy requested: {_mutationApprovalPolicy.RequestedPolicy}; effective: {_mutationApprovalPolicy.CurrentPolicy}."
                    + restriction
                    + Environment.NewLine,
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        MutationApprovalPolicy? selectedPolicy = null;
        if (!string.IsNullOrWhiteSpace(argument))
        {
            if (Enum.TryParse(argument, ignoreCase: true, out MutationApprovalPolicy parsed)
                && Enum.IsDefined(parsed) && parsed != MutationApprovalPolicy.TrustPlan)
            {
                selectedPolicy = parsed;
            }
            else
            {
                await _surface.WriteAsync(
                    $"Unknown mutation policy '{argument}'. Enter /policy to list policies.{Environment.NewLine}",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }
        }
        else
        {
            var policies = Enum.GetValues<MutationApprovalPolicy>().Where(policy => policy != MutationApprovalPolicy.TrustPlan).ToArray();
            string[] choices =
            [
                .. policies.Select(policy => FormatPolicyChoice(
                    policy,
                    policy == _mutationApprovalPolicy.CurrentPolicy)),
                "Cancel",
            ];
            var selected = await _surface.SelectAsync(
                $"Mutation policy (requested: {_mutationApprovalPolicy.RequestedPolicy}; effective: {_mutationApprovalPolicy.CurrentPolicy}; Up/Down, Enter):",
                choices,
                cancellationToken);
            if (selected < 0 || selected >= policies.Length)
            {
                await _surface.WriteAsync(
                    "Mutation policy unchanged.\n",
                    PresentationTextRole.Status,
                    cancellationToken);
                return;
            }

            selectedPolicy = policies[selected];
        }

        var policy = selectedPolicy.Value;
        if (!await SaveMutationChoiceAsync(policy, cancellationToken))
        {
            return;
        }

        var warning = _mutationApprovalPolicy.CurrentPolicy is MutationApprovalPolicy.TrustSession
            or MutationApprovalPolicy.AlwaysTrustRepo
            ? " Warning: eligible diffs will apply without a separate mutation prompt; hard guardrails and validation remain active."
            : string.Empty;
        var persistence = policy == MutationApprovalPolicy.TrustSession
            ? " This choice is session-only; remembered local consent is unchanged."
            : " This choice is remembered for this repository on this computer, outside repository files, across restarts and source commits.";
        await _surface.WriteAsync(
            $"Mutation policy requested: {policy}; effective: {_mutationApprovalPolicy.CurrentPolicy}.{warning}{persistence}{restriction}{Environment.NewLine}",
            PresentationTextRole.Status,
            cancellationToken);
    }

    private async Task<bool> SaveMutationChoiceAsync(MutationApprovalPolicy policy, CancellationToken cancellationToken)
    {
        try
        {
            await (_mutationApprovalPolicy ?? throw new InvalidOperationException("Mutation policy is unavailable."))
                .SetPolicyAsync(policy, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await _surface.WriteAsync(
                "Could not save local mutation consent. Review All is active for now; a previously remembered choice may return after restart. Correct the local trust-store problem and retry /policy.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return false;
        }
    }

    private static string FormatPolicyChoice(MutationApprovalPolicy policy, bool isCurrent)
    {
        var description = policy switch
        {
            MutationApprovalPolicy.ReviewAll => "review every staged diff",
            MutationApprovalPolicy.ReviewRisky => "auto-apply ordinary edits; review risky changes",
            MutationApprovalPolicy.TrustSession => "auto-apply in-repository changes this session",
            MutationApprovalPolicy.AlwaysTrustRepo => "persistently auto-apply in-repository changes",
            _ => throw new ArgumentOutOfRangeException(nameof(policy)),
        };
        return $"{policy} — {description}{(isCurrent ? " [current]" : string.Empty)}";
    }

    private async Task<RepositoryTrustLevel?> ReadTrustAsync(CancellationToken cancellationToken)
    {
        string[] choices =
        [
            "Trusted Read (safe default: read and index only)",
            "Trusted Build (repository code may execute)",
            "Trusted Mutation (explicitly approved file changes)",
            "Inspect Only",
            "Fully Trusted Automation (highest trust; optional code execution)",
            "Cancel",
        ];
        var selected = await _surface.SelectAsync(
            "Repository trust (Up/Down, Enter):",
            choices,
            cancellationToken);
        return selected switch
        {
            0 => RepositoryTrustLevel.TrustedRead,
            1 => RepositoryTrustLevel.TrustedBuild,
            2 => RepositoryTrustLevel.TrustedMutation,
            3 => RepositoryTrustLevel.UntrustedInspection,
            4 => RepositoryTrustLevel.FullyTrustedAutomation,
            _ => null,
        };
    }

    private async Task SetRepositoryPromptAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var repositoryName = SessionStatusAssembler.GetRepositoryDisplayName(repositoryPath);
        repositoryName = new string([.. repositoryName
            .Where(character => !char.IsControl(character))
            .Take(40)]);
        await _surface.SetPromptAsync(
            $"{(string.IsNullOrWhiteSpace(repositoryName) ? "threadsmith" : repositoryName)} > ",
            cancellationToken);
    }

    private async Task<RepositoryTrustLevel?> ReadTrustUpgradeAsync(
        RepositoryTrustState persistedTrust,
        CancellationToken cancellationToken)
    {
        string[] choices =
        [
            "Keep Trusted Read",
            "Upgrade to Trusted Build (repository code may execute)",
            "Cancel",
        ];
        var selected = await _surface.SelectAsync(
            $"Repository trust is {persistedTrust.Level} (Up/Down, Enter):",
            choices,
            cancellationToken);
        return selected switch
        {
            0 => RepositoryTrustLevel.TrustedRead,
            1 => RepositoryTrustLevel.TrustedBuild,
            _ => null,
        };
    }

    private async Task<string?> ReadSolutionAsync(
        string repositoryPath,
        IReadOnlyList<string> candidates,
        CancellationToken cancellationToken)
    {
        string[] choices =
        [
            .. candidates
                .Select(candidate => Path.GetRelativePath(repositoryPath, candidate)),
            "Cancel",
        ];
        var selected = await _surface.SelectAsync(
            "Select a solution (Up/Down, Enter):",
            choices,
            cancellationToken);
        return selected >= 0 && selected < candidates.Count
            ? candidates[selected]
            : null;
    }

    /// <summary>Drives the navigable Extension Manager: lists every discovered extension with its
    /// loaded/unloaded state and lets the user load or unload one (plan-16 task 10).</summary>
    /// <param name="controller">The active TUI controller supplying the session id.</param>
    /// <param name="cancellationToken">A token that cancels the interaction.</param>
    private async Task ManageExtensionsAsync(InteractionController controller, CancellationToken cancellationToken)
    {
        if (_extensionManager is null)
        {
            await _surface.WriteAsync(
                "Extensions are not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        var summaries = await _extensionManager.DiscoverAsync(cancellationToken);
        if (summaries.Count == 0)
        {
            await _surface.WriteAsync(
                "No extensions discovered. Place extension packages in the configured discovery directory (.threadsmith/extensions by default).\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        if (_surface.Surface is IInteractionToggleSurface toggles)
        {
            await ManageExtensionTogglesAsync(_extensionManager, controller.SessionId ?? SessionId.New(), toggles, summaries, cancellationToken);
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            // Refresh state each iteration so the list reflects the latest load/unload outcome.
            summaries = await _extensionManager.DiscoverAsync(cancellationToken);
            string[] choices =
            [
                .. summaries.Select(FormatExtensionChoice),
                "Back",
            ];
            var selected = await _surface.SelectAsync(
                "Extensions (Up/Down, Enter; Back to return):",
                choices,
                cancellationToken);
            if (selected < 0 || selected >= summaries.Count)
            {
                return;
            }

            var summary = summaries[selected];
            await ChooseExtensionActionAsync(controller, summary, cancellationToken);
        }
    }

    private async Task ChooseExtensionActionAsync(
        InteractionController controller,
        ExtensionSummary summary,
        CancellationToken cancellationToken)
    {
        string[] actions = summary.IsLoaded
            ? [$"Unload {summary.Name}", "Cancel"]
            : [$"Load {summary.Name}", "Cancel"];
        var action = await _surface.SelectAsync(
            $"{summary.Name} ({summary.Version}) — {summary.State} — {summary.ToolCount} tool(s)",
            actions,
            cancellationToken);
        if (action != 0)
        {
            return;
        }

        var sessionId = controller.SessionId ?? SessionId.New();
        try
        {
            if (summary.IsLoaded)
            {
                var unloaded = summary.GenerationId is { } generationId
                    && await _extensionManager!.UnloadAsync(generationId, sessionId, cancellationToken);
                await _surface.WriteAsync(
                    unloaded
                        ? $"{summary.Name} unloaded.\n"
                        : $"{summary.Name} did not unload cleanly (blocked or not loaded). See diagnostics above.\n",
                    PresentationTextRole.Status,
                    cancellationToken);
            }
            else
            {
                var loaded = await _extensionManager!.LoadAsync(summary.ExtensionId, sessionId, cancellationToken);
                await _surface.WriteAsync(
                    loaded is not null
                        ? $"{summary.Name} loaded ({loaded!.State}, {loaded.ToolCount} tool(s)).\n"
                        : $"Extension '{summary.ExtensionId}' was not found in the discovery directory.\n",
                    PresentationTextRole.Status,
                    cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await _surface.WriteAsync(
                $"Extension operation failed: {exception.Message}\n",
                PresentationTextRole.Error,
                cancellationToken);
        }
    }

    private static string FormatExtensionChoice(ExtensionSummary summary)
    {
        var marker = summary.IsLoaded ? "[loaded]  " : "[unloaded]";
        var tools = summary.ToolCount > 0 ? $" — {summary.ToolCount} tool(s)" : string.Empty;
        var trust = summary.RequiredTrust is { } required ? $" — requires {required}" : string.Empty;
        var access = summary.AccessTypes.Count > 0 ? string.Join(", ", summary.AccessTypes) : "unspecified";
        return $"{marker} {summary.Name} ({summary.Version}) — {summary.State}{tools}{trust} — Declared access: {access}";
    }

    private async Task<InteractionRepositoryOpenWorkflowResult> OpenRepositoryAsync(
        InteractionController controller,
        string repositoryPath,
        RepositoryTrustLevel? requestedTrust,
        string? requestedSolutionPath,
        bool? configurationDirectoryExistedBeforeRuntimeStorage,
        bool isStartup,
        CancellationToken cancellationToken)
    {
        try
        {
            var initialization =
                await controller.GetRepositoryInitializationStatusAsync(
                    repositoryPath,
                    cancellationToken);
            if (configurationDirectoryExistedBeforeRuntimeStorage is false)
            {
                initialization = initialization with { HasConfigurationDirectory = false };
            }

            if (initialization.ShouldOfferInitialization)
            {
                var initialize = await _surface.SelectAsync(
                    "No .threadsmith configuration or .NET solutions found. Initialize a new Threadsmith repository?",
                    ["Initialize", "Continue without configuration"],
                    cancellationToken);
                if (initialize == 0)
                {
                    var initialized =
                        await controller.InitializeRepositoryAsync(repositoryPath, cancellationToken);
                    await _surface.WriteAsync(
                        initialized.Created
                            ? $"Initialized Threadsmith repository: {initialized.ConfigurationPath}{Environment.NewLine}"
                            : $"Threadsmith repository was already initialized: {initialized.ConfigurationPath}{Environment.NewLine}",
                        PresentationTextRole.Status,
                        cancellationToken);
                }
            }

            // Delegate trust and solution selection to the shared repository-opening workflow.
            var result = await controller.OpenRepositoryWorkflowAsync(
                repositoryPath,
                ReadTrustAsync,
                (candidates, token) => ReadSolutionAsync(repositoryPath, candidates, token),
                (persistedTrust, token) => ReadTrustUpgradeAsync(persistedTrust, token),
                requestedTrust,
                requestedSolutionPath,
                cancellationToken);
            if (result.Repository is { Warnings.Count: > 0 } repository)
            {
                foreach (var warning in repository.Warnings)
                {
                    await _surface.WriteAsync(
                        $"Warning: {warning}{Environment.NewLine}",
                        PresentationTextRole.Warning,
                        cancellationToken);
                }
            }

            if (result.UsedRememberedSolution
                && result.Repository is not null
                && result.Solution is not null)
            {
                var detail = $"Remembered: {Path.GetFileName(result.Solution.SolutionPath)}";
                if (!isStartup || _surface.Surface is not IStartupProgressSurface)
                {
                    await _surface.WriteAsync(
                        detail + Environment.NewLine,
                        PresentationTextRole.Status,
                        cancellationToken);
                }
            }

            return result;
        }
        catch (Exception exception) when (!isStartup && exception is not OperationCanceledException)
        {
            await _surface.WriteAsync(
                FormatStatusError(exception) + Environment.NewLine,
                PresentationTextRole.Error,
                cancellationToken);
            return new InteractionRepositoryOpenWorkflowResult(null, null);
        }
    }

    private static RepositoryTrustLevel? ParseInteractiveTrust(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "inspect" or "inspection" or "untrustedinspection" =>
                RepositoryTrustLevel.UntrustedInspection,
            "read" or "trustedread" => RepositoryTrustLevel.TrustedRead,
            "build" or "trustedbuild" => RepositoryTrustLevel.TrustedBuild,
            "mutation" or "trustedmutation" => RepositoryTrustLevel.TrustedMutation,
            "automation" or "fullytrustedautomation" => RepositoryTrustLevel.FullyTrustedAutomation,
            _ => null,
        };
    }

    private async Task<InteractiveDecisionResult> HandleDecisionAsync(
        InteractionController controller,
        InteractiveDecision decision,
        CancellationToken cancellationToken)
    {
        var mutationSetId = decision.MutationSetId
            ?? throw new InvalidOperationException("The mutation review has no mutation set.");
        var approvalId = decision.ApprovalId
            ?? throw new InvalidOperationException("The mutation review has no approval id.");
        StagedMutationSet staged;
        try
        {
            staged = await controller.LoadMutationReviewAsync(mutationSetId, cancellationToken);
        }
        catch (SourceEditReviewUnavailableException)
        {
            return InteractiveDecisionResult.ContinueWaiting;
        }

        // Match the loaded review to its event before presenting or applying the staged set.
        if (staged.ApprovalId != approvalId
            || staged.MutationSet.RequiredApproval != decision.RequiredApproval)
        {
            throw new InvalidDataException(
                "The staged mutation review does not match its review-ready event.");
        }

        var selected = await _surface.SelectAsync(
            $"Mutation review: apply {staged.MutationSet.Mutations.Count} staged changes?",
            ["Apply approved set", "Discard"],
            staged.Preview.UnifiedDiff,
            cancellationToken);
        if (selected == 0)
        {
            try
            {
                _ = await controller.CommitMutationSetAsync(
                    mutationSetId,
                    new MutationApproval
                    {
                        Level = MutationApprovalLevel.EntireSet,
                        ApprovalId = approvalId,
                    },
                    cancellationToken);
            }
            catch (SourceEditReviewUnavailableException)
            {
                // The edit tool supplies the terminal non-applied receipt and compiler feedback.
            }

            return InteractiveDecisionResult.ContinueWaiting;
        }

        _ = await controller.RejectSourceEditAsync(mutationSetId, cancellationToken);
        return InteractiveDecisionResult.ContinueWaiting;
    }

    private async Task HandleReasoningCommandAsync(
        string commandText,
        CancellationToken cancellationToken)
    {
        if (_modelCatalog is null || _sessionPreferences is null)
        {
            await _surface.WriteAsync(
                "No model is configured.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var activeSelection = !_activeModelSelectionAvailable
            ? null
            : await _presenter.GetActiveModelSelectionAsync(cancellationToken);
        var activeProfileId = activeSelection?.Profile.Id
            ?? _sessionPreferences.CurrentProfileId
            ?? _startupProfileId;
        var activeProfile = activeSelection?.Profile
            ?? (activeProfileId is null ? null : _modelCatalog.Get(activeProfileId.Value));

        if (activeProfile is null || activeProfileId is null)
        {
            await _surface.WriteAsync(
                "No model is configured.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var levels = activeProfile.SupportedReasoningLevels
            .Select(level => level.Value);
        var supportedList = string.Join(", ", levels);
        var capability = activeProfile.ReasoningCapability;

        if (commandText.Length == 10)
        {
            var control = capability.Controllability switch
            {
                ReasoningControllability.Selectable => $"selectable ({supportedList})",
                ReasoningControllability.AlwaysOn => "always on (not user-controllable)",
                _ => "unsupported",
            };
            await _surface.WriteAsync(
                $"Model: {activeProfile.Name}\n"
                + $"Reasoning control: {control}\n"
                + $"Current: {(activeSelection?.ReasoningLevel
                    ?? _sessionPreferences.ResolveFor(activeProfileId)).Value}\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        if (capability.Controllability != ReasoningControllability.Selectable)
        {
            await _surface.WriteAsync(
                capability.Controllability == ReasoningControllability.AlwaysOn
                    ? $"Model '{activeProfile.Name}' reasoning is always on and cannot be changed.\n"
                    : $"Model '{activeProfile.Name}' does not support reasoning.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        var arg = commandText[10..].Trim();
        if (!ReasoningLevel.TryParse(arg, out var level))
        {
            await _surface.WriteAsync(
                $"Unknown reasoning level '{arg}'. Supported: {supportedList}.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        if (!activeProfile.SupportsReasoningLevel(level))
        {
            await _surface.WriteAsync(
                $"Model '{activeProfile.Name}' does not support reasoning level '{arg}'."
                + $" Supported: {supportedList}.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Apply the validated level through active selection when available, otherwise session preferences.
        var result = !_activeModelSelectionAvailable
            ? null
            : await _presenter.SetActiveReasoningAsync(level, cancellationToken);
        if (result is null)
        {
            _sessionPreferences.SetReasoning(activeProfileId.Value, level);
        }

        var persistence = result is { Persisted: false }
            ? " The session changed, but restart persistence failed."
            : string.Empty;
        await _surface.WriteAsync(
            $"Reasoning set to {level.Value} for {activeProfile.Name}.{persistence}\n",
            result is { Persisted: false } ? PresentationTextRole.Error : PresentationTextRole.Status,
            cancellationToken);
    }

    private async Task<RepositoryGitStatus?> ResolveWorkingTreeStatusAsync(string path, CancellationToken cancellationToken)
    {
        if (_gitQueries is null)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await _gitQueries.GetWorkingTreeStatusAsync(path, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            return null;
        }
    }

    private SessionStatusSnapshot WithAgentStatus(SessionStatusSnapshot status, SessionId sessionId)
    {
        var request = _sessionUsage?.GetRequestStatus(sessionId);
        var profile = request is null ? null : _modelCatalog?.Profiles.FirstOrDefault(profile => profile.Id == request.ProfileId);
        var useRequestIdentity = _sessionPreferences is null && request is not null;
        var useRequestContext = request is not null
            && (_sessionPreferences?.CurrentProfileId is not { } selectedProfile || request.ProfileId == selectedProfile);
        return status with
        {
            FooterEnabled = _showSessionStatus,
            AgentUsage = _sessionUsage?.GetOwnerSnapshot(sessionId),
            AgentRequest = request,
            ContextTokens = request is null ? status.ContextTokens : useRequestContext ? request.ContextTokens : null,
            ContextLimit = useRequestContext ? request?.ContextLimit : status.ContextLimit,
            Reasoning = useRequestIdentity ? request?.Reasoning ?? status.Reasoning : status.Reasoning,
            Model = useRequestIdentity ? profile?.Name ?? "Model unavailable" : status.Model,
            ProviderName = useRequestIdentity ? profile?.ProviderName ?? profile?.Provider : status.ProviderName,
            IsPostResume = _sessionUsage?.HasRestoredUsage(sessionId) == true,
        };
    }

    private static string FormatStatusError(Exception exception)
    {
        var message = exception.Message.ReplaceLineEndings(" ");
        return message.Length <= 160 ? message : $"{message[..157]}...";
    }
}
