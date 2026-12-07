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
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(parentRegistrations);
        ArgumentNullException.ThrowIfNull(prompts);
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
        if (compactionProfile is not null)
        {
            ArgumentNullException.ThrowIfNull(trustedModels);
            _compactionModels = trustedModels;
        }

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

        // Derive the child tool surface from captured registrations and current feature availability.
        capture?.Revalidate(assignment, childToolContext);
        var registrations = (capture is null ? ResolveRegistrations(assignment) : capture.Registrations)
            .Where(registration => ConversationToolAvailability.IsAdvertised(registration.Tool.Definition, childToolContext))
            .Where(registration => registration.Implementation is not IRepositoryFeatureTool feature
                || feature.CaptureAvailability(childToolContext.RepositoryPath).Ready).ToList();
        if (!childToolContext.DenyAllTools
            && childToolContext.AllowedToolIds.Contains(ChildAgentEvidenceTool.ToolId, StringComparer.OrdinalIgnoreCase)
            && !childToolContext.DeniedToolIds.Contains(ChildAgentEvidenceTool.ToolId, StringComparer.OrdinalIgnoreCase)
            && (childToolContext.SecurityPolicy?.AllowsTool(ChildAgentEvidenceTool.ToolId) ?? true))
        {
            registrations.Add(new ToolRegistration(
                new ChildAgentEvidenceTool(_evidence, plan.Provenance.SessionId, assignment.ChildRunId, deliveredEvidenceIds, _prompts, capturedById, capturedRegistry, plan.Provenance.ParentRunId),
                new ToolActivitySource(ToolActivitySourceKind.BuiltIn, "child-evidence")));
        }

        var toolDefinitions = ModelToolCanonicalizer.Canonicalize(
            ChildAgentPrompt.CreateToolDefinitions(registrations, _tools, childToolContext, _prompts));
        var toolWireEstimate = ModelWireEstimator.EstimateTools(
            toolDefinitions,
            ToolTransportMode.Native);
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
            if (boundPromptProfileId != profileId)
            {
                var initial = prompt.CreateMessages(handoff, instructions, childToolContext, registrations);
                foreach (var replacement in initial.Take(4))
                {
                    var index = messages.FindIndex(message => message.SectionId == replacement.SectionId);
                    if (index >= 0)
                    {
                        messages[index] = replacement;
                    }
                }

                boundPromptProfileId = profileId;
            }

            return toolDefinitions = ModelToolCanonicalizer.Canonicalize(ChildAgentPrompt.CreateToolDefinitions(registrations, _tools, childToolContext, _prompts));
        }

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
        var stopwatch = Stopwatch.StartNew();
        using var transientState = new ModelRequestTransientState();
        try
        {
            var maximumRounds = assignment.Budget.EnforceLimits
                ? Math.Max(1, assignment.Budget.ToolCalls + assignment.Budget.Corrections + 1)
                : int.MaxValue;
            if (assignment.Budget.EnforceLimits && assignment.Budget.ModelTurns > 0)
            {
                maximumRounds = Math.Min(maximumRounds, assignment.Budget.ModelTurns);
            }

            ModelStreamRequest? previousRequest = null;
            for (var round = 0; round < maximumRounds; round++)
            {
                await RevalidatePackageAsync(assignment, cancellationToken);
                childToolContext = childToolContext.OperationScope?.RefreshCommandPolicy(childToolContext) ?? childToolContext;
                capture?.Revalidate(assignment, childToolContext);

                using var roundPromptScope = _prompts.BeginModelScope(model.ProfileId);
                toolDefinitions = BindPrompts(model.ProfileId);
                toolWireEstimate = ModelWireEstimator.EstimateTools(toolDefinitions, ToolTransportMode.Native);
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
                var replayRequest = previousRequest is null ? null : previousRequest with
                {
                    Messages = messages.ToArray(),
                    ToolContinuationRound = round,
                    HistoryRewriteGeneration = history.RewriteGeneration,
                };
                await history.CompactAsync(
                    assignment,
                    model,
                    toolWireEstimate,
                    round,
                    compactor,
                    new ChildCompactionObserver(plan.Provenance.SessionId, _sessionUsage, ledger),
                    replayRequest,
                    cancellationToken);

                // Fit the compacted history and rebind model-specific prompts before capturing tool visibility.
                var fitted = FitRequest(plan.Provenance.SessionId.Value, assignment, model, messages, BindPrompts, round, history.RewriteGeneration, transientState);
                model = fitted.Model;
                previousRequest = fitted.Request;
                if (round == 0)
                {
                    await ChildAgentInstructionObservation.ObservePreparedAsync(plan, assignment, fitted.Request, cancellationToken);
                }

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
                    if (response.InvocationFailure is { } failure)
                    {
                        var correctionStart = messages.Count;
                        AddCorrection(messages, ledger, failure, correctiveTurns, [], registrationById, assignment, round, response.HasResponseEnvelope, transientState);
                        history.RecordExchange(correctionStart, round, []);
                        continue;
                    }

                    if (response.ToolRequests.Count > 0)
                    {
                        var exchangeStart = messages.Count;
                        IReadOnlyList<EvidenceId> exchangeEvidence = [];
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
                    _snapshots.Release(snapshotId);
                }
            }

            throw new InvalidOperationException("The child model-turn limit is exhausted.");
        }
        catch (OperationCanceledException exception)
        {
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

    private (AgentModelSelection Model, ModelStreamRequest Request) FitRequest(
        Guid cacheAffinityId,
        AgentAssignment assignment,
        AgentModelSelection model,
        IReadOnlyList<ModelMessage> messages,
        Func<ModelProfileId, IReadOnlyList<ModelToolDefinition>> bindPrompts,
        int round,
        long historyRewriteGeneration,
        ModelRequestTransientState transientState)
    {
        using var promptScope = _prompts.BeginModelScope(model.ProfileId);
        model = model with { ProviderInstructions = model.ProviderInstructions?.Resolve(_prompts) };
        var tools = bindPrompts(model.ProfileId);
        var toolEstimate = ModelWireEstimator.EstimateTools(tools, ToolTransportMode.Native);
        var provider = model.UsesTrustedCatalog ? _trustedModels ?? _models : _models;
        var outputTokens = ResolveDesiredOutputTokens(model);
        var estimate = ModelWireEstimator.Estimate(
            messages,
            toolEstimate,
            stablePrefixMessageCount: 0,
            outputReserveTokens: outputTokens,
            model.ProviderInstructions);
        var request = ModelRequestPreparation.Prepare(provider, new ModelStreamRequest
        {
            RunId = assignment.ChildRunId,
            CacheAffinityId = cacheAffinityId,
            ImageSessionId = new SessionId(cacheAffinityId),
            Input = assignment.Objective,
            Seed = HashCode.Combine(assignment.AssignmentId.Value, round),
            ToolContinuationRound = round,
            HistoryRewriteGeneration = historyRewriteGeneration,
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
            MaximumOutputTokens = outputTokens,
            ReasoningLevel = model.ReasoningLevel,
            Tools = tools,
            AllowMultipleToolCalls = true,
            Messages = messages.ToArray(),
            WireEstimate = estimate,
            ProviderInstructions = model.ProviderInstructions,
            IncludeReasoningText = true,
            TransientState = transientState,
        });

        // Validate the prepared request against the assigned model without changing its route.
        var effectiveAssignment = assignment with
        {
            Policy = assignment.Policy with { ModelSelection = model.Provenance },
        };
        var selected = _selection?.SelectForRequest(effectiveAssignment, request, useProfileOutputReserve: true) ?? model;
        if (selected.ProfileId != model.ProfileId)
        {
            throw new InvalidOperationException("Automatic child model failover is disabled.");
        }

        var preparedEstimate = request.WireEstimate
            ?? throw new InvalidOperationException("The prepared child request has no capacity estimate.");
        if (preparedEstimate.TotalCapacityTokens > model.ContextWindowTokens)
        {
            throw new InvalidOperationException("The complete child context exceeds the assigned model context window after compaction.");
        }

        return (selected, request);
    }

    private async Task RevalidatePackageAsync(AgentAssignment assignment, CancellationToken cancellationToken)
    {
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
        try
        {
            transientState.ValidateHistory(request);
            await foreach (var chunk in provider.StreamAsync(
                request,
                cancellationToken))
            {
                if (chunk.ProviderBusy)
                {
                    _display?.Publish(new AgentDisplayText(sessionId, assignment.ChildRunId, ModelStreamRetry.ProviderBusyMessage, false, IsDiagnostic: true));
                }

                if (chunk.Usage is not null)
                {
                    usage = chunk.Usage;
                    _sessionUsage?.Observe(sessionId, usageRequestId, chunk.Usage);
                }

                if (chunk.ResponseEnvelope is { } envelope)
                {
                    transientState.Accept(request, envelope);
                    receivedEnvelope = true;
                }

                if (chunk.Text is { } delta)
                {
                    text.Append(delta);
                    displayText.Append(delta);
                }

                if (chunk.Reasoning is { } reasoning)
                {
                    displayReasoning.Append(reasoning);
                    if (!chunk.IsDisplayOnlyReasoning)
                    {
                        reasoningCharacters = checked(reasoningCharacters + reasoning.Length);
                        reasoningTokens = EstimateCharacterTokens(reasoningCharacters);
                    }
                }

                switch (chunk.Output)
                {
                    case ToolRequestModelOutput toolRequest:
                        if (ExceedsLimit(toolRequests.Count + 1, _options.MaximumToolRequestsPerRound)
                            || string.IsNullOrWhiteSpace(toolRequest.ToolName)
                            || ExceedsLimit(toolRequest.ToolName.Length, _options.MaximumToolNameCharacters))
                        {
                            throw new InvalidDataException(
                                "The child response exceeds its tool-request count or name bound.");
                        }

                        var argumentBytes = Encoding.UTF8.GetByteCount(toolRequest.ArgumentsJson);
                        toolArgumentBytes = checked(toolArgumentBytes + argumentBytes);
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
                    case TextModelOutput textOutput when chunk.Text is null:
                        text.Append(textOutput.Text);
                        displayText.Append(textOutput.Text);
                        break;
                    case null:
                    case TextModelOutput:
                        break;
                    default:
                        throw new InvalidDataException(
                            "The child returned an unsupported structured output type.");
                }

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
            displayReasoning.Flush(false);
            displayText.Flush(true);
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
        var reads = batch.Where(item => item.Invocation.ExpectedRegistration?.Implementation is ChildAgentEvidenceTool).ToArray();
        foreach (var read in reads)
        {
            registrations[read.Invocation.ToolId].Tool.DeserializeInput(read.Invocation.ArgumentsJson);
        }

        var ordinary = batch.Except(reads).ToArray();
        var preflight = ordinary.Length > 0 ? _tools.PreflightBatch(ordinary) : null;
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
        for (var ordinal = 0; ordinal < requests.Count; ordinal++)
        {
            var request = requests[ordinal];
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

        for (var ordinal = 0; ordinal < requests.Count; ordinal++)
        {
            toolCalls.TryAdd(ToolRuntimePolicy.ApplyCeiling(resolvedRegistrations[ordinal].Tool, childContext.SecurityPolicy).Definition, requests[ordinal].ArgumentsJson);
        }

        var results = new List<ToolBatchResult>();
        if (preflight?.Preparation is { } preparation)
        {
            results.AddRange(await _tools.InvokePreparedBatchAsync(preparation, cancellationToken));
        }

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
        foreach (var batchResult in results.OrderBy(result => result.Ordinal))
        {
            var result = batchResult with { Result = ToolEvidenceAdmission.AdmitImages(batchResult.Result, reservedImages) };
            var request = requests[result.Ordinal];
            toolCalls.ObserveResult(resolvedRegistrations[result.Ordinal].Tool.Definition, request.ArgumentsJson, batchResult.Result);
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

        if (hasResponseEnvelope)
        {
            transientState.SealRound(round, messages.ToArray());
        }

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
        var available = _parentRegistrations.ToDictionary(
            registration => registration.Tool.Definition.Id,
            StringComparer.OrdinalIgnoreCase);
        return assignment.Policy.AllowedToolIds.Select(toolId =>
        {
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
        diagnostic = diagnostic with
        {
            SafeMessage = BoundedText.Truncate(
                _sanitizer.Sanitize(diagnostic.SafeMessage),
                _options.EffectiveLimit(_options.MaximumCorrectionReasonCharacters) is > 0 and var limit ? limit : int.MaxValue,
                out _),
        };
        var attemptNumber = correctiveTurns.BeginAttemptOrThrow(diagnostic);
        ledger.Charge(new AgentResourceUsage { Corrections = 1 });
        var corrections = new CorrectiveMessageFactory(_prompts);
        var summary = corrections.CreateToolBatchFailureSummary(diagnostic.ToolOrdinal, diagnostic.ToolName, diagnostic.SafeMessage);
        var resultsAdded = false;
        for (var ordinal = 0; ordinal < requests.Count; ordinal++)
        {
            var request = requests[ordinal];
            if (!hasResponseEnvelope
                && !registrations.ContainsKey(request.ToolName))
            {
                continue;
            }

            var correlationId = CreateToolCallId(assignment, round, ordinal);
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

        if (hasResponseEnvelope)
        {
            transientState.SealRound(round, messages.ToArray());
        }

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
            var id = new ModelRequestUsageId(request.RunId, "child-compaction", request.ToolContinuationRound, invocationId);
            if (usage is null)
            {
                _usage?.ObserveMissing(_sessionId, id);
            }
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
