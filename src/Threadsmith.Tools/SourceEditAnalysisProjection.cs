namespace Threadsmith.Tools;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Threadsmith.Core;

/// <summary>Projects advisory evidence without presenting unmeasured error counts as validation.</summary>
internal static class SourceEditAnalysisProjection
{
    /// <summary>UTF-8 ceiling for one automatic feedback payload, excluding its fixed prompt envelope.</summary>
    internal const int MaximumFeedbackBytes = 16 * 1024;

    /// <summary>Bounds model delivery without changing the semantic owner's retained evidence.</summary>
    public static SourceEditFeedbackPage Bound(SourceEditAnalysis analysis, bool prioritize = true)
    {
        // Bound individual text fields before measuring the full projection.
        var textTruncated = false;
        string BoundText(string value, int maximum)
        {
            if (value.Length <= maximum)
            {
                return value;
            }

            textTruncated = true;
            return value[..maximum] + "…";
        }

        SourceEditDiagnostic BoundFinding(SourceEditDiagnostic item, int maximumMessage, int maximumIdentity, int maximumPath) => item with
        {
            Code = BoundText(item.Code, maximumIdentity),
            Message = BoundText(item.Message, maximumMessage),
            File = item.File is null ? null : BoundText(item.File, maximumPath),
            Project = BoundText(item.Project, maximumIdentity),
            TargetFramework = BoundText(item.TargetFramework, maximumIdentity),
            Origin = BoundText(item.Origin, maximumIdentity),
            Producer = BoundText(item.Producer, maximumIdentity),
            AnalyzerIdentity = item.AnalyzerIdentity is null ? null : BoundText(item.AnalyzerIdentity, maximumIdentity),
        };

        // Bound before serialization: neither a diagnostic flood nor a single huge string
        // may allocate the full model-facing JSON tree. The original snapshot stays intact.
        var findings = prioritize
            ? analysis.Diagnostics.OrderBy(item => item.Severity == DiagnosticSeverity.Error ? 0 : item.Severity == DiagnosticSeverity.Warning ? 1 : 2)
                .ThenBy(item => item.Origin == "introduced" ? 0 : item.Origin == "unknown" ? 1 : 2)
                .DistinctBy(item => item with { Line = null, Column = null })
            : analysis.Diagnostics.AsEnumerable();
        var selected = findings.Take(64).Select(item => BoundFinding(item, 2048, 256, 1024)).ToArray();
        var omittedScopeDetails = Math.Max(0, analysis.Omissions.Count - 8) + Math.Max(0, analysis.Analyzers.Omissions.Count - 8);
        var bounded = analysis with
        {
            Diagnostics = selected,
            ReferenceFailure = analysis.ReferenceFailure is { } failure ? failure with
            {
                Code = BoundText(failure.Code, 64),
                Phase = BoundText(failure.Phase, 64),
                Project = failure.Project is null ? null : BoundText(failure.Project, 64),
                TargetFramework = failure.TargetFramework is null ? null : BoundText(failure.TargetFramework, 64),
                Detail = BoundText(failure.Detail, 128),
            } : null,
            Omissions = analysis.Omissions.Take(8).Select(item => BoundText(item, 512)).ToArray(),
            Analyzers = analysis.Analyzers with
            {
                Status = BoundText(analysis.Analyzers.Status, 128),
                FailureReason = analysis.Analyzers.FailureReason is null ? null : BoundText(analysis.Analyzers.FailureReason, 512),
                Omissions = analysis.Analyzers.Omissions.Take(8).Select(item => BoundText(item, 512)).ToArray(),
            },
        };
        while (true)
        {
            bounded = bounded with { FindingProjectionTruncated = analysis.FindingProjectionTruncated || selected.Length < analysis.Diagnostics.Count || textTruncated };
            var page = new SourceEditFeedbackPage(bounded, analysis.Diagnostics.Count - selected.Length, omittedScopeDetails, textTruncated);

            // Reserve room for the fixed recovery selector and transport framing added by callers.
            if (Encoding.UTF8.GetByteCount(Create(page).ToJsonString()) <= MaximumFeedbackBytes - 1024)
            {
                return page;
            }

            selected = [.. selected.Take(selected.Length / 2)];
            bounded = bounded with { Diagnostics = selected };
            if (selected.Length == 0)
            {
                omittedScopeDetails += bounded.Omissions.Count + bounded.Analyzers.Omissions.Count;

                // A nonempty page must advance even when escaped strings or scope notes
                // consume the normal allowance. Keep one smaller finding before dropping it.
                selected = analysis.Diagnostics.Count == 0 ? [] : [BoundFinding(findings.First(), 512, 128, 256)];
                bounded = bounded with
                {
                    Diagnostics = selected,
                    Omissions = [],
                    Analyzers = bounded.Analyzers with
                    {
                        Omissions = [],
                        FailureReason = bounded.Analyzers.FailureReason is null ? null : BoundText(bounded.Analyzers.FailureReason, 128),
                    },
                };
            }
        }
    }

    /// <summary>Marks delivery omissions independently of retained evidence and measured coverage.</summary>
    public static JsonObject Create(SourceEditFeedbackPage page)
    {
        var result = Create(page.Analysis);
        result["IncludedDiagnosticCount"] = page.Analysis.Diagnostics.Count;
        result["OmittedDiagnosticCount"] = page.OmittedDiagnosticCount;
        result["OmittedScopeDetailCount"] = page.OmittedScopeDetailCount;
        result["DiagnosticTextTruncated"] = page.TextTruncated;
        return result;
    }

    /// <summary>Finds new errors or warnings relative to the bounded diagnostics already supplied for the same edit.</summary>
    public static bool HasNewActionableFindings(SourceEditAnalysis analysis, SourceEditAnalysis reviewed)
    {
        if (analysis.Obsolete)
        {
            return false;
        }

        if (analysis.Diagnostics.Except(reviewed.Diagnostics).Any(item => item.Origin != "initial" && item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
        {
            return true;
        }

        // Counts can exceed the retained detail limit. An unchanged total accompanying only
        // a revision or coverage change provides no additional finding to send back to the model.
        return (analysis.NewErrors > reviewed.NewErrors && analysis.NewErrors > analysis.Diagnostics.Count(item => item.Producer == "compiler"
                && item.Origin != "initial" && item.Severity == DiagnosticSeverity.Error))
            || HasUnseenCount("compiler", DiagnosticSeverity.Error, Math.Max(analysis.CurrentErrors, analysis.SyntaxErrors.GetValueOrDefault()), Math.Max(reviewed.CurrentErrors, reviewed.SyntaxErrors.GetValueOrDefault()))
            || HasUnseenCount("compiler", DiagnosticSeverity.Warning, analysis.CurrentWarnings, reviewed.CurrentWarnings)
            || HasUnseenCount("analyzer", DiagnosticSeverity.Error, analysis.Analyzers.Errors, reviewed.Analyzers.Errors)
            || HasUnseenCount("analyzer", DiagnosticSeverity.Warning, analysis.Analyzers.Warnings, reviewed.Analyzers.Warnings);

        bool HasUnseenCount(string producer, DiagnosticSeverity severity, int? count, int? previous) =>
            count > previous.GetValueOrDefault() && count > analysis.Diagnostics.Count(item => item.Producer == producer && item.Severity == severity);
    }

    /// <summary>Formats user-visible advisory status without exposing the internal analysis payload.</summary>
    public static string CreateDisplaySummary(SourceEditAnalysis analysis)
    {
        // Describe compiler coverage and any load cause before reporting finding totals.
        var status = analysis.Obsolete ? "Earlier compiler analysis is obsolete; current validation is unknown."
            : analysis.Pending ? $"Compiler analysis is pending ({analysis.ProjectsAnalyzed} of {analysis.ProjectsInScope} projects analyzed); complete validation is not available."
            : analysis.ReferenceFailure is { } failure ? $"Compiler checks unavailable for part of the scope ({analysis.ProjectsAnalyzed}/{analysis.ProjectsInScope} checked). {failure.Code}: {failure.Detail}"
            : analysis.ProjectsAnalyzed == 0 ? "Compiler analysis is unavailable; validation is unknown."
            : $"Advisory compiler analysis: {analysis.ProjectsAnalyzed} of {analysis.ProjectsInScope} projects analyzed; reportable findings: {analysis.CurrentErrors} current errors"
                + (analysis.ErrorComparisonAvailable ? $", {analysis.NewErrors} new errors, {analysis.ResolvedErrors} resolved errors." : "; before/after comparison unavailable.")
                + (analysis.ProjectsAnalyzed < analysis.ProjectsInScope ? " Coverage is incomplete." : string.Empty);
        if (!analysis.Pending && !analysis.Obsolete && analysis.CurrentWarnings is { } warnings)
        {
            status += $" {warnings} selected reportable warnings.";
        }

        if (analysis.OutputFiltered || analysis.Analyzers.OutputFiltered)
        {
            status += " Diagnostic exclusions filtered advisory output.";
        }

        // Analyzer coverage has its own status and selected finding counts.
        if (analysis.Analyzers.Status != "disabled")
        {
            status += $" Analyzers: {(analysis.Obsolete ? "obsolete" : analysis.Analyzers.Status)}; {analysis.Analyzers.DocumentsAnalyzed}/{analysis.Analyzers.DocumentsInScope} owned document instances checked.";
            if (!analysis.Obsolete && analysis.Analyzers.Status is "completed" or "partial")
            {
                status += $" {analysis.Analyzers.ReportableFindings} reportable analyzer findings.";
                if (analysis.Analyzers is { Errors: { } errors, Warnings: { } analyzerWarnings, Suggestions: { } suggestions })
                {
                    status += $" {errors} errors, {analyzerWarnings} warnings, {suggestions} suggestions.";
                }
            }
        }

        return status + (analysis.Analyzers.Status == "disabled" ? " Compiler analysis does not establish build or test success." : " Advisory analysis does not establish build or test success.");
    }

    /// <summary>Separates finished checks from sufficient, actionable final-source evidence.</summary>
    public static string? GetCompletionIssue(SourceEditAnalysis? analysis, Guid effectId)
    {
        // Require feedback from the exact committed edit.
        if (analysis is null)
        {
            return "Validation incomplete: final source analysis is unavailable.";
        }

        if (analysis.EffectId != effectId || analysis.CommittedGeneration is null || analysis.Obsolete)
        {
            return "Validation incomplete: analysis does not match the final committed edit.";
        }

        if (analysis.Pending)
        {
            return "Validation incomplete: compiler analysis is still pending.";
        }

        // Verify project and reference coverage before interpreting diagnostic totals.
        if (analysis.ReferenceClosureHealthy != true || !analysis.CompilerCompletedSuccessfully)
        {
            return analysis.ReferenceFailure is { } failure
                ? $"Validation incomplete: {failure.Code} during {failure.Phase}. {failure.Detail}"
                : "Validation incomplete: successful compiler coverage and reference health could not be verified.";
        }

        if (analysis.ProjectsAnalyzed == 0 || analysis.ProjectsAnalyzed < analysis.ProjectsInScope || analysis.ProjectsOmitted > 0)
        {
            return $"Validation incomplete: {analysis.ProjectsAnalyzed}/{analysis.ProjectsInScope} project instances analyzed; {analysis.ProjectsOmitted} earlier project instances omitted.";
        }

        // Clean graph replacements need no historical origins when there are no findings to attribute.
        if (analysis.CurrentWarnings is null
            || (!analysis.ErrorComparisonAvailable && (analysis.CurrentErrors > 0 || analysis.CurrentWarnings > 0)))
        {
            return "Validation incomplete: compiler warning totals or diagnostic origin comparison are unavailable.";
        }

        if (analysis.DiagnosticsTruncated)
        {
            return $"Validation incomplete: diagnostic evidence is truncated ({analysis.Diagnostics.Count} details retained in feedback; {analysis.CurrentErrors} compiler errors, {analysis.CurrentWarnings} compiler warnings, {analysis.Analyzers.ReportableFindings} analyzer findings). Check explicit diagnostic retention/reporting limits.";
        }

        // Check optional analyzer coverage and finding origins.
        var analyzers = analysis.Analyzers;
        if (analyzers.Status != "disabled"
            && (analyzers.Status != "completed" || analyzers.DocumentsAnalyzed < analyzers.DocumentsInScope
                || analyzers.Truncated))
        {
            return analyzers.Status != "completed"
                ? $"Validation incomplete: analyzer checks {analyzers.Status} ({analyzers.DocumentsAnalyzed}/{analyzers.DocumentsInScope} document instances checked)."
                : analyzers.Truncated
                    ? "Validation incomplete: analyzer diagnostic evidence is truncated."
                    : $"Validation incomplete: analyzer coverage is incomplete ({analyzers.DocumentsAnalyzed}/{analyzers.DocumentsInScope} document instances checked).";
        }

        if (analysis.NewErrors > 0 || analysis.Diagnostics.Any(item => item.Origin == "introduced"
            && item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
        {
            return "Completion blocked: introduced compiler or analyzer errors or warnings remain unresolved in the final source state.";
        }

        if (analysis.Diagnostics.Any(item => item.Origin != "initial"
            && item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
        {
            return "Validation incomplete: compiler or analyzer errors or warnings have unknown origin and cannot be assumed pre-existing.";
        }

        return null;
    }

    /// <summary>Separates the completion blocker, captured cause, check coverage and applied disk effects.</summary>
    public static string CreateCompletionFailureDisplay(SourceEditAnalysis? analysis, IReadOnlyList<string> reasons, int changedFileCount)
    {
        var lines = new List<string> { "Source-edit validation incomplete" };
        var distinctReasons = reasons.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var reason in distinctReasons.Take(2))
        {
            const string prefix = "Validation incomplete: ";
            lines.Add("- Reason: " + FormatCompletionDetail(reason.StartsWith(prefix, StringComparison.Ordinal) ? reason[prefix.Length..] : reason));
        }

        if (distinctReasons.Length > 2)
        {
            lines.Add($"- Additional limitations: {distinctReasons.Length - 2}; see the recorded execution outcome.");
        }

        if (analysis is not null)
        {
            if (!analysis.Obsolete && analysis.Analyzers.Status is "failed" or "cancelled" or "timed-out" or "unavailable")
            {
                lines.Add("- Cause: " + FormatCompletionDetail(analysis.Analyzers.FailureReason
                    ?? "No specific failure reason was captured. Consult the host log for analyzer execution details."));
            }
            else if (!analysis.Obsolete && analysis.ProjectsAnalyzed == 0 && analysis.Omissions.Count > 0)
            {
                lines.Add("- Details: " + FormatCompletionDetail(analysis.Omissions[0]));
            }

            var compiler = analysis.Obsolete
                ? "obsolete; current results unknown"
                : analysis.Pending
                    ? "pending; final totals unknown"
                    : analysis.ProjectsAnalyzed == 0
                        ? "unavailable; final totals unknown"
                        : $"{analysis.ProjectsAnalyzed}/{analysis.ProjectsInScope} project instances analyzed; {analysis.CurrentErrors} reportable errors; "
                            + (analysis.CurrentWarnings is { } warnings ? $"{warnings} selected warnings" : "warning total unknown");
            lines.Add("- Compiler: " + compiler + ".");
            lines.Add($"- Analyzers: {(analysis.Obsolete ? "obsolete" : analysis.Analyzers.Status)}; {analysis.Analyzers.DocumentsAnalyzed}/{analysis.Analyzers.DocumentsInScope} document instances checked.");

            // Offer an explicit checkpoint only for unattributed findings, never as a fix for introduced ones.
            if (!analysis.Obsolete && !analysis.Pending && analysis.Diagnostics.Any(item => item.Origin == "unknown"
                && item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
            {
                lines.Add("- Warning: historical diagnostic attribution is unavailable; a workspace graph refresh or retention reset can discard that history. Repeating checks does not restore it.");
                lines.Add("- Recovery: after reviewing the current diagnostics, run /validation_recover to refresh, run fresh checks, and explicitly accept a new baseline for future edits. This does not validate earlier edits or fix diagnostics.");
            }
        }

        var fileLabel = changedFileCount == 1 ? "file" : "files";
        lines.Add(changedFileCount == 0
            ? "- Source changes: no applied file changes were recorded."
            : $"- Source changes: {changedFileCount} {fileLabel} recorded as applied. This notice does not undo those edits.");
        lines.Add("- Build and tests: separate checks; this notice does not establish their results.");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Keeps coverage and findings while omitting counts that cannot establish completed validation.</summary>
    public static JsonObject Create(SourceEditAnalysis analysis)
    {
        // Project only measurements that the observed generation established.
        var result = JsonSerializer.SerializeToNode(analysis)?.AsObject()
            ?? throw new InvalidOperationException("Source edit analysis could not be serialized.");
        result["CountScope"] = "reportable";
        result["Status"] = analysis.Obsolete ? "obsolete"
            : analysis.Pending ? "pending"
            : analysis.ProjectsAnalyzed == 0 ? "unavailable"
            : analysis.ProjectsAnalyzed < analysis.ProjectsInScope || analysis.ProjectsOmitted > 0 ? "partial"
            : analysis.ReferenceClosureHealthy == true && analysis.CompilerCompletedSuccessfully ? "complete" : "unverified";
        if (analysis.Pending || analysis.Obsolete || analysis.ProjectsAnalyzed == 0)
        {
            result.Remove(nameof(analysis.CurrentWarnings));
            result.Remove(nameof(analysis.CurrentErrors));
            result.Remove(nameof(analysis.NewErrors));
            result.Remove(nameof(analysis.ResolvedErrors));
        }

        if (analysis.Obsolete)
        {
            result.Remove(nameof(analysis.SyntaxErrors));
            result.Remove(nameof(analysis.VerifiedSyntaxErrors));
        }

        if (analysis.Obsolete || ((analysis.Pending || analysis.ProjectsAnalyzed == 0) && analysis.Analyzers.Status is not ("completed" or "partial")))
        {
            result.Remove(nameof(analysis.DiagnosticsTruncated));
        }

        if (analysis.CurrentWarnings is null)
        {
            result.Remove(nameof(analysis.CurrentWarnings));
        }

        // A projected zero cannot establish origin without a complete comparison.
        if (!analysis.ErrorComparisonAvailable || analysis.Pending || analysis.Obsolete)
        {
            result.Remove(nameof(analysis.NewWarnings));
            result.Remove(nameof(analysis.NewErrors));
            result.Remove(nameof(analysis.ResolvedErrors));
        }

        // Apply analyzer completion and comparison availability independently of compiler status.
        if (result[nameof(analysis.Analyzers)] is JsonObject analyzers)
        {
            if (analysis.Obsolete || analysis.Analyzers.Status is not ("completed" or "partial"))
            {
                analyzers.Remove(nameof(analysis.Analyzers.ReportableFindings));
                analyzers.Remove(nameof(analysis.Analyzers.Errors));
                analyzers.Remove(nameof(analysis.Analyzers.Warnings));
                analyzers.Remove(nameof(analysis.Analyzers.Suggestions));
                analyzers.Remove(nameof(analysis.Analyzers.NewFindings));
                analyzers.Remove(nameof(analysis.Analyzers.ResolvedFindings));
            }
            else if (analysis.Analyzers.NewFindings is null)
            {
                analyzers.Remove(nameof(analysis.Analyzers.NewFindings));
                analyzers.Remove(nameof(analysis.Analyzers.ResolvedFindings));
            }

            if (analysis.Obsolete)
            {
                analyzers[nameof(analysis.Analyzers.Status)] = "obsolete";
            }
        }

        // Compact repeated locations only after retaining the applicable findings and coverage metadata.
        if (analysis.Diagnostics.Count > 1 && result[nameof(analysis.Diagnostics)] is JsonArray diagnostics)
        {
            GroupRepeatedLocations(analysis.Diagnostics, diagnostics);
        }

        return result;
    }

    private static void GroupRepeatedLocations(IReadOnlyList<SourceEditDiagnostic> findings, JsonArray diagnostics)
    {
        var entries = diagnostics.ToArray();
        diagnostics.Clear();
        var firstByKey = new Dictionary<SourceEditDiagnostic, JsonObject>();
        for (var index = 0; index < findings.Count; index++)
        {
            var finding = findings[index];
            var key = finding with { Line = null, Column = null };
            var entry = entries[index] as JsonObject ?? throw new InvalidOperationException("Expected a serialized edit diagnostic.");
            if (firstByKey.TryAdd(key, entry))
            {
                diagnostics.Add(entry);
                continue;
            }

            var first = firstByKey[key];
            var locations = (first["AdditionalLocations"] ??= new JsonArray()).AsArray();
            locations.Add(new JsonObject { ["Line"] = finding.Line, ["Column"] = finding.Column });
        }
    }

    private static string FormatCompletionDetail(string text)
    {
        var detail = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return detail.Length > 360 ? detail[..360] + "…" : detail;
    }
}

/// <summary>Bounded delivery only; the original analysis remains owned by the semantic engine.</summary>
internal sealed record SourceEditFeedbackPage(SourceEditAnalysis Analysis, int? OmittedDiagnosticCount, int OmittedScopeDetailCount, bool TextTruncated);
