namespace Threadsmith.Cli;

using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <summary>Headless surface over the same application commands used by the TUI.</summary>
public sealed class HeadlessShell
{
    /// <summary>Exit code for an exact model-proposed URL that requires explicit host authority.</summary>
    public const int DirectAuthorizationRequiredExitCode = 3;

    private readonly ICommandDispatcher _dispatcher;
    private readonly TextWriter _output;
    private readonly IProjectionStore _projections;
    private readonly WebFetchAuthorizationAuthority? _webFetchAuthorization;
    private readonly string? _repositoryRoot;
    private readonly TimeSpan _semanticReadinessTimeout;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="HeadlessShell"/> class.</summary>
    public HeadlessShell(
        ICommandDispatcher dispatcher,
        IProjectionStore projections,
        TextWriter output,
        WebFetchAuthorizationAuthority? webFetchAuthorization = null,
        string? repositoryRoot = null,
        TimeSpan? semanticReadinessTimeout = null,
        TimeProvider? timeProvider = null)
    {
        // Validate the required host services before storing dependencies.
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(projections);
        ArgumentNullException.ThrowIfNull(output);

        // Retain the command, projection, and authorization boundaries.
        _dispatcher = dispatcher;
        _projections = projections;
        _output = output;
        _webFetchAuthorization = webFetchAuthorization;
        _repositoryRoot = repositoryRoot;

        // Resolve and validate the semantic-readiness timing settings.
        _semanticReadinessTimeout = semanticReadinessTimeout ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_semanticReadinessTimeout, TimeSpan.Zero, nameof(semanticReadinessTimeout));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Authorizes one exact direct URL for one fetch in the specified active session.</summary>
    public string AuthorizeWebFetch(SessionId sessionId, string url)
    {
        return AuthorizeWebFetchChain(sessionId, [url]);
    }

    /// <summary>Authorizes one exact invocation-bound initial URL and ordered redirect target set.</summary>
    public string AuthorizeWebFetchChain(SessionId sessionId, IReadOnlyList<string> urls)
    {
        if (_webFetchAuthorization is null || string.IsNullOrWhiteSpace(_repositoryRoot))
        {
            throw new InvalidOperationException("Direct web-fetch authorization is not composed for this headless host.");
        }

        return _webFetchAuthorization.GrantDirectUrlChain(_repositoryRoot, sessionId, urls);
    }

    /// <summary>Creates and activates a fresh durable session without prompting.</summary>
    public async Task<SessionTransitionResult> CreateNewSessionAsync(CancellationToken cancellationToken = default)
    {
        var result = await _dispatcher.DispatchAsync(new CreateNewSessionCommand(), cancellationToken);
        _webFetchAuthorization?.RevokeAll();
        return result;
    }

    /// <summary>Lists repository-scoped resumable sessions without prompting.</summary>
    public Task<IReadOnlyList<SessionCatalogEntry>> ListResumableSessionsAsync(
        int maximumCount = 100,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ListResumableSessionsCommand(maximumCount), cancellationToken);
    }

    /// <summary>Resumes one exact durable session without interactive selection.</summary>
    public async Task<SessionTransitionResult> ResumeSessionAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        var result = await _dispatcher.DispatchAsync(
            new ResumeSessionCommand(sessionId),
            cancellationToken);
        _webFetchAuthorization?.RevokeAll();
        return result;
    }

    /// <summary>Clones and activates the current durable session without prompting.</summary>
    public async Task<SessionTransitionResult> CloneSessionAsync(CancellationToken cancellationToken = default)
    {
        var result = await _dispatcher.DispatchAsync(new CloneSessionCommand(), cancellationToken);
        _webFetchAuthorization?.RevokeAll();
        return result;
    }

    /// <summary>Gets the active durable session.</summary>
    public Task<SessionCatalogEntry> GetActiveSessionAsync(CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new GetActiveSessionCommand(), cancellationToken);
    }

    /// <summary>Reports or saves the repository preference for workload resolution in semantic loads.</summary>
    public Task<bool?> WorkloadResolverAsync(WorkspaceId workspaceId, bool? enabled = null, CancellationToken cancellationToken = default) =>
        _dispatcher.DispatchAsync(new WorkloadResolverCommand(workspaceId, enabled), cancellationToken);

    /// <summary>Forces and waits for one complete semantic refresh without creating a model run.</summary>
    public Task<SemanticRefreshResult> ForceSemanticRefreshAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ForceSemanticRefreshCommand(sessionId),
            cancellationToken);
    }

    /// <summary>Accepts current diagnostics as a new baseline after the caller obtains explicit user consent.</summary>
    /// <remarks>This method does not prompt. Recovery does not validate earlier edits or establish build or test results.</remarks>
    public Task<ValidationBaselineRecoveryResult> RecoverValidationBaselineAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new RecoverValidationBaselineCommand(sessionId), cancellationToken);
    }

    /// <summary>Inspects model discovery through the same command boundary as interactive selection.</summary>
    public Task<ModelCatalogProviderStatus> GetModelCatalogStatusAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new GetModelCatalogStatusCommand(providerId), cancellationToken);
    }

    /// <summary>Refreshes provider metadata for the next application startup.</summary>
    public Task<ModelCatalogRefreshResult> RefreshModelCatalogAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new RefreshModelCatalogCommand(providerId), cancellationToken);
    }

    /// <summary>Lists selectable models through the shared host command boundary.</summary>
    public Task<IReadOnlyList<SelectableModelEntry>> ListActiveModelsAsync(
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new ListActiveModelsCommand(), cancellationToken);
    }

    /// <summary>Gets the current active model through the shared host command boundary.</summary>
    public Task<ActiveModelSelectionSnapshot> GetActiveModelSelectionAsync(
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new GetActiveModelSelectionCommand(), cancellationToken);
    }

    /// <summary>Selects and persists one active model through the shared host command boundary.</summary>
    public Task<ActiveModelSelectionResult> SelectActiveModelAsync(
        ModelProfileId profileId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new SelectActiveModelCommand(profileId), cancellationToken);
    }

    /// <summary>Changes and persists active-model reasoning through the shared host command boundary.</summary>
    public Task<ActiveModelSelectionResult> SetActiveReasoningAsync(
        ReasoningLevel reasoningLevel,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(new SetActiveReasoningCommand(reasoningLevel), cancellationToken);
    }

    /// <summary>Sets code_explore model-visible output format through the shared host command boundary.</summary>
    public Task<CodeExploreOutputSnapshot> SetCodeExploreOutputFormatAsync(
        SessionId sessionId,
        CodeExploreOutputFormat outputFormat,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetCodeExploreOutputFormatCommand(sessionId, outputFormat),
            cancellationToken);
    }

    /// <summary>Sets code_explore output inspection through the shared host command boundary.</summary>
    public Task<CodeExploreOutputSnapshot> SetCodeExploreOutputInspectionAsync(
        SessionId sessionId,
        bool inspectCodeExploreOutput,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetCodeExploreOutputInspectionCommand(sessionId, inspectCodeExploreOutput),
            cancellationToken);
    }

    /// <summary>Executes one exact noninteractive MCP lifecycle request through the shared manager.</summary>
    public Task<McpManagementResult> ManageMcpAsync(
        McpManagementRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _dispatcher.DispatchAsync(new ExecuteMcpManagementCommand(request), cancellationToken);
    }

    /// <summary>Writes one stable JSON MCP lifecycle result and returns its documented exit code.</summary>
    public async Task<int> WriteMcpResultAsync(
        McpManagementRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = await ManageMcpAsync(request, cancellationToken);
        var json = JsonSerializer.Serialize(result);
        await _output.WriteLineAsync(json.AsMemory(), cancellationToken);
        return result.ExitCode;
    }

    /// <summary>Changes conversation mode through the same host command used by the TUI.</summary>
    public Task<bool> SetConversationModeAsync(
        SessionId sessionId,
        ConversationContextMode mode,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new SetConversationContextModeCommand(sessionId, mode),
            cancellationToken);
    }

    /// <summary>Writes a stable JSON context-inspection projection for automation.</summary>
    public async Task<bool> WriteContextInspectionAsync(
        RunId runId,
        CancellationToken cancellationToken = default)
    {
        // Retrieve the inspection and leave output untouched when it is unavailable.
        var inspection = await _dispatcher.DispatchAsync(
            new GetContextInspectionCommand(runId),
            cancellationToken);
        if (inspection is null)
        {
            return false;
        }

        // Emit the available inspection as one JSON record.
        var json = JsonSerializer.Serialize(inspection);
        await _output.WriteLineAsync(json.AsMemory(), cancellationToken);
        return true;
    }

    /// <summary>Requests safe conversation compaction through the host command boundary.</summary>
    public Task<bool> CompactConversationAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RequestConversationCompactionCommand(sessionId),
            cancellationToken);
    }

    /// <summary>Creates an explicit repository-scoped memory item through the shared host boundary.</summary>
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

    /// <summary>Lists repository-scoped memory through the shared host boundary.</summary>
    public Task<RepositoryMemoryReadSnapshot> ListRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ListRepositoryMemoryCommand(sessionId, repositoryIdentity),
            cancellationToken);
    }

    /// <summary>Inspects one repository-scoped memory item through the shared host boundary.</summary>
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

    /// <summary>Supersedes one repository-scoped memory item through the shared host boundary.</summary>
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

    /// <summary>Forgets one repository-scoped memory item through the shared host boundary.</summary>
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

    /// <summary>Validates repository-scoped memory through the shared host boundary.</summary>
    public Task<RepositoryMemoryReadSnapshot> ValidateRepositoryMemoryAsync(
        SessionId sessionId,
        string repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new ValidateRepositoryMemoryCommand(sessionId, repositoryIdentity),
            cancellationToken);
    }

    /// <summary>Writes stable JSON repository-memory list output for automation.</summary>
    public async Task WriteRepositoryMemoryListAsync(
        SessionId sessionId,
        string repositoryIdentity,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await ListRepositoryMemoryAsync(
            sessionId,
            repositoryIdentity,
            cancellationToken);
        await _output.WriteLineAsync(JsonSerializer.Serialize(snapshot).AsMemory(), cancellationToken);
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

    /// <summary>Invokes an explicit skill with repository authority, without requiring a solution or a parent model turn.</summary>
    public async Task<int> RunSkillAsync(
        string repositoryPath,
        RepositoryTrustLevel trustLevel,
        string selector,
        string inputJson,
        CancellationToken cancellationToken = default)
    {
        // Establish the session and its repository authority.
        var sessionId = await _dispatcher.DispatchAsync(new CreateSessionCommand("Headless skill"), cancellationToken);
        await _dispatcher.DispatchAsync(new OpenRepositoryCommand(sessionId, repositoryPath, trustLevel), cancellationToken);

        // Invoke the selected skill with a fresh invocation and run identity.
        var result = await InvokeSkillAsync(
            new SkillInvocationRequest
            {
                InvocationId = SkillInvocationId.New(),
                UseDefaultBudget = true,
                SessionId = sessionId,
                RunId = RunId.New(),
                Selector = selector,
                InputJson = inputJson,
                Trust = trustLevel,
                Phase = RunPhase.EvidenceCollection,
                HostBudget = new SkillBudget(),
            },
            cancellationToken);

        // Stream the response in bounded chunks and map completion to an exit code.
        var text = result.Response ?? JsonSerializer.Serialize(result);
        for (var offset = 0; offset < text.Length; offset += 2048)
        {
            await _output.WriteAsync(text.AsMemory(offset, Math.Min(2048, text.Length - offset)), cancellationToken);
        }

        await _output.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken);
        return result.Status == SkillInvocationStatus.Completed ? 0 : 2;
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

    /// <summary>Gets one durable skill workflow checkpoint.</summary>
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

    /// <summary>Writes a stable JSON delegation run tree for automation.</summary>
    public async Task<bool> WriteDelegationAsync(
        DelegationId delegationId,
        CancellationToken cancellationToken = default)
    {
        // Retrieve the checkpoint and report when no delegation is available.
        var checkpoint = await _dispatcher.DispatchAsync(
            new GetDelegationCommand(delegationId),
            cancellationToken);
        if (checkpoint is null)
        {
            return false;
        }

        // Write the available checkpoint as one JSON record.
        await _output.WriteLineAsync(
            JsonSerializer.Serialize(checkpoint).AsMemory(),
            cancellationToken);
        return true;
    }

    /// <summary>Cancels a complete delegation through the shared host boundary.</summary>
    public Task<bool> CancelDelegationAsync(
        DelegationId delegationId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new CancelDelegationCommand(delegationId),
            cancellationToken);
    }

    /// <summary>Cancels one child assignment through the shared host boundary.</summary>
    public Task<bool> CancelAgentAssignmentAsync(
        DelegationId delegationId,
        AgentAssignmentId assignmentId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new CancelAgentAssignmentCommand(delegationId, assignmentId),
            cancellationToken);
    }

    /// <summary>Runs a scripted session and returns a CI-friendly exit code.</summary>
    public async Task<int> RunAsync(
        string sessionName,
        string request,
        CancellationToken cancellationToken = default)
    {
        // Keep scripted execution and cancellation exit handling in one boundary.
        try
        {
            // Create the session before submitting its request.
            var sessionId = await _dispatcher.DispatchAsync(
                new CreateSessionCommand(sessionName),
                cancellationToken);

            // Submit the request and render the completed run.
            var runId = await _dispatcher.DispatchAsync(
                new SubmitRequestCommand(sessionId, request),
                cancellationToken);
            return await WaitAndWriteRunAsync(sessionId, runId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
    }

    /// <summary>Opens a repository, loads a solution when available, and runs one scripted request.</summary>
    public async Task<int> RunRepositoryRequestAsync(
        string sessionName,
        string repositoryPath,
        RepositoryTrustLevel trustLevel,
        string? solutionPath,
        string request,
        CancellationToken cancellationToken = default)
    {
        // Translate repository execution failures into headless exit codes.
        try
        {
            // Create the session and determine whether semantic loading is needed.
            var sessionId = await _dispatcher.DispatchAsync(
                new CreateSessionCommand(sessionName),
                cancellationToken);
            var intelligenceRequest = request.Trim().Equals("/intelligence", StringComparison.OrdinalIgnoreCase)
                || request.TrimStart().StartsWith("/intelligence ", StringComparison.OrdinalIgnoreCase);

            // Open the repository and stop if the required setup cannot complete.
            var repositoryReady = await OpenRepositoryForHeadlessRunAsync(
                sessionId,
                repositoryPath,
                trustLevel,
                solutionPath,
                intelligenceRequest ? RepositoryOperation.Intelligence : RepositoryOperation.Request,
                cancellationToken);
            if (!repositoryReady)
            {
                return 2;
            }

            // Dispatch the prepared request through the shared input path.
            return await RunRepositoryInputAsync(sessionId, repositoryPath, request, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception exception)
        {
            await _output.WriteLineAsync(
                $"Repository request failed: {exception.Message}".AsMemory(),
                cancellationToken);
            return 1;
        }
    }

    /// <summary>Changes whether one mutation has an individual preview.</summary>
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

    /// <summary>Discards staging or safely restores a committed mutation set.</summary>
    public Task<MutationRollbackResult> RollbackMutationSetAsync(
        SessionId sessionId,
        MutationSetId mutationSetId,
        CancellationToken cancellationToken = default)
    {
        return _dispatcher.DispatchAsync(
            new RollbackMutationSetCommand(sessionId, mutationSetId),
            cancellationToken);
    }

    /// <summary>Proposes a compiler-aware symbol rename through the shared command boundary.</summary>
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

    /// <summary>Opens and inventories a repository without invoking a model.</summary>
    public async Task<int> InspectRepositoryAsync(
        string sessionName,
        string repositoryPath,
        RepositoryTrustLevel trustLevel,
        string? solutionPath = null,
        CancellationToken cancellationToken = default)
    {
        // Inspect through the shared repository path and translate failures to exit codes.
        try
        {
            // Establish a session for repository discovery.
            var sessionId = await _dispatcher.DispatchAsync(
                new CreateSessionCommand(sessionName),
                cancellationToken);

            // Inspect the repository and any selected solution without waiting for compilation.
            return await OpenRepositoryForHeadlessRunAsync(
                sessionId,
                repositoryPath,
                trustLevel,
                solutionPath,
                RepositoryOperation.Inspect,
                cancellationToken)
                ? 0
                : 2;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception exception)
        {
            await _output.WriteLineAsync(
                $"Repository discovery failed: {exception.Message}".AsMemory(),
                cancellationToken);
            return 1;
        }
    }

    private async Task<int> RunRepositoryInputAsync(SessionId sessionId, string repositoryPath, string request, CancellationToken cancellationToken)
    {
        // Parse any intelligence command before submitting a model request.
        var operation = RepositoryIntelligenceOperation.None;
        int? historyDepth = null;
        var parts = request.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && parts[0].Equals("/intelligence", StringComparison.OrdinalIgnoreCase))
        {
            var action = parts.Length > 1 ? parts[1].ToLowerInvariant() : "status";

            // Keep destructive reset confirmation on the interactive surface.
            if (action == "reset")
            {
                throw new InvalidOperationException("Run /intelligence reset in the interactive terminal (--tui) and confirm Yes to reset repository intelligence.");
            }

            // Handle metadata and enablement commands without starting a run.
            if (action is "status" or "enable" or "disable")
            {
                var status = await _dispatcher.DispatchAsync(new ManageRepositoryIntelligenceCommand(sessionId, repositoryPath, action), cancellationToken);
                await _output.WriteLineAsync(JsonSerializer.Serialize(status).AsMemory(), cancellationToken);
                return 0;
            }

            // Translate collection commands into their operation and request text.
            operation = action switch
            {
                "onboard" => RepositoryIntelligenceOperation.Onboard,
                "refresh" => RepositoryIntelligenceOperation.Refresh,
                "archeology" when parts.Length == 3 => RepositoryIntelligenceOperation.Archeology,
                _ => throw new ArgumentException("Use /intelligence onboard, refresh, archeology <question>, enable, disable, or status."),
            };
            request = operation == RepositoryIntelligenceOperation.Archeology ? parts[2] : action + " repository intelligence.";
            if (operation == RepositoryIntelligenceOperation.Onboard)
            {
                historyDepth = RepositoryIntelligenceDepth.Parse(parts.Length == 3 ? parts[2] : null);
            }
        }

        // Run the request and consume any follow-up refresh requested after a commit.
        while (true)
        {
            var runId = await _dispatcher.DispatchAsync(new SubmitRequestCommand(sessionId, request) { IntelligenceOperation = operation, IntelligenceHistoryDepth = historyDepth }, cancellationToken);
            var result = await WaitAndWriteRunAsync(sessionId, runId, cancellationToken);
            if (result != 0 || !await _dispatcher.DispatchAsync(new TakeRepositoryIntelligenceRefreshCommand(sessionId, repositoryPath), cancellationToken))
            {
                return result;
            }

            // Prepare the next iteration as a refresh rather than repeating the original request.
            request = "Refresh repository intelligence after an observed commit.";
            operation = RepositoryIntelligenceOperation.Refresh;
            historyDepth = null;
        }
    }

    private async Task<int> WaitAndWriteRunAsync(
        SessionId sessionId,
        RunId runId,
        CancellationToken cancellationToken)
    {
        // Observe run completion while monitoring for edits that need interactive approval.
        var key = new ProjectionKey("session", sessionId.Value.ToString("D"));
        var completion = _dispatcher.DispatchAsync(new WaitForRunCommand(runId), cancellationToken);
        var approvalRequired = false;
        while (!completion.IsCompleted)
        {
            var current = await _projections.GetAsync<MutationStatusProjection>(key, cancellationToken);
            if (current is { IsApplied: false, IsRolledBack: false, RequiredApproval: not MutationApprovalLevel.PolicyAutoApproved } pending)
            {
                // Treat a review that disappeared during lookup as unavailable.
                StagedMutationSet? review;
                try
                {
                    review = await _dispatcher.DispatchAsync(new GetMutationReviewCommand(sessionId, pending.MutationSetId), cancellationToken);
                }
                catch (SourceEditReviewUnavailableException)
                {
                    review = null;
                }

                // Stop only when the pending review belongs to this run.
                if (review?.MutationSet.RunId == runId)
                {
                    approvalRequired = true;
                    await _output.WriteLineAsync("Exact edit approval is required. This headless run stopped without applying the pending edit; earlier applied edits remain recorded.".AsMemory(), cancellationToken);
                    await _dispatcher.DispatchAsync(new CancelRunCommand(sessionId, runId), cancellationToken);

                    // Wait for cancellation to release the owned review and staging.
                    try
                    {
                        await completion;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // The owned run has released its pending review and staging.
                    }

                    break;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }

        // Resolve the outcome and retrieve the final session projection.
        var succeeded = !approvalRequired && await completion;
        var state = await _projections.GetAsync<SessionProjection>(key, cancellationToken);
        if (state is null)
        {
            return 1;
        }

        // Render session activity followed by this run's tool results.
        foreach (var line in state.Activity)
        {
            await _output.WriteAsync(line.AsMemory(), cancellationToken);
        }

        foreach (var tool in state.ToolActivity.Where(tool => tool.RunId == runId))
        {
            var status = tool.IsCompleted
                ? tool.Succeeded ? "succeeded" : "failed"
                : "running";
            await _output.WriteLineAsync(
                $"Tool {tool.ToolName}{(tool.IsScriptOrigin ? " (csharp_scripting)" : string.Empty)}: {status}".AsMemory(),
                cancellationToken);
            if (tool.ResultPreview is not null)
            {
                await _output.WriteLineAsync(
                    tool.ResultPreview.AsMemory(),
                    cancellationToken);
            }

            if (!tool.Succeeded && tool.Error is not null)
            {
                await _output.WriteLineAsync(
                    $"Tool error: {tool.Error}".AsMemory(),
                    cancellationToken);
            }
        }

        // Report pending approvals and the current plan.
        foreach (var approval in state.PendingApprovals)
        {
            await _output.WriteLineAsync(
                $"Approval pending: {approval.Action}".AsMemory(),
                cancellationToken);
        }

        if (state.Plan is { } plan)
        {
            await _output.WriteLineAsync(
                $"Plan revision {plan.Plan.Revision} ({plan.Status}): {plan.Plan.Summary}"
                    .AsMemory(),
                cancellationToken);
            foreach (var step in plan.Plan.Steps)
            {
                await _output.WriteLineAsync(
                    $"- {step.Title}: {step.ExpectedOutcome}".AsMemory(),
                    cancellationToken);
            }
        }

        // Include context usage and diagnostic details when available.
        if (state.ContextInspection is { } inspection)
        {
            await _output.WriteLineAsync(
                ($"Context: logical {inspection.LogicalTokens}, wire "
                    + $"{inspection.WireInputTokens}/{inspection.TokenBudget} tokens; "
                    + $"stable-prefix {inspection.StablePrefixTokens}; tools {inspection.ToolTransportMode}")
                    .AsMemory(),
                cancellationToken);
        }

        foreach (var diagnostic in state.Diagnostics)
        {
            await _output.WriteLineAsync(
                $"Diagnostic {diagnostic.Severity} {diagnostic.Code} "
                    .AsMemory(),
                cancellationToken);
            await _output.WriteLineAsync(
                $"[{diagnostic.Classification}; {diagnostic.Confidence}]: {diagnostic.Message}"
                    .AsMemory(),
                cancellationToken);
        }

        // Report recorded test validation and its selection rationale.
        if (state.TestValidation is { } tests)
        {
            await _output.WriteLineAsync(
                $"Tests: {tests.Passed} passed, {tests.Failed} failed, {tests.Skipped} skipped"
                    .AsMemory(),
                cancellationToken);
            foreach (var reason in tests.Selection.Rationale)
            {
                await _output.WriteLineAsync(
                    $"Selection: {reason}".AsMemory(),
                    cancellationToken);
            }
        }

        // Render mutation lifecycle details and the exact preview diff.
        if (state.Mutation is { } mutation)
        {
            await _output.WriteLineAsync(
                $"Mutation set {mutation.MutationSetId}: "
                    .AsMemory(),
                cancellationToken);
            foreach (var lifecycle in mutation.Preview.LifecycleChanges)
            {
                var destination = lifecycle.DestinationPath is null
                    ? string.Empty
                    : $" -> {lifecycle.DestinationPath}";
                var casing = lifecycle.IsCaseOnlyMove ? ", case-only" : string.Empty;
                var lifecycleText = $"Lifecycle {lifecycle.Type}: "
                    + $"{lifecycle.SourcePath}{destination} [{lifecycle.Risk}{casing}]";
                await _output.WriteLineAsync(
                    lifecycleText.AsMemory(),
                    cancellationToken);
            }

            await _output.WriteAsync(
                mutation.Preview.UnifiedDiff.AsMemory(),
                cancellationToken);
        }

        // Prefer the specific authorization exit code over generic run outcomes.
        var directAuthorizationRequired = state.ToolActivity.Any(tool =>
            tool.RunId == runId
            && !tool.Succeeded
            && tool.Error?.StartsWith("DirectAuthorizationRequired", StringComparison.Ordinal) == true);
        return directAuthorizationRequired
            ? DirectAuthorizationRequiredExitCode
            : approvalRequired ? 2 : succeeded ? 0 : 1;
    }

    private enum RepositoryOperation
    {
        Inspect,
        Request,
        Intelligence,
    }

    private async Task<bool> OpenRepositoryForHeadlessRunAsync(
        SessionId sessionId,
        string repositoryPath,
        RepositoryTrustLevel trustLevel,
        string? solutionPath,
        RepositoryOperation operation,
        CancellationToken cancellationToken)
    {
        // Open the repository and report its trust and detected SDK.
        var opened = await _dispatcher.DispatchAsync(
            new OpenRepositoryCommand(sessionId, repositoryPath, trustLevel),
            cancellationToken);
        await _output.WriteLineAsync(
            $"Repository: {opened.RepositoryPath}".AsMemory(),
            cancellationToken);
        await _output.WriteLineAsync(
            $"Trust: {opened.Trust.Level}".AsMemory(),
            cancellationToken);
        if (opened.Environment is not null)
        {
            await _output.WriteLineAsync(
                $"SDK: {opened.Environment.SdkVersion}".AsMemory(),
                cancellationToken);
        }

        // Require read trust before proceeding to solution selection and baseline capture.
        if (opened.Trust.Level < RepositoryTrustLevel.TrustedRead)
        {
            await _output.WriteLineAsync(
                "TrustedRead is required to select a solution and capture a baseline.".AsMemory(),
                cancellationToken);
            foreach (var candidate in opened.SolutionCandidates)
            {
                await _output.WriteLineAsync($"Candidate: {candidate}".AsMemory(), cancellationToken);
            }

            return false;
        }

        // Intelligence commands need neither a mutation baseline nor a semantic workspace.
        if (operation == RepositoryOperation.Intelligence)
        {
            return true;
        }

        // Resolve the requested or remembered solution and reject ambiguous discovery.
        var useRememberedSolution = solutionPath is null
            && !string.IsNullOrWhiteSpace(opened.Configuration.SolutionPath);
        var effectiveSolutionPath = useRememberedSolution ? opened.Configuration.SolutionPath : solutionPath;
        if (effectiveSolutionPath is null && opened.SolutionCandidates.Count > 1)
        {
            await _output.WriteLineAsync(
                "Multiple solution candidates were found; specify --solution with one of:".AsMemory(),
                cancellationToken);
            foreach (var candidate in opened.SolutionCandidates)
            {
                await _output.WriteLineAsync(
                    $"Candidate: {candidate}".AsMemory(),
                    cancellationToken);
            }

            return false;
        }

        // An explicit or remembered path must still load successfully, even if discovery found nothing.
        var selectedPath = effectiveSolutionPath ?? opened.SolutionCandidates.SingleOrDefault();
        if (useRememberedSolution)
        {
            await _output.WriteLineAsync(
                $"Loading remembered solution: {opened.Configuration.SolutionPath}".AsMemory(),
                cancellationToken);
        }

        // Load a selected project before capturing the baseline, just as in interactive startup.
        if (selectedPath is not null)
        {
            var selected = await _dispatcher.DispatchAsync(
                new SelectSolutionCommand(sessionId, opened.WorkspaceId, selectedPath),
                cancellationToken);
            await _output.WriteLineAsync($"Solution: {selected.SolutionPath}".AsMemory(), cancellationToken);
            await _output.WriteLineAsync(
                $"Target frameworks: {string.Join(", ", selected.TargetFrameworks)}".AsMemory(),
                cancellationToken);
        }
        else
        {
            await _output.WriteLineAsync("No .NET solution or project found; semantic tools are unavailable.".AsMemory(), cancellationToken);
        }

        // Text edits require a baseline even when there is no compilation to await.
        var baseline = await _dispatcher.DispatchAsync(
            new RecordBaselineCommand(sessionId, opened.WorkspaceId),
            cancellationToken);
        await _output.WriteLineAsync(
            $"Baseline files: {baseline.Files.Count}".AsMemory(),
            cancellationToken);
        return operation != RepositoryOperation.Request || selectedPath is null
            || await EnsureSemanticRequestReadinessAsync(sessionId, cancellationToken);
    }

    private async Task<bool> EnsureSemanticRequestReadinessAsync(
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        // Wait for semantic loading and report the confidence it reached.
        var semanticConfidence = await WaitForSemanticReadinessAsync(sessionId, cancellationToken);
        await _output.WriteLineAsync(
            $"Semantic confidence: {semanticConfidence}".AsMemory(),
            cancellationToken);

        // Reject submission when semantic tools cannot meet their minimum confidence.
        if (semanticConfidence < SemanticConfidenceLevel.PartialCompilation)
        {
            await _output.WriteLineAsync(
                "Semantic tools require PartialCompilation; repository request was not submitted.".AsMemory(),
                cancellationToken);
            return false;
        }

        return true;
    }

    private async Task<SemanticConfidenceLevel> WaitForSemanticReadinessAsync(
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        // Track readiness, progress cadence, and the bounded waiting period.
        var key = new ProjectionKey("session", sessionId.Value.ToString("D"));
        var started = _timeProvider.GetTimestamp();
        var nextProgress = TimeSpan.Zero;
        var confidence = SemanticConfidenceLevel.None;

        // Observe semantic progress until loading completes or the wait expires.
        while (true)
        {
            // Return when confidence is sufficient or loading has finished below the threshold.
            cancellationToken.ThrowIfCancellationRequested();
            var state = await _projections.GetAsync<SessionProjection>(key, cancellationToken);
            if (state is not null)
            {
                confidence = state.SemanticConfidence;
                if (confidence >= SemanticConfidenceLevel.PartialCompilation)
                {
                    return confidence;
                }

                if (state.IsSemanticLoadComplete)
                {
                    await _output.WriteLineAsync(
                        $"Semantic loading completed below the required confidence ({confidence}).".AsMemory(),
                        cancellationToken);
                    return confidence;
                }
            }

            // Stop waiting when the configured readiness deadline is reached.
            var elapsed = _timeProvider.GetElapsedTime(started);
            if (elapsed >= _semanticReadinessTimeout)
            {
                await _output.WriteLineAsync(
                    $"Semantic readiness timed out after {_semanticReadinessTimeout.TotalSeconds:g} seconds while loading was still pending (confidence: {confidence}). Retry with --set:headless:semanticReadinessTimeoutSeconds=120 or a larger value.".AsMemory(),
                    cancellationToken);
                return confidence;
            }

            // Periodically report progress without flooding the headless output.
            if (elapsed >= nextProgress)
            {
                await _output.WriteLineAsync(
                    $"Waiting for semantic readiness: {confidence}; {elapsed.TotalSeconds:F0}s elapsed, {_semanticReadinessTimeout.TotalSeconds:g}s limit.".AsMemory(),
                    cancellationToken);
                nextProgress = elapsed + TimeSpan.FromSeconds(5);
            }

            // Bound the next poll by the remaining wait and honor cancellation.
            var remaining = _semanticReadinessTimeout - elapsed;
            await Task.Delay(
                remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100),
                _timeProvider,
                cancellationToken);
        }
    }
}
