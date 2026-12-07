namespace Threadsmith.NativeTools.Tests.Mutations;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Workspaces;
using Xunit;

public static partial class Milestone5Tests
{
    /// <summary>Release waits for the current edit lease and prevents subsequent edit admission.</summary>
    [Fact]
    public static async Task Workspace_release_waits_for_edit_and_rejects_late_admission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repository = await TestRepository.CreateAsync(new Dictionary<string, string> { ["file.txt"] = "before" });
        await using var events = new DomainEventStream();
        await using var coordinator = new TransactionalWorkspaceCoordinator(events);
        await coordinator.RegisterBaselineAsync(repository.Baseline, cancellationToken: ct);
        var workspace = coordinator.GetWorkspace(repository.WorkspaceId);
        var lease = await coordinator.AcquireEditLeaseAsync(repository.WorkspaceId, ct);
        var release = coordinator.ReleaseWorkspaceAsync(repository.WorkspaceId, ct);
        try
        {
            Assert.False(release.IsCompleted);
            Assert.Same(workspace, coordinator.GetWorkspace(repository.WorkspaceId));
        }
        finally
        {
            await lease.DisposeAsync();
        }

        await release;
        Assert.Throws<KeyNotFoundException>(() => coordinator.GetWorkspace(repository.WorkspaceId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => coordinator.AcquireEditLeaseAsync(repository.WorkspaceId, ct));
        await coordinator.ReleaseWorkspaceAsync(repository.WorkspaceId, ct);
    }
}
