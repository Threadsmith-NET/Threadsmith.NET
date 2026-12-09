namespace Threadsmith.Interaction.Coordination;

using System.Text;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Markdown;
using Threadsmith.Interaction.Presentation;

/// <summary>Owns the ordered conversation text produced from live domain events.</summary>
internal sealed class ConversationTranscript
{
    private readonly TuiResourceLimits _limits;

    private readonly StringBuilder _reasoning = new();
    private readonly bool _showOperationDurations;
    private readonly Func<bool> _inspectCodeExploreOutput;
    private readonly StringBuilder _text;
    private readonly PresentationBlockSpacing _blockSpacing;
    private readonly Dictionary<(RunId RunId, int Revision), PlanSanityCheckCompleted> _planSanityChecks = [];
    private readonly Dictionary<(RunId RunId, int Revision), string> _planRiskBases = [];
    private readonly Dictionary<RunId, Dictionary<string, string>> _planStepDetailsByRun = [];
    private readonly Dictionary<MutationSetId, RunId> _mutationSetRuns = [];
    private readonly Dictionary<MutationSetId, Dictionary<string, string>> _planStepDetailsByMutationSet = [];
    private readonly Dictionary<MutationSetId, MutationApprovalLevel> _mutationApprovalLevels = [];
    private readonly Dictionary<MutationSetId, ApprovalId> _mutationSetApprovals = [];
    private readonly Dictionary<MutationSetId, Dictionary<string, (MutationApplied Event, int Count)>> _pendingAppliedMutations = [];
    private readonly SemanticCheckTranscript _checks = new();
    private readonly Dictionary<SemanticRefreshId, LinkedListNode<SemanticRefreshId>> _renderedSemanticRefreshStarts = [];
    private readonly LinkedList<SemanticRefreshId> _renderedSemanticRefreshStartOrder = [];
    private readonly Dictionary<ToolInvocationId, ToolInvocationStarted> _pendingTools = [];
    private readonly Dictionary<SkillInvocationId, SkillWorkflowCheckpointWritten> _pendingSkills = [];
    private RunId? _activeMutationProposalRunId;
    private bool _answerActive;
    private bool _reasoningActive;
    private bool _awaitingFirstResponseBoundary;
    private bool _lastVisibleWasLifecycleBlock;

    /// <summary>Initializes a new instance of the <see cref="ConversationTranscript"/> class.</summary>
    /// <param name="initialText">Previously projected conversation text.</param>
    /// <param name="showOperationDurations">Whether valid authoritative durations are appended.</param>
    /// <param name="inspectCodeExploreOutput">Returns whether code_explore output should be included in future tool blocks.</param>
    /// <param name="limits">Configured transcript and presentation limits.</param>
    /// <param name="blockSpacing">Shared visible-text boundary when composing a child transcript.</param>
    internal ConversationTranscript(
        string initialText,
        bool showOperationDurations = true,
        Func<bool>? inspectCodeExploreOutput = null,
        TuiResourceLimits? limits = null,
        PresentationBlockSpacing? blockSpacing = null)
    {
        ArgumentNullException.ThrowIfNull(initialText);
        _limits = limits ?? new();
        _limits.Validate();
        _text = new StringBuilder(initialText);
        _blockSpacing = blockSpacing ?? new();
        _blockSpacing.Observe(initialText);
        _showOperationDurations = showOperationDurations;
        _inspectCodeExploreOutput = inspectCodeExploreOutput ?? (() => false);
    }

    /// <summary>Gets the latest completed or active reasoning text.</summary>
    internal string LatestReasoning => _reasoning.ToString();

    /// <summary>Gets the complete conversation text.</summary>
    internal string Text => _text.ToString();

    /// <summary>Gets whether the last applied event ended a tool completion with generated empty detail.</summary>
    internal bool EndsWithToolDetailPlaceholder { get; private set; }

    /// <summary>Gets the visual row owned by the last edit-related event.</summary>
    internal EditFeedbackRow? EditFeedback { get; private set; }

    /// <summary>Gets the check rows displayed before the current receipt, final feedback or run boundary.</summary>
    internal IReadOnlyList<PresentationTextItem> ChecksBeforeEvent { get; private set; } = [];

    /// <summary>Gets the count-only memory summary owned by the last applied tool completion.</summary>
    internal string? ToolMemorySummary { get; private set; }

    /// <summary>Gets the character count without materializing the conversation text.</summary>
    internal int Length => _text.Length;

    /// <summary>Copies only the text appended since a previously observed character offset.</summary>
    internal string GetTextSince(int startIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(startIndex, _text.Length);
        return _text.ToString(startIndex, _text.Length - startIndex);
    }

    /// <summary>Transfers projected text to a retained surface without keeping a second text history.</summary>
    internal string DrainText()
    {
        var text = _text.ToString();
        _text.Clear();
        return text;
    }

    /// <summary>Applies one event through the single conversation-append boundary.</summary>
    /// <param name="domainEvent">Event to project into the conversation.</param>
    /// <param name="toolProgress">Final progress entries for a completed tool invocation.</param>
    /// <returns>True when the visible transcript changed.</returns>
    internal bool Apply(IDomainEvent domainEvent, IReadOnlyList<PresentationTextSegment>? toolProgress = null)
    {
        EndsWithToolDetailPlaceholder = false;
        ToolMemorySummary = null;
        EditFeedback = null;
        ChecksBeforeEvent = [];
        ArgumentNullException.ThrowIfNull(domainEvent);
        switch (domainEvent)
        {
            case TaskIntentRecorded:
                _answerActive = false;
                _reasoningActive = false;
                _awaitingFirstResponseBoundary = true;
                _lastVisibleWasLifecycleBlock = false;
                _reasoning.Clear();
                return false;
            case ModelReasoningObserved reasoning:
                if (!_reasoningActive)
                {
                    _reasoning.Clear();
                    _answerActive = false;
                    _reasoningActive = true;
                }

                _reasoning.Append(reasoning.Text);
                return false;
            case ModelOutputObserved output:
                if (!_answerActive && string.IsNullOrWhiteSpace(output.Text))
                {
                    return false;
                }

                if (!_answerActive)
                {
                    _reasoningActive = false;
                    _answerActive = true;
                    _awaitingFirstResponseBoundary = false;
                }

                AppendText(output.Text);
                _lastVisibleWasLifecycleBlock = false;
                return true;
            case MemoriesIncluded memories:
                var memoryText = ContextUsageFormatter.FormatMemoryContext(memories.Items, includeStandingPreferences: false);
                if (memoryText.Length == 0)
                {
                    return false;
                }

                AppendLifecycleBlock(memoryText);
                return true;
            case ToolInvocationStarted started:
                _reasoningActive = false;
                _answerActive = false;
                _pendingTools[started.ToolInvocationId] = started;
                return false;
            case ToolInvocationCompleted completed when _pendingTools.Remove(completed.ToolInvocationId, out var toolStart):
                AppendToolCompletion(toolStart, completed, toolProgress);
                _answerActive = false;
                return true;
            case SkillWorkflowCheckpointWritten skill when skill.InvokingToolInvocationId is null:
                if (!InteractionOperationActivities.EndsSkillActivity(skill.Status))
                {
                    if (!_pendingSkills.TryGetValue(skill.InvocationId, out var previous) || skill.Generation > previous.Generation)
                    {
                        _pendingSkills[skill.InvocationId] = skill;
                    }

                    return false;
                }

                if (!_pendingSkills.TryGetValue(skill.InvocationId, out var skillStart) || skillStart.Generation != skill.Generation)
                {
                    return false;
                }

                _pendingSkills.Remove(skill.InvocationId);
                string? elapsed = null;
                if (_showOperationDurations)
                {
                    OperationDurationFormatter.TryFormat(skill.OccurredAt - skillStart.OccurredAt, out elapsed);
                }

                AppendLifecycleBlock(InteractionPresentationFormatter.FormatOperationCompletion(
                    "SKILLS",
                    $"{skill.SkillId.Value}@{skill.Version}",
                    $"Invocation: {skill.InvocationId.Value:D}",
                    skill.Status.ToString().ToLowerInvariant(),
                    elapsed));
                _answerActive = false;
                return true;
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", IncompleteSemanticEffectId: { } incomplete }:
                // Keep active check identities for late results after a bounded wait.
                ChecksBeforeEvent = _checks.DescribeDeadline(incomplete);
                return false;
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", PendingSemanticEffectId: { } waitingEffect } diagnostic:
                if (!_checks.IsWaiting(waitingEffect))
                {
                    return false;
                }

                AppendLifecycleBlock($"[{diagnostic.Code}] {diagnostic.Message}{Environment.NewLine}");
                _answerActive = false;
                return true;
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: { } analysis }:
                ChecksBeforeEvent = InteractionPresentationFormatter.GetPromotedChecks(analysis, _limits);
                AppendLifecycleBlock(InteractionPresentationFormatter.FormatFinalizedEditFeedback(analysis, _limits));
                _answerActive = false;
                return true;
            case SemanticCheckStarted or SemanticCheckCompleted:
                // Preserve the pane's block spacing around the shared compiler and analyzer projection.
                _answerActive = false;
                if (domainEvent is SemanticCheckStarted)
                {
                    _reasoningActive = false;
                }

                var check = _checks.Project(domainEvent, _showOperationDurations, _limits);
                EditFeedback = check.Row;
                if (check.Text is null)
                {
                    return false;
                }

                AppendLifecycleBlock(check.Text);
                return true;
            case RunCompleted completed:
                // A cancelled event publication may omit the normal approval boundary.
                var appliedMutationsFlushed = FlushAppliedMutations();
                foreach (var id in _pendingTools.Where(pair => pair.Value.RunId == completed.RunId).Select(pair => pair.Key).ToArray())
                {
                    _pendingTools.Remove(id);
                }

                foreach (var id in _pendingSkills.Where(pair => pair.Value.RunId == completed.RunId).Select(pair => pair.Key).ToArray())
                {
                    _pendingSkills.Remove(id);
                }

                ChecksBeforeEvent = _checks.DescribeRunEnd(completed.RunId);
                _checks.ForgetRun(completed.RunId);
                RemoveRunCorrelationState(completed.RunId);
                _answerActive = false;
                _reasoningActive = false;
                _awaitingFirstResponseBoundary = false;
                if (_lastVisibleWasLifecycleBlock)
                {
                    return appliedMutationsFlushed;
                }

                AppendText(Environment.NewLine);
                AppendText(Environment.NewLine);
                return true;
            case ModelFallbackSelected fallback:
                AppendSystemResponse(
                    "The selected model could not satisfy this request. Switched to fallback model "
                    + $"'{fallback.SelectedModelName}' ({fallback.SelectedProviderId}); it is now the active model"
                    + (fallback.Persisted
                        ? "."
                        : ". Repository selection was not persisted: "
                            + (fallback.PersistenceDiagnostic ?? "No persistence diagnostic was available.")));
                return true;
            case RepositoryOpened repository:
                AppendSystemResponse(
                    $"Repository opened.\nRepository: {repository.Path}\nTrust: {repository.TrustLevel}");
                return true;
            case SolutionLoaded solution:
                AppendSystemResponse(
                    $"Solution: {solution.Path}\nTarget frameworks: "
                    + string.Join(", ", solution.TargetFrameworks ?? []));
                return true;
            case SemanticConfidenceChanged confidence:
                AppendSystemResponse($"Semantic confidence: {confidence.Confidence}");
                return true;
            case SemanticLoadCompleted completion when string.Equals(
                completion.Confidence,
                nameof(SemanticConfidenceLevel.None),
                StringComparison.Ordinal):
                AppendSystemResponse("Semantic confidence: Unavailable");
                return true;
            case SemanticRefreshStarted started when IsVisibleSemanticRefreshStart(started.Reason):
                AppendLifecycleBlock(FormatSemanticRefreshStart(started.Reason)
                    + FormatSemanticRefreshTriggers(started.TriggerPaths, started.ChangedFileCount));
                TrackRenderedSemanticRefreshStart(started.RefreshId);
                return true;
            case SemanticRefreshCompleted completed:
                return AppendSemanticRefreshCompletion(completed);
            case SemanticRefreshFailed failed:
                return AppendSemanticRefreshFailure(failed);
            case PlanSanityCheckCompleted completed:
                _planSanityChecks[(completed.RunId, completed.Revision)] = completed;
                return false;
            case PlanProposed proposed when proposed.Plan is not null:
                RecordPlanRiskBasis(proposed);
                RecordPlanStepDetails(proposed);
                AppendLifecycleBlock(InteractionPresentationFormatter.FormatPlanProposal(proposed));
                return true;
            case PlanRevisionRequested revision:
                AppendSystemResponse($"Plan revision requested: {revision.Instructions}");
                return true;
            case PlanAutoApproved approved:
                AppendLifecycleBlock(InteractionPresentationFormatter.FormatPlanAutoApproval(
                    approved,
                    GetPlanRiskBasis(approved)));
                return true;
            case MutationProposalStarted started:
                _activeMutationProposalRunId = started.RunId;
                AppendLifecycleBlock(InteractionPresentationFormatter.FormatMutationProposalStarted(started));
                return true;
            case MutationProposalRepairAttempted repair:
                _activeMutationProposalRunId = repair.RunId;
                AppendLifecycleBlock(InteractionPresentationFormatter.FormatMutationProposalRepairAttempt(repair));
                return true;
            case ModelCorrectionAttempted correction:
                _activeMutationProposalRunId = correction.RunId;
                AppendLifecycleBlock(InteractionPresentationFormatter.FormatModelCorrectionAttempt(correction));
                return true;
            case MutationSetProposed proposed:
                _mutationApprovalLevels[proposed.MutationSetId] = proposed.RequiredApproval;
                if (proposed.ApprovalId != default)
                {
                    _mutationSetApprovals[proposed.MutationSetId] = proposed.ApprovalId;
                }

                _planStepDetailsByMutationSet[proposed.MutationSetId] = CreateMutationSetPlanStepDetails();
                if (_activeMutationProposalRunId is { } proposalRunId)
                {
                    _mutationSetRuns[proposed.MutationSetId] = proposalRunId;
                }

                if (proposed.Preview is null)
                {
                    return false;
                }

                AppendSystemResponse(
                    $"Mutation preview ({proposed.Preview.AddedLines} added, "
                    + $"{proposed.Preview.RemovedLines} removed):\n"
                    + InteractionPresentationFormatter.FormatUnifiedDiffForDisplay(proposed.Preview.UnifiedDiff)
                    + (proposed.RequiredApproval == MutationApprovalLevel.PolicyAutoApproved
                        ? string.Empty
                        : "Choose apply or discard at the mutation review prompt."));
                return true;
            case MutationApplied applied:
                // Aggregate per-file applications until their correlated approval boundary is published.
                if (_mutationSetApprovals.ContainsKey(applied.MutationSetId))
                {
                    if (!_pendingAppliedMutations.TryGetValue(applied.MutationSetId, out var files))
                    {
                        files = new(StringComparer.Ordinal);
                        _pendingAppliedMutations.Add(applied.MutationSetId, files);
                    }

                    var path = applied.RelativePath ?? applied.MutationId.ToString();
                    files[path] = files.TryGetValue(path, out var existing)
                        ? (existing.Event, existing.Count + 1)
                        : (applied, 1);
                    return false;
                }

                AppendLifecycleBlock(InteractionPresentationFormatter.FormatMutationApplied(
                    applied,
                    GetMutationApprovalLevel(applied),
                    GetPlanStepDetail(applied)));
                return true;
            case ApprovalGranted granted:
                // Publish buffered applications only for mutation sets belonging to this approval.
                var changed = false;
                foreach (var setId in _mutationSetApprovals.Where(pair => pair.Value == granted.ApprovalId).Select(pair => pair.Key).ToArray())
                {
                    changed |= FlushAppliedMutations(setId);
                    _mutationSetApprovals.Remove(setId);
                }

                return changed;
            case MutationSetRolledBack rolledBack:
                FlushAppliedMutations(rolledBack.MutationSetId);
                RemoveMutationSetCorrelationState(rolledBack.MutationSetId);
                AppendSystemResponse(
                    $"Mutation set rolled back; restored {rolledBack.RestoredFiles.Count} files.");
                return true;
            default:
                return false;
        }
    }

    private bool FlushAppliedMutations(MutationSetId? mutationSetId = null)
    {
        var changed = false;
        MutationSetId[] setIds = mutationSetId is { } id ? [id] : [.. _pendingAppliedMutations.Keys];
        foreach (var setId in setIds)
        {
            if (!_pendingAppliedMutations.Remove(setId, out var files))
            {
                continue;
            }

            _mutationSetApprovals.Remove(setId);
            foreach (var (applied, count) in files.Values)
            {
                AppendLifecycleBlock(InteractionPresentationFormatter.FormatMutationApplied(
                    applied, GetMutationApprovalLevel(applied), GetPlanStepDetail(applied), count));
                changed = true;
            }
        }

        return changed;
    }

    private void RecordPlanRiskBasis(PlanProposed proposed)
    {
        if (proposed.Plan is null)
        {
            return;
        }

        var key = (proposed.RunId, proposed.Plan.Revision);
        var basis = CreatePlanRiskBasis(
            proposed.Plan.Risks.Count,
            _planSanityChecks.TryGetValue(key, out var sanity) ? sanity : null);
        if (!string.IsNullOrWhiteSpace(basis))
        {
            _planRiskBases[key] = basis;
        }
    }

    private void RecordPlanStepDetails(PlanProposed proposed)
    {
        if (proposed.Plan is null)
        {
            return;
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var step in proposed.Plan.Steps)
        {
            foreach (var path in step.GetAffectedPaths())
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    details[path] = step.ExpectedOutcome;
                }
            }
        }

        _planStepDetailsByRun[proposed.RunId] = details;
    }

    private string? GetPlanRiskBasis(PlanAutoApproved approved)
    {
        return _planRiskBases.TryGetValue((approved.RunId, approved.Revision), out var basis)
            ? basis
            : null;
    }

    private Dictionary<string, string> CreateMutationSetPlanStepDetails()
    {
        return _activeMutationProposalRunId is { } runId
            && _planStepDetailsByRun.TryGetValue(runId, out var details)
                ? new Dictionary<string, string>(details, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private MutationApprovalLevel? GetMutationApprovalLevel(MutationApplied applied)
    {
        return _mutationApprovalLevels.TryGetValue(applied.MutationSetId, out var requiredApproval)
            ? requiredApproval
            : null;
    }

    private string? GetPlanStepDetail(MutationApplied applied)
    {
        return applied.RelativePath is not null
            && _planStepDetailsByMutationSet.TryGetValue(applied.MutationSetId, out var detailsByPath)
            && detailsByPath.TryGetValue(applied.RelativePath, out var detail)
                ? detail
                : null;
    }

    private void RemoveRunCorrelationState(RunId runId)
    {
        foreach ((var pendingRunId, var revision) in _planSanityChecks.Keys.ToArray())
        {
            if (pendingRunId == runId)
            {
                _planSanityChecks.Remove((pendingRunId, revision));
            }
        }

        foreach ((var pendingRunId, var revision) in _planRiskBases.Keys.ToArray())
        {
            if (pendingRunId == runId)
            {
                _planRiskBases.Remove((pendingRunId, revision));
            }
        }

        _planStepDetailsByRun.Remove(runId);
        foreach ((var mutationSetId, var mutationRunId) in _mutationSetRuns.ToArray())
        {
            if (mutationRunId == runId)
            {
                RemoveMutationSetCorrelationState(mutationSetId);
            }
        }

        if (_activeMutationProposalRunId == runId)
        {
            _activeMutationProposalRunId = null;
        }
    }

    private void RemoveMutationSetCorrelationState(MutationSetId mutationSetId)
    {
        _mutationSetRuns.Remove(mutationSetId);
        _planStepDetailsByMutationSet.Remove(mutationSetId);
        _mutationApprovalLevels.Remove(mutationSetId);
        _mutationSetApprovals.Remove(mutationSetId);
    }

    private static string CreatePlanRiskBasis(int declaredRiskCount, PlanSanityCheckCompleted? sanity)
    {
        var parts = new List<string>();
        if (declaredRiskCount > 0)
        {
            parts.Add(declaredRiskCount == 1
                ? "model declared 1 risk"
                : $"model declared {declaredRiskCount} risks");
        }

        if (sanity is { IssueCount: > 0 })
        {
            parts.Add(sanity.IssueCount == 1
                ? "sanity checks reported 1 issue"
                : $"sanity checks reported {sanity.IssueCount} issues");
        }

        if (parts.Count > 0 && sanity is { AffectedFileCount: > 0 })
        {
            parts.Add(sanity.AffectedFileCount == 1
                ? "1 file affected"
                : $"{sanity.AffectedFileCount} files affected");
        }

        return string.Join("; ", parts);
    }

    private void AppendSystemResponse(string response)
    {
        AppendLifecycleBlock("Threadsmith: " + response + Environment.NewLine);
    }

    private void AppendLifecycleBlock(string text)
    {
        EnsureEventPresentationBoundary();
        AppendText(text);
        _lastVisibleWasLifecycleBlock = true;
    }

    private void AppendToolCompletion(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        IReadOnlyList<PresentationTextSegment>? progress)
    {
        // Read the authoritative disk receipt and any verified committed evidence.
        var text = InteractionPresentationFormatter.FormatToolCompletion(
            started,
            completed,
            _showOperationDurations,
            out var endsWithPlaceholder,
            out var memorySummary,
            out var receiptRow,
            out var reusedAnalysis,
            _inspectCodeExploreOutput(),
            progress,
            _limits.MaximumToolInspectionCharacters,
            _limits);

        // Place verified checks after the mutation and before the completed tool block.
        ChecksBeforeEvent = InteractionPresentationFormatter.GetPromotedChecks(reusedAnalysis, _limits);
        EditFeedback = receiptRow;
        EndsWithToolDetailPlaceholder = endsWithPlaceholder;
        ToolMemorySummary = memorySummary;
        AppendLifecycleBlock(text);
    }

    private bool AppendSemanticRefreshCompletion(SemanticRefreshCompleted completed)
    {
        var startWasRendered = CompleteSemanticRefreshStartCorrelation(
            completed.RefreshId,
            completed.Reason);
        if (completed.Reason == SemanticRefreshReason.HostMutation && !startWasRendered)
        {
            return false;
        }

        AppendLifecycleBlock(FormatSemanticRefreshCompletion(completed));
        return true;
    }

    private bool AppendSemanticRefreshFailure(SemanticRefreshFailed failed)
    {
        _ = CompleteSemanticRefreshStartCorrelation(failed.RefreshId, failed.Reason);
        AppendLifecycleBlock(FormatSemanticRefreshFailure(failed));
        return true;
    }

    private bool CompleteSemanticRefreshStartCorrelation(
        SemanticRefreshId refreshId,
        SemanticRefreshReason terminalReason)
    {
        var startWasRendered = RemoveRenderedSemanticRefreshStart(refreshId);
        if (!startWasRendered && IsVisibleSemanticRefreshStart(terminalReason))
        {
            AppendLifecycleBlock(FormatSemanticRefreshStart(terminalReason));
        }

        return startWasRendered;
    }

    private static bool IsVisibleSemanticRefreshStart(SemanticRefreshReason reason)
    {
        return reason is SemanticRefreshReason.ExternalChange or SemanticRefreshReason.Recovery;
    }

    private static string FormatSemanticRefreshStart(SemanticRefreshReason reason)
    {
        return reason == SemanticRefreshReason.Recovery
            ? "External changes require semantic recovery; updating semantic model..." + Environment.NewLine
            : "External changes detected; updating semantic model..." + Environment.NewLine;
    }

    private string FormatSemanticRefreshCompletion(SemanticRefreshCompleted completed)
    {
        var fileText = completed.ChangedFileCount == 1
            ? "1 file"
            : $"{completed.ChangedFileCount} files";
        var duration = _showOperationDurations
            && OperationDurationFormatter.TryFormat(completed.ElapsedMilliseconds, out var formatted)
                ? $", {formatted}"
                : string.Empty;
        var confidence = completed.Reason == SemanticRefreshReason.Manual
            || completed.Confidence != SemanticConfidenceLevel.FullSemantic
                ? $"; confidence {completed.Confidence}"
                : string.Empty;
        return $"Semantic model updated ({fileText}{duration}{confidence}).{Environment.NewLine}"
            + FormatSemanticRefreshTriggers(completed.TriggerPaths, completed.ChangedFileCount);
    }

    private string FormatSemanticRefreshFailure(SemanticRefreshFailed failed)
    {
        var duration = _showOperationDurations
            && OperationDurationFormatter.TryFormat(failed.ElapsedMilliseconds, out var formatted)
                ? $" after {formatted}"
                : string.Empty;
        return $"Semantic model refresh failed ({failed.FailureKind}){duration}: "
            + failed.SafeReason
            + Environment.NewLine
            + FormatSemanticRefreshTriggers(failed.TriggerPaths, failed.ChangedFileCount);
    }

    private static string FormatSemanticRefreshTriggers(IReadOnlyList<string> paths, int changedFileCount)
    {
        if (paths.Count == 0)
        {
            return string.Empty;
        }

        var shown = paths.Take(16).ToArray();
        var text = "Triggered by:" + Environment.NewLine
            + string.Join(Environment.NewLine, shown.Select(path => "  " + TerminalControlEncoder.Encode(path)))
            + Environment.NewLine;
        var remaining = changedFileCount - shown.Length;
        return remaining > 0 ? text + $"  … and {remaining} other files.{Environment.NewLine}" : text;
    }

    private void TrackRenderedSemanticRefreshStart(SemanticRefreshId refreshId)
    {
        if (_renderedSemanticRefreshStarts.ContainsKey(refreshId))
        {
            return;
        }

        var node = _renderedSemanticRefreshStartOrder.AddLast(refreshId);
        _renderedSemanticRefreshStarts.Add(refreshId, node);
        if (_renderedSemanticRefreshStarts.Count <= _limits.MaximumTrackedRefreshStarts)
        {
            return;
        }

        // Bound retained start correlations by retiring the oldest rendered identity.
        var oldest = _renderedSemanticRefreshStartOrder.First;
        if (oldest is not null)
        {
            _renderedSemanticRefreshStartOrder.RemoveFirst();
            _renderedSemanticRefreshStarts.Remove(oldest.Value);
        }
    }

    private bool RemoveRenderedSemanticRefreshStart(SemanticRefreshId refreshId)
    {
        if (!_renderedSemanticRefreshStarts.Remove(refreshId, out var node))
        {
            return false;
        }

        _renderedSemanticRefreshStartOrder.Remove(node);
        return true;
    }

    private void EnsureEventPresentationBoundary()
    {
        AppendText(_blockSpacing.BeforeBlock(_awaitingFirstResponseBoundary));
        _awaitingFirstResponseBoundary = false;
    }

    private void AppendText(string text)
    {
        _text.Append(text);
        _blockSpacing.Observe(text);
    }
}
