namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Text;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

/// <summary>Checks bounded delivery using immutable in-memory analysis snapshots.</summary>
public static class SourceEditFeedbackProjectionTests
{
    /// <summary>Checks the admission decision independently from feedback projection.</summary>
    [Fact]
    public static void Admission_requires_current_evidence_and_compares_selected_findings_before_projection()
    {
        // The candidate contains only baseline findings with a complete comparison.
        var candidate = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            CandidateInputsComplete = true,
            CompilerCompletedSuccessfully = true,
            ReferenceClosureHealthy = true,
            ErrorComparisonAvailable = true,
            NewWarnings = 0,
            CurrentErrors = 3,
            CurrentWarnings = 2,
            ProjectsAnalyzed = 1,
            ProjectsInScope = 1,
        };
        Assert.Null(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate));

        // Even omitted details cannot hide newly introduced errors, warnings, or exact syntax failures.
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { NewErrors = 1 }));
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { NewWarnings = 1 }));
        Assert.Null(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { SyntaxErrors = 1, VerifiedSyntaxErrors = 0, CandidateInputsComplete = false }));
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { SyntaxErrors = 2, VerifiedSyntaxErrors = 1, CandidateInputsComplete = false }));

        // An unknown origin or outstanding phase can never use the baseline-only exemption.
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { ErrorComparisonAvailable = false }));
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { Pending = true }));
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { Analyzers = new() { Status = "pending" } }));
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { Obsolete = true }));
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { CompilerCancelled = true }));
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with { Analyzers = new() { Status = "cancelled" } }));
    }

    /// <summary>Analyzer error counts block even when details are omitted or compiler coverage is unavailable.</summary>
    [Fact]
    public static void Admission_blocks_analyzer_errors_independently_of_compiler_coverage()
    {
        // A clean, comparable compiler result does not exempt analyzer errors with unknown origins.
        var candidate = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            CandidateInputsComplete = true,
            CompilerCompletedSuccessfully = true,
            ReferenceClosureHealthy = true,
            ErrorComparisonAvailable = true,
            CurrentErrors = 0,
            CurrentWarnings = 0,
            ProjectsAnalyzed = 1,
            ProjectsInScope = 1,
            Analyzers = new() { Status = "completed", Errors = 1 },
        };

        Assert.Contains("analyzer checks found errors", SourceEditAnalysisPolicy.GetAdmissionIssue(candidate), StringComparison.Ordinal);
        Assert.NotNull(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with
        {
            CandidateInputsComplete = false,
            CompilerCompletedSuccessfully = false,
            ReferenceClosureHealthy = false,
        }));

        // Warnings and suggestions remain nonblocking after analyzer completion.
        Assert.Null(SourceEditAnalysisPolicy.GetAdmissionIssue(candidate with
        {
            Analyzers = new() { Status = "completed", Errors = 0, Warnings = 1, Suggestions = 1 },
        }));
    }

    /// <summary>Requires current reference evidence for both live and replayed completion feedback.</summary>
    [Fact]
    public static void Final_feedback_requires_current_reference_health_including_after_replay()
    {
        // Restore historical analysis without a persisted reference-health field.
        var legacy = System.Text.Json.JsonSerializer.Deserialize<SourceEditAnalysis>(
            """{"EffectId":"c745caca-1968-4458-a404-d4a784367a40","CommittedGeneration":1,"ProjectsAnalyzed":1,"ProjectsInScope":1,"CompilerCompletedSuccessfully":true,"ErrorComparisonAvailable":true,"CurrentWarnings":0}""")!;
        Assert.NotNull(SourceEditAnalysisProjection.GetCompletionIssue(legacy, legacy.EffectId));
        Assert.Equal("unverified", SourceEditAnalysisProjection.Create(legacy)["Status"]!.GetValue<string>());

        // The same complete evidence is sufficient only once current health is established.
        var healthy = legacy with { ReferenceClosureHealthy = true };
        Assert.Null(SourceEditAnalysisProjection.GetCompletionIssue(healthy, healthy.EffectId));
        var failed = healthy with { ReferenceClosureHealthy = false, ReferenceFailure = new("ProjectLoadFailed", "load", "Example", "net11.0", "MSBL001") };
        Assert.Contains("MSBL001", SourceEditAnalysisProjection.GetCompletionIssue(failed, failed.EffectId), StringComparison.Ordinal);
    }

    /// <summary>A diagnostic flood cannot change totals, validation or the semantic owner's evidence.</summary>
    [Fact]
    public static void DiagnosticFloodKeepsCountsAndPrioritizesRepresentativeErrorsWithoutChangingEvidence()
    {
        var repeated = new SourceEditDiagnostic("CS0246", "Missing reference", "Example.cs", 1, "Example", "net10.0", "initial");
        var actionable = repeated with { Code = "CS0103", Message = "Introduced error", Origin = "introduced" };
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            Revision = 81,
            CommittedGeneration = 144,
            ProjectsAnalyzed = 70,
            ProjectsInScope = 70,
            CurrentErrors = 19686,
            CurrentWarnings = 0,
            Diagnostics = [.. Enumerable.Repeat(repeated, 19685), actionable],
        };

        var page = SourceEditAnalysisProjection.Bound(analysis);
        var projected = SourceEditAnalysisProjection.Create(page);

        Assert.True(Encoding.UTF8.GetByteCount(projected.ToJsonString()) <= SourceEditAnalysisProjection.MaximumFeedbackBytes);
        Assert.Equal(19686, projected["CurrentErrors"]!.GetValue<int>());
        Assert.Equal(70, projected["ProjectsAnalyzed"]!.GetValue<int>());
        Assert.Equal(analysis.EffectId, page.Analysis.EffectId);
        Assert.Equal(81, page.Analysis.Revision);
        Assert.Equal(144, page.Analysis.CommittedGeneration);
        Assert.Equal(actionable, page.Analysis.Diagnostics[0]);
        Assert.Equal(2, page.Analysis.Diagnostics.Count);
        Assert.Equal(19684, projected["OmittedDiagnosticCount"]!.GetValue<int>());
        Assert.True(projected["FindingProjectionTruncated"]!.GetValue<bool>());
        Assert.Equal(19686, analysis.Diagnostics.Count);
        Assert.False(analysis.FindingProjectionTruncated);
        Assert.NotNull(SourceEditAnalysisProjection.GetCompletionIssue(analysis, analysis.EffectId));
    }

    /// <summary>Escaped strings and scope metadata are bounded before allocating model JSON.</summary>
    [Fact]
    public static void EscapedOversizedTextAndScopeNotesCannotExceedFeedbackCeiling()
    {
        var largeText = new string('\0', 20000);
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            Pending = true,
            CurrentErrors = 1,
            Diagnostics = [new("CS0246", largeText, "Example.cs", 1, "Example", "net10.0", "unknown")],
            Omissions = Enumerable.Repeat(largeText, 20).ToArray(),
            Analyzers = new() { Status = "failed", FailureReason = largeText, Omissions = Enumerable.Repeat(largeText, 20).ToArray() },
        };

        var page = SourceEditAnalysisProjection.Bound(analysis, prioritize: false);
        var projected = SourceEditAnalysisProjection.Create(page);

        Assert.True(Encoding.UTF8.GetByteCount(projected.ToJsonString()) <= SourceEditAnalysisProjection.MaximumFeedbackBytes);
        Assert.Single(page.Analysis.Diagnostics);
        Assert.True(page.TextTruncated);
        Assert.True(page.OmittedScopeDetailCount > 0);
        Assert.Equal("pending", projected["Status"]!.GetValue<string>());
        Assert.False(projected.ContainsKey("CurrentErrors"));
        Assert.Equal(largeText, analysis.Diagnostics[0].Message);
        Assert.Equal(20, analysis.Omissions.Count);
    }
}
