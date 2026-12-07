namespace Threadsmith.NativeTools.Tests.Mutations;

using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>No-solution rejection and cancellation release pending edits and permit the next edit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoSolutionAbandonedEditCleansUpAndAllowsFollowingEdit(bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct, deferRecovery: true);
        await using var engines = new SemanticEngineRegistry(fixture.Events, NullLoggerFactory.Instance, TestPromptLoader.Instance);
        var application = fixture.CreateApplication(analyzer: engines);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var review = new TaskCompletionSource<MutationSetProposed>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            if (item is MutationSetProposed proposed)
            {
                review.TrySetResult(proposed);
            }

            return Task.CompletedTask;
        });
        var edit = application.HandleAsync(fixture.Replace("Example", "Abandoned", true), cancellation.Token);
        var proposed = await review.Task.WaitAsync(ct);
        Assert.False(edit.IsCompleted);

        if (cancel)
        {
            await cancellation.CancelAsync();
#pragma warning disable VSTHRD003 // The test owns the edit cancelled after the review barrier.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => edit);
#pragma warning restore VSTHRD003
        }
        else
        {
            Assert.True(await application.HandleAsync(new RejectSourceEditCommand(fixture.SessionId, proposed.MutationSetId), ct));
#pragma warning disable VSTHRD003 // The test owns the edit resolved through the review barrier.
            Assert.Equal(SourceEditStatus.Denied, (await edit).Status);
#pragma warning restore VSTHRD003
        }

        Assert.Equal(0, fixture.Commits.Count);
        Assert.Equal("class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Empty(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => application.HandleAsync(new RejectSourceEditCommand(fixture.SessionId, proposed.MutationSetId), ct));
        Assert.Throws<InvalidOperationException>(() => engines.GetConfidence(fixture.WorkspaceId));

        var following = await application.HandleAsync(fixture.Replace("Example", "Following", false), ct);

        Assert.Equal(SourceEditStatus.Applied, following.Status);
        Assert.Equal(1, fixture.Commits.Count);
        Assert.Equal("class Following { }", await fixture.Workspace.ReadBaselineTextAsync("Example.cs", ct));
        Assert.Throws<InvalidOperationException>(() => engines.GetConfidence(fixture.WorkspaceId));
    }

    /// <summary>No-solution rollback restores disk and promotes the restored transactional baseline.</summary>
    [Fact]
    public async Task NoSolutionSuccessfulEditAndRollbackPromoteTransactionalBaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct, deferRecovery: true);
        await using var engines = new SemanticEngineRegistry(fixture.Events, NullLoggerFactory.Instance, TestPromptLoader.Instance);
        var application = fixture.CreateApplication(analyzer: engines);
        var original = await File.ReadAllBytesAsync(fixture.SourcePath, ct);
        var command = fixture.Replace("Example", "Changed", false);

        var receipt = await application.HandleAsync(command, ct);

        Assert.Equal(SourceEditStatus.Applied, receipt.Status);
        Assert.Null(receipt.Analysis);
        Assert.Equal("class Changed { }", await fixture.Workspace.ReadBaselineTextAsync("Example.cs", ct));

        // Roll back the published edit and verify both disk and transactional baseline are restored.
        var rollback = await application.HandleAsync(new RollbackMutationSetCommand(fixture.SessionId, receipt.MutationSetId), ct);

        Assert.False(rollback.Conflicts.HasConflicts);
        Assert.Contains("Example.cs", rollback.RestoredFiles);
        Assert.Equal(original, await File.ReadAllBytesAsync(fixture.SourcePath, ct));
        Assert.Equal("class Example { }", await fixture.Workspace.ReadBaselineTextAsync("Example.cs", ct));
        Assert.Empty(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
        Assert.Throws<InvalidOperationException>(() => engines.GetConfidence(fixture.WorkspaceId));
    }
}
