namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Xunit;

/// <summary>Verifies semantic freshness is established before a model run is admitted.</summary>
public static class SessionApplicationSemanticAdmissionTests
{
    private const int NonBudgetTestTokenLimit = 10_000;

    /// <summary>A pending freshness check precedes run budget, registration, and durable activity.</summary>
    [Fact]
    public static async Task HandleAsync_PendingSemanticRefresh_WaitsBeforeRunAdmission()
    {
        await using var events = new DomainEventStream();
        var observedEvents = new ConcurrentBag<IDomainEvent>();
        await using var subscription = events.Subscribe((domainEvent, _) =>
        {
            observedEvents.Add(domainEvent);
            return Task.CompletedTask;
        });
        var refresh = new BlockingSemanticRefreshCoordinator();
        var yoloMode = new SessionYoloMode();
        var budgetFactoryCalls = 0;
        var application = new SessionApplication(
            events,
            new FakeModelProvider(new ScriptedSession()),
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            budgetFactory: () =>
            {
                Interlocked.Increment(ref budgetFactoryCalls);
                return new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue));
            },
            semanticRefreshCoordinator: refresh,
            yoloMode: yoloMode);
        var sessionId = await application.HandleAsync(new CreateSessionCommand("semantic admission"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var submission = application.HandleAsync(
            new SubmitRequestCommand(sessionId, "inspect the repository"),
            cancellation.Token);
        await refresh.Entered.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(submission.IsCompleted);
        Assert.False(yoloMode.TryToggle());
        Assert.False(yoloMode.TrySetEnabled(true));
        Assert.False(application.HasActiveWork);
        Assert.Equal(0, Volatile.Read(ref budgetFactoryCalls));
        Assert.Equal(sessionId, refresh.SessionId);
        Assert.Equal(SemanticRefreshReason.UserAdmission, refresh.Reason);
        Assert.DoesNotContain(observedEvents, item => item is TaskIntentRecorded);
        Assert.DoesNotContain(observedEvents, item => item is AcceptanceCriteriaRecorded);

        await cancellation.CancelAsync();
#pragma warning disable VSTHRD003 // This is the submission task intentionally started above the admission gate.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => submission);
#pragma warning restore VSTHRD003
        Assert.True(yoloMode.TryToggle());
        Assert.True(yoloMode.IsEnabled);
        Assert.False(application.HasActiveWork);
        Assert.Equal(0, Volatile.Read(ref budgetFactoryCalls));
    }

    /// <summary>A freshness failure rejects submission without allocating run-owned resources.</summary>
    [Fact]
    public static async Task HandleAsync_FailedSemanticRefresh_RejectsRunAdmission()
    {
        await using var events = new DomainEventStream();
        var observedEvents = new ConcurrentBag<IDomainEvent>();
        await using var subscription = events.Subscribe((domainEvent, _) =>
        {
            observedEvents.Add(domainEvent);
            return Task.CompletedTask;
        });
        var refresh = new FailingSemanticRefreshCoordinator();
        var yoloMode = new SessionYoloMode();
        var budgetFactoryCalls = 0;
        var application = new SessionApplication(
            events,
            new FakeModelProvider(new ScriptedSession()),
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            budgetFactory: () =>
            {
                Interlocked.Increment(ref budgetFactoryCalls);
                return new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue));
            },
            semanticRefreshCoordinator: refresh,
            yoloMode: yoloMode);
        var sessionId = await application.HandleAsync(new CreateSessionCommand("semantic admission"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            application.HandleAsync(new SubmitRequestCommand(sessionId, "inspect the repository")));

        Assert.Equal("Semantic refresh failed.", exception.Message);
        Assert.True(yoloMode.TryToggle());
        Assert.False(application.HasActiveWork);
        Assert.Equal(0, Volatile.Read(ref budgetFactoryCalls));
        Assert.DoesNotContain(observedEvents, item => item is TaskIntentRecorded);
        Assert.DoesNotContain(observedEvents, item => item is AcceptanceCriteriaRecorded);
    }

    /// <summary>Semantic publication can advance the source generation while the owning run remains active.</summary>
    [Fact]
    public static async Task PublishAsync_ActiveRun_PublishesBeforeTerminalState()
    {
        await using var events = new DomainEventStream();
        var provider = new BlockingModelProvider();
        var application = new SessionApplication(
            events,
            provider,
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance);
        var sessionId = await application.HandleAsync(new CreateSessionCommand("semantic publication"));
        var runId = await application.HandleAsync(
            new SubmitRequestCommand(sessionId, "inspect the repository"));
        await provider.Entered.WaitAsync(TestContext.Current.CancellationToken);

        var published = false;
        var publication = application.PublishAsync(
            sessionId,
            default,
            _ =>
            {
                published = true;
                return Task.FromResult(true);
            });

        Assert.True(await publication);
        Assert.True(published);
        Assert.True(application.HasActiveWork);
        provider.Release();
        Assert.True(await application.HandleAsync(new WaitForRunCommand(runId)));
        Assert.True(await publication);
        Assert.True(published);
    }

    /// <summary>A publication through one alias can advance while another alias has an active run.</summary>
    [Fact]
    public static async Task PublishAsync_SharedWorkspaceAlias_PublishesDuringActiveRun()
    {
        await using var events = new DomainEventStream();
        var provider = new BlockingModelProvider();
        var refresh = new WorkspaceSemanticRefreshCoordinator();
        var application = new SessionApplication(
            events,
            provider,
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            semanticRefreshCoordinator: refresh);
        var firstSessionId = await application.HandleAsync(new CreateSessionCommand("first alias"));
        var secondSessionId = await application.HandleAsync(new CreateSessionCommand("second alias"));
        var workspaceId = WorkspaceId.New();
        refresh.SetWorkspace(firstSessionId, workspaceId);
        refresh.SetWorkspace(secondSessionId, workspaceId);

        var runId = await application.HandleAsync(
            new SubmitRequestCommand(firstSessionId, "inspect the repository"));
        await provider.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var published = false;
        var publication = application.PublishAsync(
            secondSessionId,
            workspaceId,
            _ =>
            {
                published = true;
                return Task.FromResult(true);
            });

        Assert.True(await publication);
        Assert.True(published);
        Assert.True(application.HasActiveWork);
        provider.Release();
        Assert.True(await application.HandleAsync(new WaitForRunCommand(runId)));
        Assert.True(await publication);
        Assert.True(published);
    }

    /// <summary>Workspace aliases share publication exclusion while unrelated workspaces proceed.</summary>
    [Fact]
    public static async Task HandleAsync_WorkspacePublication_BlocksAliasButNotUnrelatedWorkspace()
    {
        await using var events = new DomainEventStream();
        var refresh = new WorkspaceSemanticRefreshCoordinator();
        var budgetFactoryCalls = 0;
        var application = new SessionApplication(
            events,
            new FakeModelProvider(new ScriptedSession
            {
                Turns =
                [
                    new ScriptedTurn { Text = "unrelated complete" },
                    new ScriptedTurn { Text = "alias complete" },
                ],
            }),
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            budgetFactory: () =>
            {
                Interlocked.Increment(ref budgetFactoryCalls);
                return new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue));
            },
            semanticRefreshCoordinator: refresh);
        var publisherSessionId = await application.HandleAsync(new CreateSessionCommand("publisher alias"));
        var aliasSessionId = await application.HandleAsync(new CreateSessionCommand("admission alias"));
        var unrelatedSessionId = await application.HandleAsync(new CreateSessionCommand("unrelated"));
        var sharedWorkspaceId = WorkspaceId.New();
        var unrelatedWorkspaceId = WorkspaceId.New();
        refresh.SetWorkspace(publisherSessionId, sharedWorkspaceId);
        refresh.SetWorkspace(aliasSessionId, sharedWorkspaceId);
        refresh.SetWorkspace(unrelatedSessionId, unrelatedWorkspaceId);
        var publicationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var publication = application.PublishAsync(
            publisherSessionId,
            sharedWorkspaceId,
            async cancellationToken =>
            {
                publicationEntered.TrySetResult();
#pragma warning disable VSTHRD003 // Test-controlled publication is intentionally released by this test.
                await releasePublication.Task.WaitAsync(cancellationToken);
#pragma warning restore VSTHRD003
                return true;
            });
        await publicationEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

        var aliasSubmission = application.HandleAsync(
            new SubmitRequestCommand(aliasSessionId, "alias request"));
        await refresh.WaitForEnsureAsync(aliasSessionId).WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(aliasSubmission.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref budgetFactoryCalls));

        // Admit an unrelated workspace while the shared-workspace alias remains blocked.
        var unrelatedRunId = await application.HandleAsync(
            new SubmitRequestCommand(unrelatedSessionId, "unrelated request"));
        Assert.Equal(1, Volatile.Read(ref budgetFactoryCalls));
        Assert.False(aliasSubmission.IsCompleted);

        // Release publication before checking that the waiting alias allocates its run.
        releasePublication.TrySetResult();
#pragma warning disable VSTHRD003 // Both tasks were deliberately started above to exercise workspace exclusion.
        Assert.True(await publication);
        var aliasRunId = await aliasSubmission;
#pragma warning restore VSTHRD003
        Assert.Equal(2, Volatile.Read(ref budgetFactoryCalls));
        Assert.True(await application.HandleAsync(new WaitForRunCommand(unrelatedRunId)));
        Assert.True(await application.HandleAsync(new WaitForRunCommand(aliasRunId)));
    }

    /// <summary>Default-workspace publication does not couple otherwise unrelated sessions.</summary>
    [Fact]
    public static async Task HandleAsync_DefaultWorkspacePublication_DoesNotBlockDifferentSession()
    {
        await using var events = new DomainEventStream();
        var refresh = new WorkspaceSemanticRefreshCoordinator();
        var budgetFactoryCalls = 0;
        var application = new SessionApplication(
            events,
            new FakeModelProvider(new ScriptedSession
            {
                Turns = [new ScriptedTurn { Text = "complete" }],
            }),
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            budgetFactory: () =>
            {
                Interlocked.Increment(ref budgetFactoryCalls);
                return new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue));
            },
            semanticRefreshCoordinator: refresh);
        var publisherSessionId = await application.HandleAsync(new CreateSessionCommand("unbound publisher"));
        var unrelatedSessionId = await application.HandleAsync(new CreateSessionCommand("unbound unrelated"));
        var publicationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var publication = application.PublishAsync(
            publisherSessionId,
            default,
            async cancellationToken =>
            {
                publicationEntered.TrySetResult();
#pragma warning disable VSTHRD003 // Test-controlled publication is intentionally released by this test.
                await releasePublication.Task.WaitAsync(cancellationToken);
#pragma warning restore VSTHRD003
                return true;
            });
        await publicationEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

        var runId = await application.HandleAsync(
            new SubmitRequestCommand(unrelatedSessionId, "unrelated request"));

        Assert.Equal(1, Volatile.Read(ref budgetFactoryCalls));
        releasePublication.TrySetResult();
        Assert.True(await publication);
        Assert.True(await application.HandleAsync(new WaitForRunCommand(runId)));
    }

    /// <summary>A change crossing admission and publication forces a freshness retry before allocation.</summary>
    [Fact]
    public static async Task HandleAsync_ChangeCrossingAdmissionGate_RechecksFreshnessBeforeRunAllocation()
    {
        await using var events = new DomainEventStream();
        var refresh = new RacingSemanticRefreshCoordinator();
        var publicationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var budgetFactoryCalls = 0;
        var application = new SessionApplication(
            events,
            new FakeModelProvider(new ScriptedSession
            {
                Turns = [new ScriptedTurn { Text = "complete" }],
            }),
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            budgetFactory: () =>
            {
                Interlocked.Increment(ref budgetFactoryCalls);
                return new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue));
            },
            semanticRefreshCoordinator: refresh);
        var sessionId = await application.HandleAsync(new CreateSessionCommand("semantic race"));
        var publication = application.PublishAsync(
            sessionId,
            refresh.WorkspaceId,
            async cancellationToken =>
            {
                publicationEntered.TrySetResult();
#pragma warning disable VSTHRD003 // Test-controlled publication is intentionally released by this test.
                await releasePublication.Task.WaitAsync(cancellationToken);
#pragma warning restore VSTHRD003
                return true;
            });
        await publicationEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

        var submission = application.HandleAsync(
            new SubmitRequestCommand(sessionId, "inspect the repository"));
        await refresh.FirstEnsure.WaitAsync(TestContext.Current.CancellationToken);

        // Change the workspace binding after freshness was checked but before publication releases admission.
        refresh.MarkDirty();
        releasePublication.TrySetResult();

#pragma warning disable VSTHRD003 // Both tasks were deliberately started above to exercise the crossing window.
        Assert.True(await publication);
        var runId = await submission;
#pragma warning restore VSTHRD003
        Assert.Equal(2, refresh.EnsureCount);
        Assert.Equal(1, Volatile.Read(ref budgetFactoryCalls));
        Assert.True(await application.HandleAsync(new WaitForRunCommand(runId)));
    }

    /// <summary>Terminal publication cannot release mode freezing before final evidence cleanup.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public static async Task YoloLeaseSurvivesTerminalPublicationUntilFinalCleanup(bool cancel, bool fail)
    {
        // Pause model work and evidence release independently of terminal publication.
        var token = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var mode = new SessionYoloMode();
        var provider = new BlockingModelProvider { Fail = fail };
        var evidence = new CleanupEvidenceStore();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = events.Subscribe((item, _) =>
        {
            if (item is RunCompleted)
            {
                completed.TrySetResult();
            }

            return Task.CompletedTask;
        });
        var application = new SessionApplication(
            events,
            provider,
            new ExecutionBudget(new BudgetDimensions(NonBudgetTestTokenLimit, 10, TimeSpan.MaxValue)),
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            evidenceStore: evidence,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            yoloMode: mode);
        var session = await application.HandleAsync(new CreateSessionCommand("yolo lifetime"), token);
        var run = await application.HandleAsync(new SubmitRequestCommand(session, "inspect"), token);
        await provider.Entered.WaitAsync(token);
        Assert.False(mode.TryToggle());

        // Cancellation requests cannot release a lease while run-owned effects remain.
        if (cancel)
        {
            await application.HandleAsync(new CancelRunCommand(session, run), token);
        }
        else
        {
            provider.Release();
        }

        try
        {
            await evidence.Entered.Task.WaitAsync(token);
            await completed.Task.WaitAsync(token);
            Assert.False(mode.TryToggle());
            Assert.True(application.HasActiveWork);
        }
        finally
        {
            evidence.Release.TrySetResult();
        }

        // Every terminal outcome unfreezes changes only after completion waiters settle.
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => application.HandleAsync(new WaitForRunCommand(run), token));
        }
        else if (fail)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => application.HandleAsync(new WaitForRunCommand(run), token));
        }
        else
        {
            Assert.True(await application.HandleAsync(new WaitForRunCommand(run), token));
        }

        Assert.True(mode.TryToggle());
        Assert.True(mode.IsEnabled);
    }

    private sealed class CleanupEvidenceStore : IEvidenceStore
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task AddAsync(Evidence evidence, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AddBatchAsync(IReadOnlyList<Evidence> evidence, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> TryAddBatchAsync(IReadOnlyList<Evidence> evidence, Func<bool> tryCommit, CancellationToken cancellationToken = default) => Task.FromResult(tryCommit());

        public IReadOnlyList<Evidence> Snapshot(SessionId sessionId) => [];

        public IReadOnlyList<Evidence> SnapshotForRun(SessionId sessionId, RunId runId, bool includeRunNeutral = true) => [];

        public void CopySession(SessionId sourceSessionId, SessionId destinationSessionId)
        {
            // No resident evidence is needed to exercise cleanup ownership.
        }

        public void QueueInvalidation(SessionId sessionId, string key, string reason)
        {
            // The fixture has no resident evidence to invalidate.
        }

        public Task<int> ApplyInvalidationsAsync(SessionId sessionId, CancellationToken cancellationToken = default) => Task.FromResult(0);

        public async Task ReleaseRunAsync(SessionId sessionId, RunId runId, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
    }

    private sealed class BlockingSemanticRefreshCoordinator : ISemanticRefreshCoordinator
    {
        private readonly TaskCompletionSource<SemanticRefreshResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets a signal that freshness admission was entered.</summary>
#pragma warning disable VSTHRD003 // Fixture-owned refresh-entry signal.
        public Task Entered => _entered.Task;
#pragma warning restore VSTHRD003

        /// <summary>Gets the observed refresh reason.</summary>
        public SemanticRefreshReason? Reason { get; private set; }

        /// <summary>Gets the observed session identity.</summary>
        public SessionId SessionId { get; private set; }

        /// <inheritdoc />
        public bool IsCurrent(SessionId sessionId)
        {
            return true;
        }

        /// <inheritdoc />
        public bool TryGetWorkspaceId(SessionId sessionId, out WorkspaceId workspaceId)
        {
            workspaceId = default;
            return false;
        }

        /// <inheritdoc />
        public bool TryAdmitCurrent(
            SessionId sessionId,
            WorkspaceId expectedWorkspaceId,
            Func<bool> admit)
        {
            ArgumentNullException.ThrowIfNull(admit);
            return expectedWorkspaceId == default && admit();
        }

        /// <inheritdoc />
        public Task BindAsync(
            SemanticLoadRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task UnbindAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public ValueTask ObserveChangeAsync(
            SemanticFileChange change,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc />
        public async Task<SemanticRefreshResult> EnsureCurrentAsync(
            SessionId sessionId,
            SemanticRefreshReason reason,
            CancellationToken cancellationToken = default)
        {
            SessionId = sessionId;
            Reason = reason;
            _entered.TrySetResult();
            return await _completion.Task.WaitAsync(cancellationToken);
        }

        /// <inheritdoc />
        public Task<SemanticRefreshResult> ForceRefreshAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<SemanticRefreshResult>(
                new InvalidOperationException("Force refresh was not expected."));
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingSemanticRefreshCoordinator : ISemanticRefreshCoordinator
    {
        /// <inheritdoc />
        public bool IsCurrent(SessionId sessionId)
        {
            return true;
        }

        /// <inheritdoc />
        public bool TryGetWorkspaceId(SessionId sessionId, out WorkspaceId workspaceId)
        {
            workspaceId = default;
            return false;
        }

        /// <inheritdoc />
        public bool TryAdmitCurrent(
            SessionId sessionId,
            WorkspaceId expectedWorkspaceId,
            Func<bool> admit)
        {
            ArgumentNullException.ThrowIfNull(admit);
            return expectedWorkspaceId == default && admit();
        }

        /// <inheritdoc />
        public Task BindAsync(
            SemanticLoadRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task UnbindAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public ValueTask ObserveChangeAsync(
            SemanticFileChange change,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc />
        public Task<SemanticRefreshResult> EnsureCurrentAsync(
            SessionId sessionId,
            SemanticRefreshReason reason,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<SemanticRefreshResult>(
                new InvalidOperationException("Semantic refresh failed."));
        }

        /// <inheritdoc />
        public Task<SemanticRefreshResult> ForceRefreshAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<SemanticRefreshResult>(
                new InvalidOperationException("Force refresh was not expected."));
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RacingSemanticRefreshCoordinator : ISemanticRefreshCoordinator
    {
        private readonly TaskCompletionSource _firstEnsure =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly WorkspaceId _initialWorkspaceId = WorkspaceId.New();
        private readonly WorkspaceId _replacementWorkspaceId = WorkspaceId.New();
        private int _bindingVersion;
        private int _ensureCount;
        private int _isCurrent = 1;

        /// <summary>Gets how many freshness attempts admission made.</summary>
        public int EnsureCount => Volatile.Read(ref _ensureCount);

        /// <summary>Gets a signal that the first freshness attempt completed.</summary>
#pragma warning disable VSTHRD003 // Fixture-owned first refresh-attempt signal.
        public Task FirstEnsure => _firstEnsure.Task;
#pragma warning restore VSTHRD003

        /// <summary>Gets the workspace used by the crossing publication.</summary>
        public WorkspaceId WorkspaceId => _initialWorkspaceId;

        /// <inheritdoc />
        public bool IsCurrent(SessionId sessionId)
        {
            return Volatile.Read(ref _isCurrent) != 0;
        }

        /// <inheritdoc />
        public bool TryGetWorkspaceId(SessionId sessionId, out WorkspaceId workspaceId)
        {
            workspaceId = GetCurrentWorkspaceId();
            return true;
        }

        /// <inheritdoc />
        public bool TryAdmitCurrent(
            SessionId sessionId,
            WorkspaceId expectedWorkspaceId,
            Func<bool> admit)
        {
            ArgumentNullException.ThrowIfNull(admit);
            return expectedWorkspaceId == GetCurrentWorkspaceId()
                && IsCurrent(sessionId)
                && admit();
        }

        /// <inheritdoc />
        public Task BindAsync(
            SemanticLoadRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task UnbindAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public ValueTask ObserveChangeAsync(
            SemanticFileChange change,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc />
        public Task<SemanticRefreshResult> EnsureCurrentAsync(
            SessionId sessionId,
            SemanticRefreshReason reason,
            CancellationToken cancellationToken = default)
        {
            var workspaceId = GetCurrentWorkspaceId();
            var ensureCount = Interlocked.Increment(ref _ensureCount);
            if (ensureCount == 1)
            {
                _firstEnsure.TrySetResult();
            }
            else
            {
                Volatile.Write(ref _isCurrent, 1);
            }

            return Task.FromResult(new SemanticRefreshResult(
                SemanticRefreshId.New(),
                workspaceId,
                reason,
                SemanticRefreshMode.Incremental,
                0,
                ensureCount,
                ensureCount,
                SemanticConfidenceLevel.FullSemantic,
                TimeSpan.Zero,
                WasRefreshed: ensureCount > 1));
        }

        /// <inheritdoc />
        public Task<SemanticRefreshResult> ForceRefreshAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<SemanticRefreshResult>(
                new InvalidOperationException("Force refresh was not expected."));
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        /// <summary>Marks semantic state dirty in the freshness/publication crossing window.</summary>
        public void MarkDirty()
        {
            Volatile.Write(ref _bindingVersion, 1);
            Volatile.Write(ref _isCurrent, 0);
        }

        private WorkspaceId GetCurrentWorkspaceId()
        {
            return Volatile.Read(ref _bindingVersion) == 0
                ? _initialWorkspaceId
                : _replacementWorkspaceId;
        }
    }

    private sealed class WorkspaceSemanticRefreshCoordinator : ISemanticRefreshCoordinator
    {
        private readonly ConcurrentDictionary<SessionId, TaskCompletionSource> _ensureSignals = new();
        private readonly ConcurrentDictionary<SessionId, WorkspaceId> _workspaces = new();
        private int _ensureCount;

        public int EnsureCount => Volatile.Read(ref _ensureCount);

        /// <inheritdoc />
        public bool IsCurrent(SessionId sessionId)
        {
            return true;
        }

        /// <inheritdoc />
        public bool TryGetWorkspaceId(SessionId sessionId, out WorkspaceId workspaceId)
        {
            return _workspaces.TryGetValue(sessionId, out workspaceId);
        }

        /// <inheritdoc />
        public bool TryAdmitCurrent(
            SessionId sessionId,
            WorkspaceId expectedWorkspaceId,
            Func<bool> admit)
        {
            ArgumentNullException.ThrowIfNull(admit);
            var isBound = _workspaces.TryGetValue(sessionId, out var workspaceId);
            return (isBound
                    ? workspaceId == expectedWorkspaceId
                    : expectedWorkspaceId == default)
                && admit();
        }

        /// <inheritdoc />
        public Task BindAsync(
            SemanticLoadRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task UnbindAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            _workspaces.TryRemove(sessionId, out _);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public ValueTask ObserveChangeAsync(
            SemanticFileChange change,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc />
        public Task<SemanticRefreshResult> EnsureCurrentAsync(
            SessionId sessionId,
            SemanticRefreshReason reason,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _ensureCount);
            _workspaces.TryGetValue(sessionId, out var workspaceId);
            _ensureSignals.GetOrAdd(
                sessionId,
                static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .TrySetResult();
            return Task.FromResult(new SemanticRefreshResult(
                SemanticRefreshId.New(),
                workspaceId,
                reason,
                SemanticRefreshMode.Incremental,
                0,
                0,
                0,
                SemanticConfidenceLevel.FullSemantic,
                TimeSpan.Zero,
                WasRefreshed: false));
        }

        /// <inheritdoc />
        public Task<SemanticRefreshResult> ForceRefreshAsync(
            SessionId sessionId,
            CancellationToken cancellationToken = default)
        {
            return EnsureCurrentAsync(sessionId, SemanticRefreshReason.Manual, cancellationToken);
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        /// <summary>Binds one test session alias to a workspace.</summary>
        public void SetWorkspace(SessionId sessionId, WorkspaceId workspaceId)
        {
            _workspaces[sessionId] = workspaceId;
        }

        /// <summary>Gets a signal completed when freshness is checked for a session.</summary>
        public Task WaitForEnsureAsync(SessionId sessionId)
        {
            return _ensureSignals.GetOrAdd(
                sessionId,
                static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .Task;
        }
    }

    private sealed class BlockingModelProvider : IModelProvider
    {
        public bool Fail { get; init; }

        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets a signal that the model request was entered.</summary>
#pragma warning disable VSTHRD003 // Fixture-owned model-entry signal.
        public Task Entered => _entered.Task;
#pragma warning restore VSTHRD003

        /// <summary>Allows the blocked model request to complete.</summary>
        public void Release()
        {
            _release.TrySetResult();
        }

        /// <inheritdoc />
        public IAsyncEnumerable<ModelChunk> StreamAsync(
            ModelStreamRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            return StreamCoreAsync();

            async IAsyncEnumerable<ModelChunk> StreamCoreAsync()
            {
                _entered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
                if (Fail)
                {
                    throw new InvalidOperationException("Model failed.");
                }

                yield return new ModelChunk { Text = "complete" };
            }
        }
    }
}
