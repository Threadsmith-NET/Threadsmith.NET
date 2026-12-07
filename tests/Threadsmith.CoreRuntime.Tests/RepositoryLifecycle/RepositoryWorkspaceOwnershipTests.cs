namespace Threadsmith.CoreRuntime.Tests.RepositoryLifecycle;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Workspaces;
using Xunit;

/// <summary>Verifies workspace ownership across session aliases and repository reopening.</summary>
public static class RepositoryWorkspaceOwnershipTests
{
    /// <summary>Retains a shared baseline until its final session alias is released.</summary>
    [Fact]
    public static async Task Shared_workspace_is_released_only_after_last_alias()
    {
        var root = Directory.CreateTempSubdirectory("threadsmith-ownership-").FullName;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await using var events = new DomainEventStream();
            await using var coordinator = new TransactionalWorkspaceCoordinator(events);
            var lifecycle = new RepositoryLifecycle(events, new MemoryFacts(), new DotNetEnvironmentResolver(), coordinator);
            var owner = SessionId.New();
            var alias = SessionId.New();
            var opened = await lifecycle.HandleAsync(new OpenRepositoryCommand(owner, root, RepositoryTrustLevel.UntrustedInspection), ct);
            await coordinator.RegisterBaselineAsync(new WorkspaceBaseline(opened.WorkspaceId, root, DateTimeOffset.UnixEpoch, []), cancellationToken: ct);
            await lifecycle.ObserveRepositoryBindingAsync(new RepositoryOpened(alias, DateTimeOffset.UnixEpoch, root, opened.WorkspaceId, RepositoryTrustLevel.UntrustedInspection), ct);

            await lifecycle.ReleaseSessionAsync(owner, ct);
            Assert.NotNull(coordinator.GetWorkspace(opened.WorkspaceId));
            await lifecycle.ReleaseSessionAsync(alias, ct);

            Assert.Throws<KeyNotFoundException>(() => coordinator.GetWorkspace(opened.WorkspaceId));
            await lifecycle.ReleaseSessionAsync(alias, ct);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Reopening replaces the session's previous workspace without retaining its baseline.</summary>
    [Fact]
    public static async Task Reopening_releases_previous_baseline()
    {
        var root = Directory.CreateTempSubdirectory("threadsmith-reopen-").FullName;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await using var events = new DomainEventStream();
            await using var coordinator = new TransactionalWorkspaceCoordinator(events);
            var lifecycle = new RepositoryLifecycle(events, new MemoryFacts(), new DotNetEnvironmentResolver(), coordinator);
            var owner = SessionId.New();
            var first = await lifecycle.HandleAsync(new OpenRepositoryCommand(owner, root, RepositoryTrustLevel.UntrustedInspection), ct);
            await coordinator.RegisterBaselineAsync(new WorkspaceBaseline(first.WorkspaceId, root, DateTimeOffset.UnixEpoch, []), cancellationToken: ct);

            var second = await lifecycle.HandleAsync(new OpenRepositoryCommand(owner, root, RepositoryTrustLevel.UntrustedInspection), ct);

            Assert.NotEqual(first.WorkspaceId, second.WorkspaceId);
            Assert.Throws<KeyNotFoundException>(() => coordinator.GetWorkspace(first.WorkspaceId));
            await coordinator.RegisterBaselineAsync(new WorkspaceBaseline(second.WorkspaceId, root, DateTimeOffset.UnixEpoch, []), cancellationToken: ct);
            await lifecycle.ReleaseSessionAsync(owner, ct);
            Assert.Throws<KeyNotFoundException>(() => coordinator.GetWorkspace(second.WorkspaceId));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class MemoryFacts : IRepositoryFactsStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<RepositoryFacts?> GetAsync(string repositoryPath, CancellationToken cancellationToken = default) => Task.FromResult<RepositoryFacts?>(null);

        public Task SetTrustAsync(RepositoryTrustState trust, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertAsync(RepositoryFacts facts, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
