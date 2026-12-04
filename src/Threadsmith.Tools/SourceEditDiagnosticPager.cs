namespace Threadsmith.Tools;

using Threadsmith.Core;

/// <summary>Bounds retained-snapshot traversal as well as delivery, without caching access decisions across requests.</summary>
internal static class SourceEditDiagnosticPager
{
    private const int _maximumScannedDiagnostics = 64;

    /// <summary>Scans at most one window from an exact revision; totals remain unknown instead of forcing a full scan.</summary>
    internal static DiagnosticQueryResult CreatePage(
        SourceEditAnalysis analysis,
        DiagnosticQueryInput input,
        Func<string, bool> canReadPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pathAccess = new Dictionary<string, bool>(StringComparer.Ordinal);
        var filterFile = input.File?.Replace('\\', '/');
        var selected = new List<SourceEditDiagnostic>();
        var positions = new List<int>();
        var cursor = Math.Min(input.DiagnosticOffset, analysis.Diagnostics.Count);
        var end = cursor + Math.Min(_maximumScannedDiagnostics, analysis.Diagnostics.Count - cursor);

        // Filter one snapshot window, caching path admission only within this request.
        while (cursor < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = cursor++;
            var item = analysis.Diagnostics[position];
            if ((input.Project is not null && !string.Equals(item.Project, input.Project, StringComparison.OrdinalIgnoreCase))
                || (filterFile is not null && !string.Equals(item.File?.Replace('\\', '/'), filterFile, StringComparison.Ordinal))
                || (input.Code is not null && !string.Equals(item.Code, input.Code, StringComparison.Ordinal))
                || (input.Severity is { } severity && item.Severity != severity)
                || (input.Origin is { } origin && item.Producer != (origin == DiagnosticOrigin.Compiler ? "compiler" : "analyzer")))
            {
                continue;
            }

            if (item.File is { } file)
            {
                if (!pathAccess.TryGetValue(file, out var allowed))
                {
                    allowed = canReadPath(file);
                    pathAccess.Add(file, allowed);
                }

                if (!allowed)
                {
                    continue;
                }
            }

            positions.Add(position);
            selected.Add(item);
        }

        var page = SourceEditAnalysisProjection.Bound(analysis with { Diagnostics = selected }, prioritize: false);

        // Payload bounding can remove findings. Resume at the first undelivered snapshot
        // position, not the end of the scanned window, so no matching finding is lost.
        var next = page.Analysis.Diagnostics.Count < selected.Count
            ? positions[page.Analysis.Diagnostics.Count]
            : cursor;
        var hasMore = next < analysis.Diagnostics.Count;
        cancellationToken.ThrowIfCancellationRequested();
        return new([], null, null)
        {
            EditAnalysis = page.Analysis with { FindingProjectionTruncated = page.Analysis.FindingProjectionTruncated || hasMore },
            DiagnosticOffset = input.DiagnosticOffset,
            NextDiagnosticOffset = hasMore ? next : null,
            DiagnosticTextTruncated = page.TextTruncated,
            OmittedScopeDetailCount = page.OmittedScopeDetailCount,
        };
    }
}
