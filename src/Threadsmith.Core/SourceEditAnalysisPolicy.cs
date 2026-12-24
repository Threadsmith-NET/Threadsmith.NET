namespace Threadsmith.Core;

/// <summary>Governs edit admission and shares compiler finding severity with semantic feedback presentation.</summary>
public static class SourceEditAnalysisPolicy
{
    /// <summary>Returns the reason a candidate must remain unapplied, or null when admission may proceed.</summary>
    public static string? GetAdmissionIssue(SourceEditAnalysis analysis)
    {
        // Unfinished or superseded pre-checks cannot release the writer.
        ArgumentNullException.ThrowIfNull(analysis);
        if (analysis.Pending || analysis.Obsolete || analysis.CompilerCancelled || analysis.Analyzers.Status is "pending" or "cancelled" or "timed-out")
        {
            return "The edit was not applied because pre-edit checks are incomplete, cancelled or obsolete.";
        }

        // Only evaluated parse options establish blocking syntax evidence.
        if ((analysis.VerifiedSyntaxErrors ?? (analysis.CandidateInputsComplete ? analysis.SyntaxErrors : null)) > 0)
        {
            return "The edit was not applied because pre-edit syntax checks found errors.";
        }

        // Analyzer errors block independently of compiler coverage and baseline comparison.
        if (analysis.Analyzers.Errors > 0)
        {
            return "The edit was not applied because pre-edit analyzer checks found errors. Review the attached diagnostics.";
        }

        // Completed advisory coverage can be unavailable for graph-changing edits.
        if (analysis.ReferenceClosureHealthy == false || !analysis.CompilerCompletedSuccessfully || !analysis.CandidateInputsComplete)
        {
            return null;
        }

        // Compare complete occurrence counts before report projection. Unknown origins stay conservative.
        var comparable = analysis.ReferenceClosureHealthy == true && analysis.ErrorComparisonAvailable
            && analysis.ProjectsAnalyzed == analysis.ProjectsInScope && analysis.ProjectsOmitted == 0;
        var blocking = comparable
            ? analysis.NewErrors > 0 || (analysis.NewWarnings ?? analysis.CurrentWarnings) > 0
            : GetCompilerFindingSeverity(analysis) is DiagnosticSeverity.Error or DiagnosticSeverity.Warning;
        return blocking
            ? "The edit was not applied because pre-edit compiler checks found blocking errors or selected warnings. Review the attached diagnostics."
            : null;
    }

    /// <summary>Gets the highest reported compiler error or warning severity, excluding obsolete evidence and separate analyzer findings.</summary>
    public static DiagnosticSeverity? GetCompilerFindingSeverity(SourceEditAnalysis analysis)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        if (analysis.Obsolete)
        {
            return null;
        }

        if (analysis.CurrentErrors > 0 || analysis.SyntaxErrors > 0)
        {
            return DiagnosticSeverity.Error;
        }

        var warnings = analysis.CurrentWarnings > 0;
        foreach (var diagnostic in analysis.Diagnostics)
        {
            if (diagnostic.Producer == "analyzer")
            {
                continue;
            }

            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                return DiagnosticSeverity.Error;
            }

            warnings |= diagnostic.Severity == DiagnosticSeverity.Warning;
        }

        return warnings ? DiagnosticSeverity.Warning : null;
    }
}
