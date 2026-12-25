namespace Threadsmith.DotNet;

using Threadsmith.Core;

/// <summary>Combines compatible missing intervals without requesting already visible source.</summary>
internal static class CodeExploreContinuationPlanner
{
    private const int _maximumMergedLines = 1_000;

    /// <summary>Returns targets in evidence priority order, independent of source order.</summary>
    internal static CodeExploreContinuationTarget[] Create(
        IEnumerable<CodeExploreContinuationTarget> targets,
        IReadOnlyList<CodeExploreEmissionRecord> emissions,
        IReadOnlyList<CodeExploreBackReference> references,
        long generation,
        int gapLines,
        StringComparer pathComparer)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(emissions);
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(pathComparer);
        ArgumentOutOfRangeException.ThrowIfNegative(gapLines);

        // Only verified ranges from this invocation can fence a missing interval.
        var visible = emissions.Where(item => item.EmittedCharacters > 0)
            .Select(item => (item.FilePath, item.FileSha256, item.Range))
            .Concat(references.Select(item => (item.FilePath, item.FileSha256, item.Range)))
            .Where(item => item.Range.StartLine > 0 && item.Range.EndLine >= item.Range.StartLine)
            .ToLookup(item => item.FilePath, pathComparer);
        var ranked = targets.Select((target, rank) => (Target: target, Rank: rank));
        var result = new List<(CodeExploreContinuationTarget Target, int Rank)>();
        foreach (var file in ranked.GroupBy(item => item.Target.FilePath ?? item.Target.Anchor, pathComparer))
        {
            // Keep other cursor semantics and incompatible snapshot identities independent.
            var shown = visible[file.Key].ToArray();
            var digests = shown.Select(item => item.FileSha256)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToArray();
            var digest = digests.Length == 1 ? digests[0] : null;
            var exact = new List<(CodeExploreContinuationTarget Target, int Rank)>();
            foreach (var (target, rank) in file)
            {
                var current = target;
                if (target.Kind == CodeExploreAnchorKind.Path
                    && target.ExpectedFileSha256 is null
                    && digest is not null
                    && (target.WorkspaceGeneration is null || target.WorkspaceGeneration == generation))
                {
                    current = target with { ExpectedFileSha256 = digest, WorkspaceGeneration = generation };
                }

                // Invalid ranges and other selection modes retain their original recovery semantics.
                if (current is
                    {
                        Kind: CodeExploreAnchorKind.Path,
                        FilePath: not null,
                        SelectionMode: CodeExplorePathSelectionMode.ExactLineRange,
                        StartLine: > 0,
                        EndLine: > 0,
                    }
                    && current.EndLine >= current.StartLine)
                {
                    exact.Add((current, rank));
                }
                else
                {
                    result.Add((current, rank));
                }
            }

            // Treat digest casing as equivalent, but keep different snapshots independent.
            foreach (var group in exact.GroupBy(item => (
                item.Target.StartAtLine,
                item.Target.WorkspaceGeneration,
                Digest: item.Target.ExpectedFileSha256?.ToUpperInvariant())))
            {
                var barriers = shown.Where(item => group.Key.WorkspaceGeneration == generation
                        && StringComparer.OrdinalIgnoreCase.Equals(item.FileSha256, group.Key.Digest))
                    .Select(item => item.Range)
                    .ToArray();
                AppendMissingRanges(group, barriers, gapLines, result);
            }
        }

        return [.. result.OrderBy(item => item.Rank).Select(item => item.Target).Distinct()];
    }

    private static void AppendMissingRanges(
        IEnumerable<(CodeExploreContinuationTarget Target, int Rank)> ranges,
        IReadOnlyList<SourceRange> barriers,
        int gapLines,
        List<(CodeExploreContinuationTarget Target, int Rank)> result)
    {
        // Visit interval boundaries, not individual lines. Each boundary adds at most one fragment.
        var targetsByRank = ranges.ToDictionary(item => item.Rank, item => item.Target);
        var boundaries = targetsByRank.SelectMany(item => new[]
            {
                (Line: (long)item.Value.StartLine.GetValueOrDefault(), Rank: item.Key, Starts: true),
                (Line: (long)item.Value.EndLine.GetValueOrDefault() + 1, Rank: item.Key, Starts: false),
            })
            .Concat(barriers.SelectMany(range => new[]
            {
                (Line: (long)range.StartLine, Rank: -1, Starts: true),
                (Line: (long)range.EndLine + 1, Rank: -1, Starts: false),
            }))
            .OrderBy(item => item.Line)
            .ToArray();
        var activeRanks = new SortedSet<int>();
        var shownCount = 0;
        var lastShownLine = 0L;
        var merged = new List<(CodeExploreContinuationTarget Target, int Rank)>();

        // Choose the first evidence target for each missing fragment, including late bridges.
        for (var index = 0; index < boundaries.Length;)
        {
            var line = boundaries[index].Line;
            do
            {
                var boundary = boundaries[index++];
                if (boundary.Rank < 0)
                {
                    shownCount += boundary.Starts ? 1 : -1;
                }
                else if (boundary.Starts)
                {
                    _ = activeRanks.Add(boundary.Rank);
                }
                else
                {
                    _ = activeRanks.Remove(boundary.Rank);
                }
            }
            while (index < boundaries.Length && boundaries[index].Line == line);

            // Long arithmetic keeps the end sentinel safe at int.MaxValue.
            if (index == boundaries.Length)
            {
                break;
            }

            var end = boundaries[index].Line - 1;
            if (shownCount > 0)
            {
                lastShownLine = end;
                continue;
            }

            if (activeRanks.Count == 0)
            {
                continue;
            }

            // Coalesce only within the span cap, or within one unchanged original omission.
            var rank = activeRanks.Min;
            var target = targetsByRank[rank];
            if (merged.Count > 0)
            {
                var prior = merged[^1];
                var start = prior.Target.StartLine.GetValueOrDefault();
                var priorEnd = prior.Target.EndLine.GetValueOrDefault();
                var preferredRank = Math.Min(prior.Rank, rank);
                var preferred = targetsByRank[preferredRank];
                var fitsOriginal = preferred.StartLine <= start && preferred.EndLine >= end;
                if (line - priorEnd - 1 <= gapLines
                    && lastShownLine <= priorEnd
                    && (end - start < _maximumMergedLines || fitsOriginal))
                {
                    merged[^1] = (preferred with { StartLine = start, EndLine = (int)end }, preferredRank);
                    continue;
                }
            }

            merged.Add((target with { StartLine = (int)line, EndLine = (int)end }, rank));
        }

        // The caller restores evidence priority after every identity group has been processed.
        result.AddRange(merged);
    }
}
