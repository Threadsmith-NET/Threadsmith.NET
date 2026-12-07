namespace Threadsmith.Interaction.Presentation;

using Threadsmith.Core;
using Threadsmith.Interaction.Coordination;

/// <summary>Maps live host events and their terminal-neutral transcript deltas to semantic segments.</summary>
internal static class InteractionEventSegments
{
    /// <summary>Adds the visible output owned by one event without changing its text.</summary>
    /// <param name="segments">Destination segment list.</param>
    /// <param name="domainEvent">Rendered domain event.</param>
    /// <param name="transcriptDelta">Text appended through the conversation transcript boundary.</param>
    /// <param name="showOperationDurations">Whether authoritative completion duration is displayed.</param>
    /// <param name="toolProgress">Final progress entries included in a completed tool block.</param>
    internal static void Append(
        IList<PresentationTextSegment> segments,
        IDomainEvent domainEvent,
        string transcriptDelta,
        bool showOperationDurations = true,
        IReadOnlyList<PresentationTextSegment>? toolProgress = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(domainEvent);
        ArgumentNullException.ThrowIfNull(transcriptDelta);

        if (transcriptDelta.Length > 0)
        {
            AppendTranscriptDelta(segments, domainEvent, transcriptDelta, toolProgress);
        }

        switch (domainEvent)
        {
            case ActiveTurnCompactionCompleted completed:
                var compactionRole = completed.Status switch
                {
                    ActiveTurnCompactionInspectionStatus.Completed
                        or ActiveTurnCompactionInspectionStatus.DeterministicReduction =>
                            PresentationTextRole.Success,
                    ActiveTurnCompactionInspectionStatus.ProviderFailure
                        or ActiveTurnCompactionInspectionStatus.Cancelled
                        or ActiveTurnCompactionInspectionStatus.CapacityExceeded
                        or ActiveTurnCompactionInspectionStatus.BudgetAdmissionRejected => PresentationTextRole.Error,
                    _ => PresentationTextRole.Warning,
                };
                Add(
                    segments,
                    InteractionCoordinator.FormatActiveTurnCompactionCompletion(
                        completed,
                        showOperationDurations),
                    compactionRole);
                break;
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: not null }:
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", PendingSemanticEffectId: not null }:
                break;
            case DiagnosticObserved { Code: "ModelProviderBusy" } busy:
                Add(segments, $"{Environment.NewLine}{busy.Message}{Environment.NewLine}", PresentationTextRole.Warning);
                break;
            case DiagnosticObserved { Code: "GoalAssessmentFailed" } assessment:
                var notice = $"{Environment.NewLine}Goal continuation check failed. {assessment.Message}{Environment.NewLine}"
                    + $"The goal remains active. Submit continue to resume.{Environment.NewLine}";
                Add(segments, notice, PresentationTextRole.Error);
                break;
            case DiagnosticObserved diagnostic:
                var diagnosticRole = diagnostic.StructuredDiagnostic?.Severity switch
                {
                    DiagnosticSeverity.Error => PresentationTextRole.Error,
                    DiagnosticSeverity.Warning => PresentationTextRole.Warning,
                    null => PresentationTextRole.Warning,
                    _ => PresentationTextRole.Status,
                };
                if (diagnostic.Code == "SourceEditCompletionFailed")
                {
                    Add(segments, Environment.NewLine + Environment.NewLine, diagnosticRole);
                    Add(segments, diagnostic.Message + Environment.NewLine, diagnosticRole);
                    break;
                }
                else if (diagnostic.Code.StartsWith("intelligence.", StringComparison.Ordinal))
                {
                    Add(segments, Environment.NewLine, diagnosticRole);
                }

                Add(segments, $"[{diagnostic.Code}] {diagnostic.Message}{Environment.NewLine}", diagnosticRole);
                break;
            case TestRunCompleted tests:
                var outcomeRole = tests.Failed == 0
                    && tests.StructuredResult is not { Completed: false }
                        ? PresentationTextRole.Success
                        : PresentationTextRole.Error;
                Add(
                    segments,
                    $"Tests: {tests.Passed} passed, {tests.Failed} failed, {tests.Skipped} skipped{Environment.NewLine}",
                    outcomeRole);
                if (tests.StructuredResult is { } validation)
                {
                    foreach (var reason in validation.Selection.Rationale)
                    {
                        Add(segments, $"Selection: {reason}{Environment.NewLine}", PresentationTextRole.Muted);
                    }
                }

                break;
        }
    }

    /// <summary>Selects source only from its owning completion, without adding it to ordinary output.</summary>
    internal static ToolSourceDetail? GetSourceDetail(IDomainEvent domainEvent)
    {
        return domainEvent is ToolInvocationCompleted { SourceDetail: { } detail } completed
            && detail.ToolInvocationId == completed.ToolInvocationId ? detail : null;
    }

    /// <summary>Marks host evidence for optional interactive disclosure without changing its full output.</summary>
    internal static PresentationDisclosure? CreateDisclosure(IDomainEvent domainEvent, IReadOnlyList<PresentationTextSegment> segments, string? toolMemorySummary = null)
    {
        SourceEditAnalysis? analysis;
        string id;
        PresentationTextRole role;
        var countsAvailable = true;
        string? checkName = null;
        string summary;
        switch (domainEvent)
        {
            case MemoriesIncluded memories:
                var visible = memories.Items.Where(item => item.Ownership == RepositoryMemoryOwnership.Intelligence
                    || item.MemoryType != RepositoryMemoryType.StandingPreference).ToArray();
                if (visible.Length == 0 || segments.Count == 0)
                {
                    return null;
                }

                var recalled = visible.Count(item => item.Included);
                summary = $"{recalled} {(recalled == 1 ? "memory" : "memories")} recalled";
                if (visible.Length > recalled)
                {
                    summary += $"; {visible.Length - recalled} omitted";
                }

                return new PresentationDisclosure(
                    $"memory-context:{memories.SessionId.Value}:{memories.RunId.Value}:{memories.OccurredAt.UtcTicks}",
                    summary,
                    PresentationTextRole.Status,
                    0)
                {
                    PreserveHeader = true,
                    Header = new(" MEMORIES: automatic recall - completed\n", PresentationTextRole.Memory),
                };
            case ToolInvocationCompleted completed when toolMemorySummary is not null:
                analysis = null;
                id = $"memory-tool:{completed.SessionId.Value}:{completed.ToolInvocationId.Value}";
                role = PresentationTextRole.ToolSuccess;
                break;
            case SemanticCheckCompleted completed:
                analysis = completed.Analysis;
                id = $"semantic:{completed.SessionId.Value}:{completed.RunId.Value}:{completed.SemanticCheckId.Value}";
                role = InteractionPresentationFormatter.GetSemanticFeedbackRole(analysis, completed.Outcome, completed.CheckName);
                checkName = completed.CheckName;
                countsAvailable = completed.Outcome == SemanticCheckOutcome.Completed;
                break;
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: { } finalized } diagnostic:
                analysis = finalized;
                id = $"semantic-feedback:{diagnostic.SessionId.Value}:{finalized.EffectId}:{finalized.Revision}";
                role = InteractionPresentationFormatter.GetFinalizedEditFeedbackRole(finalized);
                break;
            default:
                return null;
        }

        // Derive the disclosure boundary from the existing rendered output without changing its text.
        var text = string.Concat(segments.Select(segment => segment.Text));
        summary = toolMemorySummary ?? InteractionPresentationFormatter.GetSemanticFeedbackSummary(analysis, countsAvailable, checkName);
        return CreateBlockDisclosure(id, text, summary, role, toolMemorySummary is not null);
    }

    /// <summary>Retains the block's original header, summary and detail boundary for interactive expansion.</summary>
    internal static PresentationDisclosure? CreateBlockDisclosure(string id, string text, string summary, PresentationTextRole role, bool preserveHeader)
    {
        // Locate the header after any transcript spacing.
        var header = text.Split('\n').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim();
        if (header is null)
        {
            return null;
        }

        // Leave the full text available beneath its compact summary.
        var headerStart = text.IndexOf(header, StringComparison.Ordinal);
        var newline = text.IndexOf('\n', headerStart);
        return new PresentationDisclosure(
            id,
            preserveHeader ? summary : header + " — " + summary,
            preserveHeader ? PresentationTextRole.Status : role,
            newline < 0 ? text.Length : newline + 1)
        {
            PreserveHeader = preserveHeader,
        };
    }

    /// <summary>Adds a shared lifecycle block while preserving header and muted detail roles.</summary>
    /// <param name="segments">Destination segment list.</param>
    /// <param name="text">Lifecycle block text.</param>
    /// <param name="summaryRole">Role for the first non-blank summary line.</param>
    internal static void AppendLifecycleBlock(
        IList<PresentationTextSegment> segments,
        string text,
        PresentationTextRole summaryRole)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(text);

        var summaryLineSeen = false;
        AppendLines(
            segments,
            text,
            line =>
            {
                if (!summaryLineSeen && line.Length == 0)
                {
                    return summaryRole;
                }

                if (!summaryLineSeen)
                {
                    summaryLineSeen = true;
                    return summaryRole;
                }

                return PresentationTextRole.Muted;
            });
    }

    /// <summary>Creates transient notifications for events that may occur outside the visible transcript.</summary>
    internal static PresentationNotification? CreateNotification(IDomainEvent domainEvent)
    {
        return domainEvent switch
        {
            SemanticRefreshStarted { Reason: SemanticRefreshReason.ExternalChange } =>
                new("External changes; refreshing semantics", PresentationTextRole.Status),
            SemanticRefreshStarted { Reason: SemanticRefreshReason.Recovery } =>
                new("Recovering semantic model...", PresentationTextRole.Status),
            SemanticRefreshCompleted { Reason: SemanticRefreshReason.ExternalChange or SemanticRefreshReason.Recovery } =>
                new("Semantic model updated", PresentationTextRole.Success),
            SemanticRefreshFailed { Reason: SemanticRefreshReason.ExternalChange or SemanticRefreshReason.Recovery } =>
                new("Semantic refresh failed; see output", PresentationTextRole.Error),
            DiagnosticObserved { Code: "GoalAssessmentFailed" } =>
                new("Goal continuation check failed. See MAIN.", PresentationTextRole.Error),
            _ => null,
        };
    }

    private static void AppendTranscriptDelta(
        IList<PresentationTextSegment> segments,
        IDomainEvent domainEvent,
        string text,
        IReadOnlyList<PresentationTextSegment>? toolProgress)
    {
        switch (domainEvent)
        {
            case ToolInvocationCompleted completed:
                AppendToolCompletionBlock(segments, text, completed, toolProgress);
                return;
            case SkillWorkflowCheckpointWritten skill:
                var skillRole = skill.Status switch
                {
                    SkillInvocationStatus.Completed => PresentationTextRole.Success,
                    SkillInvocationStatus.Failed => PresentationTextRole.Error,
                    _ => PresentationTextRole.Warning,
                };
                AppendLifecycleBlock(segments, text, skillRole);
                return;
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", PendingSemanticEffectId: not null }:
                Add(segments, text, PresentationTextRole.Warning);
                return;
            case DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: { } analysis }:
                AppendLifecycleBlock(segments, text, InteractionPresentationFormatter.GetFinalizedEditFeedbackRole(analysis));
                return;
            case SemanticCheckCompleted completed:
                AppendLifecycleBlock(
                    segments,
                    text,
                    InteractionPresentationFormatter.GetSemanticFeedbackRole(completed.Analysis, completed.Outcome, completed.CheckName));
                return;
            case PlanProposed:
                AppendLifecycleBlock(segments, text, PresentationTextRole.Status);
                return;
            case PlanAutoApproved:
                AppendLifecycleBlock(segments, text, PresentationTextRole.Success);
                return;
            case MutationProposalStarted:
                AppendLifecycleBlock(segments, text, PresentationTextRole.Status);
                return;
            case MutationProposalRepairAttempted or ModelCorrectionAttempted:
                AppendLifecycleBlock(segments, text, PresentationTextRole.Warning);
                return;
            case ApprovalGranted:
                AppendLines(segments, text, static line => line.StartsWith(" MUTATION:", StringComparison.Ordinal)
                    ? PresentationTextRole.Success : PresentationTextRole.Muted);
                return;
            case MutationApplied:
                AppendLifecycleBlock(segments, text, PresentationTextRole.Success);
                return;
            case ModelFallbackSelected:
                Add(segments, text, PresentationTextRole.Warning);
                return;
            case TaskIntentRecorded:
                Add(segments, text, PresentationTextRole.UserPrompt);
                return;
            case ModelReasoningObserved:
                Add(segments, text, PresentationTextRole.Reasoning);
                return;
            case ModelOutputObserved:
                Add(segments, text, PresentationTextRole.Default);
                return;
            case MemoriesIncluded:
                Add(segments, text, PresentationTextRole.Memory);
                return;
            case ToolInvocationStarted:
                Add(segments, text, PresentationTextRole.Reasoning);
                return;
            case MutationSetProposed:
                AppendLines(segments, text, static line =>
                    line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)
                        ? PresentationTextRole.DiffAdded
                        : line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal)
                            ? PresentationTextRole.DiffRemoved
                            : IsDiffContextLine(line)
                                ? PresentationTextRole.DiffContext
                                : PresentationTextRole.Default);
                return;
            case RepositoryOpened or SolutionLoaded:
                AppendLines(segments, text, static line =>
                    line.StartsWith("Repository: ", StringComparison.Ordinal)
                        || line.StartsWith("Solution: ", StringComparison.Ordinal)
                        ? PresentationTextRole.Hyperlink
                        : PresentationTextRole.Status);
                return;
            case MutationSetRolledBack:
                Add(segments, text, PresentationTextRole.Success);
                return;
            default:
                Add(segments, text, PresentationTextRole.Status);
                return;
        }
    }

    private static void AppendToolCompletionBlock(
        IList<PresentationTextSegment> segments,
        string text,
        ToolInvocationCompleted completed,
        IReadOnlyList<PresentationTextSegment>? progress)
    {
        // FormatToolCompletion emits a header, one detail line, then progress lines in order.
        var outcomeRole = GetToolCompletionRole(completed);
        var detailRole = !completed.Succeeded && !string.IsNullOrWhiteSpace(completed.Error)
            ? PresentationTextRole.Error
            : PresentationTextRole.Muted;
        var contentLine = 0;
        AppendLines(segments, text, line =>
        {
            if (contentLine == 0 && line.Length == 0)
            {
                return outcomeRole;
            }

            var role = contentLine switch
            {
                0 => outcomeRole,
                1 => detailRole,
                _ when progress is not null && contentLine - 2 < progress.Count => progress[contentLine - 2].Role,
                _ => PresentationTextRole.Muted,
            };
            contentLine++;
            return role;
        });
    }

    private static void AppendLines(
        IList<PresentationTextSegment> segments,
        string text,
        Func<string, PresentationTextRole> selectRole,
        Action? afterLine = null)
    {
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline + 1;
            var line = text[start..end];
            var roleText = line.TrimStart('\r', '\n');
            Add(segments, line, selectRole(roleText));
            afterLine?.Invoke();
            start = end;
        }
    }

    private static PresentationTextRole GetToolCompletionRole(ToolInvocationCompleted completed)
    {
        return completed.Outcome switch
        {
            OperationActivityOutcome.Completed => PresentationTextRole.ToolSuccess,
            OperationActivityOutcome.Failed or OperationActivityOutcome.Cancelled or OperationActivityOutcome.TimedOut => PresentationTextRole.ToolFailure,
            _ => completed.Succeeded ? PresentationTextRole.ToolSuccess : PresentationTextRole.ToolFailure,
        };
    }

    private static bool IsDiffContextLine(string line)
    {
        return line.Length == 0
            || line.StartsWith("@@", StringComparison.Ordinal)
            || line.StartsWith("diff ", StringComparison.Ordinal)
            || line.StartsWith("index ", StringComparison.Ordinal)
            || line.StartsWith("---", StringComparison.Ordinal)
            || line.StartsWith("+++", StringComparison.Ordinal)
            || line.StartsWith(' ');
    }

    private static void Add(IList<PresentationTextSegment> segments, string text, PresentationTextRole role)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (segments.Count > 0
            && segments[^1] is { LinkTarget: null } previous
            && previous.Role == role)
        {
            segments[^1] = previous with { Text = previous.Text + text };
            return;
        }

        segments.Add(new PresentationTextSegment(text, role));
    }
}
