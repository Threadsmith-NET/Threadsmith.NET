namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Xunit;

/// <summary>Verifies incremental catalog work and the foreground capacity reservation without loading a workspace.</summary>
public static class MentionProjectionTests
{
    /// <summary>Growing coverage projects each ID once and preserves ordinal ordering across batches.</summary>
    [Fact]
    public static async Task ProgressiveCoverageProjectsOnlyNewDeclarations()
    {
        // Record the actual project batches instead of relying on elapsed time.
        var cache = new MentionProjectionCache();
        var first = ProjectId.CreateNewId();
        var second = ProjectId.CreateNewId();
        var files = ImmutableHashSet.Create("A.cs", "B.cs");
        var visited = new List<ProjectId>();
        var cancellation = TestContext.Current.CancellationToken;
        Task<ImmutableArray<MentionType>> ProjectAsync(IReadOnlySet<ProjectId> ids, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            visited.AddRange(ids);
            return Task.FromResult<ImmutableArray<MentionType>>(ids.Contains(first)
                ? [new("B", "B", "B.cs", "First", [])]
                : [new("C", "C", "A.cs", "Second", []), new("A", "A", "A.cs", "Second", [])]);
        }

        // An equivalent admission set and a repeated generation should both reuse previous work.
        var initial = await cache.GetAsync(1, "repo", files, [first], ProjectAsync, cancellation);
        var merged = await cache.GetAsync(1, "repo", ImmutableHashSet.Create("B.cs", "A.cs"), [first, second], ProjectAsync, cancellation);
        var repeated = await cache.GetAsync(1, "repo", files, [first, second], ProjectAsync, cancellation);
        Assert.Equal([first, second], visited);
        Assert.Equal(["A", "B", "C"], merged.Select(type => type.Name));
        Assert.Same(Assert.Single(initial), merged[1]);
        Assert.True(merged == repeated);
    }

    /// <summary>Removed read authority and a changed solution invalidate previously covered project IDs.</summary>
    [Fact]
    public static async Task SourceOrAdmissionChangesInvalidateCachedTypes()
    {
        // Keep project identity stable while the source inputs change.
        var cache = new MentionProjectionCache();
        var project = ProjectId.CreateNewId();
        var cancellation = TestContext.Current.CancellationToken;
        var original = new MentionType("A", "A", "A.cs", "Project", []);
        await cache.GetAsync(1, "repo", ["A.cs", "B.cs"], [project], (_, _) => Task.FromResult(ImmutableArray.Create(original)), cancellation);

        // Neither the revoked declaration nor a cached empty project may survive the next change.
        var reduced = await cache.GetAsync(1, "repo", ["B.cs"], [project], (_, _) => Task.FromResult(ImmutableArray<MentionType>.Empty), cancellation);
        var updated = original with { Name = "B", QualifiedName = "B", Path = "B.cs" };
        var edited = await cache.GetAsync(2, "repo", ["B.cs"], [project], (_, _) => Task.FromResult(ImmutableArray.Create(updated)), cancellation);
        Assert.Empty(reduced);
        Assert.Same(updated, Assert.Single(edited));
    }

    /// <summary>Caller abandonment cannot lend the same slot to another operation before physical completion.</summary>
    [Fact]
    public static async Task AdvisoryAdmissionFollowsPhysicalCompletionAndRejectsLateStarts()
    {
        // Claim the only default advisory slot and simulate a caller leaving a still-running operation.
        await using var events = new DomainEventStream();
        await using var engine = new SemanticEngine(events, NullLogger<SemanticEngine>.Instance, TestPromptLoader.Instance);
        var running = new SemanticEngine.AdvisoryExecution(engine);
        var waiting = new SemanticEngine.AdvisoryExecution(engine);
        var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = TestContext.Current.CancellationToken;
        await running.WaitAsync(cancellation);
        Assert.True(running.TryBegin());
        running.ActualCompletion(physical.Task);
        running.ReleaseUnusedAdmission();

        // The next caller can enter only once physical cleanup is done, then leave without starting.
        var pending = waiting.WaitAsync(cancellation);
        Assert.False(pending.IsCompleted);
        physical.SetResult();
        await pending;
        waiting.ReleaseUnusedAdmission();
        Assert.False(waiting.TryBegin());
        Assert.Equal(0, engine.ActiveAdvisoryOperations);
    }
}
