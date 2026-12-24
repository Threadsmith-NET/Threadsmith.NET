namespace Threadsmith.DotNet;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Threadsmith.Core;

/// <summary>Retains one merged projection per engine, never a solution, compilation or symbol.</summary>
internal sealed class MentionProjectionCache
{
    private Snapshot? _current;

    /// <summary>Reuses completed projects only while source ownership, admission and coverage remain compatible.</summary>
    internal async Task<ImmutableArray<MentionType>> GetAsync(
        long generation,
        string repository,
        ImmutableHashSet<string> files,
        ImmutableHashSet<ProjectId> compiled,
        Func<IReadOnlySet<ProjectId>, CancellationToken, Task<ImmutableArray<MentionType>>> project,
        CancellationToken cancellationToken)
    {
        // Coverage grows within an immutable solution. Shrinkage or changed admission invalidates the batch.
        cancellationToken.ThrowIfCancellationRequested();
        var previous = Volatile.Read(ref _current);
        var reuse = previous is not null && previous.Generation == generation && previous.Repository == repository
            && previous.Files.KeyComparer.Equals(files.KeyComparer) && previous.Files.SetEquals(files)
            && previous.Projects.IsSubsetOf(compiled);
        var retained = reuse ? previous : null;
        var missing = retained is null ? compiled : compiled.Except(retained.Projects);
        if (retained is not null && missing.IsEmpty)
        {
            return retained.Types;
        }

        // Sort only new declarations. An abandoned request cannot replace a concurrently published result.
        var added = await project(missing, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var types = Merge(retained?.Types ?? [], added.Sort(Compare), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.CompareExchange(ref _current, new Snapshot(generation, repository, files, compiled, types), previous);
        return types;
    }

    private static ImmutableArray<MentionType> Merge(
        ImmutableArray<MentionType> retained,
        ImmutableArray<MentionType> added,
        CancellationToken cancellationToken)
    {
        // Do not copy the existing catalog for projects without admitted declarations.
        if (retained.IsEmpty || added.IsEmpty)
        {
            return retained.IsEmpty ? added : retained;
        }

        // Merge the two ordinal runs without formatting or sorting retained declarations again.
        var result = ImmutableArray.CreateBuilder<MentionType>(retained.Length + added.Length);
        var left = 0;
        var right = 0;
        while (left < retained.Length && right < added.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(Compare(retained[left], added[right]) <= 0 ? retained[left++] : added[right++]);
        }

        result.AddRange(retained.AsSpan(left..));
        result.AddRange(added.AsSpan(right..));
        return result.MoveToImmutable();
    }

    private static int Compare(MentionType left, MentionType right)
    {
        var order = string.CompareOrdinal(left.QualifiedName, right.QualifiedName);
        if (order == 0)
        {
            order = string.CompareOrdinal(left.Path, right.Path);
        }

        return order == 0 ? string.CompareOrdinal(left.Project, right.Project) : order;
    }

    private sealed record Snapshot(
        long Generation,
        string Repository,
        ImmutableHashSet<string> Files,
        ImmutableHashSet<ProjectId> Projects,
        ImmutableArray<MentionType> Types);
}
