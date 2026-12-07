namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Xunit;

/// <content>Evidence residency ends only after the coordinator's dependent join finishes.</content>
public sealed partial class DelegateAgentsToolExecutionTests
{
    /// <summary>Child release follows joined event delivery and preserves parent and neutral owners.</summary>
    [Fact]
    public async Task StartAsync_ReleasesChildResidencyOnlyAfterParentJoinSettles()
    {
        // Arrange: the existing scheduler and event delivery use clocks that do not advance.
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var evidence = new EvidenceStore(events, new RetentionSanitizer());
        await using var scheduler = CreateScheduler();
        var coordinator = new DelegationCoordinator(scheduler, new RecordingCheckpointStore(), events, timeProvider: clock, evidenceStore: evidence);
        var runner = new EvidenceJoiningRunner(evidence);
        var fixture = CreateTool(coordinator, new FixedRunnerFactory(runner));
        var plan = fixture.Plans.Create(CreateInput(1), fixture.Context);
        var childRun = Assert.Single(plan.Assignments).ChildRunId;
        var parent = new Evidence
        {
            EvidenceId = EvidenceId.New(),
            SessionId = fixture.Context.SessionId,
            RunId = fixture.Context.RunId,
            Content = "parent evidence",
            Provenance = new() { Source = "test" },
            CollectedAt = DateTimeOffset.UnixEpoch,
        };
        var child = parent with { EvidenceId = EvidenceId.New(), RunId = childRun, Content = "child evidence" };
        var neutral = parent with { EvidenceId = EvidenceId.New(), RunId = null };
        await evidence.AddBatchAsync([parent, child, neutral], ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = events.Subscribe(async (item, _) =>
        {
            if (item is EvidenceAdded)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        });

        // Act: parent admission is committed, but its dependent event delivery is not finished.
        var execution = coordinator.StartAsync(plan, runner, ct);
        try
        {
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, execution).WaitAsync(ct));
            Assert.NotNull(await evidence.FindAsync(parent.SessionId, child.EvidenceId, ct));
            Assert.NotNull(await evidence.FindAsync(parent.SessionId, parent.EvidenceId, ct));
        }
        finally
        {
            release.TrySetResult();
            await execution.WaitAsync(ct);
        }

        // Assert only after the coordinator has settled its release path.
        Assert.Equal(DelegationCheckpointPhase.ResearchJoined, (await execution).Phase);
        Assert.Empty(evidence.SnapshotForRun(parent.SessionId, childRun, includeRunNeutral: false));
        var retained = evidence.Snapshot(parent.SessionId);
        Assert.Contains(retained, item => item.EvidenceId == parent.EvidenceId);
        Assert.Contains(retained, item => item.EvidenceId == neutral.EvidenceId);
        Assert.Contains(retained, item => item.Content == "joined child evidence" && item.RunId == parent.RunId);
    }

    private sealed class RetentionSanitizer : IOutputSanitizer
    {
        public string Sanitize(string value) => value;
    }
}
