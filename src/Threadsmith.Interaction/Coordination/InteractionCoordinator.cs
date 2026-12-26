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
    private readonly IAutomaticMemoryHistoryOperations? _automaticMemoryHistory;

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
    /// <param name="automaticMemoryHistory">Optional repository history and confirmed clear boundary.</param>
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
        SessionId? startupSessionId = null,
        IAutomaticMemoryHistoryOperations? automaticMemoryHistory = null)
    {
        // Validate the required coordination services.
        ArgumentNullException.ThrowIfNull(presenter);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(surface);

        // Bind session services and frontend-neutral presentation state.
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

        // Resolve display defaults and optional host policy adapters.
        _displayOptions = displayOptions ?? new InteractionDisplayOptions();
        _displayWarnings = displayWarnings ?? [];
        _timeProvider = timeProvider ?? TimeProvider.System;
        _gitQueries = gitQueries;
        _webFetchAuthorization = webFetchAuthorization;
        _directFetchApprovalPrompt = directFetchApprovalPrompt;
        _commandPolicies = commandPolicies;
        _frontendCommands = frontendCommands;
        _semanticStartupProgress = semanticStartupProgress;
        _automaticMemoryHistory = automaticMemoryHistory;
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
        // Validate startup state and select the shared operation presenter.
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

        // Attach the agent projection to the initial session.
        if (agents is not null)
        {
            await agents.AttachAsync(sessionId, lifetime.Token);
        }

        // Connect approval prompts and conversation projections to this session.
        _agentDisplay?.IncludeReasoningText = _sessionPreferences?.IncludeReasoningText ?? false;
        using var commandApprovalLease = _commandPolicies?.Attach(PromptForCommandApprovalAsync, ReportCommandApprovalCompletionAsync);
        using var directFetchApprovalLease = _directFetchApprovalPrompt?.Attach(
            PromptForDirectFetchApprovalAsync,
            dispatcher.QueueAsync);
        var blockSpacing = new PresentationBlockSpacing();
        var transcript = new ConversationTranscript(
            string.Empty,
            _displayOptions.ShowOperationDurations,
            () => _codeExploreOutputOptions.GetInspectCodeExploreOutput(sessionId),
            _displayOptions.Limits,
            blockSpacing);
        var delegations = new DelegationActivityRegistry(_displayOptions.Limits);

        // Observe run completion alongside the ordered presentation stream.
        var runCompletionQueued = false;
        await using var subscription = _events.Subscribe(async (domainEvent, token) =>
        {
            await dispatcher.QueueAsync(domainEvent, token);

            // Record completion only for the active conversation.
            if (domainEvent is RunCompleted && domainEvent.SessionId == sessionId)
            {
                runCompletionQueued = true;
            }
        });

        // Observe semantic startup completion independently of the event drain.
        var semanticCompletion = new TaskCompletionSource<SemanticLoadCompleted>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var startupProgress = _surface.Surface is IStartupProgressSurface
            ? _semanticStartupProgress?.Observe(sessionId)
            : null;

        // Connect startup progress to a surface that supports it.
        if (_surface.Surface is IStartupProgressSurface startupSurface && startupProgress is not null)
        {
            await startupSurface.SetStartupProgressAsync(() => startupProgress.Snapshot, lifetime.Token);
        }

        // Complete the semantic startup signal from matching session events.
        await using var semanticCompletionSubscription = _events.Subscribe((domainEvent, _) =>
        {
            // Complete the startup wait for the active session only.
            if (domainEvent is SemanticLoadCompleted completion
                && completion.SessionId == sessionId)
            {
                semanticCompletion.TrySetResult(completion);
            }

            return Task.CompletedTask;
        });

        // Write the banner when the surface has no startup display.
        if (_surface.Surface is not IStartupProgressSurface)
        {
            await _surface.WriteAsync(
                StartupBanner.Text + Environment.NewLine + Environment.NewLine,
                PresentationTextRole.Brand,
                lifetime.Token);
        }

        // Show each bounded display configuration warning.
        foreach (var warning in _displayWarnings)
        {
            await _surface.WriteAsync(
                $"Warning: {warning}{Environment.NewLine}{Environment.NewLine}",
                PresentationTextRole.Warning,
                lifetime.Token);
        }

        // Resolve repository trust and solution selection before waiting for startup semantics.
        InteractionRepositoryOpenWorkflowResult? activeRepository = null;

        // Open the requested repository before semantic startup.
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

            // Close startup channels when repository selection is cancelled.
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

        // Join semantic loading before showing initial status.
        SemanticLoadCompleted? startupSemanticCompletion = null;

        // Wait for semantics only when a solution was selected.
        if (activeRepository?.Solution is not null)
        {
            // Keep semantic startup within the clean cancellation boundary.
            try
            {
                // Use the dedicated startup display when available.
                if (_surface.Surface is IStartupProgressSurface startup)
                {
                    await startup.ShowStartupAsync(StartupBanner.Text, "Semantic Loading ...", semanticCompletion.Task, lifetime.Token);
                }

                // Use the ordinary status display on other surfaces.
                else
                {
                    await _surface.ShowStatusUntilAsync("Semantic confidence: Loading...", semanticCompletion.Task, lifetime.Token);
                }

                startupSemanticCompletion = await semanticCompletion.Task;
            }

            // End startup cleanly when semantic loading is cancelled.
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

        // Prefer completed semantic confidence over the earlier snapshot.
        if (startupSemanticCompletion is not null
            && Enum.TryParse<SemanticConfidenceLevel>(
                startupSemanticCompletion.Confidence,
                ignoreCase: false,
                out var completedConfidence))
        {
            semanticConfidence = completedConfidence;
        }

        // Format semantic status from completion and selected solution state.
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

        // Explain composer status placement on inline surfaces.
        if (!_surface.Surface.Capabilities.SupportsRetainedStatus)
        {
            startupStatus.AppendLine(_showSessionStatus
                ? "  Session status: Composer-adjacent"
                : "  Session status: Disabled by tui:footer:enabled");
        }

        // Include the selected target frameworks when known.
        if (snapshot.TargetFrameworks is { Count: > 0 } targetFrameworks)
        {
            startupStatus.AppendLine($"  Target frameworks: {string.Join(", ", targetFrameworks)}");
        }

        startupStatus.AppendLine($"  Semantic confidence: {semanticStatus}")
            .AppendLine("  Mode: Interactive");

        // Include the repository workload resolver setting.
        if (activeRepository?.Repository is { } resolverRepository)
        {
            // Convert the resolver setting to a display status.
            var resolverStatus = resolverRepository.SemanticWorkloadResolverEnabled switch
            {
                true => "Enabled",
                false => "Disabled",
                null => "SDK default (SDK unavailable)",
            };
            startupStatus.AppendLine($"  Semantic workload resolver: {resolverStatus}");
        }

        // Publish the assembled startup status as one output block.
        startupStatus.AppendLine();
        await _surface.WriteAsync(
            startupStatus.ToString(),
            PresentationTextRole.Status,
            lifetime.Token);

        // Set the prompt from the repository opened at startup.
        if (activeRepository?.Repository is { } startupRepository)
        {
            await SetRepositoryPromptAsync(startupRepository.RepositoryPath, lifetime.Token);
        }

        // Restore conversation history for a resumed startup session.
        if (startupResume is not null)
        {
            var history = await GetResumedConversationHistoryAsync(sessionId, lifetime.Token);
            await PresentResumedConversationAsync(history, startupResume, blockSpacing, lifetime.Token);
        }

        // End startup progress before entering live conversation input.
        starting = false;
        _semanticStartupProgress?.MarkReady();
        startupProgress?.Dispose();

        // Disconnect startup progress before ordinary input begins.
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

        // Serialize event projection and publication through one drain task.
        var drainTask = dispatcher.DrainAsync(
            async (batch, token) =>
            {
                // Keep batch output and input handoffs separate until presentation completes.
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
                    // Identify semantic refresh events by workspace.
                    var refreshWorkspace = domainEvent switch
                    {
                        SemanticRefreshStarted started => (WorkspaceId?)started.WorkspaceId,
                        SemanticRefreshModeChanged modeChanged => modeChanged.WorkspaceId,
                        SemanticRefreshCompleted refreshCompleted => refreshCompleted.WorkspaceId,
                        SemanticRefreshFailed failed => failed.WorkspaceId,
                        _ => null,
                    };

                    // Track refresh activity for the current workspace and refresh completion.
                    if (refreshWorkspace is { } workspace
                        && (workspace == activeRepository?.Repository?.WorkspaceId
                            || domainEvent is SemanticRefreshCompleted or SemanticRefreshFailed))
                    {
                        // Refresh ownership is the workspace, not the conversation session. A /new
                        // must not hide a refresh that began while the previous session was active.
                        toolActivitiesChanged |= operationActivities.Observe(domainEvent);
                    }

                    // Exclude events from other conversations.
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

                    // Let the agent projection consume its own events.
                    if (agents is not null && await agents.ObserveAsync(domainEvent, token))
                    {
                        toolActivitiesChanged = true;
                        continue;
                    }

                    // Track ordinary operations separately from workspace refreshes.
                    if (refreshWorkspace is null)
                    {
                        toolActivitiesChanged |= operationActivities.Observe(domainEvent);
                    }

                    var occurredDuringStartup = domainEvent.OccurredAt <= startupCompletedAt;

                    // Do not repeat repository and semantic startup output.
                    if (occurredDuringStartup
                        && (domainEvent is RepositoryOpened or SolutionLoaded
                            || (initialSemanticWasResolved
                                && (domainEvent is SemanticConfidenceChanged or SemanticLoadCompleted))))
                    {
                        continue;
                    }

                    // Reset timing and diagnostic state for a new intent.
                    if (domainEvent is TaskIntentRecorded)
                    {
                        turnStartedTimestamp = _timeProvider.GetTimestamp();
                        handedOffSemanticEffects.Clear();
                        latestRunDiagnostic = null;
                    }

                    // Retain the latest diagnostic other than provider busy status.
                    if (domainEvent is DiagnosticObserved diagnostic && diagnostic.Code != "ModelProviderBusy")
                    {
                        latestRunDiagnostic = diagnostic.Message;
                    }

                    // Classify fetch approval outcomes before selecting activity.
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

                    // Mark the semantic effect whose feedback was delivered.
                    if (domainEvent is DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: { } feedback })
                    {
                        handedOffSemanticEffects.Add(feedback.EffectId);
                    }

                    // Resolve foreground activity while retaining independently tracked semantic checks.
                    SemanticActivityKey? incomingSemanticActivityKey = null;
                    InteractionActivity? incomingActivity;

                    // Register this semantic check as an independent activity.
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

                        // Preserve the arrival order of newly observed checks.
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

                        // Keep this check eligible for foreground activity.
                        else
                        {
                            incomingSemanticActivityKey = semanticKey;
                        }
                    }

                    // Restore activity for an effect that still needs a host wait.
                    else if (domainEvent is DiagnosticObserved { Code: "AdvisorySemanticFeedback", PendingSemanticEffectId: { } waitingEffect }
                        && semanticActivityOrder.LastOrDefault(key => semanticActivitiesByKey[key].EffectId == waitingEffect) is var waitingKey
                        && semanticActivitiesByKey.TryGetValue(waitingKey, out var waitingActivity)
                        && waitingActivity.EffectId == waitingEffect)
                    {
                        handedOffSemanticEffects.Remove(waitingEffect);
                        incomingActivity = waitingActivity.Activity;
                        incomingSemanticActivityKey = waitingKey;
                    }

                    // Handle activity that is not an independently tracked semantic check.
                    else
                    {
                        // Select the foreground activity for this event type.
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

                    // Acknowledge the pause request before the run reaches its boundary.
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

                    // Close reasoning before output of another kind.
                    if (streamingThinkingActive && domainEvent is not ModelReasoningObserved)
                    {
                        // Keep later output on a separate line.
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

                    // Collect answer deltas for incremental presentation.
                    if (domainEvent is ModelOutputObserved)
                    {
                        var modelOutput = modelAnswerCollector.Append(transcriptDelta);

                        // Queue the answer item when the collector emits one.
                        if (modelOutput is not null)
                        {
                            output.Add(modelOutput);
                            emittedModelOutput = true;
                        }
                    }

                    // Flush the pending answer before a non-answer event.
                    else
                    {
                        var pendingAnswer = modelAnswerCollector.Flush(token);

                        // Queue the completed answer before later event output.
                        if (pendingAnswer is not null)
                        {
                            output.Add(pendingAnswer);
                            emittedModelOutput = true;
                        }

                        // Report whether the user supplied steering text.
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

                        // Show reasoning only when streaming thinking is enabled.
                        if (domainEvent is ModelReasoningObserved reasoning && streamThinking)
                        {
                            var text = TerminalControlEncoder.Encode(reasoning.Text);

                            // Separate a new reasoning stream from earlier output.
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

                        // Use the shared presenter for other event types.
                        else
                        {
                            InteractionEventSegments.Append(
                                eventSegments,
                                domainEvent,
                                transcriptDelta,
                                _displayOptions.ShowOperationDurations,
                                toolProgress);
                        }

                        // Publish event metadata only with visible event content.
                        if (eventSegments.Count > 0)
                        {
                            output.Add(new PresentationTextItem(eventSegments)
                            {
                                EditFeedback = transcript.EditFeedback,
                                Notification = InteractionEventSegments.CreateNotification(domainEvent),
                                Disclosure = InteractionEventSegments.CreateDisclosure(domainEvent, eventSegments, transcript.ToolMemorySummary),
                                SourceDetail = InteractionEventSegments.GetSourceDetail(domainEvent),
                                EndsWithToolDetailPlaceholder = transcript.EndsWithToolDetailPlaceholder,
                                WakeIdleInput = false,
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

                    // Replace foreground activity when this event starts one.
                    if (incomingActivity is not null)
                    {
                        nextActivity = incomingActivity;
                        nextSemanticActivityKey = incomingSemanticActivityKey;
                    }

                    // Remove the completed check from activity tracking.
                    else if (domainEvent is SemanticCheckCompleted semanticCompleted)
                    {
                        var semanticKey = new SemanticActivityKey(
                            semanticCompleted.RunId,
                            semanticCompleted.SemanticCheckId);
                        _ = semanticActivitiesByKey.Remove(semanticKey);
                        semanticActivityOrder.Remove(semanticKey);

                        // Replace the foreground check only if that check completed.
                        if (nextSemanticActivityKey == semanticKey)
                        {
                            // Resume the latest eligible semantic check.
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

                            // Clear foreground activity when no eligible check remains.
                            else
                            {
                                nextActivity = null;
                                nextSemanticActivityKey = null;
                            }
                        }
                    }

                    // Show the latest operation when no tool activity pane is available.
                    else if (PresentationActivityRules.EndsTransientActivity(domainEvent, false) && toolSurface is null && operationActivities.Activities.Count > 0)
                    {
                        nextActivity = operationActivities.Activities[^1];
                        nextSemanticActivityKey = null;
                    }

                    // Resume thinking after a tool or compaction completes.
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

                    // Clear transient activity after its end event.
                    else if (activityEnded)
                    {
                        nextActivity = null;
                        nextSemanticActivityKey = null;
                    }

                    // Remove semantic tracking and timing for the completed run.
                    if (domainEvent is RunCompleted completed)
                    {
                        RemoveSemanticActivitiesForRun(
                            semanticActivitiesByKey,
                            semanticActivityOrder,
                            completed.RunId);
                        turnStartedTimestamp = null;
                        handedOffSemanticEffects.Clear();
                    }

                    // Retain context, steering, and completion state for this batch.
                    switch (domainEvent)
                    {
                        // Keep the latest context inspection for status and map views.
                        case ContextAssembled assembled:
                            latestContextInspection = assembled.Inspection;
                            break;

                        // Defer pause input until batch output is visible.
                        case RunSteeringPaused paused:
                            readySteeringPauses.Add(paused);
                            break;

                        // Record terminal batch state for the input-loop handoff.
                        case RunCompleted:
                            runCompletedInBatch = true;
                            completedRunDiagnostic = latestRunDiagnostic;
                            break;
                    }
                }

                // Join the outgoing activity display before publishing the batch's output.
                try
                {
                    // Stop an activity when output or a replacement requires it.
                    if (activityCompletion is not null
                        && ((output.Count > 0 && !retainActivityDuringOutput) || currentActivity != nextActivity))
                    {
                        activityCompletion.TrySetResult();
                        var completedActivityDisplayTask = activityDisplayTask;
                        activityCompletion = null;
                        activityDisplayTask = null;
                        currentActivity = null;
                        currentSemanticActivityKey = null;

                        // Join the previous display before writing new output.
                        if (completedActivityDisplayTask is not null)
                        {
                            await completedActivityDisplayTask;
                        }
                    }
                }

                // Preserve pending output when activity shutdown is cancelled.
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    await WriteCancellationSafeOutputAsync(_surface, output);
                    throw;
                }

                // Refresh tool panes only when their tracked activity changed.
                if (toolActivitiesChanged && toolSurface is not null)
                {
                    // Include progress supplied by the agent projection.
                    if (agents is not null)
                    {
                        // Refresh progress for each tracked tool before presentation.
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

                // Write visible batch output with the cancellation fallback.
                if (output.Count > 0)
                {
                    await WriteOutputWithCancellationFallbackAsync(_surface, output, token);
                }

                // Release steering pauses after their output is visible.
                foreach (var paused in readySteeringPauses)
                {
                    steeringPauses.Writer.TryWrite(paused);
                }

                // Start the next foreground activity display when needed.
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

                // Signal completion only after this batch has been presented.
                if (runCompletedInBatch)
                {
                    renderedRunCompletion?.TrySetResult(completedRunDiagnostic);
                }

                // Transfer pending reviews to the serialized input loop.
                foreach (var decision in pendingDecisions)
                {
                    decisions.Writer.TryWrite(decision);
                }
            },
            lifetime.Token);

        // Keep input processing inside the session cleanup boundary.
        try
        {
            // Accept commands and conversation input until the session stops.
            while (!lifetime.IsCancellationRequested)
            {
                await using var statusRefresh = _surface.Surface.Capabilities.SupportsRetainedStatus
                    ? new RetainedStatusRefresh(lifetime.Token)
                    : null;

                // Resolve queued host decisions before accepting more input.
                while (decisions.Reader.TryRead(out var pendingDecision))
                {
                    _ = await HandleDecisionAsync(controller, pendingDecision, lifetime.Token);
                }

                // Refresh status before reading or restoring a submission.
                InteractionInput input;

                // Refresh status and resolve restored goals before input.
                try
                {
                    // Assemble session status when the surface needs it.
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

                        // Refresh retained status while this input scope remains active.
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

                                // Limit working tree refresh frequency while input is idle.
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

                    // Check whether the resumed writable session has a goal to continue.
                    if (resumeGoalPending)
                    {
                        // Consume once before admission: failures and cancellation return to the
                        // composer rather than starting an interaction-level retry loop.
                        resumeGoalPending = false;
                        var goal = await _presenter.ManageGoalAsync(new SessionGoalCommand(sessionId, SessionGoalAction.Show), lifetime.Token);
                        continueRestoredGoal = goal.DisplayText is not null;
                    }

                    // Submit continuation for the restored goal once.
                    if (continueRestoredGoal)
                    {
                        await _surface.WriteAsync("Continuing restored goal.\n", PresentationTextRole.Status, lifetime.Token);
                        input = new InteractionInput(true, "continue", lifetime.Token);
                    }

                    // Read an ordinary submission when no restored goal must continue.
                    else
                    {
                        input = await _surface.ReadAsync(lifetime.Token);
                    }
                }

                // Leave input when the session lifetime is cancelled.
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    break;
                }

                // Refresh input after the surface yields for idle output.
                if (input.Kind == InteractionInputKind.IdleOutputYield)
                {
                    continue;
                }

                // Open the context map requested by the input surface.
                if (input.Kind == InteractionInputKind.ContextMap)
                {
                    await HandleContextCommandAsync(controller, "/context map", lifetime.Token);
                    continue;
                }

                // Return cancelled input to the composer without ending the session.
                if (!input.IsSubmitted)
                {
                    await _surface.WriteAsync(
                        "Input cancelled. Enter /quit to exit.\n",
                        PresentationTextRole.Status,
                        lifetime.Token);
                    continue;
                }

                // Separate host commands from conversation submissions.
                var submittedText = input.Text;
                var commandText = submittedText.Trim();

                // Exit the conversation on the explicit quit command.
                if (string.Equals(commandText, "/quit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                // Keep image attachments out of host command processing.
                if (input.Images.Count > 0 && commandText.StartsWith('/'))
                {
                    await _surface.Surface.RestoreSubmissionAsync(input, lifetime.Token);
                    await _surface.WriteAsync("Images belong to conversation messages. Remove attachments before running a slash command.\n", PresentationTextRole.Error, lifetime.Token);
                    continue;
                }

                var thinkingCommand = input.Kind == InteractionInputKind.ToggleThinking
                    || (commandText.StartsWith("/thinking", StringComparison.OrdinalIgnoreCase)
                        && (commandText.Length == 9 || char.IsWhiteSpace(commandText[9])));

                // Apply the requested reasoning display preference.
                if (thinkingCommand)
                {
                    var argument = input.Kind == InteractionInputKind.ToggleThinking || commandText.Length == 9
                        ? string.Empty
                        : commandText[9..].Trim();

                    // Toggle streamed reasoning when no value was supplied.
                    if (argument.Length == 0)
                    {
                        streamThinking = !streamThinking;
                    }

                    // Enable streamed reasoning on explicit request.
                    else if (string.Equals(argument, "on", StringComparison.OrdinalIgnoreCase))
                    {
                        streamThinking = true;
                    }

                    // Disable streamed reasoning on explicit request.
                    else if (string.Equals(argument, "off", StringComparison.OrdinalIgnoreCase))
                    {
                        streamThinking = false;
                    }

                    // Explain invalid thinking command arguments.
                    else
                    {
                        await _surface.WriteAsync(
                            "Usage: /thinking [on|off]\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    // Publish the reasoning display preference for future model requests.
                    _sessionPreferences?.SetIncludeReasoningText(streamThinking);
                    _agentDisplay?.IncludeReasoningText = streamThinking;
                    await _surface.WriteAsync(
                        $"Streaming thinking is {(streamThinking ? "on" : "off")}. Inclusion changes on the next model request; an in-flight request continues unchanged.\n",
                        PresentationTextRole.Status,
                        lifetime.Token);
                    continue;
                }

                // Ignore submissions with neither text nor images.
                if (string.IsNullOrEmpty(commandText) && input.Images.Count == 0)
                {
                    continue;
                }

                // Present the supported interactive commands.
                if (string.Equals(commandText, "/help", StringComparison.OrdinalIgnoreCase))
                {
                    // Use dedicated command help when the surface supports it.
                    if (_surface.Surface is IInteractionHelpSurface help)
                    {
                        await help.ShowCommandHelpAsync(InteractiveCommandCatalog.All, lifetime.Token);
                    }

                    // Write command help as ordinary text on other surfaces.
                    else
                    {
                        await _surface.WriteAsync(
                            InteractiveCommandCatalog.FormatHelp(),
                            PresentationTextRole.Status,
                            lifetime.Token);
                    }

                    continue;
                }

                // Show the built-in usage tips.
                if (string.Equals(commandText, "/tips", StringComparison.OrdinalIgnoreCase))
                {
                    await _surface.WriteAsync(TipsCatalog.FormatBullets(), PresentationTextRole.Default, lifetime.Token);
                    continue;
                }

                // Create a new durable session when lifecycle services are available.
                if (_sessionLifecycleAvailable
                    && string.Equals(commandText, "/new", StringComparison.OrdinalIgnoreCase))
                {
                    // Stop status refresh before changing session identity.
                    if (statusRefresh is not null)
                    {
                        await statusRefresh.StopAsync();
                    }

                    var result = await controller.CreateNewSessionAsync(lifetime.Token);
                    _webFetchAuthorization?.RevokeAll();
                    sessionId = result.ActiveSession.SessionId;

                    // Attach agent panes to the new session.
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

                    // Show warnings returned while creating the session.
                    foreach (var warning in result.Warnings)
                    {
                        await _surface.WriteAsync(
                            $"Warning: {warning}\n",
                            PresentationTextRole.Warning,
                            lifetime.Token);
                    }

                    continue;
                }

                // Clone the active durable session.
                if (_sessionLifecycleAvailable
                    && string.Equals(commandText, "/clone", StringComparison.OrdinalIgnoreCase))
                {
                    // Stop status refresh before changing to the clone.
                    if (statusRefresh is not null)
                    {
                        await statusRefresh.StopAsync();
                    }

                    var result = await controller.CloneSessionAsync(lifetime.Token);
                    _webFetchAuthorization?.RevokeAll();
                    sessionId = result.ActiveSession.SessionId;

                    // Attach agent panes to the cloned session.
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

                // Resume an existing durable session.
                if (_sessionLifecycleAvailable
                    && commandText.StartsWith("/resume", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 7 || char.IsWhiteSpace(commandText[7])))
                {
                    var argument = commandText.Length == 7 ? string.Empty : commandText[7..].Trim();
                    SessionId target;

                    // Let the user select a session when no identifier was supplied.
                    if (argument.Length == 0)
                    {
                        var sessions = await controller.ListResumableSessionsAsync(
                            cancellationToken: lifetime.Token);

                        // Explain when the repository has no resumable sessions.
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

                        // Leave the current session unchanged when selection is cancelled.
                        if (selected < 0)
                        {
                            continue;
                        }

                        target = sessions[selected].SessionId;
                    }

                    // Use an explicitly supplied session identifier.
                    else if (Guid.TryParse(argument, out var parsedSessionId))
                    {
                        target = new SessionId(parsedSessionId);
                    }

                    // Reject an invalid session identifier.
                    else
                    {
                        await _surface.WriteAsync(
                            "Usage: /resume [session-id]\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    // Stop status refresh before resuming another session.
                    if (statusRefresh is not null)
                    {
                        await statusRefresh.StopAsync();
                    }

                    var result = await controller.ResumeSessionAsync(target, lifetime.Token);
                    _webFetchAuthorization?.RevokeAll();
                    sessionId = result.ActiveSession.SessionId;
                    var history = await GetResumedConversationHistoryAsync(sessionId, lifetime.Token);

                    // Attach agent panes to the resumed session.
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
                    await PresentResumedConversationAsync(history, result, blockSpacing, lifetime.Token);
                    resumeGoalPending = result.ActiveSession.IsWritable;
                    continue;
                }

                // Manage authentication for the host-owned Codex provider.
                if (commandText.StartsWith("/auth", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 5 || char.IsWhiteSpace(commandText[5])))
                {
                    var arguments = commandText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                    // Reject unsupported providers, actions, or argument counts.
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

                    // Show progress before starting interactive sign-in.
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

                // Process provider catalog commands without opening model selection.
                if (commandText.StartsWith("/models ", StringComparison.OrdinalIgnoreCase))
                {
                    // Execute the requested provider catalog operation.
                    try
                    {
                        var arguments = commandText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                        // Show status for the requested provider catalog.
                        if (arguments.Length == 3 && string.Equals(arguments[1], "status", StringComparison.OrdinalIgnoreCase))
                        {
                            var status = await _presenter.GetModelCatalogStatusAsync(arguments[2], lifetime.Token);
                            await _surface.WriteAsync(status.Status + "\n", PresentationTextRole.Status, lifetime.Token);
                        }

                        // Refresh the requested provider catalog.
                        else if (arguments.Length == 3 && string.Equals(arguments[1], "refresh", StringComparison.OrdinalIgnoreCase))
                        {
                            var result = await _presenter.RefreshModelCatalogAsync(arguments[2], lifetime.Token);
                            await _surface.WriteAsync(
                                result.Status + "\n",
                                result.Refreshed ? PresentationTextRole.Status : PresentationTextRole.Error,
                                lifetime.Token);
                        }

                        // Explain the accepted catalog command syntax.
                        else
                        {
                            await _surface.WriteAsync("Usage: /models [status|refresh <provider-id>]\n", PresentationTextRole.Error, lifetime.Token);
                        }
                    }

                    // Report catalog errors without closing the composer.
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(
                            FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                // Open interactive model selection.
                if (string.Equals(commandText, "/models", StringComparison.OrdinalIgnoreCase))
                {
                    // Clear stale context inspection after a model change.
                    if (await ManageModelsAsync(lifetime.Token))
                    {
                        latestContextInspection = null;
                    }

                    continue;
                }

                // Open extension management and report access failures.
                if (string.Equals(commandText, "/extensions", StringComparison.OrdinalIgnoreCase))
                {
                    // Run extension management through the shared controller.
                    try
                    {
                        await ManageExtensionsAsync(controller, lifetime.Token);
                    }

                    // Show the access failure from extension management.
                    catch (UnauthorizedAccessException exception)
                    {
                        await _surface.WriteAsync(
                            exception.Message + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                // Open tool availability management.
                if (string.Equals(commandText, "/tools", StringComparison.OrdinalIgnoreCase))
                {
                    await ManageToolsAsync(lifetime.Token);
                    continue;
                }

                // Change code exploration output settings.
                if (TryGetCommandArgument(commandText, "/code_explore_output", out var codeExploreOutputArgument))
                {
                    await HandleCodeExploreOutputCommandAsync(
                        sessionId,
                        codeExploreOutputArgument,
                        lifetime.Token);
                    continue;
                }

                // Change code exploration inspection output settings.
                if (TryGetCommandArgument(commandText, "/code_explore_inspect", out var codeExploreInspectArgument))
                {
                    await HandleCodeExploreInspectCommandAsync(
                        sessionId,
                        codeExploreInspectArgument,
                        lifetime.Token);
                    continue;
                }

                // Manage explicit fetch authorization for this session.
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

                // Route MCP commands through the shared controller.
                if (commandText.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 4 || char.IsWhiteSpace(commandText[4])))
                {
                    await HandleMcpCommandAsync(controller, commandText, lifetime.Token);
                    continue;
                }

                // Manage scoped command approval settings.
                if (commandText.StartsWith("/command-policy", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 15 || char.IsWhiteSpace(commandText[15])))
                {
                    await HandleCommandPolicyAsync(commandText[15..].Trim(), lifetime.Token);
                    continue;
                }

                // Manage hooks for the active repository.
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

                // Manage skills under the active repository trust level.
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

                // Show tool statistics with the parsed command argument.
                if (InteractiveCommandRouter.TryParse(commandText, out var statisticsInvocation)
                    && statisticsInvocation is { } toolStatistics
                    && string.Equals(toolStatistics.Descriptor.Name, "/toolstats", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleToolStatisticsCommandAsync(sessionId, activeRepository?.Repository?.RepositoryPath, toolStatistics.Argument, lifetime.Token);
                    continue;
                }

                // Manage memories for the active repository.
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

                // Route context inspection commands to the shared handler.
                if (commandText.StartsWith("/context", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 8 || char.IsWhiteSpace(commandText[8])))
                {
                    await HandleContextCommandAsync(controller, commandText, lifetime.Token);
                    continue;
                }

                // Show and manage delegated agent activity.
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

                // Manage the session mutation approval policy.
                if (commandText.StartsWith("/policy", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 7 || char.IsWhiteSpace(commandText[7])))
                {
                    await HandlePolicyCommandAsync(commandText, lifetime.Token);
                    continue;
                }

                // Route presentation-local commands to the active frontend.
                if (InteractiveCommandRouter.TryParse(commandText, out var frontendInvocation)
                    && frontendInvocation is { Descriptor.IsFrontendLocal: true })
                {
                    // Report commands that the active frontend cannot handle.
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

                // Open a repository through the shared trust and solution workflow.
                if (commandText.StartsWith("/open", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 5 || char.IsWhiteSpace(commandText[5])))
                {
                    var openPath = commandText.Length == 5
                        ? string.Empty
                        : commandText[5..].Trim();

                    // Request a path when the command has no argument.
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

                    // Cancel repository opening when no path was supplied.
                    if (string.IsNullOrWhiteSpace(openPath))
                    {
                        await _surface.WriteAsync(
                            "Repository open cancelled.\n",
                            PresentationTextRole.Status,
                            lifetime.Token);
                        continue;
                    }

                    // Open the repository and update the active projection.
                    try
                    {
                        // Stop status refresh before changing repository identity.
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

                        // Update session state only after a repository was opened.
                        if (result.Repository is { } openedRepository)
                        {
                            sessionId = controller.SessionId ?? sessionId;
                            _webFetchAuthorization?.RevokeAll();
                            latestContextInspection = null;
                            snapshot = await controller.RenderAsync(lifetime.Token);

                            // Attach agent panes to the repository session.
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

                    // Report repository open failure and keep input available.
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(
                            FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                // Apply a trust choice through the repository open workflow.
                if (commandText.StartsWith("/trust", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 6 || char.IsWhiteSpace(commandText[6])))
                {
                    // Require an open repository before changing its trust.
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

                    // Reject an invalid or cancelled trust choice.
                    if (trust is null)
                    {
                        await _surface.WriteAsync(
                            "Trust change cancelled or invalid. Enter /help for supported levels.\n",
                            PresentationTextRole.Error,
                            lifetime.Token);
                        continue;
                    }

                    // Reopen the repository with the requested trust level.
                    try
                    {
                        var previousTrust = openRepository.Trust.Level;

                        // Stop status refresh before reopening the repository with new trust.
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

                    // Report failed trust changes without ending the session.
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(
                            FormatStatusError(exception) + Environment.NewLine,
                            PresentationTextRole.Error,
                            lifetime.Token);
                    }

                    continue;
                }

                // Change the session reasoning preference.
                if (commandText.StartsWith("/reasoning", StringComparison.OrdinalIgnoreCase)
                    && (commandText.Length == 10 || char.IsWhiteSpace(commandText[10])))
                {
                    await HandleReasoningCommandAsync(commandText, lifetime.Token);
                    continue;
                }

                // Manage the repository semantic workload resolver setting.
                if (InteractiveCommandRouter.TryParse(commandText, out var resolverCommand)
                    && resolverCommand is { Descriptor.Name: "/workload_resolver" })
                {
                    // Read or update resolver settings through the host presenter.
                    try
                    {
                        var workspaceId = activeRepository?.Repository?.WorkspaceId ?? throw new InvalidOperationException("Open a repository first.");

                        // Parse resolver status, enable, or disable requests.
                        bool? choice = resolverCommand.Argument.ToLowerInvariant() switch
                        {
                            "" or "status" => null,
                            "enable" => true,
                            "disable" => false,
                            _ => throw new ArgumentException(resolverCommand.Descriptor.Usage),
                        };
                        var saved = await _presenter.WorkloadResolverAsync(new(workspaceId, choice), lifetime.Token);

                        // Format the effective resolver setting for the user.
                        var state = saved switch { true => "enabled", false => "disabled", null => "SDK default" };
                        var effect = choice.HasValue ? " Applies on the next full semantic load." : string.Empty;
                        await _surface.WriteAsync($"Repository semantic workload resolver: {state}.{effect}\n", PresentationTextRole.Status, lifetime.Token);
                    }

                    // Report invalid resolver requests or repository state.
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync(FormatStatusError(exception) + Environment.NewLine, PresentationTextRole.Error, lifetime.Token);
                    }

                    continue;
                }

                // Request semantic refresh through the shared controller.
                if (string.Equals(commandText, "/semantic_refresh", StringComparison.OrdinalIgnoreCase))
                {
                    // Request semantic refresh for the current repository.
                    try
                    {
                        _ = await controller.ForceSemanticRefreshAsync(lifetime.Token);
                    }

                    // Explain when no repository solution can be refreshed.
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

                    // Leave refresh failure reporting to the host event path.
                    catch (InvalidOperationException)
                    {
                        // The host publishes one bounded SemanticRefreshFailed event before the command faults.
                    }

                    continue;
                }

                // Request explicit approval before accepting a new validation baseline.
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

                    // Leave the diagnostic baseline unchanged without explicit confirmation.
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

                    // Report recovery failure without claiming validation success.
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        await _surface.WriteAsync("Validation baseline recovery failed: " + FormatStatusError(exception) + Environment.NewLine, PresentationTextRole.Error, lifetime.Token);
                    }

                    continue;
                }

                // Manage the session goal and translate continuation into conversation work.
                if (TryGetCommandArgument(commandText, "/goal", out var goalArgument))
                {
                    // Return to input unless the goal command requests continuation.
                    if (!await HandleGoalCommandAsync(sessionId, goalArgument, lifetime.Token))
                    {
                        continue;
                    }

                    submittedText = "continue";
                }

                // Reject unrecognized host commands instead of sending them to the model.
                else if (commandText.StartsWith('/'))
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

                // Submit conversation work through the shared run controller.
                try
                {
                    await EnsureCurrentUserUrlConsentAsync(submittedText, operation.Token);

                    // Start the agent workspace turn before submitting conversation work.
                    if (_surface.Surface is IAgentWorkspaceSurface workspace)
                    {
                        await workspace.BeginUserTurnAsync(sessionId, operation.Token);
                    }

                    // Track terminal output separately from engine completion.
                    renderedRunCompletion = new TaskCompletionSource<string?>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    runCompletionQueued = false;
                    _ = await controller.SubmitAsync(submittedText, input.Images, operation.Token);
                    waitTask = controller.WaitForActiveRunAsync(operation.Token);
                    var awaitingMutationReview = false;
                    var activeInput = _surface.BeginActiveRunInput(_timeProvider);
                    var activeInputTask = activeInput?.ReadAsync(operation.Token);
                    Task<RunSteeringPauseWaitResult>? steeringWaitTask = null;
                    Task<RunSteeringPaused>? steeringRenderedTask = null;
                    CancellationTokenSource? steeringRenderedCancellation = null;
                    SteeringPauseId? pendingSteeringPauseId = null;

                    // Coordinate live input, review, and steering during the run.
                    try
                    {
                        // Show inline run hints when the surface cannot retain them.
                        if (activeInput is not null && !_surface.Surface.Capabilities.SupportsRetainedRunHints)
                        {
                            await _surface.WriteAsync(
                                "ENTER to steer; ESC-ESC to cancel\n",
                                PresentationTextRole.Status,
                                operation.Token);
                        }

                        // Process active input until engine work and mutation review are complete.
                        while (!waitTask.IsCompleted || awaitingMutationReview)
                        {
                            // Propagate engine failure before processing more input.
                            if (waitTask.IsFaulted)
                            {
                                _ = await waitTask;
                            }

                            // Capture the wakeup before consuming readiness. A completion between
                            // this check and Task.WhenAny must remain in the wait set.
                            var pendingSteeringTask = SteeringPauseWaitSnapshot.Capture(steeringWaitTask, steeringRenderedTask).PendingTask;

                            // Reconcile a completed steering readiness wait.
                            if (steeringWaitTask?.IsCompleted == true)
                            {
                                var pauseResult = await steeringWaitTask;

                                // Release pause tracking when the engine cannot pause.
                                if (pauseResult.Status != RunSteeringPauseWaitStatus.Ready)
                                {
                                    await CancelAndDisposeAsync(steeringRenderedCancellation);
                                    steeringWaitTask = null;
                                    steeringRenderedTask = null;
                                    steeringRenderedCancellation = null;
                                    pendingSteeringPauseId = null;
                                }

                                // Open steering input only after pause readiness and output are complete.
                                else if (steeringRenderedTask?.IsCompleted == true
                                    && pendingSteeringPauseId is { } readyPauseId)
                                {
                                    _ = await steeringRenderedTask;
                                    await DisposeActiveRunInputAsync(activeInput, activeInputTask);
                                    activeInput = null;
                                    activeInputTask = null;
                                    string? steeringText = null;
                                    await _surface.SetPromptAsync("steer > ", operation.Token);

                                    // Collect steering under the temporary prompt.
                                    try
                                    {
                                        // Read supported commands until steering is submitted or dismissed.
                                        while (true)
                                        {
                                            var steeringInput = await InteractionInputReader.ReadSecondaryAsync(
                                                _surface,
                                                null,
                                                PresentationTextRole.Status,
                                                ComposerPurpose.Steering,
                                                operation.Token);

                                            // Dismiss steering input when the user cancels it.
                                            if (!steeringInput.IsSubmitted)
                                            {
                                                break;
                                            }

                                            // Continue reading after a thinking display toggle.
                                            if (steeringInput.Kind == InteractionInputKind.ToggleThinking)
                                            {
                                                continue;
                                            }

                                            var steeringCommand = steeringInput.Text.Trim();

                                            // Permit agent inspection without submitting steering text.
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

                                            // Permit goal management while the run is paused.
                                            if (TryGetCommandArgument(steeringCommand, "/goal", out var activeGoalArgument))
                                            {
                                                // Resume the run when the goal command requests continuation.
                                                if (await HandleGoalCommandAsync(sessionId, activeGoalArgument, operation.Token))
                                                {
                                                    break;
                                                }

                                                continue;
                                            }

                                            // Reject commands that are not supported during steering.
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

                                    // Restore the ordinary prompt after steering input.
                                    finally
                                    {
                                        // Restore the repository prompt after steering input.
                                        if (activeRepository?.Repository?.RepositoryPath is { } activePath)
                                        {
                                            await SetRepositoryPromptAsync(activePath, CancellationToken.None);
                                        }

                                        // Restore the default prompt when no repository is open.
                                        else
                                        {
                                            await _surface.SetPromptAsync(
                                                "threadsmith > ",
                                                CancellationToken.None);
                                        }
                                    }

                                    // Submit steering and release its completed pause state.
                                    _ = await controller.SubmitActiveRunSteeringAsync(
                                        readyPauseId,
                                        steeringText,
                                        operation.Token);
                                    await CancelAndDisposeAsync(steeringRenderedCancellation);
                                    steeringWaitTask = null;
                                    steeringRenderedTask = null;
                                    steeringRenderedCancellation = null;
                                    pendingSteeringPauseId = null;

                                    // Restore active input if steering resumes an unfinished run.
                                    if (!waitTask.IsCompleted)
                                    {
                                        activeInput = _surface.BeginActiveRunInput(_timeProvider);
                                        activeInputTask = activeInput?.ReadAsync(operation.Token);
                                    }

                                    continue;
                                }
                            }

                            // Wait on input, review, rendering, and steering together.
                            var decisionAvailableTask = decisions.Reader
                                .WaitToReadAsync(operation.Token)
                                .AsTask();
                            var pendingTasks = new List<Task>
                            {
                                decisionAvailableTask,
                                drainTask,
                            };

                            // Wait for engine completion only outside a pending review.
                            if (!awaitingMutationReview)
                            {
                                pendingTasks.Add(waitTask);
                            }

                            // Include input signals while an active input lease exists.
                            if (activeInputTask is not null)
                            {
                                pendingTasks.Add(activeInputTask);
                            }

                            // Observe context map completion with other active work.
                            if (contextMapPresentation is not null)
                            {
                                pendingTasks.Add(contextMapPresentation);
                            }

                            // Include the next steering readiness or rendering boundary.
                            if (pendingSteeringTask is not null)
                            {
                                pendingTasks.Add(pendingSteeringTask);
                            }

                            var completed = await Task.WhenAny(pendingTasks);

                            // Release the finished context map before waiting again.
                            if (completed == contextMapPresentation)
                            {
                                await contextMapPresentation;
                                contextMapPresentation = null;
                                continue;
                            }

                            // Observe the completed event drain before continuing.
                            if (completed == drainTask)
                            {
                                await drainTask;
                            }

                            // Leave active input when the engine wait completes.
                            if (completed == waitTask)
                            {
                                break;
                            }

                            // Consume the input signal and start its next read.
                            if (completed == activeInputTask && activeInput is not null)
                            {
                                var signal = await activeInputTask;
                                activeInputTask = activeInput.ReadAsync(operation.Token);

                                // Open at most one context map during the active run.
                                if (signal == ActiveRunInputSignal.ContextMap && contextMapPresentation is null)
                                {
                                    contextMapPresentation = HandleContextCommandAsync(controller, "/context map", lifetime.Token);
                                }

                                // Cancel the active operation on the surface cancellation signal.
                                if (signal == ActiveRunInputSignal.CancellationRequested)
                                {
                                    await operation.CancelAsync();
                                    operation.Token.ThrowIfCancellationRequested();
                                }

                                // Request only one steering pause at a time.
                                if (signal == ActiveRunInputSignal.SteeringRequested
                                    && pendingSteeringPauseId is null)
                                {
                                    var request = await controller.RequestActiveRunSteeringPauseAsync(
                                        operation.Token);

                                    // Track the accepted pause until both readiness and rendering complete.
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

                            // Suspend active input while the user reviews host decisions.
                            if (completed == decisionAvailableTask)
                            {
                                // Stop waiting when the decision channel closes.
                                if (!await decisionAvailableTask)
                                {
                                    break;
                                }

                                await DisposeActiveRunInputAsync(activeInput, activeInputTask);
                                activeInput = null;
                                activeInputTask = null;

                                // Resolve all queued mutation decisions in order.
                                while (decisions.Reader.TryRead(out var decision))
                                {
                                    var decisionResult = await HandleDecisionAsync(
                                        controller,
                                        decision,
                                        operation.Token);
                                    awaitingMutationReview = decisionResult
                                        == InteractiveDecisionResult.AwaitingMutationReview;
                                }

                                // Resume active-run input after review if the run continues.
                                if (!waitTask.IsCompleted)
                                {
                                    activeInput = _surface.BeginActiveRunInput(_timeProvider);
                                    activeInputTask = activeInput?.ReadAsync(operation.Token);
                                }
                            }
                        }
                    }

                    // Release input and steering resources on every exit.
                    finally
                    {
                        await DisposeActiveRunInputAsync(activeInput, activeInputTask);
                        await CancelAndDisposeAsync(steeringRenderedCancellation);
                    }

                    _ = await waitTask;

                    // Join terminal event rendering before returning control to the ordinary composer.
                    var renderingTask = renderedRunCompletion.Task.WaitAsync(operation.Token);
                    var completedTask = await Task.WhenAny(renderingTask, drainTask);

                    // Observe an event-drain failure before waiting for rendered completion.
                    if (completedTask == drainTask)
                    {
                        await drainTask;
                    }

                    await renderingTask;
                    renderedRunCompletion = null;
                }

                // Restore cancelled input and join terminal run output.
                catch (OperationCanceledException) when (operation.IsCancellationRequested)
                {
                    await _surface.Surface.RestoreSubmissionAsync(input, CancellationToken.None);
                    _ = await controller.CancelActiveRunAsync(CancellationToken.None);

                    // Wait for cancellation output before returning to the composer.
                    if (renderedRunCompletion is not null)
                    {
                        var cancelledRendering = renderedRunCompletion.Task;
                        var cancellationDrain = await Task.WhenAny(cancelledRendering, drainTask);

                        // Observe the event drain when it completes before cancellation output.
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

                // Restore input and avoid duplicate engine error output.
                catch (Exception exception) when (!drainTask.IsFaulted)
                {
                    await _surface.Surface.RestoreSubmissionAsync(input, lifetime.Token);
                    string? renderedDiagnostic = null;

                    // Join queued terminal output for an engine failure.
                    if (waitTask?.IsFaulted == true
                        && runCompletionQueued
                        && renderedRunCompletion is not null)
                    {
                        // Normal engine failures queue their terminal events before faulting the waiter.
                        // Join rendering before deciding whether the exception needs a fallback message.
                        var renderingTask = renderedRunCompletion.Task.WaitAsync(lifetime.Token);
                        var completedTask = await Task.WhenAny(renderingTask, drainTask);

                        // Observe a failed event drain before awaiting terminal output.
                        if (completedTask == drainTask)
                        {
                            await drainTask;
                        }

                        renderedDiagnostic = await renderingTask;
                        renderedRunCompletion = null;
                    }

                    // Report a fallback error only when rendering did not already show it.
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

        // Close run work and presentation resources on every exit path.
        finally
        {
            // Cancel remaining run work before closing presentation.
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

            // Join activity and event output before final cleanup.
            try
            {
                await Task.WhenAll(finalActivityDisplayTask, drainTask);
            }

            // Accept event-drain cancellation from session shutdown.
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // Session cancellation intentionally ends the event-drain loop.
            }

            // Complete surface cleanup after joining display tasks.
            finally
            {
                // Clear retained activity and flush the buffered answer.
                try
                {
                    // Clear retained tool activity during shutdown.
                    if (toolSurface is not null)
                    {
                        await toolSurface.PresentToolActivitiesAsync([], CancellationToken.None);
                    }

                    var finalAnswer = FlushFinalAnswerForShutdown(modelAnswerCollector);

                    // Write any answer content still buffered at shutdown.
                    if (finalAnswer is not null)
                    {
                        await _surface.WriteOutputAsync([finalAnswer], CancellationToken.None);
                    }
                }

                // End the lifetime even if final output fails.
                finally
                {
                    await lifetime.CancelAsync();

                    // Join any context map closed by lifetime cancellation.
                    if (contextMapPresentation is not null)
                    {
                        // Observe the retained modal after cancelling its lifetime.
                        try
                        {
                            await contextMapPresentation;
                        }

                        // Accept modal cancellation during session shutdown.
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
        // Skip cancellation when no linked source exists.
        if (source is null)
        {
            return;
        }

        // Cancel owned work before disposing its linked source.
        await source.CancelAsync();
        source.Dispose();
    }

    /// <summary>Releases one active-run input lease and observes its outstanding read.</summary>
    internal static async Task DisposeActiveRunInputAsync(
        IActiveRunInputLease? session,
        Task<ActiveRunInputSignal>? readTask)
    {
        // Skip cleanup when no active input lease exists.
        if (session is null)
        {
            return;
        }

        // Release the lease before observing its final pending read.
        await session.DisposeAsync();

        // Observe the read started by this lease before releasing ownership.
        if (readTask is not null)
        {
            // Observe the read owned by this input lease.
            try
            {
#pragma warning disable VSTHRD003 // The shell started and owns the one active-input read task.
                _ = await readTask;
#pragma warning restore VSTHRD003
            }

            // Accept cancellation caused by releasing the input lease.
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
        // Ignore unrelated pauses until the requested pause is rendered.
        await foreach (var paused in reader.ReadAllAsync(cancellationToken))
        {
            // Return only the pause whose output the caller awaits.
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

        // Attempt normal output admission with caller cancellation.
        try
        {
            await surface.WriteOutputAsync(output, cancellationToken);
        }

        // Preserve output as source when normal admission is cancelled.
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

        // Replace rich Markdown with cancellation-safe source output.
        PresentationItem[] safeOutput =
        [
            .. output.Select(item => item is PresentationMarkdownItem markdownOutput
                ? new PresentationSourceItem(
                    markdownOutput.RawSource,
                    markdownOutput.SafeSource,
                    markdownOutput.StartsAnswerBlock)
                : item),
        ];

        // Avoid a surface write when no output items remain.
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
        // Skip the branch query when Git or the repository is unavailable.
        if (gitQueries is null || !repositoryIsOpen)
        {
            return null;
        }

        // Read the branch name for the status display.
        try
        {
            return await gitQueries.GetCurrentBranchAsync(repositoryPath, cancellationToken);
        }

        // Omit the branch when Git cannot complete the query.
        catch (InvalidOperationException)
        {
            return null;
        }

        // Omit branch data that cannot be read.
        catch (InvalidDataException)
        {
            return null;
        }

        // Keep status available after a Git I/O failure.
        catch (IOException)
        {
            return null;
        }

        // Keep status available when Git access is denied.
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        // Omit the branch when the Git query times out.
        catch (TimeoutException)
        {
            return null;
        }

        // Keep status available when the Git process cannot run.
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
        // Split the command into exact URLs before validation.
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        var directUrls = commandText.Length == 16 ? string.Empty : commandText[16..].Trim();
        var authorizationChain = directUrls.Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Reject a missing service, repository, or URL chain.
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

        // Enforce current limits before granting exact URL authority.
        var maximumUrlCount = _webFetchAuthorization.MaximumDirectUrlCount;

        // Reject chains that exceed the current URL limit.
        if (authorizationChain.Length > maximumUrlCount)
        {
            await _surface.WriteAsync(
                $"A direct fetch chain accepts at most {maximumUrlCount} URLs under current repository limits.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Grant the validated chain and report its one-shot scope.
        try
        {
            _webFetchAuthorization.GrantDirectUrlChain(repositoryRoot, sessionId, authorizationChain);
            await _surface.WriteAsync(
                "Authorized one exact invocation-bound GET URL chain for one web_request invocation.\n",
                PresentationTextRole.Status,
                cancellationToken);
        }

        // Report URL authorization failures without leaving the command loop.
        catch (WebFetchException exception)
        {
            await _surface.WriteAsync(exception.Message + "\n", PresentationTextRole.Error, cancellationToken);
        }

        // Report an authorization chain that violates current limits.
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

        // Derive savings and duration from the completed operation.
        var savings = Math.Max(0, completed.BeforeInputTokens - completed.AfterInputTokens);
        var percentage = completed.BeforeInputTokens == 0
            ? 0
            : savings * 100d / completed.BeforeInputTokens;
        var label = completed.Status == ActiveTurnCompactionInspectionStatus.Completed
            ? "CONTEXT COMPACTED"
            : $"CONTEXT COMPACTION {completed.Status}";

        // Include elapsed duration only when requested and measured.
        var duration = showOperationDuration
            && completed.DurationMilliseconds is { } milliseconds
            && OperationDurationFormatter.TryFormat(milliseconds, out var formatted)
                ? $"; {formatted}"
                : string.Empty;

        // Show operation metadata without compacted content.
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
        // Show compaction accounting without retained summary content.
        return activeTurn is null
            ? string.Empty
            : $"  active-turn {activeTurn.Status}: input {activeTurn.BeforeInputTokens}"
                + (activeTurn.AfterInputTokens is { } afterTokens ? $" -> {afterTokens}" : string.Empty)
                + $"; estimated pressure input {activeTurn.PressureInputTokens ?? activeTurn.BeforeInputTokens}"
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
        // Choose the disclosure for the tool's outbound service.
        return toolId.ToLowerInvariant() switch
        {
            // Disclose the read-only PR retrieval route.
            "pr_fetch" => "Fetch Pull Request contacts the selected configured PR provider using host-managed credentials when configured. PR metadata, changed files and diff content are retrieved and supplied to the model as untrusted evidence. This tool cannot post reviews or modify repositories. Grant this repository-bound consent?",

            // Disclose the issue-description retrieval route.
            "jira" => "Jira contacts the selected configured Jira Cloud account using a host-managed API token. The requested issue identity, summary and description are retrieved and supplied to the model as untrusted evidence. This tool cannot search, edit, comment on or transition tickets. Grant this repository-bound consent?",

            // Disclose search and one-shot public URL retrieval for web tools.
            _ => "Web Search may send query text to the configured provider. Selected results may be retrieved. An exact public HTTPS URL in your current request may be contacted only if the model invokes web_request with GET; model-proposed destinations require separate inline approval. Fetched content is untrusted and supplied to the model. Grant this repository-bound consent?",
        };
    }

    private async Task EnsureCurrentUserUrlConsentAsync(
        string rawMessage,
        CancellationToken cancellationToken)
    {
        // Ask only when an enabled tool needs consent for a current URL.
        if (_toolStateManager?.IsEnabled("web_request") != true
            || !_toolStateManager.RequiresCurrentMessageUrlConsent()
            || !_toolStateManager.HasCurrentMessageUrlCandidate(rawMessage))
        {
            return;
        }

        // Present the revised disclosure before granting URL authority.
        var decision = await _surface.SelectAsync(
            "Threadsmith may send search terms to the configured provider, retrieve selected results, and contact an exact public HTTPS URL in your current request only if the model invokes web_request with GET. Model-proposed destinations require separate inline approval. Fetched content is untrusted and supplied to the model. Enable this revised repository-bound consent?",
            ["No — continue without current-message URL authority", "Yes — enable the documented one-shot route"],
            cancellationToken);

        // Enable the route only after explicit user consent.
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
        // Reserve the modal surface for the fetch approval request.
        await _modalGate.WaitAsync(cancellationToken);

        // Keep the gate owned until the approval interaction completes.
        try
        {
            return await DirectFetchApprovalInteraction.RequestAsync(_surface, request, cancellationToken);
        }

        // Release the modal surface after approval or failure.
        finally
        {
            _modalGate.Release();
        }
    }

    private async Task<bool> ManageModelsAsync(CancellationToken cancellationToken)
    {
        // Stop when this session cannot change the active model.
        if (!_activeModelSelectionAvailable)
        {
            await _surface.WriteAsync(
                "Model selection is not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return false;
        }

        // List configured models with the active selection marked.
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

        // Leave the current model unchanged when selection is cancelled.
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

        // Explain the reasoning fallback for the selected model.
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

        // Report a model choice that could not be saved.
        if (!result.Persisted)
        {
            await _surface.WriteAsync(
                (result.Diagnostic ?? "Repository model persistence failed.") + Environment.NewLine,
                PresentationTextRole.Error,
                cancellationToken);
        }

        // Return whether the effective model selection changed.
        return result.Changed;
    }

    private async Task ManageToolsAsync(CancellationToken cancellationToken)
    {
        // Stop when this session has no tool management service.
        if (_toolStateManager is null)
        {
            await _surface.WriteAsync(
                "Tool management is not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        // Use the toggle surface when it is available.
        if (_surface.Surface is IInteractionToggleSurface toggles)
        {
            var catalog = _toolStateManager.GetAllStates();

            // Skip the dialog when there are no tools to show.
            if (catalog.Count == 0)
            {
                return;
            }

            // Bind visible tools to the shared toggle handler.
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

        // Keep the inline tool menu open until exit or cancellation.
        while (!cancellationToken.IsCancellationRequested)
        {
            // Read current tool state for each menu selection.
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

            // Return when the user leaves the tool menu.
            if (selected < 0 || selected >= states.Count)
            {
                return;
            }

            // Resolve the selected tool before checking host restrictions.
            var state = states[selected];

            // Keep host-required tools enabled.
            if (state.Essential)
            {
                await _surface.WriteAsync(
                    $"{state.DisplayName} is essential and cannot be disabled.{Environment.NewLine}",
                    PresentationTextRole.Status,
                    cancellationToken);
                continue;
            }

            // Apply the requested change without ending the tool menu on failure.
            try
            {
                // Disable a tool that is already enabled.
                if (state.Enabled)
                {
                    await _toolStateManager.DisableAsync(state.Id, cancellationToken);
                }

                // Check consent before enabling a disabled tool.
                else
                {
                    // Ask for consent when the tool can contact an external service.
                    if (state.ConsentRequired)
                    {
                        var confirmation = await _surface.SelectAsync(
                            GetOutboundConsentPrompt(state.Id),
                            ["No — keep disabled", "Yes — grant consent and enable"],
                            cancellationToken);

                        // Leave the tool disabled when consent is not granted.
                        if (confirmation != 1)
                        {
                            continue;
                        }

                        // Save consent and enable the selected tool.
                        await _toolStateManager.GrantConsentAndEnableAsync(
                            state.Id,
                            retrievalDisclosureAcknowledged: true,
                            currentMessageUrlDisclosureAcknowledged: true,
                            cancellationToken: cancellationToken);
                    }

                    // Enable tools that do not need additional consent.
                    else
                    {
                        await _toolStateManager.EnableAsync(state.Id, cancellationToken);
                    }
                }

                // Confirm the completed tool state change.
                await _surface.WriteAsync(
                    $"{state.DisplayName} {(state.Enabled ? "disabled" : "enabled")}.{Environment.NewLine}",
                    PresentationTextRole.Status,
                    cancellationToken);
            }

            // Report a failed state update and keep the menu available.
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
        // Reject unknown output formats before updating the session.
        if (!CodeExploreOutputOptions.TryParseOutputFormat(argument, out var outputFormat))
        {
            await _surface.WriteAsync(
                "Usage: /code_explore_output {structured|markdown}\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Apply the validated format to this session only.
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
        // Parse the requested inspection state before changing session options.
        bool inspect;

        // Enable inspection for the explicit on value.
        if (string.Equals(argument, "on", StringComparison.OrdinalIgnoreCase))
        {
            inspect = true;
        }

        // Disable inspection for the explicit off value.
        else if (string.Equals(argument, "off", StringComparison.OrdinalIgnoreCase))
        {
            inspect = false;
        }

        // Reject values that do not name an inspection state.
        else
        {
            await _surface.WriteAsync(
                "Usage: /code_explore_inspect {on|off}\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Apply the validated inspection switch to this session only.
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
        // Validate the goal command before changing session state.
        var command = GoalCommandParser.Parse(sessionId, argument);

        // Leave the goal unchanged when command parsing fails.
        if (command is null)
        {
            await _surface.WriteAsync($"Usage: {GoalCommandParser.Usage}\n", PresentationTextRole.Warning, cancellationToken);
            return false;
        }

        // Apply the goal operation and report the resulting state.
        try
        {
            var result = await _presenter.ManageGoalAsync(command, cancellationToken);
            var status = result.DisplayText is { } text
                ? $"Current goal: {text}"
                : result.WasCancelled ? "Goal cancelled." : "No active goal.";
            await _surface.WriteAsync(status + "\n", PresentationTextRole.Status, cancellationToken);
            return command.Action == SessionGoalAction.Set;
        }

        // Report a goal operation that is not valid for the current state.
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
        // Accept the command without an argument.
        if (string.Equals(commandText, command, StringComparison.OrdinalIgnoreCase))
        {
            argument = string.Empty;
            return true;
        }

        // Require a whitespace boundary before accepting an argument.
        if (commandText.StartsWith(command, StringComparison.OrdinalIgnoreCase)
            && commandText.Length > command.Length
            && char.IsWhiteSpace(commandText[command.Length]))
        {
            argument = commandText[command.Length..].Trim();
            return true;
        }

        // Clear the output when the command does not match.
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
        // Find the newest semantic activity that is still owned here.
        for (var index = activityOrder.Count - 1; index >= 0; index--)
        {
            var candidate = activityOrder[index];

            // Exclude effects already handed to another activity owner.
            if (activitiesByKey.TryGetValue(candidate, out var state)
                && (state.EffectId is not { } effectId || !handedOffEffects.Contains(effectId)))
            {
                activity = state.Activity;
                key = candidate;
                return true;
            }
        }

        // Clear the outputs when no eligible semantic activity remains.
        key = default;
        activity = null;
        return false;
    }

    private static void RemoveSemanticActivitiesForRun(
        IDictionary<SemanticActivityKey, (InteractionActivity Activity, Guid? EffectId)> activitiesByKey,
        IList<SemanticActivityKey> activityOrder,
        RunId runId)
    {
        // Remove entries backwards to keep remaining indices valid.
        for (var index = activityOrder.Count - 1; index >= 0; index--)
        {
            var key = activityOrder[index];

            // Clear both activity indexes for this run.
            if (key.RunId == runId)
            {
                activityOrder.RemoveAt(index);
                activitiesByKey.Remove(key);
            }
        }
    }

    private static InteractionSelectionOption FormatSessionChoice(SessionCatalogEntry entry, SessionId activeSessionId)
    {
        // Build session labels without using them as durable identity.
        var current = entry.SessionId == activeSessionId ? " (current)" : string.Empty;
        var clone = entry.CloneSourceSessionId is null ? string.Empty : " (clone)";
        var preview = string.IsNullOrWhiteSpace(entry.Preview) ? "no visible messages" : entry.Preview;
        var model = entry.ModelSelection is null
            ? "unknown model"
            : $"{entry.ModelSelection.ProviderId}/{entry.ModelSelection.ProfileId.Value:D} ({entry.ModelSelection.ReasoningLevel.ToLowerInvariant()})";

        // Keep durable identity separate from preview and model details.
        var id = entry.SessionId.Value.ToString("D");
        return new InteractionSelectionOption(id, $"{entry.State}{current}{clone} · {entry.UpdatedAt:u} · {id}\nPreview: {preview}")
        {
            Details = $"Model: {model}",
        };
    }

    private static string FormatToolChoice(ToolStateEntry state)
    {
        // Include tool availability, source, and host-required state in the choice label.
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
        // Parse MCP arguments before selecting a management action.
        var argumentsText = commandText.Length == 4 ? string.Empty : commandText[4..].Trim();
        var parsedParts = SplitMcpArguments(argumentsText);

        // Reject unmatched quotes before interpreting the command.
        if (parsedParts is null)
        {
            await _surface.WriteAsync(
                "MCP arguments contain an unmatched quote.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Resolve the management action from validated MCP arguments.
        var parts = parsedParts;
        var actionText = parts.Length == 0 ? "list" : parts[0].ToLowerInvariant();

        // Map supported verbs to host management operations.
        McpManagementAction? action = actionText switch
        {
            // Read configured connection summaries.
            "list" => McpManagementAction.List,

            // Read one profile's detailed state.
            "inspect" => McpManagementAction.Inspect,

            // Start the selected profile's connection.
            "connect" => McpManagementAction.Connect,

            // Stop the selected profile's connection.
            "disconnect" => McpManagementAction.Disconnect,

            // Replace the selected profile's current connection.
            "reconnect" => McpManagementAction.Reconnect,

            // Read the active capability catalog.
            "capabilities" => McpManagementAction.ListCapabilities,

            // Read one exact capability contract.
            "capability" => McpManagementAction.InspectCapability,

            // Enable the selected MCP tool.
            "enable" => McpManagementAction.EnableTool,

            // Disable the selected MCP tool.
            "disable" => McpManagementAction.DisableTool,

            // Admit the explicit resource-read action.
            "resource" when parts.ElementAtOrDefault(1)?.Equals("read", StringComparison.OrdinalIgnoreCase) is true
                => McpManagementAction.ReadResource,

            // Admit the explicit prompt-retrieval action.
            "prompt" when parts.ElementAtOrDefault(1)?.Equals("get", StringComparison.OrdinalIgnoreCase) is true
                => McpManagementAction.GetPrompt,

            // Authenticate the selected profile.
            "auth" => McpManagementAction.Authenticate,

            // Remove the selected profile's local identity.
            "logout" => McpManagementAction.Logout,

            // Revoke the selected profile's remote identity.
            "revoke" => McpManagementAction.Revoke,

            // Replace the selected profile's authenticated account.
            "switch-account" => McpManagementAction.SwitchAccount,

            // Run the selected profile's diagnostic operation.
            "diagnose" => McpManagementAction.Diagnose,

            // Leave unknown actions unresolved for command validation.
            _ => null,
        };

        // Report unknown MCP actions before constructing a request.
        if (action is null)
        {
            await _surface.WriteAsync(
                "Usage: /mcp [list|inspect|connect|disconnect|reconnect|capabilities|capability|enable|disable|resource read|prompt get|auth|logout|revoke|switch-account|diagnose] [profile] [capability] [key=value ...]\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Use connection toggles for the list action when supported.
        if (action == McpManagementAction.List && _surface.Surface is IInteractionToggleSurface connectionToggles)
        {
            // Reject extra arguments for the connection list.
            if (parts.Length > 1)
            {
                await _surface.WriteAsync("Usage: /mcp [list]\n", PresentationTextRole.Error, cancellationToken);
                return;
            }

            // Read profile state for the connection toggle view.
            var catalog = await controller.ManageMcpAsync(new McpManagementRequest { Action = McpManagementAction.List }, cancellationToken);

            // Open toggles only for a successful nonempty profile list.
            if (catalog.Succeeded && catalog.Profiles.Count > 0)
            {
                await ManageMcpConnectionTogglesAsync(controller, connectionToggles, catalog.Profiles, cancellationToken);
            }

            // Show the catalog outcome when no toggle list can be opened.
            else
            {
                await _surface.WriteAsync(FormatMcpResult(catalog), catalog.Succeeded ? PresentationTextRole.Status : PresentationTextRole.Error, cancellationToken);
            }

            return;
        }

        // Resolve exact profile and capability identities before constructing the management request.
        var profileIndex = action is McpManagementAction.ReadResource or McpManagementAction.GetPrompt ? 2 : 1;
        var profileId = parts.ElementAtOrDefault(profileIndex);

        // Ask for an exact profile when the command omits one.
        if (action != McpManagementAction.List && string.IsNullOrWhiteSpace(profileId))
        {
            profileId = await SelectMcpProfileAsync(controller, cancellationToken);

            // Stop when profile selection is cancelled.
            if (profileId is null)
            {
                return;
            }
        }

        // Determine which actions need an exact capability identity.
        var requiresCapability = action is McpManagementAction.InspectCapability
            or McpManagementAction.EnableTool
            or McpManagementAction.DisableTool
            or McpManagementAction.ReadResource
            or McpManagementAction.GetPrompt;
        var capabilityIndex = profileIndex + 1;
        McpManagedCapabilityKind? capabilityKind = null;

        // Parse an optional capability-kind filter for the list action.
        if (action == McpManagementAction.ListCapabilities
            && parts.ElementAtOrDefault(capabilityIndex) is { } kindText)
        {
            capabilityKind = ParseMcpCapabilityKind(kindText);

            // Reject an unknown capability kind.
            if (capabilityKind is null)
            {
                await _surface.WriteAsync(
                    $"Unknown MCP capability kind '{kindText}'.\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }
        }

        // Read the exact capability identity only for actions that need one.
        var capabilityId = requiresCapability ? parts.ElementAtOrDefault(capabilityIndex) : null;

        // Ask for an active capability when the action requires one.
        if (requiresCapability && string.IsNullOrWhiteSpace(capabilityId))
        {
            // Limit selection to capability kinds supported by this action.
            McpManagedCapabilityKind? kind = action switch
            {
                // Limit tool state changes to tool capabilities.
                McpManagementAction.EnableTool or McpManagementAction.DisableTool => McpManagedCapabilityKind.Tool,

                // Apply the separate resource-only selection filter.
                McpManagementAction.ReadResource => null,

                // Limit prompt retrieval to prompt capabilities.
                McpManagementAction.GetPrompt => McpManagedCapabilityKind.Prompt,

                // Allow inspection to select any capability kind.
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

            // Stop when capability selection is cancelled.
            if (capabilityId is null)
            {
                return;
            }
        }

        // Confirm identity-changing actions against the inspected profile's endpoint identity.
        var confirmed = false;
        const bool allowLocalCleanup = false;
        var revokeBeforeSwitch = false;

        // Require confirmation before changing the selected profile's identity.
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

            // Stop if the exact profile cannot be inspected.
            if (!profileResult.Succeeded || profileResult.Profile is null)
            {
                await _surface.WriteAsync(
                    FormatMcpResult(profileResult),
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }

            // Use the inspected endpoint identity in the confirmation prompt.
            var identity = profileResult.Profile.Summary.EndpointIdentity;

            // Ask whether account replacement also needs remote revocation.
            if (action == McpManagementAction.SwitchAccount)
            {
                var switchMode = await _surface.SelectAsync(
                    $"Replace the MCP identity for '{profileId}' ({identity})",
                    ["Local logout, then authenticate", "Remote revoke, then authenticate", "Cancel"],
                    cancellationToken);

                // Preserve the identity when replacement is cancelled.
                if (switchMode is < 0 or 2)
                {
                    return;
                }

                // Retain whether the user requested remote revocation first.
                revokeBeforeSwitch = switchMode == 1;
            }

            // Confirm logout or revocation against the inspected endpoint.
            else
            {
                var confirmation = await _surface.SelectAsync(
                    $"Confirm {action} for MCP profile '{profileId}' ({identity})",
                    ["Confirm exact profile", "Cancel"],
                    cancellationToken);

                // Stop when the identity change is not confirmed.
                if (confirmation != 0)
                {
                    return;
                }
            }

            // Carry explicit identity confirmation into the management request.
            confirmed = true;
        }

        // Admit trailing arguments only for resource reads and prompt retrieval, rejecting duplicate keys.
        var argumentStart = action == McpManagementAction.ListCapabilities && capabilityKind is not null
            ? capabilityIndex + 1
            : requiresCapability ? capabilityIndex + 1 : profileIndex + 1;

        // Reject trailing arguments for actions that do not accept them.
        if (action is not (McpManagementAction.ReadResource or McpManagementAction.GetPrompt)
            && parts.Length > argumentStart)
        {
            await _surface.WriteAsync(
                "This MCP action does not accept additional arguments.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Keep argument keys exact and case-sensitive.
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);

        // Collect exact argument pairs without duplicate keys.
        foreach (var argument in parts.Skip(argumentStart))
        {
            var pair = argument.Split('=', 2);

            // Reject arguments that do not name a key and value.
            if (pair.Length != 2 || string.IsNullOrWhiteSpace(pair[0]))
            {
                await _surface.WriteAsync(
                    "MCP resource and prompt arguments must use exact key=value syntax.\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }

            // Reject repeated keys rather than silently replace a value.
            if (!arguments.TryAdd(pair[0], pair[1]))
            {
                await _surface.WriteAsync(
                    $"MCP argument '{pair[0]}' was supplied more than once.\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }
        }

        // Execute the validated request with explicit identity choices.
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

        // Offer local cleanup only when remote revocation is unconfirmed.
        if (action is McpManagementAction.Revoke or McpManagementAction.SwitchAccount
            && result.FailureKind == McpManagementFailureKind.RemoteRevocationUnconfirmed)
        {
            var cleanup = await _surface.SelectAsync(
                "Remote revocation is unconfirmed",
                ["Keep local identity and retry later", "Clear local identity only"],
                cancellationToken);

            // Clear local identity only after the user selects that fallback.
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

        // Open capability toggles when the surface and result support them.
        if (action == McpManagementAction.ListCapabilities && profileId is not null
            && _surface.Surface is IInteractionToggleSurface toggles
            && result.Capabilities.Any(capability => capability.Enabled is not null))
        {
            await ManageMcpTogglesAsync(controller, toggles, profileId, result.Capabilities, cancellationToken);
            return;
        }

        // Show the management outcome when no toggle view was opened.
        await _surface.WriteAsync(
            FormatMcpResult(result),
            result.Succeeded ? PresentationTextRole.Status : PresentationTextRole.Error,
            cancellationToken);
    }

    private async Task<string?> SelectMcpProfileAsync(
        InteractionController controller,
        CancellationToken cancellationToken)
    {
        // Load trusted profiles before offering an exact selection.
        var result = await controller.ManageMcpAsync(
            new McpManagementRequest { Action = McpManagementAction.List },
            cancellationToken);

        // Stop when no configured profile can be selected.
        if (result.Profiles.Count == 0)
        {
            await _surface.WriteAsync("No trusted MCP profiles are configured.\n", PresentationTextRole.Status, cancellationToken);
            return null;
        }

        // Return only a selected configured profile identity.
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
        // Load active capabilities and apply the requested kind filter.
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

        // Stop when no active capability matches the required kind.
        if (capabilities.Length == 0)
        {
            await _surface.WriteAsync("No matching active MCP capabilities. Connect the profile first.\n", PresentationTextRole.Status, cancellationToken);
            return null;
        }

        // Return only a selected active capability identity.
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
        // Preserve quoted text and supported escapes while splitting arguments.
        var parts = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';

        // Read each character without splitting quoted arguments.
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];

            // Handle closing quotes and supported escapes inside quoted text.
            if (quote != '\0')
            {
                // End the quoted section at its matching delimiter.
                if (character == quote)
                {
                    quote = '\0';
                }

                // Retain the escaped character without its escape marker.
                else if (character == '\\' && index + 1 < value.Length
                    && value[index + 1] is '\\' or '\'' or '"')
                {
                    current.Append(value[++index]);
                }

                // Preserve ordinary characters inside the quote.
                else
                {
                    current.Append(character);
                }

                continue;
            }

            // Start a quoted section without retaining its delimiter.
            if (character is '\'' or '"')
            {
                quote = character;
            }

            // End the current argument at unquoted whitespace.
            else if (char.IsWhiteSpace(character))
            {
                // Retain nonempty arguments and reset the character buffer.
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
            }

            // Append ordinary unquoted characters to the current argument.
            else
            {
                current.Append(character);
            }
        }

        // Reject unfinished quotes before retaining the final argument.
        if (quote != '\0')
        {
            return null;
        }

        // Retain a final argument without trailing whitespace.
        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        // Return the complete sequence of parsed arguments.
        return [.. parts];
    }

    private static McpManagedCapabilityKind? ParseMcpCapabilityKind(string value)
    {
        // Map supported capability-kind names to the host enum.
        return value.ToLowerInvariant() switch
        {
            // Accept singular and plural tool labels.
            "tool" or "tools" => McpManagedCapabilityKind.Tool,

            // Accept singular and plural resource labels.
            "resource" or "resources" => McpManagedCapabilityKind.Resource,

            // Keep resource templates distinct from concrete resources.
            "resource-template" or "resource-templates" => McpManagedCapabilityKind.ResourceTemplate,

            // Accept singular and plural prompt labels.
            "prompt" or "prompts" => McpManagedCapabilityKind.Prompt,

            // Leave unknown kind names unresolved for validation.
            _ => null,
        };
    }

    private string FormatMcpResult(McpManagementResult result)
    {
        // Start the MCP result with its host-owned operation message.
        var output = new StringBuilder();
        output.AppendLine(result.Message);

        // Show operation duration only when enabled and measured.
        if (_displayOptions.ShowOperationDurations && result.DurationMilliseconds is { } duration)
        {
            output.AppendLine($"Operation duration: {duration} ms");
        }

        // List connection summaries before detailed profile inspection.
        foreach (var profile in result.Profiles)
        {
            output.AppendLine(
                $"[{profile.State}] {profile.DisplayName} ({profile.ProfileId}) — {profile.Transport}; "
                + $"{profile.EndpointIdentity}; auth {profile.AuthenticationState}; generation {profile.Generation}; "
                + $"capabilities {profile.CapabilityCounts.Values.Sum()}; enabled tools {profile.EnabledToolCount}");
        }

        // Include detailed state only when one profile was inspected.
        if (result.Profile is { } detail)
        {
            var profile = detail.Summary;
            output.AppendLine($"Profile: {profile.DisplayName} ({profile.ProfileId})");
            output.AppendLine($"State: {profile.State}; eligible: {profile.Eligible}; source: {profile.ConfigurationSource}");
            output.AppendLine($"Endpoint: {profile.EndpointIdentity}; auth: {profile.AuthenticationState}");
            output.AppendLine(
                $"Timeouts ms: startup {detail.StartupTimeoutMilliseconds}; request {detail.RequestTimeoutMilliseconds}; drain {detail.DrainKillTimeoutMilliseconds}");

            // Show retained latency measurements for the inspected profile.
            foreach (var latency in detail.Latencies)
            {
                output.AppendLine(
                    $"Latency {latency.Measurement}: count {latency.SampleCount}; min {latency.MinimumMilliseconds?.ToString() ?? "--"}; "
                    + $"max {latency.MaximumMilliseconds?.ToString() ?? "--"}; mean {latency.MeanMilliseconds?.ToString("F1") ?? "--"} ms");
            }
        }

        // Show capability contracts separately from retrieved content.
        foreach (var capability in result.Capabilities)
        {
            output.AppendLine(
                $"[{capability.Kind}] {capability.Name} ({capability.CapabilityId}) — digest {capability.Digest}"
                + (capability.Enabled is null ? string.Empty : capability.Enabled.Value ? "; enabled" : "; disabled"));

            // Include the capability description only when it is present.
            if (!string.IsNullOrWhiteSpace(capability.Description))
            {
                output.AppendLine($"  {capability.Description}");
            }

            // Include resource identity and MIME type when available.
            if (!string.IsNullOrWhiteSpace(capability.ResourceIdentity))
            {
                output.AppendLine($"  Resource: {capability.ResourceIdentity}; MIME: {capability.MimeType ?? "unknown"}");
            }

            // Show each named capability argument and its requirement.
            foreach (var argument in capability.Arguments)
            {
                output.AppendLine($"  Argument {argument.Name}{(argument.Required ? " (required)" : string.Empty)}: {argument.Description}");
            }

            // Include the input schema when the capability provides one.
            if (!string.IsNullOrWhiteSpace(capability.InputSchemaJson))
            {
                output.AppendLine($"  Input schema: {capability.InputSchemaJson}");
            }
        }

        // Mark external content as untrusted and retain truncation notices.
        foreach (var item in result.Content)
        {
            output.AppendLine($"[UNTRUSTED MCP {item.Label}; {item.MimeType ?? "text"}{(item.IsTruncated ? "; truncated" : string.Empty)}]");
            output.AppendLine(item.Text);
        }

        // Retain an overall truncation notice when no item carries one.
        if (result.IsTruncated && result.Content.All(item => !item.IsTruncated))
        {
            output.AppendLine("[UNTRUSTED MCP content truncated by host bounds]");
        }

        // Keep diagnostic outcomes separate from external content.
        foreach (var check in result.Diagnostics)
        {
            output.AppendLine(
                $"[{(check.Succeeded ? "pass" : "fail")}] {check.Name}: {check.Detail}"
                + (check.DurationMilliseconds is null ? string.Empty : $" ({check.DurationMilliseconds} ms)"));
        }

        // Return the combined host metadata and marked external content.
        return output.ToString();
    }

    private async Task HandleHooksCommandAsync(
        InteractionController controller,
        string? repositoryIdentity,
        string commandText,
        CancellationToken cancellationToken)
    {
        // Split the hook action from its optional identity.
        var arguments = commandText.Length == 6 ? string.Empty : commandText[6..].Trim();
        var parts = arguments.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var action = parts.Length == 0 ? "list" : parts[0].ToLowerInvariant();
        var id = parts.Length == 2 ? parts[1] : null;

        // Handle hook operations within the interactive error boundary.
        try
        {
            // List configured hooks without requiring an exact hook identity.
            if (action == "list")
            {
                var handlers = await controller.ListHooksAsync(cancellationToken);

                // Use hook toggles when the catalog and surface support them.
                if (handlers.Count > 0 && _surface.Surface is IInteractionToggleSurface toggles)
                {
                    await ManageHookTogglesAsync(controller, toggles, handlers, cancellationToken);
                    return;
                }

                // Show a text catalog when hook toggles are not available.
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

            // Show retained audit records for the optional hook identity.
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

            // Require a hook identity for operations other than list and audit.
            if (string.IsNullOrWhiteSpace(id))
            {
                await _surface.WriteAsync(
                    "Usage: /hooks [list|inspect <id>|enable <id>|disable <id>|test <id>|approve <id>|revoke <id>|audit [id]]\n",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }

            // Inspect the exact hook before applying a management action.
            var selectedId = new HookHandlerId(id);
            var descriptor = await controller.InspectHookAsync(selectedId, cancellationToken);

            // Stop when the selected hook cannot be found.
            if (descriptor is null)
            {
                await _surface.WriteAsync($"Hook '{id}' was not found.\n", PresentationTextRole.Error, cancellationToken);
                return;
            }

            // Dispatch the requested action against the inspected hook identity.
            switch (action)
            {
                // Show the inspected hook's identity, scope, target, and digest.
                case "inspect":
                    await _surface.WriteAsync(
                        $"Hook: {descriptor.Identity.Id.Value}@{descriptor.Identity.Version}\n"
                        + $"Scope: {descriptor.Scope}\nAdapter: {descriptor.AdapterKind}\nTarget: {descriptor.Target}\n"
                        + $"Enabled: {descriptor.Enabled}\nPoints: {string.Join(", ", descriptor.HookPoints)}\n"
                        + $"Digest: {descriptor.Identity.ConfigurationDigest.Value}\n",
                        PresentationTextRole.Status,
                        cancellationToken);
                    break;

                // Change the inspected hook's enabled state.
                case "enable":

                // Use the same state-change path for disabling a hook.
                case "disable":
                    var enabled = action == "enable";
                    var changed = await controller.SetHookEnabledAsync(selectedId, enabled, cancellationToken);
                    await _surface.WriteAsync(
                        changed ? $"Hook '{id}' {(enabled ? "enabled" : "disabled")}.\n" : $"Hook '{id}' was not changed.\n",
                        changed ? PresentationTextRole.Status : PresentationTextRole.Error,
                        cancellationToken);
                    break;

                // Run the hook's explicit test operation and report its audit count.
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

                // Approve the exact inspected repository hook configuration.
                case "approve":

                    // Limit approval to a repository-scoped hook in an open repository.
                    if (descriptor.Scope != HookHandlerScope.Repository || repositoryIdentity is null)
                    {
                        await _surface.WriteAsync(
                            "Approval requires an open repository and a repository-scoped hook.\n",
                            PresentationTextRole.Error,
                            cancellationToken);
                        break;
                    }

                    // Bind approval to the inspected hook version and configuration digest.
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

                // Revoke a repository-scoped hook approval.
                case "revoke":

                    // Require a repository identity before revoking hook approval.
                    if (repositoryIdentity is null)
                    {
                        await _surface.WriteAsync("Revocation requires an open repository.\n", PresentationTextRole.Error, cancellationToken);
                        break;
                    }

                    // Revoke approval for the exact repository and hook pair.
                    _ = await controller.RevokeRepositoryHookAsync(repositoryIdentity, selectedId, cancellationToken);
                    await _surface.WriteAsync($"Hook '{id}' approval revoked.\n", PresentationTextRole.Status, cancellationToken);
                    break;

                // Report hook actions that are not supported.
                default:
                    await _surface.WriteAsync("Unknown /hooks action. Enter /help for commands.\n", PresentationTextRole.Error, cancellationToken);
                    break;
            }
        }

        // Report lifecycle-hook failures without ending the command loop.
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
        // Reject arguments other than the optional reset operation.
        if (argument.Length > 0 && !string.Equals(argument, "reset", StringComparison.OrdinalIgnoreCase))
        {
            await _surface.WriteAsync("Usage: /toolstats [reset]\n", PresentationTextRole.Warning, cancellationToken);
            return;
        }

        // Require an open repository for statistics queries.
        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            await _surface.WriteAsync("Tool statistics require an open repository.\n", PresentationTextRole.Error, cancellationToken);
            return;
        }

        // Bind statistics access to the opened repository identity.
        var identity = RepositoryIdentity.Create(repositoryPath);

        // Read or reset statistics through the shared presenter path.
        try
        {
            // Reset statistics only for the validated reset argument.
            if (argument.Length > 0)
            {
                var refreshed = await _presenter.ResetToolStatisticsAsync(sessionId, identity, cancellationToken);
                await _surface.WriteAsync("Tool statistics reset committed. Later completions can appear below.\n" + ToolStatisticsFormatter.Format(refreshed), PresentationTextRole.Status, cancellationToken);
            }

            // Use the dedicated statistics view when it is available.
            else if (_surface.Surface is IToolStatisticsSurface statisticsSurface)
            {
                await statisticsSurface.ShowToolStatisticsAsync(
                    token => _presenter.ListToolStatisticsAsync(sessionId, identity, token),
                    token => _presenter.ResetToolStatisticsAsync(sessionId, identity, token),
                    cancellationToken);
            }

            // Show a text snapshot when the surface has no statistics view.
            else
            {
                var snapshot = await _presenter.ListToolStatisticsAsync(sessionId, identity, cancellationToken);
                await _surface.WriteAsync(ToolStatisticsFormatter.Format(snapshot), PresentationTextRole.Status, cancellationToken);
            }
        }

        // Report failures without claiming a successful reset or exact snapshot.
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
        // Require an open repository before accessing its memories.
        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            await _surface.WriteAsync(
                "Repository memory requires an open repository.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Parse the repository-scoped memory operation before dispatch.
        var repositoryIdentity = RepositoryIdentity.Create(repositoryPath);
        var argument = commandText.Length == 7 ? "list" : commandText[7..].Trim();
        var separator = argument.IndexOf(' ');
        var operation = separator < 0 ? argument : argument[..separator];
        var remainder = separator < 0 ? string.Empty : argument[(separator + 1)..].Trim();

        // Keep memory operation failures inside the interactive command boundary.
        try
        {
            // Route the validated repository-scoped memory operation.
            switch (operation.ToLowerInvariant())
            {
                // Delegate automatic-history commands to the existing handler.
                case "automatic":
                    await HandleAutomaticHistoryCommandAsync(repositoryIdentity, remainder, cancellationToken);
                    return;

                // Add a repository memory after parsing its metadata options.
                case "remember":
                    var rememberText = remainder.StartsWith("repo ", StringComparison.OrdinalIgnoreCase)
                        ? remainder[5..].Trim()
                        : remainder;
                    var rememberOptions = ParseMemoryWriteOptions(rememberText);

                    // Reject update-only revision checks on new memories.
                    if (rememberOptions.ExpectedRevision is not null)
                    {
                        throw new ArgumentException("expected-revision is valid only for update.");
                    }

                    // Submit the memory with explicit metadata and distinctness confirmations.
                    var remembered = await _presenter.RememberRepositoryMemoryAsync(
                        new RememberRepositoryMemoryCommand(sessionId, repositoryIdentity, rememberOptions.Text, rememberOptions.MemoryType)
                        {
                            Kind = rememberOptions.Kind,
                            Concepts = rememberOptions.Concepts,
                            ConfirmDistinctFrom = rememberOptions.Confirmations,
                        },
                        cancellationToken);

                    // Show related revisions and require an explicit reconciliation choice.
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

                    // Report the memory write outcome without treating reconciliation as success.
                    await _surface.WriteAsync(
                        remembered.Outcome == "added"
                            ? $"Remembered repository memory {remembered.Id?.Value:D}.\n"
                            : $"Repository memory {remembered.Outcome}: {remembered.Id}.\n",
                        remembered.Entry is null ? PresentationTextRole.Warning : PresentationTextRole.Status,
                        cancellationToken);

                    // Check preference volume only after a new entry is added.
                    if (remembered.Outcome == "added")
                    {
                        await WriteStandingPreferenceWarningAsync(sessionId, repositoryIdentity, cancellationToken);
                    }

                    return;

                // Show the current repository memories and optional management controls.
                case "list":

                    // Reject retired category and validity filters.
                    if (remainder.Length > 0 && !string.Equals(remainder, "repo", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Memory category and validity filters have been retired. Use /memory list.");
                    }

                    // Read the current repository memory snapshot before choosing a view.
                    var listed = await _presenter.ListRepositoryMemoryAsync(
                        sessionId,
                        repositoryIdentity,
                        cancellationToken);

                    // Use the memory manager with refresh and edit callbacks when supported.
                    if (_surface.Surface is IRepositoryMemoryListSurface memorySurface)
                    {
                        async Task<RepositoryMemoryListSnapshot> RefreshMemoriesAsync(CancellationToken token)
                        {
                            // Reload managed memories, warnings, and optional automatic history.
                            var refreshed = await _presenter.ListRepositoryMemoryAsync(sessionId, repositoryIdentity, token);
                            return new RepositoryMemoryListSnapshot(
                                refreshed.Entries.Select(entry => new RepositoryMemoryListItem(entry.Id, entry.Text, entry.Origin, entry.MemoryType, entry.Ownership) { Revision = entry.Revision }).ToArray(),
                                refreshed.Warnings.ToArray())
                            {
                                AutomaticHistory = _automaticMemoryHistory is null ? null : await _automaticMemoryHistory.LoadAsync(repositoryIdentity, null, token),
                            };
                        }

                        // Keep automatic-history cleanup on the shared history service.
                        async Task<RepositoryMemoryListSnapshot> ClearAutomaticHistoryAsync(CancellationToken token)
                        {
                            // Clear confirmed automatic history and refresh the memory view.
                            var operations = _automaticMemoryHistory ?? throw new InvalidOperationException("Automatic history is not available.");
                            await operations.ClearAsync(repositoryIdentity, confirmed: true, cancellationToken: token);
                            return await RefreshMemoriesAsync(token);
                        }

                        // Keep automatic-summary edits on the shared history service.
                        async Task<AutomaticMemoryHistorySnapshot> ChangeAutomaticSummaryAsync(AutomaticTurnSummary entry, string? text, AutomaticHistoryCursor? cursor, CancellationToken token)
                        {
                            // Change one automatic summary and reload its current page.
                            var operations = _automaticMemoryHistory ?? throw new InvalidOperationException("Automatic history is not available.");
                            await operations.ChangeAsync(repositoryIdentity, entry, text, token);
                            return await operations.LoadAsync(repositoryIdentity, cursor, token);
                        }

                        // Bind memory editing and optional automatic-history controls to the surface.
                        Func<CancellationToken, Task<RepositoryMemoryListSnapshot>>? clearHistory = _automaticMemoryHistory is null ? null : ClearAutomaticHistoryAsync;
                        await memorySurface.ManageRepositoryMemoriesAsync(
                            new RepositoryMemoryListSnapshot(
                                listed.Entries.Select(item => new RepositoryMemoryListItem(item.Id, item.Text, item.Origin, item.MemoryType, item.Ownership) { Revision = item.Revision }).ToArray(),
                                listed.Warnings.ToArray())
                            {
                                AutomaticHistory = _automaticMemoryHistory is null ? null : await _automaticMemoryHistory.LoadAsync(repositoryIdentity, null, cancellationToken),
                            },
                            async (item, text, token) =>
                            {
                                // Delete the selected entry when no replacement text is supplied.
                                if (text is null)
                                {
                                    await _presenter.ForgetRepositoryMemoryAsync(sessionId, repositoryIdentity, item.Id, token);
                                }

                                // Update only the revision displayed by the memory manager.
                                else
                                {
                                    await _presenter.UpdateRepositoryMemoryAsync(
                                        new UpdateRepositoryMemoryCommand(sessionId, repositoryIdentity, item.Id, text) { ExpectedRevision = item.Revision },
                                        token);
                                }

                                // Reload the list after deletion or revision-checked update.
                                return await RefreshMemoriesAsync(token);
                            },
                            async (type, ownership, text, token) =>
                            {
                                // Add a memory with the type and ownership selected in the manager.
                                var result = await _presenter.RememberRepositoryMemoryAsync(
                                    new RememberRepositoryMemoryCommand(sessionId, repositoryIdentity, text, type) { Ownership = ownership },
                                    token);

                                // Keep unresolved reconciliation or write failures visible to the user.
                                if (result.Outcome is not ("added" or "duplicate"))
                                {
                                    throw new InvalidOperationException(result.Outcome == "reconciliationRequired"
                                        ? "Memory was not added because related memories need reconciliation. Review or edit the existing memories before retrying."
                                        : $"Memory was not added: {result.Outcome}.");
                                }

                                // Reload the displayed list after the accepted memory write.
                                return await RefreshMemoriesAsync(token);
                            },
                            clearHistory,
                            _automaticMemoryHistory is null ? null : (cursor, token) => _automaticMemoryHistory.LoadAsync(repositoryIdentity, cursor, token),
                            _automaticMemoryHistory is null ? null : ChangeAutomaticSummaryAsync,
                            cancellationToken);
                    }

                    // Use text output when the surface has no memory manager.
                    else
                    {
                        await _surface.WriteAsync(
                            FormatRepositoryMemorySnapshot(listed),
                            PresentationTextRole.Status,
                            cancellationToken);
                    }

                    return;

                // Show one retained memory entry without changing it.
                case "inspect":

                    // Require an exact memory identity for inspection.
                    if (!TryParseRepositoryMemoryId(remainder, out var inspectId))
                    {
                        await _surface.WriteAsync(
                            "Usage: /memory inspect <memory-id>\n",
                            PresentationTextRole.Warning,
                            cancellationToken);
                        return;
                    }

                    // Read and display the selected memory without changing it.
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

                // Replace text or metadata with an optional revision check.
                case "update":

                // Use the update path for the supersede alias.
                case "supersede":
                    var supersedeSeparator = remainder.IndexOf(' ');

                    // Require a memory identity followed by replacement text or options.
                    if (supersedeSeparator < 0 || !TryParseRepositoryMemoryId(remainder[..supersedeSeparator], out var supersedeId))
                    {
                        throw new ArgumentException("Use /memory update <id> [--expected-revision <revision>] [--type standingPreference|situational] <text>.");
                    }

                    // Parse replacement text and optional metadata for the selected entry.
                    var replacementOptions = ParseMemoryWriteOptions(remainder[(supersedeSeparator + 1)..].Trim());

                    // Reject add-only distinctness confirmations on updates.
                    if (replacementOptions.Confirmations.Count > 0)
                    {
                        throw new ArgumentException("Distinctness confirmation is valid only for remember.");
                    }

                    // Update the exact memory with the supplied revision and metadata.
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

                    // Check preference volume after changing an entry to a standing preference.
                    if (replacementOptions.MemoryType == RepositoryMemoryType.StandingPreference)
                    {
                        await WriteStandingPreferenceWarningAsync(sessionId, repositoryIdentity, cancellationToken);
                    }

                    return;

                // Delete one memory by its exact identity.
                case "forget":

                    // Require an exact memory identity before deletion.
                    if (!TryParseRepositoryMemoryId(remainder, out var forgetId))
                    {
                        await _surface.WriteAsync(
                            "Usage: /memory forget <memory-id>\n",
                            PresentationTextRole.Warning,
                            cancellationToken);
                        return;
                    }

                    // Delete the validated memory identity and report whether it existed.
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

                // Explain the replacement workflow for retired memory validation.
                case "validate":
                    throw new InvalidOperationException("Memory validation has been retired. Use /memory inspect <id> and /memory update <id> <text> to correct an entry.");

                // Show supported repository-memory command syntax.
                default:
                    await _surface.WriteAsync(
                        "Usage: /memory [remember [--type standingPreference|situational] <text>|list|inspect <id>|update <id> [--type standingPreference|situational] <text>|forget <id>]\n",
                        PresentationTextRole.Warning,
                        cancellationToken);
                    return;
            }
        }

        // Report memory command failures while preserving cancellation.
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
        // Require an active session before reading or changing context state.
        if (controller.SessionId is not { } sessionId)
        {
            await _surface.WriteAsync("No active session.\n", PresentationTextRole.Status, cancellationToken);
            return;
        }

        // Select frozen usage, inspection, or conversation mode management.
        var argument = commandText.Length == 8 ? "mode" : commandText[8..].Trim();

        // Show the frozen request usage for the selected session.
        if (string.Equals(argument, "map", StringComparison.OrdinalIgnoreCase))
        {
            var inspection = await _presenter.GetContextInspectionAsync(controller.LatestRunId ?? default, sessionId, cancellationToken);
            var usage = inspection?.RequestUsage;

            // Attach the captured model's display name without changing accounting.
            if (usage is not null && _modelCatalog?.Profiles.FirstOrDefault(profile => profile.Id == usage.ModelProfileId) is { } capturedProfile)
            {
                usage = usage with { ModelName = capturedProfile.Name };
            }

            // Use the dedicated usage view when it is available.
            if (_surface.Surface is IContextUsageSurface contextSurface)
            {
                await contextSurface.ShowContextUsageAsync(usage, cancellationToken);
            }

            // Use text output when the surface has no context usage view.
            else
            {
                await _surface.WriteAsync(ContextUsageFormatter.Format(usage), PresentationTextRole.Status, cancellationToken);
            }

            return;
        }

        // Show the current session conversation mode.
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

        // Apply an explicit conversation mode for the next turn.
        if (argument.StartsWith("mode ", StringComparison.OrdinalIgnoreCase))
        {
            var value = argument[5..].Trim();

            // Reject unknown modes before changing session state.
            if (!TryParseConversationMode(value, out var mode))
            {
                await _surface.WriteAsync(
                    "Usage: /context mode [conversation-aware|governed-memory|stateless]\n",
                    PresentationTextRole.Warning,
                    cancellationToken);
                return;
            }

            // Apply the validated mode to session state and report its effect.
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

        // Show context accounting and inclusion reasons for the latest run.
        if (string.Equals(argument, "inspect", StringComparison.OrdinalIgnoreCase))
        {
            // Require a retained run identity for inspection.
            if (controller.LatestRunId is not { } runId)
            {
                await _surface.WriteAsync("No run context is available to inspect.\n", PresentationTextRole.Status, cancellationToken);
                return;
            }

            // Load the latest run's retained context inspection.
            var inspection = await _presenter.GetContextInspectionAsync(
                runId,
                cancellationToken);

            // Stop when the latest run has no retained inspection.
            if (inspection is null)
            {
                await _surface.WriteAsync("No context inspection is available for the latest run.\n", PresentationTextRole.Status, cancellationToken);
                return;
            }

            // Combine retained context accounting and inclusion reasons for display.
            var activeTurnOutput = FormatActiveTurnInspection(inspection.ActiveTurnCompaction);
            var output = $"Context logical {inspection.LogicalTokens}, wire "
                + $"{inspection.WireInputTokens}/{inspection.TokenBudget} tokens; "
                + $"stable prefix {inspection.StablePrefixTokens}; tools {inspection.ToolTransportMode}; "
                + $"mode {FormatConversationMode(inspection.ConversationMode)} ({inspection.ConversationModeSource}); "
                + $"pressure {inspection.ContextPressurePercent:F1}%\n"
                + activeTurnOutput
                + (_sessionUsage?.GetRequestStatus(sessionId)?.ContextUsage is { } usage && usage.RunId == runId
                    ? $"  {usage.Stage} #{usage.Round + 1} estimated input: {usage.InputTokens:N0}; {ContextUsageFormatter.InputComparison(usage)}\n"
                    : string.Empty)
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

        // Explain the retired compaction command instead of changing history.
        if (string.Equals(argument, "compact", StringComparison.OrdinalIgnoreCase))
        {
            await _surface.WriteAsync(
                RetiredConversationCompactionGuidance,
                PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        // Show usage for context arguments that did not match an operation.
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
        // Separate the skill operation from selector or invocation arguments.
        var arguments = commandText.Length == 7 ? string.Empty : commandText[7..].Trim();
        string operation;
        string remainder;
        var separator = arguments.IndexOf(' ');

        // Use the whole argument as the operation when no separator is present.
        if (separator < 0)
        {
            operation = string.IsNullOrWhiteSpace(arguments) ? "manage" : arguments;
            remainder = string.Empty;
        }

        // Preserve the remaining text as selector or invocation arguments.
        else
        {
            operation = arguments[..separator];
            remainder = arguments[(separator + 1)..].Trim();
        }

        // Keep skill management failures inside the interactive command boundary.
        try
        {
            // Dispatch the parsed skill operation through the controller.
            switch (operation.ToLowerInvariant())
            {
                // Open the shared interactive skill manager.
                case "manage":
                    await ManageSkillsAsync(controller, cancellationToken);
                    return;

                // List matching candidates with distinct selectors and verification state.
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
                            // Keep native and Claude selectors distinct in the catalog listing.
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

                // Refresh discovery and report native and Claude candidate counts.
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

                // Show package details and session-specific compatibility.
                case "inspect":

                // Use the inspection path to show package provenance.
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

                // Install the archive with its explicit provenance source.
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

                // Remove the selected installed package.
                case "uninstall":
                    var removed = await controller.UninstallSkillAsync(
                        RequireSkillArgument(remainder),
                        cancellationToken);
                    await _surface.WriteAsync(
                        removed ? "Skill package uninstalled.\n" : "Skill package was not installed.\n",
                        removed ? PresentationTextRole.Status : PresentationTextRole.Warning,
                        cancellationToken);
                    return;

                // Verify the selected package and show its verification state.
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

                // Change the selected skill's enabled state.
                case "enable":

                // Use the same state-change path for disabling a skill.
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

                // Retain the selected package identity and digest as a pin.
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

                // Invoke the selected skill through the cancellable controller path.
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

                    // Stop when the cancellable invocation has no result to show.
                    if (invoked is null)
                    {
                        return;
                    }

                    // Distinguish a failed invocation from other retained outcomes.
                    var invocationRole = invoked.Status == SkillInvocationStatus.Failed
                        ? PresentationTextRole.Warning
                        : PresentationTextRole.Status;
                    await _surface.WriteAsync(
                        FormatSkillInvocation(invoked),
                        invocationRole,
                        cancellationToken);
                    return;

                // Continue a skill with an explicit host-result payload.
                case "continue":
                    (var continueId, var hostResult) = ParseSkillContinuation(remainder);
                    var continued = await RunCancellableSkillOperationAsync(
                        token => controller.ContinueSkillAsync(continueId, hostResult, token),
                        cancellationToken);

                    // Stop when the continuation has no result to show.
                    if (continued is null)
                    {
                        return;
                    }

                    await _surface.WriteAsync(
                        FormatSkillInvocation(continued),
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                // Resume a retained skill invocation by identity.
                case "resume":

                    // Require an exact invocation identity before resuming.
                    if (!Guid.TryParse(remainder, out var resumeId))
                    {
                        throw new ArgumentException("Skill resume requires an invocation GUID.");
                    }

                    // Resume through the shared cancellable skill path.
                    var resumed = await RunCancellableSkillOperationAsync(
                        token => controller.ResumeSkillAsync(new SkillInvocationId(resumeId), token),
                        cancellationToken);

                    // Stop when the resumable operation has no result to show.
                    if (resumed is null)
                    {
                        return;
                    }

                    await _surface.WriteAsync(
                        FormatSkillInvocation(resumed),
                        PresentationTextRole.Status,
                        cancellationToken);
                    return;

                // Show the retained checkpoint for an exact invocation.
                case "status":

                    // Require an exact invocation identity for status lookup.
                    if (!Guid.TryParse(remainder, out var statusId))
                    {
                        throw new ArgumentException("Skill status requires an invocation GUID.");
                    }

                    // Read the retained checkpoint for the validated invocation.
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

                // Request cancellation for an exact skill invocation.
                case "cancel":

                    // Require an exact invocation identity for cancellation.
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

                // Show supported skill operations when the verb is unknown.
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

        // Report skill command failures without suppressing cancellation.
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
        // Split the Claude selector before checking its scope and name.
        var parts = selector.Split(':', 3, StringSplitOptions.TrimEntries);

        // Require a complete Claude selector and an available catalog.
        if (parts.Length != 3
            || !Enum.TryParse(parts[1], true, out SkillScope scope)
            || _claudeSkills is null)
        {
            throw new ArgumentException(
                "Claude skill selectors use claude:<scope>:<name>.",
                nameof(selector));
        }

        // Resolve the exact scope and name from the Claude catalog.
        return _claudeSkills.Candidates.SingleOrDefault(candidate =>
                candidate.Identity.Scope == scope
                && string.Equals(candidate.Identity.Name, parts[2], StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Claude-style skill '{selector}' was not found.");
    }

    private static string FormatClaudeCompatibility(ClaudeSkillCandidate candidate)
    {
        // Summarize available tools, unavailable tools, and restrictions.
        var mapped = candidate.MappedTools.Count == 0
            ? "none"
            : string.Join(", ", candidate.MappedTools);
        var unavailable = candidate.UnavailableTools.Count == 0
            ? "none"
            : string.Join(", ", candidate.UnavailableTools);
        var reasons = candidate.ReasonCodes.Count == 0
            ? "none"
            : string.Join(", ", candidate.ReasonCodes);

        // Present compatibility facts without invoking the candidate.
        return $"  Claude contract: {candidate.Version}\n"
            + $"  Claude compatibility: {candidate.Status}\n"
            + $"  mapped tools: {mapped}\n"
            + $"  unavailable tools: {unavailable}\n"
            + $"  restrictions: {reasons}\n";
    }

    private static string RequireSkillArgument(string argument)
    {
        // Reject an omitted selector instead of choosing a skill implicitly.
        return string.IsNullOrWhiteSpace(argument)
            ? throw new ArgumentException("The skill command requires an explicit selector.")
            : argument;
    }

    private static (string ArchivePath, string Source) ParseSkillInstall(string arguments)
    {
        // Split the provenance source from a path that can contain spaces.
        var separator = arguments.LastIndexOf(' ');

        // Require an archive path followed by a provenance source.
        if (separator < 1 || separator == arguments.Length - 1)
        {
            throw new ArgumentException(
                "Skill install requires an archive path followed by a provenance source.");
        }

        // Return the archive path separately from its provenance source.
        return (arguments[..separator].Trim().Trim('"'), arguments[(separator + 1)..].Trim());
    }

    private static (string Selector, string InputJson) ParseSkillUse(string arguments)
    {
        // Locate the boundary between selector and invocation input.
        var separator = arguments.IndexOf(' ');

        // Require a selector followed by nonempty JSON input.
        if (separator < 1 || separator == arguments.Length - 1)
        {
            throw new ArgumentException("Skill use requires an explicit selector and JSON input.");
        }

        // Preserve selector identity and the remaining JSON payload.
        return (arguments[..separator], arguments[(separator + 1)..].Trim());
    }

    private static (SkillInvocationId InvocationId, string HostResultJson) ParseSkillContinuation(
        string arguments)
    {
        // Locate the boundary between invocation identity and host-result JSON.
        var separator = arguments.IndexOf(' ');

        // Require both an invocation GUID and host-result JSON.
        if (separator < 1
            || separator == arguments.Length - 1
            || !Guid.TryParse(arguments[..separator], out var invocationId))
        {
            throw new ArgumentException(
                "Skill continuation requires an invocation GUID and host-result JSON.");
        }

        // Retain the validated invocation identity and host-result payload.
        return (new SkillInvocationId(invocationId), arguments[(separator + 1)..].Trim());
    }

    private static SkillInvocationRequest CreateSkillCompatibilityRequest(
        SessionId sessionId,
        RepositoryTrustLevel trust,
        string selector)
    {
        // Create host-owned input for compatibility checks without running the skill.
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
        // Build requirement and compatibility details without invoking the skill.
        var requirements = $"  tools={string.Join(',', candidate.Metadata.Requirements.RequiredTools)}; "
            + $"trust={candidate.Metadata.Requirements.MinimumTrust}; "
            + $"models={string.Join(',', candidate.Metadata.Requirements.Model.Workloads)}\n";

        // Include compatibility details only when a check result was supplied.
        var compatibilityText = compatibility is null
            ? string.Empty
            : $"  compatible={compatibility.IsCompatible}; denials="
                + $"{string.Join(',', compatibility.DenialReasons)}\n";

        // Combine package identity, provenance, verification, and compatibility for display.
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
        // Format retained skill output and proposed host actions.
        var response = InteractionPresentationFormatter.FormatSkillOutput(result);
        var output = string.IsNullOrWhiteSpace(response)
            ? string.Empty
            : $"\n{response}";

        // List proposed host actions separately from the skill's response text.
        var actions = result.HostActions.Count == 0
            ? string.Empty
            : "\n" + string.Join(
                "\n",
                result.HostActions.Select(item =>
                    $"  proposed {item.Kind} ({item.StepId}): {item.PayloadJson}"));

        // Show the invocation state and next action with the retained output.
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
        // Split the agent command into action and identity arguments.
        var arguments = commandText[7..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Show the session summary when no delegation action is supplied.
        if (arguments.Length == 0)
        {
            await _surface.WriteAsync(
                delegations.FormatSummary(sessionId),
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        // Route package management before interpreting delegation identifiers.
        var verb = arguments[0].ToLowerInvariant();

        // Dispatch package actions before parsing a delegation GUID.
        if (verb is "manage" or "verify" or "enable" or "disable")
        {
            await HandleAgentPackageCommandAsync(controller, verb, arguments, cancellationToken);
            return;
        }

        // Require an exact delegation identity for inspection or cancellation.
        if (!Guid.TryParse(arguments[0], out var delegationValue))
        {
            await _surface.WriteAsync(
                "Usage: /agents manage | /agents {verify|enable|disable} <agentId> | /agents [<delegation-id> [cancel|cancel-child <assignment-id>]]\n",
                PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        // Bind following actions to the validated delegation identity.
        var delegationId = new DelegationId(delegationValue);

        // Cancel the selected delegation when requested.
        if (arguments.Length >= 2 && string.Equals(arguments[1], "cancel", StringComparison.OrdinalIgnoreCase))
        {
            var cancelled = await controller.CancelDelegationAsync(delegationId, cancellationToken);
            await _surface.WriteAsync(
                cancelled ? "Delegation cancellation requested.\n" : "Delegation is not active.\n",
                cancelled ? PresentationTextRole.Status : PresentationTextRole.Warning,
                cancellationToken);
            return;
        }

        // Cancel one child only when both exact identities are supplied.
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

        // Inspect retained outcomes when no cancellation action was requested.
        var checkpoint = await controller.GetDelegationAsync(
            delegationId,
            cancellationToken);

        // Report an unknown delegation without formatting an empty checkpoint.
        if (checkpoint is null)
        {
            await _surface.WriteAsync("Delegation was not found.\n", PresentationTextRole.Warning, cancellationToken);
            return;
        }

        // Show retained child outcomes, usage, and model provenance.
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
        // Omit model details when no provenance was retained.
        if (selection is null)
        {
            return string.Empty;
        }

        // Show the effective model identity and any fallback reason.
        return $"    model {selection.EffectiveProviderId}/{selection.EffectiveProfileId.Value:D}; "
            + $"reasoning {selection.EffectiveReasoningLevel}; source {selection.Source}\n"
            + (selection.FallbackReason is null ? string.Empty : $"    fallback: {selection.FallbackReason}\n");
    }

    private static string FormatRepositoryMemorySnapshot(RepositoryMemoryReadSnapshot snapshot)
    {
        // Format recalled memories together with recall warnings.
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
        // Use a readable label for the memory retention type.
        return memoryType switch
        {
            // Identify memories retained as standing preferences.
            RepositoryMemoryType.StandingPreference => "standing preference",

            // Use the situational label for other memory types.
            _ => "situational",
        };
    }

    private async Task WriteStandingPreferenceWarningAsync(
        SessionId sessionId,
        string repositoryIdentity,
        CancellationToken cancellationToken)
    {
        // Check preference volume after a successful memory write.
        try
        {
            var snapshot = await _presenter.ListRepositoryMemoryAsync(
                sessionId,
                repositoryIdentity,
                cancellationToken);
            var count = snapshot.Entries.Count(entry => entry.MemoryType == RepositoryMemoryType.StandingPreference);
            var threshold = _standingPreferenceWarningThresholdProvider?.Invoke(repositoryIdentity)
                ?? _standingPreferenceWarningThreshold;

            // Warn when standing preferences exceed the configured threshold.
            if (count > threshold)
            {
                await _surface.WriteAsync(
                    $"\nYou now have {count} preference memories. You may want to consider adding some of these to AGENTS.md for the repo.\n\n",
                    PresentationTextRole.Warning,
                    cancellationToken);
            }
        }

        // Preserve cancellation from the memory query.
        catch (OperationCanceledException)
        {
            throw;
        }

        // Report unavailable preference counts without failing the memory command.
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
        // Create a memory identity only from a valid GUID.
        if (Guid.TryParse(value, out var guid))
        {
            memoryId = new RepositoryMemoryId(guid);
            return true;
        }

        // Clear the identity when GUID parsing fails.
        memoryId = default;
        return false;
    }

    private static MemoryWriteOptions ParseMemoryWriteOptions(string value)
    {
        // Collect optional metadata without changing unspecified fields.
        RepositoryMemoryType? memoryType = null;
        ManagedRepositoryMemoryKind? kind = null;
        IReadOnlyList<string>? concepts = null;
        long? revision = null;
        var confirmations = new List<RepositoryMemoryInclusion>();

        // Consume option pairs while preserving the remaining memory text.
        while (value.StartsWith("--", StringComparison.Ordinal))
        {
            // Stop option parsing at the literal-text delimiter.
            if (value.StartsWith("-- ", StringComparison.Ordinal))
            {
                value = value[3..];
                break;
            }

            var split = value.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);

            // Require both an option value and the remaining memory text.
            if (split.Length != 3)
            {
                throw new ArgumentException("Memory options require a value followed by complete memory text. Use -- before literal option-like text.");
            }

            // Apply the current option to its matching metadata field.
            switch (split[0])
            {
                // Set the requested retention type.
                case "--type":

                    // Map the two supported memory-type values.
                    memoryType = split[1] switch
                    {
                        // Select standing-preference retention explicitly.
                        "standingPreference" => RepositoryMemoryType.StandingPreference,

                        // Select situational retention explicitly.
                        "situational" => RepositoryMemoryType.Situational,

                        // Reject unrecognized memory-type values.
                        _ => throw new ArgumentException("Memory type is standingPreference or situational."),
                    };
                    break;

                // Validate the requested memory classification.
                case "--kind":

                    // Admit only defined memory-kind values.
                    if (!Enum.TryParse<ManagedRepositoryMemoryKind>(split[1], true, out var parsedKind) || !Enum.IsDefined(parsedKind))
                    {
                        throw new ArgumentException("Memory kind is unspecified, constraint, decision, convention, requirement or finding.");
                    }

                    kind = parsedKind;
                    break;

                // Normalize concept labels or an explicit empty list.
                case "--concepts":
                    concepts = MemoryConcepts.Normalize(split[1] == "[]" ? [] : split[1].Split(','));
                    break;

                // Bind an update to the revision last inspected by the user.
                case "--expected-revision":

                    // Reject revision values that cannot identify a stored revision.
                    if (!long.TryParse(split[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedRevision) || parsedRevision <= 0)
                    {
                        throw new ArgumentException("Expected revision must be a positive integer.");
                    }

                    revision = parsedRevision;
                    break;

                // Record the exact related revision declared distinct by the user.
                case "--confirm-distinct-from":
                    var parts = split[1].Split('@');

                    // Require an exact memory identity and a positive revision.
                    if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id) || id == Guid.Empty
                        || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var confirmedRevision) || confirmedRevision <= 0)
                    {
                        throw new ArgumentException("Confirm distinctness using <id>@<revision>.");
                    }

                    confirmations.Add(new RepositoryMemoryInclusion(new RepositoryMemoryId(id), confirmedRevision));
                    break;

                // Reject unknown options instead of consuming memory text.
                default:
                    throw new ArgumentException("Unknown memory option. Use -- before literal option-like text.");
            }

            // Continue parsing from the unconsumed memory text.
            value = split[2].Trim();
        }

        // Require memory text after consuming all metadata options.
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
        // Convert conversation modes to their command-line names.
        return mode switch
        {
            // Name the mode that includes conversation history.
            ConversationContextMode.ConversationAware => "conversation-aware",

            // Name the mode restricted to governed memory.
            ConversationContextMode.GovernedMemoryOnly => "governed-memory",

            // Name the mode that omits retained context.
            ConversationContextMode.Stateless => "stateless",

            // Preserve a readable name for other enum values.
            _ => mode.ToString(),
        };
    }

    private static bool TryParseConversationMode(
        string value,
        out ConversationContextMode mode)
    {
        // Accept the mode that uses conversation history.
        if (string.Equals(value, "conversation-aware", StringComparison.OrdinalIgnoreCase))
        {
            mode = ConversationContextMode.ConversationAware;
            return true;
        }

        // Accept either supported name for governed memory mode.
        if (string.Equals(value, "governed-memory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "governed-memory-only", StringComparison.OrdinalIgnoreCase))
        {
            mode = ConversationContextMode.GovernedMemoryOnly;
            return true;
        }

        // Accept the mode that omits conversation history.
        if (string.Equals(value, "stateless", StringComparison.OrdinalIgnoreCase))
        {
            mode = ConversationContextMode.Stateless;
            return true;
        }

        // Clear the output when the supplied mode is unknown.
        mode = default;
        return false;
    }

    private async Task HandlePolicyCommandAsync(string commandText, CancellationToken cancellationToken)
    {
        // Stop when mutation policy management is unavailable.
        if (_mutationApprovalPolicy is null)
        {
            await _surface.WriteAsync(
                "Mutation policy management is not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        // Describe any trusted permission limit before presenting policy choices.
        var restriction = _mutationApprovalPolicy.SecurityPolicy is { HasExplicitMutationCeiling: true } authority
            ? $" Current permission restrictions limit this repository to {authority.MutationCeiling}."
                + " Per-repository choices cannot raise that limit; change the explicit trusted restriction and reopen."
            : string.Empty;
        var argument = commandText.Length == 7 ? string.Empty : commandText[7..].Trim();

        // Show requested and effective policy without changing consent.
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

        // Resolve a policy from either an explicit argument or a menu choice.
        MutationApprovalPolicy? selectedPolicy = null;

        // Parse an explicit policy value before offering a menu.
        if (!string.IsNullOrWhiteSpace(argument))
        {
            // Accept only defined policy values that remain available.
            if (Enum.TryParse(argument, ignoreCase: true, out MutationApprovalPolicy parsed)
                && Enum.IsDefined(parsed) && parsed != MutationApprovalPolicy.TrustPlan)
            {
                selectedPolicy = parsed;
            }

            // Reject unknown or retired policy names.
            else
            {
                await _surface.WriteAsync(
                    $"Unknown mutation policy '{argument}'. Enter /policy to list policies.{Environment.NewLine}",
                    PresentationTextRole.Error,
                    cancellationToken);
                return;
            }
        }

        // Ask for a policy when the command has no explicit value.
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

            // Leave policy unchanged when the menu is cancelled.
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

        // Save the policy before reporting effective permissions.
        var policy = selectedPolicy.Value;

        // Stop before reporting success when the policy cannot be saved.
        if (!await SaveMutationChoiceAsync(policy, cancellationToken))
        {
            return;
        }

        // Explain the effective policy, persistence scope, and permission limit.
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
        // Persist the selected policy through the existing policy service.
        try
        {
            await (_mutationApprovalPolicy ?? throw new InvalidOperationException("Mutation policy is unavailable."))
                .SetPolicyAsync(policy, cancellationToken);
            return true;
        }

        // Report that local consent could not be saved.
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
        // Describe the mutation approval behavior for each policy choice.
        var description = policy switch
        {
            // Describe approval of every staged change.
            MutationApprovalPolicy.ReviewAll => "review every staged diff",

            // Describe approval reserved for risky changes.
            MutationApprovalPolicy.ReviewRisky => "auto-apply ordinary edits; review risky changes",

            // Describe consent limited to the current session.
            MutationApprovalPolicy.TrustSession => "auto-apply in-repository changes this session",

            // Describe remembered consent for repository edits.
            MutationApprovalPolicy.AlwaysTrustRepo => "persistently auto-apply in-repository changes",

            // Reject policies that have no supported menu description.
            _ => throw new ArgumentOutOfRangeException(nameof(policy)),
        };

        // Mark the current policy in its readable menu label.
        return $"{policy} — {description}{(isCurrent ? " [current]" : string.Empty)}";
    }

    private async Task<RepositoryTrustLevel?> ReadTrustAsync(CancellationToken cancellationToken)
    {
        // Present trust choices with their code-execution scope.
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

        // Convert the selected menu entry to a trust level or cancellation.
        return selected switch
        {
            // Select read and index access without repository execution.
            0 => RepositoryTrustLevel.TrustedRead,

            // Select trust that permits repository build execution.
            1 => RepositoryTrustLevel.TrustedBuild,

            // Select trust that permits approved source changes.
            2 => RepositoryTrustLevel.TrustedMutation,

            // Select inspection without trusted execution.
            3 => RepositoryTrustLevel.UntrustedInspection,

            // Select the highest offered automation trust level.
            4 => RepositoryTrustLevel.FullyTrustedAutomation,

            // Treat cancellation and invalid menu indices as no selection.
            _ => null,
        };
    }

    private async Task SetRepositoryPromptAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        // Limit the repository prompt to printable display characters.
        var repositoryName = SessionStatusAssembler.GetRepositoryDisplayName(repositoryPath);
        repositoryName = new string([.. repositoryName
            .Where(character => !char.IsControl(character))
            .Take(40)]);

        // Use the standard prompt name when the sanitized repository name is empty.
        await _surface.SetPromptAsync(
            $"{(string.IsNullOrWhiteSpace(repositoryName) ? "threadsmith" : repositoryName)} > ",
            cancellationToken);
    }

    private async Task<RepositoryTrustLevel?> ReadTrustUpgradeAsync(
        RepositoryTrustState persistedTrust,
        CancellationToken cancellationToken)
    {
        // Offer the supported upgrade from remembered read trust.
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

        // Return only an explicit trust choice from the upgrade menu.
        return selected switch
        {
            // Retain the existing read trust level.
            0 => RepositoryTrustLevel.TrustedRead,

            // Upgrade to trust that permits repository build execution.
            1 => RepositoryTrustLevel.TrustedBuild,

            // Leave the upgrade unresolved when the user cancels.
            _ => null,
        };
    }

    private async Task<string?> ReadSolutionAsync(
        string repositoryPath,
        IReadOnlyList<string> candidates,
        CancellationToken cancellationToken)
    {
        // Display repository-relative solution paths with a cancel choice.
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

        // Return an exact solution path only for a valid menu selection.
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
        // Stop when extension management is unavailable.
        if (_extensionManager is null)
        {
            await _surface.WriteAsync(
                "Extensions are not available in this session.\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        // Discover extensions before choosing retained or inline management.
        var summaries = await _extensionManager.DiscoverAsync(cancellationToken);

        // Stop when discovery returns no extension packages.
        if (summaries.Count == 0)
        {
            await _surface.WriteAsync(
                "No extensions discovered. Place extension packages in the configured discovery directory (.threadsmith/extensions by default).\n",
                PresentationTextRole.Status,
                cancellationToken);
            return;
        }

        // Use extension toggles when the surface supports them.
        if (_surface.Surface is IInteractionToggleSurface toggles)
        {
            await ManageExtensionTogglesAsync(_extensionManager, controller.SessionId ?? SessionId.New(), toggles, summaries, cancellationToken);
            return;
        }

        // Keep the inline extension menu open until exit or cancellation.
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

            // Return when the user leaves the extension menu.
            if (selected < 0 || selected >= summaries.Count)
            {
                return;
            }

            // Request an action for the selected extension.
            var summary = summaries[selected];
            await ChooseExtensionActionAsync(controller, summary, cancellationToken);
        }
    }

    private async Task ChooseExtensionActionAsync(
        InteractionController controller,
        ExtensionSummary summary,
        CancellationToken cancellationToken)
    {
        // Offer only the action that matches the extension's current state.
        string[] actions = summary.IsLoaded
            ? [$"Unload {summary.Name}", "Cancel"]
            : [$"Load {summary.Name}", "Cancel"];
        var action = await _surface.SelectAsync(
            $"{summary.Name} ({summary.Version}) — {summary.State} — {summary.ToolCount} tool(s)",
            actions,
            cancellationToken);

        // Leave the extension unchanged when its action is cancelled.
        if (action != 0)
        {
            return;
        }

        // Bind the extension operation to the current session identity.
        var sessionId = controller.SessionId ?? SessionId.New();

        // Apply the selected extension action and report its outcome.
        try
        {
            // Unload only the selected extension generation.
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

            // Load a discovered extension that is not currently loaded.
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

        // Report extension failures while preserving requested cancellation.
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
        // Build the extension label from state, trust, and declared access.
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
        // Complete repository initialization and opening under one error boundary.
        try
        {
            var initialization =
                await controller.GetRepositoryInitializationStatusAsync(
                    repositoryPath,
                    cancellationToken);

            // Preserve the configuration state from before runtime storage was created.
            if (configurationDirectoryExistedBeforeRuntimeStorage is false)
            {
                initialization = initialization with { HasConfigurationDirectory = false };
            }

            // Offer initialization when configuration and solutions are absent.
            if (initialization.ShouldOfferInitialization)
            {
                var initialize = await _surface.SelectAsync(
                    "No .threadsmith configuration or .NET solutions found. Initialize a new Threadsmith repository?",
                    ["Initialize", "Continue without configuration"],
                    cancellationToken);

                // Create repository configuration only when the user selects initialization.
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

            // Report warnings from the shared repository-opening workflow.
            if (result.Repository is { Warnings.Count: > 0 } repository)
            {
                // Show each repository warning without changing the open result.
                foreach (var warning in repository.Warnings)
                {
                    await _surface.WriteAsync(
                        $"Warning: {warning}{Environment.NewLine}",
                        PresentationTextRole.Warning,
                        cancellationToken);
                }
            }

            // Report reuse of a remembered solution when both results are available.
            if (result.UsedRememberedSolution
                && result.Repository is not null
                && result.Solution is not null)
            {
                var detail = $"Remembered: {Path.GetFileName(result.Solution.SolutionPath)}";

                // Avoid duplicate remembered-solution output during startup progress.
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

        // Report interactive open failures without suppressing startup failures.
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
        // Map supported trust aliases to host-owned trust levels.
        return value.Trim().ToLowerInvariant() switch
        {
            // Accept the supported inspection aliases.
            "inspect" or "inspection" or "untrustedinspection" =>
                RepositoryTrustLevel.UntrustedInspection,

            // Accept the supported read-trust aliases.
            "read" or "trustedread" => RepositoryTrustLevel.TrustedRead,

            // Accept the supported build-trust aliases.
            "build" or "trustedbuild" => RepositoryTrustLevel.TrustedBuild,

            // Accept the supported mutation-trust aliases.
            "mutation" or "trustedmutation" => RepositoryTrustLevel.TrustedMutation,

            // Accept the supported automation-trust aliases.
            "automation" or "fullytrustedautomation" => RepositoryTrustLevel.FullyTrustedAutomation,

            // Leave unknown trust names unresolved.
            _ => null,
        };
    }

    private async Task<InteractiveDecisionResult> HandleDecisionAsync(
        InteractionController controller,
        InteractiveDecision decision,
        CancellationToken cancellationToken)
    {
        // Require both mutation and approval identities from the review event.
        var mutationSetId = decision.MutationSetId
            ?? throw new InvalidOperationException("The mutation review has no mutation set.");
        var approvalId = decision.ApprovalId
            ?? throw new InvalidOperationException("The mutation review has no approval id.");
        StagedMutationSet staged;

        // Load the retained mutation review before showing a decision.
        try
        {
            staged = await controller.LoadMutationReviewAsync(mutationSetId, cancellationToken);
        }

        // Keep waiting when the review is no longer available.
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

        // Show the exact staged diff before requesting a decision.
        var selected = await _surface.SelectAsync(
            $"Mutation review: apply {staged.MutationSet.Mutations.Count} staged changes?",
            ["Apply approved set", "Discard"],
            staged.Preview.UnifiedDiff,
            cancellationToken);

        // Apply the staged set only after explicit approval.
        if (selected == 0)
        {
            // Commit only the reviewed mutation set with its approval identity.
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

            // Leave terminal failure reporting to the edit tool.
            catch (SourceEditReviewUnavailableException)
            {
                // The edit tool supplies the terminal non-applied receipt and compiler feedback.
            }

            return InteractiveDecisionResult.ContinueWaiting;
        }

        // Reject the staged set when the user does not approve it.
        _ = await controller.RejectSourceEditAsync(mutationSetId, cancellationToken);
        return InteractiveDecisionResult.ContinueWaiting;
    }

    private async Task HandleReasoningCommandAsync(
        string commandText,
        CancellationToken cancellationToken)
    {
        // Stop when reasoning configuration services are unavailable.
        if (_modelCatalog is null || _sessionPreferences is null)
        {
            await _surface.WriteAsync(
                "No model is configured.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Resolve active model capabilities before changing reasoning.
        var activeSelection = !_activeModelSelectionAvailable
            ? null
            : await _presenter.GetActiveModelSelectionAsync(cancellationToken);
        var activeProfileId = activeSelection?.Profile.Id
            ?? _sessionPreferences.CurrentProfileId
            ?? _startupProfileId;
        var activeProfile = activeSelection?.Profile
            ?? (activeProfileId is null ? null : _modelCatalog.Get(activeProfileId.Value));

        // Stop when no active model profile can be resolved.
        if (activeProfile is null || activeProfileId is null)
        {
            await _surface.WriteAsync(
                "No model is configured.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Build the capability details used by status and validation messages.
        var levels = activeProfile.SupportedReasoningLevels
            .Select(level => level.Value);
        var supportedList = string.Join(", ", levels);
        var capability = activeProfile.ReasoningCapability;

        // Show the current reasoning state when no level is supplied.
        if (commandText.Length == 10)
        {
            // Describe whether the active model allows reasoning changes.
            var control = capability.Controllability switch
            {
                // List levels when reasoning is user-selectable.
                ReasoningControllability.Selectable => $"selectable ({supportedList})",

                // Explain reasoning that cannot be disabled by the user.
                ReasoningControllability.AlwaysOn => "always on (not user-controllable)",

                // Mark models without a supported reasoning control.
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

        // Keep fixed or unsupported reasoning settings unchanged.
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

        // Admit only levels supported by the selected model.
        var arg = commandText[10..].Trim();

        // Reject an unknown reasoning level before changing preferences.
        if (!ReasoningLevel.TryParse(arg, out var level))
        {
            await _surface.WriteAsync(
                $"Unknown reasoning level '{arg}'. Supported: {supportedList}.\n",
                PresentationTextRole.Error,
                cancellationToken);
            return;
        }

        // Reject reasoning levels outside the active model's capabilities.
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

        // Use session preferences when active model selection is unavailable.
        if (result is null)
        {
            _sessionPreferences.SetReasoning(activeProfileId.Value, level);
        }

        // Report the effective level and any persistence failure separately.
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
        // Skip status work when Git queries are unavailable.
        if (_gitQueries is null)
        {
            return null;
        }

        // Bound optional Git status work without cancelling the caller.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));

        // Query Git with the bounded status token.
        try
        {
            return await _gitQueries.GetWorkingTreeStatusAsync(path, timeout.Token);
        }

        // Omit optional status when its local time limit expires.
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        // Omit optional status after an expected Git query failure.
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            return null;
        }
    }

    private SessionStatusSnapshot WithAgentStatus(SessionStatusSnapshot status, SessionId sessionId)
    {
        // Match retained usage to the current model selection.
        var request = _sessionUsage?.GetRequestStatus(sessionId);
        var profile = request is null ? null : _modelCatalog?.Profiles.FirstOrDefault(profile => profile.Id == request.ProfileId);
        var useRequestIdentity = _sessionPreferences is null && request is not null;
        var useRequestContext = request is not null
            && (_sessionPreferences?.CurrentProfileId is not { } selectedProfile || request.ProfileId == selectedProfile);

        // Apply usage only when its model identity matches the selected context.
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
