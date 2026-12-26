namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

/// <summary>Tests automatic memory validation, queue ownership, accounting, and worker shutdown.</summary>
public sealed partial class AutomaticMemoryWorkerTests
{
    /// <summary>Checks that responses use an exact JSON shape and only supported retained memory kinds.</summary>
    [Fact]
    public void Response_requires_an_exact_shape_and_supported_kind()
    {
        // Arrange
        var snapshot = Snapshot();
        var sanitizer = new TestSanitizer();

        // Act and assert: discard is a separate shape, not a partial retained result.
        Assert.Null(AutomaticMemoryResponse.Parse(snapshot, "{\"retain\":false}", "v1", sanitizer));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryResponse.Parse(snapshot, "{\"retain\":false,\"summary\":\"ignored\"}", "v1", sanitizer));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryResponse.Parse(snapshot, "{\"retain\":false,\"retain\":true}", "v1", sanitizer));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryResponse.Parse(snapshot, "{\"retain\":true,\"extra\":0}", "v1", sanitizer));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryResponse.Parse(snapshot, Retained("unspecified"), "v1", sanitizer));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryResponse.Parse(snapshot, Retained("decision", "unsafe"), "v1", sanitizer));
        Assert.Throws<ArgumentException>(() => AutomaticMemoryResponse.Parse(snapshot, Retained("decision", concepts: ["not valid"]), "v1", sanitizer));
        foreach (var kind in new[] { "decision", "constraint", "finding", "requirement", "convention" })
        {
            var result = AutomaticMemoryResponse.Parse(snapshot, Retained(kind, concepts: ["Memory", "memory"]), "v1", sanitizer);
            Assert.NotNull(result);
            Assert.Equal(kind, result.Kind.ToString().ToLowerInvariant());
            Assert.Equal(["memory"], result.Concepts);
            Assert.Equal("v1", result.PromptVersion);
        }
    }

    /// <summary>Checks that summary vectors represent complete input and are finite vectors of unit length.</summary>
    [Fact]
    public void Embedding_requires_complete_input_and_a_finite_unit_vector()
    {
        // Arrange
        var options = new AutomaticMemoryOptions { MaximumSummaryTokens = 20 };
        var model = new TextEmbeddingModelDescriptor("space", 1, 256);
        var valid = new TextEmbeddingResult(new float[] { 1 }, 20, false);

        // Act and assert
        AutomaticMemoryRequest.ValidateEmbedding(options, model, valid);
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryRequest.ValidateEmbedding(options, model, valid with { WasTruncated = true }));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryRequest.ValidateEmbedding(options, model, valid with { InputTokenCount = 21 }));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryRequest.ValidateEmbedding(options, model, valid with { Vector = new float[] { float.NaN } }));
        Assert.Throws<InvalidDataException>(() => AutomaticMemoryRequest.ValidateEmbedding(options, model, valid with { Vector = new float[] { 0 } }));
    }

    /// <summary>Checks that admission captures the store and accounts background usage without changing foreground status.</summary>
    [Fact]
    public async Task Worker_captures_store_and_accounts_usage_without_replacing_foreground_status()
    {
        // Arrange: block the asynchronous notice to force the duplicate append to run second.
        var token = TestContext.Current.CancellationToken;
        var model = new TestModel();
        var store = new TestStore();
        var otherStore = new TestStore();
        var activeStore = store;
        var snapshot = Snapshot();
        var usage = new SessionUsageProjection();
        var foreground = new AgentRequestStatus(snapshot.Profile.ProfileId, ReasoningLevel.None, 42, 4096, 0);
        usage.ObserveRequest(snapshot.SessionId, RunId.New(), foreground);
        var notified = new TaskCompletionSource<AutomaticTurnSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notices = 0;
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings(),
            _ => activeStore,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "loaded extraction prompt",
            "v1",
            usage,
            async (summary, cancellationToken) =>
            {
                Interlocked.Increment(ref notices);
                notified.TrySetResult(summary);
                await releaseNotice.Task.WaitAsync(cancellationToken);
            },
            new TestClock());

        var activities = new List<AutomaticMemoryActivity>();
        worker.ActivityChanged += activities.Add;

        // Act: the physical store is frozen before the route changes.
        AutomaticTurnSummary result;
        try
        {
            Assert.True(worker.TryEnqueue(snapshot));
            activeStore = otherStore;
            result = await notified.Task.WaitAsync(token);
            activeStore = store;
            Assert.True(worker.TryEnqueue(snapshot));
        }
        finally
        {
            releaseNotice.TrySetResult();
        }

        // Join both requests, including the duplicate notification decision, before taking snapshots.
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert: persistence precedes notification, and duplicates do not notify.
        Assert.Single(store.Summaries);
        Assert.Empty(otherStore.Summaries);
        var started = new AutomaticMemoryActivity(snapshot.SessionId, snapshot.RepositoryIdentity, true);
        var ended = started with { Evaluating = false };
        Assert.Equal([started, ended, ended with { RecordedKind = result.Kind }, started, ended], activities);
        Assert.Equal(snapshot.RepositoryIdentity, result.RepositoryIdentity);
        Assert.Equal(snapshot.CompletedUtc, result.CompletedUtc);
        Assert.Equal("space", store.Model?.SpaceId);
        Assert.Equal(1, Volatile.Read(ref notices));
        Assert.Same(foreground, usage.GetRequestStatus(snapshot.SessionId));
        Assert.Equal(20, usage.GetSnapshot(snapshot.SessionId).InputTokens);
        Assert.All(model.Requests, request =>
        {
            Assert.Empty(request.Tools);
            Assert.Equal(WorkloadClass.Summary, request.WorkloadClass);
            Assert.False(request.IncludeReasoningText);
            Assert.Equal(snapshot.Profile.ProfileId, request.ResolvedProfileId);
            Assert.Equal("loaded extraction prompt", request.Messages[0].Content[0].Content);
        });
    }

    /// <summary>Checks that session completion captures memory before completion and shutdown waiters can finish.</summary>
    [Fact]
    public async Task Session_captures_memory_before_releasing_completion_and_shutdown_waiters()
    {
        // Arrange: hold terminal publication until both completion and shutdown can join the run.
        var token = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream(timeProvider: new TestClock());
        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTerminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = events.Subscribe(async (value, cancellationToken) =>
        {
            if (value is RunCompleted)
            {
                terminal.TrySetResult();
                await releaseTerminal.Task.WaitAsync(cancellationToken);
            }
        });
        var store = new TestStore();
        Task<bool>? completion = null;
        SessionApplication? application = null;
        var capturedWhileActive = false;
        var capturedBeforeCompletion = false;
        await using var worker = new AutomaticMemoryWorker(
            new TestModel(),
            new TestEmbeddings(),
            _ =>
            {
                capturedWhileActive = application?.HasActiveWork == true;
                capturedBeforeCompletion = completion is { IsCompleted: false };
                return store;
            },
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            clock: new TestClock());
        var registry = new ToolRegistry([]);
        var sanitizer = new TestSanitizer();
        var pipeline = new ToolInvocationPipeline(registry, new DefaultPolicyEngine(), new DenyApprovalPolicy(), events, sanitizer, NullLogger<ToolInvocationPipeline>.Instance);
        application = new SessionApplication(
            events,
            new TestModel(),
            new ExecutionBudget(new BudgetDimensions(100_000, 10, TimeSpan.Zero)),
            sanitizer,
            NullLogger<SessionApplication>.Instance,
            pipeline,
            (_, _) => Task.FromResult(new ToolInvocationContext
            {
                RepositoryPath = Path.GetFullPath("."),
                RequestedBy = "automatic-memory-test",
                TrustLevel = RepositoryTrustLevel.TrustedMutation,
            }),
            activeTurnCompactionProfile: Snapshot().Profile,
            correctiveMessages: new CorrectiveMessageFactory(TestSessionPrompts.Instance),
            prompts: TestSessionPrompts.Instance,
            repositoryMemoryOptions: new TestMemoryOptions(),
            outputClock: new TestClock(),
            automaticMemoryWorker: worker);
        var session = await application.HandleAsync(new CreateSessionCommand("capture"), token);
        Task shutdown;
        try
        {
            var run = await application.HandleAsync(new SubmitRequestCommand(session, "Record this decision."), token);
            await terminal.Task.WaitAsync(token);
            completion = application.HandleAsync(new WaitForRunCommand(run), token);

            // Act: shutdown also joins completion, but must not stop admission before source capture.
            shutdown = application.StopRunsAsync(token);
        }
        finally
        {
            releaseTerminal.TrySetResult();
        }

        // Join both waiters after allowing terminal publication to finish.
        Assert.True(await completion.WaitAsync(token));
        await shutdown.WaitAsync(token);

        // Assert: capture precedes both joins and graceful shutdown drains the admitted request.
        Assert.True(capturedWhileActive);
        Assert.True(capturedBeforeCompletion);
        Assert.Single(store.Summaries);
    }

    /// <summary>Checks that usage accounting completes once when a request produces no stored summary.</summary>
    /// <param name="failure">The outcome: 0 discards, 1 returns invalid text, 2 fails embedding, and 3 fails the provider.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Request_accounting_completes_without_a_retained_summary(int failure)
    {
        // Arrange: each branch ends without a stored summary, after a model request was attempted.
        var token = TestContext.Current.CancellationToken;
        var snapshot = Snapshot();
        var model = new TestModel { FailAfterResponse = failure == 3 };
        model.Responses.Enqueue(
        [
            new ModelChunk { Usage = failure == 3 ? null : new ModelUsage(4, 2) },
            new ModelChunk
            {
                Text = failure == 0 ? "{\"retain\":false}" : failure == 1 ? "invalid" : Retained("decision"),
                FinishReason = ModelFinishReason.Stop,
                Usage = failure == 3 ? null : new ModelUsage(10, 5),
            },
        ]);
        var store = new TestStore();
        var usage = new SessionUsageProjection();
        var foreground = new AgentRequestStatus(snapshot.Profile.ProfileId, ReasoningLevel.None, 42, 4096, 0);
        usage.ObserveRequest(snapshot.SessionId, RunId.New(), foreground);
        var checkpoints = new List<SessionDurableUsage>();
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings { Fail = failure == 2 },
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            usage,
            clock: new TestClock(),
            requestCompleted: (source, requestId, requestUsage, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Assert.Equal(snapshot.SessionId, source.SessionId);
                Assert.Equal(snapshot.RepositoryIdentity, source.RepositoryIdentity);
                Assert.False(usage.GetDurableSnapshot(source.SessionId).HasObservation);
                if (requestUsage is null)
                {
                    usage.ObserveMissing(source.SessionId, requestId);
                }
                else
                {
                    usage.Observe(source.SessionId, requestId, requestUsage);
                }

                checkpoints.Add(usage.GetDurableSnapshot(source.SessionId));
                return Task.CompletedTask;
            });

        // Act: disposal joins the accounting callback even when no notification is possible.
        Assert.True(worker.TryEnqueue(snapshot));
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert: known and unknown usage are checkpointed exactly once without changing foreground status.
        var checkpoint = Assert.Single(checkpoints);
        Assert.Equal(failure == 3 ? 0 : 10, checkpoint.InputTokens);
        Assert.Equal(failure == 3 ? 0 : 5, checkpoint.OutputTokens);
        Assert.Equal(failure == 3, checkpoint.HasUnknownUsage);
        Assert.Same(foreground, usage.GetRequestStatus(snapshot.SessionId));
        Assert.Empty(store.Summaries);
    }

    /// <summary>Checks that the queue rejects excess work and discards late output after a controlled timeout.</summary>
    [Fact]
    public async Task Queue_is_bounded_and_timeout_discards_a_noncooperative_late_result()
    {
        // Arrange: the model ignores cancellation until the explicit release barrier.
        var token = TestContext.Current.CancellationToken;
        var clock = new TestClock();
        var model = new TestModel(block: true);
        var store = new TestStore();
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings(),
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            clock: clock,
            queueCapacity: 1);
        var snapshot = Snapshot();
        var next = snapshot with { RunId = RunId.New() };
        var evaluations = new List<bool>();

        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.ActivityChanged += activity =>
        {
            if (activity.RecordedKind is null)
            {
                evaluations.Add(activity.Evaluating);
                if (!activity.Evaluating)
                {
                    dismissed.TrySetResult();
                }
            }
        };

        // Act: one request owns the worker, one occupies the queue, and a third is rejected.
        try
        {
            Assert.False(worker.TryEnqueue(snapshot with { Options = new AutomaticMemoryOptions() }));
            Assert.True(worker.TryEnqueue(snapshot));
            await model.Started.Task.WaitAsync(token);
            Assert.False(dismissed.Task.IsCompleted);
            var timer = await clock.Timers.Reader.ReadAsync(token);
            Assert.True(worker.TryEnqueue(next));
            Assert.False(worker.TryEnqueue(snapshot with { RunId = RunId.New() }));
            timer.Fire();
            await model.Cancelled.Task.WaitAsync(token);
            await dismissed.Task.WaitAsync(token);
            Assert.False(worker.TryEnqueue(snapshot with { RunId = RunId.New() }));
        }
        finally
        {
            model.Release.TrySetResult();
        }

        // Drain both operations before checking the late result and the queued turn.
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert: the queued evaluation resumes after cancellation and only its result is stored.
        Assert.Equal(next.RunId.Value.ToString("D"), Assert.Single(store.Summaries).TurnId);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal([true, false, true, false], evaluations);
    }

    /// <summary>Checks that discarded, invalid, truncated, or oversized responses cause no write or notification.</summary>
    [Fact]
    public async Task Discarded_invalid_and_abnormal_responses_do_not_write_or_notify()
    {
        // Arrange: the last valid response is a completion barrier for all earlier rejected work.
        var token = TestContext.Current.CancellationToken;
        var model = new TestModel();
        model.Responses.Enqueue([new ModelChunk { Text = "{\"retain\":false}", FinishReason = ModelFinishReason.Stop }]);
        model.Responses.Enqueue([new ModelChunk { Text = Retained("unspecified"), FinishReason = ModelFinishReason.Stop }]);
        model.Responses.Enqueue([new ModelChunk { Text = Retained("decision"), FinishReason = ModelFinishReason.Length }]);
        model.Responses.Enqueue([new ModelChunk { Text = new string('x', 8193), FinishReason = ModelFinishReason.Stop }]);
        var store = new TestStore();
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notices = 0;
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings(),
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            persisted: (_, _) =>
            {
                Interlocked.Increment(ref notices);
                complete.TrySetResult();
                return Task.CompletedTask;
            },
            clock: new TestClock());

        // Act
        for (var index = 0; index < 5; index++)
        {
            Assert.True(worker.TryEnqueue(Snapshot()));
        }

        await complete.Task.WaitAsync(token);
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert
        Assert.Single(store.Summaries);
        Assert.Equal(1, Volatile.Read(ref notices));
        Assert.Equal(5, model.Requests.Count);
    }

    /// <summary>Checks that admission captures each receiving profile's prompt and graceful disposal drains queued requests.</summary>
    [Fact]
    public async Task Prompt_capture_uses_each_receiving_profile_and_graceful_disposal_drains_the_queue()
    {
        // Arrange: hold the first request while the next turn captures another repository view.
        var token = TestContext.Current.CancellationToken;
        var model = new TestModel(block: true);
        var store = new TestStore();
        var prompts = new TestPrompts { Binding = "repository-one" };
        var first = Snapshot() with { RepositoryIdentity = "repository-one" };
        var second = Snapshot() with { RepositoryIdentity = "repository-two" };
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings(),
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            prompts,
            clock: new TestClock());

        // Act: freeze each prompt at admission, not when the queued request starts.
        Task disposal;
        try
        {
            Assert.True(worker.TryEnqueue(first));
            await model.Started.Task.WaitAsync(token);
            prompts.Binding = "repository-two";
            Assert.True(worker.TryEnqueue(second));
            prompts.Binding = "repository-three";
            disposal = worker.DisposeAsync().AsTask();
            Assert.False(worker.TryEnqueue(Snapshot()));
            Assert.False(model.Cancelled.Task.IsCompleted);
        }
        finally
        {
            model.Release.TrySetResult();
        }

        await disposal.WaitAsync(token);

        // Assert: disposal joins both requests and no prompt scope leaks into the caller.
        Assert.False(prompts.HasScope);
        Assert.Equal(new ModelProfileId?[] { first.Profile.ProfileId, second.Profile.ProfileId }, prompts.Profiles);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(2, store.Summaries.Count);
        foreach (var snapshot in new[] { first, second })
        {
            var request = Assert.Single(model.Requests, item => item.RunId == snapshot.RunId);
            var summary = Assert.Single(store.Summaries, item => item.TurnId == snapshot.RunId.Value.ToString("D"));
            Assert.Equal($"{snapshot.RepositoryIdentity}/{snapshot.Profile.ProfileId}", request.Messages[0].Content[0].Content);
            Assert.Equal($"version/{snapshot.RepositoryIdentity}/{snapshot.Profile.ProfileId}", summary.PromptVersion);
            Assert.Equal(snapshot.Profile.ProfileId, request.ResolvedProfileId);
        }
    }

    /// <summary>Checks that prompt capture failure rejects work and restores the caller's prompt scope.</summary>
    [Fact]
    public async Task Prompt_capture_failure_rejects_admission_and_restores_the_scope()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var model = new TestModel();
        var store = new TestStore();
        var prompts = new TestPrompts { FailVersion = true };
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings(),
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            prompts,
            clock: new TestClock());

        // Act
        Assert.False(worker.TryEnqueue(Snapshot()));
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert
        Assert.False(prompts.HasScope);
        Assert.Empty(model.Requests);
        Assert.Empty(store.Summaries);
    }

    /// <summary>Checks that the controlled drain deadline cancels active work and prevents late writes or queued dispatch.</summary>
    [Fact]
    public async Task Disposal_cancels_after_the_drain_limit_and_discards_noncooperative_late_work()
    {
        // Arrange: keep the provider pending past a manually controlled shutdown deadline.
        var token = TestContext.Current.CancellationToken;
        var clock = new TestClock();
        var model = new TestModel(block: true);
        var store = new TestStore();
        var processing = Task.CompletedTask;
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings(),
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            clock: clock)
        {
            ProcessingStarted = task => processing = task,
        };
        try
        {
            Assert.True(worker.TryEnqueue(Snapshot()));
            await model.Started.Task.WaitAsync(token);
            _ = await clock.Timers.Reader.ReadAsync(token);
            Assert.True(worker.TryEnqueue(Snapshot()));

            // Act: only the disposal timer fires; the per-item deadline has not expired.
            var disposal = worker.DisposeAsync().AsTask();
            var drainLimit = await clock.Timers.Reader.ReadAsync(token);
            Assert.False(disposal.IsCompleted);
            Assert.False(model.Cancelled.Task.IsCompleted);
            drainLimit.Fire();
            await disposal.WaitAsync(token);
            await model.Cancelled.Task.WaitAsync(token);
        }
        finally
        {
            model.Release.TrySetResult();
        }

        // Join abandoned processing, not only the provider iterator, before checking side effects.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing.WaitAsync(token));

        // Assert: disposal does not wait for provider cooperation or start the queued request.
        Assert.False(worker.TryEnqueue(Snapshot()));
        Assert.Empty(store.Summaries);
        Assert.Single(model.Requests);
    }

    /// <summary>Checks that newer turns and binding invalidation cannot revive an old notification.</summary>
    [Fact]
    public void Notification_is_never_revived_after_a_newer_turn_or_binding_change()
    {
        // Arrange
        var tracker = new AutomaticMemoryTurnTracker();
        var snapshot = Snapshot();
        var summary = AutomaticMemoryResponse.Parse(snapshot, Retained("decision"), "v1", new TestSanitizer())!;
        tracker.Begin(snapshot.SessionId, snapshot.RunId);
        Assert.False(tracker.IsCurrent(summary));
        tracker.Complete(snapshot.SessionId, snapshot.RunId, snapshot.RepositoryIdentity);
        Assert.True(tracker.IsCurrent(summary));
        Assert.False(tracker.IsCurrent(summary with { RepositoryIdentity = "other" }));
        Assert.False(tracker.IsCurrent(summary with { SessionId = SessionId.New().Value.ToString("D") }));

        // Act: even late completion of the old turn cannot overwrite the newer admitted identity.
        var next = RunId.New();
        tracker.Begin(snapshot.SessionId, next);
        tracker.Complete(snapshot.SessionId, snapshot.RunId, snapshot.RepositoryIdentity);
        Assert.False(tracker.IsCurrent(summary));
        tracker.Complete(snapshot.SessionId, next, snapshot.RepositoryIdentity);
        Assert.False(tracker.IsCurrent(summary));
        var current = summary with { TurnId = next.Value.ToString("D") };
        Assert.True(tracker.IsCurrent(current));
        tracker.Invalidate();

        // Assert
        Assert.False(tracker.IsCurrent(current));
    }

    private static string Retained(string kind, string summary = "A durable conclusion.", string[]? concepts = null)
    {
        return JsonSerializer.Serialize(new { retain = true, kind, summary, concepts = concepts ?? ["memory"] });
    }
}
