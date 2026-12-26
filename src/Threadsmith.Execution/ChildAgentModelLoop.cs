namespace Threadsmith.Execution;

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Tools;
using Threadsmith.Tools.PullRequests;

/// <summary>One child response plus independently collected usage, evidence, and model metadata.</summary>
internal sealed record ChildAgentModelResult(
    string Response,
    AgentResourceUsage Usage,
    IReadOnlyList<EvidenceId> DeliveredEvidenceIds,
    AgentModelSelection Model);

/// <summary>Runs bounded child model continuations and exact pipeline-fenced tool batches.</summary>
internal sealed class ChildAgentModelLoop
{
    private readonly DelegateAgentsOptions _options;
    private readonly IEvidenceStore _evidence;
    private readonly IModelProvider _models;
    private readonly IModelProvider? _trustedModels;
    private readonly ActiveTurnCompactionCandidateProfile? _compactionProfile;
    private readonly IModelProvider? _compactionModels;
    private readonly AgentModelSelector? _selection;
    private readonly IReadOnlyList<ToolRegistration> _parentRegistrations;
    private readonly IOutputSanitizer _sanitizer;
    private readonly IPromptLoader _prompts;
    private readonly SessionUsageProjection? _sessionUsage;
    private readonly IToolInvocationPipeline _tools;
    private readonly IConversationToolSnapshotStore _snapshots;
    private readonly AgentDisplayStream? _display;
    private readonly ExecutionLimits _executionLimits;
    private readonly IAgentCatalog? _agents;
    private readonly PreparedDelegationExecution? _prepared;

    /// <summary>Initializes a new instance of the <see cref="ChildAgentModelLoop"/> class.</summary>
    public ChildAgentModelLoop(
        IModelProvider models,
        IToolInvocationPipeline tools,
        IEvidenceStore evidence,
        IOutputSanitizer sanitizer,
        DelegateAgentsOptions options,
        IReadOnlyList<ToolRegistration> parentRegistrations,
        IPromptLoader prompts,
        SessionUsageProjection? sessionUsage = null,
        AgentModelSelector? selection = null,
        IModelProvider? trustedModels = null,
        ActiveTurnCompactionCandidateProfile? compactionProfile = null,
        AgentDisplayStream? display = null,
        IConversationToolSnapshotStore? snapshots = null,
        ExecutionLimits? executionLimits = null,
        IAgentCatalog? agents = null,
        PreparedDelegationExecution? prepared = null)
    {
        // Validate required services before retaining child execution dependencies.
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(parentRegistrations);
        ArgumentNullException.ThrowIfNull(prompts);

        // Retain the exact parent registrations and shared execution services.
        _models = models;
        _display = display;
        _tools = tools;
        _snapshots = snapshots ?? new ConversationToolSnapshotStore();
        _evidence = evidence;
        _sanitizer = sanitizer;
        _prompts = prompts;
        _parentRegistrations = parentRegistrations.ToArray();
        _sessionUsage = sessionUsage;
        _selection = selection;
        _trustedModels = trustedModels;
        _compactionProfile = compactionProfile;

        // A dedicated compaction profile requires the trusted provider.
        if (compactionProfile is not null)
        {
            ArgumentNullException.ThrowIfNull(trustedModels);
            _compactionModels = trustedModels;
        }

        // Resolve optional execution limits and delegation authority.
        _options = options;
        _executionLimits = executionLimits ?? new ExecutionLimits();
        _agents = agents;
        _prepared = prepared;
    }

    /// <summary>Runs advertised tools until the model returns its response, without imposing an answer format.</summary>
    public async Task<ChildAgentModelResult> RunAsync(
        DelegationPlan plan,
        AgentAssignment assignment,
        AgentContextSnapshot context,
        RepositoryInstructionBundle instructions,
        ToolInvocationContext childToolContext,
        AgentModelSelection model,
        CancellationToken cancellationToken)
    {
        // Capture child authority and evidence inherited from the parent.
        using var promptScope = _prompts.BeginModelScope(model.ProfileId);
        var capture = _prepared?.GetTools(plan, assignment);
        childToolContext = childToolContext with
        {
            AdmittedImageIds = context.Evidence.SelectMany(item => item.Images).Select(image => image.Id).ToHashSet(StringComparer.Ordinal),
            RequiredSkillToolIds = capture is null ? [] : capture.RequiredNativeToolIds,
        };
        _sessionUsage?.RegisterChild(plan.Provenance.SessionId, assignment.ChildRunId);
        var capturedRegistry = childToolContext.OperationScope?
            .GetOrCreate(PrEvidenceRegistry.ScopeKey, static () => new PrEvidenceRegistry());
        var capturedPullRequests = capturedRegistry?
            .Snapshot(plan.Provenance.SessionId, plan.Provenance.ParentRunId)
            ?? [];
        var capturedById = capturedPullRequests.ToDictionary(
            snapshot => new EvidenceId(snapshot.SnapshotId),
            snapshot => snapshot);
        var deliveredEvidenceIds = context.Evidence.Select(item => item.EvidenceId)
            .Concat(capturedById.Keys).ToHashSet();

        // Derive the child tool surface from captured registrations and current tool policy.
        capture?.Revalidate(assignment, childToolContext);
        var registrations = (capture is null ? ResolveRegistrations(assignment) : capture.Registrations)
            .Where(registration => ConversationToolAvailability.IsAdvertised(registration.Tool.Definition, childToolContext)).ToList();

        // Add evidence access only when child policy permits it.
        if (!childToolContext.DenyAllTools
            && childToolContext.AllowedToolIds.Contains(ChildAgentEvidenceTool.ToolId, StringComparer.OrdinalIgnoreCase)
            && !childToolContext.DeniedToolIds.Contains(ChildAgentEvidenceTool.ToolId, StringComparer.OrdinalIgnoreCase)
            && (childToolContext.SecurityPolicy?.AllowsTool(ChildAgentEvidenceTool.ToolId) ?? true))
        {
            registrations.Add(new ToolRegistration(
                new ChildAgentEvidenceTool(_evidence, plan.Provenance.SessionId, assignment.ChildRunId, deliveredEvidenceIds, _prompts, capturedById, capturedRegistry, plan.Provenance.ParentRunId),
                new ToolActivitySource(ToolActivitySourceKind.BuiltIn, "child-evidence")));
        }

        // Build the initial prompt from admitted tool and evidence snapshots.
        var registrationById = registrations.ToDictionary(
            registration => registration.Tool.Definition.Id,
            StringComparer.OrdinalIgnoreCase);
        var prompt = new ChildAgentPrompt(_prompts, assignment.Role, assignment.Package);
        var handoff = capturedPullRequests.Count == 0
            ? context
            : context with
            {
                InitialContext = context.InitialContext + Environment.NewLine + string.Join(
                    Environment.NewLine,
                    capturedPullRequests.Select(snapshot =>
                        $"Captured PR evidence: {snapshot.Metadata.Url}; snapshot {snapshot.SnapshotId:D}; {snapshot.Page.Files.Count} changed files. Read bounded captured metadata, inventory, and diff with read_agent_evidence(evidenceId: \"{snapshot.SnapshotId:D}\"). Follow the returned startLine/startColumn continuation position until complete. This reads the parent's captured snapshot without a provider request.")),
            };
        var messages = prompt.CreateMessages(handoff, instructions, childToolContext, registrations);
        var boundPromptProfileId = model.ProfileId;

        IReadOnlyList<ModelToolDefinition> BindPrompts(ModelProfileId profileId)
        {
            // Refresh initial prompt sections when the selected profile changes.
            if (boundPromptProfileId != profileId)
            {
                var initial = prompt.CreateMessages(handoff, instructions, childToolContext, registrations);

                // Replace the initial prompt sections already in history.
                foreach (var replacement in initial.Take(4))
                {
                    var index = messages.FindIndex(message => message.SectionId == replacement.SectionId);

                    // Update only sections present in history.
                    if (index >= 0)
                    {
                        messages[index] = replacement;
                    }
                }

                boundPromptProfileId = profileId;
            }

            return ModelToolCanonicalizer.Canonicalize(ChildAgentPrompt.CreateToolDefinitions(registrations, _tools, childToolContext, _prompts));
        }

        // Share history, evidence progress, and budget accounting across child rounds.
        var history = new ChildAgentHistory(messages, _options.Compaction, _prompts, _compactionProfile);
        history.RecordInitialEvidence(deliveredEvidenceIds.ToArray());
        var evidenceProgress = new ChildAgentEvidenceProgressTracker(context.Evidence);
        var toolCalls = new ToolCallHistory();
        var correctiveTurns = new CorrectiveTurnState(Math.Max(0, _executionLimits.MaxCorrectiveTurns));
        var ledger = new AgentBudgetLedger(assignment.Budget);
        childToolContext = childToolContext with
        {
            ChildBudget = ledger,
            ScriptCaller = new ScriptCaller(
                _snapshots,
                toolCalls,
                Reserve: () => ledger.Charge(new AgentResourceUsage { ToolCalls = 1 }),
                Charge: result => ChargeDelivery(ledger, result, result.ResultJson ?? result.Error ?? string.Empty, 0),
                ReadSources: result => ToolEvidenceAdmission.GetScriptReadSources(result, childToolContext.RepositoryPath)),
            ChildToolResult = (result, token) => StoreToolEvidenceAsync(
                plan, assignment, model.ProfileId, result, childToolContext.RepositoryPath, ledger, evidenceProgress, token),
        };

        // Retain replay state and resource usage for the full child run.
        var stopwatch = Stopwatch.StartNew();
        using var transientState = new ModelRequestTransientState();
        try
        {
            // Bound continuation rounds with the assignment budget.
            var maximumRounds = assignment.Budget.EnforceLimits
                ? Math.Max(1, assignment.Budget.ToolCalls + assignment.Budget.Corrections + 1)
                : int.MaxValue;

            // Apply the explicit model-turn limit when set.
            if (assignment.Budget.EnforceLimits && assignment.Budget.ModelTurns > 0)
            {
                maximumRounds = Math.Min(maximumRounds, assignment.Budget.ModelTurns);
            }

            // Revalidate authority before preparing each request.
            for (var round = 0; round < maximumRounds; round++)
            {
                await RevalidatePackageAsync(assignment, cancellationToken);
                childToolContext = childToolContext.OperationScope?.RefreshCommandPolicy(childToolContext) ?? childToolContext;
                capture?.Revalidate(assignment, childToolContext);

                // Bind prompts, images, and compaction services to the current model.
                using var roundPromptScope = _prompts.BeginModelScope(model.ProfileId);
                model = model with { ProviderInstructions = model.ProviderInstructions?.Resolve(_prompts) };
                var toolDefinitions = BindPrompts(model.ProfileId);
                cancellationToken.ThrowIfCancellationRequested();
                childToolContext = childToolContext with
                {
                    AdmittedImageIds = childToolContext.AdmittedImageIds.Concat(messages.SelectMany(message => message.Content)
                        .Where(part => part.Image is not null).Select(part => part.Image?.Id ?? string.Empty)).ToHashSet(StringComparer.Ordinal),
                };
                var summaryPolicy = _options.Compaction.Summary;
                var provider = model.UsesTrustedCatalog ? _trustedModels ?? _models : _models;
                var compactor = new ActiveTurnCompactor(
                    new ModelActiveTurnCompactionCandidateProvider(_compactionModels ?? provider, summaryPolicy, _prompts),
                    new ActiveTurnCompactionValidator(summaryPolicy, _sanitizer, _prompts),
                    summaryPolicy,
                    _prompts);

                // Assess the same provider-prepared request that will undergo final admission, even on round zero.
                var template = CreateRequest(plan.Provenance.SessionId.Value, assignment, model, toolDefinitions, round, transientState);
                var prepared = await history.PrepareAsync(
                    assignment,
                    model,
                    template,
                    provider,
                    compactor,
                    new ChildCompactionObserver(plan.Provenance.SessionId, _sessionUsage, ledger),
                    cancellationToken);

                // Enforce the frozen route and hard capacity before capturing tool visibility.
                var fitted = FitRequest(assignment, model, prepared);
                model = fitted.Model;

                // Record initial instruction delivery once.
                if (round == 0)
                {
                    await ChildAgentInstructionObservation.ObservePreparedAsync(plan, assignment, fitted.Request, cancellationToken);
                }

                // Freeze model budget and visible tool authority for dispatch.
                using var selectedPromptScope = _prompts.BeginModelScope(model.ProfileId);
                childToolContext = childToolContext with
                {
                    ModelContextWindowTokens = model.ContextWindowTokens,
                    ModelRequestOutputReserveTokens = model.OutputReserveTokens,
                    ModelEffectiveInputBudgetTokens = model.ContextWindowTokens - model.OutputReserveTokens,
                    ModelRemainingInputBudgetTokens = fitted.Request.WireEstimate is { } estimate
                        ? (int)Math.Clamp(model.ContextWindowTokens - estimate.TotalCapacityTokens, 0L, int.MaxValue)
                        : null,
                    ModelProfileId = model.ProfileId,
                    ModelUsesTrustedCatalog = model.UsesTrustedCatalog,
                    ModelReasoningLevel = model.ReasoningLevel.ToString(),
                    ModelVisibleToolSnapshotId = null,
                    RequestedBy = "model",
                };

                var snapshotId = _snapshots.Capture(
                    plan.Provenance.SessionId,
                    assignment.ChildRunId,
                    registrations,
                    childToolContext);
                childToolContext = childToolContext with { ModelVisibleToolSnapshotId = snapshotId };
                try
                {
                    // Charge the response before processing corrections or tool requests.
                    ledger.ReserveModelTurn();
                    var response = await StreamAsync(
                        plan.Provenance.SessionId,
                        assignment,
                        model,
                        fitted.Request,
                        transientState,
                        cancellationToken);
                    ledger.Charge(new AgentResourceUsage { ModelTokens = response.ModelTokens });
                    cancellationToken.ThrowIfCancellationRequested();
                    history.MarkDelivered();

                    // Correct malformed responses before tool execution.
                    if (response.InvocationFailure is { } failure)
                    {
                        var correctionStart = messages.Count;
                        AddCorrection(messages, ledger, failure, correctiveTurns, [], registrationById, assignment, round, response.HasResponseEnvelope, transientState);
                        history.RecordExchange(correctionStart, round, []);
                        continue;
                    }

                    // Keep the tool exchange and progress message in one history group.
                    if (response.ToolRequests.Count > 0)
                    {
                        var exchangeStart = messages.Count;
                        IReadOnlyList<EvidenceId> exchangeEvidence = [];

                        // Recheck package authority before executing the batch.
                        try
                        {
                            await RevalidatePackageAsync(assignment, cancellationToken);
                            capture?.Revalidate(assignment, childToolContext);
                            var continuation = await InvokeToolsAsync(
                                plan,
                                assignment,
                                model.ProfileId,
                                response.ToolRequests,
                                messages,
                                childToolContext,
                                registrationById,
                                ledger,
                                evidenceProgress,
                                toolCalls,
                                toolDefinitions,
                                round,
                                response.HasResponseEnvelope,
                                transientState,
                                cancellationToken);

                            // Retain the exchange and evidence progress as one group.
                            messages.AddRange(continuation.Messages);
                            var progressMessage = prompt.CreateEvidenceProgressMessage(continuation.Progress);
                            messages.Add(transientState.HasResponses
                                ? progressMessage with { Role = ModelMessageRole.User }
                                : progressMessage);
                            deliveredEvidenceIds.UnionWith(continuation.DeliveredEvidenceIds);
                            exchangeEvidence = continuation.DeliveredEvidenceIds;
                            correctiveTurns.Reset();
                        }
                        catch (Exception exception) when (exception is InvalidDataException
                            or ToolArgumentValidationException
                            or UnauthorizedAccessException
                            or MalformedInvocationException)
                        {
                            // Convert rejected batches into bounded corrections.
                            var diagnostic = exception is MalformedInvocationException malformed
                                ? malformed.Diagnostic
                                : CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                                    MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                                    null,
                                    null,
                                    _sanitizer.Sanitize(exception.Message),
                                    response.ToolRequests.Count);
                            AddCorrection(
                                messages,
                                ledger,
                                diagnostic,
                                correctiveTurns,
                                response.ToolRequests,
                                registrationById,
                                assignment,
                                round,
                                response.HasResponseEnvelope,
                                transientState);
                        }

                        history.RecordExchange(exchangeStart, round, exchangeEvidence);

                        continue;
                    }

                    // Return a sanitized answer with measured usage and delivered evidence.
                    var acceptedResponse = JsonOutputSanitizer.SanitizeJsonOrText(response.Text, _sanitizer);

                    stopwatch.Stop();
                    return new ChildAgentModelResult(
                        acceptedResponse,
                        ledger.Snapshot with { WallTime = stopwatch.Elapsed },
                        deliveredEvidenceIds.OrderBy(item => item.Value).ToArray(),
                        model);
                }
                finally
                {
                    // Release the tool snapshot after dispatch ends.
                    _snapshots.Release(snapshotId);
                }
            }

            throw new InvalidOperationException("The child model-turn limit is exhausted.");
        }
        catch (OperationCanceledException exception)
        {
            // Preserve measured usage when cancellation stops the run.
            ChildAgentFailureDetails.Attach(
                exception,
                "child cancellation observed",
                ledger.Snapshot with { WallTime = stopwatch.Elapsed },
                model.ProfileId,
                model.Provenance,
                deliveredEvidenceIds.ToArray());
            throw;
        }
        catch (Exception exception)
        {
            // Preserve measured usage and safe failure details.
            stopwatch.Stop();
            ChildAgentFailureDetails.Attach(
                exception,
                ChildAgentFailureDetails.FormatReason(exception, _sanitizer, _options.MaximumCorrectionReasonCharacters),
                ledger.Snapshot with { WallTime = stopwatch.Elapsed },
                model.ProfileId,
                model.Provenance,
                deliveredEvidenceIds.ToArray());
            throw;
        }
    }

    /// <summary>Freeze the round's request authority before history binds the original or rewritten messages.</summary>
    internal static ModelStreamRequest CreateRequest(
        Guid cacheAffinityId,
        AgentAssignment assignment,
        AgentModelSelection model,
        IReadOnlyList<ModelToolDefinition> tools,
        int round,
        ModelRequestTransientState? transientState)
    {
        // Bind the request to its assignment, selected model, and round authority.
        return new ModelStreamRequest
        {
            RunId = assignment.ChildRunId,
            CacheAffinityId = cacheAffinityId,
            ImageSessionId = new SessionId(cacheAffinityId),
            Input = assignment.Objective,
            Seed = HashCode.Combine(assignment.AssignmentId.Value, round),
            ToolContinuationRound = round,

            // Select the workload for the assigned role.
            WorkloadClass = assignment.Role switch
            {
                AgentRole.Explorer => WorkloadClass.General,
                AgentRole.Implementer => WorkloadClass.CodeEdit,
                _ => WorkloadClass.Review,
            },
            ContainsSensitiveData = assignment.Policy.Sensitivity == ConversationSensitivity.Sensitive,
            RequiredCapabilities = new ModelCapabilitySet
            {
                Streaming = true,
                ToolCalls = tools.Count > 0,
                StructuredOutput = false,
            },
            SelectionConstraints = new ModelSelectionConstraints
            {
                ContainsSensitiveData = assignment.Policy.Sensitivity == ConversationSensitivity.Sensitive,
            },
            ResolvedProfileId = model.ProfileId,
            MaximumOutputTokens = ResolveDesiredOutputTokens(model),
            ReasoningLevel = model.ReasoningLevel,
            Tools = tools,
            AllowMultipleToolCalls = true,
            ProviderInstructions = model.ProviderInstructions,
            IncludeReasoningText = true,
            TransientState = transientState,
        };
    }

    private (AgentModelSelection Model, ModelStreamRequest Request) FitRequest(
        AgentAssignment assignment,
        AgentModelSelection model,
        ModelStreamRequest request)
    {
        // Validate the prepared request against the assigned model without changing its route.
        var effectiveAssignment = assignment with
        {
            Policy = assignment.Policy with { ModelSelection = model.Provenance },
        };
        var selected = _selection?.SelectForRequest(effectiveAssignment, request, useProfileOutputReserve: true) ?? model;

        // Reject route changes during request fitting.
        if (selected.ProfileId != model.ProfileId)
        {
            throw new InvalidOperationException("Automatic child model failover is disabled.");
        }

        // Enforce hard capacity using the provider-prepared estimate.
        var preparedEstimate = request.WireEstimate
            ?? throw new InvalidOperationException("The prepared child request has no capacity estimate.");

        // Reject requests above the assigned context capacity.
        if (preparedEstimate.TotalCapacityTokens > model.ContextWindowTokens)
        {
            throw new InvalidOperationException("The complete child context exceeds the assigned model context window after compaction.");
        }

        return (selected, request);
    }

    private async Task RevalidatePackageAsync(AgentAssignment assignment, CancellationToken cancellationToken)
    {
        // Revalidate catalog authority for packaged assignments.
        if (assignment.Package is { } package)
        {
            var catalog = _agents ?? throw new UnauthorizedAccessException("Agent catalog authority is unavailable.");
            await catalog.RevalidateAsync(package, cancellationToken);
        }
    }

    private async Task<ModelRoundResponse> StreamAsync(
        SessionId sessionId,
        AgentAssignment assignment,
        AgentModelSelection model,
        ModelStreamRequest request,
        ModelRequestTransientState transientState,
        CancellationToken cancellationToken)
    {
        // Publish request status and prepare display and accounting state.
        _sessionUsage?.ObserveRequest(sessionId, assignment.ChildRunId, new AgentRequestStatus(
            model.ProfileId,
            model.ReasoningLevel,
            request.WireEstimate?.WireInputTokens,
            model.ContextWindowTokens,
            Stopwatch.GetTimestamp()));
        var displayText = new AgentDisplayTextWriter(_display, _sanitizer, sessionId, assignment.ChildRunId, false);
        var displayReasoning = new AgentDisplayTextWriter(_display, _sanitizer, sessionId, assignment.ChildRunId, true);
        var maximumOutputTokens = model.MaximumOutputTokens;
        var wireEstimate = request.WireEstimate
            ?? throw new InvalidOperationException("The child request has no capacity estimate.");
        var provider = model.UsesTrustedCatalog
            ? _trustedModels ?? throw new InvalidOperationException("The trusted child model provider is unavailable.")
            : _models;
        var text = new StringBuilder();
        var toolRequests = new List<ToolRequestModelOutput>();
        var toolArgumentBytes = 0;
        var reasoningCharacters = 0;
        var reasoningTokens = 0;
        var toolRequestTokens = 0;
        ModelUsage? usage = null;
        MalformedInvocationDiagnostic? invocationFailure = null;
        var receivedEnvelope = false;
        var usageRequestId = new ModelRequestUsageId(
            assignment.ChildRunId,
            "delegate-agent",
            request.ToolContinuationRound,
            Guid.NewGuid());

        // Accept replay envelopes and streamed output from the assigned provider.
        try
        {
            transientState.ValidateHistory(request);

            // Process provider output in delivery order.
            await foreach (var chunk in provider.StreamAsync(
                request,
                cancellationToken))
            {
                // Show retry status outside the answer.
                if (chunk.ProviderBusy)
                {
                    _display?.Publish(new AgentDisplayText(sessionId, assignment.ChildRunId, ModelStreamRetry.ProviderBusyMessage, false, IsDiagnostic: true));
                }

                // Retain provider usage and replay state independently of visible text.
                if (chunk.Usage is not null)
                {
                    usage = chunk.Usage;
                    _sessionUsage?.Observe(sessionId, usageRequestId, chunk.Usage);
                }

                // Retain signed response state for replay.
                if (chunk.ResponseEnvelope is { } envelope)
                {
                    transientState.Accept(request, envelope);
                    receivedEnvelope = true;
                }

                // Display text and reasoning while accounting for retained output.
                if (chunk.Text is { } delta)
                {
                    text.Append(delta);
                    displayText.Append(delta);
                }

                // Display reasoning separately from answer text.
                if (chunk.Reasoning is { } reasoning)
                {
                    displayReasoning.Append(reasoning);

                    // Exclude display-only reasoning from retained token counts.
                    if (!chunk.IsDisplayOnlyReasoning)
                    {
                        reasoningCharacters = checked(reasoningCharacters + reasoning.Length);
                        reasoningTokens = EstimateCharacterTokens(reasoningCharacters);
                    }
                }

                // Admit supported outputs within tool count, name, and payload bounds.
                switch (chunk.Output)
                {
                    case ToolRequestModelOutput toolRequest:

                        // Reject invalid tool names or excessive call counts.
                        if (ExceedsLimit(toolRequests.Count + 1, _options.MaximumToolRequestsPerRound)
                            || string.IsNullOrWhiteSpace(toolRequest.ToolName)
                            || ExceedsLimit(toolRequest.ToolName.Length, _options.MaximumToolNameCharacters))
                        {
                            throw new InvalidDataException(
                                "The child response exceeds its tool-request count or name bound.");
                        }

                        var argumentBytes = Encoding.UTF8.GetByteCount(toolRequest.ArgumentsJson);
                        toolArgumentBytes = checked(toolArgumentBytes + argumentBytes);

                        // Reject argument payloads above their byte limits.
                        if (ExceedsLimit(argumentBytes, _options.MaximumToolArgumentBytes)
                            || ExceedsLimit(toolArgumentBytes, _options.MaximumToolArgumentsAggregateBytes))
                        {
                            throw new InvalidDataException(
                                "The child response exceeds its tool-argument payload bound.");
                        }

                        toolRequests.Add(toolRequest);
                        toolRequestTokens = checked(
                            toolRequestTokens
                            + TokenEstimator.Estimate(toolRequest.ToolName)
                            + TokenEstimator.Estimate(toolRequest.ArgumentsJson));
                        break;

                    // Accept structured text when no delta carries it.
                    case TextModelOutput textOutput when chunk.Text is null:
                        text.Append(textOutput.Text);
                        displayText.Append(textOutput.Text);
                        break;

                    // Ignore empty output and text already delivered by a delta.
                    case null:
                    case TextModelOutput:
                        break;

                    // Reject unsupported output types.
                    default:
                        throw new InvalidDataException(
                            "The child returned an unsupported structured output type.");
                }

                // Enforce aggregate character capacity before accepting more output.
                if (ExceedsLimit(checked(text.Length + reasoningCharacters), _options.MaximumChildOutputCharacters))
                {
                    throw new InvalidDataException("The child response exceeds its output bound.");
                }

                // Estimates support accounting but cannot prove the provider exceeded its output capacity.
                if (usage is { IsEstimate: false } && (usage.MaximumAttemptOutputTokens ?? usage.OutputTokens) > maximumOutputTokens)
                {
                    throw new InvalidDataException("The child response exceeds its output token bound.");
                }
            }
        }
        catch (MalformedInvocationException exception) when (!receivedEnvelope)
        {
            // Unsigned malformed responses have no replay envelope to preserve. Discard the
            // entire pending batch and use the same accounted correction path as tool validation.
            invocationFailure = exception.Diagnostic;
            toolRequests.Clear();
        }
        finally
        {
            // Flush accepted text before usage reconciliation.
            displayReasoning.Flush(false);
            displayText.Flush(true);

            // Record missing provider usage explicitly.
            if (usage is null)
            {
                _sessionUsage?.ObserveMissing(sessionId, usageRequestId);
            }
        }

        // Reconcile host estimates with reported usage after streaming and display cleanup complete.
        var responseText = text.ToString();
        var hostOutputTokens = checked(
            TokenEstimator.Estimate(responseText)
            + reasoningTokens
            + toolRequestTokens);
        var hostModelTokens = checked((long)wireEstimate.WireInputTokens + hostOutputTokens);
        var providerModelTokens = usage is null
            ? 0
            : checked(usage.InputTokens + usage.OutputTokens);
        var modelTokens = Math.Max(hostModelTokens, providerModelTokens);

        // Reject invalid usage before returning the response.
        if (modelTokens < 0)
        {
            throw new InvalidDataException("The child provider returned invalid usage.");
        }

        return new ModelRoundResponse(responseText, toolRequests, modelTokens, invocationFailure, receivedEnvelope);
    }

    private static int ResolveDesiredOutputTokens(AgentModelSelection model)
    {
        return checked((int)Math.Min(
            model.MaximumOutputTokens,
            model.OutputReserveTokens));
    }

    private bool ExceedsLimit(int actual, int configured)
    {
        var limit = _options.EffectiveLimit(configured);
        return limit > 0 && actual > limit;
    }

    private static int EstimateCharacterTokens(int characters)
    {
        return characters == 0 ? 0 : checked((characters + 3) / 4);
    }

    private async Task<ToolContinuation> InvokeToolsAsync(
        DelegationPlan plan,
        AgentAssignment assignment,
        ModelProfileId modelProfileId,
        IReadOnlyList<ToolRequestModelOutput> requests,
        IReadOnlyList<ModelMessage> currentMessages,
        ToolInvocationContext childContext,
        IReadOnlyDictionary<string, ToolRegistration> registrations,
        AgentBudgetLedger ledger,
        ChildAgentEvidenceProgressTracker evidenceProgress,
        ToolCallHistory toolCalls,
        IReadOnlyList<ModelToolDefinition> toolDefinitions,
        int round,
        bool hasResponseEnvelope,
        ModelRequestTransientState transientState,
        CancellationToken cancellationToken)
    {
        // Resolve exact registrations and charge the batch before preflight.
        ToolRegistration[] resolvedRegistrations =
        [
            .. requests.Select(request => ResolveRegistration(request, registrations)),
        ];
        var processCalls = resolvedRegistrations.Count(registration =>
            registration.Tool.Definition.Category
                is ToolCategory.ProcessExecution or ToolCategory.CodeExecution);
        ledger.Charge(new AgentResourceUsage
        {
            ToolCalls = requests.Count,
            Processes = processCalls,
        });

        // Build pipeline requests with stable call identities and child authority.
        var repositoryPath = childContext.RepositoryPath;
        ToolBatchRequest[] batch =
        [
            .. requests.Select((request, ordinal) =>
            {
                var registration = resolvedRegistrations[ordinal];
                return new ToolBatchRequest(
                    ordinal,
                    CreateToolCallId(assignment, round, ordinal),
                    new ToolInvocationRequest
                    {
                        ExpectedRegistration = registration,
                        SessionId = plan.Provenance.SessionId,
                        RunId = assignment.ChildRunId,
                        Phase = RunPhase.EvidenceCollection,
                        ToolId = request.ToolName,
                        ArgumentsJson = request.ArgumentsJson,
                        Context = childContext,
                    });
            }),
        ];

        // Validate evidence reads separately from ordinary pipeline preflight.
        var reads = batch.Where(item => item.Invocation.ExpectedRegistration?.Implementation is ChildAgentEvidenceTool).ToArray();

        // Validate evidence-read arguments before ordinary preflight.
        foreach (var read in reads)
        {
            registrations[read.Invocation.ToolId].Tool.DeserializeInput(read.Invocation.ArgumentsJson);
        }

        var ordinary = batch.Except(reads).ToArray();
        var preflight = ordinary.Length > 0 ? _tools.PreflightBatch(ordinary) : null;

        // Reject the batch when ordinary preflight fails.
        if (preflight is not null && (!preflight.Succeeded || preflight.Preparation is null))
        {
            throw new MalformedInvocationException(CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                preflight.FailedOrdinal,
                preflight.FailedToolId,
                preflight.SafeReason ?? new CorrectiveMessageFactory(_prompts).GetToolBatchPreflightFailedReason(),
                requests.Count));
        }

        // Validate semantic-search ordering and duplicate calls for the entire batch before execution.
        var pendingCalls = new ToolCallHistory(toolCalls);
        var semanticToolAttempted = toolDefinitions.Any(tool =>
            SemanticFirstSearchPolicy.IsSemanticInspectionTool(tool.Name) && toolCalls.ContainsTool(tool.Name));

        // Check every request before any batch operation runs.
        for (var ordinal = 0; ordinal < requests.Count; ordinal++)
        {
            var request = requests[ordinal];

            // Require semantic inspection before restricted text search.
            if (SemanticFirstSearchPolicy.TryCreateCorrection(
                request,
                childContext,
                semanticToolAttempted,
                toolDefinitions,
                new CorrectiveMessageFactory(_prompts),
                out var reason))
            {
                throw new MalformedInvocationException(CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                    MalformedInvocationFailureKind.PhaseInvalidTool,
                    ordinal,
                    request.ToolName,
                    reason,
                    requests.Count));
            }

            // Reject repeated calls before batch execution.
            if (!pendingCalls.TryAdd(ToolRuntimePolicy.ApplyCeiling(resolvedRegistrations[ordinal].Tool, childContext.SecurityPolicy).Definition, request.ArgumentsJson, out var rejection))
            {
                throw new MalformedInvocationException(CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                    MalformedInvocationFailureKind.PhaseInvalidTool,
                    ordinal,
                    request.ToolName,
                    new CorrectiveMessageFactory(_prompts).CreateDuplicateToolInvocationReason(request.ToolName, rejection),
                    requests.Count));
            }

            semanticToolAttempted |= SemanticFirstSearchPolicy.IsSemanticInspectionTool(request.ToolName);
        }

        // Record accepted calls only after the entire batch passes policy checks.
        for (var ordinal = 0; ordinal < requests.Count; ordinal++)
        {
            toolCalls.TryAdd(ToolRuntimePolicy.ApplyCeiling(resolvedRegistrations[ordinal].Tool, childContext.SecurityPolicy).Definition, requests[ordinal].ArgumentsJson);
        }

        // Execute through the shared pipeline and collect all results.
        var results = new List<ToolBatchResult>();

        // Execute ordinary calls from the accepted preparation.
        if (preflight?.Preparation is { } preparation)
        {
            results.AddRange(await _tools.InvokePreparedBatchAsync(preparation, cancellationToken));
        }

        // Execute evidence reads through the invocation pipeline.
        foreach (var read in reads)
        {
            var result = await _tools.InvokeAsync(read.Invocation, cancellationToken);
            results.Add(new ToolBatchResult(read.Ordinal, read.CorrelationId, result));
        }

        // Restore request order while admitting evidence and images into the continuation history.
        var coverageBefore = evidenceProgress.Capture();
        var messages = new List<ModelMessage>(results.Count * 2);
        var deliveredEvidenceIds = new List<EvidenceId>(results.Count);
        var reservedImages = currentMessages.SelectMany(message => message.Content)
            .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)
            .Select(part => part.Image).OfType<ImageArtifact>().ToList();

        // Build ordered exchanges from admitted results.
        foreach (var batchResult in results.OrderBy(result => result.Ordinal))
        {
            var result = batchResult with { Result = ToolEvidenceAdmission.AdmitImages(batchResult.Result, reservedImages) };
            var request = requests[result.Ordinal];
            toolCalls.ObserveResult(resolvedRegistrations[result.Ordinal].Tool.Definition, request.ArgumentsJson, batchResult.Result);

            // Bind results to signed provider calls when available.
            if (hasResponseEnvelope)
            {
                transientState.BindToolCall(round, result.Ordinal, result.CorrelationId);
            }

            messages.Add(ChildAgentPrompt.CreateToolCallMessage(result.CorrelationId, request, round));
            var evidence = result.Result.Succeeded && result.Result.ToolId == ChildAgentEvidenceTool.ToolId
                ? new StoredToolEvidence(
                    new EvidenceId(((ChildAgentEvidenceInput)registrations[ChildAgentEvidenceTool.ToolId].Tool.DeserializeInput(request.ArgumentsJson)).EvidenceId),
                    result.Result.ModelResultContent ?? result.Result.ResultJson ?? string.Empty)
                : await StoreToolEvidenceAsync(
                plan,
                assignment,
                modelProfileId,
                result.Result,
                childContext.RepositoryPath,
                ledger,
                evidenceProgress,
                cancellationToken);
            deliveredEvidenceIds.Add(evidence.EvidenceId);
            messages.Add(ChildAgentPrompt.CreateToolResultMessage(
                result.CorrelationId,
                result.Result.ToolId,
                evidence.Content,
                round,
                !result.Result.Succeeded,
                result.Result.Images));
        }

        // Seal the signed exchange for replay.
        if (hasResponseEnvelope)
        {
            transientState.SealRound(round, messages.ToArray());
        }

        // Return the complete exchange and its measured evidence progress.
        return new ToolContinuation(
            messages,
            deliveredEvidenceIds,
            evidenceProgress.Measure(coverageBefore));
    }

    private static void ChargeDelivery(AgentBudgetLedger ledger, ToolInvocationResult result, string content, int evidenceItems)
    {
        var files = result.Sources.Where(source => source.NestedReadAt is null && string.Equals(source.Kind, "file", StringComparison.OrdinalIgnoreCase))
            .Select(source => source.Identifier)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Count();
        ledger.Charge(new AgentResourceUsage { EvidenceItems = evidenceItems, Files = files, Bytes = Encoding.UTF8.GetByteCount(content) });
    }

    private async Task<StoredToolEvidence> StoreToolEvidenceAsync(
        DelegationPlan plan,
        AgentAssignment assignment,
        ModelProfileId modelProfileId,
        ToolInvocationResult result,
        string repositoryPath,
        AgentBudgetLedger ledger,
        ChildAgentEvidenceProgressTracker evidenceProgress,
        CancellationToken cancellationToken)
    {
        // Sanitize output before evidence progress, accounting, and storage.
        var content = JsonOutputSanitizer.SanitizeJsonOrText(
            result.ModelResultContent
                ?? result.ResultJson
                ?? result.Error
                ?? _prompts.Get(PromptFileNames.ToolChildAgentToolInvocationCompleted),
            _sanitizer);
        lock (evidenceProgress)
        {
            evidenceProgress.Observe(result, content);
        }

        // Retain delivered evidence with host-owned provenance.
        ChargeDelivery(ledger, result, content, 1);
        var evidenceId = EvidenceId.New();
        var source = result.Sources.Count > 0 ? result.Sources[0] : default;
        await _evidence.AddAsync(
            new Evidence
            {
                EvidenceId = evidenceId,
                SessionId = plan.Provenance.SessionId,
                RunId = assignment.ChildRunId,
                Kind = result.Succeeded ? EvidenceKind.ToolResult : EvidenceKind.Failure,
                Content = content,
                Images = result.Images.ToArray(),
                Provenance = new EvidenceProvenance
                {
                    RepositoryPath = repositoryPath,
                    Source = $"tool:{result.ToolId}",
                    SourcePath = source?.Identifier,
                    RepositoryRevision = source is { Kind: "git-object", Identifier.Length: 40 or 64 }
                        && source.Identifier.All(Uri.IsHexDigit) ? source.Identifier : null,
                    ToolInvocationId = result.ToolInvocationId,
                    ChildRunId = assignment.ChildRunId,
                    AgentAssignmentId = assignment.AssignmentId,
                    ModelProfileId = modelProfileId,
                    BaselineIdentity = plan.Provenance.BaselineIdentity,
                },
                FileDependencies = ToolEvidenceAdmission.GetFileDependencies(result, repositoryPath),
                CollectedAt = DateTimeOffset.UtcNow,
                Relevance = result.Succeeded ? 0.8 : 1,
                EstimatedTokens = checked(Math.Max(1, TokenEstimator.Estimate(content)) + result.Images.Sum(ModelImages.EstimateTokens)),
                Sensitivity = assignment.Policy.Sensitivity == ConversationSensitivity.Sensitive
                    ? EvidenceSensitivity.Sensitive
                    : EvidenceSensitivity.None,
                InvalidationKeys = ToolEvidenceAdmission.GetInvalidationKeys(result),
                SemanticObservedAt = ToolEvidenceAdmission.GetSemanticObservation(result),
            },
            cancellationToken);

        // Give the model the retained identity beside the evidence content.
        var modelContent = JsonSerializer.Serialize(new
        {
            evidenceId = evidenceId.Value.ToString("D"),
            succeeded = result.Succeeded,
            content = CreateModelVisibleToolContent(content),
            truncated = result.IsTruncated,
        });
        return new StoredToolEvidence(evidenceId, modelContent);
    }

    private static object CreateModelVisibleToolContent(string content)
    {
        // Preserve structured JSON when possible; otherwise retain plain text.
        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return content;
        }
    }

    private IReadOnlyList<ToolRegistration> ResolveRegistrations(AgentAssignment assignment)
    {
        // Resolve child tools only from the exact parent registration snapshot.
        var available = _parentRegistrations.ToDictionary(
            registration => registration.Tool.Definition.Id,
            StringComparer.OrdinalIgnoreCase);

        // Exclude registrations that are not available to child agents.
        return assignment.Policy.AllowedToolIds.Select(toolId =>
        {
            // Reject tools absent from the captured parent snapshot.
            if (!available.TryGetValue(toolId, out var registration))
            {
                throw new UnauthorizedAccessException(
                    "The child tool policy is not backed by the exact parent registration snapshot.");
            }

            return registration;
        }).Where(registration => registration.Tool.Definition.SubagentAvailable).ToArray();
    }

    private static ToolRegistration ResolveRegistration(
        ToolRequestModelOutput request,
        IReadOnlyDictionary<string, ToolRegistration> registrations)
    {
        return registrations.TryGetValue(request.ToolName, out var registration)
            ? registration
            : throw new UnauthorizedAccessException("The child requested an unavailable tool.");
    }

    private void AddCorrection(
        ICollection<ModelMessage> messages,
        AgentBudgetLedger ledger,
        MalformedInvocationDiagnostic diagnostic,
        CorrectiveTurnState correctiveTurns,
        IReadOnlyList<ToolRequestModelOutput> requests,
        IReadOnlyDictionary<string, ToolRegistration> registrations,
        AgentAssignment assignment,
        int round,
        bool hasResponseEnvelope,
        ModelRequestTransientState transientState)
    {
        // Bound the safe diagnostic before charging and creating a correction.
        diagnostic = diagnostic with
        {
            SafeMessage = BoundedText.Truncate(
                _sanitizer.Sanitize(diagnostic.SafeMessage),
                _options.EffectiveLimit(_options.MaximumCorrectionReasonCharacters) is > 0 and var limit ? limit : int.MaxValue,
                out _),
        };

        // Charge one correction and create matching rejected results for the batch.
        var attemptNumber = correctiveTurns.BeginAttemptOrThrow(diagnostic);
        ledger.Charge(new AgentResourceUsage { Corrections = 1 });
        var corrections = new CorrectiveMessageFactory(_prompts);
        var summary = corrections.CreateToolBatchFailureSummary(diagnostic.ToolOrdinal, diagnostic.ToolName, diagnostic.SafeMessage);
        var resultsAdded = false;

        // Create rejected results for calls that can be represented safely.
        for (var ordinal = 0; ordinal < requests.Count; ordinal++)
        {
            var request = requests[ordinal];

            // Omit unknown tools when no signed response requires results.
            if (!hasResponseEnvelope
                && !registrations.ContainsKey(request.ToolName))
            {
                continue;
            }

            var correlationId = CreateToolCallId(assignment, round, ordinal);

            // Preserve signed identity in the corrective exchange.
            if (hasResponseEnvelope)
            {
                transientState.BindToolCall(round, ordinal, correlationId);
            }

            messages.Add(ChildAgentPrompt.CreateToolCallMessage(correlationId, request, round));
            messages.Add(corrections.CreateRejectedToolResultMessage(
                correlationId,
                request.ToolName,
                attemptNumber,
                correctiveTurns.MaximumTurns,
                summary,
                diagnostic.ToolOrdinal is null || diagnostic.ToolOrdinal == ordinal) with
            { ModelRound = round });
            resultsAdded = true;
        }

        // Seal signed rejected results for replay.
        if (hasResponseEnvelope)
        {
            transientState.SealRound(round, messages.ToArray());
        }

        // Use a standalone correction when no tool result can carry the reason.
        if (!resultsAdded)
        {
            var correctionMessage = corrections.CreateDeveloperMessage(diagnostic, attemptNumber, correctiveTurns.MaximumTurns);
            messages.Add(transientState.HasResponses
                ? correctionMessage with { Role = ModelMessageRole.User }
                : correctionMessage);
        }
    }

    private static string CreateToolCallId(
        AgentAssignment assignment,
        int round,
        int ordinal)
    {
        return $"agent-{assignment.AssignmentId.Value:N}-{round}-{ordinal}";
    }

    private sealed record ModelRoundResponse(
        string Text,
        IReadOnlyList<ToolRequestModelOutput> ToolRequests,
        long ModelTokens,
        MalformedInvocationDiagnostic? InvocationFailure,
        bool HasResponseEnvelope);

    private sealed record StoredToolEvidence(EvidenceId EvidenceId, string Content);

    private sealed record ToolContinuation(
        IReadOnlyList<ModelMessage> Messages,
        IReadOnlyList<EvidenceId> DeliveredEvidenceIds,
        ChildAgentEvidenceProgress Progress);

    private sealed class ChildCompactionObserver : IActiveTurnCompactionAttemptObserver
    {
        private readonly SessionId _sessionId;
        private readonly SessionUsageProjection? _usage;
        private readonly AgentBudgetLedger _ledger;

        public ChildCompactionObserver(SessionId sessionId, SessionUsageProjection? usage, AgentBudgetLedger ledger)
        {
            _sessionId = sessionId;
            _usage = usage;
            _ledger = ledger;
        }

        public Task BeforeProviderCallAsync(
            ActiveTurnCompactionRequest request,
            int attempt,
            Guid invocationId,
            CancellationToken cancellationToken = default)
        {
            // Publish compaction request status before the provider call.
            cancellationToken.ThrowIfCancellationRequested();
            _usage?.ObserveRequest(_sessionId, request.RunId, new AgentRequestStatus(
                request.CandidateProfile?.ProfileId ?? request.ProfileId,
                request.CandidateProfile?.ReasoningLevel ?? request.ReasoningLevel,
                null,
                request.CandidateProfile?.ContextWindowTokens ?? request.ProfileContextWindowTokens,
                Stopwatch.GetTimestamp()));
            return Task.CompletedTask;
        }

        public Task AfterProviderCallAsync(
            ActiveTurnCompactionRequest request,
            int attempt,
            Guid invocationId,
            ActiveTurnCompactionAttemptOutcome outcome,
            ModelUsage? usage,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
        {
            // Account for the compaction call, including missing provider usage.
            var id = new ModelRequestUsageId(request.RunId, "child-compaction", request.ToolContinuationRound, invocationId);

            // Record absent usage without inventing token counts.
            if (usage is null)
            {
                _usage?.ObserveMissing(_sessionId, id);
            }

            // Charge reported compaction usage to the child budget.
            else
            {
                _usage?.Observe(_sessionId, id, usage);
                _ledger.Charge(new AgentResourceUsage { ModelTokens = usage.InputTokens + usage.OutputTokens });
            }

            return Task.CompletedTask;
        }
    }
}

/// <summary>Preserves measured child failure details without changing the original exception contract.</summary>
internal sealed record ChildAgentFailureDetails(
    string SafeReason,
    AgentResourceUsage Usage,
    ModelProfileId ModelProfileId,
    AgentModelProvenance? ModelSelection,
    IReadOnlyList<EvidenceId> DeliveredEvidenceIds)
{
    private const string ExceptionDataKey = "Threadsmith.Execution.ChildAgentFailureDetails";

    /// <summary>Preserves actionable exception messages within the child-result disclosure boundary.</summary>
    public static string FormatReason(Exception exception, IOutputSanitizer sanitizer, int maximumCharacters = 512)
    {
        var message = exception is MalformedInvocationException malformed
            ? malformed.Diagnostic.SafeMessage
            : exception.Message;
        return BoundedText.Truncate(
            sanitizer.Sanitize($"{exception.GetType().Name}: {message}"),
            maximumCharacters,
            out _);
    }

    /// <summary>Attaches child failure details to the original exception.</summary>
    public static void Attach(
        Exception exception,
        string safeReason,
        AgentResourceUsage usage,
        ModelProfileId modelProfileId,
        AgentModelProvenance? modelSelection = null,
        IReadOnlyList<EvidenceId>? deliveredEvidenceIds = null)
    {
        exception.Data[ExceptionDataKey] = new ChildAgentFailureDetails(
            safeReason,
            usage,
            modelProfileId,
            modelSelection,
            deliveredEvidenceIds ?? []);
    }

    /// <summary>Attempts to read attached child failure details.</summary>
    public static bool TryGet(
        Exception exception,
        [NotNullWhen(true)] out ChildAgentFailureDetails? details)
    {
        details = exception.Data[ExceptionDataKey] as ChildAgentFailureDetails;
        return details is not null;
    }
}
