namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Tui.TuiKit;
using Xunit;

/// <summary>Checks the catalog suffix with fixed spinner frames and no terminal.</summary>
public static class RepositoryFooterTests
{
    /// <summary>Busy indicators follow the Git counters; idle status has no spinner.</summary>
    [Fact]
    public static void CatalogFollowsGitAndFitsNarrowFooters()
    {
        // Format each phase using the same Git snapshot.
        var git = new RepositoryGitStatus("main", false, 1, 2, 3, 4, false);
        string Format(MentionCatalogStatus status, char frame, int width = 80) =>
            RepositoryFooter.Format("repository", null, git, width, " | ", status, frame);

        // Only active work uses the supplied spinner glyph.
        Assert.EndsWith("S1 M2 U3 !4 | ⠋ @Completion Catalog building", Format(MentionCatalogStatus.Building, '⠋'), StringComparison.Ordinal);
        Assert.EndsWith("S1 M2 U3 !4 | ⠙ @Completion Catalog refreshing", Format(MentionCatalogStatus.Refreshing, '⠙'), StringComparison.Ordinal);
        Assert.EndsWith("S1 M2 U3 !4 | @Completion Catalog up to date", Format(MentionCatalogStatus.UpToDate, '⠋'), StringComparison.Ordinal);
        Assert.EndsWith("S1 M2 U3 !4 | @Completion Catalog limited", Format(MentionCatalogStatus.Degraded, '⠋'), StringComparison.Ordinal);
        Assert.EndsWith("S1 M2 U3 !4", Format(MentionCatalogStatus.None, '⠋'), StringComparison.Ordinal);

        // Compact mode must not push the Git counts off the row.
        Assert.EndsWith("S1 M2 U3 !4 | ⠙ @ refresh", Format(MentionCatalogStatus.Refreshing, '⠙', 48), StringComparison.Ordinal);
        var compact = Format(MentionCatalogStatus.Refreshing, '⠙', 36);
        Assert.EndsWith("S1 M2 U3 !4 | ⠙ @ refresh", compact, StringComparison.Ordinal);
        Assert.True(compact.Length <= 36);
    }
}
