namespace Threadsmith.Execution;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Tools;

#pragma warning disable SA1601 // The canonical partial-type documentation is owned by SessionApplication.cs.
public sealed partial class SessionApplication
{
#pragma warning restore SA1601
    private async Task RunConversationAsync(
        RunId runId,
        RunRegistration registration,
        RunPhase phase,
        CancellationToken cancellationToken)
    {
        using var runPromptScope = _prompts.BeginModelScope(_sessionPreferences?.Capture().ProfileId ?? _defaultModelProfileId);
        var maximumModelRounds = _limits.MaxModelRounds;
        var correctiveTurns = new CorrectiveTurnState(Math.Max(0, _limits.MaxCorrectiveTurns));
        var invocationContext = await CreateToolInvocationContextAsync(registration, cancellationToken);
        if (registration.IntelligenceOperation != RepositoryIntelligenceOperation.None)
        {
            if (_intelligenceOperations is null || invocationContext is null)
            {
                throw new InvalidOperationException("Repository intelligence execution is unavailable.");
            }

            ValidateIntelligenceCollectionTools(registration.IntelligenceOperation, ConversationToolAvailability.CreateSnapshot(
                _toolPipeline, _toolRegistry, registration.SessionId, runId, invocationContext, toolsWithheld: false));
            registration.IntelligenceRun = await _intelligenceOperations.BeginAsync(
                registration.SessionId, runId, invocationContext.RepositoryPath, registration.IntelligenceOperation, registration.IntelligenceHistoryDepth, cancellationToken);
            invocationContext = invocationContext with { IntelligenceRun = registration.IntelligenceRun };
            cancellationToken = registration.IntelligenceRun.CancellationToken;
        }

        await using var operationScope = new ToolOperationScope(cancellationToken);
        invocationContext = invocationContext is null ? null : invocationContext with { OperationScope = operationScope };
        var workspaceAvailable = invocationContext?.WorkspaceId is not null;
        using var loopState = new ConversationLoopState(
            _limits.MaxStructuredOutputCharacters,
            _activeTurnCompactionPolicy.MaximumSourcesPerGroup,
            RequirePrompts(),
            _limits.MaxRetainedToolCalls);

        if (registration.IntelligenceRun?.PendingHistoryPage is not null && invocationContext is not null)
        {
            await SupplyIntelligenceHistoryAsync(runId, registration, phase, invocationContext, loopState, 0, cancellationToken);
        }

        if (registration.IntelligenceRun?.CanCompleteWithoutModel == true)
        {
            return;
        }

        SourceEditFeedbackDelivery? deferredFeedback = null;
        SourceEditAnalysis? feedbackAwaitingReview = null;
        for (var modelRound = 1; maximumModelRounds <= 0 || modelRound <= maximumModelRounds; modelRound++)
        {
            using var roundPromptScope = _prompts.BeginModelScope(_sessionPreferences?.Capture().ProfileId ?? _defaultModelProfileId);

            // Finish pending edit checks before the model chooses its next tools, including
            // builds and tests. Reuse the final-feedback owner, deadline and cancellation.
            var boundaryFeedback = deferredFeedback ?? (_sourceEdits is null ? null
                : await _sourceEdits.WaitForFinalFeedbackDeliveryAsync(
                    registration.SessionId,
                    runId,
                    _sessions.TryGetValue(registration.SessionId, out var session) && session.Goal is not null,
                    cancellationToken));
            if (boundaryFeedback is { } feedbackDelivery)
            {
                var feedback = feedbackDelivery.Analysis;
                if (deferredFeedback is null)
                {
                    await _events.PublishAsync(
                        new DiagnosticObserved(registration.SessionId, DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", SourceEditAnalysisProjection.CreateDisplaySummary(feedback)) { EditAnalysis = feedback },
                        cancellationToken);
                }

                deferredFeedback = null;
                feedbackAwaitingReview = feedback;
                var projectedFeedback = SourceEditAnalysisProjection.Create(SourceEditAnalysisProjection.Bound(feedback));
                projectedFeedback["Recovery"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["Tool"] = "diagnostic_query",
                    ["editEffectId"] = feedback.EffectId,
                    ["editRevision"] = feedback.Revision,
                    ["runId"] = feedbackDelivery.RunId.Value,
                    ["diagnosticOffset"] = 0,
                };
                loopState.CommitStandaloneMessage(
                    modelRound,
                    new ModelMessage
                    {
                        Role = ModelMessageRole.HostContext,
                        SectionId = "source-edit-feedback",
                        Content =
                        [
                            new ModelContentPart
                            {
                                Content = _prompts.Render(PromptFileNames.ContextSourceEditFeedback, new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    ["FeedbackJson"] = _sanitizer.Sanitize(projectedFeedback.ToJsonString()),
                                }),
                            },
                        ],
                    },
                    purgeAfterCorrection: false);
            }

            // Apply boundary steering and refreshed command policy before preparing the next request.
            var boundarySteering = await _steering.PauseParentAtBoundaryAsync(
                registration.SessionId,
                runId,
                cancellationToken);
            await CommitRunSteeringAsync(
                runId,
                registration,
                loopState,
                modelRound,
                boundarySteering,
                cancellationToken);
            CheckRunWallClockBudget(registration);
            if (invocationContext is not null)
            {
                invocationContext = operationScope.RefreshCommandPolicy(invocationContext);
            }

            var round = await PrepareConversationRoundAsync(
                runId,
                registration,
                phase,
                invocationContext,
                workspaceAvailable,
                modelRound,
                loopState,
                cancellationToken);
            invocationContext = round.InvocationContext;
            using var responsePromptScope = _prompts.BeginModelScope(round.ModelRequest.ResolvedProfileId);
            ConversationRoundOutcome outcome;
            try
            {
                if (registration.IntelligenceRun is { IsCoverageReviewActive: true } && invocationContext is not null)
                {
                    var currentContext = await CreateToolInvocationContextAsync(registration, cancellationToken)
                        ?? throw new InvalidOperationException("Repository intelligence execution is unavailable.");
                    if (RepositoryIdentity.Create(currentContext.RepositoryPath) != RepositoryIdentity.Create(invocationContext.RepositoryPath))
                    {
                        throw new InvalidOperationException("The repository changed during coverage collection.");
                    }

                    ValidateIntelligenceCollectionTools(registration.IntelligenceOperation, ConversationToolAvailability.CreateSnapshot(
                        _toolPipeline, _toolRegistry, registration.SessionId, runId, currentContext with { IntelligenceRun = registration.IntelligenceRun }, toolsWithheld: false));
                }

                outcome = await ExecuteConversationRoundAsync(
                    round,
                    loopState,
                    maximumModelRounds,
                    correctiveTurns,
                    cancellationToken);
            }
            finally
            {
                if (round.InvocationContext?.ModelVisibleToolSnapshotId is { } snapshotId)
                {
                    _conversationToolSnapshots?.Release(snapshotId);
                }
            }

            if (feedbackAwaitingReview is not null && outcome.AcceptedWorkReply)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _sourceEdits?.ReleaseFeedbackReview(registration.SessionId, runId, feedbackAwaitingReview);
                feedbackAwaitingReview = null;
            }

            registration.ContinueUnfinishedGoal = false;
            if (registration.IntelligenceRun is { IsCoverageReviewActive: true } coverageRun)
            {
                await coverageRun.SaveCheckpointAsync(_sanitizer.Sanitize(string.Join("\n", outcome.TextOutput, loopState.CompactionSummary?.Content)), cancellationToken);
            }

            var submittedSteering = outcome.PreToolSteering.Count > 0
                ? outcome.PreToolSteering
                : await _steering.PauseParentAtBoundaryAsync(
                    registration.SessionId,
                    runId,
                    cancellationToken);
            if (submittedSteering.Count > 0)
            {
                if (!outcome.ToolInvoked
                    && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                {
                    if (!outcome.TextRetainedInToolGroup)
                    {
                        loopState.CommitStandaloneMessage(
                            modelRound,
                            CreateVisibleAssistantMessage(outcome.TextOutput),
                            purgeAfterCorrection: false);
                    }
                }

                await CommitRunSteeringAsync(
                    runId,
                    registration,
                    loopState,
                    modelRound,
                    submittedSteering,
                    cancellationToken);
                if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                {
                    throw new InvalidOperationException(
                        $"The model cannot continue steering after the configured limit of {maximumModelRounds} rounds.");
                }

                continue;
            }

            if (outcome.GoalSupersededBeforeTools)
            {
                if (!_sessions.TryGetValue(registration.SessionId, out var current) || current.Goal is null)
                {
                    return;
                }

                if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                {
                    await ShowGoalResultAsync(round, "Goal paused: the model round limit was reached.", cancellationToken);
                    return;
                }

                if (!outcome.TextRetainedInToolGroup && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                {
                    loopState.CommitStandaloneMessage(modelRound, CreateVisibleAssistantMessage(outcome.TextOutput), purgeAfterCorrection: false);
                }

                continue;
            }

            var activeGoal = registration.RoundGoal;
            if (!outcome.ToolInvoked || outcome.PolicyBlocked)
            {
                if (registration.IntelligenceRun is { } coverage
                    && await coverage.ContinueCoverageAsync(_sanitizer.Sanitize(string.Join("\n", outcome.TextOutput, loopState.CompactionSummary?.Content)), cancellationToken) is { } coverageInstructions)
                {
                    if (!string.IsNullOrWhiteSpace(outcome.TextOutput))
                    {
                        loopState.CommitStandaloneMessage(modelRound, CreateVisibleAssistantMessage(outcome.TextOutput), purgeAfterCorrection: false);
                    }

                    loopState.CommitStandaloneMessage(
                        modelRound,
                        new ModelMessage
                        {
                            Role = ModelMessageRole.HostContext,
                            SectionId = "repository-intelligence-coverage",
                            Content = [new ModelContentPart { Content = coverageInstructions }],
                        },
                        purgeAfterCorrection: false);
                    if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                    {
                        throw new InvalidOperationException("The model round limit was reached before onboarding coverage completed. Preparation was checkpointed; the prior collection was preserved.");
                    }

                    loopState.ReleaseCompletedReplay();
                    continue;
                }

                if (registration.IntelligenceRun?.PendingHistoryPage is not null && invocationContext is not null)
                {
                    if (!string.IsNullOrWhiteSpace(outcome.TextOutput))
                    {
                        loopState.CommitStandaloneMessage(modelRound, CreateVisibleAssistantMessage(outcome.TextOutput), purgeAfterCorrection: false);
                    }

                    var checkpointContext = string.Join("\n", outcome.TextOutput, loopState.CompactionSummary?.Content);
                    await registration.IntelligenceRun.SaveCheckpointAsync(_sanitizer.Sanitize(checkpointContext), cancellationToken);
                    if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                    {
                        throw new InvalidOperationException("The model round limit was reached before onboarding history completed. The prior collection was preserved.");
                    }

                    await SupplyIntelligenceHistoryAsync(runId, registration, phase, invocationContext, loopState, modelRound, cancellationToken);
                    loopState.ReleaseCompletedReplay();
                    continue;
                }

                // Reconcile edit feedback completed during this response before allowing a final exit.
                var finalFeedbackDelivery = _sourceEdits is null ? null
                    : await _sourceEdits.WaitForFinalFeedbackDeliveryAsync(registration.SessionId, runId, activeGoal is not null, cancellationToken);
                var finalFeedback = finalFeedbackDelivery?.Analysis;
                if (_sourceEdits is not null && finalFeedback is not null)
                {
                    var needsReview = activeGoal is null || _sourceEdits.NeedsGoalFeedbackReview(registration.SessionId, finalFeedback);
                    if (activeGoal is not null && needsReview)
                    {
                        _sourceEdits.DeferFeedbackReview(registration.SessionId, runId, finalFeedback, keepClaim: true);
                    }

                    await _events.PublishAsync(
                        new DiagnosticObserved(registration.SessionId, DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", SourceEditAnalysisProjection.CreateDisplaySummary(finalFeedback)) { EditAnalysis = finalFeedback },
                        cancellationToken);
                    if (!needsReview)
                    {
                        _sourceEdits.ReleaseFeedbackReview(registration.SessionId, runId, finalFeedback);
                    }
                    else if (!outcome.PolicyBlocked && (activeGoal is null || outcome.FinishReason == ModelFinishReason.Stop)
                        && (maximumModelRounds <= 0 || modelRound < maximumModelRounds))
                    {
                        // Evidence completed during this response must reach the model before it finishes.
                        deferredFeedback = finalFeedbackDelivery;
                        if (!outcome.TextRetainedInToolGroup && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                        {
                            loopState.CommitStandaloneMessage(
                                modelRound,
                                CreateVisibleAssistantMessage(outcome.TextOutput),
                                purgeAfterCorrection: false);
                        }

                        continue;
                    }
                    else if (activeGoal is not null)
                    {
                        _sourceEdits.DeferFeedbackReview(registration.SessionId, runId, finalFeedback);
                        await ShowGoalResultAsync(round, "Goal paused: new edit diagnostics need review before the goal can finish.", cancellationToken);
                        return;
                    }
                    else
                    {
                        // A receiving run without its own edit has no journal outcome to report this failure.
                        if (finalFeedbackDelivery?.RunId != runId)
                        {
                            throw new InvalidOperationException("The run ended before it could review new semantic feedback from an earlier edit.");
                        }

                        // The originating edit run records its review obligation during finalization.
                        return;
                    }
                }

                if (activeGoal is not null && _sourceEdits?.IsGoalFeedbackClaimedByAnotherRun(registration.SessionId, runId) == true)
                {
                    await ShowGoalResultAsync(round, "Goal paused: another run is reviewing new edit diagnostics.", cancellationToken);
                    return;
                }

                // A goal can be set while this round is paused even when no steering text is submitted.
                if (activeGoal is null && registration.IntelligenceOperation == RepositoryIntelligenceOperation.None
                    && _sessions.TryGetValue(registration.SessionId, out var updated) && updated.Goal is not null)
                {
                    if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                    {
                        await ShowGoalResultAsync(round, "Goal paused: the model round limit was reached.", cancellationToken);
                        return;
                    }

                    if (!outcome.TextRetainedInToolGroup && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                    {
                        loopState.CommitStandaloneMessage(modelRound, CreateVisibleAssistantMessage(outcome.TextOutput), purgeAfterCorrection: false);
                    }

                    continue;
                }

                if (activeGoal is not null && await ContinueGoalAsync(outcome, loopState, activeGoal, cancellationToken))
                {
                    if (maximumModelRounds > 0 && modelRound >= maximumModelRounds)
                    {
                        await ShowGoalResultAsync(round, "Goal paused: the model round limit was reached.", cancellationToken);
                        return;
                    }

                    continue;
                }

                // Goal assessment may itself discover newer diagnostics and require another round.
                if (activeGoal is null || registration.GoalResultCommitted)
                {
                    await PublishDeferredAnswerAsync(outcome, cancellationToken);
                }

                return;
            }

            if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
            {
                throw new InvalidOperationException(
                    $"The model exceeded the configured limit of {maximumModelRounds} tool continuation rounds.");
            }
        }

        throw new UnreachableException();
    }

    private async Task PublishDeferredAnswerAsync(ConversationRoundOutcome outcome, CancellationToken cancellationToken)
    {
        // Rounds without an outstanding edit owner streamed and archived their answer as usual.
        if (outcome.DeferredDisplay is not { } answer)
        {
            return;
        }

        // Deliver bounded batches, allowing the run to cancel between them.
        var round = outcome.DispatchedRound;
        var sessionId = round.Registration.SessionId;
        var output = new ModelOutputCoalescer(_events, sessionId, _limits, _outputClock, cancellationToken);
        var completed = false;
        try
        {
            await using (output)
            {
                await output.AppendAsync(answer, cancellationToken);
            }

            completed = true;
        }
        finally
        {
            // Disposal drains the accepted tail. Archive exactly the prefix that reached the display.
            var visible = answer[..checked((int)output.PublishedCharacters)];
            await ArchiveStreamOutputAsync(sessionId, round.RunId, visible, completed);
        }
    }

    private async Task ArchiveStreamOutputAsync(SessionId sessionId, RunId runId, string? visible, bool completed)
    {
        // Only visible assistant text belongs in conversation history.
        if (string.IsNullOrWhiteSpace(visible))
        {
            return;
        }

        // Once displayed, the message survives run cancellation. Preserve the original failure on interruption.
        try
        {
            await ArchiveVisibleMessageAsync(sessionId, runId, ConversationRole.Assistant, visible, CancellationToken.None);
        }
        catch (Exception exception) when (!completed)
        {
            _logger.LogWarning(exception, "Could not archive interrupted assistant output for run {RunId}", runId.Value);
        }
    }

    private async Task CommitRunSteeringAsync(
        RunId runId,
        RunRegistration registration,
        ConversationLoopState loopState,
        int modelRound,
        IReadOnlyList<RunSteeringMessage> messages,
        CancellationToken cancellationToken)
    {
        foreach (var message in messages)
        {
            registration.MemoryCurrentInstruction = message.Text;
            registration.MemoryIntent.Advance();
            if (!loopState.TransientState.HasResponses || registration.UsesConceptDiscovery
                || registration.MemoryOptions?.SituationalConceptFilterMode == SituationalConceptFilterMode.Enforce)
            {
                loopState.InvalidateFrozenContext();
            }

            loopState.CommitStandaloneMessage(
                modelRound,
                CreateRunSteeringMessage(message),
                purgeAfterCorrection: false);
            await ArchiveVisibleMessageAsync(
                registration.SessionId,
                runId,
                ConversationRole.User,
                message.Text,
                cancellationToken);
        }
    }

    private ModelMessage CreateRunSteeringMessage(RunSteeringMessage message)
    {
        return new ModelMessage
        {
            Role = ModelMessageRole.User,
            SectionId = "run-user-steering",
            Content =
            [
                new ModelContentPart
                {
                    Content = RequirePrompts().Render(
                        PromptFileNames.ContextActiveRunSteering,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["Sequence"] = $"{message.Sequence}",
                            ["SubmittedAt"] = $"{message.SubmittedAt:O}",
                            ["Text"] = message.Text,
                        }),
                },
            ],
        };
    }

    private static ModelMessage CreateVisibleAssistantMessage(string text)
    {
        return new ModelMessage
        {
            Role = ModelMessageRole.Assistant,
            SectionId = "active-turn-visible-assistant",
            Content = [new ModelContentPart { Content = text }],
        };
    }

    private async Task<ToolInvocationContext?> CreateToolInvocationContextAsync(
        RunRegistration registration,
        CancellationToken cancellationToken)
    {
        if (_toolContextFactory is null)
        {
            return null;
        }

        var invocationContext = await _toolContextFactory(registration.SessionId, cancellationToken);
        registration.ReceiptWorkspaceId = invocationContext?.WorkspaceId;
        registration.ReceiptRepositoryIdentity = invocationContext is null ? null : RepositoryIdentity.Create(invocationContext.RepositoryPath);
        registration.RepositoryIdentity = invocationContext?.RepositoryPath;
        return invocationContext is null ? null : invocationContext with { UserQuestions = _userQuestions, ReceiptChecks = registration.ReceiptChecks, ReceiptBaseline = () => _sourceEdits?.GetReceiptBaseline(invocationContext.WorkspaceId) };
    }

    private async Task RefreshMemoryContextAsync(
        RunRegistration registration,
        ToolInvocationContext? invocation,
        bool enabled,
        ConversationLoopState loopState,
        CancellationToken cancellationToken)
    {
        if (loopState.FrozenContext?.MemoryConceptResolutionPending == true && registration.ConceptResolutionRetries < 1)
        {
            registration.ConceptResolutionRetries++;
            loopState.InvalidateFrozenContext();
        }

        long? revision = null;
        if (_repositoryMemories is not null && invocation is not null)
        {
            var identity = RepositoryIdentity.Create(invocation.RepositoryPath);
            if (registration.MemoryRepositoryIdentity != identity)
            {
                registration.MemoryConcepts.Clear();
                registration.MemoryIntent.Advance();
                registration.MemoryRepositoryIdentity = identity;
                registration.ConceptResolutionRetries = 0;
                registration.ConceptOverflowReported = false;
                registration.MemoryOptions = null;
                loopState.InvalidateFrozenContext();
            }

            var options = _repositoryMemoryOptions?.Capture(identity) ?? new RepositoryMemoryOptions();
            var intelligenceEnabled = options.Intelligence.Enabled
                && _repositoryIntelligence?.Capture(identity).IsEffective == true;
            if (registration.MemoryOptions != options || registration.IntelligenceEnabled != intelligenceEnabled)
            {
                registration.MemoryOptions = options;
                registration.IntelligenceEnabled = intelligenceEnabled;
                loopState.InvalidateFrozenContext();
            }

            if (enabled)
            {
                try
                {
                    revision = await _repositoryMemories.GetRevisionAsync(identity, cancellationToken)
                        ?? (await _repositoryMemories.GetSnapshotAsync(identity, cancellationToken)).Revision;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Repository memory revision lookup failed; context will use observable retrieval fallback.");
                }
            }
        }

        if (registration.MemorySetRevision != revision || registration.MemoriesEnabled != enabled)
        {
            loopState.InvalidateFrozenContext();
            registration.ConceptResolutionRetries = 0;
            registration.MemorySetRevision = revision;
            registration.MemoriesEnabled = enabled;
        }
    }

    private static void ValidateIntelligenceCollectionTools(RepositoryIntelligenceOperation operation, ConversationToolSnapshot tools)
    {
        if (operation is RepositoryIntelligenceOperation.Onboard or RepositoryIntelligenceOperation.Refresh
            && (!tools.Registrations.Any(item => item.Implementation is MemoriesTool)
                || !tools.Registrations.Any(item => item.Implementation is ReadFileTool)))
        {
            throw new InvalidOperationException("Repository intelligence collection requires the enabled built-in memories and read_file tools under the current trust and tool policy. The prior collection was preserved.");
        }
    }

    private async Task<ConversationRound> PrepareConversationRoundAsync(
        RunId runId,
        RunRegistration registration,
        RunPhase phase,
        ToolInvocationContext? invocationContext,
        bool workspaceAvailable,
        int modelRound,
        ConversationLoopState loopState,
        CancellationToken cancellationToken)
    {
        var initialProfileId = _sessionPreferences?.Capture().ProfileId ?? _defaultModelProfileId;
        using var promptScope = _prompts.BeginModelScope(initialProfileId);
        var conversationTools = ConversationToolAvailability.CreateSnapshot(
            _toolPipeline,
            _toolRegistry,
            registration.SessionId,
            runId,
            invocationContext,
            toolsWithheld: false,
            prompts: _conversationToolSnapshots is null ? null : _prompts);
        var conversationDefinitions = conversationTools.Definitions;
        ValidateIntelligenceCollectionTools(registration.IntelligenceOperation, conversationTools);
        var memoriesEnabled = conversationDefinitions.Any(definition => definition.Id == "memories");
        await RefreshMemoryContextAsync(registration, invocationContext, memoriesEnabled, loopState, cancellationToken);

        // Reuse frozen context where possible, rebuilding it when continuation images require reselection.
        RoundToolInventory? inventory = null;
        var modelPreference = _sessionPreferences?.Capture();
        var context = loopState.FrozenContext;
        var continuationImages = loopState.CreateModelVisibleContinuation().Messages
            .SelectMany(message => message.Content)
            .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image && part.Image is not null)
            .Select(part => part.Image!).ToArray();
        if (loopState.RetainedContext?.Messages is { } frozenMessages && continuationImages.Length > 0
            && frozenMessages.Any(message => message.SectionId == "recent-user"
                && message.Content.Any(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)))
        {
            var images = frozenMessages.SelectMany(message => message.Content)
                .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image && part.Image is not null)
                .Select(part => part.Image!).Concat(continuationImages).ToArray();
            if (images.Length > ImageArtifactLimits.MaximumCount
                || images.Sum(image => (long)image.ByteLength) > ImageArtifactLimits.MaximumRequestBytes)
            {
                // Reuse context selection and the existing replay fence when historical pixels must yield.
                loopState.ReleaseCompletedReplay();
                loopState.InvalidateFrozenContext();
                context = null;
            }
        }

        if (_contextAssembler is not null && context is null)
        {
            inventory = new(conversationDefinitions, workspaceAvailable);
            var assemblyTools = inventory.Select(loopState.ActiveTurnEvidenceReferences.Count > 0);
            var toolSchemas = assemblyTools.Select(inventory.CreateContextSchema).ToArray();
            var assemblyRequest = CreateContextAssemblyRequest(
                registration,
                runId,
                phase,
                invocationContext,
                assemblyTools,
                toolSchemas,
                modelPreference,
                _defaultModelProfileId) with
            {
                RepositoryMemoriesEnabled = memoriesEnabled,
                IntelligenceEnabled = registration.IntelligenceEnabled,
                RepositoryMemoryOptions = registration.MemoryOptions,
                RepositoryMemoryCurrentInstruction = registration.MemoryCurrentInstruction,
                RepositoryMemoryConcepts = registration.MemoryConcepts.ToArray(),
                MemoryIntentEpoch = registration.MemoryIntent.Epoch,
                MemoryIntentConcepts = registration.MemoryRepositoryIdentity is { } intentRepository
                    ? registration.MemoryIntent.Capture(intentRepository, runId) : null,
                ActiveTurnEvidenceIds = loopState.RepresentedEvidenceIds,
                ContinuationImages = continuationImages,
                ReceiptRecoveryTool = inventory.RecoveryTool is { } recovery ? inventory.CreateContextSchema(recovery) : null,
            };
            context = await _contextAssembler.AssembleAsync(
                assemblyRequest,
                cancellationToken);
            (modelPreference, context) = await ReconcileResolvedFallbackAsync(
                registration.SessionId,
                runId,
                assemblyRequest,
                modelPreference,
                context,
                cancellationToken);
            using var contextPromptScope = _prompts.BeginModelScope(context.ModelResolution?.ProfileId);
            context = loopState.RefreshContext(context, modelRound);
            loopState.FrozenContext = context;
        }

        var resolvedProfileId = context?.ModelResolution?.ProfileId ?? modelPreference?.ProfileId ?? _defaultModelProfileId;
        using var resolvedPromptScope = _prompts.BeginModelScope(resolvedProfileId);
        var live = registration.IntelligenceOperation == RepositoryIntelligenceOperation.None
            ? _sessions.GetValueOrDefault(registration.SessionId)
            : null;
        var activeGoal = live?.Goal is not null ? live : null;

        var goalChanged = activeGoal?.GoalRevision != registration.RoundGoal?.GoalRevision;
        if (goalChanged || registration.ContinueUnfinishedGoal
            || (loopState.GoalPromptProfileId != resolvedProfileId && (activeGoal is not null || loopState.GoalContextRound == modelRound)))
        {
            if (goalChanged)
            {
                registration.ContinueUnfinishedGoal = false;
            }

            CommitGoalContext(loopState, modelRound, activeGoal, goalChanged, registration.ContinueUnfinishedGoal);
            loopState.GoalPromptProfileId = resolvedProfileId;
            loopState.GoalContextRound = modelRound;
        }

        registration.RoundGoal = activeGoal;
        if (inventory is null || initialProfileId != resolvedProfileId)
        {
            inventory = new(conversationDefinitions, workspaceAvailable);
        }

        invocationContext = AttachModelBudgetToInvocationContext(
            invocationContext,
            context?.ModelResolution);

        var receiptReferences = ReceiptEvidenceAuthorization.Select(context?.Messages, registration.SessionId, invocationContext?.RepositoryPath);
        var modelTools = inventory.Select(loopState.ActiveTurnEvidenceReferences.Count > 0 || receiptReferences.Count > 0);

        await AssessActiveTurnCompactionAsync(
            runId,
            registration,
            phase,
            modelRound,
            modelTools,
            modelPreference,
            context,
            loopState,
            invocationContext,
            inventory,
            _sessionPreferences?.IncludeReasoningText ?? false,
            cancellationToken);
        modelTools = inventory.Select(loopState.ActiveTurnEvidenceReferences.Count > 0 || receiptReferences.Count > 0);

        // Build the final envelope after compaction, then rederive grants from what actually remains visible.
        var modelVisibleContinuation = loopState.CreateModelVisibleContinuation();
        var usageRequestId = new ModelRequestUsageId(
            runId,
            "conversation",
            modelRound - 1,
            Guid.NewGuid());
        RequestEnvelope requestEnvelope;
        try
        {
            requestEnvelope = CreateRequestEnvelope(
                context,
                modelTools,
                modelVisibleContinuation.Messages,
                modelVisibleContinuation.FirstNeverDeliveredMessageIndex,
                preserveReplay: loopState.TransientState.HasResponses);
        }
        catch (BudgetExceededException)
        {
            await UpdateFallbackInspectionAsync(
                registration.SessionId,
                runId,
                ActiveTurnCompactionInspectionStatus.CapacityExceeded,
                afterInputTokens: null,
                rationale: "The request cannot fit without reducing a tool group that has not been delivered verbatim.",
                cancellationToken);
            throw;
        }

        if (requestEnvelope.EmergencyReductionApplied)
        {
            await UpdateFallbackInspectionAsync(
                registration.SessionId,
                runId,
                ActiveTurnCompactionInspectionStatus.EmergencyReduction,
                requestEnvelope.WireEstimate?.WireInputTokens,
                "The deterministic emergency compatibility reducer bounded an older delivered tool result.",
                cancellationToken);
        }

        receiptReferences = ReceiptEvidenceAuthorization.Select(requestEnvelope.Messages, registration.SessionId, invocationContext?.RepositoryPath);
        if (receiptReferences.Count == 0 && loopState.ActiveTurnEvidenceReferences.Count == 0
            && modelTools.Any(tool => tool.Name == ActiveTurnEvidenceTool.ToolId))
        {
            modelTools = inventory.Select(false);
            requestEnvelope = CreateRequestEnvelope(context, modelTools, modelVisibleContinuation.Messages, modelVisibleContinuation.FirstNeverDeliveredMessageIndex);

            // Removing a schema does not restore historical grants in this dispatched request.
        }

        if (loopState.ActiveTurnEvidenceReferences.Count > 0
            && (invocationContext is null
                || !ActiveTurnSourceProjector.ValidateFinalRequest(
                    requestEnvelope.Messages,
                    invocationContext.RepositoryPath,
                    invocationContext.WorkspaceId,
                    loopState.HistoryRewriteGeneration,
                    loopState.ActiveTurnEvidenceReferences)))
        {
            throw new BudgetExceededException(
                "The final request could not retain exact source supporting every active-turn receipt.");
        }

        invocationContext = AttachVisibleSourceFrontierToInvocationContext(
            invocationContext,
            requestEnvelope.Messages,
            loopState.HistoryRewriteGeneration);
        if (invocationContext is not null)
        {
            invocationContext = invocationContext with
            {
                ActiveTurnEvidenceReferences = loopState.ActiveTurnEvidenceReferences,
                ReceiptEvidenceReferences = receiptReferences,
            };
        }

        if (_contextAssembler is not null && invocationContext?.VisibleSourceFrontier is { } frontier)
        {
            await _contextAssembler.UpdateVisibleSourceFrontierInspectionAsync(
                registration.SessionId,
                runId,
                new VisibleSourceFrontierInspectionProjection(
                    frontier.EntryCount,
                    frontier.RangeCount,
                    frontier.SourceCharacters,
                    frontier.FrontierGeneration,
                    "Derived only from host-sanitized code_explore source ranges in the current canonical request."),
                cancellationToken);
        }

        // Prepare the exact provider request before recording usage and capturing dispatch authority.
        var modelRequest = CreateModelStreamRequest(
            runId,
            registration,
            phase,
            modelRound,
            modelTools,
            modelPreference,
            context,
            requestEnvelope,
            modelVisibleContinuation.Messages,
            loopState.HistoryRewriteGeneration,
            loopState.CompactionSummary is not null || loopState.Groups.Any(group => group.Sensitivity == ConversationSensitivity.Sensitive),
            _sessionPreferences?.IncludeReasoningText ?? false);
        modelRequest = modelRequest with { TransientState = loopState.TransientState };
        modelRequest = ModelRequestPreparation.Prepare(_model, modelRequest);
        if (loopState.TransientState.HasResponses && context is not null
            && modelRequest.WireEstimate?.WireInputTokens > context.Inspection.TokenBudget)
        {
            throw new BudgetExceededException("The prepared continuation and retained replay exceed the selected input budget.");
        }

        modelRequest = _sessionUsage?.ObservePreparedRequest(registration.SessionId, usageRequestId, modelRequest, context?.ModelResolution?.ContextWindow) ?? modelRequest;
        loopState.RequiresChronologicalCorrections = modelRequest.Preparation?.RequiresInitialInstructionPrefix == true;
        if (invocationContext is not null)
        {
            invocationContext = invocationContext with
            {
                Sensitivity = modelRequest.ContainsSensitiveData
                    ? ConversationSensitivity.Sensitive
                    : ConversationSensitivity.None,
                ModelProfileId = modelRequest.ResolvedProfileId,
                ModelReasoningLevel = modelRequest.ReasoningLevel.ToString(),
            };
            invocationContext = invocationContext with
            {
                ModelVisibleToolSnapshotId = _conversationToolSnapshots?.Capture(
                    registration.SessionId,
                    runId,
                    conversationTools.Registrations,
                    invocationContext),
            };
        }

        return new ConversationRound(
            runId,
            registration,
            phase,
            invocationContext,
            modelRound,
            modelTools,
            context,
            usageRequestId,
            modelRequest,
            loopState.LastGroupSequence,
            live?.GoalRevision)
        {
            ToolRegistrations = conversationTools.Registrations,
        };
    }

    private async Task<(SessionModelPreferenceSnapshot? Preference, ContextAssemblyResult Context)>
        ReconcileResolvedFallbackAsync(
            SessionId sessionId,
            RunId runId,
            ContextAssemblyRequest assemblyRequest,
            SessionModelPreferenceSnapshot? modelPreference,
            ContextAssemblyResult context,
            CancellationToken cancellationToken)
    {
        var requestedProfileId = modelPreference?.ProfileId ?? _defaultModelProfileId;
        if (requestedProfileId is not { } requestedProfile
            || context.ModelResolution is not { } resolution
            || resolution.ProfileId == requestedProfile)
        {
            return (modelPreference, context);
        }

        if (_selectActiveModel is null)
        {
            throw new InvalidOperationException(
                "The selected model cannot satisfy this request, and no active-model fallback transition is available.");
        }

        var selection = await _selectActiveModel(resolution.ProfileId, cancellationToken);
        if (selection.Selection.Profile.Id != resolution.ProfileId)
        {
            throw new InvalidOperationException(
                "The active-model fallback transition selected a different profile than request resolution.");
        }

        var updatedPreference = _sessionPreferences?.Capture()
            ?? throw new InvalidOperationException(
                "The active-model fallback transition did not expose shared session state.");
        if (updatedPreference.ProfileId != resolution.ProfileId)
        {
            throw new InvalidOperationException(
                "The shared active-model state does not match the resolved request fallback.");
        }

        var persistenceDiagnostic = selection.Persisted
            ? null
            : _sanitizer.Sanitize(
                selection.Diagnostic ?? "The repository model selection was not persisted.");
        await _events.PublishAsync(
            new ModelFallbackSelected(
                sessionId,
                DateTimeOffset.UtcNow,
                runId,
                requestedProfile,
                resolution.ProfileId,
                _sanitizer.Sanitize(selection.Selection.ProviderId),
                _sanitizer.Sanitize(selection.Selection.Profile.Name),
                selection.Persisted,
                persistenceDiagnostic),
            cancellationToken);

        // Reassemble under the newly active profile and require the fallback to remain effective.
        using var promptScope = _prompts.BeginModelScope(updatedPreference.ProfileId);
        var refreshed = await (_contextAssembler
            ?? throw new InvalidOperationException("Context assembly became unavailable during model fallback."))
            .AssembleAsync(
                assemblyRequest with { DefaultModelProfileId = updatedPreference.ProfileId },
                cancellationToken);
        if (refreshed.ModelResolution?.ProfileId != resolution.ProfileId)
        {
            throw new InvalidOperationException(
                "The active fallback model did not remain effective after governed context reassembly.");
        }

        return (updatedPreference, refreshed);
    }

    private async Task<ConversationRoundOutcome> ExecuteConversationRoundAsync(
        ConversationRound round,
        ConversationLoopState loopState,
        int maximumModelRounds,
        CorrectiveTurnState correctiveTurns,
        CancellationToken cancellationToken)
    {
        loopState.BeginCurrentGroup(round.ModelRequest.ToolContinuationRound);

        // Hold a possible final answer while this run owns edit feedback that can still change.
        var streamState = new ModelRoundStreamState(loopState.MaximumOutputCharacters, _sanitizer)
        {
            DeferredDisplay = _sourceEdits?.HasFeedbackForRound(round.Registration.SessionId, round.RunId) == true ? new() : null,
        };
        ModelRequestHookBoundary? modelHookBoundary = null;
        var originalToolSnapshot = round.InvocationContext?.ModelVisibleToolSnapshotId;
        BudgetStatus? modelWallClockBudget = null;
        IReadOnlyList<RunSteeringMessage> preToolSteering = [];
        var textRetainedInToolGroup = false;
        var goalSupersededBeforeTools = false;

        try
        {
            // Hooks and admission must describe the request that actually reaches the provider.
            while (true)
            {
                modelHookBoundary = new ModelRequestHookBoundary(
            round.Registration.SessionId,
            round.RunId,
            round.InvocationContext?.RepositoryPath,
            round.UsageRequestId.InvocationId,
            round.ModelRound - 1,
            "conversation",
            round.ModelRequest.WorkloadClass,
            round.ModelRequest.ContainsSensitiveData,
            round.ModelRequest.Tools.Count);
                ModelRequestBudgetUsage.CheckAdmission(round.Registration.Budget, round.ModelRequest);
                await InvokeBeforeModelRequestHookAsync(modelHookBoundary, cancellationToken);
                var previousContext = loopState.FrozenContext;
                await RefreshMemoryContextAsync(round.Registration, round.InvocationContext, round.Registration.MemoriesEnabled, loopState, cancellationToken);
                if (ReferenceEquals(previousContext, loopState.FrozenContext) && IsPreparedGoalCurrent(round))
                {
                    break;
                }

                await InvokeAfterModelRequestHookAsync(modelHookBoundary, false, false);
                modelHookBoundary = null;
                if (round.InvocationContext?.ModelVisibleToolSnapshotId is { } superseded && superseded != originalToolSnapshot)
                {
                    _conversationToolSnapshots?.Release(superseded);
                }

                round = await PrepareConversationRoundAsync(
                    round.RunId,
                    round.Registration,
                    round.Phase,
                    round.InvocationContext,
                    round.InvocationContext?.WorkspaceId is not null,
                    round.ModelRound,
                    loopState,
                    cancellationToken);
            }

            CheckRunWallClockBudget(round.Registration);
            var requestStopwatch = Stopwatch.StartNew();
            try
            {
                try
                {
                    loopState.TransientState.ValidateHistory(round.ModelRequest);
                    streamState.BudgetUsage.Start(round.Registration.Budget, round.ModelRequest);

                    // Keep the deferred source until disposal confirms how much reached the display.
                    var deferred = streamState.DeferredDisplay;
                    var streamCompleted = false;
                    var output = new ModelOutputCoalescer(_events, round.Registration.SessionId, _limits, _outputClock, cancellationToken);
                    try
                    {
                        await using (output)
                        {
                            var streamExhausted = false;
                            try
                            {
                                await foreach (var chunk in RepositoryMemoryDispatch.StreamAsync(_model, round.ModelRequest, _repositoryMemories, _contextAssembler, _logger, output.Token))
                                {
                                    await ProcessModelChunkAsync(
                                        chunk,
                                        round,
                                        loopState,
                                        streamState,
                                        maximumModelRounds,
                                        correctiveTurns,
                                        output,
                                        output.Token);
                                }

                                streamExhausted = true;
                            }
                            catch (ModelProviderException exception) when (exception.IsTextOutputLimit && round.Registration.RoundGoal is not null && streamState.TextOutput.Length > 0 && streamState.PendingToolCalls.Count == 0 && streamState.GeneratedImages.Count == 0)
                            {
                                streamState.FinishReason = ModelFinishReason.Length;
                                streamExhausted = true;
                            }
                            finally
                            {
                                // A provider failure or cancellation still ends these display units. Never
                                // flush raw suffixes at usage, reasoning, or timer boundaries.
                                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5), _outputClock);

                                // Successful draining may contain an entire long response; only
                                // interruption cleanup has a separate wall-clock bound.
                                var drainToken = streamExhausted && !cancellationToken.IsCancellationRequested
                                    ? cancellationToken : cleanup.Token;
                                await output.FlushAsync(drainToken);
                                var reasoning = streamState.DisplayReasoning.Complete();
                                if (reasoning.Length > 0)
                                {
                                    await _events.PublishAsync(
                                        new ModelReasoningObserved(round.Registration.SessionId, DateTimeOffset.UtcNow, reasoning),
                                        drainToken);
                                }

                                await streamState.AppendDisplayAsync(output, streamState.DisplayText.Complete(), drainToken);
                                if (streamExhausted && round.Registration.RoundGoal is not null && streamState.FinishReason == ModelFinishReason.Length && streamState.HasAcceptedOutput && streamState.PendingToolCalls.Count == 0 && streamState.GeneratedImages.Count == 0)
                                {
                                    const string marker = "\n[Incomplete: the provider reached its output limit.]";
                                    streamState.TextOutput.Append(marker);
                                    await streamState.AppendDisplayAsync(output, marker, drainToken);
                                }

                                // Interrupted text belongs to the failed stream. Only continuing responses have a preamble.
                                var interrupted = !streamExhausted || cancellationToken.IsCancellationRequested;
                                var continues = streamState.PendingToolCalls.Count > 0
                                    || (streamState.GeneratedImages.Count > 0 && streamState.ImageContinuationRequested);
                                if ((interrupted || continues) && streamState.DeferredDisplay is { } visible)
                                {
                                    await output.AppendAsync(visible.ToString(), drainToken);
                                    streamState.DeferredDisplay = null;
                                }
                            }
                        }

                        streamCompleted = true;
                    }
                    finally
                    {
                        // A final answer still behind the feedback decision has no delivered prefix.
                        if (_conversationStore is not null)
                        {
                            var visible = deferred is null
                                ? streamState.TextOutput.ToString()
                                : deferred.ToString(0, checked((int)output.PublishedCharacters));
                            await ArchiveStreamOutputAsync(round.Registration.SessionId, round.RunId, visible, streamCompleted);
                        }
                    }
                }
                catch (MalformedInvocationException exception) when (round.Registration.RoundGoal is null || exception.Diagnostic.Kind != MalformedInvocationFailureKind.TruncatedArguments)
                {
                    if (!TryAppendDeveloperCorrection(
                        round,
                        loopState,
                        streamState,
                        correctiveTurns,
                        maximumModelRounds,
                        exception.Diagnostic,
                        out var attemptNumber))
                    {
                        throw;
                    }

                    await PublishModelCorrectionAttemptedAsync(
                        round,
                        ModelCorrectionCategory.ProviderInvocation,
                        attemptNumber,
                        correctiveTurns.MaximumTurns,
                        exception.Diagnostic.SafeMessage,
                        cancellationToken);
                }
            }
            finally
            {
                streamState.BudgetUsage.Finish(round.Registration.Budget);
                requestStopwatch.Stop();
                var requestElapsed = requestStopwatch.Elapsed;
                modelWallClockBudget = round.Registration.Budget.Accrue(new BudgetDimensions(
                    0,
                    0,
                    requestElapsed));
                round.Registration.ModelRequestWallClockAccrued += requestElapsed;
            }

            if (modelWallClockBudget?.IsExhausted == true
                && (modelWallClockBudget.ExhaustedDimensions != BudgetExhaustionDimension.WallClock
                    || streamState.PendingToolCalls.Count > 0
                    || streamState.CorrectiveTurnRequested
                    || !streamState.HasAcceptedOutput))
            {
                throw new BudgetExceededException(
                    modelWallClockBudget.Reason ?? "Execution budget exhausted.");
            }

            // Validate the completed tool batch and honor intervening steering or goal changes before dispatch.
            if (round.Registration.RoundGoal is not null && streamState.PendingToolCalls.Count > 0 && streamState.FinishReason != ModelFinishReason.ToolCalls)
            {
                throw new InvalidOperationException("Goal paused: unconfirmed tool batch; no actions were dispatched.");
            }

            if (streamState.HasResponseEnvelope && !streamState.CorrectiveTurnRequested)
            {
                await ValidateReplayToolBatchAsync(
                    round,
                    loopState,
                    streamState,
                    maximumModelRounds,
                    correctiveTurns,
                    cancellationToken);
            }

            if (!streamState.CorrectiveTurnRequested && streamState.PendingToolCalls.Count > 0)
            {
                preToolSteering = await _steering.PauseParentAtBoundaryAsync(
                    round.Registration.SessionId,
                    round.RunId,
                    cancellationToken);
                goalSupersededBeforeTools = !IsPreparedGoalCurrent(round);
            }

            if (preToolSteering.Count == 0
                && !goalSupersededBeforeTools
                && !streamState.CorrectiveTurnRequested
                && await InvokePendingToolBatchAsync(
                    round,
                    loopState,
                    streamState,
                    maximumModelRounds,
                    correctiveTurns,
                    cancellationToken))
            {
                streamState.ToolInvoked = streamState.ToolInvoked || _contextAssembler is not null;
            }
            else if (preToolSteering.Count > 0 || goalSupersededBeforeTools)
            {
                if (streamState.HasResponseEnvelope)
                {
                    foreach (var call in streamState.PendingToolCalls.OrderBy(item => item.Ordinal))
                    {
                        loopState.AddCurrentToolResult(CreateToolResultMessage(
                            call.ToolCallId,
                            call.ToolName,
                            JsonSerializer.Serialize(new { error = goalSupersededBeforeTools ? "cancelledByGoalChange" : "cancelledByUserSteering" }),
                            isJson: true,
                            structuredContent: null,
                            modelRound: round.ModelRequest.ToolContinuationRound,
                            isError: true));
                    }
                }
                else
                {
                    loopState.AbortCurrentGroup();
                }
            }

            if (!streamState.CorrectiveTurnRequested
                && !streamState.HasAcceptedOutput)
            {
                await AppendEmptyResponseCorrectionOrThrowAsync(
                    round,
                    loopState,
                    streamState,
                    correctiveTurns,
                    maximumModelRounds,
                    cancellationToken);
            }

            if (streamState.HasResponseEnvelope)
            {
                loopState.SealCurrentReplayRound(round.ModelRequest.ToolContinuationRound);
            }

            loopState.MarkGroupsDelivered(round.DeliveredThroughGroupSequence);
            textRetainedInToolGroup = loopState.CommitCurrentGroup(
                round.ModelRound,
                streamState.CurrentGroupPurgeAfterCorrection && !loopState.TransientState.HasResponses);

            // Publish confirmed generated images, releasing newly stored artifacts if archival fails.
            if (!streamState.CorrectiveTurnRequested && streamState.GeneratedImages.Count > 0)
            {
                if (!streamState.ImageCompletionConfirmed)
                {
                    throw new MalformedModelOutputException("Generated images require a successful complete response.");
                }

                var artifacts = _imageArtifacts ?? throw new ModelProviderException("Generated image storage is unavailable.");
                var published = new List<ImageArtifact>();
                string metadata;
                try
                {
                    foreach (var generated in streamState.GeneratedImages)
                    {
                        await using var imageStream = new MemoryStream(generated.Bytes.ToArray(), writable: false);
                        published.Add(await artifacts.StoreImageAsync(imageStream, round.Registration.SessionId, "model-output", generated.ResponseItemId, cancellationToken: cancellationToken));
                    }

                    metadata = JsonSerializer.Serialize(new { generatedImages = published });
                    await ArchiveVisibleMessageAsync(round.Registration.SessionId, round.RunId, ConversationRole.Assistant, metadata, cancellationToken, published);
                }
                catch
                {
                    foreach (var artifact in published)
                    {
                        await artifacts.ReleaseImageAsync(artifact.Id, round.Registration.SessionId, CancellationToken.None);
                    }

                    throw;
                }

                loopState.CommitStandaloneMessage(
                    round.ModelRequest.ToolContinuationRound + 1,
                    new ModelMessage { Role = ModelMessageRole.HostContext, SectionId = "generated-image-artifacts", Content = [new ModelContentPart { Kind = ModelContentPartKind.Json, Content = metadata }] },
                    purgeAfterCorrection: false);
                streamState.TextOutput.AppendLine(metadata);
                await using var artifactOutput = new ModelOutputCoalescer(_events, round.Registration.SessionId, _limits, _outputClock, cancellationToken);
                await artifactOutput.AppendAsync(metadata, cancellationToken);
                streamState.ToolInvoked |= streamState.ImageContinuationRequested;
            }

            if (!streamState.CurrentGroupPurgeAfterCorrection && !loopState.TransientState.HasResponses)
            {
                loopState.PurgeCorrectionGroups();
            }

            if (!streamState.CorrectiveTurnRequested
                && streamState.PendingToolCalls.Count > 0)
            {
                correctiveTurns.Reset();
            }

            streamState.ModelSucceeded = true;
        }
        finally
        {
            if (round.InvocationContext?.ModelVisibleToolSnapshotId is { } refreshed && refreshed != originalToolSnapshot)
            {
                _conversationToolSnapshots?.Release(refreshed);
            }

            if (modelHookBoundary is not null)
            {
                await InvokeAfterModelRequestHookAsync(
                    modelHookBoundary,
                    streamState.ModelSucceeded,
                    streamState.ReportedUsage is not null);
            }

            if (streamState.BudgetUsage.HasStarted && streamState.ReportedUsage is null)
            {
                _sessionUsage?.ObserveMissing(round.Registration.SessionId, round.UsageRequestId);
            }
        }

        return new ConversationRoundOutcome(
            round,
            streamState.TextOutput.ToString(),
            streamState.DeferredDisplay?.ToString(),
            streamState.ToolInvoked,
            preToolSteering,
            textRetainedInToolGroup,
            streamState.FinishReason,
            streamState.PolicyBlocked,
            goalSupersededBeforeTools,
            !streamState.CorrectiveTurnRequested && streamState.FinishReason is ModelFinishReason.Stop or ModelFinishReason.ToolCalls);
    }

    private bool IsPreparedGoalCurrent(ConversationRound round) =>
        round.Registration.IntelligenceOperation != RepositoryIntelligenceOperation.None
        || _sessions.GetValueOrDefault(round.Registration.SessionId)?.GoalRevision == round.GoalRevision;

    private async Task ProcessModelChunkAsync(
        ModelChunk chunk,
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState,
        int maximumModelRounds,
        CorrectiveTurnState correctiveTurns,
        ModelOutputCoalescer output,
        CancellationToken cancellationToken)
    {
        if (chunk.ProviderBusy)
        {
            await output.FlushAsync(cancellationToken);
            await _events.PublishAsync(
                new DiagnosticObserved(round.Registration.SessionId, DateTimeOffset.UtcNow, "ModelProviderBusy", ModelStreamRetry.ProviderBusyMessage),
                cancellationToken);
        }

        if (chunk.Reasoning is not null || chunk.Output is not null || chunk.Usage is not null
            || chunk.ResponseEnvelope is not null || chunk.FinishReason is not null)
        {
            await output.FlushAsync(cancellationToken);
        }

        ProcessUsageChunk(chunk, round, streamState);
        if (chunk.ResponseEnvelope is { } envelope)
        {
            loopState.TransientState.Accept(round.ModelRequest, envelope);
            streamState.HasResponseEnvelope = true;
        }

        if (streamState.CorrectiveTurnRequested)
        {
            return;
        }

        if (chunk.Reasoning is not null)
        {
            loopState.AddRetainedOutputCharacters(chunk.Reasoning.Length);
            foreach (var safe in streamState.DisplayReasoning.Append(chunk.Reasoning))
            {
                await _events.PublishAsync(
                    new ModelReasoningObserved(round.Registration.SessionId, DateTimeOffset.UtcNow, safe),
                    cancellationToken);
            }
        }

        if (chunk.FinishReason is { } finishReason)
        {
            streamState.FinishReason = finishReason;
            streamState.ImageCompletionConfirmed = finishReason is ModelFinishReason.Stop or ModelFinishReason.ToolCalls;
            streamState.ImageContinuationRequested = finishReason == ModelFinishReason.ToolCalls;
        }

        if (chunk.GeneratedImage is { } generated)
        {
            var previous = streamState.GeneratedImages.FirstOrDefault(image => image.ResponseItemId == generated.ResponseItemId);
            if (generated.Bytes.Length is <= 0 or > ImageArtifactLimits.MaximumBytes
                || string.IsNullOrWhiteSpace(generated.ResponseItemId) || generated.ResponseItemId.Length > 256
                || (previous is null && (streamState.GeneratedImages.Count >= ImageArtifactLimits.MaximumCount
                    || streamState.GeneratedImages.Sum(image => (long)image.Bytes.Length) + generated.Bytes.Length > ImageArtifactLimits.MaximumRequestBytes)))
            {
                throw new MalformedModelOutputException("Generated image output exceeds host bounds.");
            }

            if (previous?.Bytes.Span.SequenceEqual(generated.Bytes.Span) == false)
            {
                throw new MalformedModelOutputException("Generated image identity changed within a response.");
            }

            if (previous is null)
            {
                streamState.GeneratedImages.Add(generated with { Bytes = generated.Bytes.ToArray() });
            }
        }

        if (chunk.Text is not null)
        {
            loopState.AddRetainedOutputCharacters(chunk.Text.Length);
            streamState.TextOutput.Append(chunk.Text);
            loopState.AddCurrentAssistantText(chunk.Text);
            foreach (var safe in streamState.DisplayText.Append(chunk.Text))
            {
                await streamState.AppendDisplayAsync(output, safe, cancellationToken);
            }
        }

        if (chunk.Output is not null || chunk.FinishReason is not null)
        {
            await output.FlushAsync(cancellationToken);
        }

        if (chunk.Output is ToolRequestModelOutput tool)
        {
            await ProcessToolRequestAsync(
                tool,
                round,
                loopState,
                streamState,
                maximumModelRounds,
                correctiveTurns,
                cancellationToken);
        }
    }

    private void ProcessUsageChunk(
        ModelChunk chunk,
        ConversationRound round,
        ModelRoundStreamState streamState)
    {
        if (chunk.Usage is null)
        {
            return;
        }

        streamState.ReportedUsage = chunk.Usage;
        _sessionUsage?.Observe(
            round.Registration.SessionId,
            round.UsageRequestId,
            chunk.Usage);
        var usage = streamState.BudgetUsage.Accrue(round.Registration.Budget, chunk.Usage);
        if (usage.IsExhausted)
        {
            throw new BudgetExceededException(
                usage.Reason ?? "Execution budget exhausted.");
        }
    }

    private async Task ProcessToolRequestAsync(
        ToolRequestModelOutput tool,
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState,
        int maximumModelRounds,
        CorrectiveTurnState correctiveTurns,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        loopState.AddRetainedOutputCharacters(tool.ToolName.Length + tool.ArgumentsJson.Length);
        loopState.IncrementRetainedToolCalls();
        if (streamState.HasResponseEnvelope)
        {
            // Correlate the complete native batch before validating or executing any call.
            EnqueueToolRequest(tool, round, loopState, streamState);
            return;
        }

        try
        {
            ModelOutputValidator.ValidateInvocation(tool);
        }
        catch (MalformedInvocationException exception)
        {
            if (!TryAppendDeveloperCorrection(
                round,
                loopState,
                streamState,
                correctiveTurns,
                maximumModelRounds,
                exception.Diagnostic,
                out var attemptNumber))
            {
                throw;
            }

            await PublishModelCorrectionAttemptedAsync(
                round,
                ModelCorrectionCategory.ProviderInvocation,
                attemptNumber,
                correctiveTurns.MaximumTurns,
                exception.Diagnostic.SafeMessage,
                cancellationToken);
            return;
        }

        EnqueueToolRequest(tool, round, loopState, streamState);
    }

    private async Task ValidateReplayToolBatchAsync(
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState,
        int maximumModelRounds,
        CorrectiveTurnState correctiveTurns,
        CancellationToken cancellationToken)
    {
        MalformedInvocationDiagnostic? diagnostic = null;
        foreach (var call in streamState.PendingToolCalls)
        {
            try
            {
                ModelOutputValidator.ValidateInvocation(new ToolRequestModelOutput(call.ToolName, call.ArgumentsJson));
            }
            catch (MalformedInvocationException exception)
            {
                diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                    exception.Diagnostic.Kind,
                    call.Ordinal,
                    call.ToolName,
                    exception.Diagnostic.SafeMessage,
                    streamState.PendingToolCalls.Count);
                break;
            }
        }

        if (diagnostic is not null)
        {
            await AppendToolBatchCorrectionOrThrowAsync(
                round,
                loopState,
                streamState,
                correctiveTurns,
                maximumModelRounds,
                diagnostic,
                cancellationToken);
        }
    }

    private static void EnqueueToolRequest(
        ToolRequestModelOutput tool,
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState)
    {
        var ordinal = streamState.ToolCallOrdinal;
        var toolCallId = CreateNextToolCallId(round.ModelRound, streamState);
        if (streamState.HasResponseEnvelope)
        {
            loopState.TransientState.BindToolCall(
                round.ModelRequest.ToolContinuationRound,
                ordinal,
                toolCallId);
        }

        loopState.AddCurrentToolCall(CreateToolCallMessage(
            toolCallId,
            tool.ToolName,
            tool.ArgumentsJson) with
        { ModelRound = round.ModelRequest.ToolContinuationRound });
        streamState.PendingToolCalls.Add(new PendingModelToolCall(
            ordinal,
            toolCallId,
            tool.ToolName,
            tool.ArgumentsJson));
    }

    private async Task<bool> InvokePendingToolBatchAsync(
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState,
        int maximumModelRounds,
        CorrectiveTurnState correctiveTurns,
        CancellationToken cancellationToken)
    {
        if (streamState.PendingToolCalls.Count == 0)
        {
            return false;
        }

        if (TryCreateConversationPreflightFailure(
            round,
            loopState,
            streamState.PendingToolCalls,
            out var conversationPreflight))
        {
            return await AppendToolBatchCorrectionOrThrowAsync(
                round,
                loopState,
                streamState,
                correctiveTurns,
                maximumModelRounds,
                conversationPreflight,
                cancellationToken);
        }

        if (_toolPipeline is null || round.InvocationContext is null)
        {
            var diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                MalformedInvocationFailureKind.UnavailableTool,
                streamState.PendingToolCalls[0].Ordinal,
                streamState.PendingToolCalls[0].ToolName,
                RequireCorrectiveMessages().GetToolPipelineUnavailableReason(),
                streamState.PendingToolCalls.Count);
            return await AppendToolBatchCorrectionOrThrowAsync(
                round,
                loopState,
                streamState,
                correctiveTurns,
                maximumModelRounds,
                diagnostic,
                cancellationToken);
        }

        var invocationContext = round.InvocationContext with
        {
            ScriptCaller = new ScriptCaller(
                _conversationToolSnapshots,
                loopState.InvokedToolCalls,
                Accepted: id => loopState.SemanticToolAttempted |= SemanticFirstSearchPolicy.IsSemanticInspectionTool(id),
                ReadSources: result => ToolEvidenceAdmission.GetScriptReadSources(result, round.InvocationContext.RepositoryPath)),
        };
        if (invocationContext.ModelContextWindowTokens is { } contextWindow
            && round.ModelRequest.WireEstimate is { } wireEstimate)
        {
            invocationContext = invocationContext with
            {
                ModelRemainingInputBudgetTokens = (int)Math.Clamp(
                    contextWindow - wireEstimate.TotalCapacityTokens,
                    0L,
                    int.MaxValue),
            };
        }

        // Preflight the complete batch before recording accepted calls or executing any tool.
        var requests = streamState.PendingToolCalls
            .Select(call => new ToolBatchRequest(
                call.Ordinal,
                call.ToolCallId,
                new ToolInvocationRequest
                {
                    SessionId = round.Registration.SessionId,
                    RunId = round.RunId,
                    Phase = round.Phase,
                    ToolId = call.ToolName,
                    InvocationKey = streamState.HasResponseEnvelope
                        ? $"native:{round.ModelRequest.ResolvedProfileId}:{round.ModelRequest.ToolContinuationRound}:{loopState.TransientState.GetWireToolCallId(round.ModelRequest.ToolContinuationRound, call.ToolCallId)}"
                        : call.ToolCallId,
                    ArgumentsJson = call.ArgumentsJson,
                    Context = invocationContext,
                }))
            .ToArray();
        var preflight = _toolPipeline.PreflightBatch(requests);
        if (!preflight.Succeeded)
        {
            var diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                preflight.FailedOrdinal,
                preflight.FailedToolId,
                preflight.SafeReason ?? RequireCorrectiveMessages().GetToolBatchPreflightFailedReason(),
                streamState.PendingToolCalls.Count);
            return await AppendToolBatchCorrectionOrThrowAsync(
                round,
                loopState,
                streamState,
                correctiveTurns,
                maximumModelRounds,
                diagnostic,
                cancellationToken);
        }

        var preparation = preflight.Preparation;
        if (preparation is null)
        {
            var diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                failedOrdinal: 0,
                failedToolId: streamState.PendingToolCalls[0].ToolName,
                RequireCorrectiveMessages().GetToolBatchPreparationMissingReason(),
                streamState.PendingToolCalls.Count);
            return await AppendToolBatchCorrectionOrThrowAsync(
                round,
                loopState,
                streamState,
                correctiveTurns,
                maximumModelRounds,
                diagnostic,
                cancellationToken);
        }

        var registrationByOrdinal = streamState.PendingToolCalls
            .Select(call => round.ToolRegistrations
                .Single(item => item.Tool.Definition.Id.Equals(call.ToolName, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        for (var ordinal = 0; ordinal < streamState.PendingToolCalls.Count; ordinal++)
        {
            var call = streamState.PendingToolCalls[ordinal];
            var definition = ToolRuntimePolicy.ApplyCeiling(registrationByOrdinal[ordinal].Tool, round.InvocationContext?.SecurityPolicy).Definition;
            loopState.InvokedToolCalls.TryAdd(definition, call.ArgumentsJson);
            if (SemanticFirstSearchPolicy.IsSemanticInspectionTool(call.ToolName))
            {
                loopState.SemanticToolAttempted = true;
            }
        }

        var intentEpoch = round.Registration.MemoryIntent.Epoch;
        var intentRepository = round.Registration.MemoryRepositoryIdentity;
        using var interaction = new UserInteractionScope(
            round.Registration.RunStopwatch.Stop,
            _ =>
            {
                round.Registration.RunStopwatch.Start();
                return Task.CompletedTask;
            });
        var batchResults = await _toolPipeline.InvokePreparedBatchAsync(preparation, cancellationToken);
        string? pauseReason = null;

        // Historical user pixels can yield during context selection; current attachments and
        // already delivered tool pixels keep their capacity. Each result reserves capacity for the next.
        var reservedImages = round.ModelRequest.Messages.Where(message => message.SectionId != "recent-user")
            .SelectMany(message => message.Content)
            .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image && part.Image is not null)
            .Select(part => part.Image).OfType<ImageArtifact>().ToList();
        foreach (var batchResult in batchResults.OrderBy(item => item.Ordinal))
        {
            var completedCall = streamState.PendingToolCalls[batchResult.Ordinal];
            var completedDefinition = registrationByOrdinal[batchResult.Ordinal].Tool.Definition;
            loopState.InvokedToolCalls.ObserveResult(completedDefinition, completedCall.ArgumentsJson, batchResult.Result);
            var result = ToolEvidenceAdmission.AdmitImages(batchResult.Result, reservedImages);
            if (result.Suspension is not null)
            {
                var questions = _userQuestions ?? throw new InvalidOperationException("Question coordination is unavailable.");
                result = await UserQuestionContinuation.CompleteAsync(
                    _toolPipeline,
                    questions,
                    requests.Single().Invocation,
                    result,
                    token => CreateToolInvocationContextAsync(round.Registration, token),
                    cancellationToken);
            }

            if (round.Registration.UsesMemoryConcepts)
            {
                if (intentRepository == round.Registration.MemoryRepositoryIdentity
                    && round.Registration.MemoryIntent.Observe(intentEpoch, round.ModelRound, result.ToolInvocationId, result.Succeeded, result.Concepts))
                {
                    _logger.LogDebug("Memory intent v1 received a batch with {Count} admitted hints for run {RunId}, epoch {Epoch}, round {Round}, succeeded {Succeeded}, mode {Mode}.", result.Concepts.Count, round.RunId, intentEpoch, round.ModelRound, result.Succeeded, round.Registration.MemoryOptions?.SituationalConceptFilterMode);
                    if (round.Registration.MemoryOptions?.SituationalConceptFilterMode == SituationalConceptFilterMode.Enforce)
                    {
                        loopState.InvalidateFrozenContext();
                    }
                }

                // Shadow observes only baseline retrieval boundaries; it cannot create a new
                // search, change a frozen query, or rewrite provider continuation by itself.
                foreach (var concept in round.Registration.UsesConceptDiscovery ? result.Concepts : [])
                {
                    if (round.Registration.MemoryConcepts.Contains(concept))
                    {
                        continue;
                    }

                    if (round.Registration.MemoryConcepts.Count < Threadsmith.Core.MemoryConcepts.MaximumPerTurn)
                    {
                        round.Registration.MemoryConcepts.Add(concept);
                        round.Registration.ConceptResolutionRetries = 0;
                        loopState.InvalidateFrozenContext();
                    }
                    else if (!round.Registration.ConceptOverflowReported)
                    {
                        round.Registration.ConceptOverflowReported = true;
                        _logger.LogWarning("Additional memory concepts omitted at the per-turn limit of {MaximumConcepts}.", Threadsmith.Core.MemoryConcepts.MaximumPerTurn);
                    }
                }
            }

            var structuredContent = result.ResultJson;
            var content = result.ModelResultContent
                ?? structuredContent
                ?? result.Error
                ?? _prompts.Get(PromptFileNames.ToolToolInvocationCompleted);
            loopState.AddCurrentSource(
                batchResult.CorrelationId,
                ActiveTurnSourceKind.ToolInvocation,
                result.ToolInvocationId.Value.ToString("D"));
            foreach (var source in result.Sources)
            {
                loopState.AddCurrentSource(
                    batchResult.CorrelationId,
                    ActiveTurnSourceKind.ToolProvenance,
                    JsonSerializer.Serialize(source));
                if (result.Succeeded
                    && string.Equals(source.Kind, "file", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(source.Identifier))
                {
                    loopState.AddCurrentFileRead(source.Identifier);
                }
            }

            if (_evidenceStore is not null)
            {
                var evidenceId = await ToolEvidenceAdmission.AdmitEvidenceAsync(
                    _evidenceStore, round.Registration.SessionId, round.RunId, invocationContext.RepositoryPath, result, content, cancellationToken);
                if (_receiptEvidenceStore is not null)
                {
                    round.Registration.ReceiptChecks.CaptureEvidence(result, evidenceId, invocationContext.RepositoryPath, content);
                }

                loopState.AddCurrentSource(
                    batchResult.CorrelationId,
                    ActiveTurnSourceKind.Evidence,
                    evidenceId.Value.ToString("D"));
            }

            if (round.Registration.RoundGoal is not null)
            {
                var failure = result.ActionFailure != default ? result.ActionFailure : result.ErrorClassification;
                streamState.PolicyBlocked |= failure == ToolErrorClassification.PolicyDenied;
                pauseReason ??= failure switch
                {
                    ToolErrorClassification.Timeout or ToolErrorClassification.Cancelled when result.ToolId == "csharp_script" && !result.ScriptDispatched => $"Goal paused: {result.ToolId} ({result.ToolInvocationId.Value}) did not start; no script was dispatched. The goal remains active.",
                    ToolErrorClassification.Timeout or ToolErrorClassification.Cancelled when completedDefinition.SideEffect != ToolSideEffect.ReadOnly => $"Goal paused: the outcome of {result.ToolId} ({result.ToolInvocationId.Value}) is unknown. Inspect its effects before resuming.",
                    ToolErrorClassification.ApprovalDenied or ToolErrorClassification.DirectAuthorizationRequired => $"Goal paused: {result.ToolId} was not authorized. The goal remains active.",
                    _ => null,
                };
            }

            loopState.AddCurrentToolResult(CreateToolResultMessage(
                batchResult.CorrelationId,
                result.ToolId,
                content,
                result.ModelResultContent is null,
                structuredContent,
                round.ModelRequest.ToolContinuationRound,
                !result.Succeeded,
                result.Images));
            if (batchResult.Result.Suspension is { } consumedQuestion && _userQuestions is not null)
            {
                await _userQuestions.ConsumeAsync(consumedQuestion, cancellationToken);
            }
        }

        if (pauseReason is not null)
        {
            throw new InvalidOperationException(pauseReason);
        }

        return true;
    }

    private bool TryCreateConversationPreflightFailure(
        ConversationRound round,
        ConversationLoopState loopState,
        IReadOnlyList<PendingModelToolCall> pendingCalls,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out MalformedInvocationDiagnostic? diagnostic)
    {
        diagnostic = null;
        var availableToolIds = round.ModelTools
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var semanticToolAttempted = loopState.SemanticToolAttempted;
        var sourceEditRequested = false;
        var observedToolCalls = new ToolCallHistory(loopState.InvokedToolCalls);
        foreach (var call in pendingCalls.OrderBy(item => item.Ordinal))
        {
            if (!availableToolIds.Contains(call.ToolName))
            {
                diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                    MalformedInvocationFailureKind.UnavailableTool,
                    call.Ordinal,
                    call.ToolName,
                    RequireCorrectiveMessages().CreateToolUnavailableReason(call.ToolName),
                    pendingCalls.Count);
                return true;
            }

            if (SemanticFirstSearchPolicy.TryCreateCorrection(
                new ToolRequestModelOutput(call.ToolName, call.ArgumentsJson),
                round.InvocationContext,
                semanticToolAttempted,
                round.ModelTools,
                RequireCorrectiveMessages(),
                out var semanticFirstContent))
            {
                diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                    MalformedInvocationFailureKind.PhaseInvalidTool,
                    call.Ordinal,
                    call.ToolName,
                    semanticFirstContent,
                    pendingCalls.Count);
                return true;
            }

            var registration = round.ToolRegistrations.Single(item => item.Tool.Definition.Id.Equals(call.ToolName, StringComparison.OrdinalIgnoreCase));
            var definition = ToolRuntimePolicy.ApplyCeiling(registration.Tool, round.InvocationContext?.SecurityPolicy).Definition;
            if (sourceEditRequested && (definition.SideEffect == ToolSideEffect.ExecutesCode
                || definition.Category is ToolCategory.ProcessExecution or ToolCategory.CodeExecution))
            {
                diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                    MalformedInvocationFailureKind.PhaseInvalidTool,
                    call.Ordinal,
                    call.ToolName,
                    _prompts.Get(PromptFileNames.CorrectionToolBatchSourceEditFeedback),
                    pendingCalls.Count);
                return true;
            }

            sourceEditRequested |= call.ToolName.Equals("edit_source", StringComparison.OrdinalIgnoreCase);
            if (!observedToolCalls.TryAdd(definition, call.ArgumentsJson, out var rejection))
            {
                diagnostic = CorrectiveMessageFactory.CreateToolBatchDiagnostic(
                    MalformedInvocationFailureKind.PhaseInvalidTool,
                    call.Ordinal,
                    call.ToolName,
                    RequireCorrectiveMessages().CreateDuplicateToolInvocationReason(call.ToolName, rejection),
                    pendingCalls.Count);
                return true;
            }

            if (SemanticFirstSearchPolicy.IsSemanticInspectionTool(call.ToolName))
            {
                semanticToolAttempted = true;
            }
        }

        return false;
    }

    private async Task<bool> AppendToolBatchCorrectionOrThrowAsync(
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState,
        CorrectiveTurnState correctiveTurns,
        int maximumModelRounds,
        MalformedInvocationDiagnostic diagnostic,
        CancellationToken cancellationToken)
    {
        var attemptNumber = correctiveTurns.BeginAttemptOrThrow(diagnostic, round.ModelRound, maximumModelRounds);
        var failureSummary = RequireCorrectiveMessages().CreateToolBatchFailureSummary(
            diagnostic.ToolOrdinal,
            diagnostic.ToolName,
            diagnostic.SafeMessage);
        foreach (var call in streamState.PendingToolCalls.OrderBy(item => item.Ordinal))
        {
            var isFailingCall = diagnostic.ToolOrdinal is null || diagnostic.ToolOrdinal == call.Ordinal;
            loopState.AddCurrentToolResult(RequireCorrectiveMessages().CreateRejectedToolResultMessage(
                call.ToolCallId,
                call.ToolName,
                attemptNumber,
                correctiveTurns.MaximumTurns,
                failureSummary,
                isFailingCall) with
            { ModelRound = round.ModelRequest.ToolContinuationRound });
        }

        streamState.MarkCorrectiveTurnRequested();
        await PublishModelCorrectionAttemptedAsync(
            round,
            ModelCorrectionCategory.ToolBatch,
            attemptNumber,
            correctiveTurns.MaximumTurns,
            failureSummary,
            cancellationToken);
        return true;
    }

    private async Task AppendEmptyResponseCorrectionOrThrowAsync(
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState,
        CorrectiveTurnState correctiveTurns,
        int maximumModelRounds,
        CancellationToken cancellationToken)
    {
        const string safeReason = "The model response did not include assistant text or a tool request.";
        if (!TryBeginCorrectiveTurn(correctiveTurns, round.ModelRound, maximumModelRounds, out var attemptNumber))
        {
            throw new MalformedModelOutputException(
                "The model response remained empty after the corrective-turn budget was exhausted.");
        }

        loopState.AbortCurrentGroup();
        streamState.MarkCorrectiveTurnRequested();
        loopState.CommitStandaloneMessage(
            round.ModelRound,
            loopState.PrepareCorrectionMessage(RequireCorrectiveMessages().CreateEmptyResponseDeveloperMessage(
                safeReason,
                attemptNumber,
                correctiveTurns.MaximumTurns)),
            purgeAfterCorrection: true);
        await PublishModelCorrectionAttemptedAsync(
            round,
            ModelCorrectionCategory.EmptyResponse,
            attemptNumber,
            correctiveTurns.MaximumTurns,
            safeReason,
            cancellationToken);
    }

    private async Task PublishModelCorrectionAttemptedAsync(
        ConversationRound round,
        ModelCorrectionCategory category,
        int attemptNumber,
        int maximumAttempts,
        string safeReason,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(safeReason);
        var sanitized = _sanitizer.Sanitize(safeReason);
        var boundedReason = string.IsNullOrWhiteSpace(sanitized)
            ? "The model request was rejected before execution."
            : BoundCorrectionReason(sanitized);
        await _events.PublishAsync(
            new ModelCorrectionAttempted(
                round.Registration.SessionId,
                DateTimeOffset.UtcNow,
                round.RunId,
                category,
                attemptNumber,
                maximumAttempts,
                boundedReason),
            cancellationToken);
    }

    private bool TryAppendDeveloperCorrection(
        ConversationRound round,
        ConversationLoopState loopState,
        ModelRoundStreamState streamState,
        CorrectiveTurnState correctiveTurns,
        int maximumModelRounds,
        MalformedInvocationDiagnostic diagnostic,
        out int attemptNumber)
    {
        if (!TryBeginCorrectiveTurn(correctiveTurns, round.ModelRound, maximumModelRounds, out attemptNumber))
        {
            return false;
        }

        loopState.AbortCurrentGroup();
        streamState.MarkCorrectiveTurnRequested();
        loopState.CommitStandaloneMessage(
            round.ModelRound,
            loopState.PrepareCorrectionMessage(RequireCorrectiveMessages().CreateDeveloperMessage(
                diagnostic,
                attemptNumber,
                correctiveTurns.MaximumTurns)),
            purgeAfterCorrection: true);
        return true;
    }

    private static bool TryBeginCorrectiveTurn(
        CorrectiveTurnState correctiveTurns,
        int modelRound,
        int maximumModelRounds,
        out int attemptNumber)
    {
        if (maximumModelRounds > 0 && modelRound >= maximumModelRounds)
        {
            attemptNumber = 0;
            return false;
        }

        return correctiveTurns.TryBeginAttempt(out attemptNumber);
    }

    private async Task InvokeBeforeModelRequestHookAsync(
        ModelRequestHookBoundary boundary,
        CancellationToken cancellationToken)
    {
        if (_hooks is null)
        {
            return;
        }

        var hookDecision = await _hooks.InvokeAsync(
            HookPoint.BeforeModelRequest,
            boundary.SessionId,
            boundary.RunId,
            boundary.RepositoryIdentity,
            boundary.OperationId,
            boundary.Generation,
            new Dictionary<string, string>
            {
                ["stage"] = boundary.Stage,
                ["workload"] = boundary.WorkloadClass.ToString(),
                ["containsSensitiveData"] = boundary.ContainsSensitiveData.ToString(),
                ["toolCount"] = boundary.ToolCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            cancellationToken: cancellationToken);
        if (hookDecision.Decision == HookDecisionKind.Block)
        {
            throw new UnauthorizedAccessException("A trusted managed lifecycle policy blocked the model request.");
        }
    }

    private async Task InvokeAfterModelRequestHookAsync(
        ModelRequestHookBoundary boundary,
        bool modelSucceeded,
        bool usageReported)
    {
        if (_hooks is null)
        {
            return;
        }

        _ = await _hooks.InvokeAsync(
            HookPoint.AfterModelRequest,
            boundary.SessionId,
            boundary.RunId,
            boundary.RepositoryIdentity,
            boundary.OperationId,
            boundary.Generation,
            new Dictionary<string, string>
            {
                ["stage"] = boundary.Stage,
                ["succeeded"] = modelSucceeded.ToString(),
                ["usageReported"] = usageReported.ToString(),
            },
            cancellationToken: CancellationToken.None);
    }

    private static ContextAssemblyRequest CreateContextAssemblyRequest(
        RunRegistration registration,
        RunId runId,
        RunPhase phase,
        ToolInvocationContext? invocationContext,
        IReadOnlyList<ModelToolDefinition> modelTools,
        IReadOnlyList<ContextToolSchema> toolSchemas,
        SessionModelPreferenceSnapshot? modelPreference,
        ModelProfileId? defaultModelProfileId)
    {
        var repositoryPath = invocationContext?.RepositoryPath ?? Directory.GetCurrentDirectory();

        return new ContextAssemblyRequest
        {
            SessionId = registration.SessionId,
            RunId = runId,
            Phase = phase,
            Task = registration.Task,
            RepositoryPath = repositoryPath,
            WorkingScope = RepositoryWorkingScope.Resolve(
                repositoryPath,
                affectedPaths: null,
                Directory.GetCurrentDirectory()),
            ProhibitedPaths = invocationContext?.ProhibitedPaths ?? [],
            ToolSchemas = toolSchemas,
            RequiredCapabilities = new ModelCapabilitySet
            {
                Streaming = true,
                StructuredOutput = phase != RunPhase.EvidenceCollection,
                ToolCalls = modelTools.Count > 0,
            },
            DefaultModelProfileId = modelPreference?.ProfileId
                ?? defaultModelProfileId,
            CurrentTurnHostContext = registration.CurrentTurnHostContext,
            IntelligenceInstructionResolver = registration.IntelligenceRun is { } intelligence
                ? () => intelligence.Instructions : null,
            CurrentMessageId = registration.CurrentMessageId,
            ConversationModeOverride = registration.ConversationMode,
            ConversationModeSource = "session-state",
        };
    }

    private async Task AssessActiveTurnCompactionAsync(
        RunId runId,
        RunRegistration registration,
        RunPhase phase,
        int modelRound,
        IReadOnlyList<ModelToolDefinition> modelTools,
        SessionModelPreferenceSnapshot? modelPreference,
        ContextAssemblyResult? context,
        ConversationLoopState loopState,
        ToolInvocationContext? invocationContext,
        RoundToolInventory inventory,
        bool includeReasoningText,
        CancellationToken cancellationToken)
    {
        if (context?.Layout is not { } layout)
        {
            return;
        }

        loopState.IncrementAssessmentSequence();
        var outputReserve = _activeTurnCompactionPolicy.ResolveOutputReserve(
            context.ModelResolution?.EffectiveRequestOutputTokenReserve);
        var maximumInputTokens = context.Inspection.TokenBudget;
        var pressureInputBudget = context.ModelResolution is { } selectedResolution
            ? Math.Min(maximumInputTokens, selectedResolution.ContextWindow - outputReserve)
            : maximumInputTokens;
        var configuredPressureTarget = checked(
            (pressureInputBudget * _activeTurnCompactionPolicy.PressureTargetPercent) / 100);
        var pressureTargetTokens = Math.Max(1, configuredPressureTarget);
        var ordinaryProfileId = context.ModelResolution?.ProfileId;
        var candidateProfileId = _activeTurnCompactionProfile?.ProfileId ?? ordinaryProfileId;
        var compactionActivityActive = false;
        var compactionActivityDuration = default(TimeSpan?);
        var compactionActivityProfileId = default(ModelProfileId?);
        var visible = loopState.CreateModelVisibleContinuation();
        ModelStreamRequest? replayOriginalRequest = null;
        var activeTurnRecoveryDefinition = inventory.RecoveryDefinition;
        var hasReceipts = activeTurnRecoveryDefinition is not null && ReceiptEvidenceAuthorization.Select(context.Messages, registration.SessionId, invocationContext?.RepositoryPath).Count > 0;
        ModelStreamRequest PrepareRequest(ModelVisibleContinuation continuation, bool applyCapacityFallback = true)
        {
            var recoveryRequired = continuation.EvidenceReferences.Count > 0 || hasReceipts;
            if (recoveryRequired && activeTurnRecoveryDefinition is null)
            {
                throw new InvalidOperationException("Active-turn receipts require the historical evidence recovery tool.");
            }

            var effectiveTools = inventory.Select(recoveryRequired);
            var messages = continuation.Messages.ToList();
            var envelope = applyCapacityFallback
                ? CreateRequestEnvelope(
                    context,
                    effectiveTools,
                    messages,
                    continuation.FirstNeverDeliveredMessageIndex,
                    preserveReplay: loopState.TransientState.HasResponses)
                : new RequestEnvelope(
                    [.. context.Messages ?? [], .. messages],
                    EstimateCompleteRequest(
                        context,
                        effectiveTools,
                        layout,
                        messages,
                        outputReserve),
                    false);
            var containsSensitiveData = loopState.CompactionSummary is not null
                || loopState.Groups.Any(group => group.Sensitivity == ConversationSensitivity.Sensitive);
            var request = CreateModelStreamRequest(
                runId,
                registration,
                phase,
                modelRound,
                effectiveTools,
                modelPreference,
                context,
                envelope,
                messages,
                loopState.HistoryRewriteGeneration,
                containsSensitiveData,
                includeReasoningText);
            if (replayOriginalRequest is not null && !ReferenceEquals(continuation, visible) && loopState.TransientState.HasResponses)
            {
                request = request with { HistoryRewriteGeneration = loopState.HistoryRewriteGeneration + 1 };
                using var projection = loopState.TransientState.CreateHistoryRewrite(replayOriginalRequest, request);
                var prepared = ModelRequestPreparation.Prepare(_model, request with { TransientState = projection });
                if (applyCapacityFallback && prepared.WireEstimate is { } estimate
                    && (estimate.WireInputTokens > maximumInputTokens
                        || (context.ModelResolution is { } resolution && estimate.TotalCapacityTokens > resolution.ContextWindow)))
                {
                    throw new BudgetExceededException("The compacted request and retained replay exceed the selected model context window.");
                }

                return prepared with { TransientState = null };
            }

            return ModelRequestPreparation.Prepare(_model, request with { TransientState = loopState.TransientState });
        }

        // Measure the unchanged request and its admission cost before selecting a pressure-reduction path.
        var preparedOrdinaryRequest = PrepareRequest(visible, applyCapacityFallback: false);
        replayOriginalRequest = preparedOrdinaryRequest;
        var beforeEstimate = preparedOrdinaryRequest.WireEstimate
            ?? EstimateCompleteRequest(context, modelTools, layout, visible.Messages, outputReserve);
        var preparedOrdinaryAdmissionRequest = preparedOrdinaryRequest;
        try
        {
            preparedOrdinaryAdmissionRequest = PrepareRequest(visible);
        }
        catch (BudgetExceededException)
        {
            // The actual request path reports irreducible context capacity. Preserve the raw
            // admission estimate here so optional compaction can still be assessed first.
        }

        var ordinaryAdmission = ModelRequestAdmissionEstimator.Estimate(
            preparedOrdinaryAdmissionRequest);
        var ordinaryAdmissionStatus = registration.Budget.Check(
            ModelRequestAdmissionEstimator.ToBudgetDimensions(ordinaryAdmission));
        var hasRetentionPressure = loopState.HasRetentionPressure;
        var hasContextPressure = beforeEstimate.WireInputTokens >= pressureTargetTokens || hasRetentionPressure;
        var hasBudgetPressure = ordinaryAdmissionStatus.IsExhausted;
        var pressureReason = (hasContextPressure, hasBudgetPressure) switch
        {
            (true, true) => ActiveTurnCompactionPressureReason.ContextAndExecutionBudget,
            (true, false) => ActiveTurnCompactionPressureReason.Context,
            (false, true) => ActiveTurnCompactionPressureReason.ExecutionBudget,
            _ => ActiveTurnCompactionPressureReason.None,
        };
        var eligibleGroupCount = loopState.GetEligibleGroupCount();

        // Allocation pressure must be able to release many small exchanges even when
        // all of them fit inside the ordinary recent-token window. The cut selector
        // still protects the newest group and every group not yet delivered.
        var effectiveRetentionTargetTokens = hasRetentionPressure ? 1 : _activeTurnCompactionPolicy.RetainedRecentTokens;
        ActiveTurnCompactionAttemptObserver? attemptObserver = null;
        ActiveTurnSourceProjection? deterministicProjection = null;
        var sourceProjectionForSummary = loopState.SourceProjection;
        var sourceProjectionTools =
            sourceProjectionForSummary is null ? null : modelTools;
        BudgetStatus? finalAdmissionStatus = null;

        async Task CompleteActivityAsync(
            ActiveTurnCompactionInspectionStatus status,
            int? afterInputTokens)
        {
            if (!compactionActivityActive || compactionActivityProfileId is not { } activityProfileId)
            {
                return;
            }

            compactionActivityActive = false;
            long? durationMilliseconds = compactionActivityDuration is { } duration
                && duration >= TimeSpan.Zero
                    ? duration.Ticks / TimeSpan.TicksPerMillisecond
                    : null;
            var visibleAfterInputTokens = status is ActiveTurnCompactionInspectionStatus.Completed
                or ActiveTurnCompactionInspectionStatus.DeterministicReduction
                ? afterInputTokens ?? beforeEstimate.WireInputTokens
                : beforeEstimate.WireInputTokens;
            await _events.PublishAsync(
                new ActiveTurnCompactionCompleted(
                    registration.SessionId,
                    DateTimeOffset.UtcNow,
                    runId,
                    activityProfileId,
                    status,
                    beforeEstimate.WireInputTokens,
                    visibleAfterInputTokens,
                    durationMilliseconds),
                CancellationToken.None);
        }

        async Task StartActivityAsync(ModelProfileId activityProfileId)
        {
            if (compactionActivityActive)
            {
                return;
            }

            compactionActivityProfileId = activityProfileId;
            compactionActivityActive = true;
            try
            {
                await _events.PublishAsync(
                    new ActiveTurnCompactionStarted(
                        registration.SessionId,
                        DateTimeOffset.UtcNow,
                        runId,
                        activityProfileId,
                        beforeEstimate.WireInputTokens,
                        pressureTargetTokens),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await CompleteActivityAsync(
                        ActiveTurnCompactionInspectionStatus.Cancelled,
                        afterInputTokens: null);
                }
                catch (Exception completionException)
                {
                    _logger.LogWarning(
                        completionException,
                        "Active-turn compaction activity cleanup failed for cancelled run {RunId}.",
                        runId.Value);
                }

                throw;
            }
            catch
            {
                try
                {
                    await CompleteActivityAsync(
                        ActiveTurnCompactionInspectionStatus.ProviderFailure,
                        afterInputTokens: null);
                }
                catch (Exception completionException)
                {
                    _logger.LogWarning(
                        completionException,
                        "Active-turn compaction activity cleanup failed for run {RunId} after start publication failed.",
                        runId.Value);
                }

                throw;
            }
        }

        async Task RecordAsync(
            ActiveTurnCompactionInspectionStatus status,
            string rationale,
            int compactedGroupCount = 0,
            int? afterInputTokens = null,
            long? compactedFrom = null,
            long? compactedThrough = null)
        {
            try
            {
                if (_contextAssembler is null)
                {
                    return;
                }

                await _contextAssembler.UpdateActiveTurnInspectionAsync(
                    registration.SessionId,
                    runId,
                    new ActiveTurnCompactionInspectionProjection
                    {
                        AssessmentSequence = loopState.AssessmentSequence,
                        Status = status,
                        PressureReason = pressureReason,
                        BudgetPressureDimensions = ordinaryAdmissionStatus.ExhaustedDimensions,
                        CombinedAdmissionTokens = attemptObserver?.LastCombinedAdmission is { } combined
                            ? ModelRequestAdmissionEstimator.ToBudgetDimensions(combined).Tokens
                            : null,
                        CombinedAdmissionCalls = attemptObserver?.LastCombinedAdmission?.Calls,
                        CombinedAdmissionCost = attemptObserver?.LastCombinedAdmission?.Cost,
                        CombinedAdmissionCostIsComplete =
                            attemptObserver?.LastCombinedAdmission?.CostIsComplete == true,
                        CombinedAdmissionWallClock =
                            attemptObserver?.LastCombinedAdmission?.WallClock,
                        CombinedAdmissionWallClockIsComplete =
                            attemptObserver?.LastCombinedAdmission?.WallClockIsComplete == true,
                        CandidateAttemptCount = attemptObserver?.AttemptCount ?? 0,
                        SourceCandidateRangeCount = deterministicProjection?.CandidateRangeCount ?? 0,
                        SourceRemovedRangeCount = deterministicProjection?.RemovedRangeCount ?? 0,
                        SourceRetainedRangeCount = deterministicProjection?.RetainedRangeCount ?? 0,
                        SourceOpaqueResultCount = deterministicProjection?.OpaqueResultCount ?? 0,
                        SourceReclaimedCharacters = deterministicProjection?.ReclaimedCharacters ?? 0,
                        SummaryAvoidedBySourceProjection =
                            status == ActiveTurnCompactionInspectionStatus.DeterministicReduction && (hasContextPressure || hasBudgetPressure),
                        SummaryPreparedInputTokens =
                            attemptObserver?.LastSummaryPreparedInputTokens,
                        SummaryAdmissionOutputTokens =
                            attemptObserver?.LastSummaryAdmission?.OutputTokens,
                        AdmissionRejectedDimensions =
                            finalAdmissionStatus?.ExhaustedDimensions
                            ?? attemptObserver?.LastActualBudgetStatus?.ExhaustedDimensions
                            ?? attemptObserver?.LastAdmissionStatus?.ExhaustedDimensions
                            ?? BudgetExhaustionDimension.None,
                        BeforeInputTokens = beforeEstimate.WireInputTokens,
                        AfterInputTokens = afterInputTokens,
                        MaximumInputTokens = maximumInputTokens,
                        PressureTargetTokens = pressureTargetTokens,
                        OutputReserveTokens = outputReserve,
                        ConfiguredRetentionTargetTokens =
                            _activeTurnCompactionPolicy.RetainedRecentTokens,
                        EffectiveRetentionTargetTokens = effectiveRetentionTargetTokens,
                        EligibleGroupCount = eligibleGroupCount,
                        CompactedGroupCount = compactedGroupCount,
                        RetainedGroupCount = loopState.RawGroupCount,
                        RetainedGroupTokens = loopState.RawGroupTokens,
                        SummaryVersion = loopState.CompactionSummary?.Version ?? 0,
                        PrunedPriorItemCount = 0,
                        HistoryRewriteGeneration = loopState.HistoryRewriteGeneration,
                        SummaryContentHash = loopState.LastCheckpoint?.SummaryContentHash,
                        CandidateProfileId = status == ActiveTurnCompactionInspectionStatus.DeterministicReduction
                            ? ordinaryProfileId?.Value
                            : candidateProfileId?.Value,
                        CompactedFromGroupSequence = compactedFrom,
                        CompactedThroughGroupSequence = compactedThrough,
                        BackoffRoundsRemaining = loopState.BackoffRoundsRemaining,
                        Rationale = rationale,
                    },
                    cancellationToken);
            }
            finally
            {
                await CompleteActivityAsync(status, afterInputTokens);
            }
        }

        if (!_activeTurnCompactionPolicy.Enabled)
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.Disabled,
                "Active-turn continuation compaction is disabled by host composition.");
            return;
        }

        var underPressure = hasContextPressure || hasBudgetPressure;
        if (!hasRetentionPressure && activeTurnRecoveryDefinition is not null
            && invocationContext is not null
            && (underPressure || (loopState.LastGroupSequence >= loopState.NextProactiveSourceScan && loopState.HasPendingSourceEvidence))
            && loopState.BeginSourceProjectionAttempt(string.Join(
                ':',
                loopState.LastGroupSequence,
                loopState.HistoryRewriteGeneration,
                beforeEstimate.WireInputTokens,
                pressureTargetTokens,
                ordinaryAdmissionStatus.ExhaustedDimensions,
                activeTurnRecoveryDefinition.Version,
                invocationContext.WorkspaceId?.Value.ToString("N") ?? "none",
                ordinaryProfileId?.Value.ToString("N") ?? "none",
                context.Layout.StablePrefixDigest,
                context.InstructionBundleDigest ?? "none",
                context.ToolInventoryDigest ?? "none",
                loopState.SourceProjectionInputIdentity,
                loopState.SourceProjectionIdentity ?? "none",
                _activeTurnCompactionPolicy.MinimumSavingsTokens,
                _activeTurnCompactionPolicy.MaximumSourceGroups,
                _activeTurnCompactionPolicy.MaximumInputTokens)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            deterministicProjection = new ActiveTurnSourceProjector(RequirePrompts()).Propose(
                loopState.Groups,
                invocationContext.RepositoryPath,
                invocationContext.WorkspaceId,
                loopState.HistoryRewriteGeneration,
                cancellationToken);
            if (deterministicProjection is not null
                && !string.Equals(
                    deterministicProjection.Identity,
                    loopState.SourceProjectionIdentity,
                    StringComparison.Ordinal))
            {
                var projectedTools = inventory.Select(true);
                var preview = loopState.CreateProjectionPreview(deterministicProjection);
                var preparedProjectedRequest = PrepareRequest(preview, applyCapacityFallback: false);
                var projectedEstimate = preparedProjectedRequest.WireEstimate
                    ?? EstimateCompleteRequest(
                        context,
                        projectedTools,
                        layout,
                        preview.Messages,
                        outputReserve);
                var projectedAdmission = ModelRequestAdmissionEstimator.Estimate(preparedProjectedRequest);
                var projectedAdmissionStatus = registration.Budget.Check(
                    ModelRequestAdmissionEstimator.ToBudgetDimensions(projectedAdmission));
                var savings = beforeEstimate.WireInputTokens - projectedEstimate.WireInputTokens;
                var resolvesContextPressure = !hasContextPressure
                    || projectedEstimate.WireInputTokens < pressureTargetTokens;
                if (savings > 0)
                {
                    sourceProjectionForSummary = deterministicProjection;
                    sourceProjectionTools = projectedTools;
                }

                if (savings > 0 && resolvesContextPressure && !projectedAdmissionStatus.IsExhausted)
                {
                    if (ordinaryProfileId is { } activityProfileId)
                    {
                        await StartActivityAsync(activityProfileId);
                    }

                    using var replayProjection = loopState.TransientState.HasResponses
                        ? loopState.TransientState.CreateHistoryRewrite(preparedOrdinaryRequest, preparedProjectedRequest) : null;
                    _ = loopState.ActivateSourceProjection(deterministicProjection);
                    if (replayProjection is not null)
                    {
                        loopState.TransientState.AdoptHistoryRewrite(replayProjection);
                    }

                    _logger.LogInformation(
                        "Exact active-turn source projection removed {RemovedRanges} ranges for run {RunId}; input estimate changed from {BeforeTokens} to {AfterTokens} tokens including recovery schema overhead.",
                        deterministicProjection.RemovedRangeCount,
                        runId.Value,
                        beforeEstimate.WireInputTokens,
                        projectedEstimate.WireInputTokens);
                    await RecordAsync(
                        ActiveTurnCompactionInspectionStatus.DeterministicReduction,
                        "Exact equal-or-contained source coverage reduced the complete request without a summarizer call.",
                        afterInputTokens: projectedEstimate.WireInputTokens);
                    loopState.NextProactiveSourceScan = 0;
                    return;
                }
            }

            // Amortize an unsuccessful full-history scan over as many new groups as we just assessed.
            loopState.NextProactiveSourceScan = loopState.LastGroupSequence + loopState.RawGroupCount;
        }

        if (!underPressure)
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.BelowPressure,
                "The canonical complete request is below the context target and fits the remaining execution budget.");
            return;
        }

        if (_activeTurnCompactor is null)
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.Disabled,
                "Exact source projection did not resolve pressure and no active-turn summarizer is composed.");
            return;
        }

        if (!hasBudgetPressure && loopState.ConsumeBackoffRound())
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.Backoff,
                "A bounded active-turn candidate failure backoff is in effect.");
            return;
        }

        var eligiblePrefix = ActiveTurnCompactionCutSelector.SelectEligiblePrefix(
            loopState.Groups,
            _activeTurnCompactionPolicy,
            effectiveRetentionTargetTokens);
        if (eligiblePrefix.Count == 0 || context.ModelResolution is not { } ordinaryProfile)
        {
            var noEligiblePrefixRationale = hasBudgetPressure
                ? "The ordinary request does not fit the remaining execution budget, but no complete previously delivered prefix is eligible."
                : "Context pressure was reached, but no complete previously delivered prefix is eligible.";
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.NoEligiblePrefix,
                noEligiblePrefixRationale);
            return;
        }

        var profileId = ordinaryProfile.ProfileId;
        var continuationAdmissions = new Dictionary<int, ActiveTurnContinuationAdmission>();
        ActiveTurnContinuationAdmission ResolveContinuationAdmission(int compactedGroupCount)
        {
            if (!continuationAdmissions.TryGetValue(compactedGroupCount, out var admission))
            {
                admission = EstimatePostSummaryAdmission(
                    loopState,
                    eligiblePrefix,
                    compactedGroupCount,
                    maximumInputTokens,
                    sourceProjectionForSummary,
                    continuation => PrepareRequest(continuation));
                continuationAdmissions.Add(compactedGroupCount, admission);
            }

            return admission;
        }

        var taskContext = ActiveTurnTaskContextProjector.Project(
            registration.Task,
            _activeTurnCompactionPolicy);
        var projectedEligiblePrefixes = new Dictionary<
            int,
            IReadOnlyList<ActiveTurnContinuationGroup>>();
        if (sourceProjectionForSummary is not null && invocationContext is not null)
        {
            var summaryProjector = new ActiveTurnSourceProjector(RequirePrompts());
            for (var groupCount = 1; groupCount <= eligiblePrefix.Count; groupCount++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rawPrefix = eligiblePrefix.Take(groupCount).ToArray();
                var prefixProjection = summaryProjector.Propose(
                    rawPrefix,
                    invocationContext.RepositoryPath,
                    invocationContext.WorkspaceId,
                    loopState.HistoryRewriteGeneration,
                    cancellationToken);
                if (prefixProjection is null)
                {
                    continue;
                }

                projectedEligiblePrefixes.Add(
                    groupCount,
                    rawPrefix.Select(group => prefixProjection.GroupMessages.TryGetValue(
                        group.Sequence,
                        out var projectedMessages)
                            ? group with { Messages = projectedMessages }
                            : group).ToArray());
            }
        }

        var request = new ActiveTurnCompactionRequest
        {
            RunId = runId,
            ProfileId = profileId,
            CandidateProfile = _activeTurnCompactionProfile,
            ProviderInstructions = context.ProviderInstructions,
            ProfileCost = ordinaryProfile.Cost,
            ProfileMaximumOutputTokens = ordinaryProfile.MaximumOutputTokens,
            ProfileEnforcesRequestOutputTokenLimit =
                ordinaryProfile.EnforcesRequestOutputTokenLimit,
            ToolContinuationRound = modelRound - 1,
            FrozenContextIdentity = string.Join(
                '|',
                context.Layout.StablePrefixDigest,
                context.InstructionBundleDigest ?? "none",
                context.ToolInventoryDigest ?? "none"),
            TaskObjective = taskContext.Objective,
            TaskObjectiveWasTruncated = taskContext.ObjectiveWasTruncated,
            AcceptanceIntent = taskContext.AcceptanceIntent,
            OmittedAcceptanceIntentCount = taskContext.OmittedAcceptanceIntentCount,
            PriorSummary = loopState.CompactionSummary,
            EligiblePrefix = eligiblePrefix,
            ProjectedEligiblePrefixes = projectedEligiblePrefixes,
            SelectionConstraints = context.ModelConstraints,
            ContainsSensitiveData = context.ModelConstraints.ContainsSensitiveData
                || eligiblePrefix.Any(group => group.Sensitivity == ConversationSensitivity.Sensitive),
            ProfileContextWindowTokens = ordinaryProfile.ContextWindow,
            ProfileOutputReserveTokens = outputReserve,
            BeforeInputTokens = beforeEstimate.WireInputTokens,
            PressureTargetTokens = pressureTargetTokens,
        };

        attemptObserver = new ActiveTurnCompactionAttemptObserver(
            this,
            registration,
            modelRound,
            registration.RepositoryIdentity,
            ResolveContinuationAdmission);
        await StartActivityAsync(request.CandidateProfile?.ProfileId ?? request.ProfileId);
        ActiveTurnCompactionResult result;
        try
        {
            result = await _activeTurnCompactor.CompactAsync(
                request,
                attemptObserver,
                cancellationToken);
            compactionActivityDuration = result.Duration;
        }
        catch (OperationCanceledException)
        {
            await CompleteActivityAsync(
                ActiveTurnCompactionInspectionStatus.Cancelled,
                afterInputTokens: null);
            throw;
        }
        catch (BudgetExceededException)
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.BudgetAdmissionRejected,
                "Actual summary usage exhausted the execution budget; the original continuation remains active.");
            throw;
        }
        catch
        {
            await CompleteActivityAsync(
                ActiveTurnCompactionInspectionStatus.ProviderFailure,
                afterInputTokens: null);
            throw;
        }

        try
        {
            if (result.Outcome == ActiveTurnCompactionOutcome.Completed
                && result.Summary is { } summary)
            {
                var priorGroupCount = request.PriorSummary?.CoveredGroupSequences.Count ?? 0;
                var compactedGroupCount = summary.CoveredGroupSequences.Count - priorGroupCount;
                if (compactedGroupCount is < 1 || compactedGroupCount > eligiblePrefix.Count)
                {
                    throw new InvalidOperationException(
                        "The active-turn summary does not cover an exact non-empty eligible prefix.");
                }

                var compactedPrefix = eligiblePrefix.Take(compactedGroupCount).ToArray();
                var preview = loopState.CreatePreviewContinuation(
                    summary,
                    compactedGroupCount,
                    sourceProjectionForSummary);
                var canonicalAfterRequest = PrepareRequest(preview, applyCapacityFallback: false);
                var canonicalAfterEstimate = canonicalAfterRequest.WireEstimate
                    ?? EstimateCompleteRequest(
                        context,
                        sourceProjectionTools ?? modelTools,
                        layout,
                        preview.Messages,
                        outputReserve);
                var savings = beforeEstimate.WireInputTokens - canonicalAfterEstimate.WireInputTokens;
                if (savings >= _activeTurnCompactionPolicy.MinimumSavingsTokens)
                {
                    ModelStreamRequest preparedAfterRequest;
                    try
                    {
                        preparedAfterRequest = PrepareRequest(preview);
                    }
                    catch (BudgetExceededException)
                    {
                        loopState.StartFailureBackoff(
                            _activeTurnCompactionPolicy.FailureBackoffRounds);
                        await RecordAsync(
                            ActiveTurnCompactionInspectionStatus.CapacityExceeded,
                            "The validated summary cannot produce a capacity-admissible rebuilt request.",
                            afterInputTokens: canonicalAfterEstimate.WireInputTokens);
                        if (hasBudgetPressure)
                        {
                            throw new BudgetExceededException(
                                ordinaryAdmissionStatus.Reason
                                    ?? "Execution budget cannot admit an ordinary or compacted request.");
                        }

                        return;
                    }

                    var afterEstimate = preparedAfterRequest.WireEstimate
                        ?? throw new InvalidOperationException(
                            "Prepared rebuilt admission requires a wire estimate.");
                    var afterAdmission = ModelRequestAdmissionEstimator.Estimate(preparedAfterRequest);
                    var afterAdmissionStatus = registration.Budget.Check(
                        ModelRequestAdmissionEstimator.ToBudgetDimensions(afterAdmission));
                    if (afterAdmissionStatus.IsExhausted)
                    {
                        finalAdmissionStatus = afterAdmissionStatus;
                        await RecordAsync(
                            ActiveTurnCompactionInspectionStatus.BudgetAdmissionRejected,
                            "The summary completed, but its rebuilt ordinary request no longer fits the remaining execution budget.",
                            afterInputTokens: afterEstimate.WireInputTokens);
                        throw new BudgetExceededException(
                            afterAdmissionStatus.Reason
                                ?? "Execution budget cannot admit the rebuilt ordinary request after active-turn compaction.");
                    }

                    // Activate the exact prefix replacement only after rebuilt capacity and budget admission succeed.
                    var checkpoint = new ActiveTurnCompactionCheckpoint
                    {
                        RunId = runId,
                        SummaryVersion = summary.Version,
                        CompactedFromGroupSequence = compactedPrefix[0].Sequence,
                        CompactedThroughGroupSequence = compactedPrefix[^1].Sequence,
                        Sources = compactedPrefix
                            .SelectMany(group => group.Sources)
                            .Distinct()
                            .ToArray(),
                        FrozenContextIdentity = request.FrozenContextIdentity,
                        BeforeInputTokens = beforeEstimate.WireInputTokens,
                        AfterInputTokens = afterEstimate.WireInputTokens,
                        RetainedGroupCount = loopState.RawGroupCount - compactedGroupCount,
                        RetainedGroupTokens = loopState.RawGroupTokens
                            - compactedPrefix.Sum(group => group.EstimatedTokens),
                        CandidateProfileId = request.CandidateProfile?.ProfileId ?? request.ProfileId,
                        SummaryContentHash = summary.ContentHash,
                        PrunedPriorItemCount = 0,
                        HistoryRewriteGeneration = loopState.HistoryRewriteGeneration + 1,
                        Duration = result.Duration,
                    };
                    using var replayProjection = loopState.TransientState.HasResponses
                        ? loopState.TransientState.CreateHistoryRewrite(preparedOrdinaryRequest, preparedAfterRequest) : null;
                    loopState.ActivateSummary(
                        summary,
                        compactedPrefix,
                        checkpoint,
                        sourceProjectionForSummary);
                    if (replayProjection is not null)
                    {
                        loopState.TransientState.AdoptHistoryRewrite(replayProjection);
                    }

                    _logger.LogInformation(
                        "Active-turn continuation compacted {CompactedGroups} groups for run {RunId}; input estimate changed from {BeforeTokens} to {AfterTokens} tokens at summary version {SummaryVersion}.",
                        compactedGroupCount,
                        runId.Value,
                        beforeEstimate.WireInputTokens,
                        afterEstimate.WireInputTokens,
                        summary.Version);
                    await RecordAsync(
                        ActiveTurnCompactionInspectionStatus.Completed,
                        "An updated summary replaced the exact eligible prefix.",
                        compactedGroupCount,
                        afterEstimate.WireInputTokens,
                        compactedPrefix[0].Sequence,
                        compactedPrefix[^1].Sequence);
                    return;
                }

                loopState.StartFailureBackoff(_activeTurnCompactionPolicy.FailureBackoffRounds);
                await RecordAsync(
                    ActiveTurnCompactionInspectionStatus.InsufficientSavings,
                    "The validated candidate did not reduce the canonical request.",
                    afterInputTokens: canonicalAfterEstimate.WireInputTokens);
                return;
            }

            loopState.StartFailureBackoff(_activeTurnCompactionPolicy.FailureBackoffRounds);
            var status = result.Outcome switch
            {
                ActiveTurnCompactionOutcome.ValidationRejected =>
                    ActiveTurnCompactionInspectionStatus.ValidationRejected,
                ActiveTurnCompactionOutcome.Cancelled => ActiveTurnCompactionInspectionStatus.Cancelled,
                ActiveTurnCompactionOutcome.CapacityExceeded => ActiveTurnCompactionInspectionStatus.CapacityExceeded,
                ActiveTurnCompactionOutcome.AdmissionRejected
                    when attemptObserver.LastContinuationFitsContextCapacity == false =>
                    ActiveTurnCompactionInspectionStatus.CapacityExceeded,
                ActiveTurnCompactionOutcome.AdmissionRejected =>
                    ActiveTurnCompactionInspectionStatus.BudgetAdmissionRejected,
                _ => ActiveTurnCompactionInspectionStatus.ProviderFailure,
            };
            _logger.LogWarning(
                "Active-turn continuation compaction did not activate for run {RunId}: {Outcome} after {ProviderCalls} provider calls.",
                runId.Value,
                result.Outcome,
                result.ProviderCalls);
            await RecordAsync(status, result.Rationale);
            if (result.Outcome == ActiveTurnCompactionOutcome.AdmissionRejected
                && hasBudgetPressure)
            {
                throw new BudgetExceededException(
                    ordinaryAdmissionStatus.Reason
                        ?? "Execution budget cannot admit either the ordinary request or a summary-and-continuation path.");
            }
        }
        catch (OperationCanceledException)
        {
            await CompleteActivityAsync(
                ActiveTurnCompactionInspectionStatus.Cancelled,
                afterInputTokens: null);
            throw;
        }
        catch
        {
            await CompleteActivityAsync(
                ActiveTurnCompactionInspectionStatus.ProviderFailure,
                afterInputTokens: null);
            throw;
        }
    }

    private async Task UpdateFallbackInspectionAsync(
        SessionId sessionId,
        RunId runId,
        ActiveTurnCompactionInspectionStatus status,
        int? afterInputTokens,
        string rationale,
        CancellationToken cancellationToken)
    {
        if (_contextAssembler?.GetInspection(runId)?.ActiveTurnCompaction is not { } activeTurn)
        {
            return;
        }

        await _contextAssembler.UpdateActiveTurnInspectionAsync(
            sessionId,
            runId,
            activeTurn with
            {
                Status = status,
                AfterInputTokens = afterInputTokens,
                Rationale = rationale,
            },
            cancellationToken);
    }

    private static ModelWireEstimate EstimateCompleteRequest(
        ContextAssemblyResult context,
        IReadOnlyList<ModelToolDefinition> modelTools,
        ModelRequestLayout layout,
        IReadOnlyList<ModelMessage> continuationMessages,
        int outputReserveTokens)
    {
        return ModelWireEstimator.Estimate(
            [.. context.Messages ?? [], .. continuationMessages],
            modelTools,
            ToolTransportMode.Native,
            layout.StablePrefixMessageCount,
            outputReserveTokens,
            context.ProviderInstructions);
    }

    private ActiveTurnContinuationAdmission EstimatePostSummaryAdmission(
        ConversationLoopState loopState,
        IReadOnlyList<ActiveTurnContinuationGroup> eligiblePrefix,
        int compactedGroupCount,
        int maximumInputTokens,
        ActiveTurnSourceProjection? sourceProjection,
        Func<ModelVisibleContinuation, ModelStreamRequest> prepareRequest)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(compactedGroupCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(compactedGroupCount, eligiblePrefix.Count);
        var maximumSummary = new string('x', _activeTurnCompactionPolicy.MaximumRenderedSummaryCharacters);
        var preview = loopState.CreatePreviewContinuation(
            new ActiveTurnCompactionSummary
            {
                Version = (loopState.CompactionSummary?.Version ?? 0) + 1,
                ThroughGroupSequence = eligiblePrefix[compactedGroupCount - 1].Sequence,
                CoveredGroupSequences = [],
                Content = maximumSummary,
                FilesRead = [],
                FilesChanged = [],
                ContentHash = "admission-bound",
            },
            compactedGroupCount,
            sourceProjection);
        ModelStreamRequest preparedRequest;
        try
        {
            preparedRequest = prepareRequest(preview);
        }
        catch (BudgetExceededException)
        {
            return new ActiveTurnContinuationAdmission(
                compactedGroupCount,
                new ModelRequestAdmissionEstimate(long.MaxValue, 0, 1),
                FitsContextCapacity: false);
        }

        var preparedEstimate = preparedRequest.WireEstimate
            ?? throw new InvalidOperationException(
                "Prepared continuation admission requires a wire estimate.");
        return new ActiveTurnContinuationAdmission(
            compactedGroupCount,
            ModelRequestAdmissionEstimator.Estimate(preparedRequest),
            preparedEstimate.WireInputTokens <= maximumInputTokens);
    }

    private static int ResolveAdmissionOutputCeiling(
        ModelResolution? resolution,
        int requestedOutputTokens)
    {
        return resolution is { EnforcesRequestOutputTokenLimit: false }
            ? resolution.MaximumOutputTokens
            : requestedOutputTokens;
    }

    private static RequestEnvelope CreateRequestEnvelope(
        ContextAssemblyResult? context,
        IReadOnlyList<ModelToolDefinition> modelTools,
        List<ModelMessage> continuationMessages,
        int? firstNeverDeliveredMessageIndex,
        bool preserveReplay = false)
    {
        IReadOnlyList<ModelMessage> requestMessages =
        [
            .. context?.Messages ?? [],
            .. continuationMessages,
        ];
        var wireEstimate = context?.WireEstimate;
        var emergencyReductionApplied = false;

        if (context?.Layout is { } requestLayout)
        {
            emergencyReductionApplied = !preserveReplay && BoundContinuationMessages(
                continuationMessages,
                context,
                modelTools,
                requestLayout,
                firstNeverDeliveredMessageIndex);
            requestMessages =
            [
                .. context.Messages ?? [],
                .. continuationMessages,
            ];
            wireEstimate = ModelWireEstimator.Estimate(
                requestMessages,
                modelTools,
                ToolTransportMode.Native,
                requestLayout.StablePrefixMessageCount,
                context.ModelResolution?.EffectiveRequestOutputTokenReserve ?? 0,
                context.ProviderInstructions);
            if (preserveReplay && wireEstimate.WireInputTokens > context.Inspection.TokenBudget)
            {
                throw new BudgetExceededException("The retained continuation exceeds the selected input budget; a validated history rewrite is required.");
            }
        }

        return new RequestEnvelope(
            requestMessages,
            wireEstimate,
            emergencyReductionApplied);
    }

    private ToolInvocationContext? AttachVisibleSourceFrontierToInvocationContext(
        ToolInvocationContext? invocationContext,
        IReadOnlyList<ModelMessage> requestMessages,
        long historyRewriteGeneration)
    {
        if (invocationContext is null)
        {
            return null;
        }

        var frontier = ModelVisibleSourceFrontierBuilder.Build(
            requestMessages,
            invocationContext.RepositoryPath,
            invocationContext.WorkspaceId,
            historyRewriteGeneration,
            _limits.MaxSourceFrontierEntries);
        return invocationContext with { VisibleSourceFrontier = frontier };
    }

    private static ToolInvocationContext? AttachModelBudgetToInvocationContext(
        ToolInvocationContext? invocationContext,
        ModelResolution? modelResolution)
    {
        if (invocationContext is null || modelResolution is null)
        {
            return invocationContext;
        }

        var effectiveInputTokens = Math.Max(
            1,
            modelResolution.ContextWindow - modelResolution.EffectiveRequestOutputTokenReserve);
        return invocationContext with
        {
            ModelContextWindowTokens = modelResolution.ContextWindow,
            ModelRequestOutputReserveTokens = modelResolution.EffectiveRequestOutputTokenReserve,
            ModelEffectiveInputBudgetTokens = effectiveInputTokens,
        };
    }

    private static ModelStreamRequest CreateModelStreamRequest(
        RunId runId,
        RunRegistration registration,
        RunPhase phase,
        int modelRound,
        IReadOnlyList<ModelToolDefinition> modelTools,
        SessionModelPreferenceSnapshot? modelPreference,
        ContextAssemblyResult? context,
        RequestEnvelope requestEnvelope,
        IReadOnlyList<ModelMessage> continuationMessages,
        long historyRewriteGeneration,
        bool continuationContainsSensitiveData,
        bool includeReasoningText)
    {
        var constraints = (context?.ModelConstraints ?? new ModelSelectionConstraints()) with
        {
            ContainsSensitiveData = context?.ModelConstraints.ContainsSensitiveData == true || continuationContainsSensitiveData,
        };
        return new ModelStreamRequest
        {
            RunId = runId,
            CacheAffinityId = registration.SessionId.Value,
            StopOnUnconfirmedToolStream = registration.RoundGoal is not null,
            ImageSessionId = registration.SessionId,
            MemorySubmission = context?.RepositoryMemoryInclusions is { Count: > 0 } inclusions && registration.RepositoryIdentity is { } repositoryPath
                ? new RepositoryMemorySubmission(registration.SessionId, RepositoryIdentity.Create(repositoryPath), inclusions)
                {
                    Items = context.Inspection.RepositoryMemoryItems.Where(item => item.Included
                        && inclusions.Contains(new(item.Id, item.Revision))).ToArray(),
                }
                : null,
            Input = RenderLegacyContinuation(
                context?.ModelInput ?? registration.Task.Intent,
                continuationMessages),
            Seed = 42,
            ToolContinuationRound = modelRound - 1,
            HistoryRewriteGeneration = historyRewriteGeneration,
            WorkloadClass = context?.WorkloadClass ?? WorkloadClass.General,
            ContainsSensitiveData = constraints.ContainsSensitiveData,
            RequiredCapabilities = context?.RequiredCapabilities
                ?? new ModelCapabilitySet
                {
                    Streaming = true,
                    StructuredOutput = phase != RunPhase.EvidenceCollection,
                    ToolCalls = modelTools.Count > 0,
                },
            SelectionConstraints = constraints,
            ResolvedProfileId = context?.ModelResolution?.ProfileId,
            ReasoningLevel = ResolveRequestReasoning(
                modelPreference,
                context?.ModelResolution),
            Tools = modelTools,
            AllowMultipleToolCalls = phase == RunPhase.EvidenceCollection,
            Messages = requestEnvelope.Messages,
            Layout = context?.Layout,
            ToolTransportMode = ToolTransportMode.Native,
            WireEstimate = requestEnvelope.WireEstimate,
            ProviderInstructions = context?.ProviderInstructions,
            MaximumOutputTokens = context?.ModelResolution?.EffectiveRequestOutputTokenReserve,
            AdmissionCost = context?.ModelResolution?.Cost,
            AdmissionOutputTokenCeiling = context?.ModelResolution is { } resolution
                ? ResolveAdmissionOutputCeiling(
                    resolution,
                    resolution.EffectiveRequestOutputTokenReserve)
                : null,
            AdmissionContextWindowTokens = context?.ModelResolution?.ContextWindow,
            IncludeReasoningText = includeReasoningText,
        };
    }

    private static string BoundCorrectionReason(string value)
    {
        var normalized = value.ReplaceLineEndings(" ");
        return new string([.. normalized.Take(512).Select(character => char.IsControl(character) ? ' ' : character)]).Trim();
    }

    private static string CreateNextToolCallId(int modelRound, ModelRoundStreamState streamState)
    {
        streamState.ToolCallOrdinal++;
        return $"host-tool-{modelRound.ToString(System.Globalization.CultureInfo.InvariantCulture)}-"
            + streamState.ToolCallOrdinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed record ConversationRound(
        RunId RunId,
        RunRegistration Registration,
        RunPhase Phase,
        ToolInvocationContext? InvocationContext,
        int ModelRound,
        IReadOnlyList<ModelToolDefinition> ModelTools,
        ContextAssemblyResult? Context,
        ModelRequestUsageId UsageRequestId,
        ModelStreamRequest ModelRequest,
        long DeliveredThroughGroupSequence,
        long? GoalRevision)
    {
        public IReadOnlyList<ToolRegistration> ToolRegistrations { get; init; } = [];
    }

    private sealed record ConversationRoundOutcome(
        ConversationRound DispatchedRound,
        string TextOutput,
        string? DeferredDisplay,
        bool ToolInvoked,
        IReadOnlyList<RunSteeringMessage> PreToolSteering,
        bool TextRetainedInToolGroup,
        ModelFinishReason? FinishReason,
        bool PolicyBlocked,
        bool GoalSupersededBeforeTools,
        bool AcceptedWorkReply);

    private sealed record RequestEnvelope(
        IReadOnlyList<ModelMessage> Messages,
        ModelWireEstimate? WireEstimate,
        bool EmergencyReductionApplied);

    private sealed record ModelVisibleContinuation(
        List<ModelMessage> Messages,
        int? FirstNeverDeliveredMessageIndex,
        IReadOnlyList<ActiveTurnEvidenceReference> EvidenceReferences);

    private sealed record ModelRequestHookBoundary(
        SessionId SessionId,
        RunId RunId,
        string? RepositoryIdentity,
        Guid OperationId,
        int Generation,
        string Stage,
        WorkloadClass WorkloadClass,
        bool ContainsSensitiveData,
        int ToolCount);

    private sealed record PendingActiveTurnSource(
        string ToolCallId,
        ActiveTurnSourceKind Kind,
        string Id);

    private sealed record PendingModelToolCall(
        int Ordinal,
        string ToolCallId,
        string ToolName,
        string ArgumentsJson);

    private sealed class ActiveTurnCompactionAttemptObserver : IActiveTurnCompactionAttemptObserver
    {
        private readonly SessionApplication _owner;
        private readonly RunRegistration _registration;
        private readonly int _modelRound;
        private readonly string? _repositoryIdentity;
        private readonly Func<int, ActiveTurnContinuationAdmission> _continuationAdmissionProvider;

        public ModelRequestAdmissionEstimate? LastCombinedAdmission { get; private set; }

        public BudgetStatus? LastAdmissionStatus { get; private set; }

        public BudgetStatus? LastActualBudgetStatus { get; private set; }

        public bool? LastContinuationFitsContextCapacity { get; private set; }

        public int AttemptCount { get; private set; }

        public int? LastSummaryPreparedInputTokens { get; private set; }

        public ModelRequestAdmissionEstimate? LastSummaryAdmission { get; private set; }

        public ActiveTurnCompactionAttemptObserver(
            SessionApplication owner,
            RunRegistration registration,
            int modelRound,
            string? repositoryIdentity,
            Func<int, ActiveTurnContinuationAdmission> continuationAdmissionProvider)
        {
            _owner = owner;
            _registration = registration;
            _modelRound = modelRound;
            _repositoryIdentity = repositoryIdentity;
            _continuationAdmissionProvider = continuationAdmissionProvider;
        }

        public async Task BeforeProviderCallAsync(
            ActiveTurnCompactionRequest request,
            int attempt,
            Guid invocationId,
            CancellationToken cancellationToken = default)
        {
            CheckRunWallClockBudget(_registration);
            await _owner.InvokeBeforeModelRequestHookAsync(
                CreateBoundary(request, attempt, invocationId),
                cancellationToken);
            CheckRunWallClockBudget(_registration);
        }

        public Task<bool> TryBeforeProviderCallAsync(
            ActiveTurnCompactionRequest request,
            int attempt,
            Guid invocationId,
            IActiveTurnCompactionCandidateAttempt candidateAttempt,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(candidateAttempt);
            cancellationToken.ThrowIfCancellationRequested();
            var admissionEstimate = candidateAttempt.AdmissionEstimate;
            var continuationAdmission = _continuationAdmissionProvider(
                candidateAttempt.SelectedGroupCount);
            var continuation = continuationAdmission.Estimate;
            var combined = ModelRequestAdmissionEstimator.Combine(
                admissionEstimate,
                continuation);
            var status = _registration.Budget.Check(
                ModelRequestAdmissionEstimator.ToBudgetDimensions(combined));
            LastCombinedAdmission = combined;
            LastAdmissionStatus = status;
            LastContinuationFitsContextCapacity = continuationAdmission.FitsContextCapacity;
            LastSummaryAdmission = admissionEstimate;
            LastSummaryPreparedInputTokens = candidateAttempt.PreparedRequest?.WireEstimate?.WireInputTokens;
            AttemptCount = attempt;
            if (!continuationAdmission.FitsContextCapacity
                || status.IsExhausted)
            {
                return Task.FromResult(false);
            }

            return InvokeAsync();

            async Task<bool> InvokeAsync()
            {
                if (_owner._sessionUsage is { } sessionUsage
                    && candidateAttempt.PreparedRequest is { } preparedRequest)
                {
                    var usageRequestId = new ModelRequestUsageId(
                        request.RunId,
                        "active-turn-compaction",
                        _modelRound - 1,
                        invocationId);
                    var observedRequest = sessionUsage.ObservePreparedRequest(
                        _registration.SessionId,
                        usageRequestId,
                        preparedRequest,
                        ResolveCandidateContextWindow(request));
                    candidateAttempt.SetSubmissionObserver(observedRequest.SubmissionObserver);
                }

                await BeforeProviderCallAsync(
                    request,
                    attempt,
                    invocationId,
                    cancellationToken);
                return true;
            }
        }

        public async Task AfterProviderCallAsync(
            ActiveTurnCompactionRequest request,
            int attempt,
            Guid invocationId,
            ActiveTurnCompactionAttemptOutcome outcome,
            ModelUsage? usage,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
        {
            try
            {
                await _owner.InvokeAfterModelRequestHookAsync(
                    CreateBoundary(request, attempt, invocationId),
                    outcome == ActiveTurnCompactionAttemptOutcome.Completed,
                    usage is not null);
            }
            finally
            {
                var usageRequestId = new ModelRequestUsageId(
                    request.RunId,
                    "active-turn-compaction",
                    _modelRound - 1,
                    invocationId);
                if (usage is null)
                {
                    _owner._sessionUsage?.ObserveMissing(
                        _registration.SessionId,
                        usageRequestId);
                }
                else
                {
                    _owner._sessionUsage?.Observe(
                        _registration.SessionId,
                        usageRequestId,
                        usage);
                }

                var budgetUsage = _registration.Budget.Accrue(new BudgetDimensions(
                    ModelRequestAdmissionEstimator.SaturatingTokenTotal(
                        usage?.InputTokens ?? 0,
                        usage?.OutputTokens ?? 0),
                    1,
                    duration,
                    usage?.BudgetCost ?? 0));
                LastActualBudgetStatus = budgetUsage;
                _registration.ModelRequestWallClockAccrued += duration;
                if (budgetUsage.IsExhausted
                    && outcome != ActiveTurnCompactionAttemptOutcome.Cancelled)
                {
                    throw new BudgetExceededException(
                        budgetUsage.Reason
                            ?? "Execution budget exhausted during active-turn compaction.");
                }
            }
        }

        private static int ResolveCandidateContextWindow(ActiveTurnCompactionRequest request)
        {
            return request.CandidateProfile?.ContextWindowTokens
                ?? request.ProfileContextWindowTokens;
        }

        private ModelRequestHookBoundary CreateBoundary(
            ActiveTurnCompactionRequest request,
            int attempt,
            Guid invocationId)
        {
            var workloadClass = request.CandidateProfile is null
                ? WorkloadClass.General
                : WorkloadClass.Summary;
            return new ModelRequestHookBoundary(
                _registration.SessionId,
                request.RunId,
                _repositoryIdentity,
                invocationId,
                attempt - 1,
                "active-turn-compaction",
                workloadClass,
                request.ContainsSensitiveData,
                0);
        }
    }

    private sealed class ConversationLoopState : IDisposable
    {
        private readonly int _maximumRetainedToolCalls;
        private readonly List<ModelMessage> _currentCalls = [];
        private readonly List<ModelMessage> _currentAssistantMessages = [];
        private readonly StringBuilder _currentAssistantText = new();
        private readonly Dictionary<string, ModelMessage> _currentResults =
            new(StringComparer.Ordinal);

        private readonly List<ActiveTurnContinuationGroup> _groups = [];
        private readonly List<(long Sequence, ModelMessage Message)> _goalTransitions = [];
        private readonly HashSet<EvidenceId> _summarizedEvidenceIds = [];
        private readonly int _maximumSourcesPerGroup;
        private readonly IPromptLoader _prompts;
        private readonly List<string> _pendingFilesRead = [];
        private readonly HashSet<long> _purgeableGroupSequences = [];
        private readonly List<PendingActiveTurnSource> _pendingSources = [];
        private IReadOnlyList<ModelMessage> _summarizedGoalMessages = [];
        private int _currentModelRound;
        private ActiveTurnSourceProjection? _sourceProjection;
        private string? _sourceProjectionAttemptIdentity;
        private int _retainedOutputCharacters;
        private int _retainedToolCalls;
        private long _nextGroupSequence = 1;

        private ContextAssemblyResult? _contextBeforeRefresh;
        private string _memoryContextText = string.Empty;

        public ConversationLoopState(
            int maximumOutputCharacters,
            int maximumSourcesPerGroup,
            IPromptLoader prompts,
            int maximumRetainedToolCalls)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maximumRetainedToolCalls);
            _maximumRetainedToolCalls = maximumRetainedToolCalls;
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSourcesPerGroup);
            ArgumentNullException.ThrowIfNull(prompts);
            MaximumOutputCharacters = maximumOutputCharacters;
            _maximumSourcesPerGroup = maximumSourcesPerGroup;
            _prompts = prompts;
        }

        public bool HasPendingSourceEvidence { get; private set; }

        public long NextProactiveSourceScan { get; set; }

        public int AssessmentSequence { get; private set; }

        public int BackoffRoundsRemaining { get; private set; }

        public ActiveTurnCompactionSummary? CompactionSummary { get; private set; }

        public ActiveTurnCompactionCheckpoint? LastCheckpoint { get; private set; }

        public ContextAssemblyResult? FrozenContext { get; set; }

        public ContextAssemblyResult? RetainedContext => FrozenContext ?? _contextBeforeRefresh;

        public bool RequiresChronologicalCorrections { get; set; }

        public ModelMessage PrepareCorrectionMessage(ModelMessage message)
        {
            return RequiresChronologicalCorrections
                ? message with { Role = ModelMessageRole.User }
                : message;
        }

        public void InvalidateFrozenContext()
        {
            if (TransientState.HasResponses)
            {
                _contextBeforeRefresh ??= FrozenContext;
            }
            else if (FrozenContext is not null)
            {
                HistoryRewriteGeneration++;
            }

            FrozenContext = null;
        }

        public ContextAssemblyResult RefreshContext(ContextAssemblyResult refreshed, int modelRound)
        {
            var previous = _contextBeforeRefresh;
            _contextBeforeRefresh = null;
            var memoryMessages = refreshed.Messages?.Where(message => message.SectionId == "repository-memory").ToArray() ?? [];
            var memoryText = string.Join("\n", memoryMessages.Select(message => message.GetModelVisibleContent()));
            if (previous is null || !TransientState.HasResponses)
            {
                _memoryContextText = memoryText;
                return refreshed;
            }

            // Only the host-owned intelligence suffix can change instruction eligibility mid-turn.
            // Repository/provider authority changes still require a new turn.
            var intelligenceSuffix = Environment.NewLine + _prompts.Get(PromptFileNames.SystemRepositoryIntelligenceGuidance);
            var oldInstructions = Instructions(previous);
            var newInstructions = Instructions(refreshed);
            if (!oldInstructions.SequenceEqual(newInstructions)
                || previous.InstructionBundleDigest != refreshed.InstructionBundleDigest
                || previous.ProviderInstructions != refreshed.ProviderInstructions
                || previous.ModelResolution?.ProfileId != refreshed.ModelResolution?.ProfileId)
            {
                throw new ModelProviderException("Context refresh changed active continuation authority; start a fresh turn.");
            }

            var previousIntelligence = HasIntelligenceGuidance(previous);
            var refreshedIntelligence = HasIntelligenceGuidance(refreshed);

            // A recall lookup is not itself a history rewrite. Preserve the delivered prefix and
            // private responses when guidance and the selected memory snapshot are unchanged.
            var intelligenceAffected = previousIntelligence != refreshedIntelligence
                || ((previousIntelligence || refreshedIntelligence)
                    && (!string.Equals(_memoryContextText, memoryText, StringComparison.Ordinal)
                        || !(previous.RepositoryMemoryInclusions ?? []).SequenceEqual(refreshed.RepositoryMemoryInclusions ?? [])));
            if (!intelligenceAffected)
            {
                if (!string.Equals(_memoryContextText, memoryText, StringComparison.Ordinal))
                {
                    var message = new ModelMessage
                    {
                        Role = ModelMessageRole.HostContext,
                        SectionId = "repository-memory",
                        Content =
                        [
                            new ModelContentPart
                            {
                                Content = _prompts.Render(
                                    PromptFileNames.ContextRepositoryMemoryRefresh,
                                    new Dictionary<string, string>(StringComparer.Ordinal) { ["Text"] = memoryText }),
                            },
                        ],
                        Sources = [.. memoryMessages.SelectMany(item => item.Sources)],
                    };
                    CommitStandaloneMessage(modelRound, message, purgeAfterCorrection: false);
                    _memoryContextText = memoryText;
                }

                return previous with
                {
                    RepositoryMemoryInclusions = refreshed.RepositoryMemoryInclusions,
                    MemoryConceptResolutionPending = refreshed.MemoryConceptResolutionPending,
                    Inspection = refreshed.Inspection,
                    ModelConstraints = previous.ModelConstraints with
                    {
                        ContainsSensitiveData = previous.ModelConstraints.ContainsSensitiveData || refreshed.ModelConstraints.ContainsSensitiveData,
                    },
                };
            }

            _memoryContextText = memoryText;

            // Completed exchanges become ordinary historical messages for every provider mapper.
            // Replay-only round markers must not survive revocation of private provider responses.
            // Reuse the history-rewrite fence so provider continuation cannot retain revoked memories
            // or enabled-only guidance in an earlier delivered prefix. Completed tool groups survive.
            ReleaseCompletedReplay();
            return refreshed;

            bool HasIntelligenceGuidance(ContextAssemblyResult context) =>
                (context.Messages ?? []).Any(message => message.SectionId == "host-policy"
                    && message.GetModelVisibleContent().EndsWith(intelligenceSuffix, StringComparison.Ordinal));

            IEnumerable<(ModelMessageRole Role, string SectionId, string Content)> Instructions(ContextAssemblyResult context) =>
                (context.Messages ?? []).Where(message => message.Role is ModelMessageRole.System or ModelMessageRole.Developer)
                    .Select(message =>
                    {
                        var content = message.GetModelVisibleContent();
                        if (message.SectionId == "host-policy" && content.EndsWith(intelligenceSuffix, StringComparison.Ordinal))
                        {
                            content = content[..^intelligenceSuffix.Length];
                        }

                        return (message.Role, message.SectionId, content);
                    });
        }

        public IReadOnlyList<ActiveTurnContinuationGroup> Groups => _groups;

        public IReadOnlyList<EvidenceId> RepresentedEvidenceIds =>
            _summarizedEvidenceIds.Concat(GetEvidenceIds(_groups)).Distinct().ToArray();

        public long HistoryRewriteGeneration { get; private set; }

        public IReadOnlyList<ActiveTurnEvidenceReference> ActiveTurnEvidenceReferences =>
            _sourceProjection?.EvidenceReferences ?? [];

        public string? SourceProjectionIdentity => _sourceProjection?.Identity;

        public ActiveTurnSourceProjection? SourceProjection => _sourceProjection;

        public string SourceProjectionInputIdentity
        {
            get
            {
                var identity = string.Join(
                    '|',
                    _groups.Select(group => string.Join(
                        ':',
                        group.Sequence,
                        group.WasDeliveredVerbatim,
                        string.Join(',', group.Results.Select(result => string.Join(
                            '/',
                            result.ToolCallId,
                            result.ToolInvocationId?.Value.ToString("N") ?? "none",
                            result.EvidenceId?.Value.ToString("N") ?? "none"))))));
                return Convert.ToHexStringLower(
                    System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            }
        }

        public ModelRequestTransientState TransientState { get; } = new();

        public ModelProfileId? GoalPromptProfileId { get; set; }

        public int GoalContextRound { get; set; }

        public ToolCallHistory InvokedToolCalls { get; } = new();

        public long LastGroupSequence => _nextGroupSequence - 1;

        public int MaximumOutputCharacters { get; }

        public int RawGroupCount => _groups.Count;

        public int RawGroupTokens => _groups.Sum(group => group.EstimatedTokens);

        public bool HasRetentionPressure => (_maximumRetainedToolCalls > 0 && _retainedToolCalls >= _maximumRetainedToolCalls * 3L / 4)
            || (MaximumOutputCharacters > 0 && _retainedOutputCharacters >= MaximumOutputCharacters * 3L / 4);

        public bool SemanticToolAttempted { get; set; }

        public void ReleaseCompletedReplay()
        {
            if (!TransientState.HasResponses)
            {
                return;
            }

            for (var index = 0; index < _groups.Count; index++)
            {
                _groups[index] = _groups[index] with
                {
                    Messages = _groups[index].Messages.Select(message => message with { ModelRound = null }).ToArray(),
                };
            }

            _sourceProjection = null;
            TransientState.Clear();
            HistoryRewriteGeneration++;
        }

        public void ActivateSummary(
            ActiveTurnCompactionSummary summary,
            IReadOnlyList<ActiveTurnContinuationGroup> compactedPrefix,
            ActiveTurnCompactionCheckpoint checkpoint,
            ActiveTurnSourceProjection? sourceProjection = null)
        {
            ArgumentNullException.ThrowIfNull(summary);
            ArgumentNullException.ThrowIfNull(compactedPrefix);
            ArgumentNullException.ThrowIfNull(checkpoint);
            if (compactedPrefix.Count == 0
                || compactedPrefix.Count > _groups.Count
                || !_groups.Take(compactedPrefix.Count).SequenceEqual(compactedPrefix))
            {
                throw new InvalidOperationException(
                    "Only the exact oldest complete active-turn prefix can be activated.");
            }

            if (checkpoint.HistoryRewriteGeneration != HistoryRewriteGeneration + 1
                || checkpoint.SummaryVersion != summary.Version
                || !string.Equals(
                    checkpoint.SummaryContentHash,
                    summary.ContentHash,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The active-turn checkpoint does not match the atomic history rewrite.");
            }

            var effectiveSourceProjection = sourceProjection ?? _sourceProjection;
            _summarizedEvidenceIds.UnionWith(GetEvidenceIds(compactedPrefix));
            var throughSequence = compactedPrefix[^1].Sequence;
            _summarizedGoalMessages = GoalMessagesThrough(throughSequence);
            _goalTransitions.RemoveAll(transition => transition.Sequence <= throughSequence);
            _groups.RemoveRange(0, compactedPrefix.Count);

            // These bounds protect retained streaming allocations, not lifetime work. Compaction
            // has discarded the old exchanges; account only for model output still retained.
            var retainedMessages = _groups.SelectMany(group => group.Messages).Where(message => message.Role == ModelMessageRole.Assistant).ToArray();
            _retainedToolCalls = retainedMessages.Count(message => message.ToolCallId is not null);
            _retainedOutputCharacters = retainedMessages.Sum(message => message.GetModelVisibleContentLength() + (message.ToolName?.Length ?? 0));
            _sourceProjection = effectiveSourceProjection?.RetainGroups(
                _groups.Select(group => group.Sequence).ToHashSet());
            CompactionSummary = summary;
            LastCheckpoint = checkpoint;
            HistoryRewriteGeneration = checkpoint.HistoryRewriteGeneration;
            BackoffRoundsRemaining = 0;
        }

        public void AddCurrentToolCall(ModelMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (message.Role != ModelMessageRole.Assistant
                || string.IsNullOrWhiteSpace(message.ToolCallId)
                || _currentCalls.Any(call => string.Equals(
                    call.ToolCallId,
                    message.ToolCallId,
                    StringComparison.Ordinal)))
            {
                throw new MalformedModelOutputException(
                    "An active-turn group contains an invalid or duplicate assistant tool call.");
            }

            FlushCurrentAssistantText();
            _currentCalls.Add(message);
            _currentAssistantMessages.Add(message);
        }

        public void AddCurrentAssistantText(string text)
        {
            _currentAssistantText.Append(text);
        }

        public void AddCurrentToolResult(ModelMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (message.Role != ModelMessageRole.Tool
                || string.IsNullOrWhiteSpace(message.ToolCallId)
                || !_currentResults.TryAdd(message.ToolCallId, message))
            {
                throw new MalformedModelOutputException(
                    "An active-turn group contains an invalid or duplicate tool result.");
            }
        }

        public void AddCurrentSource(
            string toolCallId,
            ActiveTurnSourceKind kind,
            string id)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(toolCallId);
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (_pendingSources.Count < _maximumSourcesPerGroup)
            {
                _pendingSources.Add(new PendingActiveTurnSource(toolCallId, kind, id));
            }
        }

        public void AddCurrentFileRead(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (_pendingFilesRead.Count < _maximumSourcesPerGroup
                && !_pendingFilesRead.Contains(path, StringComparer.Ordinal))
            {
                _pendingFilesRead.Add(path);
            }
        }

        public void AddRetainedOutputCharacters(int additionalCharacters)
        {
            SessionApplication.AddRetainedOutputCharacters(
                additionalCharacters,
                MaximumOutputCharacters,
                ref _retainedOutputCharacters);
        }

        public void AbortCurrentGroup()
        {
            _currentCalls.Clear();
            _currentAssistantMessages.Clear();
            _currentAssistantText.Clear();
            _currentResults.Clear();
            _pendingSources.Clear();
            _pendingFilesRead.Clear();
        }

        public void BeginCurrentGroup(int modelRound)
        {
            if (_currentCalls.Count > 0
                || _currentAssistantMessages.Count > 0
                || _currentAssistantText.Length > 0
                || _currentResults.Count > 0
                || _pendingSources.Count > 0
                || _pendingFilesRead.Count > 0)
            {
                throw new InvalidOperationException(
                    "The prior active-turn tool group was not completed atomically.");
            }

            _currentModelRound = modelRound;
        }

        public bool CommitCurrentGroup(int modelRound, bool purgeAfterCorrection = false)
        {
            if (_currentCalls.Count == 0)
            {
                if (_currentResults.Count > 0
                    || _pendingSources.Count > 0
                    || _pendingFilesRead.Count > 0)
                {
                    throw new MalformedModelOutputException(
                        "The active-turn group contains result state without assistant tool calls.");
                }

                // Text-only responses use the existing final-response or standalone continuation path.
                _currentAssistantMessages.Clear();
                _currentAssistantText.Clear();
                return false;
            }

            if (_currentCalls.Count != _currentResults.Count)
            {
                throw new MalformedModelOutputException(
                    "The active-turn group contains an orphaned assistant call or tool result.");
            }

            // Correlate every result in call order before constructing and retaining the complete group.
            var results = new ModelMessage[_currentCalls.Count];
            for (var index = 0; index < _currentCalls.Count; index++)
            {
                var call = _currentCalls[index];
                var toolCallId = call.ToolCallId ?? throw new UnreachableException();
                if (!_currentResults.TryGetValue(toolCallId, out var result)
                    || !string.Equals(call.ToolName, result.ToolName, StringComparison.Ordinal))
                {
                    throw new MalformedModelOutputException(
                        "The active-turn group contains a mismatched assistant call and tool result.");
                }

                results[index] = result;
            }

            var sequence = _nextGroupSequence++;
            var sources = new List<ActiveTurnSourceReference>
            {
                new(
                    ActiveTurnSourceKind.Group,
                    sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    sequence),
            };
            sources.AddRange(_currentCalls.Select(call => new ActiveTurnSourceReference(
                ActiveTurnSourceKind.ToolCall,
                call.ToolCallId ?? throw new UnreachableException(),
                sequence)));
            sources.AddRange(_pendingSources.Select(source => new ActiveTurnSourceReference(
                source.Kind,
                source.Id,
                sequence)));
            var boundedSources = sources
                .Distinct()
                .Take(_maximumSourcesPerGroup)
                .ToArray();
            var resultReferences = _currentCalls.Select(call =>
            {
                var toolCallId = call.ToolCallId ?? throw new UnreachableException();
                var invocation = _pendingSources.FirstOrDefault(source =>
                    string.Equals(source.ToolCallId, toolCallId, StringComparison.Ordinal)
                    && source.Kind == ActiveTurnSourceKind.ToolInvocation);
                var evidence = _pendingSources.FirstOrDefault(source =>
                    string.Equals(source.ToolCallId, toolCallId, StringComparison.Ordinal)
                    && source.Kind == ActiveTurnSourceKind.Evidence);
                ToolInvocationId? invocationId = invocation is not null
                    && Guid.TryParse(invocation.Id, out var parsedInvocationId)
                        ? new ToolInvocationId(parsedInvocationId)
                        : null;
                EvidenceId? evidenceId = evidence is not null
                    && Guid.TryParse(evidence.Id, out var parsedEvidenceId)
                        ? new EvidenceId(parsedEvidenceId)
                        : null;
                return new ActiveTurnResultReference(
                    toolCallId,
                    call.ToolName ?? throw new UnreachableException(),
                    invocationId,
                    evidenceId);
            }).ToArray();
            FlushCurrentAssistantText();
            ModelMessage[] messages = purgeAfterCorrection
                ? [.. _currentAssistantMessages.SelectMany(message => message.ToolCallId is { } callId
                    ? new[] { message, _currentResults[callId] } : new[] { message })]
                : [.. _currentAssistantMessages, .. results];
            var estimate = ModelWireEstimator.Estimate(
                messages,
                [],
                ToolTransportMode.Native,
                0,
                0);
            _groups.Add(new ActiveTurnContinuationGroup
            {
                Sequence = sequence,
                CompletedModelRound = modelRound,
                Messages = messages,
                Results = resultReferences,
                Sources = boundedSources,
                FilesRead = _pendingFilesRead.ToArray(),
                FilesChanged = [],
                EstimatedTokens = estimate.WireInputTokens,
                Sensitivity = ConversationSensitivity.Sensitive,
                WasDeliveredVerbatim = false,
            });
            if (purgeAfterCorrection)
            {
                _purgeableGroupSequences.Add(sequence);
            }

            if (_groups.Count > 1 && !HasPendingSourceEvidence)
            {
                HasPendingSourceEvidence = results.Any(result => result.IsError != true
                    && result.ToolName is "read_file" or "code_explore");
            }

            var retainedText = _currentAssistantMessages.Any(message => message.ToolCallId is null);
            AbortCurrentGroup();
            return retainedText;
        }

        public void SealCurrentReplayRound(int modelRound)
        {
            if (_currentCalls.Count == 0)
            {
                throw new ModelProviderException("Private model response did not produce a complete tool group.");
            }

            FlushCurrentAssistantText();
            TransientState.SealRound(modelRound, [.. _currentAssistantMessages, .. _currentResults.Values]);
        }

        public void Dispose()
        {
            TransientState.Dispose();
        }

        public void RetireGoalMessages(bool goalChanged)
        {
            if (goalChanged)
            {
                // Goal controls describe live state, not historical instructions. Remove them
                // from both retained groups and the compaction prefix before adding the new state.
                var rewritesDeliveredHistory = _summarizedGoalMessages.Count > 0;
                _summarizedGoalMessages = [];
                _goalTransitions.Clear();
                _groups.RemoveAll(group =>
                {
                    if (!group.ExcludeMessagesFromSummary)
                    {
                        return false;
                    }

                    rewritesDeliveredHistory |= group.WasDeliveredVerbatim;
                    return true;
                });
                if (rewritesDeliveredHistory)
                {
                    if (TransientState.HasResponses)
                    {
                        ReleaseCompletedReplay();
                    }
                    else
                    {
                        _sourceProjection = null;
                        HistoryRewriteGeneration++;
                    }
                }

                return;
            }

            // A before-model hook can retire the prepared profile before dispatch.
            for (var index = _groups.Count - 1; index >= 0 && !_groups[index].WasDeliveredVerbatim; index--)
            {
                if (_groups[index].Messages is [{ SectionId: _goalContextSection or _goalClearedSection }])
                {
                    var sequence = _groups[index].Sequence;
                    _goalTransitions.RemoveAll(transition => transition.Sequence == sequence);
                    _groups.RemoveAt(index);
                }
            }
        }

        public void CommitStandaloneMessage(
            int modelRound,
            ModelMessage message,
            bool purgeAfterCorrection,
            IReadOnlyList<ActiveTurnSourceReference>? sources = null,
            ConversationSensitivity sensitivity = ConversationSensitivity.Sensitive)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (_currentCalls.Count > 0
                || _currentResults.Count > 0
                || _pendingSources.Count > 0
                || _pendingFilesRead.Count > 0)
            {
                throw new InvalidOperationException(
                    "The current active-turn group must be empty before a standalone message is committed.");
            }

            var sequence = _nextGroupSequence++;
            var messages = new[] { message };
            var isLiveGoalMessage = message.SectionId is _goalSection or _goalContextSection or _goalClearedSection;
            var estimate = ModelWireEstimator.Estimate(
                messages,
                [],
                ToolTransportMode.Native,
                0,
                0);
            _groups.Add(new ActiveTurnContinuationGroup
            {
                Sequence = sequence,
                CompletedModelRound = modelRound,
                Messages = messages,
                ExcludeMessagesFromSummary = isLiveGoalMessage,
                Sources =
                [
                    new ActiveTurnSourceReference(
                        ActiveTurnSourceKind.Group,
                        sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        sequence),
                    .. (sources ?? []).Select(source => source with { GroupSequence = sequence }),
                ],
                FilesRead = [],
                FilesChanged = [],
                EstimatedTokens = estimate.WireInputTokens,
                Sensitivity = sensitivity,
                WasDeliveredVerbatim = false,
            });
            if (isLiveGoalMessage)
            {
                _goalTransitions.Add((sequence, message));
            }

            if (purgeAfterCorrection)
            {
                _purgeableGroupSequences.Add(sequence);
            }
        }

        public bool ConsumeBackoffRound()
        {
            if (BackoffRoundsRemaining == 0)
            {
                return false;
            }

            BackoffRoundsRemaining--;
            return true;
        }

        public ModelVisibleContinuation CreateModelVisibleContinuation()
        {
            return CreateModelVisibleContinuation(_sourceProjection);
        }

        public ModelVisibleContinuation CreateProjectionPreview(ActiveTurnSourceProjection projection)
        {
            ArgumentNullException.ThrowIfNull(projection);
            return CreateModelVisibleContinuation(projection);
        }

        public ModelVisibleContinuation CreateModelVisibleContinuation(
            ActiveTurnSourceProjection? projection)
        {
            var messages = new List<ModelMessage>();
            if (CompactionSummary is { } summary)
            {
                messages.Add(ActiveTurnSummaryFormatter.CreateMessage(
                    summary.Version,
                    summary.Content,
                    _prompts));
                messages.AddRange(_summarizedGoalMessages);
            }

            int? firstNeverDeliveredMessageIndex = null;
            foreach (var group in _groups)
            {
                if (!group.WasDeliveredVerbatim && firstNeverDeliveredMessageIndex is null)
                {
                    firstNeverDeliveredMessageIndex = messages.Count;
                }

                messages.AddRange(projection?.GroupMessages.GetValueOrDefault(group.Sequence)
                    ?? group.Messages);
            }

            var retainedSequences = _groups.Select(group => group.Sequence).ToHashSet();
            var references = projection?.EvidenceReferences
                .Where(reference => reference.GroupSequence is { } sequence
                    && retainedSequences.Contains(sequence))
                .ToArray()
                ?? [];
            return new ModelVisibleContinuation(
                messages,
                firstNeverDeliveredMessageIndex,
                references);
        }

        public ModelVisibleContinuation CreatePreviewContinuation(
            ActiveTurnCompactionSummary summary,
            int compactedGroupCount,
            ActiveTurnSourceProjection? sourceProjection = null)
        {
            ArgumentNullException.ThrowIfNull(summary);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(compactedGroupCount);
            var messages = new List<ModelMessage>
            {
                ActiveTurnSummaryFormatter.CreateMessage(
                    summary.Version,
                    summary.Content,
                    _prompts),
            };
            messages.AddRange(GoalMessagesThrough(_groups[compactedGroupCount - 1].Sequence));

            int? firstNeverDeliveredMessageIndex = null;
            foreach (var group in _groups.Skip(compactedGroupCount))
            {
                if (!group.WasDeliveredVerbatim && firstNeverDeliveredMessageIndex is null)
                {
                    firstNeverDeliveredMessageIndex = messages.Count;
                }

                messages.AddRange((sourceProjection ?? _sourceProjection)?.GroupMessages.GetValueOrDefault(group.Sequence)
                    ?? group.Messages);
            }

            var retainedSequences = _groups.Skip(compactedGroupCount)
                .Select(group => group.Sequence)
                .ToHashSet();
            var references = (sourceProjection ?? _sourceProjection)?.EvidenceReferences
                .Where(reference => reference.GroupSequence is { } sequence
                    && retainedSequences.Contains(sequence))
                .ToArray()
                ?? [];
            return new ModelVisibleContinuation(
                messages,
                firstNeverDeliveredMessageIndex,
                references);
        }

        public int GetEligibleGroupCount()
        {
            return _groups
                .TakeWhile(group => group.WasDeliveredVerbatim
                    && !_purgeableGroupSequences.Contains(group.Sequence))
                .Count();
        }

        public void IncrementAssessmentSequence()
        {
            AssessmentSequence++;
        }

        public bool ActivateSourceProjection(ActiveTurnSourceProjection projection)
        {
            ArgumentNullException.ThrowIfNull(projection);
            if (string.Equals(_sourceProjection?.Identity, projection.Identity, StringComparison.Ordinal))
            {
                return false;
            }

            _sourceProjection = projection;
            TransientState.Clear();
            HistoryRewriteGeneration++;
            return true;
        }

        public bool BeginSourceProjectionAttempt(string identity)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(identity);
            if (string.Equals(_sourceProjectionAttemptIdentity, identity, StringComparison.Ordinal))
            {
                return false;
            }

            HasPendingSourceEvidence = false;
            _sourceProjectionAttemptIdentity = identity;
            return true;
        }

        public void IncrementRetainedToolCalls()
        {
            _retainedToolCalls++;
            if (_maximumRetainedToolCalls > 0 && _retainedToolCalls > _maximumRetainedToolCalls)
            {
                throw new MalformedModelOutputException(
                    "The model exceeded the host's maximum retained tool-call count.");
            }
        }

        public void MarkGroupsDelivered(long throughSequence)
        {
            for (var index = 0; index < _groups.Count; index++)
            {
                if (_groups[index].Sequence > throughSequence)
                {
                    break;
                }

                if (!_groups[index].WasDeliveredVerbatim)
                {
                    _groups[index] = _groups[index] with { WasDeliveredVerbatim = true };
                }
            }
        }

        public void PurgeCorrectionGroups()
        {
            if (_purgeableGroupSequences.Count == 0)
            {
                return;
            }

            var removed = _groups.RemoveAll(group => _purgeableGroupSequences.Contains(group.Sequence));
            _purgeableGroupSequences.Clear();
            if (removed > 0)
            {
                _sourceProjection = null;
                HistoryRewriteGeneration++;
            }
        }

        public void StartFailureBackoff(int rounds)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(rounds);
            BackoffRoundsRemaining = rounds;
        }

        private IReadOnlyList<ModelMessage> GoalMessagesThrough(long throughSequence)
        {
            if (_goalTransitions.Count == 0 || _goalTransitions[0].Sequence > throughSequence)
            {
                return _summarizedGoalMessages;
            }

            ModelMessage? objectiveOrClear = null;
            ModelMessage? instructions = null;
            foreach (var message in _summarizedGoalMessages.Concat(_goalTransitions.TakeWhile(transition => transition.Sequence <= throughSequence).Select(transition => transition.Message)))
            {
                switch (message.SectionId)
                {
                    case _goalSection:
                    case _goalClearedSection:
                        {
                            objectiveOrClear = message;
                            instructions = null;
                            break;
                        }

                    case _goalContextSection:
                        {
                            instructions = message;
                            break;
                        }
                }
            }

            if (objectiveOrClear is null)
            {
                return [];
            }

            return instructions is null ? [objectiveOrClear] : [objectiveOrClear, instructions];
        }

        private void FlushCurrentAssistantText()
        {
            if (_currentAssistantText.Length == 0)
            {
                return;
            }

            _currentAssistantMessages.Add(CreateVisibleAssistantMessage(_currentAssistantText.ToString()) with { ModelRound = _currentModelRound });
            _currentAssistantText.Clear();
        }

        private static IEnumerable<EvidenceId> GetEvidenceIds(IEnumerable<ActiveTurnContinuationGroup> groups)
        {
            foreach (var group in groups)
            {
                foreach (var result in group.Results)
                {
                    if (result.EvidenceId is { } id)
                    {
                        yield return id;
                    }
                }

                foreach (var source in group.Sources)
                {
                    if (source.Kind == ActiveTurnSourceKind.Evidence && Guid.TryParse(source.Id, out var id))
                    {
                        yield return new EvidenceId(id);
                    }
                }
            }
        }
    }

    private sealed class ModelRoundStreamState
    {
        public ModelRoundStreamState(int maximumOutputCharacters, IOutputSanitizer sanitizer)
        {
            TextOutput = new StringBuilder(maximumOutputCharacters > 0 ? Math.Min(maximumOutputCharacters, 16 * 1024) : 16 * 1024);

            // Main output already has an aggregate retention budget; do not impose the
            // child display's lossy line cap on an otherwise accepted answer.
            var displayCapacity = maximumOutputCharacters > 0 ? maximumOutputCharacters : int.MaxValue;
            DisplayText = new StreamingDisplaySanitizer(sanitizer, displayCapacity);
            DisplayReasoning = new StreamingDisplaySanitizer(sanitizer, displayCapacity);
        }

        public StreamingDisplaySanitizer DisplayText { get; }

        public StreamingDisplaySanitizer DisplayReasoning { get; }

        public bool CorrectiveTurnRequested { get; private set; }

        public bool CurrentGroupPurgeAfterCorrection { get; private set; }

        public bool ModelSucceeded { get; set; }

        public bool HasAcceptedOutput => HasNonWhiteSpaceText(TextOutput) || PendingToolCalls.Count > 0 || GeneratedImages.Count > 0;

        public List<PendingModelToolCall> PendingToolCalls { get; } = [];

        public List<GeneratedModelImage> GeneratedImages { get; } = [];

        public ModelFinishReason? FinishReason { get; set; }

        public bool ImageCompletionConfirmed { get; set; }

        public bool ImageContinuationRequested { get; set; }

        public ModelUsage? ReportedUsage { get; set; }

        public ModelRequestBudgetUsage BudgetUsage { get; } = new();

        public StringBuilder TextOutput { get; }

        public int ToolCallOrdinal { get; set; }

        public bool ToolInvoked { get; set; }

        public bool PolicyBlocked { get; set; }

        public bool HasResponseEnvelope { get; set; }

        public StringBuilder? DeferredDisplay { get; set; }

        public Task AppendDisplayAsync(ModelOutputCoalescer output, string text, CancellationToken cancellationToken)
        {
            // Stream ordinary replies immediately through the existing sanitizer and coalescer.
            if (DeferredDisplay is null)
            {
                return output.AppendAsync(text, cancellationToken);
            }

            // Keep already-sanitized fragments in provider order until the host accepts the reply.
            cancellationToken.ThrowIfCancellationRequested();
            DeferredDisplay.Append(text);
            return Task.CompletedTask;
        }

        public void MarkCorrectiveTurnRequested()
        {
            PendingToolCalls.Clear();
            GeneratedImages.Clear();
            TextOutput.Clear();
            ToolInvoked = true;
            CorrectiveTurnRequested = true;
            CurrentGroupPurgeAfterCorrection = true;
        }

        private static bool HasNonWhiteSpaceText(StringBuilder text)
        {
            for (var index = 0; index < text.Length; index++)
            {
                if (!char.IsWhiteSpace(text[index]))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
