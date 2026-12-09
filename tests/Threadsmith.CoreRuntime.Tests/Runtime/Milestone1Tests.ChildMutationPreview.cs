namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Threadsmith.Core;
using Threadsmith.Interaction.Agents;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Models;
using Xunit;

public static partial class Milestone1Tests
{
    /// <summary>A child preview is consumed by its pane without losing the exact session review decision.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static async Task InteractionCoordinator_ChildMutationPreview_PreservesManualReview(bool approve)
    {
        // Keep the foreground run open until the real coordinator sends a review command.
        var ct = TestContext.Current.CancellationToken;
        var provider = new ChildMutationReviewProvider();
        var reviews = new ChildMutationReviewHandler(provider);
        await using var harness = await SessionHarness.CreateAsync(
            new ScriptedSession(), additionalHandlers: [reviews], modelProvider: provider);
        var surface = new ChildMutationReviewSurface(approve);
        var coordinator = CreateCoordinator(
            new InteractionPresenter(harness.Dispatcher, harness.Projections),
            harness.EventStream,
            surface,
            showSessionStatus: false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var interaction = coordinator.RunAsync(cancellationToken: stop.Token);
        try
        {
            var parentRun = await provider.WaitUntilStartedAsync(ct);
            var session = surface.SessionId;
            var target = new AgentPresentationTarget(
                session, DelegationId.New(), AgentAssignmentId.New(), RunId.New(), 1);
            var setId = MutationSetId.New();
            var approvalId = ApprovalId.New();
            var preview = new MutationPreview(
                setId, "--- a/Child.cs\n+++ b/Child.cs\n@@ -1 +1 @@\n-child-before\n+child-after\n", [], 1, 1);
            var set = new MutationSet
            {
                MutationSetId = setId,
                SessionId = session,
                RunId = target.RunId,
                WorkspaceId = WorkspaceId.New(),
                BaselineCapturedAt = DateTimeOffset.UnixEpoch,
                Mutations = [new() { MutationId = MutationId.New(), Type = MutationType.ReplaceText, RelativePath = "Child.cs" }],
                Rationale = "Review the exact child edit.",
                RequiredApproval = MutationApprovalLevel.EntireSet,
            };
            reviews.Register(new(set, preview, new(setId, []), approvalId));

            // Establish exact child ownership, then send the review through the coordinator event subscription.
            await harness.EventStream.PublishAsync(new DelegationCheckpointWritten(session, DateTimeOffset.UnixEpoch, target.DelegationId, parentRun, DelegationCheckpointPhase.Accepted, 1, "accepted"), ct);
            await harness.EventStream.PublishAsync(new AgentRunLifecycleObserved(session, DateTimeOffset.UnixEpoch, target.DelegationId, target.AssignmentId, target.RunId, AgentRole.Implementer, AgentRunStatus.Running, 1, "running"), ct);
            await harness.EventStream.PublishAsync(new AgentRunInstructionsObserved(session, DateTimeOffset.UnixEpoch, target.DelegationId, target.AssignmentId, target.RunId, 1, AgentInstructionSource.AssignmentOnly, [new("Assignment", "Change Child.cs.")]), ct);
            await harness.EventStream.PublishAsync(
                new MutationSetProposed(session, DateTimeOffset.UnixEpoch, setId, preview, set.RequiredApproval, approvalId)
                {
                    RunId = target.RunId,
                },
                ct);
            await harness.EventStream.PublishAsync(new ApprovalRequested(session, DateTimeOffset.UnixEpoch, approvalId, set.Rationale, ApprovalRequestKind.MutationSet), ct);

            // Run completion proves the decision handler released the provider, not just the event queue.
            await interaction.WaitAsync(ct);
            var childPreview = Assert.Single(surface.ChildBatches, batch => batch.Items
                .OfType<PresentationTextItem>().SelectMany(item => item.Segments)
                .Any(segment => segment.Text.Contains("Mutation preview", StringComparison.Ordinal)));
            Assert.Equal(target, childPreview.Target);
            var segments = childPreview.Items.OfType<PresentationTextItem>().SelectMany(item => item.Segments).ToArray();
            Assert.Contains(segments, segment => segment.Role == PresentationTextRole.DiffAdded
                && segment.Text.Contains("child-after", StringComparison.Ordinal));
            Assert.DoesNotContain(
                "Mutation preview", surface.Output, StringComparison.Ordinal);
            Assert.StartsWith("Mutation review:", Assert.Single(surface.Selections).Title, StringComparison.Ordinal);
            var loaded = Assert.Single(reviews.Loads);
            Assert.Equal(session, loaded.SessionId);
            Assert.Equal(setId, loaded.MutationSetId);
            if (approve)
            {
                var command = Assert.Single(reviews.Approvals);
                Assert.Equal(session, command.SessionId);
                Assert.Equal(setId, command.MutationSetId);
                Assert.Equal(approvalId, command.Approval.ApprovalId);
                Assert.Equal(MutationApprovalLevel.EntireSet, command.Approval.Level);
                Assert.Empty(command.Approval.SelectedFiles);
                Assert.Empty(command.Approval.SelectedMutations);
                Assert.Empty(reviews.Rejections);
            }
            else
            {
                var command = Assert.Single(reviews.Rejections);
                Assert.Equal(session, command.SessionId);
                Assert.Equal(setId, command.MutationSetId);
                Assert.Empty(reviews.Approvals);
            }
        }
        finally
        {
            // Cancel and join the owner before the harness releases its event stream, including on assertion failure.
            await stop.CancelAsync();
            try
            {
                await interaction;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Expected while joining the cancelled coordinator during cleanup.
            }
        }
    }

    private sealed class ChildMutationReviewSurface : FakeConsoleSurface, IInteractionSurface, IAgentWorkspaceSurface
    {
        private readonly bool _approve;

        internal ChildMutationReviewSurface(bool approve)
            : base(["Make the child edit.", "/quit"])
        {
            _approve = approve;
        }

        internal SessionId SessionId { get; private set; }

        internal ConcurrentQueue<PresentationBatch> ChildBatches { get; } = new();

        internal ConcurrentQueue<InteractionSelectionRequest> Selections { get; } = new();

        public Task AttachAgentSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SessionId = sessionId;
            return Task.CompletedTask;
        }

        public Task BeginUserTurnAsync(SessionId sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task PresentAgentAsync(AgentPresentationSnapshot snapshot, CancellationToken cancellationToken = default) => Task.CompletedTask;

        Task IInteractionSurface.PresentAsync(PresentationBatch batch, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (batch.Target is null)
            {
                return PresentAsync(batch, cancellationToken);
            }

            ChildBatches.Enqueue(batch);
            return Task.CompletedTask;
        }

        Task<InteractionSelectionResult> IInteractionSurface.SelectAsync(
            InteractionSelectionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Contains(ChildBatches, batch => batch.Items.OfType<PresentationTextItem>()
                .SelectMany(item => item.Segments)
                .Any(segment => segment.Text.Contains("Mutation preview", StringComparison.Ordinal)));
            Selections.Enqueue(request);
            return Task.FromResult(new InteractionSelectionResult(request.Options[_approve ? 0 : 1].Id));
        }
    }

    private sealed class ChildMutationReviewProvider : IModelProvider
    {
        private readonly TaskCompletionSource<RunId> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reviewCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ModelChunk> StreamAsync(
            ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _started.TrySetResult(request.RunId);
            await _reviewCompleted.Task.WaitAsync(cancellationToken);
            yield return new ModelChunk { Text = "The child review is complete." };
        }

        internal Task<RunId> WaitUntilStartedAsync(CancellationToken cancellationToken) => _started.Task.WaitAsync(cancellationToken);

        internal void CompleteReview() => _reviewCompleted.TrySetResult();
    }

    private sealed class ChildMutationReviewHandler :
        ICommandHandler<GetMutationReviewCommand, StagedMutationSet>,
        ICommandHandler<AuthorizeSourceEditCommand, MutationCommitResult>,
        ICommandHandler<RejectSourceEditCommand, bool>
    {
        private readonly ChildMutationReviewProvider _provider;
        private StagedMutationSet? _staged;

        internal ChildMutationReviewHandler(ChildMutationReviewProvider provider)
        {
            _provider = provider;
        }

        internal ConcurrentQueue<GetMutationReviewCommand> Loads { get; } = new();

        internal ConcurrentQueue<AuthorizeSourceEditCommand> Approvals { get; } = new();

        internal ConcurrentQueue<RejectSourceEditCommand> Rejections { get; } = new();

        public Task<StagedMutationSet> HandleAsync(GetMutationReviewCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Loads.Enqueue(command);
            return Task.FromResult(_staged ?? throw new InvalidOperationException("No child review is registered."));
        }

        public Task<MutationCommitResult> HandleAsync(AuthorizeSourceEditCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Approvals.Enqueue(command);
            _provider.CompleteReview();
            return Task.FromResult(new MutationCommitResult(command.MutationSetId, [], ["Child.cs"], "fixture", false));
        }

        public Task<bool> HandleAsync(RejectSourceEditCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Rejections.Enqueue(command);
            _provider.CompleteReview();
            return Task.FromResult(true);
        }

        internal void Register(StagedMutationSet staged) => _staged = staged;
    }
}
