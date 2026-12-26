namespace Threadsmith.Execution;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;
using Threadsmith.Models;

/// <content>Handles the natural foreground exit while a live goal is active.</content>
public sealed partial class SessionApplication
{
    private const string _goalSection = "session-goal";
    private const string _goalContextSection = "session-goal-context";
    private const string _goalClearedSection = "session-goal-cleared";
    private const string GoalFinishedStatement = "All requested work is complete.";
    private const string GoalUnfinishedStatement = "Requested work remains.";

    private static readonly TimeSpan _assessmentShutdownTimeout = TimeSpan.FromSeconds(5);
    private readonly Lock _assessmentGate = new();
    private readonly Dictionary<SessionId, Dictionary<TaskCompletionSource, TaskCompletionSource>> _assessmentSlots = [];
    private int _assessmentShutdownExpired;

    private async Task JoinGoalAssessmentsAsync(CancellationToken cancellationToken)
    {
        // Capture active settlements without holding the gate while waiting.
        Task[] assessments;
        lock (_assessmentGate)
        {
            assessments = [.. _assessmentSlots.Values.SelectMany(slots => slots.Values.Select(retired => retired.Task))];
        }

        // Bound shutdown waiting and report unfinished settlement.
        try
        {
            await Task.WhenAll(assessments).WaitAsync(_assessmentShutdownTimeout, _outputClock, cancellationToken);
        }
        catch (TimeoutException)
        {
            Volatile.Write(ref _assessmentShutdownExpired, 1);
            _logger.LogWarning("Goal assessment cleanup did not finish before shutdown.");
        }
    }

    private void CommitGoalContext(ConversationLoopState loop, int round, LiveSession? session, bool goalChanged, bool continuing)
    {
        // Replace obsolete goal controls before retaining the current objective.
        loop.RetireGoalMessages(goalChanged);

        // Commit the replacement goal only when a new active goal exists.
        if (goalChanged && session?.Goal is { } goal)
        {
            var message = new ModelMessage
            {
                Role = ModelMessageRole.User,
                SectionId = _goalSection,
                Content = [new ModelContentPart { Content = JsonSerializer.Serialize(new { userGoal = _sanitizer.Sanitize(goal) }) }],
            };
            loop.CommitStandaloneMessage(round, message, purgeAfterCorrection: false);
        }

        // Supply current goal status and continuation instructions as host context.
        var instructions = _prompts.Render(PromptFileNames.ContextGoalWorkContext, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FinishedStatement"] = GoalFinishedStatement,
            ["UnfinishedStatement"] = GoalUnfinishedStatement,
        });
        var status = JsonSerializer.Serialize(new { goalActive = session?.Goal is not null, continuing });
        var contextMessage = new ModelMessage
        {
            Role = ModelMessageRole.HostContext,
            SectionId = session is null ? _goalClearedSection : _goalContextSection,
            Content = [new ModelContentPart { Content = $"{instructions.TrimEnd()}\n\n{status}" }],
        };
        loop.CommitStandaloneMessage(round, contextMessage, purgeAfterCorrection: false);
    }

    private async Task<bool> ContinueGoalAsync(ConversationRoundOutcome outcome, ConversationLoopState loopState, LiveSession goal, CancellationToken cancellationToken)
    {
        // Retain the captured goal revision and answer across boundary retries.
        var round = outcome.DispatchedRound;
        var registration = round.Registration;
        var sessionId = registration.SessionId;
        var replaced = goal.GoalReplaced ?? throw new InvalidOperationException("Missing active goal.");
        var retained = outcome.TextRetainedInToolGroup;

        // Retain visible answer text only once across boundary retries.
        void RetainAnswer()
        {
            // Skip text that is already retained or empty.
            if (!retained && !string.IsNullOrWhiteSpace(outcome.TextOutput))
            {
                loopState.CommitStandaloneMessage(round.ModelRound, CreateVisibleAssistantMessage(outcome.TextOutput), purgeAfterCorrection: false);
                retained = true;
            }
        }

        // Recheck steering and goal replacement before each completion decision.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var steering = await _steering.PauseParentAtBoundaryAsync(sessionId, round.RunId, cancellationToken);

            // Deliver steering before assessing goal completion.
            if (steering.Count > 0)
            {
                RetainAnswer();
                await CommitRunSteeringAsync(round.RunId, registration, loopState, round.ModelRound, steering, cancellationToken);
                return true;
            }

            // Stop assessment of a retired goal revision.
            if (!_sessions.TryGetValue(sessionId, out var current) || current.GoalReplaced != replaced)
            {
                RetainAnswer();
                return current?.Goal is not null;
            }

            // Pause goals when the provider did not finish its reply.
            if (outcome.FinishReason != ModelFinishReason.Stop)
            {
                // Preserve partial results before pausing, without committing goal completion.
                if (outcome.FinishReason == ModelFinishReason.Length)
                {
                    await PublishDeferredAnswerAsync(outcome, cancellationToken);
                }

                await ShowGoalResultAsync(round, "Goal paused: the provider did not confirm a complete reply.", cancellationToken);
                return false;
            }

            // Capture the pause signal for the exact goal assessment boundary.
            var pause = Task.CompletedTask;

            // Retry when steering has already moved this goal boundary.
            if (!_steering.AtGoalBoundary(round.RunId, signal =>
            {
                pause = signal;
                return true;
            }))
            {
                continue;
            }

            // Read an explicit terminal marker or assess the reply while retaining the captured goal boundary.
            var reply = outcome.TextOutput.TrimEnd();
            var lastLine = reply[(reply.LastIndexOf('\n') + 1)..];
            bool? moreWork;

            // Read a separate unfinished-work marker from the reply tail.
            if (lastLine == GoalUnfinishedStatement)
            {
                // A reply consisting of the requested literal sentence is answer content,
                // not a separate status line. Keep trusting the marker when it stands on its own as status.
                moreWork = !reply.TrimStart().Equals(GoalUnfinishedStatement, StringComparison.Ordinal)
                    || !(current.Goal?.Contains(GoalUnfinishedStatement, StringComparison.OrdinalIgnoreCase) == true
                        || registration.Task.Intent.Contains(GoalUnfinishedStatement, StringComparison.OrdinalIgnoreCase)
                        || registration.MemoryCurrentInstruction?.Contains(GoalUnfinishedStatement, StringComparison.OrdinalIgnoreCase) == true);
            }

            // Accept the explicit finished-work marker.
            else if (lastLine == GoalFinishedStatement)
            {
                moreWork = false;
            }

            // Assess unmarked replies through the configured status provider.
            else
            {
                registration.EvaluatingGoal = true;
                try
                {
                    moreWork = await ReadContinuationStatusAsync(round, goal, replaced, reply, pause, cancellationToken);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested || pause.IsCompleted
                    || !_sessions.TryGetValue(sessionId, out var live) || live.GoalReplaced != replaced)
                {
                    // The provider or its settlement hook failed for a retired assessment.
                    cancellationToken.ThrowIfCancellationRequested();
                    moreWork = null;
                }

                registration.EvaluatingGoal = false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Discard an assessment retired by steering or goal replacement.
            if (pause.IsCompleted || replaced.Task.IsCompleted || !_sessions.TryGetValue(sessionId, out var assessed) || assessed.GoalReplaced != replaced)
            {
                continue;
            }

            // Recheck feedback that arrived during a nonterminal assessment before releasing its reply.
            if (moreWork is not false)
            {
                // Yield when another run owns the feedback review.
                if (_sourceEdits?.IsGoalFeedbackClaimedByAnotherRun(sessionId, round.RunId) == true)
                {
                    await ShowGoalResultAsync(round, "Goal paused: another run is reviewing new edit diagnostics.", cancellationToken);
                    return false;
                }

                // Continue work when this run still needs to review edit feedback.
                if (_sourceEdits?.HasUnreviewedGoalFeedback(sessionId, round.RunId) == true)
                {
                    RetainAnswer();
                    return true;
                }
            }

            // Publish the worker's question before yielding the goal to the user.
            if (moreWork is null)
            {
                await PublishDeferredAnswerAsync(outcome, cancellationToken);
                await ShowGoalResultAsync(round, "Goal paused: completion could not be confirmed. The goal remains active.", cancellationToken);
                return false;
            }

            // Commit completion only against the same goal revision and a settled feedback-review obligation.
            var terminal = !moreWork.Value;
            var otherFeedbackReviewer = false;
            var feedbackPending = false;
            var goalGate = _goalGates.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
            await goalGate.WaitAsync(cancellationToken);
            try
            {
                // Arbitrate completion against the same live goal and feedback state.
                if (!_steering.AtGoalBoundary(
                    round.RunId,
                    _ => !pause.IsCompleted && !cancellationToken.IsCancellationRequested
                    && (terminal
                        ? registration.CancellationLifetime.TryCommitTerminal(TryFinishGoal)
                        : _sessions.TryGetValue(sessionId, out var latest) && latest.GoalReplaced == replaced),
                    terminal))
                {
                    // Pause when another run must finish feedback review.
                    if (otherFeedbackReviewer)
                    {
                        await ShowGoalResultAsync(round, "Goal paused: another run is reviewing new edit diagnostics.", cancellationToken);
                        return false;
                    }

                    // Keep the goal active until new diagnostics are reviewed.
                    if (feedbackPending)
                    {
                        // Pause instead of exceeding the model round limit.
                        if (_limits.MaxModelRounds > 0 && round.ModelRound >= _limits.MaxModelRounds)
                        {
                            await ShowGoalResultAsync(round, "Goal paused: new edit diagnostics need review before the goal can finish.", cancellationToken);
                            return false;
                        }

                        // The usual work-round boundary delivers the newer feedback. Do not
                        // spend an automatic continuation on an outstanding review obligation.
                        RetainAnswer();
                        return true;
                    }

                    continue;
                }

                bool TryFinishGoal()
                {
                    // Finish only the captured revision with no outstanding feedback review.
                    if (!_sessions.TryGetValue(sessionId, out var latest) || latest.GoalReplaced != replaced)
                    {
                        return false;
                    }

                    otherFeedbackReviewer = _sourceEdits?.IsGoalFeedbackClaimedByAnotherRun(sessionId, round.RunId) == true;
                    feedbackPending = !otherFeedbackReviewer && _sourceEdits?.HasUnreviewedGoalFeedback(sessionId, round.RunId) == true;
                    return !otherFeedbackReviewer && !feedbackPending;
                }

                // Persist completion before clearing the active goal.
                if (terminal)
                {
                    // Terminal arbitration wins before I/O, but no completion is published or
                    // live goal cleared until the durable revision has committed successfully.
                    await PersistGoalAsync(sessionId, goal.GoalRevision, null, cancellationToken);
                    var latest = _sessions[sessionId];
                    _sessions[sessionId] = latest with { Goal = null, GoalReplaced = null, GoalRevision = checked(latest.GoalRevision + 1) };
                    replaced.TrySetResult();
                    registration.GoalResultCommitted = true;
                    return false;
                }
            }
            finally
            {
                goalGate.Release();
            }

            // The assessed response describes remaining work and may precede the continuation notice.
            await PublishDeferredAnswerAsync(outcome, cancellationToken);

            // Pause when the ordinary work-round budget is exhausted.
            if (_limits.MaxModelRounds > 0 && round.ModelRound >= _limits.MaxModelRounds)
            {
                await ShowGoalResultAsync(round, "Goal paused: the model round limit was reached.", cancellationToken);
                return false;
            }

            // Require user input after the automatic continuation limit.
            if (registration.GoalContinuations >= _limits.MaxGoalContinuations)
            {
                var notice = $"Goal paused: the limit of {_limits.MaxGoalContinuations} automatic continuations was reached. The goal remains active. Submit continue to resume.";
                await ShowGoalResultAsync(round, notice, cancellationToken);
                return false;
            }

            // Retain the answer and request the next ordinary work round.
            registration.GoalContinuations++;
            RetainAnswer();
            registration.ContinueUnfinishedGoal = true;
            await ShowGoalResultAsync(round, "Continuing to work toward the goal.", cancellationToken);
            return true;
        }
    }

    private async Task ShowGoalResultAsync(ConversationRound round, string text, CancellationToken cancellationToken)
    {
        var safe = _sanitizer.Sanitize(text);
        await ArchiveVisibleMessageAsync(round.Registration.SessionId, round.RunId, ConversationRole.Assistant, safe, cancellationToken);
        await PublishGoalResultAsync(round, safe, cancellationToken);
    }

    private Task PublishGoalResultAsync(ConversationRound round, string text, CancellationToken cancellationToken)
    {
        return _events.PublishAsync(new ModelOutputObserved(round.Registration.SessionId, DateTimeOffset.UtcNow, $"\n\n{text}\n"), cancellationToken);
    }

    private async Task<bool?> ReadContinuationStatusAsync(
        ConversationRound round,
        LiveSession goal,
        TaskCompletionSource replaced,
        string reply,
        Task pause,
        CancellationToken cancellationToken)
    {
        // Apply receiving-profile sensitivity and cost policy before assessment.
        var provider = _goalAssessmentProvider ?? throw new InvalidOperationException("The configured goal status provider is unavailable.");
        var work = round.ModelRequest;
        var profile = _activeTurnCompactionProfile;
        var sensitive = work.ContainsSensitiveData || work.SelectionConstraints.ContainsSensitiveData;
        var cost = profile is null ? work.AdmissionCost : profile.Cost;

        // Reject assessment requests outside sensitivity or cost policy.
        if ((sensitive && profile?.SensitiveDataPolicy == ModelSensitiveDataPolicy.Prohibited)
            || (work.SelectionConstraints.MaximumCombinedCostPerMillionTokens is { } max
                && (cost?.AdmissionCombinedPerMillionTokens is not { } rate || rate > max)))
        {
            throw new ModelProviderException("The goal continuation check is not allowed by the receiving profile or cost policy.");
        }

        // Bind activity, hooks, and usage to this assessment and goal revision.
        var profileId = profile?.ProfileId ?? work.ResolvedProfileId;
        using var scope = _prompts.BeginModelScope(profileId);

        var registration = round.Registration;
        var session = registration.SessionId;
        var id = Guid.NewGuid();
        var usageId = new ModelRequestUsageId(round.RunId, "goal-assessment", round.ModelRound - 1, id);
        var workload = profile is null ? work.WorkloadClass : WorkloadClass.Summary;
        var boundary = new ModelRequestHookBoundary(session, round.RunId, round.InvocationContext?.RepositoryPath, id, round.ModelRound - 1, "goal-assessment", workload, sensitive, 0);
        var activity = new GoalAssessmentActivity(session, DateTimeOffset.UtcNow, round.RunId, goal.GoalRevision, id, true) { ProfileId = profileId, Continuations = registration.GoalContinuations };
        CheckRunWallClockBudget(registration);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_assessmentGate)
        {
            // Create the per-session assessment slot map when needed.
            if (!_assessmentSlots.TryGetValue(session, out var slots))
            {
                slots = [];
                _assessmentSlots.Add(session, slots);
            }

            // Permit one replacement revision while the interrupted provider drains.
            if (slots.Count >= 2 || !slots.TryAdd(replaced, retired))
            {
                return null;
            }
        }

        // Keep phase ownership until settlement completes or leaves the foreground.
        var stop = new CancellationTokenSource();
        Task? pending = null;
        Task? before = null;
        var budget = new ModelRequestBudgetUsage();
        var observed = false;
        bool? result = null;
        var exhausted = false;
        var activityStarted = false;
        var watch = new Stopwatch();
        var cancellation = Task.CompletedTask;
        bool IsStale() => pause.IsCompleted || !_sessions.TryGetValue(session, out var live) || live.GoalReplaced != replaced;
        try
        {
            // Skip provider work for a retired assessment.
            if (IsStale())
            {
                return null;
            }

            // Select reasoning and response limits for the receiving profile.
            var resolution = round.Context?.ModelResolution;
            var supportsReasoningOff = profile is null ? resolution?.SupportsReasoningOff : profile.SupportsReasoningOff;
            var defaultReasoning = profile?.ReasoningLevel ?? resolution?.DefaultReasoningLevel ?? work.ReasoningLevel;
            var reasoning = supportsReasoningOff == true ? ReasoningLevel.None : defaultReasoning;

            // Required thinking shares the response cap with the verdict. Do not use the
            // small verdict-only cap on profiles that cannot turn thinking off.
            var reserve = Math.Min(reasoning == ReasoningLevel.None ? 64 : 4096, profile?.OutputReserveTokens ?? work.MaximumOutputTokens ?? 4096);
            var outputCeiling = profile is not null
                ? profile.EnforcesRequestOutputTokenLimit ? reserve : profile.MaximumOutputTokens
                : resolution is not null ? ResolveAdmissionOutputCeiling(resolution, reserve) : work.AdmissionOutputTokenCeiling ?? reserve;
            var window = profile?.ContextWindowTokens ?? work.AdmissionContextWindowTokens;
            var instructions = profile is null ? work.ProviderInstructions : profile.ProviderInstructions?.Resolve(_prompts);
            var system = new ModelMessage { Role = ModelMessageRole.System, SectionId = "goal-assessment", Content = [new ModelContentPart { Content = _prompts.Get(PromptFileNames.ContextGoalContinuationStatus) }] };
            var template = new ModelStreamRequest
            {
                RunId = round.RunId,
                Input = string.Empty,
                ResolvedProfileId = profileId,
                ReasoningLevel = reasoning,
                WorkloadClass = workload,
                ContainsSensitiveData = sensitive,
                SelectionConstraints = new ModelSelectionConstraints { ContainsSensitiveData = sensitive, MaximumCombinedCostPerMillionTokens = work.SelectionConstraints.MaximumCombinedCostPerMillionTokens },
                IncludeReasoningText = false,
                AllowMultipleToolCalls = false,
                ProviderInstructions = instructions,
                AdmissionCost = cost,
                MaximumOutputTokens = reserve,
                AdmissionContextWindowTokens = window,
                AdmissionOutputTokenCeiling = outputCeiling,
            };
            var request = PrepareGoalStatusRequest(provider, template, system, _sanitizer.Sanitize(reply), cancellationToken);

            // Keep the goal active when no valid assessment request fits.
            if (request is null)
            {
                // Missing or unclassifiable output is not evidence that the goal is complete.
                return null;
            }

            // Admit the assessment and join its before-hook unless steering or goal replacement retires it.
            ModelRequestBudgetUsage.CheckAdmission(registration.Budget, request);
            before = InvokeBeforeModelRequestHookAsync(boundary, stop.Token);
            pending = before;

            // Abandon the before-hook result when the assessment is retired.
            if (await Task.WhenAny(pending, pause, replaced.Task).WaitAsync(cancellationToken) != pending)
            {
                return null;
            }

            await pending;
            cancellationToken.ThrowIfCancellationRequested();

            // Recheck the goal after the before-hook completes.
            if (IsStale())
            {
                return null;
            }

            // Publish the admitted request and charge reported usage during assessment.
            CheckRunWallClockBudget(registration);
            request = _sessionUsage?.ObservePreparedRequest(session, usageId, request, window) ?? request;
            activityStarted = true;
            await _events.PublishAsync(activity, cancellationToken);
            void ObserveUsage(ModelUsage usage)
            {
                observed = true;
                _sessionUsage?.Observe(session, usageId, usage);

                // Stop assessment when reported usage exhausts the run budget.
                if (budget.Accrue(registration.Budget, usage).IsExhausted)
                {
                    throw new BudgetExceededException("The goal continuation check exhausted the run budget.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Recheck the goal before starting the provider stream.
            if (IsStale())
            {
                return null;
            }

            // Abandon the verdict when steering or goal replacement wins the race.
            budget.Start(registration.Budget, request);
            watch.Start();
            var read = ReadStatusAsync(provider, request, ObserveUsage, stop.Token);
            pending = read;

            // Discard the verdict when steering or goal replacement finishes first.
            if (await Task.WhenAny(read, pause, replaced.Task).WaitAsync(cancellationToken) != read)
            {
                return null;
            }

            result = await read;
        }
        finally
        {
            // Cancel provider work that is still active at settlement.
            if (pending is { IsCompleted: false })
            {
                cancellation = stop.CancelAsync();
            }

            try
            {
                // Finish activity and elapsed-time accounting for admitted requests.
                if (activityStarted)
                {
                    await _events.PublishAsync(activity with { OccurredAt = DateTimeOffset.UtcNow, Started = false, Outcome = pause.IsCompleted || replaced.Task.IsCompleted || cancellationToken.IsCancellationRequested ? "Interrupted" : result switch { true => "Continue", false => "Stop", null => "Failed" } }, CancellationToken.None);

                    var elapsed = watch.Elapsed;
                    registration.ModelRequestWallClockAccrued += elapsed;
                    exhausted = registration.Budget.Accrue(new BudgetDimensions(0, 0, elapsed)).IsExhausted;
                }
            }
            finally
            {
                // Transfer unfinished settlement out of the foreground without releasing its assessment slot early.
                var settlement = SettleAsync();
                var foregroundOwnsSettlement = false;
                try
                {
                    foregroundOwnsSettlement = await Task.WhenAny(settlement, pause, replaced.Task).WaitAsync(cancellationToken) == settlement;

                    // Join settlement when the foreground still owns it.
                    if (foregroundOwnsSettlement)
                    {
                        await settlement;
                    }
                }
                finally
                {
                    // Observe unfinished settlement outside the foreground.
                    if (!foregroundOwnsSettlement)
                    {
                        _ = ObserveDetachedGoalSettlementAsync(settlement);
                    }
                }
            }
        }

        // Report elapsed-time budget exhaustion after settlement is arranged.
        if (exhausted)
        {
            throw new BudgetExceededException("The goal continuation check exhausted the run budget.");
        }

        return result;

        async Task SettleAsync()
        {
            try
            {
                // Observe the discarded provider phase before releasing resources.
                if (pending is not null)
                {
                    // Observe the previous phase, including faults, without adopting a discarded result.
#pragma warning disable VSTHRD003 // These tasks were started by this assessment before ownership passed to settlement.
                    await Task.WhenAll(pending, cancellation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#pragma warning restore VSTHRD003
                }

                // Complete accounting before releasing the assessment slot.
                budget.Finish(registration.Budget);

                // Skip publication after the shutdown settlement limit expires.
                if (Volatile.Read(ref _assessmentShutdownExpired) != 0)
                {
                    return;
                }

                // Mark admitted requests that supplied no usage report.
                if (budget.HasStarted && !observed)
                {
                    _sessionUsage?.ObserveMissing(session, usageId);
                }

                // Run the after-hook only after a successful before-hook.
                if (before?.IsCompletedSuccessfully == true)
                {
                    await InvokeAfterModelRequestHookAsync(boundary, result is not null, observed);
                }
            }
            finally
            {
                // Release provider resources and signal retirement under the assessment gate.
                stop.Dispose();
                lock (_assessmentGate)
                {
                    var slots = _assessmentSlots[session];
                    slots.Remove(replaced);

                    // Remove the session map after its final assessment retires.
                    if (slots.Count == 0)
                    {
                        _assessmentSlots.Remove(session);
                    }

                    retired.TrySetResult();
                }
            }
        }
    }

    private async Task ObserveDetachedGoalSettlementAsync(Task settlement)
    {
        // Observe transferred settlement failures without changing the foreground result.
        try
        {
#pragma warning disable VSTHRD003 // The foreground transfers ownership here on interruption.
            await settlement;
#pragma warning restore VSTHRD003
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Could not complete detached goal assessment accounting: {FailureType}", exception.GetType().Name);
        }
    }

    private static ModelStreamRequest? PrepareGoalStatusRequest(
        IModelProvider provider,
        ModelStreamRequest template,
        ModelMessage system,
        string reply,
        CancellationToken cancellationToken)
    {
        // Require room for input and a nonempty reply before selecting an excerpt.
        const int maximumExcerptCharacters = 8192;
        var window = template.AdmissionContextWindowTokens ?? int.MaxValue;
        var reserve = template.MaximumOutputTokens.GetValueOrDefault();

        // Require a reply and input capacity beyond the output reserve.
        if (window <= reserve || reply.Length == 0)
        {
            return null;
        }

        // Prefer the full reply when it fits the bounded prepared request.
        var characterLimit = (int)Math.Min(maximumExcerptCharacters, 4L * (window - reserve));
        var earliest = Math.Max(0, reply.Length - characterLimit);

        // Use the full reply when it fits provider admission.
        if (earliest == 0 && TryPrepare(0) is { } full)
        {
            return full;
        }

        // Keep complete trailing lines or sentences. An arbitrary cut could drop a negation
        // or manufacture a continuation statement from the middle of a word.
        var starts = new List<int>();

        // Collect complete sentence and line boundaries in the bounded tail.
        for (var offset = Math.Max(1, earliest); offset < reply.Length; offset++)
        {
            var previous = reply[offset - 1];

            // Admit cuts only after a line break or sentence terminator.
            if (previous is '\n' or '\r' or '\u2028' or '\u2029' or '。' or '！' or '？'
                || (previous is '.' or '!' or '?' && char.IsWhiteSpace(reply[offset])))
            {
                starts.Add(offset);
            }
        }

        // Find the longest complete trailing excerpt that the provider can admit.
        ModelStreamRequest? best = null;
        var low = 0;
        var high = starts.Count - 1;

        // Search candidate boundaries for the longest admitted tail.
        while (low <= high)
        {
            // Usually the entire bounded tail fits on the first attempt.
            var index = low == 0 && best is null ? 0 : low + ((high - low) / 2);

            // Retain an admitted tail and try an earlier boundary.
            if (TryPrepare(starts[index]) is { } candidate)
            {
                best = candidate;
                high = index - 1;
            }

            // Try a shorter tail when the current candidate does not fit.
            else
            {
                low = index + 1;
            }
        }

        return best;

        ModelStreamRequest? TryPrepare(int start)
        {
            // Ignore whitespace-only excerpts before measuring provider framing.
            cancellationToken.ThrowIfCancellationRequested();

            // Reject excerpts with no visible reply text.
            if (reply.AsSpan(start).IsWhiteSpace())
            {
                return null;
            }

            // Mark omitted prefixes and measure the exact provider-prepared envelope.
            var input = start == 0
                ? JsonSerializer.Serialize(new { reply })
                : JsonSerializer.Serialize(new { replyPrefixOmitted = true, reply = reply[start..] });
            ModelMessage[] messages = [system, new() { Role = ModelMessageRole.User, SectionId = "goal-reply", Content = [new ModelContentPart { Content = input }] }];
            var estimate = ModelWireEstimator.Estimate(messages, [], ToolTransportMode.Native, 0, reserve, template.ProviderInstructions);
            var prepared = ModelRequestPreparation.Prepare(provider, template with { Input = input, Messages = messages, WireEstimate = estimate });
            return prepared.WireEstimate?.TotalCapacityTokens <= window ? prepared : null;
        }
    }

    private static async Task<bool?> ReadStatusAsync(IModelProvider provider, ModelStreamRequest request, Action<ModelUsage> observeUsage, CancellationToken cancellationToken)
    {
        // Collect only a bounded plain-text verdict while observing provider usage.
        var text = new StringBuilder();
        ModelFinishReason? finish = null;
        var invalid = false;

        // Read bounded verdict text and account for each usage report.
        await foreach (var chunk in provider.StreamAsync(request, cancellationToken).WithCancellation(cancellationToken))
        {
            // Forward provider usage to the assessment budget.
            if (chunk.Usage is { } usage)
            {
                observeUsage(usage);
            }

            invalid |= chunk.Output is not null || chunk.GeneratedImage is not null || chunk.ResponseEnvelope is not null || chunk.Text?.Length > 64 - text.Length;

            // Append text only while the response remains a valid verdict.
            if (!invalid)
            {
                text.Append(chunk.Text);
            }

            finish = chunk.FinishReason ?? finish;
        }

        // Trust only an exact verdict from a complete, valid response.
        cancellationToken.ThrowIfCancellationRequested();

        // Read status only from a complete plain-text response.
        if (!invalid && finish == ModelFinishReason.Stop)
        {
            // Map the exact supported verdicts to continuation state.
            switch (text.ToString().Trim())
            {
                case "STOP":
                    return false;
                case "CONTINUE":
                    return true;
                case "WAIT":
                    return null;
            }
        }

        throw new InvalidDataException("Could not read the worker's continuation status. The goal remains active.");
    }
}
