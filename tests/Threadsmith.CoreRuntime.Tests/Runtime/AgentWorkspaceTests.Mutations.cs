namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Agents;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using Xunit;

public static partial class AgentWorkspaceTests
{
    /// <summary>Concurrent child previews retain diff roles and grouped mutation outcomes in their own panes.</summary>
    [Fact]
    public static async Task ChildMutationPreviewsAndGroupedOutcomesStayInExactPane()
    {
        // Interleave two children through the production projection and retained views.
        var ct = TestContext.Current.CancellationToken;
        var session = SessionId.New();
        var targets = new[] { Target(session), Target(session) };
        var views = new AgentViews(_ => CellStyle.Default);
        var sink = new RecordingSurface { Views = views };
        using var pumpStop = new CancellationTokenSource();
        await pumpStop.CancelAsync();
        await using var projection = new AgentWorkspaceProjection(sink, null, null, null, new AgentNameCatalog(), false, pumpStop.Token);
        await projection.AttachAsync(session, ct);
        foreach (var target in targets)
        {
            await projection.ObserveAsync(new DelegationCheckpointWritten(session, DateTimeOffset.UnixEpoch, target.DelegationId, RunId.New(), DelegationCheckpointPhase.Accepted, 1, "accepted"), ct);
            await projection.ObserveAsync(new AgentRunLifecycleObserved(session, DateTimeOffset.UnixEpoch, target.DelegationId, target.AssignmentId, target.RunId, AgentRole.Implementer, AgentRunStatus.Running, 1, string.Empty), ct);
            await projection.ObserveAsync(Instructions(target), ct);
        }

        sink.Output.Clear();
        var first = MutationProposal(targets[0], "First.cs", MutationApprovalLevel.PolicyAutoApproved);
        var second = MutationProposal(targets[1], "Second.cs", MutationApprovalLevel.EntireSet);
        Assert.True(await projection.ObserveAsync(first, ct));
        Assert.True(await projection.ObserveAsync(second, ct));
        Assert.Equal(targets, sink.Output.Select(batch => batch.Target));
        var firstSegments = Assert.IsType<PresentationTextItem>(Assert.Single(sink.Output[0].Items)).Segments;
        Assert.Contains(firstSegments, segment => segment.Role == PresentationTextRole.DiffAdded && segment.Text.Contains("+after", StringComparison.Ordinal));
        Assert.Contains(firstSegments, segment => segment.Role == PresentationTextRole.DiffRemoved && segment.Text.Contains("-before", StringComparison.Ordinal));
        Assert.Contains(firstSegments, segment => segment.Role == PresentationTextRole.DiffContext);

        // The existing transcript groups operations at the correlated approval, retaining policy wording.
        var applied = new MutationApplied(session, DateTimeOffset.UnixEpoch, MutationId.New(), first.MutationSetId, "First.cs") { RunId = targets[0].RunId };
        Assert.True(await projection.ObserveAsync(applied, ct));
        Assert.True(await projection.ObserveAsync(applied with { MutationId = MutationId.New() }, ct));
        Assert.Equal(2, sink.Output.Count);
        Assert.True(await projection.ObserveAsync(new ApprovalGranted(session, DateTimeOffset.UnixEpoch, first.ApprovalId) { RunId = targets[0].RunId }, ct));
        Assert.Equal(targets[0], sink.Output[^1].Target);
        var grouped = string.Concat(sink.Output[^1].Items.OfType<PresentationTextItem>().SelectMany(item => item.Segments).Select(segment => segment.Text));
        Assert.Contains("2 mutations successfully applied to First.cs", grouped, StringComparison.Ordinal);
        Assert.Contains("Applied under the active approval policy", grouped, StringComparison.Ordinal);
        Assert.True(await projection.ObserveAsync(new MutationSetRolledBack(session, DateTimeOffset.UnixEpoch, second.MutationSetId, []) { RunId = targets[1].RunId }, ct));
        Assert.Equal(targets[1], sink.Output[^1].Target);

        // MAIN and legacy events still fall through; neither child sees the other's diff.
        Assert.False(await projection.ObserveAsync(first with { RunId = RunId.New() }, ct));
        Assert.False(await projection.ObserveAsync(first with { RunId = null }, ct));
        Assert.Empty(views.Main.Transcript.Lines);
        var firstText = string.Join("\n", views.Ordered.Single(view => view.Snapshot?.Target == targets[0]).Transcript.Lines);
        var secondText = string.Join("\n", views.Ordered.Single(view => view.Snapshot?.Target == targets[1]).Transcript.Lines);
        Assert.Contains("First.cs", firstText, StringComparison.Ordinal);
        Assert.DoesNotContain("Second.cs", firstText, StringComparison.Ordinal);
        Assert.Contains("Second.cs", secondText, StringComparison.Ordinal);
        Assert.DoesNotContain("First.cs", secondText, StringComparison.Ordinal);
        Assert.Contains("Mutation set rolled back", secondText, StringComparison.Ordinal);
    }

    /// <summary>Instruction ordering, retirement and session replacement preserve exact preview ownership.</summary>
    [Fact]
    public static async Task ChildMutationPreviewWaitsForInstructionsAndCannotSpillAfterRetirement()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = SessionId.New();
        var target = Target(session);
        var sink = new RecordingSurface();
        using var pumpStop = new CancellationTokenSource();
        await pumpStop.CancelAsync();
        await using var projection = new AgentWorkspaceProjection(sink, null, null, null, new AgentNameCatalog(), false, pumpStop.Token);
        await projection.AttachAsync(session, ct);
        await projection.ObserveAsync(new DelegationCheckpointWritten(session, DateTimeOffset.UnixEpoch, target.DelegationId, RunId.New(), DelegationCheckpointPhase.Accepted, 1, "accepted"), ct);
        var lifecycle = new AgentRunLifecycleObserved(session, DateTimeOffset.UnixEpoch, target.DelegationId, target.AssignmentId, target.RunId, AgentRole.Implementer, AgentRunStatus.Running, 1, string.Empty);
        await projection.ObserveAsync(lifecycle, ct);
        sink.Output.Clear();
        var proposal = MutationProposal(target, "Buffered.cs", MutationApprovalLevel.PolicyAutoApproved);

        Assert.True(await projection.ObserveAsync(proposal, ct));
        Assert.Empty(sink.Output);
        await projection.ObserveAsync(Instructions(target), ct);
        Assert.Equal(2, sink.Output.Count);
        Assert.All(sink.Output, batch => Assert.Equal(target, batch.Target));
        var text = string.Concat(sink.Output.SelectMany(batch => batch.Items.OfType<PresentationTextItem>()).SelectMany(item => item.Segments).Select(segment => segment.Text));
        Assert.True(text.IndexOf("Assignment instructions", StringComparison.Ordinal) < text.IndexOf("Mutation preview", StringComparison.Ordinal));
        Assert.Contains("Buffered.cs", text, StringComparison.Ordinal);

        await projection.ObserveAsync(lifecycle with { Status = AgentRunStatus.Completed, Revision = 2 }, ct);
        var count = sink.Output.Count;
        Assert.True(await projection.ObserveAsync(proposal, ct));
        Assert.Equal(count, sink.Output.Count);
        await projection.AttachAsync(SessionId.New(), ct);
        Assert.False(await projection.ObserveAsync(proposal, ct));
        Assert.Equal(count, sink.Output.Count);
    }

    /// <summary>Interrupted approval publication is flushed once in the child pane, regardless of completion order.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task ChildMutationApplicationsFlushOnceBeforeRetirement(bool runCompletesFirst)
    {
        // Arrange a committed application whose approval-completion event was not published.
        var ct = TestContext.Current.CancellationToken;
        var session = SessionId.New();
        var target = Target(session);
        var views = new AgentViews(_ => CellStyle.Default);
        var sink = new RecordingSurface { Views = views };
        using var pumpStop = new CancellationTokenSource();
        await pumpStop.CancelAsync();
        await using var projection = new AgentWorkspaceProjection(sink, null, null, null, new AgentNameCatalog(), false, pumpStop.Token);
        await projection.AttachAsync(session, ct);
        await projection.ObserveAsync(new DelegationCheckpointWritten(session, DateTimeOffset.UnixEpoch, target.DelegationId, RunId.New(), DelegationCheckpointPhase.Accepted, 1, "accepted"), ct);
        var lifecycle = new AgentRunLifecycleObserved(session, DateTimeOffset.UnixEpoch, target.DelegationId, target.AssignmentId, target.RunId, AgentRole.Implementer, AgentRunStatus.Running, 1, string.Empty);
        await projection.ObserveAsync(lifecycle, ct);
        await projection.ObserveAsync(Instructions(target), ct);
        var proposal = MutationProposal(target, "Committed.cs", MutationApprovalLevel.PolicyAutoApproved);
        await projection.ObserveAsync(proposal, ct);
        sink.Output.Clear();
        sink.Order.Clear();
        var applied = new MutationApplied(session, DateTimeOffset.UnixEpoch, MutationId.New(), proposal.MutationSetId, "Committed.cs") { RunId = target.RunId };
        Assert.True(await projection.ObserveAsync(applied, ct));
        Assert.True(await projection.ObserveAsync(applied with { MutationId = MutationId.New() }, ct));
        Assert.Empty(sink.Output);

        // Act: force both completion orders, then send late completion/approval and a terminal correction.
        var completed = new RunCompleted(session, DateTimeOffset.UnixEpoch, target.RunId, false);
        if (runCompletesFirst)
        {
            Assert.True(await projection.ObserveAsync(completed, ct));
        }

        await projection.ObserveAsync(lifecycle with { Status = AgentRunStatus.Cancelled, Revision = 2 }, ct);
        Assert.True(await projection.ObserveAsync(completed, ct));
        Assert.True(await projection.ObserveAsync(new ApprovalGranted(session, DateTimeOffset.UnixEpoch, proposal.ApprovalId) { RunId = target.RunId }, ct));
        await projection.ObserveAsync(lifecycle with { Status = AgentRunStatus.Cancelled, Revision = 3 }, ct);

        // Assert the grouped confirmation was delivered exactly once before the pane retired, never to MAIN.
        var summary = Assert.Single(sink.Output, batch => batch.Items.OfType<PresentationTextItem>()
            .SelectMany(item => item.Segments).Any(segment => segment.Text.Contains("2 mutations successfully applied to Committed.cs", StringComparison.Ordinal)));
        Assert.Equal(target, summary.Target);
        Assert.True(sink.Order.IndexOf("child") < sink.Order.IndexOf("retire"));
        var childView = views.Ordered.Single(view => view.Snapshot?.Target == target);
        Assert.Single(childView.Transcript.Lines, line => line.Contains("2 mutations successfully applied to Committed.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(views.Main.Transcript.Lines, line => line.Contains("Committed.cs", StringComparison.Ordinal));
        Assert.False(await projection.ObserveAsync(completed with { RunId = RunId.New() }, ct));
    }

    private static MutationSetProposed MutationProposal(AgentPresentationTarget target, string path, MutationApprovalLevel approval)
    {
        var set = MutationSetId.New();
        var diff = $"--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-before\n+after\n";
        return new(target.SessionId, DateTimeOffset.UnixEpoch, set, new(set, diff, [], 1, 1), approval, ApprovalId.New()) { RunId = target.RunId };
    }
}
