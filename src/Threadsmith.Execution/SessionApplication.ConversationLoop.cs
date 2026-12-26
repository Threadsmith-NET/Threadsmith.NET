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
        // Bind run authority and retain one continuation state for all rounds.
        using var runPromptScope = _prompts.BeginModelScope(_sessionPreferences?.Capture().ProfileId ?? _defaultModelProfileId);
        var maximumModelRounds = _limits.MaxModelRounds;
        var correctiveTurns = new CorrectiveTurnState(Math.Max(0, _limits.MaxCorrectiveTurns));
        var invocationContext = await CreateToolInvocationContextAsync(registration, cancellationToken);
        await using var operationScope = new ToolOperationScope(cancellationToken);
        invocationContext = invocationContext is null ? null : invocationContext with { OperationScope = operationScope };
        var workspaceAvailable = invocationContext?.WorkspaceId is not null;
        using var loopState = new ConversationLoopState(
            _limits.MaxStructuredOutputCharacters,
            _activeTurnCompactionPolicy.MaximumSourcesPerGroup,
            RequirePrompts(),
            _limits.MaxRetainedToolCalls);

        SourceEditFeedbackDelivery? deferredFeedback = null;
        SourceEditAnalysis? feedbackAwaitingReview = null;

        // Run bounded model continuations under one shared loop state.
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

            // Retain final edit feedback as explicit model-visible context.
            if (boundaryFeedback is { } feedbackDelivery)
            {
                var feedback = feedbackDelivery.Analysis;

                // Publish newly claimed feedback once at this boundary.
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

            // Refresh command policy only when tool invocation authority exists.
            if (invocationContext is not null)
            {
                invocationContext = operationScope.RefreshCommandPolicy(invocationContext);
            }

            // Dispatch the prepared round and release its visible tool snapshot.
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
                outcome = await ExecuteConversationRoundAsync(
                    round,
                    loopState,
                    maximumModelRounds,
                    correctiveTurns,
                    cancellationToken);
            }
            finally
            {
                // Release the exact visible tool snapshot after dispatch.
                if (round.InvocationContext?.ModelVisibleToolSnapshotId is { } snapshotId)
                {
                    _conversationToolSnapshots?.Release(snapshotId);
                }
            }

            // Acknowledge feedback only after the receiving work round succeeds.
            if (feedbackAwaitingReview is not null && outcome.AcceptedWorkReply)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _sourceEdits?.ReleaseFeedbackReview(registration.SessionId, runId, feedbackAwaitingReview);
                feedbackAwaitingReview = null;
            }

            // Apply steering submitted while the model response was in progress.
            registration.ContinueUnfinishedGoal = false;
            var submittedSteering = outcome.PreToolSteering.Count > 0
                ? outcome.PreToolSteering
                : await _steering.PauseParentAtBoundaryAsync(
                    registration.SessionId,
                    runId,
                    cancellationToken);

            // Commit steering submitted while the response was in progress.
            if (submittedSteering.Count > 0)
            {
                // Preserve visible text from a response that did not invoke tools.
                if (!outcome.ToolInvoked
                    && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                {
                    // Retain text only when no tool group already owns it.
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

                // Reject steering continuation when the model-round limit is reached.
                if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                {
                    throw new InvalidOperationException(
                        $"The model cannot continue steering after the configured limit of {maximumModelRounds} rounds.");
                }

                continue;
            }

            // Retain visible text when a goal revision cancels the prepared batch.
            if (outcome.GoalSupersededBeforeTools)
            {
                // Stop if the superseding goal change removed the active goal.
                if (!_sessions.TryGetValue(registration.SessionId, out var current) || current.Goal is null)
                {
                    return;
                }

                // Pause the revised goal when no continuation round remains.
                if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                {
                    await ShowGoalResultAsync(round, "Goal paused: the model round limit was reached.", cancellationToken);
                    return;
                }

                // Retain visible text before continuing with the revised goal.
                if (!outcome.TextRetainedInToolGroup && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                {
                    loopState.CommitStandaloneMessage(modelRound, CreateVisibleAssistantMessage(outcome.TextOutput), purgeAfterCorrection: false);
                }

                continue;
            }

            var activeGoal = registration.RoundGoal;

            // Apply final-feedback and goal decisions to responses without tools.
            if (!outcome.ToolInvoked)
            {
                // Reconcile edit feedback completed during this response before allowing a final exit.
                var finalFeedbackDelivery = _sourceEdits is null ? null
                    : await _sourceEdits.WaitForFinalFeedbackDeliveryAsync(registration.SessionId, runId, activeGoal is not null, cancellationToken);
                var finalFeedback = finalFeedbackDelivery?.Analysis;

                // Reconcile newly completed edit feedback before accepting a final answer.
                if (_sourceEdits is not null && finalFeedback is not null)
                {
                    var needsReview = activeGoal is null || _sourceEdits.NeedsGoalFeedbackReview(registration.SessionId, finalFeedback);

                    // Keep actionable goal feedback claimed through the receiving round.
                    if (activeGoal is not null && needsReview)
                    {
                        _sourceEdits.DeferFeedbackReview(registration.SessionId, runId, finalFeedback, keepClaim: true);
                    }

                    await _events.PublishAsync(
                        new DiagnosticObserved(registration.SessionId, DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", SourceEditAnalysisProjection.CreateDisplaySummary(finalFeedback)) { EditAnalysis = finalFeedback },
                        cancellationToken);

                    // Release informational feedback that does not require review.
                    if (!needsReview)
                    {
                        _sourceEdits.ReleaseFeedbackReview(registration.SessionId, runId, finalFeedback);
                    }

                    // Continue when pending feedback can receive a further work round.
                    else if ((activeGoal is null || outcome.FinishReason == ModelFinishReason.Stop)
                        && (maximumModelRounds <= 0 || modelRound < maximumModelRounds))
                    {
                        // Evidence completed during this response must reach the model before it finishes.
                        deferredFeedback = finalFeedbackDelivery;

                        // Retain visible text before delivering new feedback in another round.
                        if (!outcome.TextRetainedInToolGroup && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                        {
                            loopState.CommitStandaloneMessage(
                                modelRound,
                                CreateVisibleAssistantMessage(outcome.TextOutput),
                                purgeAfterCorrection: false);
                        }

                        continue;
                    }

                    // Pause goal completion when new diagnostics cannot receive another round.
                    else if (activeGoal is not null)
                    {
                        _sourceEdits.DeferFeedbackReview(registration.SessionId, runId, finalFeedback);
                        await ShowGoalResultAsync(round, "Goal paused: new edit diagnostics need review before the goal can finish.", cancellationToken);
                        return;
                    }

                    // End ordinary response handling without hiding another run's review obligation.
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

                // Pause while another run owns the outstanding goal feedback review.
                if (activeGoal is not null && _sourceEdits?.IsGoalFeedbackClaimedByAnotherRun(registration.SessionId, runId) == true)
                {
                    await ShowGoalResultAsync(round, "Goal paused: another run is reviewing new edit diagnostics.", cancellationToken);
                    return;
                }

                // A goal can be set while this round is paused even when no steering text is submitted.
                if (activeGoal is null
                    && _sessions.TryGetValue(registration.SessionId, out var updated) && updated.Goal is not null)
                {
                    // Pause a newly active goal if no model round remains.
                    if (maximumModelRounds > 0 && modelRound == maximumModelRounds)
                    {
                        await ShowGoalResultAsync(round, "Goal paused: the model round limit was reached.", cancellationToken);
                        return;
                    }

                    // Retain visible text before continuing a newly active goal.
                    if (!outcome.TextRetainedInToolGroup && !string.IsNullOrWhiteSpace(outcome.TextOutput))
                    {
                        loopState.CommitStandaloneMessage(modelRound, CreateVisibleAssistantMessage(outcome.TextOutput), purgeAfterCorrection: false);
                    }

                    continue;
                }

                // Continue unfinished goals through the shared goal assessment path.
                if (activeGoal is not null && await ContinueGoalAsync(outcome, loopState, activeGoal, cancellationToken))
                {
                    // Pause continued goal work when no model round remains.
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

                registration.AutomaticMemory.FinalResponse = outcome.TextOutput;
                return;
            }

            // Stop tool continuation when the configured model-round limit is reached.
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
        // Retain clarifications before refreshing context and archiving steering.
        foreach (var message in messages)
        {
            // Retain clarifications only within automatic-memory input bounds.
            if (registration.AutomaticMemory.Clarifications.Count < 16 && message.Text.Length <= 2048)
            {
                registration.AutomaticMemory.Clarifications.Add(message.Text);
            }

            // Mark automatic memory ineligible when clarification bounds are exceeded.
            else
            {
                registration.AutomaticMemory.Rejected = true;
            }

            // Advance memory intent and invalidate context when policy requires it.
            registration.MemoryCurrentInstruction = message.Text;
            registration.MemoryIntent.Advance();

            // Refresh context when replay or concept policy requires new recall.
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
        // Keep submitted steering and its sequence as explicit user context.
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
        // Tool authority needs a configured context factory.
        if (_toolContextFactory is null)
        {
            return null;
        }

        // Attach receipt and question coordination to the captured workspace authority.
        var invocationContext = await _toolContextFactory(registration.SessionId, cancellationToken);
        registration.ReceiptWorkspaceId = invocationContext?.WorkspaceId;
        registration.ReceiptRepositoryIdentity = invocationContext is null ? null : RepositoryIdentity.Create(invocationContext.RepositoryPath);
        registration.RepositoryIdentity = invocationContext?.RepositoryPath;
        CaptureAutomaticMemoryRepository(registration, invocationContext);
        return invocationContext is null ? null : invocationContext with { UserQuestions = _userQuestions, ReceiptChecks = registration.ReceiptChecks, ReceiptBaseline = () => _sourceEdits?.GetReceiptBaseline(invocationContext.WorkspaceId) };
    }

    private async Task RefreshMemoryContextAsync(
        RunRegistration registration,
        ToolInvocationContext? invocation,
        bool enabled,
        ConversationLoopState loopState,
        CancellationToken cancellationToken)
    {
        // Retry unresolved concept context once before checking repository revisions.
        if (loopState.FrozenContext?.MemoryConceptResolutionPending == true && registration.ConceptResolutionRetries < 1)
        {
            registration.ConceptResolutionRetries++;
            loopState.InvalidateFrozenContext();
        }

        // Refresh the same context for either partition; avoid a history lookup when recall is off.
        (long? Ordinary, long? Automatic) revisions = default;

        // Check revisions only when repository and memory service are available.
        if (_repositoryMemories is not null && invocation is not null)
        {
            var identity = RepositoryIdentity.Create(invocation.RepositoryPath);

            // Reset repository-bound memory intent when repository identity changes.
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

            // Invalidate frozen recall when effective memory options change.
            if (registration.MemoryOptions != options)
            {
                registration.MemoryOptions = options;
                loopState.InvalidateFrozenContext();
            }

            // Read memory revisions only when recall is enabled.
            if (enabled)
            {
                try
                {
                    revisions.Ordinary = await _repositoryMemories.GetRevisionAsync(identity, cancellationToken)
                        ?? (await _repositoryMemories.GetSnapshotAsync(identity, cancellationToken)).Revision;

                    // Read automatic-memory revision only when recall is enabled.
                    if (options.AutomaticMemory is { Enabled: true, Recall.MaximumResults: > 0 })
                    {
                        revisions.Automatic = await _repositoryMemories.GetAutomaticRevisionAsync(identity, cancellationToken);
                    }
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

        // Rebuild context when enabled recall or either memory partition changes.
        if (registration.MemoryRevisions != revisions || registration.MemoriesEnabled != enabled)
        {
            loopState.InvalidateFrozenContext();
            registration.ConceptResolutionRetries = 0;
            registration.MemoryRevisions = revisions;
            registration.MemoriesEnabled = enabled;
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
        // Capture tool availability and memory policy under the initial profile.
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

        // Check retained user images together with continuation images.
        if (loopState.RetainedContext?.Messages is { } frozenMessages && continuationImages.Length > 0
            && frozenMessages.Any(message => message.SectionId == "recent-user"
                && message.Content.Any(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)))
        {
            var images = frozenMessages.SelectMany(message => message.Content)
                .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image && part.Image is not null)
                .Select(part => part.Image!).Concat(continuationImages).ToArray();

            // Reselect historical images when aggregate image limits are exceeded.
            if (images.Length > ImageArtifactLimits.MaximumCount
                || images.Sum(image => (long)image.ByteLength) > ImageArtifactLimits.MaximumRequestBytes)
            {
                // Reuse context selection and the existing replay fence when historical pixels must yield.
                loopState.ReleaseCompletedReplay();
                loopState.InvalidateFrozenContext();
                context = null;
            }
        }

        // Assemble current context only when no reusable frozen context remains.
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

        // Refresh goal context under the profile that will receive the request.
        var resolvedProfileId = context?.ModelResolution?.ProfileId ?? modelPreference?.ProfileId ?? _defaultModelProfileId;
        using var resolvedPromptScope = _prompts.BeginModelScope(resolvedProfileId);
        var live = _sessions.GetValueOrDefault(registration.SessionId);
        var activeGoal = live?.Goal is not null ? live : null;

        var goalChanged = activeGoal?.GoalRevision != registration.RoundGoal?.GoalRevision;

        // Refresh goal controls when revision, continuation, or prompt profile changes.
        if (goalChanged || registration.ContinueUnfinishedGoal
            || (loopState.GoalPromptProfileId != resolvedProfileId && (activeGoal is not null || loopState.GoalContextRound == modelRound)))
        {
            // Reset unfinished-goal continuation when a new goal revision arrives.
            if (goalChanged)
            {
                registration.ContinueUnfinishedGoal = false;
            }

            CommitGoalContext(loopState, modelRound, activeGoal, goalChanged, registration.ContinueUnfinishedGoal);
            loopState.GoalPromptProfileId = resolvedProfileId;
            loopState.GoalContextRound = modelRound;
        }

        registration.RoundGoal = activeGoal;

        // Rebuild tool inventory when the resolved profile changed.
        if (inventory is null || initialProfileId != resolvedProfileId)
        {
            inventory = new(conversationDefinitions, workspaceAvailable);
        }

        // Assess compaction with the selected budget and required recovery tools.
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

        // Report deterministic emergency reduction in the request inspection.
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

        // Remove recovery tools when no retained receipt requires them.
        if (receiptReferences.Count == 0 && loopState.ActiveTurnEvidenceReferences.Count == 0
            && modelTools.Any(tool => tool.Name == ActiveTurnEvidenceTool.ToolId))
        {
            modelTools = inventory.Select(false);
            requestEnvelope = CreateRequestEnvelope(context, modelTools, modelVisibleContinuation.Messages, modelVisibleContinuation.FirstNeverDeliveredMessageIndex);

            // Removing a schema does not restore historical grants in this dispatched request.
        }

        // Require visible source support for every active-turn receipt.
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

        // Bind evidence grants only when invocation authority exists.
        if (invocationContext is not null)
        {
            invocationContext = invocationContext with
            {
                ActiveTurnEvidenceReferences = loopState.ActiveTurnEvidenceReferences,
                ReceiptEvidenceReferences = receiptReferences,
            };
        }

        // Publish the source frontier retained by the final request.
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
        CaptureAutomaticMemoryModel(registration, modelRequest, context?.ModelResolution);

        // Reject prepared replay that still exceeds the selected input budget.
        if (loopState.TransientState.HasResponses && context is not null
            && modelRequest.WireEstimate?.WireInputTokens > context.Inspection.TokenBudget)
        {
            throw new BudgetExceededException("The prepared continuation and retained replay exceed the selected input budget.");
        }

        modelRequest = _sessionUsage?.ObservePreparedRequest(registration.SessionId, usageRequestId, modelRequest, context?.ModelResolution?.ContextWindow) ?? modelRequest;
        loopState.RequiresChronologicalCorrections = modelRequest.Preparation?.RequiresInitialInstructionPrefix == true;

        // Capture model, sensitivity, and visible tool authority for dispatch.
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
        // Keep the existing selection when resolution did not require fallback.
        var requestedProfileId = modelPreference?.ProfileId ?? _defaultModelProfileId;

        // Keep selection unchanged when no fallback transition is required.
        if (requestedProfileId is not { } requestedProfile
            || context.ModelResolution is not { } resolution
            || resolution.ProfileId == requestedProfile)
        {
            return (modelPreference, context);
        }

        // Require shared active-model state to follow the resolved fallback.
        if (_selectActiveModel is null)
        {
            throw new InvalidOperationException(
                "The selected model cannot satisfy this request, and no active-model fallback transition is available.");
        }

        var selection = await _selectActiveModel(resolution.ProfileId, cancellationToken);

        // Reject a fallback transition that selected a different profile.
        if (selection.Selection.Profile.Id != resolution.ProfileId)
        {
            throw new InvalidOperationException(
                "The active-model fallback transition selected a different profile than request resolution.");
        }

        var updatedPreference = _sessionPreferences?.Capture()
            ?? throw new InvalidOperationException(
                "The active-model fallback transition did not expose shared session state.");

        // Require shared session preference to match the resolved fallback.
        if (updatedPreference.ProfileId != resolution.ProfileId)
        {
            throw new InvalidOperationException(
                "The shared active-model state does not match the resolved request fallback.");
        }

        // Report the transition and whether selection was retained durably.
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

        // Require fallback selection to remain stable after context reassembly.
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
        // Begin one atomic group for this response and its tool results.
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

                // Dispatch only when refreshed memory and goal authority remain current.
                if (ReferenceEquals(previousContext, loopState.FrozenContext) && IsPreparedGoalCurrent(round))
                {
                    break;
                }

                await InvokeAfterModelRequestHookAsync(modelHookBoundary, false, false);
                modelHookBoundary = null;

                // Release replaced snapshots before preparing another request.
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

            // Account for the provider request and retain interrupted visible output.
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
                                // Process streamed chunks through shared memory dispatch.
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

                                // Publish the final sanitized reasoning fragment when present.
                                if (reasoning.Length > 0)
                                {
                                    await _events.PublishAsync(
                                        new ModelReasoningObserved(round.Registration.SessionId, DateTimeOffset.UtcNow, reasoning),
                                        drainToken);
                                }

                                await streamState.AppendDisplayAsync(output, streamState.DisplayText.Complete(), drainToken);

                                // Mark goal answers incomplete when the provider reaches its output limit.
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

                                // Publish the deferred prefix for interrupted or continuing replies.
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
                    // Rethrow malformed responses when correction allowance is exhausted.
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

            // Allow a completed answer at the time boundary, but no further work.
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

            // Validate signed tool calls before accepting the response batch.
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

            // Recheck steering and goal state before tool dispatch.
            if (!streamState.CorrectiveTurnRequested && streamState.PendingToolCalls.Count > 0)
            {
                preToolSteering = await _steering.PauseParentAtBoundaryAsync(
                    round.Registration.SessionId,
                    round.RunId,
                    cancellationToken);
                goalSupersededBeforeTools = !IsPreparedGoalCurrent(round);
            }

            // Execute only a current batch with no outstanding corrective turn.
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

            // Cancel prepared work superseded by steering or a goal revision.
            else if (preToolSteering.Count > 0 || goalSupersededBeforeTools)
            {
                // Preserve signed call correlation even when execution is cancelled.
                if (streamState.HasResponseEnvelope)
                {
                    // Preserve one cancelled result for every signed call.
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

                // Discard unsigned pending work after steering or a goal change.
                else
                {
                    loopState.AbortCurrentGroup();
                }
            }

            // Request repair when the response supplied no usable output.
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

            // Seal replay and commit the complete group before continuing.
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
                // Reject image publication without successful provider completion.
                if (!streamState.ImageCompletionConfirmed)
                {
                    throw new MalformedModelOutputException("Generated images require a successful complete response.");
                }

                var artifacts = _imageArtifacts ?? throw new ModelProviderException("Generated image storage is unavailable.");
                var published = new List<ImageArtifact>();
                string metadata;
                try
                {
                    // Store each confirmed image through the artifact owner.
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
                    // Release newly stored images if publication fails.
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

            // Retire old correction groups after an ordinary response succeeds.
            if (!streamState.CurrentGroupPurgeAfterCorrection && !loopState.TransientState.HasResponses)
            {
                loopState.PurgeCorrectionGroups();
            }

            // Reset corrective accounting after a valid tool response.
            if (!streamState.CorrectiveTurnRequested
                && streamState.PendingToolCalls.Count > 0)
            {
                correctiveTurns.Reset();
            }

            streamState.ModelSucceeded = true;
        }
        finally
        {
            // Release any replacement tool snapshot retained by this round.
            if (round.InvocationContext?.ModelVisibleToolSnapshotId is { } refreshed && refreshed != originalToolSnapshot)
            {
                _conversationToolSnapshots?.Release(refreshed);
            }

            // Complete the matching model hook after response handling.
            if (modelHookBoundary is not null)
            {
                await InvokeAfterModelRequestHookAsync(
                    modelHookBoundary,
                    streamState.ModelSucceeded,
                    streamState.ReportedUsage is not null);
            }

            // Record absent usage for provider calls that started.
            if (streamState.BudgetUsage.HasStarted && streamState.ReportedUsage is null)
            {
                _sessionUsage?.ObserveMissing(round.Registration.SessionId, round.UsageRequestId);
            }
        }

        // Return the dispatched round and response state used by goal handling.
        return new ConversationRoundOutcome(
            round,
            streamState.TextOutput.ToString(),
            streamState.DeferredDisplay?.ToString(),
            streamState.ToolInvoked,
            preToolSteering,
            textRetainedInToolGroup,
            streamState.FinishReason,
            goalSupersededBeforeTools,
            !streamState.CorrectiveTurnRequested && streamState.FinishReason is ModelFinishReason.Stop or ModelFinishReason.ToolCalls);
    }

    private bool IsPreparedGoalCurrent(ConversationRound round) =>
        _sessions.GetValueOrDefault(round.Registration.SessionId)?.GoalRevision == round.GoalRevision;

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
        // Keep provider status boundaries ordered with visible output.
        if (chunk.ProviderBusy)
        {
            await output.FlushAsync(cancellationToken);
            await _events.PublishAsync(
                new DiagnosticObserved(round.Registration.SessionId, DateTimeOffset.UtcNow, "ModelProviderBusy", ModelStreamRetry.ProviderBusyMessage),
                cancellationToken);
        }

        // Flush text before reasoning, usage, replay, or structured boundaries.
        if (chunk.Reasoning is not null || chunk.Output is not null || chunk.Usage is not null
            || chunk.ResponseEnvelope is not null || chunk.FinishReason is not null)
        {
            await output.FlushAsync(cancellationToken);
        }

        // Accept usage and replay even when a corrective turn is pending.
        ProcessUsageChunk(chunk, round, streamState);

        // Accept signed replay state independently of visible output.
        if (chunk.ResponseEnvelope is { } envelope)
        {
            loopState.TransientState.Accept(round.ModelRequest, envelope);
            streamState.HasResponseEnvelope = true;
        }

        // Ignore further answer content while corrective repair is pending.
        if (streamState.CorrectiveTurnRequested)
        {
            return;
        }

        // Publish sanitized reasoning within the aggregate retention bound.
        if (chunk.Reasoning is not null)
        {
            loopState.AddRetainedOutputCharacters(chunk.Reasoning.Length);

            // Publish sanitized reasoning without exposing raw fragments.
            foreach (var safe in streamState.DisplayReasoning.Append(chunk.Reasoning))
            {
                await _events.PublishAsync(
                    new ModelReasoningObserved(round.Registration.SessionId, DateTimeOffset.UtcNow, safe),
                    cancellationToken);
            }
        }

        // Retain provider completion status for tools and image publication.
        if (chunk.FinishReason is { } finishReason)
        {
            streamState.FinishReason = finishReason;
            streamState.ImageCompletionConfirmed = finishReason is ModelFinishReason.Stop or ModelFinishReason.ToolCalls;
            streamState.ImageContinuationRequested = finishReason == ModelFinishReason.ToolCalls;
        }

        // Validate image size and identity before retaining generated bytes.
        if (chunk.GeneratedImage is { } generated)
        {
            var previous = streamState.GeneratedImages.FirstOrDefault(image => image.ResponseItemId == generated.ResponseItemId);

            // Reject invalid image identities and excessive byte or count totals.
            if (generated.Bytes.Length is <= 0 or > ImageArtifactLimits.MaximumBytes
                || string.IsNullOrWhiteSpace(generated.ResponseItemId) || generated.ResponseItemId.Length > 256
                || (previous is null && (streamState.GeneratedImages.Count >= ImageArtifactLimits.MaximumCount
                    || streamState.GeneratedImages.Sum(image => (long)image.Bytes.Length) + generated.Bytes.Length > ImageArtifactLimits.MaximumRequestBytes)))
            {
                throw new MalformedModelOutputException("Generated image output exceeds host bounds.");
            }

            // Reject changed bytes for an existing generated image identity.
            if (previous?.Bytes.Span.SequenceEqual(generated.Bytes.Span) == false)
            {
                throw new MalformedModelOutputException("Generated image identity changed within a response.");
            }

            // Retain each generated image identity once.
            if (previous is null)
            {
                streamState.GeneratedImages.Add(generated with { Bytes = generated.Bytes.ToArray() });
            }
        }

        // Retain assistant text and publish only sanitized display fragments.
        if (chunk.Text is not null)
        {
            loopState.AddRetainedOutputCharacters(chunk.Text.Length);
            streamState.TextOutput.Append(chunk.Text);
            loopState.AddCurrentAssistantText(chunk.Text);

            // Publish only sanitized text fragments in provider order.
            foreach (var safe in streamState.DisplayText.Append(chunk.Text))
            {
                await streamState.AppendDisplayAsync(output, safe, cancellationToken);
            }
        }

        // Flush visible text before structured output or completion handling.
        if (chunk.Output is not null || chunk.FinishReason is not null)
        {
            await output.FlushAsync(cancellationToken);
        }

        // Route tool requests through ordinary validation and batch handling.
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
        // Ignore chunks without usage while retaining the last reported total.
        if (chunk.Usage is null)
        {
            return;
        }

        // Publish usage and enforce the budget from the same reported values.
        streamState.ReportedUsage = chunk.Usage;
        _sessionUsage?.Observe(
            round.Registration.SessionId,
            round.UsageRequestId,
            chunk.Usage);
        var usage = streamState.BudgetUsage.Accrue(round.Registration.Budget, chunk.Usage);

        // Stop streaming when reported usage exhausts the execution budget.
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
        // Charge retained tool output before correlating or validating the call.
        cancellationToken.ThrowIfCancellationRequested();
        loopState.AddRetainedOutputCharacters(tool.ToolName.Length + tool.ArgumentsJson.Length);
        loopState.IncrementRetainedToolCalls();

        // Retain signed calls for complete-batch validation.
        if (streamState.HasResponseEnvelope)
        {
            // Correlate the complete native batch before validating or executing any call.
            EnqueueToolRequest(tool, round, loopState, streamState);
            return;
        }

        // Unsigned malformed calls use the bounded developer-correction path.
        try
        {
            ModelOutputValidator.ValidateInvocation(tool);
        }
        catch (MalformedInvocationException exception)
        {
            // Rethrow malformed output when no corrective turn remains.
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
        // Validate the replay-bound batch before dispatching any tool.
        MalformedInvocationDiagnostic? diagnostic = null;

        // Validate every signed call before dispatching the batch.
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

        // Preserve correlated results while requesting repair of the rejected batch.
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
        // Bind host call identity to the provider replay ordinal when present.
        var ordinal = streamState.ToolCallOrdinal;
        var toolCallId = CreateNextToolCallId(round.ModelRound, streamState);

        // Bind host identities to signed provider call ordinals when present.
        if (streamState.HasResponseEnvelope)
        {
            loopState.TransientState.BindToolCall(
                round.ModelRequest.ToolContinuationRound,
                ordinal,
                toolCallId);
        }

        // Retain the assistant call and pending dispatch in the same order.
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
        // Admit only a nonempty batch that satisfies conversation policy.
        if (streamState.PendingToolCalls.Count == 0)
        {
            return false;
        }

        // Correct conversation-policy failures before pipeline preflight.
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

        // Report unavailable execution authority before dispatching any tools.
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

        // Attach nested-script accounting and the remaining model input budget.
        var invocationContext = round.InvocationContext with
        {
            ScriptCaller = new ScriptCaller(
                _conversationToolSnapshots,
                loopState.InvokedToolCalls,
                Accepted: id => loopState.SemanticToolAttempted |= SemanticFirstSearchPolicy.IsSemanticInspectionTool(id),
                ReadSources: result => ToolEvidenceAdmission.GetScriptReadSources(result, round.InvocationContext.RepositoryPath)),
        };

        // Expose remaining input capacity from the prepared request estimate.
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

        // Turn failed pipeline preflight into a bounded batch correction.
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

        // Reject successful preflight without an executable preparation.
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

        // Record accepted calls only after complete pipeline preflight succeeds.
        var registrationByOrdinal = streamState.PendingToolCalls
            .Select(call => round.ToolRegistrations
                .Single(item => item.Tool.Definition.Id.Equals(call.ToolName, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        // Record calls only after the complete batch passes preflight.
        for (var ordinal = 0; ordinal < streamState.PendingToolCalls.Count; ordinal++)
        {
            var call = streamState.PendingToolCalls[ordinal];
            var definition = ToolRuntimePolicy.ApplyCeiling(registrationByOrdinal[ordinal].Tool, round.InvocationContext?.SecurityPolicy).Definition;
            loopState.InvokedToolCalls.TryAdd(definition, call.ArgumentsJson);

            // Record accepted semantic inspection for later search policy checks.
            if (SemanticFirstSearchPolicy.IsSemanticInspectionTool(call.ToolName))
            {
                loopState.SemanticToolAttempted = true;
            }
        }

        // Execute the batch with user interaction excluded from run timing.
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

        // Retain results in request order with image and evidence admission.
        foreach (var batchResult in batchResults.OrderBy(item => item.Ordinal))
        {
            var completedCall = streamState.PendingToolCalls[batchResult.Ordinal];
            var completedDefinition = registrationByOrdinal[batchResult.Ordinal].Tool.Definition;
            loopState.InvokedToolCalls.ObserveResult(completedDefinition, completedCall.ArgumentsJson, batchResult.Result);
            var result = ToolEvidenceAdmission.AdmitImages(batchResult.Result, reservedImages);

            // Resume suspended questions through the existing tool pipeline.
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

            // Process memory hints only when concept support is active.
            if (round.Registration.UsesMemoryConcepts)
            {
                // Admit intent hints only for the current repository and epoch.
                if (intentRepository == round.Registration.MemoryRepositoryIdentity
                    && round.Registration.MemoryIntent.Observe(intentEpoch, round.ModelRound, result.ToolInvocationId, result.Succeeded, result.Concepts))
                {
                    _logger.LogDebug("Memory intent v1 received a batch with {Count} admitted hints for run {RunId}, epoch {Epoch}, round {Round}, succeeded {Succeeded}, mode {Mode}.", result.Concepts.Count, round.RunId, intentEpoch, round.ModelRound, result.Succeeded, round.Registration.MemoryOptions?.SituationalConceptFilterMode);

                    // Refresh context when enforced concept filtering changes recall.
                    if (round.Registration.MemoryOptions?.SituationalConceptFilterMode == SituationalConceptFilterMode.Enforce)
                    {
                        loopState.InvalidateFrozenContext();
                    }
                }

                // Shadow observes only baseline retrieval boundaries; it cannot create a new
                // search, change a frozen query, or rewrite provider continuation by itself.
                foreach (var concept in round.Registration.UsesConceptDiscovery ? result.Concepts : [])
                {
                    // Skip concepts already retained for this turn.
                    if (round.Registration.MemoryConcepts.Contains(concept))
                    {
                        continue;
                    }

                    // Admit new concepts only within the per-turn limit.
                    if (round.Registration.MemoryConcepts.Count < Threadsmith.Core.MemoryConcepts.MaximumPerTurn)
                    {
                        round.Registration.MemoryConcepts.Add(concept);
                        round.Registration.ConceptResolutionRetries = 0;
                        loopState.InvalidateFrozenContext();
                    }

                    // Report concept overflow once per turn.
                    else if (!round.Registration.ConceptOverflowReported)
                    {
                        round.Registration.ConceptOverflowReported = true;
                        _logger.LogWarning("Additional memory concepts omitted at the per-turn limit of {MaximumConcepts}.", Threadsmith.Core.MemoryConcepts.MaximumPerTurn);
                    }
                }
            }

            // Retain delivered content, file reads, and evidence provenance together.
            var structuredContent = result.ResultJson;
            var content = result.ModelResultContent
                ?? structuredContent
                ?? result.Error
                ?? _prompts.Get(PromptFileNames.ToolToolInvocationCompleted);
            loopState.AddCurrentSource(
                batchResult.CorrelationId,
                ActiveTurnSourceKind.ToolInvocation,
                result.ToolInvocationId.Value.ToString("D"));

            // Attach all delivered provenance to the current tool exchange.
            foreach (var source in result.Sources)
            {
                loopState.AddCurrentSource(
                    batchResult.CorrelationId,
                    ActiveTurnSourceKind.ToolProvenance,
                    JsonSerializer.Serialize(source));

                // Record successful file reads as active-turn source evidence.
                if (result.Succeeded
                    && string.Equals(source.Kind, "file", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(source.Identifier))
                {
                    loopState.AddCurrentFileRead(source.Identifier);
                }
            }

            // Store delivered evidence and retain its host-owned identity.
            if (_evidenceStore is not null)
            {
                var evidenceId = await ToolEvidenceAdmission.AdmitEvidenceAsync(
                    _evidenceStore, round.Registration.SessionId, round.RunId, invocationContext.RepositoryPath, result, content, cancellationToken);

                // Capture receipt checks when the receipt evidence owner is configured.
                if (_receiptEvidenceStore is not null)
                {
                    round.Registration.ReceiptChecks.CaptureEvidence(result, evidenceId, invocationContext.RepositoryPath, content);
                }

                loopState.AddCurrentSource(
                    batchResult.CorrelationId,
                    ActiveTurnSourceKind.Evidence,
                    evidenceId.Value.ToString("D"));
            }

            // Assess interruption outcomes before continuing an active goal.
            if (round.Registration.RoundGoal is not null)
            {
                var failure = result.ActionFailure != default ? result.ActionFailure : result.ErrorClassification;

                // Denials reach the model through normal tool results so it can choose permitted alternatives.
                // Preserve interruption handling, distinguishing unstarted scripts from unknown effects.
                pauseReason ??= failure switch
                {
                    ToolErrorClassification.Timeout or ToolErrorClassification.Cancelled when result.ToolId == "csharp_script" && !result.ScriptDispatched => $"Goal paused: {result.ToolId} ({result.ToolInvocationId.Value}) did not start; no script was dispatched. The goal remains active.",
                    ToolErrorClassification.Timeout or ToolErrorClassification.Cancelled when completedDefinition.SideEffect != ToolSideEffect.ReadOnly => $"Goal paused: the outcome of {result.ToolId} ({result.ToolInvocationId.Value}) is unknown. Inspect its effects before resuming.",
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

            // Retire consumed questions after retaining their tool result.
            if (batchResult.Result.Suspension is { } consumedQuestion && _userQuestions is not null)
            {
                await _userQuestions.ConsumeAsync(consumedQuestion, cancellationToken);
            }
        }

        // Stop the goal when a tool outcome requires explicit inspection.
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
        // Check tool availability, ordering, and duplicates without changing history.
        diagnostic = null;
        var availableToolIds = round.ModelTools
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var semanticToolAttempted = loopState.SemanticToolAttempted;
        var sourceEditRequested = false;
        var observedToolCalls = new ToolCallHistory(loopState.InvokedToolCalls);

        // Reject the first policy failure in request order.
        foreach (var call in pendingCalls.OrderBy(item => item.Ordinal))
        {
            // Reject tools absent from the dispatched tool surface.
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

            // Require semantic inspection before restricted text search.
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

            // Require edit feedback before code execution in a later batch.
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

            // Reject duplicate calls before accepting the batch.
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

            // Record semantic inspection for later calls in the same batch.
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
        // Reserve one correction and give each pending call a rejected result.
        var attemptNumber = correctiveTurns.BeginAttemptOrThrow(diagnostic, round.ModelRound, maximumModelRounds);
        var failureSummary = RequireCorrectiveMessages().CreateToolBatchFailureSummary(
            diagnostic.ToolOrdinal,
            diagnostic.ToolName,
            diagnostic.SafeMessage);

        // Correlate one rejected result with each pending assistant call.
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

        // Report the batch failure through ordinary correction activity.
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
        // Empty replies consume the same bounded corrective-turn allowance.
        const string safeReason = "The model response did not include assistant text or a tool request.";

        // Stop empty-response repair when no corrective round remains.
        if (!TryBeginCorrectiveTurn(correctiveTurns, round.ModelRound, maximumModelRounds, out var attemptNumber))
        {
            throw new MalformedModelOutputException(
                "The model response remained empty after the corrective-turn budget was exhausted.");
        }

        // Replace the empty group with repair instructions for the next round.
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
        // Sanitize and bound the reason before publishing correction activity.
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
        // Leave the response unchanged when no corrective turn remains.
        if (!TryBeginCorrectiveTurn(correctiveTurns, round.ModelRound, maximumModelRounds, out attemptNumber))
        {
            return false;
        }

        // Retain repair instructions instead of the rejected response group.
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
        // A correction must leave room for another model round.
        if (maximumModelRounds > 0 && modelRound >= maximumModelRounds)
        {
            attemptNumber = 0;
            return false;
        }

        return correctiveTurns.TryBeginAttempt(out attemptNumber);
    }

    private Task InvokeBeforeModelRequestHookAsync(
        ModelRequestHookBoundary boundary,
        CancellationToken cancellationToken)
        => boundary.BeforeAsync(_hooks, cancellationToken);

    private Task InvokeAfterModelRequestHookAsync(
        ModelRequestHookBoundary boundary,
        bool modelSucceeded,
        bool usageReported)
        => boundary.AfterAsync(_hooks, modelSucceeded, usageReported);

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
        // Bind context assembly to the active repository and session preferences.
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
        // Compaction needs a complete request layout and selected input budget.
        if (context?.Layout is not { } layout)
        {
            return;
        }

        // Capture pressure, candidate profile, and replay state for one assessment.
        loopState.IncrementAssessmentSequence();
        var outputReserve = _activeTurnCompactionPolicy.ResolveOutputReserve(
            context.ModelResolution?.EffectiveRequestOutputTokenReserve);
        var maximumInputTokens = context.Inspection.TokenBudget;
        var pressureInputBudget = context.ModelResolution is { } selectedResolution
            ? Math.Min(maximumInputTokens, selectedResolution.ContextWindow - outputReserve)
            : maximumInputTokens;
        var modelId = context.ModelResolution?.ModelId;
        int PressureTokens(ModelStreamRequest request, ModelWireEstimate estimate)
            => ModelWireEstimator.EstimatePressureInputTokens(estimate.WireInputTokens, request.Messages, modelId);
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
            // Keep evidence recovery available when the continuation retains receipts.
            var recoveryRequired = continuation.EvidenceReferences.Count > 0 || hasReceipts;

            // Require the recovery tool whenever retained receipts depend on it.
            if (recoveryRequired && activeTurnRecoveryDefinition is null)
            {
                throw new InvalidOperationException("Active-turn receipts require the historical evidence recovery tool.");
            }

            // Build the complete envelope used by ordinary request admission.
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

            // Validate rewritten replay on an isolated projection before activation.
            if (replayOriginalRequest is not null && !ReferenceEquals(continuation, visible) && loopState.TransientState.HasResponses)
            {
                request = request with { HistoryRewriteGeneration = loopState.HistoryRewriteGeneration + 1 };
                using var projection = loopState.TransientState.CreateHistoryRewrite(replayOriginalRequest, request);
                var prepared = ModelRequestPreparation.Prepare(_model, request with { TransientState = projection });

                // Reject rebuilt private replay that still exceeds context capacity.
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

        // Separate hard admission pressure from optional context-reduction economics.
        var ordinaryAdmission = ModelRequestAdmissionEstimator.Estimate(
            preparedOrdinaryAdmissionRequest);
        var ordinaryAdmissionStatus = registration.Budget.Check(
            ModelRequestAdmissionEstimator.ToBudgetDimensions(ordinaryAdmission));
        var hasRetentionPressure = loopState.HasRetentionPressure;
        var hasBudgetPressure = ordinaryAdmissionStatus.IsExhausted;
        var pressure = ActiveTurnPressure.AssessPrepared(
            _activeTurnCompactionPolicy,
            pressureInputBudget,
            beforeEstimate,
            preparedOrdinaryRequest.Messages,
            modelId,
            loopState.LastCheckpoint?.AfterPressureTokens,
            hasRetentionPressure,
            hasBudgetPressure);
        var hasContextPressure = pressure.HasContextPressure;
        var pressureTargetTokens = pressure.TargetTokens;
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
            // Complete each admitted activity at most once.
            if (!compactionActivityActive || compactionActivityProfileId is not { } activityProfileId)
            {
                return;
            }

            // Report token counts from the outcome that actually became active.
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
            // Reuse existing activity instead of publishing duplicate starts.
            if (compactionActivityActive)
            {
                return;
            }

            // Pair failed start publication with a completion event.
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
            // Publish assessment details and always finish its visible activity.
            try
            {
                // Skip inspection publication when no assembler owns its state.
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
                            status == ActiveTurnCompactionInspectionStatus.DeterministicReduction && pressure.UnderPressure,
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
                        PressureInputTokens = pressure.InputTokens,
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

        // Respect disabled compaction before attempting any reduction.
        if (!_activeTurnCompactionPolicy.Enabled)
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.Disabled,
                "Active-turn continuation compaction is disabled by host composition.");
            return;
        }

        // Prefer exact source reduction when it can avoid a summarizer call.
        var underPressure = pressure.UnderPressure;

        // Scan exact source only when recovery, pressure, and scan history permit it.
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
            deterministicProjection = new ActiveTurnSourceProjector(new SanitizedCodeExplorePrompts(RequirePrompts(), _sanitizer)).Propose(
                loopState.Groups,
                invocationContext.RepositoryPath,
                invocationContext.WorkspaceId,
                loopState.HistoryRewriteGeneration,
                cancellationToken);

            // Measure only a new nonempty source projection.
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
                var resolvesContextPressure = projectedEstimate.WireInputTokens <= pressureInputBudget
                    && (!hasContextPressure || PressureTokens(preparedProjectedRequest, projectedEstimate) < pressureTargetTokens);

                // Retain useful exact reduction for a later summary attempt.
                if (savings > 0)
                {
                    sourceProjectionForSummary = deterministicProjection;
                    sourceProjectionTools = projectedTools;
                }

                // Activate exact reduction only when capacity and budget both permit it.
                if (savings > 0 && resolvesContextPressure && !projectedAdmissionStatus.IsExhausted)
                {
                    // Publish projection activity under the ordinary profile when available.
                    if (ordinaryProfileId is { } activityProfileId)
                    {
                        await StartActivityAsync(activityProfileId);
                    }

                    using var replayProjection = loopState.TransientState.HasResponses
                        ? loopState.TransientState.CreateHistoryRewrite(preparedOrdinaryRequest, preparedProjectedRequest) : null;
                    _ = loopState.ActivateSourceProjection(deterministicProjection);

                    // Adopt the validated replay rewrite after projection activation.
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

        // Avoid summary work when current capacity is sufficient.
        if (!underPressure)
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.BelowPressure,
                "Model-aware pressure is below the active trigger and the complete request fits capacity and execution budgets.");
            return;
        }

        // Report disabled summary work when no compactor is configured.
        if (_activeTurnCompactor is null)
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.Disabled,
                "Exact source projection did not resolve pressure and no active-turn summarizer is composed.");
            return;
        }

        // Respect failure backoff when compaction is optional.
        if (!pressure.IsRequired && loopState.ConsumeBackoffRound())
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.Backoff,
                "A bounded active-turn candidate failure backoff is in effect.");
            return;
        }

        // Select only complete delivered groups with enough content to summarize.
        var eligiblePrefix = ActiveTurnCompactionCutSelector.SelectEligiblePrefix(
            loopState.Groups,
            _activeTurnCompactionPolicy,
            effectiveRetentionTargetTokens);

        // Report when no delivered prefix or selected profile can support a summary.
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

        // Avoid summary requests whose eligible content cannot meet minimum savings.
        if (!pressure.CanSummarize(eligiblePrefix, modelId))
        {
            await RecordAsync(
                ActiveTurnCompactionInspectionStatus.InsufficientSavings,
                $"Eligible activity is below the {pressure.MinimumSavingsTokens}-token minimum; no summary requested.");
            return;
        }

        // Cache continuation admission by the exact compacted group count.
        var profileId = ordinaryProfile.ProfileId;
        var continuationAdmissions = new Dictionary<int, ActiveTurnContinuationAdmission>();

        ActiveTurnContinuationAdmission ResolveContinuationAdmission(int compactedGroupCount)
        {
            // Measure each prefix once through shared request preparation.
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

        // Project source reductions separately for each eligible summary prefix.
        var taskContext = ActiveTurnTaskContextProjector.Project(
            registration.Task,
            _activeTurnCompactionPolicy);
        var projectedEligiblePrefixes = new Dictionary<
            int,
            IReadOnlyList<ActiveTurnContinuationGroup>>();

        // Build prefix-specific source views only when projection authority exists.
        if (sourceProjectionForSummary is not null && invocationContext is not null)
        {
            var summaryProjector = new ActiveTurnSourceProjector(new SanitizedCodeExplorePrompts(RequirePrompts(), _sanitizer));

            // Prepare an exact source projection for each eligible prefix length.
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

                // Leave prefixes unchanged when no exact reduction is available.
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

        // Bind summary work to frozen context and selected model constraints.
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

        // Admit summary and continuation costs together before provider execution.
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

        // Validate summary coverage and rebuilt admission before changing history.
        try
        {
            // Inspect coverage and admission only for completed summary candidates.
            if (result.Outcome == ActiveTurnCompactionOutcome.Completed
                && result.Summary is { } summary)
            {
                var priorGroupCount = request.PriorSummary?.CoveredGroupSequences.Count ?? 0;
                var compactedGroupCount = summary.CoveredGroupSequences.Count - priorGroupCount;

                // Require summary coverage of an exact nonempty eligible prefix.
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

                // Continue only when the candidate meets pressure and savings targets.
                if (pressure.Accepts(savings, PressureTokens(canonicalAfterRequest, canonicalAfterEstimate)))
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

                        // Stop when the original request also has no available budget.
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

                    // Reject rebuilt requests that exceed the remaining execution budget.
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
                        AfterPressureTokens = PressureTokens(preparedAfterRequest, afterEstimate),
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

                    // Adopt validated private replay only after summary activation.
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
                    $"The validated candidate did not meet the {pressure.MinimumSavingsTokens}-token net savings requirement.",
                    afterInputTokens: canonicalAfterEstimate.WireInputTokens);
                return;
            }

            // Retain original history and record backoff for rejected candidates.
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

            // Stop when neither ordinary nor compacted work fits the budget.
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
        // Update fallback details only when an assessment inspection exists.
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
        // Include frozen framing, tools, and continuation in one capacity estimate.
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
        // Bound admission with the maximum rendered summary for this exact prefix.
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

        // Treat preparation capacity failure as an inadmissible continuation.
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
        // Combine frozen context and continuation before measuring the final envelope.
        IReadOnlyList<ModelMessage> requestMessages =
        [
            .. context?.Messages ?? [],
            .. continuationMessages,
        ];
        var wireEstimate = context?.WireEstimate;
        var emergencyReductionApplied = false;

        // Reduce compatible history only; private replay requires a validated rewrite.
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

            // Require an explicit history rewrite when private replay exceeds capacity.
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
        // Source authority needs an existing tool context.
        if (invocationContext is null)
        {
            return null;
        }

        // Derive authority only from source that remains model-visible.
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
        // Leave context unchanged until a model budget is available.
        if (invocationContext is null || modelResolution is null)
        {
            return invocationContext;
        }

        // Reserve output capacity before advertising the effective input budget.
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
        // Sensitivity includes frozen context and retained continuation content.
        var constraints = (context?.ModelConstraints ?? new ModelSelectionConstraints()) with
        {
            ContainsSensitiveData = context?.ModelConstraints.ContainsSensitiveData == true || continuationContainsSensitiveData,
        };

        // Bind dispatch and admission metadata to the same selected request.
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
            // Admit summary and worst-case continuation against the same remaining budget.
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

            // Reject candidates whose continuation cannot fit capacity or budget.
            if (!continuationAdmission.FitsContextCapacity
                || status.IsExhausted)
            {
                return Task.FromResult(false);
            }

            return InvokeAsync();

            async Task<bool> InvokeAsync()
            {
                // Attach usage observation before the admitted provider call.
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

                // Run the ordinary request hook after usage submission is bound.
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
            // Settle request hooks even when usage accounting must run after failure.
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

                // Record absent compaction usage without an invented estimate.
                if (usage is null)
                {
                    _owner._sessionUsage?.ObserveMissing(
                        _registration.SessionId,
                        usageRequestId);
                }

                // Record reported compaction usage through the shared projection.
                else
                {
                    _owner._sessionUsage?.Observe(
                        _registration.SessionId,
                        usageRequestId,
                        usage);
                }

                // Charge actual usage and duration before permitting another request.
                var budgetUsage = _registration.Budget.Accrue(new BudgetDimensions(
                    ModelRequestAdmissionEstimator.SaturatingTokenTotal(
                        usage?.InputTokens ?? 0,
                        usage?.OutputTokens ?? 0),
                    1,
                    duration,
                    usage?.BudgetCost ?? 0));
                LastActualBudgetStatus = budgetUsage;
                _registration.ModelRequestWallClockAccrued += duration;

                // Stop further requests when compaction exhausts the budget.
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
            // Preserve candidate workload and repository identity at the hook boundary.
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
            // Retain delivered authority when private replay still depends on it.
            if (TransientState.HasResponses)
            {
                _contextBeforeRefresh ??= FrozenContext;
            }

            // Track the rewrite when invalidating context without private replay.
            else if (FrozenContext is not null)
            {
                HistoryRewriteGeneration++;
            }

            FrozenContext = null;
        }

        public ContextAssemblyResult RefreshContext(ContextAssemblyResult refreshed, int modelRound)
        {
            // Compare refreshed recall with delivered context before replacing metadata.
            var previous = _contextBeforeRefresh;
            _contextBeforeRefresh = null;
            var memoryMessages = refreshed.Messages?.Where(message => message.SectionId == "repository-memory").ToArray() ?? [];
            var memoryText = string.Join("\n", memoryMessages.Select(message => message.GetModelVisibleContent()));

            // Accept refreshed recall directly when no private replay depends on it.
            if (previous is null || !TransientState.HasResponses)
            {
                _memoryContextText = memoryText;
                return refreshed;
            }

            // Repository/provider authority changes require a new turn.
            var oldInstructions = Instructions(previous);
            var newInstructions = Instructions(refreshed);

            // Reject refreshed context that changes continuation authority.
            if (!oldInstructions.SequenceEqual(newInstructions)
                || previous.InstructionBundleDigest != refreshed.InstructionBundleDigest
                || previous.ProviderInstructions != refreshed.ProviderInstructions
                || previous.ModelResolution?.ProfileId != refreshed.ModelResolution?.ProfileId)
            {
                throw new ModelProviderException("Context refresh changed active continuation authority; start a fresh turn.");
            }

            // A recall lookup does not rewrite history. Keep the delivered prefix and private responses.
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

            // Publish refreshed recall metadata without replacing the active continuation authority.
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

            static IEnumerable<(ModelMessageRole Role, string SectionId, string Content)> Instructions(ContextAssemblyResult context) =>
                (context.Messages ?? []).Where(message => message.Role is ModelMessageRole.System or ModelMessageRole.Developer)
                    .Select(message => (message.Role, message.SectionId, message.GetModelVisibleContent()));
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
            // Skip replay retirement when no private response history remains.
            if (!TransientState.HasResponses)
            {
                return;
            }

            // Remove replay round bindings before clearing private state.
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
            // Require the exact oldest complete prefix and its matching checkpoint.
            ArgumentNullException.ThrowIfNull(summary);
            ArgumentNullException.ThrowIfNull(compactedPrefix);
            ArgumentNullException.ThrowIfNull(checkpoint);

            // Accept only a nonempty oldest prefix of retained groups.
            if (compactedPrefix.Count == 0
                || compactedPrefix.Count > _groups.Count
                || !_groups.Take(compactedPrefix.Count).SequenceEqual(compactedPrefix))
            {
                throw new InvalidOperationException(
                    "Only the exact oldest complete active-turn prefix can be activated.");
            }

            // Require the checkpoint to match this exact history rewrite.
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

            // Preserve evidence and live goal controls before removing compacted groups.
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
            // Reject malformed or duplicate assistant call identities.
            ArgumentNullException.ThrowIfNull(message);

            // Require a unique assistant tool-call identity.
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

            // Keep text and calls in their original assistant output order.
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
            // Retain at most one tool result for each host call identity.
            ArgumentNullException.ThrowIfNull(message);

            // Reject invalid roles, missing identities, and duplicate results.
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

            // Retain source references only while group capacity remains.
            if (_pendingSources.Count < _maximumSourcesPerGroup)
            {
                _pendingSources.Add(new PendingActiveTurnSource(toolCallId, kind, id));
            }
        }

        public void AddCurrentFileRead(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);

            // Retain unique file reads within the per-group source limit.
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
            // Prevent a new response from inheriting an incomplete prior group.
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
            // Text-only replies must not leave orphaned result or provenance state.
            if (_currentCalls.Count == 0)
            {
                // Reject result or provenance state without assistant calls.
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

            // Reject exchanges with unmatched call or result counts.
            if (_currentCalls.Count != _currentResults.Count)
            {
                throw new MalformedModelOutputException(
                    "The active-turn group contains an orphaned assistant call or tool result.");
            }

            // Correlate every result in call order before constructing and retaining the complete group.
            var results = new ModelMessage[_currentCalls.Count];

            // Correlate results in assistant call order.
            for (var index = 0; index < _currentCalls.Count; index++)
            {
                var call = _currentCalls[index];
                var toolCallId = call.ToolCallId ?? throw new UnreachableException();

                // Require each result to match the assistant call identity and tool.
                if (!_currentResults.TryGetValue(toolCallId, out var result)
                    || !string.Equals(call.ToolName, result.ToolName, StringComparison.Ordinal))
                {
                    throw new MalformedModelOutputException(
                        "The active-turn group contains a mismatched assistant call and tool result.");
                }

                results[index] = result;
            }

            // Bind provenance and result references to one stable group sequence.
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

            // Retain the complete exchange with measured size and delivery status.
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

            // Mark corrective exchanges for removal after delivery.
            if (purgeAfterCorrection)
            {
                _purgeableGroupSequences.Add(sequence);
            }

            // Request source projection only for newly retained read evidence.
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
            // Private replay requires a complete tool group before sealing.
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
            // A new goal revision retires summarized and retained live controls.
            if (goalChanged)
            {
                // Goal controls describe live state, not historical instructions. Remove them
                // from both retained groups and the compaction prefix before adding the new state.
                var rewritesDeliveredHistory = _summarizedGoalMessages.Count > 0;
                _summarizedGoalMessages = [];
                _goalTransitions.Clear();
                _groups.RemoveAll(group =>
                {
                    // Keep historical groups that are not live goal controls.
                    if (!group.ExcludeMessagesFromSummary)
                    {
                        return false;
                    }

                    rewritesDeliveredHistory |= group.WasDeliveredVerbatim;
                    return true;
                });

                // Advance rewrite state only when delivered controls were removed.
                if (rewritesDeliveredHistory)
                {
                    // Retire private replay before changing delivered goal controls.
                    if (TransientState.HasResponses)
                    {
                        ReleaseCompletedReplay();
                    }

                    // Invalidate projection state when no private replay remains.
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
                // Remove undelivered controls bound to the superseded profile.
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
            // Standalone context must not split an in-progress tool exchange.
            ArgumentNullException.ThrowIfNull(message);

            // Reject standalone messages during an unfinished tool exchange.
            if (_currentCalls.Count > 0
                || _currentResults.Count > 0
                || _pendingSources.Count > 0
                || _pendingFilesRead.Count > 0)
            {
                throw new InvalidOperationException(
                    "The current active-turn group must be empty before a standalone message is committed.");
            }

            // Retain the standalone message with its own group identity and size.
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

            // Track live goal messages separately from historical evidence.
            if (isLiveGoalMessage)
            {
                _goalTransitions.Add((sequence, message));
            }

            // Mark standalone corrections for later removal.
            if (purgeAfterCorrection)
            {
                _purgeableGroupSequences.Add(sequence);
            }
        }

        public bool ConsumeBackoffRound()
        {
            // Skip backoff consumption when no rounds remain.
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
            // Place summary and live goal controls before retained groups.
            var messages = new List<ModelMessage>();

            // Put the active summary and covered goal controls before raw groups.
            if (CompactionSummary is { } summary)
            {
                messages.Add(ActiveTurnSummaryFormatter.CreateMessage(
                    summary.Version,
                    summary.Content,
                    _prompts));
                messages.AddRange(_summarizedGoalMessages);
            }

            // Keep undelivered groups identifiable for capacity fallback protection.
            int? firstNeverDeliveredMessageIndex = null;

            // Append retained groups in their original order.
            foreach (var group in _groups)
            {
                // Mark the first never-delivered message boundary.
                if (!group.WasDeliveredVerbatim && firstNeverDeliveredMessageIndex is null)
                {
                    firstNeverDeliveredMessageIndex = messages.Count;
                }

                messages.AddRange(projection?.GroupMessages.GetValueOrDefault(group.Sequence)
                    ?? group.Messages);
            }

            // Grant recovery only for evidence represented by retained groups.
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
            // Preview replacement without changing active summary or group state.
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

            // Preserve delivery boundaries and projected messages after the selected prefix.
            int? firstNeverDeliveredMessageIndex = null;

            // Append only groups after the preview's compacted prefix.
            foreach (var group in _groups.Skip(compactedGroupCount))
            {
                // Record the first group that still needs provider delivery.
                if (!group.WasDeliveredVerbatim && firstNeverDeliveredMessageIndex is null)
                {
                    firstNeverDeliveredMessageIndex = messages.Count;
                }

                messages.AddRange((sourceProjection ?? _sourceProjection)?.GroupMessages.GetValueOrDefault(group.Sequence)
                    ?? group.Messages);
            }

            // Align recovery references with the preview's retained groups.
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
            // Identical projections do not require a history rewrite.
            ArgumentNullException.ThrowIfNull(projection);

            // Avoid rewriting history for an unchanged projection.
            if (string.Equals(_sourceProjection?.Identity, projection.Identity, StringComparison.Ordinal))
            {
                return false;
            }

            // Invalidate replay when a new projection changes active history.
            _sourceProjection = projection;
            TransientState.Clear();
            HistoryRewriteGeneration++;
            return true;
        }

        public bool BeginSourceProjectionAttempt(string identity)
        {
            // Skip repeated scans of the same source and admission state.
            ArgumentException.ThrowIfNullOrWhiteSpace(identity);

            // Skip projection scans already attempted for this exact input.
            if (string.Equals(_sourceProjectionAttemptIdentity, identity, StringComparison.Ordinal))
            {
                return false;
            }

            // Mark scan input as observed before beginning projection work.
            HasPendingSourceEvidence = false;
            _sourceProjectionAttemptIdentity = identity;
            return true;
        }

        public void IncrementRetainedToolCalls()
        {
            _retainedToolCalls++;

            // Reject retained call counts above the host limit.
            if (_maximumRetainedToolCalls > 0 && _retainedToolCalls > _maximumRetainedToolCalls)
            {
                throw new MalformedModelOutputException(
                    "The model exceeded the host's maximum retained tool-call count.");
            }
        }

        public void MarkGroupsDelivered(long throughSequence)
        {
            // Mark only groups included in the dispatched request as delivered.
            for (var index = 0; index < _groups.Count; index++)
            {
                // Stop before groups outside the dispatched request.
                if (_groups[index].Sequence > throughSequence)
                {
                    break;
                }

                // Update only groups not already marked as delivered.
                if (!_groups[index].WasDeliveredVerbatim)
                {
                    _groups[index] = _groups[index] with { WasDeliveredVerbatim = true };
                }
            }
        }

        public void PurgeCorrectionGroups()
        {
            // Avoid a history rewrite when no correction groups remain.
            if (_purgeableGroupSequences.Count == 0)
            {
                return;
            }

            // Invalidate projection only when correction removal changes history.
            var removed = _groups.RemoveAll(group => _purgeableGroupSequences.Contains(group.Sequence));
            _purgeableGroupSequences.Clear();

            // Invalidate projection only when correction removal changed history.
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
            // Reuse prior controls when no newer goal transition is covered.
            if (_goalTransitions.Count == 0 || _goalTransitions[0].Sequence > throughSequence)
            {
                return _summarizedGoalMessages;
            }

            // Retain the latest covered objective or clear state and its instructions.
            ModelMessage? objectiveOrClear = null;
            ModelMessage? instructions = null;

            // Process prior controls and newer covered transitions in order.
            foreach (var message in _summarizedGoalMessages.Concat(_goalTransitions.TakeWhile(transition => transition.Sequence <= throughSequence).Select(transition => transition.Message)))
            {
                // Apply each covered goal transition by its section role.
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

            // Return no goal controls when no objective or clear state survives.
            if (objectiveOrClear is null)
            {
                return [];
            }

            return instructions is null ? [objectiveOrClear] : [objectiveOrClear, instructions];
        }

        private void FlushCurrentAssistantText()
        {
            // Leave empty assistant text out of retained history.
            if (_currentAssistantText.Length == 0)
            {
                return;
            }

            _currentAssistantMessages.Add(CreateVisibleAssistantMessage(_currentAssistantText.ToString()) with { ModelRound = _currentModelRound });
            _currentAssistantText.Clear();
        }

        private static IEnumerable<EvidenceId> GetEvidenceIds(IEnumerable<ActiveTurnContinuationGroup> groups)
        {
            // Include direct result identities and retained source provenance.
            foreach (var group in groups)
            {
                // Collect direct result evidence identities.
                foreach (var result in group.Results)
                {
                    // Yield result evidence when a stored identity is present.
                    if (result.EvidenceId is { } id)
                    {
                        yield return id;
                    }
                }

                // Collect evidence identities from retained provenance.
                foreach (var source in group.Sources)
                {
                    // Yield valid evidence identities from source references.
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
            // Check for visible output without allocating a string copy.
            for (var index = 0; index < text.Length; index++)
            {
                // Stop at the first visible character.
                if (!char.IsWhiteSpace(text[index]))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
