namespace Threadsmith.NativeTools.Tests.Mutations;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Tools;
using Xunit;

/// <summary>Verifies concise completion notices independently of disk effects and execution timing.</summary>
public static class SourceEditCompletionReportingTests
{
    /// <summary>Clean graph replacement needs current coverage, not historical diagnostic origins.</summary>
    [Fact]
    public static void CleanGraphReplacementCompletesWithoutOriginComparison()
    {
        // Committed-only graph analysis cannot compare against the previous graph.
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            CommittedGeneration = 2,
            ProjectsAnalyzed = 1,
            ProjectsInScope = 1,
            CurrentWarnings = 0,
            CompilerCompletedSuccessfully = true,
            ReferenceClosureHealthy = true,
            ErrorComparisonAvailable = false,
        };

        Assert.Null(SourceEditAnalysisProjection.GetCompletionIssue(analysis, analysis.EffectId));

        // Missing coverage and unclassified findings must still block completion.
        Assert.NotNull(SourceEditAnalysisProjection.GetCompletionIssue(analysis with { CurrentWarnings = null }, analysis.EffectId));
        Assert.NotNull(SourceEditAnalysisProjection.GetCompletionIssue(analysis with { ReferenceClosureHealthy = false }, analysis.EffectId));
        Assert.NotNull(SourceEditAnalysisProjection.GetCompletionIssue(analysis with { ProjectsInScope = 2 }, analysis.EffectId));
        var finding = new SourceEditDiagnostic("CS0001", "Unclassified finding", "Example.cs", 1, "Example", "net11.0", "unknown");
        var errorIssue = SourceEditAnalysisProjection.GetCompletionIssue(
            analysis with { CurrentErrors = 1, Diagnostics = [finding] }, analysis.EffectId);
        var warningIssue = SourceEditAnalysisProjection.GetCompletionIssue(
            analysis with { CurrentWarnings = 1, Diagnostics = [finding with { Severity = DiagnosticSeverity.Warning }] }, analysis.EffectId);
        Assert.Contains("origin comparison", errorIssue, StringComparison.Ordinal);
        Assert.Contains("origin comparison", warningIssue, StringComparison.Ordinal);
    }

    /// <summary>Unknown origins offer explicit recovery without suggesting checks are still running.</summary>
    [Theory]
    [InlineData("compiler")]
    [InlineData("analyzer")]
    public static void UnknownOriginsOfferRecoveryWithoutChangingCompletion(string producer)
    {
        // Arrange completed checks with one warning whose historical origin is unavailable.
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            CommittedGeneration = 1,
            ProjectsAnalyzed = 1,
            ProjectsInScope = 1,
            CurrentWarnings = producer == "compiler" ? 1 : 0,
            ErrorComparisonAvailable = true,
            CompilerCompletedSuccessfully = true,
            ReferenceClosureHealthy = true,
            Diagnostics =
            [
                new("TEST001", "Review this warning", "Example.cs", 1, "Example", "net11.0", "unknown")
                {
                    Severity = DiagnosticSeverity.Warning,
                    Producer = producer,
                },
            ],
        };

        // Act through the existing completion gate and warning projection.
        var issue = Assert.IsType<string>(SourceEditAnalysisProjection.GetCompletionIssue(analysis, analysis.EffectId));
        var text = SourceEditAnalysisProjection.CreateCompletionFailureDisplay(analysis, [issue], 4);

        // Assert that acceptance remains explicit and cannot certify earlier edits.
        Assert.Contains("unknown origin", issue, StringComparison.Ordinal);
        Assert.Contains("historical diagnostic attribution is unavailable", text, StringComparison.Ordinal);
        Assert.Contains("/validation_recover", text, StringComparison.Ordinal);
        Assert.Contains("does not validate earlier edits or fix diagnostics", text, StringComparison.Ordinal);
        Assert.Contains("4 files recorded as applied", text, StringComparison.Ordinal);
        var introduced = analysis with { Diagnostics = [analysis.Diagnostics[0] with { Origin = "introduced" }] };
        var introducedIssue = Assert.IsType<string>(SourceEditAnalysisProjection.GetCompletionIssue(introduced, introduced.EffectId));
        Assert.Contains("Completion blocked", introducedIssue, StringComparison.Ordinal);
        Assert.DoesNotContain("/validation_recover", SourceEditAnalysisProjection.CreateCompletionFailureDisplay(introduced, [introducedIssue], 4), StringComparison.Ordinal);
        Assert.DoesNotContain("/validation_recover", SourceEditAnalysisProjection.CreateCompletionFailureDisplay(analysis with { Obsolete = true }, [issue], 4), StringComparison.Ordinal);
    }

    /// <summary>Known causes and honest fallbacks remain distinct from applied source and separate checks.</summary>
    [Theory]
    [InlineData("InvalidOperationException: Analyzer could not load its dependency.")]
    [InlineData(null)]
    public static void CompletionFailureReportsReasonAndAppliedState(string? failureReason)
    {
        // Isolate the analyzer failure from verified compiler coverage.
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            CommittedGeneration = 1,
            ProjectsAnalyzed = 70,
            ProjectsInScope = 70,
            CurrentWarnings = 0,
            ErrorComparisonAvailable = true,
            CompilerCompletedSuccessfully = true,
            ReferenceClosureHealthy = true,
            Analyzers = new() { Status = "failed", DocumentsInScope = 12, FailureReason = failureReason },
        };
        var issue = Assert.IsType<string>(SourceEditAnalysisProjection.GetCompletionIssue(analysis, analysis.EffectId));

        // Check the actionable cause and independently recorded disk outcome.
        var text = SourceEditAnalysisProjection.CreateCompletionFailureDisplay(analysis, [issue, issue], 3);

        Assert.StartsWith("Source-edit validation incomplete" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("- Cause: " + (failureReason ?? "No specific failure reason was captured."), text, StringComparison.Ordinal);
        Assert.Contains("- Compiler: 70/70 project instances analyzed; 0 reportable errors; 0 selected warnings.", text, StringComparison.Ordinal);
        Assert.Contains("- Analyzers: failed; 0/12 document instances checked.", text, StringComparison.Ordinal);
        Assert.Contains("3 files recorded as applied. This notice does not undo those edits.", text, StringComparison.Ordinal);
        Assert.Contains("- Build and tests: separate checks; this notice does not establish their results.", text, StringComparison.Ordinal);
        Assert.Single(text.Split(Environment.NewLine), line => line.StartsWith("- Reason:", StringComparison.Ordinal));
        Assert.DoesNotContain("[SourceEditCompletionFailed]", text, StringComparison.Ordinal);
    }
}
