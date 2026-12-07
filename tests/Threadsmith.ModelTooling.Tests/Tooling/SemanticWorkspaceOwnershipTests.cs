namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Xunit;

/// <summary>Checks last-owner release and shared-load progress without compiler or filesystem watcher timing.</summary>
public static class SemanticWorkspaceOwnershipTests
{
    /// <summary>Late lookups must not recreate a retired compiler engine.</summary>
    [Fact]
    public static async Task Last_binding_removes_engine_and_lookup_does_not_recreate_it()
    {
        await using var events = new DomainEventStream();
        await using var engines = new SemanticEngineRegistry(events, NullLoggerFactory.Instance, new UnusedPrompts());
        var workspace = WorkspaceId.New();
        engines.GetOrCreateEngine(workspace);

        await engines.ReleaseWorkspaceAsync(workspace);

        Assert.Throws<InvalidOperationException>(() => engines.GetConfidence(workspace));
        Assert.Throws<InvalidOperationException>(() => engines.GetEngine(workspace));
        await engines.ReleaseWorkspaceAsync(workspace);
    }

    /// <summary>Surviving aliases must progress when their initializer is queued or already running.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task Retiring_initial_owner_requeues_all_aliases_after_initializer(bool ownerIsActive)
    {
        var root = Directory.CreateTempSubdirectory("threadsmith-semantic-ownership-").FullName;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await using var events = new DomainEventStream();
            var backend = new EmptyBackend();
            await using var refresh = new SemanticRefreshCoordinator(backend, events, NullLogger<SemanticRefreshCoordinator>.Instance, fileSnapshotReader: new MissingSnapshots());
            var loader = new BarrierLoader();
            await using var observer = new SemanticLifecycleObserver(loader, refresh, events, NullLogger<SemanticLifecycleObserver>.Instance);
            var completions = new ConcurrentDictionary<SessionId, TaskCompletionSource<SemanticLoadCompleted>>();
            await using var subscription = events.Subscribe((domainEvent, _) =>
            {
                if (domainEvent is SemanticLoadCompleted completed)
                {
                    completions.GetOrAdd(completed.SessionId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(completed);
                }

                return Task.CompletedTask;
            });
            var blocker = SessionId.New();
            var owner = SessionId.New();
            var firstAlias = SessionId.New();
            var secondAlias = SessionId.New();
            var later = SessionId.New();
            var shared = WorkspaceId.New();
            if (!ownerIsActive)
            {
                await QueueAsync(blocker, WorkspaceId.New());
                await loader.Started.Task.WaitAsync(ct);
            }

            await QueueAsync(owner, shared);
            if (ownerIsActive)
            {
                await loader.Started.Task.WaitAsync(ct);
            }

            await QueueAsync(firstAlias, shared);
            await QueueAsync(secondAlias, shared);

            // Retire the initializer's owner before releasing queued aliases and unrelated work.
            await observer.ReleaseSessionAsync(owner, ct);
            await QueueAsync(later, WorkspaceId.New());
            loader.Continue.TrySetResult();
            foreach (var session in new[] { firstAlias, secondAlias, later })
            {
                var result = await completions.GetOrAdd(session, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(ct);
                Assert.Equal(nameof(SemanticConfidenceLevel.FullSemantic), result.Confidence);
            }

            // Release surviving aliases individually to verify last-owner workspace cleanup.
            Assert.Equal(ownerIsActive, loader.LoadedSessions.Contains(owner));
            Assert.DoesNotContain(shared, backend.Released);
            await observer.ReleaseSessionAsync(firstAlias, ct);
            Assert.DoesNotContain(shared, backend.Released);
            await observer.ReleaseSessionAsync(secondAlias, ct);
            Assert.Equal(shared, Assert.Single(backend.Released));
            Assert.False(refresh.TryGetWorkspaceId(secondAlias, out _));

            async Task QueueAsync(SessionId session, WorkspaceId workspace)
            {
                await observer.ObserveAsync(new RepositoryOpened(session, DateTimeOffset.UnixEpoch, root, workspace, RepositoryTrustLevel.UntrustedInspection), ct);
                await observer.ObserveAsync(new SolutionLoaded(session, DateTimeOffset.UnixEpoch, Path.Combine(root, "empty.sln"), workspace, []), ct);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Binding completion must not end ownership transfer before initial publication succeeds.</summary>
    [Fact]
    public static async Task Retiring_owner_during_initial_publication_reinitializes_surviving_alias()
    {
        var root = Directory.CreateTempSubdirectory("threadsmith-semantic-publication-").FullName;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await using var events = new DomainEventStream();
            var backend = new EmptyBackend();
            await using var refresh = new SemanticRefreshCoordinator(backend, events, NullLogger<SemanticRefreshCoordinator>.Instance, fileSnapshotReader: new MissingSnapshots());
            var loader = new PublicationBarrierLoader();
            await using var observer = new SemanticLifecycleObserver(loader, refresh, events, NullLogger<SemanticLifecycleObserver>.Instance);
            var owner = SessionId.New();
            var alias = SessionId.New();
            var workspace = WorkspaceId.New();
            var aliasCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var subscription = events.Subscribe((item, _) =>
            {
                if (item is SemanticLoadCompleted completed && completed.SessionId == alias)
                {
                    aliasCompleted.TrySetResult();
                }

                return Task.CompletedTask;
            });
            await QueueAsync(owner);
            await loader.PublicationStarted.Task.WaitAsync(ct);
            await QueueAsync(alias);

            // The loader's publication callback runs after CompleteBindingAsync has cleared IsLoading.
            await observer.ReleaseSessionAsync(owner, ct);
            await aliasCompleted.Task.WaitAsync(ct);

            Assert.Equal(new[] { owner, alias }, loader.LoadedSessions.ToArray());
            await loader.PublicationSucceeded.Task.WaitAsync(ct);
            Assert.DoesNotContain(workspace, backend.Released);
            await observer.ReleaseSessionAsync(alias, ct);
            Assert.Equal(workspace, Assert.Single(backend.Released));

            async Task QueueAsync(SessionId session)
            {
                await observer.ObserveAsync(new RepositoryOpened(session, DateTimeOffset.UnixEpoch, root, workspace, RepositoryTrustLevel.UntrustedInspection), ct);
                await observer.ObserveAsync(new SolutionLoaded(session, DateTimeOffset.UnixEpoch, Path.Combine(root, "empty.sln"), workspace, []), ct);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class PublicationBarrierLoader : ISemanticLifecycleLoader
    {
        public ConcurrentQueue<SessionId> LoadedSessions { get; } = new();

        public TaskCompletionSource PublicationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource PublicationSucceeded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SemanticLoadResult> LoadForBindingAsync(SemanticLoadRequest request, CancellationToken cancellationToken)
        {
            LoadedSessions.Enqueue(request.SessionId);
            return Task.FromResult(new SemanticLoadResult(request.WorkspaceId, SemanticConfidenceLevel.FullSemantic, [], []));
        }

        public async Task CompletePublicationAsync(SemanticLoadResult result, bool succeeded, CancellationToken cancellationToken)
        {
            if (!succeeded)
            {
                return;
            }

            if (PublicationStarted.TrySetResult())
            {
                var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await blocked.Task.WaitAsync(cancellationToken);
            }

            PublicationSucceeded.TrySetResult();
        }
    }

    private sealed class BarrierLoader : ISemanticLifecycleLoader
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<SessionId> LoadedSessions { get; } = new();

        public async Task<SemanticLoadResult> LoadForBindingAsync(SemanticLoadRequest request, CancellationToken cancellationToken)
        {
            LoadedSessions.Enqueue(request.SessionId);
            if (Started.TrySetResult())
            {
                await Continue.Task.WaitAsync(cancellationToken);
            }

            return new(request.WorkspaceId, SemanticConfidenceLevel.FullSemantic, [], []);
        }
    }

    private sealed class EmptyBackend : ISemanticRefreshBackend
    {
        public List<WorkspaceId> Released { get; } = [];

        public Task ReleaseWorkspaceAsync(WorkspaceId workspaceId)
        {
            Released.Add(workspaceId);
            return Task.CompletedTask;
        }

        public SemanticConfidenceLevel GetConfidence(WorkspaceId workspaceId) => SemanticConfidenceLevel.FullSemantic;

        public SemanticRefreshInventory GetRefreshInventory(WorkspaceId workspaceId) => new(new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>());

        public Task<IReadOnlyList<SemanticDocumentRefresh>> GetLoadedDocumentsAsync(WorkspaceId workspaceId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SemanticDocumentRefresh>>([]);

        public Task<SemanticLoadResult> RefreshIncrementalAsync(WorkspaceId workspaceId, IReadOnlyList<SemanticDocumentRefresh> documents, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SemanticLoadResult> RefreshFullAsync(WorkspaceId workspaceId, IReadOnlyList<SemanticDocumentRefresh>? sourceRefresh, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class MissingSnapshots : ISemanticFileSnapshotReader
    {
        public Task<SemanticFileSnapshot> ReadAsync(string path, bool readAsBinary, CancellationToken cancellationToken) => Task.FromResult(new SemanticFileSnapshot(false, true, null, "missing"));
    }

    private sealed class UnusedPrompts : IPromptLoader
    {
        public string Get(string promptFileName) => throw new NotSupportedException();

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => throw new NotSupportedException();
    }
}
