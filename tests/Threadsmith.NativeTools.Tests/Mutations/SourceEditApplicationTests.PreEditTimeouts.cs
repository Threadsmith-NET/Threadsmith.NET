namespace Threadsmith.NativeTools.Tests.Mutations;

using Threadsmith.Core;
using Threadsmith.DotNet;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>Expired observation cannot release the real writer, even when clean evidence arrives later.</summary>
    [Theory]
    [InlineData(false, 60000)]
    [InlineData(true, 60000)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    public async Task UnfinishedPreEditObservationRejectsBeforeIntentAndIgnoresLateCompletion(bool compilerFinishesFirst, int waitMilliseconds)
    {
        // Keep the writer and durable effect store real; only the analysis boundary is controlled.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var original = await File.ReadAllBytesAsync(fixture.SourcePath, ct);
        var clock = new RegisteredObservationClock(TimeSpan.FromMilliseconds(waitMilliseconds));
        var analyzer = new ObservedPendingCandidateAnalyzer(clock, compilerFinishesFirst);
        await using var refresh = new StubEditRefresh(fixture.WorkspaceId);
        var refreshes = 0;
        refresh.OnEnsure = () => refreshes++;
        var edits = fixture.CreateApplication(
            analyzer: analyzer,
            refresh: refresh,
            editOptions: new() { PreEditCheckWaitMilliseconds = waitMilliseconds },
            timeProvider: clock);
        var command = fixture.Replace("Example", "Changed", false);

        try
        {
            // Do not advance time until the production observation wait has registered its timer.
            var edit = edits.HandleAsync(command, ct);
            await analyzer.Entered.Task.WaitAsync(ct);
            if (waitMilliseconds > 0)
            {
                await clock.Registered.Task.WaitAsync(ct);
                Assert.False(edit.IsCompleted);
                Assert.Equal(0, fixture.Commits.Count);
                Assert.Equal(original, await File.ReadAllBytesAsync(fixture.SourcePath, ct));
                clock.Advance(TimeSpan.FromMilliseconds(waitMilliseconds));
            }

            var receipt = await edit.WaitAsync(ct);
            Assert.Equal(SourceEditStatus.NotApplied, receipt.Status);
            Assert.Empty(receipt.ChangedFiles);
            var analysis = Assert.IsType<SourceEditAnalysis>(receipt.Analysis);
            Assert.True(analysis.Pending);
            Assert.Null(analysis.CommittedGeneration);
            Assert.Equal(compilerFinishesFirst, analysis.CompilerCompletedSuccessfully);
            Assert.Equal(compilerFinishesFirst ? "pending" : "disabled", analysis.Analyzers.Status);
            Assert.True(analyzer.Discarded);
            Assert.False(analyzer.Applied);
            Assert.Equal(1, refreshes);
            await AssertNoWriteAsync();

            // Join the owned late producer, then offer its clean result through the ordinary feedback API.
            analyzer.Release.TrySetResult();
            await analyzer.LateWork.WaitAsync(ct);
            Assert.True(Assert.IsType<SourceEditAnalysis>(analyzer.Latest).CompilerCompletedSuccessfully);
            Assert.False(analyzer.Latest!.Pending);
            Assert.Null(edits.TakeFeedback(fixture.SessionId, fixture.RunId));
            Assert.Null(await edits.WaitForFinalFeedbackAsync(fixture.SessionId, fixture.RunId, ct));
            Assert.False(analyzer.Applied);
            Assert.True(analyzer.Discarded);
            Assert.Equal(1, refreshes);
            await AssertNoWriteAsync();

            // Durable replay cannot reopen admission after the late clean completion.
            Assert.Equal(SourceEditStatus.NotApplied, (await edits.HandleAsync(command, ct)).Status);
            Assert.Equal(1, analyzer.Calls);
            Assert.Equal(1, refreshes);
            await AssertNoWriteAsync();
        }
        finally
        {
            analyzer.Release.TrySetResult();
            await analyzer.LateWork.WaitAsync(ct);
        }

        async Task AssertNoWriteAsync()
        {
            Assert.Equal(original, await File.ReadAllBytesAsync(fixture.SourcePath, ct));
            Assert.Equal(0, fixture.Commits.Count);
            var recorded = Assert.IsType<MutationEffectRecord>(await fixture.Store.GetEffectAsync(command.EffectId, ct));
            Assert.False(recorded.HasWriteIntent);
            Assert.Equal(SourceEditStatus.NotApplied, recorded.Receipt!.Status);
            Assert.Empty(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
        }
    }

    // This writer-boundary fixture deliberately does not claim to exercise SemanticEngine's workers
    // or its candidate publication fences. Timeout mechanics stay in the production observation helper.
    private sealed class ObservedPendingCandidateAnalyzer : ISourceEditAnalyzer
    {
        private readonly TimeProvider _clock;
        private readonly bool _compilerFinishesFirst;

        public ObservedPendingCandidateAnalyzer(TimeProvider clock, bool compilerFinishesFirst)
        {
            _clock = clock;
            _compilerFinishesFirst = compilerFinishesFirst;
        }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task LateWork { get; private set; } = Task.CompletedTask;

        public SourceEditAnalysis? Latest { get; private set; }

        public int Calls { get; private set; }

        public bool Applied { get; private set; }

        public bool Discarded { get; private set; }

        public bool HasSemanticInputs(WorkspaceId workspaceId, string repositoryPath, MutationEffectSnapshot snapshot) => true;

        public async Task<SourceEditAnalysis?> AnalyzeCandidateAsync(ApplySourceEditCommand command, string repositoryPath, MutationEffectSnapshot snapshot, TimeSpan immediateAllowance, CancellationToken cancellationToken = default)
        {
            Calls++;
            LateWork = PublishLateResultAsync(command.EffectId, cancellationToken);
            var compiler = _compilerFinishesFirst ? Task.CompletedTask : LateWork;
            var analyzers = _compilerFinishesFirst ? LateWork : Task.CompletedTask;
            Entered.TrySetResult();
            var completed = await SemanticEngine.ObserveEditChecksAsync(compiler, analyzers, immediateAllowance, _clock, cancellationToken);
            return new SourceEditAnalysis
            {
                EffectId = command.EffectId,
                CandidateInputsComplete = true,
                CompilerCompletedSuccessfully = _compilerFinishesFirst,
                Pending = !completed,
                ProjectsAnalyzed = _compilerFinishesFirst ? 1 : 0,
                ProjectsInScope = 1,
                Analyzers = _compilerFinishesFirst ? new() { Status = "pending", DocumentsInScope = 1 } : new(),
            };
        }

        public SourceEditAnalysis? GetLatestAnalysis(SessionId sessionId, RunId runId, WorkspaceId workspaceId, Guid effectId) => Latest;

        public void ConfirmApplied(WorkspaceId workspaceId, Guid effectId) => Applied = true;

        public void DiscardCandidate(WorkspaceId workspaceId, Guid effectId) => Discarded = true;

        private async Task PublishLateResultAsync(Guid effectId, CancellationToken cancellationToken)
        {
            await Release.Task.WaitAsync(cancellationToken);
            Latest = new()
            {
                EffectId = effectId,
                CandidateInputsComplete = true,
                CompilerCompletedSuccessfully = true,
                ReferenceClosureHealthy = true,
                ErrorComparisonAvailable = true,
                CurrentWarnings = 0,
                ProjectsAnalyzed = 1,
                ProjectsInScope = 1,
                Analyzers = _compilerFinishesFirst ? new() { Status = "completed", DocumentsInScope = 1, DocumentsAnalyzed = 1 } : new(),
            };
        }
    }

    private sealed class RegisteredObservationClock : TimeProvider
    {
        private readonly FakeTimeProvider _clock = new();
        private readonly TimeSpan _allowance;

        public RegisteredObservationClock(TimeSpan allowance) => _allowance = allowance;

        public TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override long TimestampFrequency => _clock.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override long GetTimestamp() => _clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            if (dueTime == _allowance)
            {
                Registered.TrySetResult();
            }

            return timer;
        }

        public void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);
    }
}
