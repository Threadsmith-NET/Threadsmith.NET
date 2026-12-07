namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>Failures before and during model execution reach the parent and logs with secrets removed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildFailure_PreservesMessageThroughCheckpointsCallerAndLogs(bool beforeModelLoop)
    {
        // Arrange: both startup and model-loop failures must survive the checkpoint wrapper.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var observed = new ConcurrentQueue<IDomainEvent>();
        await using var subscription = events.Subscribe((item, _) =>
        {
            observed.Enqueue(item);
            return Task.CompletedTask;
        });
        var sanitizer = new SecretOutputSanitizer();
        var logger = new ChildFailureLogger();
        var profile = CreateProfile();
        var assignment = CreateAssignment(profile.Id, []) with
        {
            Budget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.Zero),
        };
        var plan = CreatePlan(assignment);
        var exception = new InvalidOperationException(
            "Child request preparation failed: password=fixture-secret",
            new InvalidDataException("Underlying configuration is unavailable."));
        var provider = new FailingChildProvider(exception);
        var evidence = new EvidenceStore(events, sanitizer);
        IAgentAssignmentRunner runner = beforeModelLoop
            ? new FailingChildRunner(exception)
            : CreateRunner(provider, CreatePipeline(new ToolRegistry([]), events, sanitizer), evidence, sanitizer, profile, CreateParentContext(plan, []), []);
        await using var scheduler = new AgentRunScheduler(logger: logger, sanitizer: sanitizer);
        var coordinator = new DelegationCoordinator(scheduler, new RoleCheckpointStore(), events, progressCheckpointTimeout: TimeSpan.Zero, sanitizer: sanitizer);

        // Act
        var checkpoint = await coordinator.StartAsync(plan, runner, ct);
        var result = new DelegateAgentsResultProjector(CreateOptions(), TestPromptLoader.Instance).Project(plan, checkpoint).Result;
        var rendered = new DelegateAgentsResultRenderer(TestPromptLoader.Instance).Render(result);

        // Assert: the caller and every failure observation retain the reason, with secrets removed.
        var outcome = Assert.Single(checkpoint.ChildOutcomes);
        Assert.Equal(AgentRunStatus.Failed, outcome.Status);
        Assert.Contains("InvalidOperationException: Child request preparation failed:", outcome.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-secret", outcome.Reason, StringComparison.Ordinal);
        Assert.Contains(outcome.Reason, rendered, StringComparison.Ordinal);
        var failures = observed.OfType<AgentRunLifecycleObserved>().Where(item => item.Status == AgentRunStatus.Failed).ToArray();
        Assert.NotEmpty(failures);
        Assert.All(failures, item => Assert.Equal(outcome.Reason, item.Reason));
        Assert.Equal(beforeModelLoop ? 0 : 1, provider.RequestCount);
        if (!beforeModelLoop)
        {
            Assert.Equal(profile.Id, outcome.ModelProfileId);
            Assert.NotNull(outcome.ModelSelection);
        }

        // Check diagnostic detail in the log independently of the sanitized parent-facing reason.
        var log = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.Contains(assignment.ChildRunId.Value.ToString(), log.Message, StringComparison.Ordinal);
        Assert.Contains(plan.DelegationId.Value.ToString(), log.Message, StringComparison.Ordinal);
        Assert.Contains("Child request preparation failed:", log.Message, StringComparison.Ordinal);
        Assert.Contains("Underlying configuration is unavailable.", log.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-secret", log.Message, StringComparison.Ordinal);
    }

    /// <summary>Expected cancellation remains a cancellation outcome without an error log.</summary>
    [Fact]
    public async Task ChildCancellation_DoesNotLogAnError()
    {
        var ct = TestContext.Current.CancellationToken;
        var assignment = CreateAssignment(CreateProfile().Id, []) with
        {
            Budget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.Zero),
        };
        var logger = new ChildFailureLogger();
        await using var scheduler = new AgentRunScheduler(logger: logger);

        var outcomes = await scheduler.RunAsync(CreatePlan(assignment), new FailingChildRunner(new OperationCanceledException(ct)), ct);

        Assert.Equal(AgentRunStatus.Cancelled, Assert.Single(outcomes).Status);
        Assert.Empty(logger.Entries);
    }

    private sealed class FailingChildRunner : IAgentAssignmentRunner
    {
        private readonly Exception _exception;

        public FailingChildRunner(Exception exception)
        {
            _exception = exception;
        }

        public Task<AgentRunOutcome> RunAsync(DelegationPlan plan, AgentAssignment assignment, CancellationToken cancellationToken = default)
        {
            return Task.FromException<AgentRunOutcome>(_exception);
        }
    }

    private sealed class FailingChildProvider : IModelProvider
    {
        private readonly Exception _exception;

        public FailingChildProvider(Exception exception)
        {
            _exception = exception;
        }

        public int RequestCount { get; private set; }

        public IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, CancellationToken cancellationToken = default)
        {
            RequestCount++;
            throw _exception;
        }
    }

    private sealed class ChildFailureLogger : ILogger<AgentRunScheduler>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
