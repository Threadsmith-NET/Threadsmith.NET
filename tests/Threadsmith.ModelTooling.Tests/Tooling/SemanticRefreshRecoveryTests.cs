namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Xunit;

public static class SemanticRefreshRecoveryTests
{
    [Fact]
    public static async Task Recovery_refreshes_before_checks_and_accepts_under_the_publication_gate()
    {
        // Arrange an isolated binding with no compiler workers or filesystem watchers.
        await using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        await fixture.BindAsync(ct);

        // Act through the command handler, not the backend acceptance shortcut.
        var result = await fixture.Refresh.HandleAsync(new RecoverValidationBaselineCommand(fixture.Session), ct);

        // Assert that refresh, admission inspection, checks, and acceptance use the same workspace gate.
        Assert.Same(fixture.Backend.Accepted, result);
        Assert.True(result.Established);
        Assert.Equal(1, fixture.Backend.RecoveryCalls);
        Assert.Equal(1, fixture.Backend.AcceptanceCalls);
        Assert.Equal(ct, fixture.Backend.RecoveryToken);
        Assert.Equal<string>(
            [
                "gate-enter", "full-refresh", "gate-exit",
                "gate-enter", "inspect-active-work", "recover", "accept", "gate-exit",
            ],
            fixture.Trace);
        Assert.True(fixture.Refresh.IsCurrent(fixture.Session));
    }

    [Fact]
    public static async Task Active_work_prevents_backend_recovery_after_full_refresh()
    {
        // Arrange active work at the admission boundary.
        await using var fixture = new Fixture { HasActiveWork = true };
        var ct = TestContext.Current.CancellationToken;
        await fixture.BindAsync(ct);

        // Act through explicit recovery while the run owner reports active work.
        var result = await fixture.Refresh.HandleAsync(new RecoverValidationBaselineCommand(fixture.Session), ct);

        // Assert that the forced refresh is not a baseline acceptance.
        Assert.False(result.Established);
        Assert.Null(result.Analysis);
        Assert.Contains("run is active", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Backend.RecoveryCalls);
        Assert.Equal(0, fixture.Backend.AcceptanceCalls);
        Assert.Equal<string>(
            [
                "gate-enter", "full-refresh", "gate-exit",
                "gate-enter", "inspect-active-work", "gate-exit",
            ],
            fixture.Trace);
    }

    [Fact]
    public static async Task Changed_inputs_before_acceptance_do_not_invoke_the_acceptance_callback()
    {
        // Arrange a barrier after recovery starts and before it requests acceptance.
        await using var fixture = new Fixture();
        fixture.Backend.BlockRecovery = true;
        var ct = TestContext.Current.CancellationToken;
        await fixture.BindAsync(ct);
        var recovery = fixture.Refresh.HandleAsync(new RecoverValidationBaselineCommand(fixture.Session), ct);
        await fixture.Backend.RecoveryStarted.Task.WaitAsync(ct);

        // Keep the input unsettled until acceptance. No timer or refresh race can clear this fence.
        ValidationBaselineRecoveryResult result;
        try
        {
            Assert.True(fixture.Publication.IsHeld);
            var registration = await fixture.Refresh.RegisterExpectedWritesAsync(
                fixture.Session, fixture.Workspace, MutationSetId.New(), [], ct);
            Assert.NotNull(registration);
            await fixture.Refresh.ObserveChangeAsync(
                new SemanticFileChange(fixture.Session, Path.Combine(fixture.Root, "global.json"), SemanticFileChangeKind.Changed), ct);
            Assert.False(fixture.Refresh.IsCurrent(fixture.Session));
        }
        finally
        {
            fixture.Backend.ReleaseRecovery.TrySetResult();
            result = await recovery.WaitAsync(ct);
        }

        // Assert that the coordinator refuses the staged callback, even though checks reached publication.
        Assert.False(result.Established);
        Assert.Contains("semantic inputs changed", result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Backend.RecoveryCalls);
        Assert.Equal(0, fixture.Backend.AcceptanceCalls);
        Assert.DoesNotContain("accept", fixture.Trace);
        Assert.False(fixture.Publication.IsHeld);
    }

    [Fact]
    public static async Task Ordinary_force_refresh_never_requests_baseline_acceptance()
    {
        // Arrange the same backend with recovery available.
        await using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        await fixture.BindAsync(ct);

        // Act through the ordinary manual refresh command.
        var result = await fixture.Refresh.HandleAsync(new ForceSemanticRefreshCommand(fixture.Session), ct);

        // Assert that full refresh does not inspect or accept a recovery baseline.
        Assert.True(result.WasRefreshed);
        Assert.Equal(SemanticRefreshMode.Full, result.Mode);
        Assert.Equal(0, fixture.Backend.RecoveryCalls);
        Assert.Equal(0, fixture.Backend.AcceptanceCalls);
        Assert.Equal<string>(["gate-enter", "full-refresh", "gate-exit"], fixture.Trace);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DomainEventStream _events = new();

        public Fixture()
        {
            // Binding requires an existing directory and scans it; keep that directory empty and private.
            Root = Directory.CreateTempSubdirectory("threadsmith-recovery-coordinator-").FullName;
            Publication = new TrackingPublicationGate(Session, Workspace, Trace);
            Backend = new RecoveryBackend(Publication, Trace, Session, Workspace, Root);
            Refresh = new SemanticRefreshCoordinator(
                Backend,
                _events,
                NullLogger<SemanticRefreshCoordinator>.Instance,
                publicationGate: Publication,
                fileSnapshotReader: new MissingSnapshots());
            Refresh.SetActiveWorkInspector(() =>
            {
                Assert.True(Publication.IsHeld);
                Trace.Enqueue("inspect-active-work");
                return HasActiveWork;
            });
        }

        public SessionId Session { get; } = SessionId.New();

        public WorkspaceId Workspace { get; } = WorkspaceId.New();

        public string Root { get; }

        public ConcurrentQueue<string> Trace { get; } = new();

        public TrackingPublicationGate Publication { get; }

        public RecoveryBackend Backend { get; }

        public SemanticRefreshCoordinator Refresh { get; }

        public bool HasActiveWork { get; init; }

        public Task BindAsync(CancellationToken cancellationToken) => Refresh.BindAsync(
            new SemanticLoadRequest(Session, Workspace, Root, Path.Combine(Root, "empty.sln"), RepositoryTrustLevel.UntrustedInspection),
            cancellationToken);

        public async ValueTask DisposeAsync()
        {
            // Coordinator disposal cancels and joins any worker held by the pending host-write fence.
            try
            {
                await Refresh.DisposeAsync();
                await _events.DisposeAsync();
            }
            finally
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private sealed class TrackingPublicationGate : ISemanticRefreshPublicationGate
    {
        private readonly SessionId _session;
        private readonly WorkspaceId _workspace;
        private readonly ConcurrentQueue<string> _trace;

        public TrackingPublicationGate(SessionId session, WorkspaceId workspace, ConcurrentQueue<string> trace)
        {
            _session = session;
            _workspace = workspace;
            _trace = trace;
        }

        public bool IsHeld { get; private set; }

        public async Task<TResult> PublishAsync<TResult>(
            SessionId sessionId,
            WorkspaceId workspaceId,
            Func<CancellationToken, Task<TResult>> publication,
            CancellationToken cancellationToken = default)
        {
            // Observe the coordinator's use of the publication contract, including workspace identity.
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(_session, sessionId);
            Assert.Equal(_workspace, workspaceId);
            Assert.False(IsHeld);
            IsHeld = true;
            _trace.Enqueue("gate-enter");

            // Retain ownership across asynchronous recovery checks and release it on every outcome.
            try
            {
                return await publication(cancellationToken);
            }
            finally
            {
                _trace.Enqueue("gate-exit");
                IsHeld = false;
            }
        }
    }

    private sealed class RecoveryBackend : ISemanticRefreshBackend
    {
        private readonly TrackingPublicationGate _publication;
        private readonly ConcurrentQueue<string> _trace;
        private readonly SessionId _session;
        private readonly WorkspaceId _workspace;
        private readonly string _root;

        public RecoveryBackend(TrackingPublicationGate publication, ConcurrentQueue<string> trace, SessionId session, WorkspaceId workspace, string root)
        {
            _publication = publication;
            _trace = trace;
            _session = session;
            _workspace = workspace;
            _root = root;
        }

        public ValidationBaselineRecoveryResult Accepted { get; } = new(true, null, "Test checkpoint accepted.");

        public TaskCompletionSource RecoveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseRecovery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool BlockRecovery { get; set; }

        public int RecoveryCalls { get; private set; }

        public int AcceptanceCalls { get; private set; }

        public CancellationToken RecoveryToken { get; private set; }

        public SemanticConfidenceLevel GetConfidence(WorkspaceId workspaceId) => SemanticConfidenceLevel.FullSemantic;

        public SemanticRefreshInventory GetRefreshInventory(WorkspaceId workspaceId) =>
            new(new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>());

        public Task<IReadOnlyList<SemanticDocumentRefresh>> GetLoadedDocumentsAsync(WorkspaceId workspaceId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SemanticDocumentRefresh>>([]);

        public Task<SemanticLoadResult> RefreshIncrementalAsync(WorkspaceId workspaceId, IReadOnlyList<SemanticDocumentRefresh> documents, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Recovery must use the full refresh path.");

        public Task<SemanticLoadResult> RefreshFullAsync(WorkspaceId workspaceId, IReadOnlyList<SemanticDocumentRefresh>? sourceRefresh, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(_publication.IsHeld);
            Assert.Equal(_workspace, workspaceId);
            _trace.Enqueue("full-refresh");
            return Task.FromResult(new SemanticLoadResult(workspaceId, SemanticConfidenceLevel.FullSemantic, [], []));
        }

        public async Task<ValidationBaselineRecoveryResult> RecoverValidationBaselineAsync(
            WorkspaceId workspaceId,
            SessionId sessionId,
            string repositoryPath,
            Func<Func<ValidationBaselineRecoveryResult>, ValidationBaselineRecoveryResult> publish,
            CancellationToken cancellationToken)
        {
            // Check the command identities and hold fresh checks at an explicit acceptance barrier.
            Assert.True(_publication.IsHeld);
            Assert.Equal(_workspace, workspaceId);
            Assert.Equal(_session, sessionId);
            Assert.Equal(_root, repositoryPath);
            RecoveryCalls++;
            RecoveryToken = cancellationToken;
            _trace.Enqueue("recover");
            RecoveryStarted.TrySetResult();
            if (BlockRecovery)
            {
                await ReleaseRecovery.Task.WaitAsync(cancellationToken);
            }

            // Only the coordinator may invoke this callback after it checks binding settlement.
            return publish(() =>
            {
                Assert.True(_publication.IsHeld);
                AcceptanceCalls++;
                _trace.Enqueue("accept");
                return Accepted;
            });
        }
    }

    private sealed class MissingSnapshots : ISemanticFileSnapshotReader
    {
        public Task<SemanticFileSnapshot> ReadAsync(string path, bool readAsBinary, CancellationToken cancellationToken) =>
            Task.FromResult(new SemanticFileSnapshot(false, true, null, "missing"));
    }
}
