namespace Threadsmith.Interaction.Presentation;

using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Markdown;

/// <summary>Formats host-owned terminal presentation fragments without changing durable event authority.</summary>
internal static partial class InteractionPresentationFormatter
{
    /// <summary>Indentation shared by completed tool details and live attachments.</summary>
    internal const string ToolBlockDetailIndent = BlockOuterIndent + ToolBlockChildIndent;

    private const string BlockOuterIndent = " ";
    private const string ToolBlockChildIndent = "  ";
    private const string NoToolDetail = "no additional detail";
    private const int MaximumToolDetailLength = 240;
    private const int MaximumToolInspectionCharacters = 96 * 1024;
    private const int DiffContextLines = 2;

    private enum TuiBlockLineKind
    {
        Body,
        Item,
    }

    private sealed record TuiBlockPresentation(
        TuiBlockHeader Header,
        IReadOnlyList<TuiBlockLine> Lines,
        string ChildIndent = "",
        string OuterIndent = BlockOuterIndent);

    private sealed record TuiBlockHeader(
        string Label,
        string Title,
        string? Outcome,
        string? ElapsedText,
        PresentationTextRole Role,
        PresentationTextRole OutcomeRole);

    private sealed record TuiBlockLine(
        TuiBlockLineKind Kind,
        string Text,
        PresentationTextRole Role,
        bool PreserveText = false);

    /// <summary>Shows authoritative structured fields alongside the readable response without repeating it.</summary>
    internal static string? FormatSkillOutput(SkillInvocationResult result)
    {
        if (string.IsNullOrWhiteSpace(result.OutputJson) || result.Response is null || result.Response == result.OutputJson)
        {
            return result.Response ?? result.OutputJson;
        }

        var output = new StringBuilder(result.Response);
        using var document = JsonDocument.Parse(result.OutputJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return output.AppendLine().Append(result.OutputJson).ToString();
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() == result.Response)
            {
                continue;
            }

            output.AppendLine().Append(property.Name).AppendLine(":")
                .Append(property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.GetRawText());
        }

        return output.ToString();
    }

    /// <summary>Creates a live tool block with the same identity and detail as its eventual completion.</summary>
    internal static InteractionActivity CreateToolActivity(
        ToolInvocationStarted started,
        TimeProvider timeProvider,
        bool showOperationDurations)
    {
        ArgumentNullException.ThrowIfNull(started);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var label = started.Source?.Kind == ToolActivitySourceKind.Mcp ? "MCP" : "TOOLS";
        var identity = GetToolHeadingIdentity(started, started.Source);
        return CreateOperationActivity(label, identity, GetToolDetail(started, null, started.Source) ?? NoToolDetail, timeProvider, showOperationDurations);
    }

    /// <summary>Creates the shared live operation block used by tools, MCP, and manual skills.</summary>
    internal static InteractionActivity CreateOperationActivity(
        string category,
        string identity,
        string detail,
        TimeProvider timeProvider,
        bool showOperationDurations)
    {
        return new(
            $"{category}: {TruncateForDisplay(identity)} - running",
            timeProvider.GetTimestamp(),
            showOperationDurations,
            timeProvider)
        {
            ToolDetail = detail,
        };
    }

    /// <summary>Formats a simple lifecycle outcome through the same block renderer as tool completions.</summary>
    internal static string FormatOperationCompletion(string category, string identity, string detail, string outcome, string? elapsed)
    {
        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(category, identity, outcome, elapsed, PresentationTextRole.Status, PresentationTextRole.Status),
            [new TuiBlockLine(TuiBlockLineKind.Item, detail, PresentationTextRole.Muted)],
            ChildIndent: "  "));
    }

    /// <summary>Formats one completed tool invocation as the compact interactive tools block.</summary>
    /// <param name="started">The matching invocation start event.</param>
    /// <param name="completed">The invocation completion event.</param>
    /// <param name="showOperationDurations">Whether valid host-measured durations should be shown.</param>
    /// <param name="inspectCodeExploreOutput">Whether successful code_explore blocks include final model-visible output.</param>
    /// <param name="progress">Final host-owned progress entries collected for this invocation.</param>
    /// <param name="maximumInspectionCharacters">Configured expanded-output character limit.</param>
    /// <param name="limits">Captured diagnostic presentation limits.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatToolCompletion(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        bool showOperationDurations,
        bool inspectCodeExploreOutput = false,
        IReadOnlyList<PresentationTextSegment>? progress = null,
        int maximumInspectionCharacters = MaximumToolInspectionCharacters,
        TuiResourceLimits? limits = null)
        => FormatToolCompletion(started, completed, showOperationDurations, out _, out _, out _, out _, inspectCodeExploreOutput, progress, maximumInspectionCharacters, limits);

    /// <summary>Formats one completed tool invocation as the compact interactive tools block.</summary>
    /// <param name="started">The matching invocation start event.</param>
    /// <param name="completed">The invocation completion event.</param>
    /// <param name="showOperationDurations">Whether valid host-measured durations should be shown.</param>
    /// <param name="endsWithPlaceholder">Whether the final line is the generated empty detail.</param>
    /// <param name="memorySummary">Count-only disclosure summary when the block contains memory results.</param>
    /// <param name="receiptRow">Position of the built-in edit receipt among its check results.</param>
    /// <param name="reusedAnalysis">Verified committed evidence displayed before tool completion.</param>
    /// <param name="inspectCodeExploreOutput">Whether successful code_explore blocks include final model-visible output.</param>
    /// <param name="progress">Final host-owned progress entries collected for this invocation.</param>
    /// <param name="maximumInspectionCharacters">Configured expanded-output character limit.</param>
    /// <param name="limits">Captured diagnostic presentation limits.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatToolCompletion(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        bool showOperationDurations,
        out bool endsWithPlaceholder,
        out string? memorySummary,
        out EditFeedbackRow? receiptRow,
        out SourceEditAnalysis? reusedAnalysis,
        bool inspectCodeExploreOutput = false,
        IReadOnlyList<PresentationTextSegment>? progress = null,
        int maximumInspectionCharacters = MaximumToolInspectionCharacters,
        TuiResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(started);
        ArgumentNullException.ThrowIfNull(completed);

        var source = completed.Source ?? started.Source;
        var buildLines = GetBuildDiagnosticLines(started, completed, source, limits ?? new());

        // Correlate the visible tool result with its authoritative edit receipt.
        var editDetail = GetBuiltInEditResultDetail(started, completed, source, out receiptRow, out reusedAnalysis);
        var toolDetail = buildLines is { Count: > 0 } ? null : GetToolDetail(started, completed, source, editDetail);
        var detail = buildLines is { Count: > 0 } ? buildLines[0] : new TuiBlockLine(TuiBlockLineKind.Item, toolDetail ?? NoToolDetail, PresentationTextRole.Muted);
        var lines = new List<TuiBlockLine>
        {
            detail,
        };
        foreach (var entry in progress ?? [])
        {
            lines.Add(new TuiBlockLine(TuiBlockLineKind.Body, entry.Text, entry.Role));
        }

        if (buildLines is not null)
        {
            // Preserve the shared segment projection's header/detail/progress ordering.
            lines.AddRange(buildLines.Skip(1));
        }

        // Attach optional expanded output after the ordinary detail and progress lines.
        memorySummary = null;
        if (IsBuiltInMemoryTool(started, source)
            && GetMemoryOutput(started, completed, maximumInspectionCharacters, out memorySummary) is { } memoryOutput)
        {
            lines.Add(new TuiBlockLine(
                TuiBlockLineKind.Body,
                memoryOutput,
                PresentationTextRole.Muted,
                PreserveText: true));
        }

        if (ShouldInspectCodeExploreOutput(started, completed, inspectCodeExploreOutput))
        {
            lines.Add(new TuiBlockLine(TuiBlockLineKind.Body, "Output:", PresentationTextRole.Muted));
            lines.Add(new TuiBlockLine(
                TuiBlockLineKind.Body,
                PrepareInspectionOutput(
                    completed.ModelResultContent ?? completed.ResultJson ?? string.Empty,
                    completed.ModelResultContent is null,
                    maximumInspectionCharacters),
                PresentationTextRole.Muted,
                PreserveText: true));
        }

        var block = new TuiBlockPresentation(
            new TuiBlockHeader(
                source?.Kind == ToolActivitySourceKind.Mcp ? "MCP" : "TOOLS",
                GetToolHeadingIdentity(started, source),
                receiptRow is { Stage: EditFeedbackStage.Applied } ? "applied" : GetOutcomeText(completed),
                GetElapsedText(completed.ElapsedMilliseconds, showOperationDurations),
                PresentationTextRole.ToolSuccess,
                GetToolOutcomeRole(completed)),
            lines,
            ChildIndent: ToolBlockChildIndent);

        endsWithPlaceholder = buildLines is not { Count: > 0 } && toolDetail is null && lines.Count == 1;
        return FormatBlock(block);
    }

    /// <summary>Reopens the closing line of a formatted tool block for a live attachment.</summary>
    /// <param name="text">The final segment of the ordinary tool completion.</param>
    /// <param name="endsWithPlaceholder">Whether the formatter generated the final line as empty detail.</param>
    /// <returns>The open block tail, or null when no closing line is present.</returns>
    internal static string? ContinueToolBlock(string text, bool endsWithPlaceholder)
    {
        const string closingPrefix = ToolBlockDetailIndent + "└";
        var content = text.AsSpan().TrimEnd("\r\n");
        var lineStart = content.LastIndexOf('\n') + 1;
        var lastLine = content[lineStart..];
        if (!lastLine.StartsWith(closingPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        return endsWithPlaceholder
            ? text[..lineStart]
            : $"{content[..(lineStart + ToolBlockDetailIndent.Length)]}│{lastLine[closingPrefix.Length..]}\n";
    }

    /// <summary>Formats one completed semantic check as the compact interactive semantic-checks block.</summary>
    /// <param name="started">The matching check start event.</param>
    /// <param name="completed">The check completion event.</param>
    /// <param name="showOperationDurations">Whether valid host-measured durations should be shown.</param>
    /// <param name="limits">Captured presentation limits.</param>
    /// <returns>A terminal-neutral TUI block with bounded advisory evidence when available.</returns>
    internal static string FormatSemanticCheckCompletion(
        SemanticCheckStarted started,
        SemanticCheckCompleted completed,
        bool showOperationDurations,
        TuiResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(started);
        ArgumentNullException.ThrowIfNull(completed);

        // Recover the producer name from the matching start when an older completion omitted it.
        var checkName = string.IsNullOrWhiteSpace(completed.CheckName)
            ? started.CheckName
            : completed.CheckName;

        // Use the recorded outcome, duration and producer-specific findings.
        var role = GetSemanticFeedbackRole(completed.Analysis, completed.Outcome, checkName);
        return FormatSemanticCheckBlock(
            checkName,
            completed.Phase,
            GetSemanticOutcomeText(completed.Outcome),
            GetElapsedText(completed.ElapsedMilliseconds, showOperationDurations),
            role,
            GetSemanticCheckLines(completed, limits ?? new()));
    }

    /// <summary>Projects verified candidate results as ordinary committed-source checks without recording another execution.</summary>
    internal static IReadOnlyList<PresentationTextItem> GetPromotedChecks(SourceEditAnalysis? analysis, TuiResourceLimits limits)
    {
        // Only exact committed evidence can stand in for a fresh post-edit check.
        if (analysis is not { CandidateReused: true, CommittedGeneration: not null, Pending: false, Obsolete: false })
        {
            return [];
        }

        // Project each enabled producer with its usual expandable findings and a stable identity.
        var items = new List<PresentationTextItem>(2);
        AddCheck("advisory edit analysis", EditFeedbackStage.PostCompiler, analysis.CompilerCompletedSuccessfully);
        if (analysis.Analyzers.Status != "disabled")
        {
            AddCheck("advisory edit analyzers", EditFeedbackStage.PostAnalyzer, analysis.Analyzers.Status == "completed");
        }

        return items;

        void AddCheck(string name, EditFeedbackStage stage, bool complete)
        {
            // Retain the same header, coverage and details as an independently executed check.
            var role = GetSemanticFeedbackRole(analysis, complete ? SemanticCheckOutcome.Completed : SemanticCheckOutcome.Degraded, name);
            var lines = GetEditAnalysisLines(analysis, SemanticCheckPhase.PostMutation, complete, limits, name);
            var block = FormatSemanticCheckBlock(name, SemanticCheckPhase.PostMutation, "pre-edit result reused", null, role, lines);
            var segments = new List<PresentationTextSegment>();
            InteractionEventSegments.AppendLifecycleBlock(segments, block, role);

            // Keep disclosure and row replacement scoped to this edit and producer.
            var summary = GetSemanticFeedbackSummary(analysis, complete, name);
            items.Add(new(segments)
            {
                Disclosure = InteractionEventSegments.CreateBlockDisclosure($"promoted:{analysis.EffectId}:{stage}", block, summary, role, false),
                EditFeedback = new(analysis.EffectId, stage, Revision: analysis.Revision),
            });
        }
    }

    /// <summary>Displays delivered edit evidence without implying another compiler pass or duration.</summary>
    internal static string FormatFinalizedEditFeedback(SourceEditAnalysis analysis, TuiResourceLimits limits)
    {
        var state = analysis.Obsolete ? "obsolete" : analysis.Pending ? "pending"
            : analysis.CommittedGeneration is null || analysis.ProjectsAnalyzed == 0 ? "unavailable"
            : analysis.ProjectsAnalyzed < analysis.ProjectsInScope ? "partial" : "available";
        var generationText = analysis.CommittedGeneration is { } generation
            ? $"Committed source generation: {generation}" : "Committed source generation: unavailable";
        var lines = new List<TuiBlockLine>
        {
            new(TuiBlockLineKind.Item, generationText, PresentationTextRole.Muted),
        };
        if (analysis.CandidateReused)
        {
            lines.Add(new(TuiBlockLineKind.Item, "Evidence: candidate analysis reused; no additional compiler pass", PresentationTextRole.Muted));
        }

        lines.AddRange(GetEditAnalysisLines(analysis, SemanticCheckPhase.PostMutation, true, limits));
        var role = GetFinalizedEditFeedbackRole(analysis);
        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader("Consolidated Edit Feedback", "finalized edit feedback", state, null, role, role),
            lines,
            ChildIndent: "  "));
    }

    /// <summary>Shows recovery acceptance and bounded current diagnostics without claiming an edit was applied.</summary>
    internal static string FormatValidationBaselineRecovery(ValidationBaselineRecoveryResult result, TuiResourceLimits limits)
    {
        // State checkpoint acceptance independently of diagnostic severity and earlier changes.
        var lines = new List<TuiBlockLine>
        {
            new(TuiBlockLineKind.Item, TruncateForDisplay(result.Detail), PresentationTextRole.Status),
            new(TuiBlockLineKind.Item, "Recovery does not validate earlier edits or establish build or test results.", PresentationTextRole.Warning),
        };

        // Use the shared bounded and escaped diagnostic projection, not finalized edit feedback.
        if (result.Analysis is { } analysis)
        {
            lines.AddRange(GetEditAnalysisLines(analysis, SemanticCheckPhase.PostMutation, true, limits));
        }

        var role = result.Established ? PresentationTextRole.Status : PresentationTextRole.Warning;
        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader("Validation Baseline Recovery", "manual recovery", result.Established ? "established" : "not established", null, role, role),
            lines,
            ChildIndent: "  "));
    }

    /// <summary>Uses the same semantic outcome roles in formatted blocks and frontend-neutral segments.</summary>
    internal static PresentationTextRole GetSemanticOutcomeRole(SemanticCheckOutcome outcome)
    {
        return outcome switch
        {
            SemanticCheckOutcome.Completed or SemanticCheckOutcome.Skipped => PresentationTextRole.ToolSuccess,
            SemanticCheckOutcome.Degraded => PresentationTextRole.Warning,
            SemanticCheckOutcome.Failed or SemanticCheckOutcome.Cancelled => PresentationTextRole.ToolFailure,
            _ => PresentationTextRole.Status,
        };
    }

    /// <summary>Maps finalized evidence availability through the ordinary semantic outcome palette.</summary>
    internal static PresentationTextRole GetFinalizedEditFeedbackRole(SourceEditAnalysis analysis)
    {
        var outcome = !analysis.Pending && !analysis.Obsolete && analysis.CommittedGeneration is not null
            && analysis.ProjectsAnalyzed > 0 && analysis.ProjectsAnalyzed >= analysis.ProjectsInScope
                ? SemanticCheckOutcome.Completed : SemanticCheckOutcome.Degraded;
        return GetSemanticFeedbackRole(analysis, outcome);
    }

    /// <summary>Highlights findings and evidence limitations even when the analysis operation completed successfully.</summary>
    internal static PresentationTextRole GetSemanticFeedbackRole(SourceEditAnalysis? analysis, SemanticCheckOutcome outcome, string? checkName = null)
    {
        var (includeCompiler, includeAnalyzers) = GetProducerScope(checkName);
        var compilerSeverity = outcome is not (SemanticCheckOutcome.Failed or SemanticCheckOutcome.Cancelled) && includeCompiler && analysis is not null
            ? SourceEditAnalysisPolicy.GetCompilerFindingSeverity(analysis) : null;
        if (outcome is SemanticCheckOutcome.Failed or SemanticCheckOutcome.Cancelled
            || (analysis is { Obsolete: false } && (compilerSeverity == DiagnosticSeverity.Error
                || GetScopedDiagnostics(analysis, checkName).Any(item => item.Severity == DiagnosticSeverity.Error))))
        {
            return PresentationTextRole.Error;
        }

        if (analysis is null)
        {
            return outcome == SemanticCheckOutcome.Completed ? PresentationTextRole.Warning : GetSemanticOutcomeRole(outcome);
        }

        if (analysis.Obsolete
            || (includeCompiler && (analysis.Pending || analysis.ProjectsAnalyzed == 0 || analysis.ProjectsAnalyzed < analysis.ProjectsInScope
                || analysis.CurrentWarnings is null || compilerSeverity == DiagnosticSeverity.Warning))
            || (includeAnalyzers && (analysis.Analyzers.Status is not ("disabled" or "completed" or "skipped")
                || (analysis.Analyzers.Status == "completed" && HasMissingAnalyzerCoverage(analysis.Analyzers))))
            || AreScopedFindingsTruncated(analysis, checkName)
            || GetScopedDiagnostics(analysis, checkName).Any(item => item.Severity == DiagnosticSeverity.Warning))
        {
            return PresentationTextRole.Warning;
        }

        return GetSemanticOutcomeRole(outcome);
    }

    /// <summary>Summarizes only the evidence owned by a check, or both producers for finalized feedback.</summary>
    internal static string GetSemanticFeedbackSummary(SourceEditAnalysis? analysis, bool countsAvailable, string? checkName = null)
    {
        if (analysis is null)
        {
            return "details";
        }

        if (analysis.Obsolete)
        {
            return analysis.Analyzers.Status == "cancelled"
                ? "analysis cancelled; results unavailable"
                : "obsolete evidence";
        }

        var (includeCompiler, includeAnalyzers) = GetProducerScope(checkName);
        var summary = includeCompiler
            ? analysis.Pending ? $"pending; {analysis.ProjectsAnalyzed}/{analysis.ProjectsInScope} projects"
                : analysis.ProjectsAnalyzed == 0 ? "coverage unavailable"
                : $"{(countsAvailable ? $"{analysis.CurrentErrors} errors in coverage" : "error totals unknown")}; {(analysis.CurrentWarnings is { } warnings ? $"{warnings} warnings" : "warnings unknown")}; {analysis.ProjectsAnalyzed}/{analysis.ProjectsInScope} projects"
                    + (analysis.ProjectsAnalyzed < analysis.ProjectsInScope ? "; coverage incomplete" : string.Empty)
            : string.Empty;
        if (includeAnalyzers && (analysis.Analyzers.Status != "disabled" || !includeCompiler))
        {
            var analyzers = analysis.Analyzers;
            summary += (summary.Length > 0 ? "; " : string.Empty)
                + $"analyzers {analyzers.Status}; {analyzers.DocumentsAnalyzed}/{analyzers.DocumentsInScope} documents"
                + FormatNotApplicableCoverage(analyzers);
            if (analyzers.Status is "completed" or "partial")
            {
                summary += $"; {analyzers.ReportableFindings} analyzer findings" + FormatAnalyzerSeverityCounts(analyzers);
                if (HasMissingAnalyzerCoverage(analyzers))
                {
                    summary += "; coverage incomplete";
                }
            }
        }

        if (AreScopedFindingsTruncated(analysis, checkName))
        {
            summary += "; limited findings";
        }

        if ((includeCompiler && analysis.OutputFiltered) || (includeAnalyzers && analysis.Analyzers.OutputFiltered))
        {
            summary += "; exclusions apply";
        }

        return summary;
    }

    /// <summary>Identifies the diagnostic producer consistently in live and retained check output.</summary>
    internal static string GetSemanticCheckCaption(string checkName)
    {
        return SemanticCheckNames.IsAnalyzer(checkName) ? "Analyzer Checks" : "Compiler Checks";
    }

    /// <summary>Names advisory phases consistently in live activity and retained completion blocks.</summary>
    internal static string GetSemanticCheckTitle(SemanticCheckPhase phase, string checkName)
    {
        var sanitizedCheckName = TruncateForDisplay(checkName);
        if (checkName is SemanticCheckNames.RecoveryCompiler or SemanticCheckNames.RecoveryAnalyzers)
        {
            return "manual validation baseline recovery";
        }

        if (checkName is SemanticCheckNames.EditCompiler or SemanticCheckNames.EditAnalyzers)
        {
            return phase switch
            {
                SemanticCheckPhase.PreMutation => "pre-mutation candidate analysis",
                SemanticCheckPhase.PostMutation => "post-mutation committed-source analysis",
                _ => sanitizedCheckName,
            };
        }

        return phase == SemanticCheckPhase.Baseline
            && !sanitizedCheckName.Contains("pre-apply", StringComparison.OrdinalIgnoreCase)
                ? sanitizedCheckName + " (pre-apply baseline capture)"
                : sanitizedCheckName;
    }

    /// <summary>Formats one structured implementation-plan proposal as a guided interactive lifecycle block.</summary>
    /// <param name="proposed">The host-owned plan proposal event.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatPlanProposal(PlanProposed proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        ArgumentNullException.ThrowIfNull(proposed.Plan);

        var lines = new List<TuiBlockLine>
        {
            new(TuiBlockLineKind.Body, proposed.Plan.Summary, PresentationTextRole.Muted),
            new(TuiBlockLineKind.Body, string.Empty, PresentationTextRole.Muted),
            new(TuiBlockLineKind.Body, "Steps:", PresentationTextRole.Muted),
        };
        lines.AddRange(proposed.Plan.Steps.Select((step, index) => new TuiBlockLine(
            TuiBlockLineKind.Item,
            $"{index + 1}. {step.Title} - {step.ExpectedOutcome}",
            PresentationTextRole.Muted)));

        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(
                "PLAN",
                $"revision {proposed.Plan.Revision}",
                Outcome: null,
                ElapsedText: null,
                PresentationTextRole.Status,
                PresentationTextRole.Status),
            lines));
    }

    /// <summary>Formats one host-owned plan auto-approval event as a guided interactive lifecycle block.</summary>
    /// <param name="approved">The host-owned plan auto-approval event.</param>
    /// <param name="riskBasis">Optional concise explanation for the projected risk classification.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatPlanAutoApproval(PlanAutoApproved approved, string? riskBasis = null)
    {
        ArgumentNullException.ThrowIfNull(approved);

        var lines = new List<TuiBlockLine>
        {
            new(TuiBlockLineKind.Body, $"Revision: {approved.Revision}", PresentationTextRole.Muted),
            new(TuiBlockLineKind.Body, $"Risk: {approved.Risk}", PresentationTextRole.Muted),
        };
        if (!string.IsNullOrWhiteSpace(riskBasis))
        {
            lines.Add(new TuiBlockLine(TuiBlockLineKind.Body, $"Risk basis: {riskBasis}", PresentationTextRole.Muted));
        }

        lines.Add(new TuiBlockLine(TuiBlockLineKind.Body, $"Policy: {approved.Policy}", PresentationTextRole.Muted));
        lines.Add(new TuiBlockLine(TuiBlockLineKind.Item, $"Reason: {approved.Reason}", PresentationTextRole.Muted));

        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(
                "PLAN",
                "auto-approved",
                Outcome: null,
                ElapsedText: null,
                PresentationTextRole.Success,
                PresentationTextRole.Success),
            lines));
    }

    /// <summary>Formats one mutation proposal start event as a guided interactive lifecycle block.</summary>
    /// <param name="started">The host-owned mutation proposal start event.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatMutationProposalStarted(MutationProposalStarted started)
    {
        ArgumentNullException.ThrowIfNull(started);

        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(
                "MUTATION",
                "Generating edits",
                Outcome: null,
                ElapsedText: null,
                PresentationTextRole.Status,
                PresentationTextRole.Status),
            [new TuiBlockLine(TuiBlockLineKind.Item, FormatAttempt(started.AttemptNumber, started.MaximumAttempts), PresentationTextRole.Muted)]));
    }

    /// <summary>Formats one mutation proposal repair attempt event as a guided interactive lifecycle block.</summary>
    /// <param name="repair">The host-owned mutation proposal repair attempt event.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatMutationProposalRepairAttempt(MutationProposalRepairAttempted repair)
    {
        ArgumentNullException.ThrowIfNull(repair);

        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(
                "MUTATION",
                "Retrying proposal with correction evidence",
                Outcome: null,
                ElapsedText: null,
                PresentationTextRole.Warning,
                PresentationTextRole.Warning),
            [
                new TuiBlockLine(TuiBlockLineKind.Body, FormatAttempt(repair.AttemptNumber, repair.MaximumAttempts), PresentationTextRole.Muted),
                new TuiBlockLine(TuiBlockLineKind.Item, $"Reason: {repair.Reason}", PresentationTextRole.Muted),
            ]));
    }

    /// <summary>Formats one generic model correction attempt as a guided interactive lifecycle block.</summary>
    /// <param name="correction">The host-owned model correction attempt event.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatModelCorrectionAttempt(ModelCorrectionAttempted correction)
    {
        ArgumentNullException.ThrowIfNull(correction);

        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(
                "CORRECTION",
                "Retrying model request",
                Outcome: null,
                ElapsedText: null,
                PresentationTextRole.Warning,
                PresentationTextRole.Warning),
            [
                new TuiBlockLine(TuiBlockLineKind.Body, FormatAttempt(correction.AttemptNumber, correction.MaximumAttempts), PresentationTextRole.Muted),
                new TuiBlockLine(TuiBlockLineKind.Item, $"Category: {correction.Category}", PresentationTextRole.Muted),
                new TuiBlockLine(TuiBlockLineKind.Item, $"Reason: {correction.SafeReason}", PresentationTextRole.Muted),
            ]));
    }

    /// <summary>Formats post-apply mutation validation start as a guided interactive lifecycle block.</summary>
    /// <param name="stages">Configured validation stages that will provide post-apply evidence.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatMutationValidationStarted(IReadOnlyList<MutationValidationStage> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);

        var stageList = stages.Count == 0
            ? "configured validation"
            : string.Join(", ", stages.Select(stage => stage.ToString().ToLowerInvariant()));
        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(
                "MUTATION",
                "Validating applied mutation",
                Outcome: null,
                ElapsedText: null,
                PresentationTextRole.Status,
                PresentationTextRole.Status),
            [new TuiBlockLine(TuiBlockLineKind.Item, $"Stages: {stageList}", PresentationTextRole.Muted)]));
    }

    /// <summary>Formats one applied mutation as a guided interactive lifecycle block.</summary>
    /// <param name="applied">The host-owned applied mutation event.</param>
    /// <param name="requiredApproval">The previously rendered approval mode for the mutation set, when known.</param>
    /// <param name="detail">Optional concise plan-derived detail for the applied mutation.</param>
    /// <param name="mutationCount">Number of successfully applied mutations for this file in the committed batch.</param>
    /// <returns>A terminal-neutral TUI presentation block.</returns>
    internal static string FormatMutationApplied(
        MutationApplied applied,
        MutationApprovalLevel? requiredApproval = null,
        string? detail = null,
        int mutationCount = 1)
    {
        ArgumentNullException.ThrowIfNull(applied);

        var path = applied.RelativePath ?? applied.MutationId.ToString();
        var title = requiredApproval == MutationApprovalLevel.PolicyAutoApproved
            ? "Applied under the active approval policy"
            : "Applied";
        var message = mutationCount == 1
            ? $"Mutation applied: {path}"
            : $"{mutationCount} mutations successfully applied to {path}";
        var lines = new List<TuiBlockLine>
        {
            new(TuiBlockLineKind.Body, message, PresentationTextRole.Muted),
        };
        if (!string.IsNullOrWhiteSpace(detail))
        {
            lines.Add(new TuiBlockLine(TuiBlockLineKind.Item, detail, PresentationTextRole.Muted));
        }

        return FormatBlock(new TuiBlockPresentation(
            new TuiBlockHeader(
                "MUTATION",
                title,
                Outcome: null,
                ElapsedText: null,
                PresentationTextRole.Success,
                PresentationTextRole.Success),
            lines));
    }

    /// <summary>Formats a unified diff as compact presentation-owned hunks.</summary>
    /// <param name="unifiedDiff">Authoritative unified diff text.</param>
    /// <returns>Display-only diff text with compact unchanged context and one blank line after each hunk header.</returns>
    internal static string FormatUnifiedDiffForDisplay(string unifiedDiff)
    {
        ArgumentNullException.ThrowIfNull(unifiedDiff);
        if (unifiedDiff.Length == 0)
        {
            return string.Empty;
        }

        var lines = SplitLines(unifiedDiff);
        var builder = new StringBuilder(unifiedDiff.Length + 16);
        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index];
            if (!IsHunkHeader(line))
            {
                builder.Append(line);
                index++;
                continue;
            }

            builder.Append(line);
            builder.AppendLine();
            index++;

            var hunkStart = index;
            while (index < lines.Length
                && !IsHunkHeader(lines[index])
                && !IsDiffFileBoundary(lines, index))
            {
                index++;
            }

            AppendCompactHunkBody(builder, lines[hunkStart..index]);
        }

        return builder.ToString();
    }

    private static string FormatAttempt(int attemptNumber, int maximumAttempts)
    {
        return $"Attempt: {attemptNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)}/"
            + maximumAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string FormatBlock(TuiBlockPresentation block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var builder = new StringBuilder();
        AppendHeader(builder, block.Header, block.OuterIndent);
        AppendLines(builder, block.Lines, block.ChildIndent, block.OuterIndent);
        return builder.ToString();
    }

    private static void AppendHeader(
        StringBuilder builder,
        TuiBlockHeader header,
        string outerIndent)
    {
        builder.Append(outerIndent);
        builder.Append(TruncateForDisplay(header.Label));
        builder.Append(": ");
        builder.Append(TruncateForDisplay(header.Title));
        if (!string.IsNullOrWhiteSpace(header.Outcome))
        {
            builder.Append(" - ");
            builder.Append(TruncateForDisplay(header.Outcome));
        }

        if (!string.IsNullOrWhiteSpace(header.ElapsedText))
        {
            builder.Append(" \u00B7 ");
            builder.Append(TruncateForDisplay(header.ElapsedText));
        }

        builder.AppendLine();
    }

    private static void AppendLines(
        StringBuilder builder,
        IReadOnlyList<TuiBlockLine> lines,
        string childIndent,
        string outerIndent)
    {
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var isLast = index == lines.Count - 1;
            var hasFollowingBody = !isLast && lines[index + 1].Kind == TuiBlockLineKind.Body;
            if (line.Kind == TuiBlockLineKind.Item && !hasFollowingBody)
            {
                AppendItemLine(builder, line.Text, isLast, childIndent, outerIndent);
                continue;
            }

            AppendBodyLine(builder, line.Text, childIndent, outerIndent, line.PreserveText, isLast);
        }
    }

    private static void AppendBodyLine(
        StringBuilder builder,
        string text,
        string childIndent,
        string outerIndent,
        bool preserveText,
        bool isLast)
    {
        var lines = SplitBlockText(text, preserveText);
        var lastContentIndex = lines.Count - 1;
        while (isLast && lastContentIndex > 0 && lines[lastContentIndex].Length == 0)
        {
            lastContentIndex--;
        }

        for (var index = 0; index < lines.Count; index++)
        {
            if (isLast && index > lastContentIndex)
            {
                builder.AppendLine();
                continue;
            }

            var line = lines[index];
            builder.Append(outerIndent);
            builder.Append(childIndent);
            builder.Append(isLast && index == lastContentIndex ? '\u2514' : '\u2502');
            if (line.Length > 0)
            {
                builder.Append(' ');
                builder.Append(line);
            }

            builder.AppendLine();
        }
    }

    private static void AppendItemLine(
        StringBuilder builder,
        string text,
        bool isLast,
        string childIndent,
        string outerIndent)
    {
        builder.Append(outerIndent);
        builder.Append(childIndent);
        builder.Append(isLast ? '\u2514' : '\u251C');
        var itemText = TruncateForDisplay(text);
        if (itemText.Length > 0)
        {
            builder.Append(' ');
            builder.Append(itemText);
        }

        builder.AppendLine();
    }

    private static IReadOnlyList<string> SplitBlockText(string text, bool preserveText = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return [string.Empty];
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        return preserveText
            ? lines
            : [.. lines.Select(TruncateForDisplay)];
    }

    private static bool IsBuiltInMemoryTool(ToolInvocationStarted started, ToolActivitySource? source)
    {
        return started.ToolName is "memories" or "repository_intelligence" or "repository_archeology"
            && source is not { Kind: not ToolActivitySourceKind.BuiltIn };
    }

    private static string FormatArcheologyOutput(JsonElement root)
    {
        var output = new StringBuilder();
        AppendArcheologyFields(
            output,
            root,
            [("Status", "Status"), ("ReasonCode", "Reason"), ("Message", "Message"),
             ("TerminationReason", "Termination"), ("ChildRunId", "Child run"), ("Complete", "Complete")]);
        if (root.TryGetProperty("Investigation", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            if (details.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in children.EnumerateArray())
                {
                    AppendArcheologyFields(output, child, [("status", "Child status"), ("summary", "Summary")]);
                    if (child.TryGetProperty("findings", out var findings) && findings.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var finding in findings.EnumerateArray())
                        {
                            AppendArcheologyFields(
                                output,
                                finding,
                                [("title", "Finding"), ("filePath", "Path"), ("line", "Line"), ("symbol", "Symbol"),
                                 ("evidence", "Evidence"), ("confidence", "Confidence"), ("uncertainty", "Uncertainty"),
                                 ("category", "Category"), ("severity", "Severity"), ("recommendation", "Recommendation"), ("consequence", "Consequence")]);
                        }
                    }

                    AppendArcheologyItems(output, child, "omissions", "Omission");
                    if (child.TryGetProperty("usage", out var usage))
                    {
                        AppendArcheologyFields(output, usage, [("modelTokens", "Model tokens"), ("toolCalls", "Tool calls")]);
                    }
                }
            }

            AppendArcheologyItems(output, details, "omissions", "Omission");
            AppendArcheologyItems(output, details, "disagreements", "Disagreement");
        }

        if (root.TryGetProperty("References", out var references) && references.ValueKind == JsonValueKind.Array)
        {
            foreach (var reference in references.EnumerateArray())
            {
                AppendArcheologyFields(
                    output,
                    reference,
                    [("Id", "Reference"), ("Path", "Path"), ("Revision", "Commit"), ("Source", "Source"), ("SourceIdentifier", "Source identifier")]);
            }
        }

        AppendArcheologyItems(output, root, "Limitations", "Limitation");
        AppendArcheologyFields(output, root, [("OmittedReferences", "Omitted references")]);
        return output.ToString().TrimEnd();
    }

    private static void AppendArcheologyFields(StringBuilder output, JsonElement element, IReadOnlyList<(string Field, string Label)> fields)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var (field, label) in fields)
        {
            if (element.TryGetProperty(field, out var value)
                && value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                && !string.IsNullOrWhiteSpace(value.ToString()))
            {
                output.Append(label).Append(": ").AppendLine(value.ToString());
            }
        }
    }

    private static void AppendArcheologyItems(StringBuilder output, JsonElement element, string field, string label)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String))
            {
                output.Append(label).Append(": ").AppendLine(item.GetString());
            }
        }
    }

    private static string? GetMemoryOutput(ToolInvocationStarted started, ToolInvocationCompleted completed, int maximumInspectionCharacters, out string? summary)
    {
        summary = null;
        if (!completed.Succeeded)
        {
            return string.IsNullOrWhiteSpace(started.TransientActivityDetail)
                ? null
                : PrepareMemoryOutput("Requested memory:\n" + started.TransientActivityDetail, maximumInspectionCharacters);
        }

        if (string.IsNullOrWhiteSpace(completed.ResultJson)
            || completed.ResultJson.Length > maximumInspectionCharacters)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(completed.ResultJson);
            var root = document.RootElement;
            if (started.ToolName == "repository_archeology" && root.ValueKind == JsonValueKind.Object)
            {
                return PrepareMemoryOutput(FormatArcheologyOutput(root), maximumInspectionCharacters);
            }

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("Outcome", out var outcome)
                || outcome.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("Entries", out var entries)
                || entries.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            // Keep an uncommitted addition distinct from returned or successfully stored memories.
            if (started.ToolName == "memories"
                && outcome.GetString() == "reconciliationRequired"
                && root.TryGetProperty("Action", out var memoryAction)
                && memoryAction.ValueKind == JsonValueKind.String
                && memoryAction.GetString() == "add")
            {
                var proposal = string.IsNullOrWhiteSpace(started.TransientActivityDetail)
                    ? "Proposed memory text unavailable."
                    : "Proposed memory:\n" + started.TransientActivityDetail;
                var candidateCount = entries.GetArrayLength();
                summary = $"{candidateCount} {(candidateCount == 1 ? "memory" : "memories")} to reconcile (not added)";
                return PrepareMemoryOutput(
                    "Not added: host requests reconciliation before adding.\n" + proposal,
                    maximumInspectionCharacters);
            }

            var output = new StringBuilder();
            output.Append("Outcome: ").AppendLine(outcome.GetString());
            foreach (var field in new[] { "ReasonCode", "Resolution", "IsComplete", "QueryTruncated", "OmittedEntries" })
            {
                if (root.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null)
                {
                    output.Append(field).Append(": ").AppendLine(value.ToString());
                }
            }

            if (root.TryGetProperty("Action", out var action)
                && action.ValueKind == JsonValueKind.String
                && action.GetString() is "coverage" or "updateCoverage" or "initializeCoverage")
            {
                if (root.TryGetProperty("Coverage", out var coverage)
                    && coverage.ValueKind == JsonValueKind.Object
                    && coverage.TryGetProperty("Items", out var items)
                    && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object
                            || !item.TryGetProperty("Area", out var area) || area.ValueKind != JsonValueKind.String
                            || !item.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.String)
                        {
                            return null;
                        }

                        output.Append("Investigation: ").Append(area.GetString()).Append(" — ").Append(status.GetString());
                        if (item.TryGetProperty("Priority", out var priority) && priority.ValueKind == JsonValueKind.String && priority.GetString() == "optional")
                        {
                            output.Append(" (optional)");
                        }

                        output.AppendLine();
                    }

                    if (items.GetArrayLength() == 0 && action.GetString() == "coverage")
                    {
                        output.AppendLine("No investigation checklist items on this page.");
                    }

                    if (coverage.TryGetProperty("NextAfterKey", out var cursor)
                        && cursor.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(cursor.GetString()))
                    {
                        output.AppendLine("More investigation checklist items available.");
                    }
                }

                return PrepareMemoryOutput(output.ToString().TrimEnd(), maximumInspectionCharacters);
            }

            // Render validated memory entries only after handling investigation-checklist responses.
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("Id", out var id)
                    || id.ValueKind != JsonValueKind.String
                    || !entry.TryGetProperty("Text", out var text)
                    || text.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                var memoryType = entry.TryGetProperty("MemoryType", out var suppliedMemoryType)
                    ? suppliedMemoryType.ValueKind == JsonValueKind.String
                        ? suppliedMemoryType.GetString()
                        : null
                    : "situational";
                if (memoryType is not ("standingPreference" or "situational"))
                {
                    return null;
                }

                if (memoryType == "standingPreference" && started.ToolName != "repository_intelligence")
                {
                    continue;
                }

                output.Append("Memory ").Append(id.GetString()).Append(" [")
                    .Append(memoryType).AppendLine("]:");
                output.AppendLine(text.GetString());
                if (started.ToolName == "repository_intelligence" && entry.TryGetProperty("Supports", out var supports) && supports.ValueKind == JsonValueKind.Array)
                {
                    foreach (var support in supports.EnumerateArray())
                    {
                        if (support.TryGetProperty("Path", out var path))
                        {
                            output.Append("  Source: ").AppendLine(path.GetString());
                        }
                    }
                }
            }

            if (entries.GetArrayLength() == 0)
            {
                output.AppendLine("No memories returned.");
            }

            if (root.TryGetProperty("OmittedEntries", out var omitted)
                && omitted.ValueKind == JsonValueKind.Number
                && omitted.TryGetInt32(out var count)
                && count > 0)
            {
                output.Append("Omitted memories: ").Append(count).AppendLine(". Use /memory inspect <id> for an individual note.");
            }

            if (root.TryGetProperty("StandingPreferenceWarning", out var warning)
                && warning.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(warning.GetString()))
            {
                output.AppendLine();
                output.AppendLine(warning.GetString());
            }

            var returnedCount = entries.GetArrayLength();
            var operation = outcome.GetString() switch
            {
                "matches" => "recalled",
                "listed" => "listed",
                "added" => "added",
                "updated" => "updated",
                "reconciliationRequired" => "to reconcile",
                "no_matches" or "noMatches" => "returned",
                _ => null,
            };

            // Domain failures can be successful tool invocations. Keep their notices visible.
            if (operation is not null
                && (!root.TryGetProperty("IsComplete", out var complete) || complete.ValueKind != JsonValueKind.False))
            {
                summary = $"{returnedCount} {(returnedCount == 1 ? "memory" : "memories")} {operation}";
            }

            return PrepareMemoryOutput(output.ToString().TrimEnd(), maximumInspectionCharacters);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string PrepareMemoryOutput(string output, int maximumInspectionCharacters)
    {
        return PrepareBoundedOutput(output, maximumInspectionCharacters, "\n[memory output truncated by console display bound]");
    }

    private static string PrepareBoundedOutput(string output, int maximumInspectionCharacters, string truncationMarker)
    {
        var encoded = TerminalControlEncoder.Encode(NormalizeInspectionLineEndings(output));
        if (encoded.Length <= maximumInspectionCharacters)
        {
            return encoded;
        }

        if (maximumInspectionCharacters <= truncationMarker.Length)
        {
            return truncationMarker[..maximumInspectionCharacters];
        }

        var length = maximumInspectionCharacters - truncationMarker.Length;
        if (length > 0 && char.IsHighSurrogate(encoded[length - 1]))
        {
            length--;
        }

        return encoded[..length] + truncationMarker;
    }

    private static bool ShouldInspectCodeExploreOutput(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        bool inspectCodeExploreOutput)
    {
        return inspectCodeExploreOutput
            && completed.Succeeded
            && string.Equals(started.ToolName, "code_explore", StringComparison.Ordinal)
            && (!string.IsNullOrWhiteSpace(completed.ModelResultContent)
                || !string.IsNullOrWhiteSpace(completed.ResultJson));
    }

    private static string PrepareInspectionOutput(string output, bool isJson, int maximumInspectionCharacters)
    {
        return PrepareBoundedOutput(
            isJson ? FormatJsonForInspection(output) : output,
            maximumInspectionCharacters,
            "\n[code_explore inspection truncated by TUI display bound]");
    }

    private static string NormalizeInspectionLineEndings(string output)
    {
        return output.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
    }

    private static string FormatJsonForInspection(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            return JsonSerializer.Serialize(
                document.RootElement,
                new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return output;
        }
    }

    private static void AppendCompactHunkBody(StringBuilder builder, IReadOnlyList<string> body)
    {
        if (body.Count == 0)
        {
            return;
        }

        // Mark changed lines and their surrounding context before emitting compacted output.
        var keep = new bool[body.Count];
        var hasChangedLine = false;
        for (var index = 0; index < body.Count; index++)
        {
            if (!IsChangedDiffLine(body[index]))
            {
                continue;
            }

            hasChangedLine = true;
            var start = Math.Max(0, index - DiffContextLines);
            var end = Math.Min(body.Count - 1, index + DiffContextLines);
            for (var keepIndex = start; keepIndex <= end; keepIndex++)
            {
                keep[keepIndex] = true;
            }
        }

        if (!hasChangedLine)
        {
            foreach (var line in body)
            {
                builder.Append(line);
            }

            return;
        }

        // Collapse each omitted run into one marker while preserving retained line order.
        var hidden = 0;
        for (var index = 0; index < body.Count; index++)
        {
            if (keep[index])
            {
                AppendHiddenMarker(builder, ref hidden);
                builder.Append(body[index]);
                continue;
            }

            hidden++;
        }

        AppendHiddenMarker(builder, ref hidden);
    }

    private static void AppendHiddenMarker(StringBuilder builder, ref int hidden)
    {
        if (hidden == 0)
        {
            return;
        }

        builder.Append("  ... ");
        builder.Append(hidden.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.Append(hidden == 1 ? " unchanged line hidden ..." : " unchanged lines hidden ...");
        builder.AppendLine();
        hidden = 0;
    }

    private static string[] SplitLines(string value)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < value.Length)
        {
            var newline = value.IndexOf('\n', start);
            var end = newline < 0 ? value.Length : newline + 1;
            lines.Add(value[start..end]);
            start = end;
        }

        return [.. lines];
    }

    private static bool IsHunkHeader(string line)
    {
        return line.TrimEnd('\r', '\n').StartsWith("@@", StringComparison.Ordinal);
    }

    private static bool IsDiffFileBoundary(IReadOnlyList<string> lines, int index)
    {
        if (index < 0 || index >= lines.Count)
        {
            return false;
        }

        var line = lines[index];
        if (line.StartsWith("diff ", StringComparison.Ordinal))
        {
            return true;
        }

        return IsUnifiedFileFromHeader(line)
            && index + 1 < lines.Count
            && IsUnifiedFileToHeader(lines[index + 1]);
    }

    private static bool IsUnifiedFileFromHeader(string line)
    {
        return line.StartsWith("--- a/", StringComparison.Ordinal)
                || line.StartsWith("--- /dev/null", StringComparison.Ordinal);
    }

    private static bool IsUnifiedFileToHeader(string line)
    {
        return line.StartsWith("+++ b/", StringComparison.Ordinal)
                || line.StartsWith("+++ /dev/null", StringComparison.Ordinal);
    }

    private static bool IsChangedDiffLine(string line)
    {
        var content = line.TrimStart('\r', '\n');
        return (content.StartsWith('+') && !content.StartsWith("+++", StringComparison.Ordinal))
            || (content.StartsWith('-') && !content.StartsWith("---", StringComparison.Ordinal));
    }

    private static string GetToolHeadingIdentity(ToolInvocationStarted started, ToolActivitySource? source)
    {
        return GetToolRequestorPrefix(started.ActivityOrigin) + GetToolRequestorPrefix(started.RequestedBy)
            + (started.IsScriptOrigin ? "(csharp_scripting) " : string.Empty) + GetToolIdentity(started.ToolName, source);
    }

    private static string GetToolIdentity(string toolName, ToolActivitySource? source)
    {
        if (source?.Kind == ToolActivitySourceKind.Mcp && !string.IsNullOrWhiteSpace(source.DisplayName))
        {
            return TruncateForDisplay(source.DisplayName) + "/" + TruncateForDisplay(toolName);
        }

        return TruncateForDisplay(toolName);
    }

    private static string GetToolRequestorPrefix(string? requestedBy)
    {
        if (string.IsNullOrWhiteSpace(requestedBy)
            || string.Equals(requestedBy, "model", StringComparison.OrdinalIgnoreCase)
            || string.Equals(requestedBy, "host", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return $"({TruncateForDisplay(requestedBy)}) ";
    }

    private static string GetOutcomeText(ToolInvocationCompleted completed)
    {
        return completed.Outcome switch
        {
            OperationActivityOutcome.Cancelled => "cancelled",
            OperationActivityOutcome.TimedOut => "timed out",
            OperationActivityOutcome.Completed => "completed",
            OperationActivityOutcome.Failed => "failed",
            _ => completed.Succeeded ? "completed" : "failed",
        };
    }

    private static string? GetElapsedText(long? elapsedMilliseconds, bool showOperationDurations)
    {
        return showOperationDurations
            && elapsedMilliseconds is { } elapsed
            && OperationDurationFormatter.TryFormat(elapsed, out var formatted)
                ? formatted
                : null;
    }

    private static PresentationTextRole GetToolOutcomeRole(ToolInvocationCompleted completed)
    {
        return completed.Outcome switch
        {
            OperationActivityOutcome.Completed => PresentationTextRole.ToolSuccess,
            OperationActivityOutcome.Failed or OperationActivityOutcome.Cancelled or OperationActivityOutcome.TimedOut => PresentationTextRole.ToolFailure,
            _ => completed.Succeeded ? PresentationTextRole.ToolSuccess : PresentationTextRole.ToolFailure,
        };
    }

    private static string? GetToolDetail(
        ToolInvocationStarted started,
        ToolInvocationCompleted? completed,
        ToolActivitySource? source,
        string? editDetail = null)
    {
        // Identify the tool before attaching its host-owned result.
        var detail = new StringBuilder();
        if (source is { Kind: not ToolActivitySourceKind.Unknown } && !string.IsNullOrWhiteSpace(source.DisplayName))
        {
            detail.Append(source.Kind switch
            {
                ToolActivitySourceKind.Mcp => "mcp ",
                ToolActivitySourceKind.Extension => "extension ",
                ToolActivitySourceKind.BuiltIn => "built-in ",
                _ => string.Empty,
            });
            detail.Append(source.DisplayName);
        }

        var activityDetail = IsBuiltInMemoryTool(started, source)
            ? started.ActivityDetail
            : completed?.TransientActivityDetail ?? started.TransientActivityDetail ?? started.ActivityDetail;
        if (completed is not null && GetBuiltInReadResultDetail(started, completed, source) is { } readDetail)
        {
            activityDetail = readDetail;
        }

        var resultDetail = editDetail ?? (completed is null ? null : GetBuiltInSearchResultDetail(started, completed, source));
        if (resultDetail is not null)
        {
            activityDetail = string.IsNullOrWhiteSpace(activityDetail)
                ? resultDetail
                : editDetail is not null ? $"{resultDetail} · {activityDetail}" : $"{activityDetail} · {resultDetail}";
        }
        else if (completed is { Succeeded: true, IsTruncated: true })
        {
            activityDetail = string.IsNullOrWhiteSpace(activityDetail)
                ? "truncated"
                : $"{activityDetail} · truncated";
        }

        AppendDetailPart(detail, activityDetail);
        if (completed is { Succeeded: false })
        {
            AppendDetailPart(detail, completed.Error);
        }

        return detail.Length == 0
            ? null
            : TruncateForDisplay(detail.ToString());
    }

    private static string? GetBuiltInReadResultDetail(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        ToolActivitySource? source)
    {
        if (!completed.Succeeded || string.IsNullOrWhiteSpace(completed.ResultJson)
            || started.ToolName != "read_file" || source is { Kind: not ToolActivitySourceKind.BuiltIn })
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(completed.ResultJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Path", out var path)
                || path.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            if (root.TryGetProperty("BytesRead", out var bytes) && bytes.ValueKind == JsonValueKind.Number
                && bytes.TryGetInt64(out var length) && length >= 0)
            {
                return $"{length:N0} bytes, {path.GetString()}";
            }

            // Older stored image results predate BytesRead; replay their validated metadata.
            if (root.TryGetProperty("Image", out var image) && image.ValueKind == JsonValueKind.Object
                && image.TryGetProperty("ByteLength", out bytes) && bytes.ValueKind == JsonValueKind.Number
                && bytes.TryGetInt64(out length) && length >= 0)
            {
                return $"{length:N0} bytes, {path.GetString()}";
            }

            if (root.TryGetProperty("StartLine", out var start) && start.ValueKind == JsonValueKind.Number
                && start.TryGetInt32(out var startLine) && startLine > 0
                && root.TryGetProperty("EndLine", out var end) && end.ValueKind == JsonValueKind.Number
                && end.TryGetInt32(out var endLine) && endLine >= startLine)
            {
                return $"lines {startLine}-{endLine}, {path.GetString()}";
            }

            return path.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetBuiltInEditResultDetail(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        ToolActivitySource? source,
        out EditFeedbackRow? receiptRow,
        out SourceEditAnalysis? reusedAnalysis)
    {
        // Accept correlation only from successful built-in edit results.
        receiptRow = null;
        reusedAnalysis = null;
        if (!completed.Succeeded
            || string.IsNullOrWhiteSpace(completed.ResultJson)
            || !string.Equals(started.ToolName, "edit_source", StringComparison.Ordinal)
            || source is { Kind: not ToolActivitySourceKind.BuiltIn })
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(completed.ResultJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty(nameof(SourceEditReceipt.Status), out var status)
                || status.ValueKind != JsonValueKind.Number
                || !status.TryGetInt32(out var statusValue)
                || statusValue != (int)SourceEditStatus.Applied
                || !root.TryGetProperty(nameof(SourceEditReceipt.ChangedFiles), out var files)
                || files.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            // A pending receipt acknowledges the write. Settled tool completions follow their checks.
            var feedbackPending = root.TryGetProperty(nameof(SourceEditReceipt.PostEditFeedbackPending), out var pending)
                && pending.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty(nameof(SourceEditReceipt.EffectId), out var effect)
                && effect.ValueKind == JsonValueKind.String && effect.TryGetGuid(out var id) && id != Guid.Empty)
            {
                receiptRow = new(id, feedbackPending ? EditFeedbackStage.Applied : EditFeedbackStage.Completed);
            }

            // Promoted candidate evidence has no separate post-edit completion event.
            var prefix = feedbackPending ? "Applied while post-edit checks were pending - " : string.Empty;
            if (!feedbackPending && receiptRow is not null && root.TryGetProperty(nameof(SourceEditReceipt.Analysis), out var analysis)
                && analysis.ValueKind == JsonValueKind.Object && analysis.TryGetProperty(nameof(SourceEditAnalysis.CandidateReused), out var reused)
                && reused.ValueKind == JsonValueKind.True)
            {
                // Older or malformed optional evidence cannot invalidate the authoritative disk receipt.
                try
                {
                    var evidence = analysis.Deserialize<SourceEditAnalysis>();
                    if (evidence is { Obsolete: false, Pending: false, CommittedGeneration: not null, Analyzers.Omissions: not null, Omissions: not null, Diagnostics: not null }
                        && evidence.EffectId == receiptRow.EffectId && evidence.Diagnostics.All(diagnostic => diagnostic is not null))
                    {
                        reusedAnalysis = evidence;
                    }
                }
                catch (JsonException)
                {
                    // The receipt still identifies the files even when its optional analysis cannot be read.
                }
            }

            // Keep the check disposition ahead of the bounded list of changed paths.
            var count = files.GetArrayLength();
            var paths = new List<string>();
            foreach (var file in files.EnumerateArray().Take(3))
            {
                var path = file.ValueKind == JsonValueKind.String ? file.GetString() : null;
                if (string.IsNullOrWhiteSpace(path))
                {
                    return null;
                }

                paths.Add(path);
            }

            var summary = count == 0 ? "no files edited"
                : count == 1 ? paths[0]
                : $"{count} files: {string.Join(", ", paths)}" + (count > paths.Count ? $" (+{count - paths.Count} more)" : string.Empty);
            return prefix + (completed.IsTruncated ? summary + ", truncated" : summary);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetBuiltInSearchResultDetail(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        ToolActivitySource? source)
    {
        if (!completed.Succeeded
            || string.IsNullOrWhiteSpace(completed.ResultJson)
            || !string.Equals(started.ToolName, "search", StringComparison.Ordinal)
            || source is { Kind: not ToolActivitySourceKind.BuiltIn })
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(completed.ResultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("Matches", out var matches)
                || matches.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var count = matches.GetArrayLength();
            var summary = count == 1 ? "1 match" : $"{count} matches";
            return completed.IsTruncated ? $"{summary}, truncated" : summary;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetSemanticOutcomeText(SemanticCheckOutcome outcome)
    {
        return outcome switch
        {
            SemanticCheckOutcome.Completed => "completed",
            SemanticCheckOutcome.Failed => "failed",
            SemanticCheckOutcome.Degraded => "degraded",
            SemanticCheckOutcome.Skipped => "skipped",
            SemanticCheckOutcome.Cancelled => "cancelled",
            _ => "unknown",
        };
    }

    private static List<TuiBlockLine>? GetBuildDiagnosticLines(
        ToolInvocationStarted started,
        ToolInvocationCompleted completed,
        ToolActivitySource? source,
        TuiResourceLimits limits)
    {
        if (started.ToolName != "dotnet_build" || source is { Kind: not ToolActivitySourceKind.BuiltIn }
            || string.IsNullOrWhiteSpace(completed.ResultJson))
        {
            return null;
        }

        ValidationToolResult? result;
        try
        {
            using var document = JsonDocument.Parse(completed.ResultJson);
            var root = document.RootElement;

            // Old, truncated or malformed receipts must never become an invented clean build.
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty(nameof(ValidationToolResult.Succeeded), out var succeeded)
                || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty(nameof(ValidationToolResult.Diagnostics), out var diagnostics)
                || diagnostics.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            result = root.Deserialize<ValidationToolResult>();
        }
        catch (JsonException)
        {
            return null;
        }

        if (result?.Kind != ValidationInvocationKind.Build || string.IsNullOrWhiteSpace(result.EffectiveScope)
            || result.Diagnostics?.Any(item => item is null || !Enum.IsDefined(item.Severity)) != false)
        {
            return null;
        }

        var status = result.TimedOut ? "timed out" : result.Succeeded ? "succeeded" : "failed";
        var lines = new List<TuiBlockLine>
        {
            new(TuiBlockLineKind.Item, TruncateForDisplay($"Build: {status}; exit code {result.ExitCode}; {result.EffectiveScope}"), PresentationTextRole.Muted),
            new(TuiBlockLineKind.Item, $"Captured diagnostics: {result.Diagnostics.Count(item => item.Severity == DiagnosticSeverity.Error)} errors; {result.Diagnostics.Count(item => item.Severity == DiagnosticSeverity.Warning)} warnings; {result.Diagnostics.Count(item => item.Severity == DiagnosticSeverity.Info)} informational", PresentationTextRole.Muted),
        };
        foreach (var diagnostic in result.Diagnostics.OrderByDescending(item => item.Severity).Take(limits.MaximumBuildDiagnostics))
        {
            lines.Add(CreateDiagnosticLine(diagnostic.Severity, diagnostic.Code, diagnostic.File, diagnostic.Range?.StartLine, diagnostic.Range?.StartColumn, diagnostic.Project, diagnostic.TargetFramework, null, diagnostic.Message));
        }

        if (result.Diagnostics.Count > limits.MaximumBuildDiagnostics)
        {
            lines.Add(new(TuiBlockLineKind.Item, $"Limit: {result.Diagnostics.Count - limits.MaximumBuildDiagnostics} additional diagnostics omitted from display", PresentationTextRole.Muted));
        }

        if (result.IsTruncated || completed.IsTruncated)
        {
            lines.Add(new(TuiBlockLineKind.Item, "Limit: captured build output is truncated; diagnostic counts may be incomplete", PresentationTextRole.Muted));
        }

        if (!result.Succeeded && result.Diagnostics.Count == 0)
        {
            lines.Add(new(TuiBlockLineKind.Item, "No structured compiler diagnostics were captured; build failure is not a clean diagnostic result", PresentationTextRole.Muted));
        }

        lines.Add(new(TuiBlockLineKind.Item, "Scope: explicit build target and dependencies; tests were not run by this tool", PresentationTextRole.Muted));
        return lines;
    }

    private static TuiBlockLine CreateDiagnosticLine(
        DiagnosticSeverity severity,
        string code,
        string? file,
        int? line,
        int? column,
        string project,
        string framework,
        string? origin,
        string message)
    {
        var location = file is null ? project : file + (line is { } number ? $":{number}" + (column is { } position ? $":{position}" : string.Empty) : string.Empty);
        var context = project + (string.IsNullOrWhiteSpace(framework) ? string.Empty : $"; {framework}")
            + (origin is null ? string.Empty : $"; {origin}");
        return new(TuiBlockLineKind.Item, TruncateForDisplay($"{severity} {code} {location} [{context}]: {message}"), PresentationTextRole.Muted);
    }

    private static (bool Compiler, bool Analyzers) GetProducerScope(string? checkName)
    {
        var analyzer = SemanticCheckNames.IsAnalyzer(checkName);
        return (!analyzer, analyzer || checkName is null);
    }

    private static IEnumerable<SourceEditDiagnostic> GetScopedDiagnostics(SourceEditAnalysis analysis, string? checkName)
    {
        var analyzer = SemanticCheckNames.IsAnalyzer(checkName);
        return checkName is null
            ? analysis.Diagnostics
            : analysis.Diagnostics.Where(item => (item.Producer == "analyzer") == analyzer);
    }

    private static bool AreScopedFindingsTruncated(SourceEditAnalysis analysis, string? checkName)
    {
        var compilerTruncated = analysis.FindingRetentionTruncated || analysis.FindingProjectionTruncated
            || analysis.CurrentErrors + (analysis.CurrentWarnings ?? 0) > analysis.Diagnostics.Count(item => item.Producer != "analyzer");
        var analyzerTruncated = analysis.Analyzers.Truncated
            || analysis.Analyzers.ReportableFindings > analysis.Diagnostics.Count(item => item.Producer == "analyzer");
        var (includeCompiler, includeAnalyzers) = GetProducerScope(checkName);
        return (includeCompiler && compilerTruncated) || (includeAnalyzers && analyzerTruncated);
    }

    private static string FormatSemanticCheckBlock(string name, SemanticCheckPhase phase, string outcome, string? elapsed, PresentationTextRole role, IReadOnlyList<TuiBlockLine> lines)
    {
        var header = new TuiBlockHeader(GetSemanticCheckCaption(name), GetSemanticCheckTitle(phase, name), outcome, elapsed, role, role);
        return FormatBlock(new TuiBlockPresentation(header, lines, ChildIndent: "  "));
    }

    private static IReadOnlyList<TuiBlockLine> GetSemanticCheckLines(SemanticCheckCompleted completed, TuiResourceLimits limits)
    {
        if (completed.Analysis is not { } analysis)
        {
            return [new(TuiBlockLineKind.Item, GetSemanticCheckDetail(completed), PresentationTextRole.Muted)];
        }

        var lines = GetEditAnalysisLines(analysis, completed.Phase, completed.Outcome == SemanticCheckOutcome.Completed, limits, completed.CheckName);
        return completed.Outcome == SemanticCheckOutcome.Cancelled && analysis.Obsolete
            ? [new(TuiBlockLineKind.Item, "analysis cancelled; results unavailable", PresentationTextRole.Warning), .. lines]
            : lines;
    }

    private static void AppendCompilerAnalysisLines(List<TuiBlockLine> lines, SourceEditAnalysis analysis, SemanticCheckPhase phase, bool compilerCountsAvailable)
    {
        var syntax = analysis.Obsolete ? "Syntax: results obsolete"
            : analysis.SyntaxDocumentsAnalyzed is > 0 && analysis.SyntaxErrors is { } syntaxErrors
                ? $"Syntax: {analysis.SyntaxDocumentsAnalyzed} C# document instances checked; {syntaxErrors} reportable errors"
            : analysis.SyntaxDocumentsAnalyzed == 0 ? "Syntax: no candidate documents to check"
            : phase == SemanticCheckPhase.PostMutation && analysis.ProjectsAnalyzed > 0 ? "Syntax: included in project compiler diagnostics; no separate document pass"
            : "Syntax: results unavailable";
        lines.Add(new(TuiBlockLineKind.Item, syntax, PresentationTextRole.Muted));

        var coverage = analysis.Obsolete ? "Compiler: results obsolete; current coverage unknown"
            : analysis.Pending ? $"Compiler: pending; {analysis.ProjectsAnalyzed}/{analysis.ProjectsInScope} affected project instances analyzed"
            : analysis.ProjectsAnalyzed == 0 ? "Compiler: unavailable; no project instances analyzed"
            : $"Compiler: {analysis.ProjectsAnalyzed}/{analysis.ProjectsInScope} affected project instances analyzed"
                + (analysis.ProjectsAnalyzed < analysis.ProjectsInScope ? "; coverage incomplete" : string.Empty);
        lines.Add(new(TuiBlockLineKind.Item, coverage, PresentationTextRole.Muted));
        if (!analysis.Obsolete && !analysis.Pending && analysis.ProjectsAnalyzed > 0 && compilerCountsAvailable)
        {
            var errors = $"Reportable errors in analyzed coverage: {analysis.CurrentErrors} current";
            errors += analysis.ErrorComparisonAvailable
                ? $"; {analysis.NewErrors} new; {analysis.ResolvedErrors} resolved"
                : "; before/after comparison unavailable";
            lines.Add(new(TuiBlockLineKind.Item, errors, PresentationTextRole.Muted));
        }
        else
        {
            lines.Add(new(TuiBlockLineKind.Item, "Errors: totals unknown for current coverage", PresentationTextRole.Muted));
        }

        if (!analysis.Obsolete && !analysis.Pending && analysis.CurrentWarnings is { } warnings)
        {
            lines.Add(new(TuiBlockLineKind.Item, $"Selected reportable warnings: {warnings}", PresentationTextRole.Muted));
        }
        else if (!analysis.Obsolete && !analysis.Pending)
        {
            lines.Add(new(TuiBlockLineKind.Item, "Selected reportable warnings: unknown", PresentationTextRole.Muted));
        }

        if (analysis.OutputFiltered)
        {
            lines.Add(new(TuiBlockLineKind.Item, "Diagnostic exclusions filtered compiler output", PresentationTextRole.Muted));
        }
    }

    private static bool HasMissingAnalyzerCoverage(SourceEditAnalyzerAnalysis analyzers) =>
        analyzers.DocumentsAnalyzed + analyzers.DocumentsWithoutApplicableAnalyzers < analyzers.DocumentsInScope;

    private static string FormatNotApplicableCoverage(SourceEditAnalyzerAnalysis analyzers) =>
        analyzers.DocumentsWithoutApplicableAnalyzers > 0 ? $"; {analyzers.DocumentsWithoutApplicableAnalyzers} with no applicable analyzers" : string.Empty;

    private static string FormatAnalyzerSeverityCounts(SourceEditAnalyzerAnalysis analyzers) =>
        analyzers is { Errors: { } errors, Warnings: { } warnings, Suggestions: { } suggestions }
            ? $" ({errors} errors, {warnings} warnings, {suggestions} suggestions)" : string.Empty;

    private static void AppendAnalyzerAnalysisLines(List<TuiBlockLine> lines, SourceEditAnalysis analysis)
    {
        var analyzers = analysis.Analyzers;
        var status = analysis.Obsolete && analyzers.Status != "cancelled" ? "obsolete" : analyzers.Status;
        var coverage = $"Analyzers: {status}; {analyzers.DocumentsAnalyzed}/{analyzers.DocumentsInScope} owned document instances checked"
            + FormatNotApplicableCoverage(analyzers);
        if (!analysis.Obsolete && analyzers.Status is "completed" or "partial" && HasMissingAnalyzerCoverage(analyzers))
        {
            coverage += "; coverage incomplete";
        }

        lines.Add(new(TuiBlockLineKind.Item, coverage, PresentationTextRole.Muted));
        if (!analysis.Obsolete && analyzers.FailureReason is { } reason)
        {
            lines.Add(new(TuiBlockLineKind.Item, "Cause: " + reason, PresentationTextRole.Warning));
        }

        if (!analysis.Obsolete && analyzers.Status is "completed" or "partial")
        {
            var counts = $"Reportable analyzer findings: {analyzers.ReportableFindings}" + FormatAnalyzerSeverityCounts(analyzers);
            counts += analyzers.NewFindings is { } introduced && analyzers.ResolvedFindings is { } resolved
                ? $"; {introduced} new; {resolved} resolved" : "; before/after comparison unavailable";
            lines.Add(new(TuiBlockLineKind.Item, counts, PresentationTextRole.Muted));
        }

        if (analyzers.OutputFiltered)
        {
            lines.Add(new(TuiBlockLineKind.Item, "Diagnostic exclusions filtered analyzer output", PresentationTextRole.Muted));
        }
    }

    private static IReadOnlyList<TuiBlockLine> GetEditAnalysisLines(SourceEditAnalysis analysis, SemanticCheckPhase phase, bool compilerCountsAvailable, TuiResourceLimits limits, string? checkName = null)
    {
        var lines = new List<TuiBlockLine>();
        var (includeCompiler, includeAnalyzers) = GetProducerScope(checkName);
        if (includeCompiler)
        {
            AppendCompilerAnalysisLines(lines, analysis, phase, compilerCountsAvailable);
        }

        if (includeAnalyzers && (analysis.Analyzers.Status != "disabled" || !includeCompiler))
        {
            AppendAnalyzerAnalysisLines(lines, analysis);
        }

        // Deliver bounded findings only while the evidence remains current.
        if (!analysis.Obsolete)
        {
            var findingsShown = 0;
            var additionalFindings = false;
            foreach (var diagnostic in GetScopedDiagnostics(analysis, checkName))
            {
                if (findingsShown >= limits.MaximumEditAnalysisFindings)
                {
                    additionalFindings = true;
                    break;
                }

                var message = diagnostic.Producer == "analyzer" ? "[analyzer: " + diagnostic.AnalyzerIdentity + "] " + diagnostic.Message : diagnostic.Message;
                lines.Add(CreateDiagnosticLine(diagnostic.Severity, diagnostic.Code, diagnostic.File, diagnostic.Line, diagnostic.Column, diagnostic.Project, diagnostic.TargetFramework, diagnostic.Origin, message));
                findingsShown++;
            }

            if (additionalFindings || AreScopedFindingsTruncated(analysis, checkName))
            {
                lines.Add(new(TuiBlockLineKind.Item, "Findings shown are bounded; additional findings may be omitted", PresentationTextRole.Muted));
            }
        }

        // Disclose producer scope and bounded omissions independently of the findings shown.
        var scope = !includeCompiler
            ? "Scope: optional analyzer findings in owned documents; compiler analysis, build and tests are separate"
            : !includeAnalyzers || analysis.Analyzers.Status == "disabled"
                ? "Scope: reportable compiler errors and selected warnings; analyzer execution, build and tests are separate"
                : "Scope: compiler errors, selected warnings and separately scoped optional analyzers; build and tests remain separate";
        lines.Add(new(TuiBlockLineKind.Item, scope, PresentationTextRole.Muted));
        var omissions = (includeCompiler ? analysis.Omissions : [])
            .Concat(includeAnalyzers ? analysis.Analyzers.Omissions : []).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var omission in omissions.Take(limits.MaximumEditAnalysisOmissions))
        {
            lines.Add(new(TuiBlockLineKind.Item, "Limit: " + TruncateForDisplay(omission), PresentationTextRole.Muted));
        }

        if (omissions.Length > limits.MaximumEditAnalysisOmissions)
        {
            lines.Add(new(TuiBlockLineKind.Item, $"Limits: {omissions.Length - limits.MaximumEditAnalysisOmissions} additional omissions", PresentationTextRole.Muted));
        }

        return lines;
    }

    private static string GetSemanticCheckDetail(SemanticCheckCompleted completed)
    {
        return string.IsNullOrWhiteSpace(completed.Detail)
            ? "no additional detail"
            : TruncateForDisplay(completed.Detail);
    }

    private static void AppendDetailPart(StringBuilder builder, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.Append("; ");
        }

        builder.Append(value);
    }

    private static string TruncateForDisplay(string value)
    {
        var sanitized = CollapseControls(value);
        return sanitized.Length <= MaximumToolDetailLength
            ? sanitized
            : sanitized[..MaximumToolDetailLength] + "...";
    }

    private static string CollapseControls(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsControl(character) ? ' ' : character);
        }

        return builder.ToString().Trim();
    }
}
