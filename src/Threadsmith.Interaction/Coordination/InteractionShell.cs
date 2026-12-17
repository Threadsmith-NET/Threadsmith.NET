namespace Threadsmith.Interaction.Coordination;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <summary>Terminal-independent presenter state used by the TUI test harness.</summary>
public sealed record InteractionShellSnapshot(
    string Navigation,
    string Workspace,
    string Composer,
    string Status,
    string? RepositoryPath = null,
    RepositoryTrustLevel? RepositoryTrust = null,
    string? SolutionPath = null,
    IReadOnlyList<string>? TargetFrameworks = null,
    SemanticConfidenceLevel SemanticConfidence = SemanticConfidenceLevel.None,
    bool IsSemanticLoadComplete = false);

/// <summary>Result of the interactive repository trust and solution-selection workflow.</summary>
/// <param name="Repository">Opened repository, or <see langword="null"/> when trust was cancelled.</param>
/// <param name="Solution">Selected solution, or <see langword="null"/> when none was selected.</param>
/// <param name="UsedRememberedSolution">Whether startup auto-selected the repository preference.</param>
public sealed record InteractionRepositoryOpenWorkflowResult(
    RepositoryOpenResult? Repository,
    SolutionSelectionResult? Solution,
    bool UsedRememberedSolution = false);

/// <summary>Maps user actions to application commands and renders projection snapshots.</summary>
public class InteractionPresenter
{
    private readonly ICommandDispatcher _dispatcher;
    private readonly IProjectionStore _projections;

    /// <summary>Initializes a new instance of the <see cref="InteractionPresenter"/> class.</summary>
    public InteractionPresenter(ICommandDispatcher dispatcher, IProjectionStore projections)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(projections);
        _dispatcher = dispatcher;
        _projections = projections;
    }

    /// <summary>Gets the current host-owned session projection for a terminal workflow.</summary>
    public Task<SessionProjection?> GetSessionProjectionAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _projections.GetAsync<SessionProjection>(
            new ProjectionKey("session", sessionId.Value.ToString("D")),
            cancellationToken);
    }

    /// <summary>Creates a session through the command boundary.</summary>
    public Task<SessionId> CreateSessionAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new CreateSessionCommand(name), cancellationToken);
    }

    /// <summary>Creates and activates a fresh durable session.</summary>
    public Task<SessionTransitionResult> CreateNewSessionAsync(CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new CreateNewSessionCommand(), cancellationToken);
    }

    /// <summary>Lists repository-scoped resumable sessions.</summary>
    public Task<IReadOnlyList<SessionCatalogEntry>> ListResumableSessionsAsync(
        int maximumCount = 100,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ListResumableSessionsCommand(maximumCount), cancellationToken);
    }

    /// <summary>Resumes one exact durable session.</summary>
    public Task<SessionTransitionResult> ResumeSessionAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ResumeSessionCommand(sessionId), cancellationToken);
    }

    /// <summary>Clones and activates the current session.</summary>
    public Task<SessionTransitionResult> CloneSessionAsync(CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new CloneSessionCommand(), cancellationToken);
    }

    /// <summary>Submits composer text through the command boundary.</summary>
    public Task<RunId> SubmitAsync(
        SessionId sessionId,
        string text,
        CancellationToken cancellationToken = default)
    {
        return SubmitAsync(sessionId, text, RepositoryIntelligenceOperation.None, cancellationToken);
    }

    /// <summary>Submits explicit intelligence work through ordinary run execution.</summary>
    public Task<RunId> SubmitAsync(SessionId sessionId, string text, RepositoryIntelligenceOperation operation, CancellationToken cancellationToken = default)
    {
        return SubmitAsync(sessionId, text, operation, null, cancellationToken);
    }

    /// <summary>Submits onboarding depth through the ordinary command boundary.</summary>
    public Task<RunId> SubmitAsync(SessionId sessionId, string text, RepositoryIntelligenceOperation operation, int? historyDepth, CancellationToken cancellationToken = default) => SubmitAsync(sessionId, text, operation, historyDepth, null, cancellationToken);

    /// <summary>Submits image references through the same ordinary foreground lifetime.</summary>
    public Task<RunId> SubmitAsync(SessionId sessionId, string text, RepositoryIntelligenceOperation operation, int? historyDepth, IReadOnlyList<ImageArtifact>? images, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SubmitRequestCommand(sessionId, text) { IntelligenceOperation = operation, IntelligenceHistoryDepth = historyDepth, Images = images ?? [] },
            cancellationToken);
    }

    /// <summary>Reads or changes the session goal through the local command boundary.</summary>
    public Task<SessionGoalResult> ManageGoalAsync(SessionGoalCommand command, CancellationToken cancellationToken = default) =>
        _dispatcher.DispatchAsync(command, cancellationToken);

    /// <summary>Claims coalesced automatic work at the ordinary composer admission boundary.</summary>
    public Task<bool> TakeIntelligenceRefreshAsync(SessionId sessionId, string repositoryPath, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new TakeRepositoryIntelligenceRefreshCommand(sessionId, repositoryPath), cancellationToken);
    }

    /// <summary>Uses the shared command boundary for explicit intelligence state changes.</summary>
    public Task<RepositoryIntelligenceStatus> ManageIntelligenceAsync(ManageRepositoryIntelligenceCommand command, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(command, cancellationToken);
    }

    /// <summary>Reports or saves the active repository's semantic workload resolver preference.</summary>
    public Task<bool?> WorkloadResolverAsync(WorkloadResolverCommand command, CancellationToken cancellationToken = default) =>
        _dispatcher.DispatchAsync(command, cancellationToken);

    /// <summary>Forces one authoritative semantic refresh through the command boundary.</summary>
    public Task<SemanticRefreshResult> ForceSemanticRefreshAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ForceSemanticRefreshCommand(sessionId),
            cancellationToken);
    }

    /// <summary>Accepts current diagnostics as a new baseline after the caller obtains explicit user consent.</summary>
    public Task<ValidationBaselineRecoveryResult> RecoverValidationBaselineAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new RecoverValidationBaselineCommand(sessionId), cancellationToken);
    }

    /// <summary>Waits for a submitted run to finish.</summary>
    public Task<bool> WaitAsync(RunId runId, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new WaitForRunCommand(runId), cancellationToken);
    }

    /// <summary>Cancels work through the command boundary.</summary>
    public Task<bool> CancelAsync(
        SessionId sessionId,
        RunId runId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new CancelRunCommand(sessionId, runId),
            cancellationToken);
    }

    /// <summary>Requests one idempotent steering pause for an active run.</summary>
    public Task<RunSteeringPauseRequestResult> RequestRunSteeringPauseAsync(
        SessionId sessionId,
        RunId runId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RequestRunSteeringPauseCommand(sessionId, runId),
            cancellationToken);
    }

    /// <summary>Waits until one requested steering pause reaches a safe boundary.</summary>
    public Task<RunSteeringPauseWaitResult> WaitForRunSteeringPauseAsync(
        SessionId sessionId,
        RunId runId,
        SteeringPauseId pauseId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new WaitForRunSteeringPauseCommand(sessionId, runId, pauseId),
            cancellationToken);
    }

    /// <summary>Submits or dismisses one ready steering prompt.</summary>
    public Task<RunSteeringSubmissionResult> SubmitRunSteeringAsync(
        SessionId sessionId,
        RunId runId,
        SteeringPauseId pauseId,
        string? text,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SubmitRunSteeringCommand(sessionId, runId, pauseId, text),
            cancellationToken);
    }

    /// <summary>Lists enabled models through the shared host command boundary.</summary>
    public Task<IReadOnlyList<SelectableModelEntry>> ListActiveModelsAsync(
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ListActiveModelsCommand(), cancellationToken);
    }

    /// <summary>Gets the current model selection through the shared host command boundary.</summary>
    public Task<ActiveModelSelectionSnapshot> GetActiveModelSelectionAsync(
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new GetActiveModelSelectionCommand(), cancellationToken);
    }

    /// <summary>Selects one model through the shared host command boundary.</summary>
    public Task<ActiveModelSelectionResult> SelectActiveModelAsync(
        ModelProfileId profileId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new SelectActiveModelCommand(profileId), cancellationToken);
    }

    /// <summary>Changes active-model reasoning through the shared host command boundary.</summary>
    public Task<ActiveModelSelectionResult> SetActiveReasoningAsync(
        ReasoningLevel reasoningLevel,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new SetActiveReasoningCommand(reasoningLevel), cancellationToken);
    }

    /// <summary>Inspects secret-free model discovery status through the shared host boundary.</summary>
    public Task<ModelCatalogProviderStatus> GetModelCatalogStatusAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new GetModelCatalogStatusCommand(providerId), cancellationToken);
    }

    /// <summary>Refreshes model metadata for the next startup through the shared host boundary.</summary>
    public Task<ModelCatalogRefreshResult> RefreshModelCatalogAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new RefreshModelCatalogCommand(providerId), cancellationToken);
    }

    /// <summary>Runs a model-provider authentication operation through the shared host boundary.</summary>
    public Task<ModelProviderAuthenticationResult> ManageModelProviderAuthenticationAsync(
        string providerId,
        ModelProviderAuthenticationAction action,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ManageModelProviderAuthenticationCommand(providerId, action),
            cancellationToken);
    }

    /// <summary>Sets the code_explore output format through the shared host boundary.</summary>
    public Task<CodeExploreOutputSnapshot> SetCodeExploreOutputFormatAsync(
        SessionId sessionId,
        CodeExploreOutputFormat outputFormat,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetCodeExploreOutputFormatCommand(sessionId, outputFormat),
            cancellationToken);
    }

    /// <summary>Sets code_explore output inspection through the shared host boundary.</summary>
    public Task<CodeExploreOutputSnapshot> SetCodeExploreOutputInspectionAsync(
        SessionId sessionId,
        bool inspectCodeExploreOutput,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetCodeExploreOutputInspectionCommand(sessionId, inspectCodeExploreOutput),
            cancellationToken);
    }

    /// <summary>Executes one MCP lifecycle operation through the shared host manager.</summary>
    public Task<McpManagementResult> ManageMcpAsync(
        McpManagementRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _dispatcher.DispatchAsync(new ExecuteMcpManagementCommand(request), cancellationToken);
    }

    /// <summary>Lists configured lifecycle-hook handlers.</summary>
    public Task<IReadOnlyList<HookHandlerDescriptor>> ListHooksAsync(CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ListHooksCommand(), cancellationToken);
    }

    /// <summary>Inspects one configured lifecycle-hook handler.</summary>
    public Task<HookHandlerDescriptor?> InspectHookAsync(
        HookHandlerId handlerId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new InspectHookCommand(handlerId), cancellationToken);
    }

    /// <summary>Applies a process-local lifecycle-hook enablement override.</summary>
    public Task<bool> SetHookEnabledAsync(
        HookHandlerId handlerId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new SetHookEnabledCommand(handlerId, enabled), cancellationToken);
    }

    /// <summary>Tests only the selected lifecycle-hook handler.</summary>
    public Task<HookBoundaryDecision> TestHookAsync(
        HookHandlerId handlerId,
        SessionId sessionId,
        string? repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new TestHookCommand(handlerId, sessionId, repositoryIdentity),
            cancellationToken);
    }

    /// <summary>Approves one exact repository lifecycle-hook declaration externally.</summary>
    public Task<bool> ApproveRepositoryHookAsync(
        SessionId sessionId,
        HookRepositoryApproval approval,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ApproveRepositoryHookCommand(sessionId, approval),
            cancellationToken);
    }

    /// <summary>Revokes one repository lifecycle-hook approval.</summary>
    public Task<bool> RevokeRepositoryHookAsync(
        SessionId sessionId,
        string repositoryIdentity,
        HookHandlerId handlerId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RevokeRepositoryHookCommand(sessionId, repositoryIdentity, handlerId),
            cancellationToken);
    }

    /// <summary>Queries bounded lifecycle-hook audit history.</summary>
    public Task<IReadOnlyList<HookAuditRecord>> QueryHookAuditAsync(
        string? repositoryIdentity,
        HookHandlerId? handlerId = null,
        int maximumCount = 100,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new QueryHookAuditCommand(repositoryIdentity, handlerId, maximumCount),
            cancellationToken);
    }

    /// <summary>Refreshes metadata-only skill discovery.</summary>
    public Task<SkillCatalogSnapshot> RefreshSkillsAsync(CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new RefreshSkillsCommand(), cancellationToken);
    }

    /// <summary>Lists bounded metadata-only skill candidates.</summary>
    public Task<IReadOnlyList<SkillCatalogCandidate>> ListSkillsAsync(
        SkillCatalogQuery query,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ListSkillsCommand(query), cancellationToken);
    }

    /// <summary>Gets one explicit skill candidate.</summary>
    public Task<SkillCatalogCandidate> GetSkillAsync(
        string selector,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new GetSkillCommand(selector), cancellationToken);
    }

    /// <summary>Imports a trusted skill archive into the user catalog.</summary>
    public Task<SkillCatalogCandidate> InstallSkillAsync(
        string archivePath,
        string source,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new InstallSkillCommand(archivePath, source),
            cancellationToken);
    }

    /// <summary>Uninstalls one exact inactive and unpinned user package.</summary>
    public Task<bool> UninstallSkillAsync(
        string selector,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new UninstallSkillCommand(selector), cancellationToken);
    }

    /// <summary>Evaluates one skill against current invocation facts without loading bodies.</summary>
    public Task<SkillCompatibilityResult> GetSkillCompatibilityAsync(
        string selector,
        SkillInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new GetSkillCompatibilityCommand(selector, request),
            cancellationToken);
    }

    /// <summary>Lists separate agent package metadata and availability.</summary>
    public Task<IReadOnlyList<AgentCatalogCandidate>> ListAgentsAsync(AgentId? agentId = null, CancellationToken cancellationToken = default)
        => _dispatcher.DispatchAsync(new ListAgentsCommand(agentId), cancellationToken);

    /// <summary>Verifies one agent, optionally requiring the displayed exact package.</summary>
    public Task<AgentCatalogCandidate> VerifyAgentAsync(AgentId agentId, AgentCatalogCandidate? expected, CancellationToken cancellationToken = default)
        => _dispatcher.DispatchAsync(new VerifyAgentCommand(agentId, expected), cancellationToken);

    /// <summary>Changes exact agent policy through the shared command handler.</summary>
    public Task<AgentCatalogCandidate> SetAgentEnabledAsync(AgentId agentId, bool enabled, AgentCatalogCandidate? expected, CancellationToken cancellationToken = default)
        => _dispatcher.DispatchAsync(new SetAgentEnabledCommand(agentId, enabled, expected), cancellationToken);

    /// <summary>Verifies one explicit skill package.</summary>
    public Task<SkillCatalogCandidate> VerifySkillAsync(
        string selector,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new VerifySkillCommand(selector), cancellationToken);
    }

    /// <summary>Changes external exact-package enablement policy.</summary>
    public Task<SkillCatalogCandidate> SetSkillEnabledAsync(
        string selector,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetSkillEnabledCommand(selector, enabled),
            cancellationToken);
    }

    /// <summary>Pins one exact immutable skill package.</summary>
    public Task<SkillPackageIdentity> PinSkillAsync(
        string selector,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new PinSkillCommand(selector), cancellationToken);
    }

    /// <summary>Starts one governed skill invocation.</summary>
    public Task<SkillInvocationResult> InvokeSkillAsync(
        SkillInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new InvokeSkillCommand(request), cancellationToken);
    }

    /// <summary>Continues one waiting skill invocation with a host-owned result.</summary>
    public Task<SkillInvocationResult> ContinueSkillAsync(
        SkillInvocationId invocationId,
        string hostResultJson,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ContinueSkillCommand(invocationId, hostResultJson),
            cancellationToken);
    }

    /// <summary>Resumes one safe skill workflow checkpoint.</summary>
    public Task<SkillInvocationResult> ResumeSkillAsync(
        SkillInvocationId invocationId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ResumeSkillCommand(invocationId), cancellationToken);
    }

    /// <summary>Gets one durable skill invocation checkpoint.</summary>
    public Task<SkillWorkflowCheckpoint?> GetSkillInvocationAsync(
        SkillInvocationId invocationId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new GetSkillInvocationCommand(invocationId),
            cancellationToken);
    }

    /// <summary>Cancels one skill invocation.</summary>
    public Task<bool> CancelSkillInvocationAsync(
        SkillInvocationId invocationId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new CancelSkillInvocationCommand(invocationId),
            cancellationToken);
    }

    /// <summary>Gets one inspectable parallel-agent run tree.</summary>
    public Task<DelegationCheckpoint?> GetDelegationAsync(
        DelegationId delegationId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new GetDelegationCommand(delegationId),
            cancellationToken);
    }

    /// <summary>Cancels a complete parallel-agent delegation.</summary>
    public Task<bool> CancelDelegationAsync(
        DelegationId delegationId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new CancelDelegationCommand(delegationId),
            cancellationToken);
    }

    /// <summary>Cancels one child assignment.</summary>
    public Task<bool> CancelAgentAssignmentAsync(
        DelegationId delegationId,
        AgentAssignmentId assignmentId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new CancelAgentAssignmentCommand(delegationId, assignmentId),
            cancellationToken);
    }

    /// <summary>Gets durable repository trust through the application command boundary.</summary>
    public Task<RepositoryTrustState?> GetRepositoryTrustAsync(
        string repositoryPath,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new GetRepositoryTrustCommand(repositoryPath),
            cancellationToken);
    }

    /// <summary>Gets repository initialization eligibility through the application command boundary.</summary>
    public Task<RepositoryInitializationStatus> GetRepositoryInitializationStatusAsync(
        string repositoryPath,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new GetRepositoryInitializationStatusCommand(repositoryPath),
            cancellationToken);
    }

    /// <summary>Scaffolds repository configuration through the application command boundary.</summary>
    public Task<RepositoryInitializationResult> InitializeRepositoryAsync(
        string repositoryPath,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new InitializeRepositoryCommand(repositoryPath),
            cancellationToken);
    }

    /// <summary>Opens a repository through the application command boundary.</summary>
    public Task<RepositoryOpenResult> OpenRepositoryAsync(
        SessionId sessionId,
        string repositoryPath,
        RepositoryTrustLevel trustLevel,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new OpenRepositoryCommand(sessionId, repositoryPath, trustLevel),
            cancellationToken);
    }

    /// <summary>Selects a solution through the application command boundary.</summary>
    public Task<SolutionSelectionResult> SelectSolutionAsync(
        SessionId sessionId,
        WorkspaceId workspaceId,
        string solutionPath,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SelectSolutionCommand(sessionId, workspaceId, solutionPath),
            cancellationToken);
    }

    /// <summary>Captures a baseline through the application command boundary.</summary>
    public Task<WorkspaceBaseline> RecordBaselineAsync(
        SessionId sessionId,
        WorkspaceId workspaceId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RecordBaselineCommand(sessionId, workspaceId),
            cancellationToken);
    }

    /// <summary>Captures structured compiler diagnostics against the immutable baseline.</summary>
    public Task<BaselineCapture> CaptureBaselineBuildAsync(
        BuildValidationRequest request,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new CaptureBaselineBuildCommand(request), cancellationToken);
    }

    /// <summary>Builds and classifies an affected mutation set through the validation pipeline.</summary>
    public Task<MutationValidationResult> ValidateMutationAsync(
        ValidateMutationCommand command,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(command, cancellationToken);
    }

    /// <summary>Gets the exact staged mutation referenced by a review-ready event.</summary>
    public Task<StagedMutationSet> GetMutationReviewAsync(
        SessionId sessionId,
        MutationSetId mutationSetId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new GetMutationReviewCommand(sessionId, mutationSetId),
            cancellationToken);
    }

    /// <summary>Changes whether one mutation's individual preview is rendered.</summary>
    public Task<MutationPreview> SetMutationPreviewAsync(
        SessionId sessionId,
        MutationSetId mutationSetId,
        MutationId mutationId,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetMutationPreviewCommand(
                sessionId,
                mutationSetId,
                mutationId,
                isEnabled),
            cancellationToken);
    }

    /// <summary>Applies source instructions through the shared execution owner.</summary>
    public Task<SourceEditReceipt> ApplySourceEditAsync(ApplySourceEditCommand command, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(command, cancellationToken);
    }

    /// <summary>Declines a pending exact edit review and releases the ordinary conversation.</summary>
    public Task<bool> RejectSourceEditAsync(SessionId sessionId, MutationSetId mutationSetId, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new RejectSourceEditCommand(sessionId, mutationSetId), cancellationToken);
    }

    /// <summary>Commits an explicitly approved mutation selection.</summary>
    public Task<MutationCommitResult> CommitMutationSetAsync(
        SessionId sessionId,
        MutationSetId mutationSetId,
        MutationApproval approval,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new AuthorizeSourceEditCommand(sessionId, mutationSetId, approval),
            cancellationToken);
    }

    /// <summary>Discards staging or restores a committed mutation set.</summary>
    public Task<MutationRollbackResult> RollbackMutationSetAsync(
        SessionId sessionId,
        MutationSetId mutationSetId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RollbackMutationSetCommand(sessionId, mutationSetId),
            cancellationToken);
    }

    /// <summary>Proposes a compiler-aware symbol rename through the command boundary.</summary>
    public Task<SemanticMutationResult> ProposeRenameAsync(
        RenameSymbolMutationRequest request,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new RenameSymbolCommand(request), cancellationToken);
    }

    /// <summary>Proposes a bounded compiler-aware syntax replacement through the command boundary.</summary>
    public Task<SemanticMutationResult> ProposeSyntaxReplacementAsync(
        SyntaxReplacementMutationRequest request,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ReplaceSyntaxNodeCommand(request), cancellationToken);
    }

    /// <summary>Changes the durable conversation mode for future requests.</summary>
    public Task<bool> SetConversationModeAsync(
        SessionId sessionId,
        ConversationContextMode mode,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetConversationContextModeCommand(sessionId, mode),
            cancellationToken);
    }

    /// <summary>Gets durable conversation mode and archive metadata.</summary>
    public Task<ConversationStateSnapshot> GetConversationStateAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new GetConversationStateCommand(sessionId),
            cancellationToken);
    }

    /// <summary>Gets bounded recent archived messages for a resumed conversation view.</summary>
    public Task<ConversationStateSnapshot> GetConversationHistoryAsync(
        SessionId sessionId,
        ConversationHistoryWindow historyWindow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(historyWindow);
        return _dispatcher.DispatchAsync(
            new GetConversationStateCommand(sessionId, IncludeBodies: true) { HistoryWindow = historyWindow },
            cancellationToken);
    }

    /// <summary>Gets the exact context inspection for a run.</summary>
    public Task<ContextInspectionProjection?> GetContextInspectionAsync(
        RunId runId,
        CancellationToken cancellationToken = default)
    {
        return GetContextInspectionAsync(runId, null, cancellationToken);
    }

    /// <summary>Gets assembly inspection and the latest actual primary request for a session.</summary>
    public Task<ContextInspectionProjection?> GetContextInspectionAsync(
        RunId runId,
        SessionId? sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new GetContextInspectionCommand(runId, sessionId), cancellationToken);
    }

    /// <summary>Requests safe turn-boundary conversation compaction.</summary>
    public Task<bool> CompactConversationAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RequestConversationCompactionCommand(sessionId),
            cancellationToken);
    }

    /// <summary>Creates an explicit repository-scoped memory item through the host boundary.</summary>
    public Task<RepositoryMemoryOperationResult> RememberRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        string text,
        CancellationToken cancellationToken = default)
    {
        return RememberRepositoryMemoryAsync(sessionId, repositoryIdentity, text, null, cancellationToken);
    }

    /// <summary>Creates an explicit repository-scoped memory item with an optional type.</summary>
    public Task<RepositoryMemoryOperationResult> RememberRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        string text,
        RepositoryMemoryType? memoryType,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RememberRepositoryMemoryCommand(sessionId, repositoryIdentity, text, memoryType),
            cancellationToken);
    }

    /// <summary>Runs a manual add including explicit collision confirmations and metadata.</summary>
    public Task<RepositoryMemoryOperationResult> RememberRepositoryMemoryAsync(
        RememberRepositoryMemoryCommand command, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(command, cancellationToken);
    }

    /// <summary>Updates a displayed revision with optional metadata.</summary>
    public Task<RepositoryMemoryEntry> UpdateRepositoryMemoryAsync(
        UpdateRepositoryMemoryCommand command, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(command, cancellationToken);
    }

    /// <summary>Lists committed tool statistics through the host boundary.</summary>
    public Task<ToolStatisticsSnapshot> ListToolStatisticsAsync(SessionId sessionId, string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ListToolStatisticsCommand(sessionId, repositoryIdentity), cancellationToken);
    }

    /// <summary>Resets statistics and obtains a fresh snapshot after committed acknowledgement.</summary>
    public async Task<ToolStatisticsSnapshot> ResetToolStatisticsAsync(SessionId sessionId, string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        var committed = await _dispatcher.DispatchAsync(new ResetToolStatisticsCommand(sessionId, repositoryIdentity), cancellationToken);
        if (!committed)
        {
            throw new InvalidOperationException("Tool statistics reset was not acknowledged.");
        }

        return await ListToolStatisticsAsync(sessionId, repositoryIdentity, cancellationToken);
    }

    /// <summary>Lists repository-scoped memory through the host boundary.</summary>
    public Task<RepositoryMemoryReadSnapshot> ListRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ListRepositoryMemoryCommand(sessionId, repositoryIdentity),
            cancellationToken);
    }

    /// <summary>Inspects one repository-scoped memory item through the host boundary.</summary>
    public Task<RepositoryMemoryEntry?> InspectRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        RepositoryMemoryId memoryId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new InspectRepositoryMemoryCommand(sessionId, repositoryIdentity, memoryId),
            cancellationToken);
    }

    /// <summary>Updates an existing memory in place through the shared host boundary.</summary>
    public Task<RepositoryMemoryEntry> UpdateRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        RepositoryMemoryId memoryId,
        string replacementText,
        CancellationToken cancellationToken = default)
    {
        return UpdateRepositoryMemoryAsync(sessionId, repositoryIdentity, memoryId, replacementText, null, cancellationToken);
    }

    /// <summary>Updates an existing memory in place with an optional type.</summary>
    public Task<RepositoryMemoryEntry> UpdateRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        RepositoryMemoryId memoryId,
        string replacementText,
        RepositoryMemoryType? memoryType,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new UpdateRepositoryMemoryCommand(sessionId, repositoryIdentity, memoryId, replacementText, memoryType),
            cancellationToken);
    }

    /// <summary>Supersedes one repository-scoped memory item through the host boundary.</summary>
    public Task<RepositoryMemoryEntry> SupersedeRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        RepositoryMemoryId memoryId,
        string replacementText,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SupersedeRepositoryMemoryCommand(sessionId, repositoryIdentity, memoryId, replacementText),
            cancellationToken);
    }

    /// <summary>Forgets one repository-scoped memory item through the host boundary.</summary>
    public Task<bool> ForgetRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        RepositoryMemoryId memoryId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ForgetRepositoryMemoryCommand(sessionId, repositoryIdentity, memoryId),
            cancellationToken);
    }

    /// <summary>Validates repository-scoped memory through the host boundary.</summary>
    public Task<RepositoryMemoryReadSnapshot> ValidateRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ValidateRepositoryMemoryCommand(sessionId, repositoryIdentity),
            cancellationToken);
    }

    /// <summary>Renders host-owned state.</summary>
    public async Task<InteractionShellSnapshot> RenderAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        var state = await GetSessionProjectionAsync(sessionId, cancellationToken);
        var semanticStatus = state?.IsSemanticLoadComplete == true
            && state.SemanticConfidence == SemanticConfidenceLevel.None
            ? "Unavailable"
            : state?.SemanticConfidence.ToString() ?? nameof(SemanticConfidenceLevel.None);
        var repositorySummary = state?.RepositoryPath is null
            ? string.Empty
            : $"Repository: {state.RepositoryPath}\n"
                + $"Trust: {state.RepositoryTrust}\n"
                + (state.SolutionPath is null ? string.Empty : $"Solution: {state.SolutionPath}\n")
                + (state.TargetFrameworks.Count == 0
                    ? string.Empty
                    : $"Target frameworks: {string.Join(", ", state.TargetFrameworks)}\n")
                + $"Semantic confidence: {semanticStatus}\n";
        var toolActivity = state?.ToolActivity.Select(tool =>
            {
                var status = tool.IsCompleted
                    ? tool.Succeeded ? "succeeded" : "failed"
                    : "running";
                var error = tool.Error is null ? string.Empty : $" - {tool.Error}";
                var result = tool.ResultPreview is null
                    ? string.Empty
                    : $"\n{tool.ResultPreview}\n";
                var origin = tool.ActivityOrigin is null ? string.Empty : $" [{tool.ActivityOrigin}]";
                return $"Tool {tool.ToolName} ({tool.RequestedBy}){(tool.IsScriptOrigin ? " (csharp_scripting)" : string.Empty)}{origin}: {status}{error}{result}\n";
            }) ?? [];
        var approvals = state?.PendingApprovals.Select(approval =>
            $"Approval pending: {approval.Action}\n") ?? [];
        var plan = state?.Plan is null
            ? string.Empty
            : $"Plan revision {state.Plan.Plan.Revision} ({state.Plan.Status}): "
                + $"{state.Plan.Plan.Summary}\n"
                + string.Concat(state.Plan.Plan.Steps.Select((step, index) =>
                        $"  {index + 1}. {step.Title} — {step.ExpectedOutcome}\n"));
        var context = state?.ContextInspection is null
            ? string.Empty
            : $"Context: logical {state.ContextInspection.LogicalTokens}, wire "
                + $"{state.ContextInspection.WireInputTokens}/"
                + $"{state.ContextInspection.TokenBudget} tokens; "
                + $"evidence {state.ContextInspection.Evidence.Count(item => item.Included)}/"
                + $"{state.ContextInspection.Evidence.Count}\n"
                + string.Concat(state.ContextInspection.Evidence.Select(item =>
                        $"  {(item.Included ? "included" : "omitted")} "
                        + $"{item.Kind}: {item.Rationale}\n"))
                + ContextUsageFormatter.FormatMemoryContext(state.ContextInspection.RepositoryMemoryItems)
                + string.Concat(state.ContextInspection.PromptAssets.Select(asset =>
                        $"  prompt {asset.Position}: {asset.Id}@{asset.Version}\n"))
                + string.Concat(state.ContextInspection.ModelRationale.Select(reason =>
                        $"  model: {reason}\n"));
        var diagnostics = state?.Diagnostics.Count > 0
            ? $"Diagnostics ({state.Diagnostics.Count}):\n"
                + string.Concat(state.Diagnostics.Select(diagnostic =>
                        $"  {diagnostic.Severity} {diagnostic.Code} "
                        + $"[{diagnostic.Classification}; {diagnostic.Confidence}] "
                        + (diagnostic.File is null
                            ? string.Empty
                            : $"{diagnostic.File}"
                                + (diagnostic.Range is null
                                    ? string.Empty
                                    : $"({diagnostic.Range.StartLine},{diagnostic.Range.StartColumn})")
                                + ": ")
                        + $"{diagnostic.Message}\n"))
            : string.Empty;
        var tests = state?.TestValidation is null
            ? string.Empty
            : $"Tests ({state.TestValidation.Passed} passed, "
                + $"{state.TestValidation.Failed} failed, {state.TestValidation.Skipped} skipped):\n"
                + string.Concat(state.TestValidation.Selection.Rationale.Select(reason =>
                        $"  selection: {reason}\n"))
                + string.Concat(state.TestValidation.Results.Select(result =>
                        $"  {result.Project.Name}: {result.Outcome} "
                        + $"({result.Passed} passed, {result.Failed} failed, "
                        + $"{result.Skipped} skipped; {result.Duration.TotalMilliseconds:F0} ms)\n"));
        var mutation = state?.Mutation is null
            ? string.Empty
            : $"Mutation set {state.Mutation.MutationSetId} "
                + $"({state.Mutation.IsolationMode}; {state.Mutation.RequiredApproval}; "
                + $"{state.Mutation.Preview.AddedLines} added, "
                + $"{state.Mutation.Preview.RemovedLines} removed)\n"
                + string.Concat(state.Mutation.Preview.LifecycleChanges.Select(change =>
                        $"Lifecycle {change.Type}: {change.SourcePath}"
                        + (change.DestinationPath is null ? string.Empty : $" -> {change.DestinationPath}")
                        + $" [{change.Risk}{(change.IsCaseOnlyMove ? ", case-only" : string.Empty)}]\n"))
                + InteractionPresentationFormatter.FormatUnifiedDiffForDisplay(state.Mutation.Preview.UnifiedDiff)
                + string.Concat(state.Mutation.Preview.Changes
                        .Where(change => change.PreviewEnabled)
                        .Select(change =>
                            $"Change {change.MutationId} ({change.RelativePath})\n"
                            + InteractionPresentationFormatter.FormatUnifiedDiffForDisplay(change.UnifiedDiff)));
        var workspace = state is null
            ? string.Empty
            : repositorySummary
                + string.Concat(state.Activity)
                + string.Concat(toolActivity)
                + plan
                + context
                + diagnostics
                + tests
                + mutation
                + string.Concat(approvals);
        return state is null
            ? new InteractionShellSnapshot("Sessions", "No session", string.Empty, "Idle")
            : new InteractionShellSnapshot(
                "Sessions\nSolution Browser\nContext\nPlans\nDiagnostics\nTests\nApprovals",
                workspace,
                string.Empty,
                state.Error ?? state.Phase.ToString(),
                state.RepositoryPath,
                state.RepositoryTrust,
                state.SolutionPath,
                state.TargetFrameworks,
                state.SemanticConfidence,
                state.IsSemanticLoadComplete);
    }
}
