namespace Threadsmith.Mutations.Tests;

using System.Text;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

/// <summary>Checks bounded delivery using immutable in-memory analysis snapshots.</summary>
public static class SourceEditFeedbackProjectionTests
{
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
