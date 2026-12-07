namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Runtime.CompilerServices;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>Every terminal path releases streams, snapshots, replay state, and scheduler capacity.</summary>
    [Theory]
    [InlineData(AgentRunStatus.Completed)]
    [InlineData(AgentRunStatus.Failed)]
    [InlineData(AgentRunStatus.Cancelled)]
    public async Task TerminalChildReleasesResourcesBeforeNextAssignment(AgentRunStatus terminalStatus)
    {
        // Arrange: all deadlines are disabled; cancellation happens at a known provider boundary.
        var ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var events = new DomainEventStream();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var profile = CreateProfile();
        var assignment = CreateAssignment(profile.Id, []) with
        {
            Budget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.Zero),
        };
        var plan = CreatePlan(assignment);
        var provider = new ResourceTrackingProvider(terminalStatus, cancellation);
        var snapshots = new ResourceTrackingSnapshots();
        var runner = CreateRunner(
            provider,
            CreatePipeline(new ToolRegistry([]), events, sanitizer),
            evidence,
            sanitizer,
            profile,
            CreateParentContext(plan, []),
            [],
            snapshots: snapshots);
        await using var scheduler = new AgentRunScheduler(new AgentSchedulerOptions
        {
            QueueCapacity = 1,
            MaximumActiveChildren = 1,
            MaximumActiveChildrenPerParent = 1,
            ShutdownTimeout = TimeSpan.Zero,
        });

        // Act
        var outcome = Assert.Single(await scheduler.RunAsync(plan, runner, cancellation.Token));

        // Assert at scheduler completion, without waiting for a UI or garbage collection.
        Assert.Equal(terminalStatus, outcome.Status);
        Assert.Equal(1, provider.DisposedEnumerators);
        Assert.Equal(1, snapshots.Releases);
        var request = Assert.Single(provider.Requests);
        var transient = Assert.IsType<ModelRequestTransientState>(request.TransientState);
        Assert.Throws<ObjectDisposedException>(() => transient.ValidateHistory(request));
        Assert.Throws<InvalidOperationException>(() => snapshots.Store.Resolve(snapshots.LastId, plan.Provenance.SessionId, assignment.ChildRunId));

        // The same scheduler must admit another child after success, failure, or cancellation.
        provider.TerminalStatus = AgentRunStatus.Completed;
        var next = plan with
        {
            DelegationId = DelegationId.New(),
            Assignments = [assignment with { AssignmentId = AgentAssignmentId.New(), ChildRunId = RunId.New() }],
        };
        var nextOutcome = Assert.Single(await scheduler.RunAsync(next, runner, ct));
        Assert.Equal(AgentRunStatus.Completed, nextOutcome.Status);
        Assert.Equal(2, provider.DisposedEnumerators);
        Assert.Equal(2, snapshots.Releases);
    }

    private sealed class ResourceTrackingProvider : IModelProvider
    {
        private readonly CancellationTokenSource _cancellation;

        public ResourceTrackingProvider(AgentRunStatus terminalStatus, CancellationTokenSource cancellation)
        {
            TerminalStatus = terminalStatus;
            _cancellation = cancellation;
        }

        public AgentRunStatus TerminalStatus { get; set; }

        public int DisposedEnumerators { get; private set; }

        public List<ModelStreamRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            try
            {
                yield return new ModelChunk { Text = "Inspected source.", Usage = new ModelUsage(100, 5) };
                if (TerminalStatus == AgentRunStatus.Failed)
                {
                    throw new InvalidOperationException("Synthetic child failure after provider output.");
                }

                if (TerminalStatus == AgentRunStatus.Cancelled)
                {
                    await _cancellation.CancelAsync();
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                DisposedEnumerators++;
            }
        }
    }

    private sealed class ResourceTrackingSnapshots : IConversationToolSnapshotStore
    {
        public ConversationToolSnapshotStore Store { get; } = new();

        public Guid LastId { get; private set; }

        public int Releases { get; private set; }

        public Guid Capture(SessionId sessionId, RunId runId, IReadOnlyList<ToolRegistration> registrations, ToolInvocationContext? invocationContext = null)
        {
            LastId = Store.Capture(sessionId, runId, registrations, invocationContext);
            return LastId;
        }

        public IReadOnlyList<ToolRegistration> Resolve(Guid snapshotId, SessionId sessionId, RunId runId)
        {
            return Store.Resolve(snapshotId, sessionId, runId);
        }

        public ToolInvocationContext? ResolveContext(Guid snapshotId, SessionId sessionId, RunId runId)
        {
            return Store.ResolveContext(snapshotId, sessionId, runId);
        }

        public void Release(Guid snapshotId)
        {
            Store.Release(snapshotId);
            Releases++;
        }
    }
}
