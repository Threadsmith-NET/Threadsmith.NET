namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Sessions;
using Threadsmith.Models;
using Threadsmith.Persistence;
using Threadsmith.Telemetry;
using Xunit;

/// <summary>Exercises durable goals across fresh application lifetimes and competing transitions.</summary>
public static class DurableSessionGoalTests
{
    private const string _goal = "Finish the parser changes";

    /// <summary>A fresh host resumes interrupted work before accepting further user input.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task FreshLifecycleRestoresGoalAfterInterruptedRun(bool startup)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore();
        var first = CreateHost(events, store, clock, failModel: true);
        var session = (await first.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        await first.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, _goal), ct);
        var run = await first.Application.HandleAsync(new SubmitRequestCommand(session, "continue"), ct);
        await Assert.ThrowsAsync<IOException>(() => first.Application.HandleAsync(new WaitForRunCommand(run), ct));
        await first.Application.StopRunsAsync(ct);

        // Fresh execution, lifecycle, event and projection instances share only durable storage.
        // Keep delivery and output deadlines on the same frozen, fixture-owned clock.
        var restoredClock = new FakeTimeProvider();
        await using var restoredEvents = new DomainEventStream(timeProvider: restoredClock);
        var surface = new ResumeSurface(session, startup);
        var workRounds = 0;
        var restored = CreateHost(restoredEvents, store, restoredClock, workStarted: () =>
        {
            Assert.Equal(startup ? 0 : 1, surface.ComposerReads);
            Interlocked.Increment(ref workRounds);
        });
        await using var projection = restoredEvents.Subscribe(restored.Projections.ApplyAsync);
        var dispatcher = new CommandDispatcher([restored.Application, restored.Lifecycle]);
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, restored.Projections),
            restoredEvents,
            surface,
            sessionLifecycleAvailable: true,
            timeProvider: restoredClock,
            startupSessionId: startup ? session : null);
        try
        {
            await coordinator.RunAsync(cancellationToken: ct);

            Assert.Equal(1, workRounds);
            Assert.Equal(startup ? 1 : 2, surface.ComposerReads);
            Assert.Null((await store.GetAsync(session, ct))?.Goal);
            Assert.Null((await restored.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), ct)).DisplayText);
        }
        finally
        {
            await restored.Application.StopRunsAsync(ct);
        }
    }

    /// <summary>Terminal transitions survive restart.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task CompletedOrCancelledGoalDoesNotReturn(bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore();
        var first = CreateHost(events, store, clock);
        var session = (await first.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        await first.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, _goal), ct);
        if (cancel)
        {
            await first.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Cancel), ct);
        }
        else
        {
            var run = await first.Application.HandleAsync(new SubmitRequestCommand(session, "continue"), ct);
            Assert.True(await first.Application.HandleAsync(new WaitForRunCommand(run), ct));
        }

        var restored = CreateHost(events, store, clock);
        var transition = await restored.Lifecycle.HandleAsync(new ResumeSessionCommand(session), ct);
        Assert.Null(transition.ActiveSession.Goal);
        Assert.Equal(2, transition.ActiveSession.GoalRevision);
        Assert.Null((await restored.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), ct)).DisplayText);
        await first.Application.StopRunsAsync(ct);
    }

    /// <summary>Rejected writes cannot accept live-only state.</summary>
    [Fact]
    public static async Task FailedReplacementOrCompletionLeavesAcceptedGoalOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore();
        var host = CreateHost(events, store, clock);
        var session = (await host.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, _goal), ct);
        store.FailWrites = true;

        await Assert.ThrowsAsync<IOException>(() => host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, "replacement"), ct));
        var run = await host.Application.HandleAsync(new SubmitRequestCommand(session, "continue"), ct);
        await Assert.ThrowsAsync<IOException>(() => host.Application.HandleAsync(new WaitForRunCommand(run), ct));
        Assert.Equal(_goal, (await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), ct)).DisplayText);
        Assert.Equal(_goal, (await store.GetAsync(session, ct))?.Goal);
        await host.Application.StopRunsAsync(ct);
    }

    /// <summary>Failed goal commands retain accepted state and leave the composer available for inspection and retry.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task FailedGoalCommandReturnsToComposer(bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore();
        var host = CreateHost(events, store, clock);
        var session = (await host.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        var surface = new ResumeSurface(cancel ? "/goal cancel" : "/goal set \"replacement\"", "/goal", "/goal cancel", "/quit");
        surface.BeforeRead = async (read, token) =>
        {
            if (read == 1)
            {
                // Resume an empty goal first, then arrange failure without launching automatic work.
                await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, _goal), token);
                store.WriteFailure = new InvalidOperationException("The goal could not be saved. The goal operation was not accepted.");
            }
            else if (read == 2)
            {
                Assert.Contains(surface.Output, segment => segment.Role == PresentationTextRole.Error
                    && segment.Text.Contains("The goal could not be saved.", StringComparison.Ordinal));
                Assert.Equal(_goal, (await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), token)).DisplayText);
                var saved = Assert.IsType<SessionCatalogEntry>(await store.GetAsync(session, token));
                Assert.Equal(_goal, saved.Goal);
                Assert.Equal(1, saved.GoalRevision);
            }
            else if (read == 3)
            {
                Assert.Contains(surface.Output, segment => segment.Role == PresentationTextRole.Status
                    && segment.Text.Contains($"Current goal: {_goal}", StringComparison.Ordinal));
                store.WriteFailure = null;
            }
        };
        var dispatcher = new CommandDispatcher([host.Application, host.Lifecycle]);
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, host.Projections),
            events,
            surface,
            sessionLifecycleAvailable: true,
            timeProvider: clock,
            startupSessionId: session);

        try
        {
            await coordinator.RunAsync(cancellationToken: ct);

            Assert.Equal(4, surface.ComposerReads);
            Assert.Contains(surface.Output, segment => segment.Role == PresentationTextRole.Status
                && segment.Text.Contains("Goal cancelled.", StringComparison.Ordinal));
            Assert.Null((await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), ct)).DisplayText);
            var saved = Assert.IsType<SessionCatalogEntry>(await store.GetAsync(session, ct));
            Assert.Null(saved.Goal);
            Assert.Equal(2, saved.GoalRevision);
        }
        finally
        {
            await host.Application.StopRunsAsync(ct);
        }
    }

    /// <summary>Completion owns cancellation but waits for storage and serializes replacement.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task TerminalResultWaitsForDurableWrite(bool failWrite)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore { HoldClear = true };
        var host = CreateHost(events, store, clock);
        var session = (await host.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, _goal), ct);
        var run = await host.Application.HandleAsync(new SubmitRequestCommand(session, "continue"), ct);
        var done = host.Application.HandleAsync(new WaitForRunCommand(run), ct);
        Task<SessionGoalResult>? replacement = null;
        try
        {
            var entered = await Task.WhenAny(done, store.ClearEntered.Task).WaitAsync(ct);
            Assert.Same(store.ClearEntered.Task, entered);
            Assert.False(done.IsCompleted);
            Assert.Equal(_goal, (await store.GetAsync(session, ct))?.Goal);
            Assert.False(await host.Application.HandleAsync(new CancelRunCommand(session, run), ct));
            if (!failWrite)
            {
                replacement = host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, "replacement"), ct);
                Assert.False(replacement.IsCompleted);
            }

            store.FailWrites = failWrite;
            store.ReleaseClear.TrySetResult();
            if (failWrite)
            {
                await Assert.ThrowsAsync<IOException>(() => done.WaitAsync(ct));
                Assert.Equal(_goal, (await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), ct)).DisplayText);
            }
            else
            {
                Assert.True(await done);
                Assert.Equal("replacement", (await replacement!).DisplayText);
                var saved = Assert.IsType<SessionCatalogEntry>(await store.GetAsync(session, ct));
                Assert.Equal("replacement", saved.Goal);
                Assert.Equal(3, saved.GoalRevision);
            }
        }
        finally
        {
            store.ReleaseClear.TrySetResult();
            await host.Application.StopRunsAsync(ct);
            if (replacement is not null)
            {
                await replacement;
            }
        }
    }

    /// <summary>Another revision cannot be cleared by an obsolete assessment.</summary>
    [Fact]
    public static async Task StaleCompletionCannotClearDurableReplacement()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore();
        var host = CreateHost(events, store, clock);
        var session = (await host.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, _goal), ct);
        Assert.True(await store.TryUpdateGoalAsync(session, 1, "newer goal", ct));

        var run = await host.Application.HandleAsync(new SubmitRequestCommand(session, "continue"), ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Application.HandleAsync(new WaitForRunCommand(run), ct));
        Assert.Equal("newer goal", (await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), ct)).DisplayText);
        Assert.Equal("newer goal", (await store.GetAsync(session, ct))?.Goal);
        await host.Application.StopRunsAsync(ct);
    }

    /// <summary>Durable goal text uses the same sanitizer as model and display context.</summary>
    [Fact]
    public static async Task DurableGoalsDoNotRetainCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore();
        var host = CreateHost(events, store, clock);
        var session = (await host.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        const string text = "Inspect api_key=fixture-secret-value";

        await host.Application.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, text), ct);

        var saved = Assert.IsType<SessionCatalogEntry>(await store.GetAsync(session, ct));
        Assert.Equal(new SecretOutputSanitizer().Sanitize(text), saved.Goal);
        Assert.DoesNotContain("fixture-secret-value", saved.Goal, StringComparison.Ordinal);
    }

    /// <summary>Cloning history does not clone pending execution intent.</summary>
    [Fact]
    public static async Task CloneStartsWithoutSourceGoal()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var store = new MemoryStore();
        var host = CreateHost(events, store, clock);
        var source = (await host.Lifecycle.HandleAsync(new CreateNewSessionCommand(), ct)).ActiveSession.SessionId;
        await host.Application.HandleAsync(new SessionGoalCommand(source, SessionGoalAction.Set, _goal), ct);

        var clone = (await host.Lifecycle.HandleAsync(new CloneSessionCommand(), ct)).ActiveSession;
        Assert.Null(clone.Goal);
        Assert.Equal(0, clone.GoalRevision);
        Assert.Null((await host.Application.HandleAsync(new SessionGoalCommand(clone.SessionId, SessionGoalAction.Show), ct)).DisplayText);
        Assert.Equal(_goal, (await store.GetAsync(source, ct))?.Goal);
    }

    private static Host CreateHost(IDomainEventStream events, MemoryStore store, TimeProvider clock, bool failModel = false, Action? workStarted = null)
    {
        var prompts = TestPromptLoader.Instance;
        var sanitizer = new SecretOutputSanitizer();
        var application = new SessionApplication(
            events,
            new CompletionModel { Fail = failModel, WorkStarted = workStarted },
            new ExecutionBudget(new BudgetDimensions(200000, 20, TimeSpan.MaxValue)),
            sanitizer,
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(prompts),
            prompts: prompts,
            outputClock: clock,
            sessionLifecycleStore: store);
        var projections = new InMemoryProjectionStore();
        var lifecycle = new SessionLifecycleApplication(
            Path.GetFullPath("goal-fixture"),
            store,
            new Restorer(),
            application,
            projections,
            events,
            new EvidenceStore(events, sanitizer),
            new UnusedAssembler(),
            new SessionUsageProjection(),
            timeProvider: clock);
        return new Host(application, lifecycle, projections);
    }

    private sealed record Host(SessionApplication Application, SessionLifecycleApplication Lifecycle, InMemoryProjectionStore Projections);

    private sealed class CompletionModel : IModelProvider
    {
        internal bool Fail { get; init; }

        internal Action? WorkStarted { get; init; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (Fail)
            {
                throw new IOException("Interrupted provider");
            }

            WorkStarted?.Invoke();
            Assert.Contains(request.Messages, message => message.SectionId == "session-goal" && message.GetModelVisibleContent().Contains(_goal, StringComparison.Ordinal));
            yield return new ModelChunk { Text = "All requested work is complete.", FinishReason = ModelFinishReason.Stop };
        }
    }

    private sealed class ResumeSurface : IInteractionSurface
    {
        private readonly Queue<string> _inputs;

        internal ResumeSurface(SessionId sessionId, bool startup)
            : this(startup ? ["/quit"] : [$"/resume {sessionId.Value:D}", "/quit"])
        {
        }

        internal ResumeSurface(params string[] inputs)
        {
            _inputs = new(inputs);
        }

        public InteractionSurfaceCapabilities Capabilities { get; } = new();

        internal Func<int, CancellationToken, Task>? BeforeRead { get; set; }

        internal List<PresentationTextSegment> Output { get; } = [];

        internal int ComposerReads { get; private set; }

        public async Task<InteractionInput> ReadComposerAsync(ComposerRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ComposerReads++;
            if (BeforeRead is { } beforeRead)
            {
                await beforeRead(ComposerReads, cancellationToken);
            }

            return new InteractionInput(true, _inputs.Dequeue(), cancellationToken);
        }

        public Task<InteractionSelectionResult> SelectAsync(InteractionSelectionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task PresentAsync(PresentationBatch batch, CancellationToken cancellationToken = default)
        {
            Output.AddRange(batch.Items.OfType<PresentationTextItem>().SelectMany(item => item.Segments));
            return Task.CompletedTask;
        }

        public Task PresentSessionStatusAsync(SessionStatusSnapshot status, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task PresentActivityUntilAsync(InteractionActivity activity, Task operation, CancellationToken cancellationToken = default)
            => operation.WaitAsync(cancellationToken);
    }

    private sealed class Restorer : ISessionRestorer
    {
        public async Task<SessionRestorationResult> RestoreAsync(SessionId sessionId, IProjectionStore projectionStore, CancellationToken cancellationToken = default)
        {
            await projectionStore.ApplyAsync(new SessionCreated(sessionId, DateTimeOffset.UnixEpoch, "saved"), cancellationToken);
            return new SessionRestorationResult { SessionId = sessionId, ReplayedEvents = 1, MigratedEvents = 0, LegacyEvents = 0, IsLegacy = false, Succeeded = true };
        }
    }

    private sealed class UnusedAssembler : IContextAssembler
    {
        public Task<ContextAssemblyResult> AssembleAsync(ContextAssemblyRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ContextInspectionProjection? GetInspection(RunId runId) => null;

        public void InvalidateInspections()
        {
        }
    }

    private sealed class MemoryStore : ISessionLifecycleStore
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<SessionId, SessionCatalogEntry> _entries = [];

        internal bool FailWrites { get; set; }

        internal InvalidOperationException? WriteFailure { get; set; }

        internal bool HoldClear { get; init; }

        internal TaskCompletionSource ClearEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReleaseClear { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SessionCatalogEntry> CreateAsync(SessionCatalogEntry entry, SessionDurableUsage usage, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _entries.Add(entry.SessionId, entry);
                return Task.FromResult(entry);
            }
        }

        public Task<SessionCatalogEntry?> GetAsync(SessionId sessionId, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                return Task.FromResult(_entries.GetValueOrDefault(sessionId));
            }
        }

        public Task<SessionCatalogEntry> CheckpointAsync(SessionCatalogEntry entry, SessionDurableUsage usage, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                var current = _entries[entry.SessionId];
                var saved = entry with { Goal = current.Goal, GoalRevision = current.GoalRevision };
                _entries[entry.SessionId] = saved;
                return Task.FromResult(saved);
            }
        }

        public async Task<bool> TryUpdateGoalAsync(SessionId sessionId, long expectedRevision, string? goal, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (goal is null && HoldClear)
            {
                ClearEntered.TrySetResult();
                await ReleaseClear.Task.WaitAsync(cancellationToken);
            }

            lock (_gate)
            {
                if (WriteFailure is { } failure)
                {
                    throw failure;
                }

                if (FailWrites)
                {
                    throw new IOException("Goal write failed");
                }

                if (!_entries.TryGetValue(sessionId, out var current) || current.GoalRevision != expectedRevision)
                {
                    return false;
                }

                _entries[sessionId] = current with { Goal = goal, GoalRevision = expectedRevision + 1 };
                return true;
            }
        }

        public Task<SessionDurableUsage> GetUsageAsync(SessionId sessionId, CancellationToken cancellationToken = default) => Task.FromResult(new SessionDurableUsage(0, 0, false, false, false));

        public Task<IReadOnlyList<SessionCatalogEntry>> ListAsync(string repositoryIdentity, int maximumCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SessionCatalogEntry> CloneAsync(SessionId sourceSessionId, SessionCatalogEntry destination, SessionDurableUsage usage, CancellationToken cancellationToken = default) => CreateAsync(destination, usage, cancellationToken);
    }
}
