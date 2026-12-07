namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Security.Cryptography;
using System.Text;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Workspaces;
using Xunit;

/// <summary>Exercises atomic interrupted-creation completion with deterministic filesystem barriers.</summary>
public sealed class InterruptedCreationRecoveryTests
{
    /// <summary>Publication never replaces a competing destination created after inspection.</summary>
    [Fact]
    public async Task DestinationAppearingAfterInspectionIsPreserved()
    {
        var ct = TestContext.Current.CancellationToken;
        var observer = new RecoveryObserver { SuspendPublication = true };
        await using var fixture = await RecoveryWorkspace.CreateAsync(observer, ct: ct);
        var recovery = fixture.Workspace.RecoverMissingCreationsAsync(fixture.Snapshot, fixture.Creations, fixture.SessionId, ct);
        try
        {
            await observer.Entered.Task.WaitAsync(ct);
            await File.WriteAllTextAsync(fixture.PathOf("First.cs"), "external destination", ct);
        }
        finally
        {
            observer.Release.TrySetResult();
#pragma warning disable VSTHRD003 // The test started recovery and owns its publication barrier; join it before cleanup.
            await Assert.ThrowsAsync<IOException>(() => recovery);
#pragma warning restore VSTHRD003
        }

        Assert.Equal("external destination", await File.ReadAllTextAsync(fixture.PathOf("First.cs"), ct));
        Assert.False(File.Exists(fixture.PathOf("Second.cs")));
        Assert.Equal(MutationEffectReconciliation.Indeterminate, await fixture.Workspace.ReconcileEffectAsync(fixture.Snapshot, ct));
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, ".threadsmith-write-*.tmp"));
    }

    /// <summary>A second interruption retains completed creations for the next reconciliation.</summary>
    [Fact]
    public async Task SecondInterruptionKeepsPublishedCreationAndNextAttemptCompletesOnlyMissingFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var observer = new RecoveryObserver { FailAfterFirstPublication = true };
        await using var fixture = await RecoveryWorkspace.CreateAsync(observer, ct: ct);

        await Assert.ThrowsAsync<IOException>(() => fixture.Workspace.RecoverMissingCreationsAsync(fixture.Snapshot, fixture.Creations, fixture.SessionId, ct));

        Assert.Equal(fixture.Creations[0].Bytes, await File.ReadAllBytesAsync(fixture.PathOf("First.cs"), ct));
        var firstTimestamp = File.GetLastWriteTimeUtc(fixture.PathOf("First.cs"));
        Assert.False(File.Exists(fixture.PathOf("Second.cs")));

        // Resume only the missing creation without republishing the completed endpoint.
        Assert.Equal(MutationEffectReconciliation.Applied, await fixture.Workspace.RecoverMissingCreationsAsync(fixture.Snapshot, fixture.Creations, fixture.SessionId, ct));
        Assert.Equal(firstTimestamp, File.GetLastWriteTimeUtc(fixture.PathOf("First.cs")));
        Assert.Equal(2, observer.Publications);
        Assert.Equal(fixture.Creations[1].Bytes, await File.ReadAllBytesAsync(fixture.PathOf("Second.cs"), ct));
    }

    /// <summary>Original-state effects remain non-applied rather than being replayed.</summary>
    [Fact]
    public async Task AllOriginalEffectDoesNotStartCreationReplay()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryWorkspace.CreateAsync(new RecoveryObserver(), ct: ct);
        await File.WriteAllTextAsync(fixture.PathOf("Existing.cs"), "before", ct);

        Assert.Equal(MutationEffectReconciliation.Original, await fixture.Workspace.ReconcileEffectAsync(fixture.Snapshot, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Workspace.RecoverMissingCreationsAsync(fixture.Snapshot, fixture.Creations, fixture.SessionId, ct));

        Assert.False(File.Exists(fixture.PathOf("First.cs")));
        Assert.False(File.Exists(fixture.PathOf("Second.cs")));
    }

    /// <summary>Previously approved bytes cannot bypass current mutation scope.</summary>
    [Fact]
    public async Task NarrowedCurrentScopeRejectsCreationBeforeWriting()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryWorkspace.CreateAsync(new RecoveryObserver(), prohibited: ["Second.cs"], ct: ct);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Workspace.RecoverMissingCreationsAsync(fixture.Snapshot, fixture.Creations, fixture.SessionId, ct));

        Assert.False(File.Exists(fixture.PathOf("First.cs")));
        Assert.False(File.Exists(fixture.PathOf("Second.cs")));
    }

    /// <summary>Live host-policy revocation after classification prevents publication.</summary>
    [Fact]
    public async Task CurrentPolicyRevocationBeforePublicationBlocksRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var observer = new RecoveryObserver { SuspendPublication = true };
        var binding = new SessionPolicyBinding();
        await using var fixture = await RecoveryWorkspace.CreateAsync(observer, binding: binding, ct: ct);
        var recovery = fixture.Workspace.RecoverMissingCreationsAsync(fixture.Snapshot, fixture.Creations, fixture.SessionId, ct);
        try
        {
            await observer.Entered.Task.WaitAsync(ct);
            binding.Invalidate();
        }
        finally
        {
            observer.Release.TrySetResult();
#pragma warning disable VSTHRD003 // This test starts recovery and owns the publication barrier; join before cleanup.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recovery);
#pragma warning restore VSTHRD003
        }

        Assert.False(File.Exists(fixture.PathOf("First.cs")));
        Assert.False(File.Exists(fixture.PathOf("Second.cs")));
        Assert.Equal("after", await File.ReadAllTextAsync(fixture.PathOf("Existing.cs"), ct));
    }

    /// <summary>Caller cancellation at the publication barrier leaves all missing destinations untouched.</summary>
    [Fact]
    public async Task CancellationBeforePublicationPreservesMissingDestinations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var observer = new RecoveryObserver { SuspendPublication = true };
        await using var fixture = await RecoveryWorkspace.CreateAsync(observer, ct: ct);
        var recovery = fixture.Workspace.RecoverMissingCreationsAsync(fixture.Snapshot, fixture.Creations, fixture.SessionId, caller.Token);
        try
        {
            await observer.Entered.Task.WaitAsync(ct);
            await caller.CancelAsync();
        }
        finally
        {
            observer.Release.TrySetResult();
#pragma warning disable VSTHRD003 // This test owns the publication barrier and joins before disposing the workspace.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery);
#pragma warning restore VSTHRD003
        }

        Assert.False(File.Exists(fixture.PathOf("First.cs")));
        Assert.False(File.Exists(fixture.PathOf("Second.cs")));
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, ".threadsmith-write-*.tmp"));
    }

    /// <summary>Near the mutation limit, path authorization grows with endpoints plus publications.</summary>
    [Fact]
    public async Task NearLimitRecoveryValidatesWholeEffectOnceAndOnlyEachPublicationDestination()
    {
        var ct = TestContext.Current.CancellationToken;
        var policy = new CountingRecoveryPolicy();
        await using var fixture = await RecoveryWorkspace.CreateAsync(new RecoveryObserver(), approvalPolicy: policy, ct: ct);
        var bytes = Encoding.UTF8.GetBytes("created");
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var creations = Enumerable.Range(0, 99).Select(index => new MutationCreationContent(MutationId.New(), $"Added{index}.cs", bytes.LongLength, hash, bytes)).ToArray();
        var snapshot = fixture.Snapshot with
        {
            AppliedMutations = [MutationId.New(), .. creations.Select(creation => creation.MutationId)],
            Endpoints = [fixture.Snapshot.Endpoints[0], .. creations.Select(creation => new MutationEndpointSnapshot(creation.RelativePath, null, hash))],
        };
        policy.ValidatedPaths = 0;

        Assert.Equal(MutationEffectReconciliation.Applied, await fixture.Workspace.RecoverMissingCreationsAsync(snapshot, creations, fixture.SessionId, ct));

        Assert.Equal(100 + (3 * 99), policy.ValidatedPaths);
        Assert.All(creations, creation => Assert.True(File.Exists(fixture.PathOf(creation.RelativePath))));
    }

    private sealed class CountingRecoveryPolicy : IMutationApprovalPolicy
    {
        private readonly MutationApprovalPolicyService _inner = new();

        public int ValidatedPaths { get; set; }

        public MutationApprovalPolicy CurrentPolicy => _inner.CurrentPolicy;

        public int LargeDiffThreshold => _inner.LargeDiffThreshold;

        public Task BindRepositoryAsync(string repositoryRoot, CancellationToken cancellationToken = default) => _inner.BindRepositoryAsync(repositoryRoot, cancellationToken);

        public Task SetPolicyAsync(MutationApprovalPolicy policy, CancellationToken cancellationToken = default) => _inner.SetPolicyAsync(policy, cancellationToken);

        public bool RequiresApproval(MutationRiskAssessment risk) => _inner.RequiresApproval(risk);

        public void Validate(MutationSet mutations, string repositoryRoot) => _inner.Validate(mutations, repositoryRoot);

        public void ValidatePaths(IEnumerable<string> relativePaths, string repositoryRoot)
        {
            var paths = relativePaths.ToArray();
            ValidatedPaths += paths.Length;
            _inner.ValidatePaths(paths, repositoryRoot);
        }
    }

    private sealed class RecoveryObserver : IMutationTransactionObserver
    {
        public bool SuspendPublication { get; init; }

        public bool FailAfterFirstPublication { get; init; }

        public int Publications { get; private set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ObserveAsync(MutationTransactionPoint point, string relativePath, CancellationToken cancellationToken)
        {
            if (point == MutationTransactionPoint.BeforeFinalPublication && SuspendPublication)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            if (point == MutationTransactionPoint.AfterFinalPublication)
            {
                Publications++;
                if (FailAfterFirstPublication && Publications == 1)
                {
                    throw new IOException("Interrupted after creation publication.");
                }
            }
        }
    }

    private sealed class RecoveryWorkspace : IAsyncDisposable
    {
        private readonly DomainEventStream _events;

        private RecoveryWorkspace(string root, DomainEventStream events, TransactionalWorkspace workspace)
        {
            Root = root;
            _events = events;
            Workspace = workspace;
            var first = Encoding.UTF8.GetBytes("first");
            var second = Encoding.UTF8.GetBytes("second");
            Creations =
            [
                new(MutationId.New(), "First.cs", first.LongLength, Hash(first), first),
                new(MutationId.New(), "Second.cs", second.LongLength, Hash(second), second),
            ];
            Snapshot = new(
                MutationSetId.New(),
                [MutationId.New(), .. Creations.Select(item => item.MutationId)],
                [
                    new("Existing.cs", Hash(Encoding.UTF8.GetBytes("before")), Hash(Encoding.UTF8.GetBytes("after"))),
                    .. Creations.Select(item => new MutationEndpointSnapshot(item.RelativePath, null, item.Sha256)),
                ]);
        }

        public string Root { get; }

        public SessionId SessionId { get; } = SessionId.New();

        public TransactionalWorkspace Workspace { get; }

        public MutationEffectSnapshot Snapshot { get; }

        public IReadOnlyList<MutationCreationContent> Creations { get; }

        public static async Task<RecoveryWorkspace> CreateAsync(RecoveryObserver observer, IReadOnlyList<string>? prohibited = null, SessionPolicyBinding? binding = null, IMutationApprovalPolicy? approvalPolicy = null, CancellationToken ct = default)
        {
            var root = Directory.CreateTempSubdirectory("threadsmith-creation-recovery-").FullName;
            await File.WriteAllTextAsync(Path.Combine(root, "Existing.cs"), "after", ct);
            var events = new DomainEventStream(timeProvider: new FakeTimeProvider());
            binding?.Publish(new EffectiveSessionPolicy
            {
                BindingId = Guid.NewGuid(),
                Generation = 1,
                RepositoryPath = root,
                Fingerprint = "recovery-test",
                MaximumTrust = RepositoryTrustLevel.TrustedMutation,
                MutationRoots = [root],
            });

            // Bind the recovery workspace to the current policy while deferring content capture.
            var policy = approvalPolicy ?? new MutationApprovalPolicyService(policyBinding: binding);
            var baseline = new WorkspaceBaseline(WorkspaceId.New(), root, DateTimeOffset.UtcNow, [], TrustLevel: RepositoryTrustLevel.TrustedMutation, ProhibitedPaths: prohibited)
            {
                SecurityPolicy = policy.SecurityPolicy,
            };
            var workspace = await TransactionalWorkspace.CreateObservedAsync(baseline, events, observer, mutationApprovalPolicy: policy, deferRecovery: true, cancellationToken: ct);
            return new(root, events, workspace);
        }

        public string PathOf(string path) => Path.Combine(Root, path);

        public async ValueTask DisposeAsync()
        {
            await Workspace.DisposeAsync();
            await _events.DisposeAsync();
            Directory.Delete(Root, recursive: true);
        }

        private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }
}
