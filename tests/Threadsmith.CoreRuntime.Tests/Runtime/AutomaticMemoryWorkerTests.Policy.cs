namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.App;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Hooks;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

/// <content>Tests sensitivity policy enforcement and terminal audits for automatic memory requests.</content>
public sealed partial class AutomaticMemoryWorkerTests
{
    /// <summary>Checks that either sensitivity marker prevents dispatch to a profile that prohibits sensitive data.</summary>
    /// <param name="snapshotSensitive">Whether the captured turn is marked as sensitive.</param>
    /// <param name="constraintsSensitive">Whether the model selection constraints mark the input as sensitive.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Each_sensitivity_signal_prevents_dispatch_to_a_prohibited_profile(bool snapshotSensitive, bool constraintsSensitive)
    {
        // Arrange: each signal must be sufficient on its own.
        var token = TestContext.Current.CancellationToken;
        var snapshot = Snapshot() with
        {
            ContainsSensitiveData = snapshotSensitive,
            SelectionConstraints = new ModelSelectionConstraints { ContainsSensitiveData = constraintsSensitive },
        };
        var model = new TestModel();
        var embeddings = new TestEmbeddings();
        var store = new TestStore();
        var notices = 0;
        await using var worker = new AutomaticMemoryWorker(
            model,
            embeddings,
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            persisted: (_, _) =>
            {
                Interlocked.Increment(ref notices);
                return Task.CompletedTask;
            },
            clock: new TestClock());

        // Act: drain the queue so empty results cannot pass before processing starts.
        Assert.True(worker.TryEnqueue(snapshot));
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert: no provider, embedding, persistence, or presentation boundary was crossed.
        Assert.Empty(model.Requests);
        Assert.Equal(0, embeddings.Calls);
        Assert.Equal(0, store.AppendCalls);
        Assert.Empty(store.Summaries);
        Assert.Equal(0, notices);
    }

    /// <summary>Checks that the production worker preserves foreground sensitivity and enforces summary policy.</summary>
    /// <param name="blockSummary">Whether the managed policy blocks the summary request.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Production_worker_composition_honors_summary_policy_and_captures_sensitive_foreground_input(bool blockSummary)
    {
        // Arrange: use the production worker factory and the same managed authority for both workloads.
        var token = TestContext.Current.CancellationToken;
        var adapter = new MemoryPolicyAdapter { BlockSummary = blockSummary };
        var audits = new MemoryHookStore();
        await using var hooks = CreateMemoryHooks(adapter, audits);
        var foreground = new TestModel();
        var background = new TestModel();
        var embeddings = new TestEmbeddings();
        var store = new TestStore();
        var usage = new SessionUsageProjection();
        var checkpoints = new List<AutomaticMemoryTurnSnapshot>();
        var notices = 0;
        await using var worker = ApplicationComposition.CreateAutomaticMemoryWorker(
            background,
            embeddings,
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            new TestPrompts(),
            hooks,
            usage,
            (_, _) =>
            {
                Interlocked.Increment(ref notices);
                return Task.CompletedTask;
            },
            (snapshot, identity, observed, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                checkpoints.Add(snapshot);
                if (observed is not null)
                {
                    usage.Observe(snapshot.SessionId, identity, observed);
                }

                return Task.CompletedTask;
            },
            new TestClock());
        await using var events = new DomainEventStream(timeProvider: new TestClock());
        var profile = Snapshot().Profile with { SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed };
        await using var application = CreateMemorySession(events, foreground, worker, profile, hooks, sensitive: true, usage);
        var session = await application.HandleAsync(new CreateSessionCommand("policy"), token);

        // Act: an ordinary foreground request succeeds, then its captured turn reaches the worker.
        var run = await application.HandleAsync(new SubmitRequestCommand(session, "Record this sensitive decision."), token);
        Assert.True(await application.HandleAsync(new WaitForRunCommand(run), token));
        var foregroundStatus = usage.GetRequestStatus(session);
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert: policy sees the source identity and the sensitivity marker before any Summary dispatch.
        var primary = Assert.Single(foreground.Requests);
        Assert.True(primary.ContainsSensitiveData);
        Assert.True(primary.SelectionConstraints.ContainsSensitiveData);
        var boundaries = adapter.Invocations.Where(item => item.Payload["stage"] == "automatic-memory").ToArray();
        Assert.Equal(2, boundaries.Length);
        var before = boundaries[0];
        var after = boundaries[1];
        Assert.Equal(HookPoint.BeforeModelRequest, before.HookPoint);
        Assert.Equal(HookPoint.AfterModelRequest, after.HookPoint);
        Assert.Equal(session, before.SessionId);
        Assert.Equal(run, before.RunId);
        Assert.Equal(RepositoryIdentity.Create(Path.GetFullPath(".")), before.RepositoryIdentity);
        Assert.Equal(before.OperationId, after.OperationId);
        Assert.Equal(before.SessionId, after.SessionId);
        Assert.Equal(before.RunId, after.RunId);
        Assert.Equal(before.RepositoryIdentity, after.RepositoryIdentity);
        Assert.Equal("Summary", before.Payload["workload"]);
        Assert.Equal("True", before.Payload["containsSensitiveData"]);
        Assert.Equal("0", before.Payload["toolCount"]);
        Assert.Equal((!blockSummary).ToString(), after.Payload["succeeded"]);
        Assert.Equal((!blockSummary).ToString(), after.Payload["usageReported"]);
        Assert.Same(foregroundStatus, usage.GetRequestStatus(session));
        var requestAudits = audits.Records.Where(item => item.OperationId == before.OperationId).ToArray();
        Assert.Equal(2, requestAudits.Length);
        Assert.Equal(blockSummary ? HookDecisionKind.Block : HookDecisionKind.Continue, requestAudits[0].Decision);
        if (blockSummary)
        {
            Assert.Empty(background.Requests);
            Assert.Empty(checkpoints);
            Assert.Equal(0, embeddings.Calls);
            Assert.Equal(0, store.AppendCalls);
            Assert.Empty(store.Summaries);
            Assert.Equal(0, notices);
        }
        else
        {
            var request = Assert.Single(background.Requests);
            Assert.True(request.ContainsSensitiveData);
            Assert.True(request.SelectionConstraints.ContainsSensitiveData);
            var capture = Assert.Single(checkpoints);
            Assert.True(capture.ContainsSensitiveData);
            Assert.True(capture.SelectionConstraints.ContainsSensitiveData);
            Assert.Single(store.Summaries);
            Assert.Equal(1, notices);
        }
    }

    /// <summary>Checks that the terminal policy audit retains source identity after provider or usage checkpoint failure.</summary>
    /// <param name="checkpointFailure">Whether the usage checkpoint fails instead of the provider.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminal_policy_audit_survives_provider_or_usage_checkpoint_failure(bool checkpointFailure)
    {
        // Arrange: each failure occurs after provider dispatch, with known usage.
        var token = TestContext.Current.CancellationToken;
        var adapter = new MemoryPolicyAdapter();
        var audits = new MemoryHookStore();
        await using var hooks = CreateMemoryHooks(adapter, audits);
        var snapshot = Snapshot();
        var store = new TestStore();
        var checkpoints = 0;
        await using var worker = new AutomaticMemoryWorker(
            new TestModel { FailAfterResponse = !checkpointFailure },
            new TestEmbeddings(),
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            clock: new TestClock(),
            requestCompleted: (_, _, _, _) =>
            {
                Interlocked.Increment(ref checkpoints);
                return checkpointFailure ? Task.FromException(new IOException("Checkpoint failed.")) : Task.CompletedTask;
            },
            hooks: hooks);

        // Act: disposal joins the terminal audit even when the request fails.
        Assert.True(worker.TryEnqueue(snapshot));
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert: terminal bookkeeping runs once with the captured source identity.
        Assert.Equal(1, checkpoints);
        var after = Assert.Single(adapter.Invocations, item => item.HookPoint == HookPoint.AfterModelRequest);
        Assert.Equal(snapshot.SessionId, after.SessionId);
        Assert.Equal(snapshot.RunId, after.RunId);
        Assert.Equal(snapshot.RepositoryIdentity, after.RepositoryIdentity);
        Assert.Equal(checkpointFailure.ToString(), after.Payload["succeeded"]);
        Assert.Equal("True", after.Payload["usageReported"]);
        Assert.Equal(2, audits.Records.Count);
        Assert.Empty(store.Summaries);
    }

    /// <summary>Checks that cancellation still permits a terminal policy audit but prevents late provider output from being stored.</summary>
    [Fact]
    public async Task Terminal_policy_audit_runs_after_cancellation_and_discards_late_provider_output()
    {
        // Arrange: the provider does not cooperate until the test releases it.
        var token = TestContext.Current.CancellationToken;
        var adapter = new MemoryPolicyAdapter();
        var audits = new MemoryHookStore();
        await using var hooks = CreateMemoryHooks(adapter, audits);
        var model = new TestModel(block: true);
        var store = new TestStore();
        var clock = new TestClock();
        var processing = Task.CompletedTask;
        await using var worker = new AutomaticMemoryWorker(
            model,
            new TestEmbeddings(),
            _ => store,
            new TestSanitizer(),
            NullLogger<AutomaticMemoryWorker>.Instance,
            "prompt",
            "v1",
            clock: clock,
            hooks: hooks)
        {
            ProcessingStarted = task => processing = task,
        };
        try
        {
            Assert.True(worker.TryEnqueue(Snapshot()));
            await model.Started.Task.WaitAsync(token);
            var deadline = await clock.Timers.Reader.ReadAsync(token);

            // Act: cancel with the controlled clock before releasing the late provider response.
            deadline.Fire();
            await model.Cancelled.Task.WaitAsync(token);
        }
        finally
        {
            model.Release.TrySetResult();
        }

        // A terminal audit is not a processing join; wait for all later cancellation checks too.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing.WaitAsync(token));
        await worker.DisposeAsync().AsTask().WaitAsync(token);

        // Assert: cleanup ignores the cancelled request token and does not persist a late result.
        var after = Assert.Single(adapter.Invocations, item => item.HookPoint == HookPoint.AfterModelRequest);
        Assert.Equal("False", after.Payload["succeeded"]);
        Assert.Equal(2, audits.Records.Count);
        Assert.Equal(0, store.AppendCalls);
        Assert.Empty(store.Summaries);
    }

    private static SessionApplication CreateMemorySession(
        IDomainEventStream events,
        IModelProvider model,
        AutomaticMemoryWorker worker,
        ActiveTurnCompactionCandidateProfile profile,
        IHookCoordinator hooks,
        bool sensitive,
        SessionUsageProjection usage)
    {
        // Use the ordinary session execution path with fake external boundaries.
        var registry = new ToolRegistry([]);
        var sanitizer = new TestSanitizer();
        var pipeline = new ToolInvocationPipeline(registry, new DefaultPolicyEngine(), new DenyApprovalPolicy(), events, sanitizer, NullLogger<ToolInvocationPipeline>.Instance);
        return new SessionApplication(
            events,
            model,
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
            contextAssembler: new MemoryTestContextAssembler(sensitive),
            sessionUsage: usage,
            hooks: hooks,
            activeTurnCompactionProfile: profile,
            correctiveMessages: new CorrectiveMessageFactory(TestSessionPrompts.Instance),
            prompts: TestSessionPrompts.Instance,
            repositoryMemoryOptions: new TestMemoryOptions(),
            outputClock: new TestClock(),
            automaticMemoryWorker: worker);
    }

    private static HookCoordinator CreateMemoryHooks(MemoryPolicyAdapter adapter, MemoryHookStore store)
    {
        // Normalize the handler before granting its exact immutable identity managed authority.
        var handler = Assert.Single(HookDescriptorValidator.Normalize(
        [
            new HookHandlerDescriptor
            {
                Identity = new(new HookHandlerId("memory-policy"), "1", new HookConfigurationDigest(string.Empty)),
                Scope = HookHandlerScope.Machine,
                AdapterKind = HookAdapterKind.Executable,
                Target = "test-policy",
                Enabled = true,
                HookPoints = [HookPoint.BeforeModelRequest, HookPoint.AfterModelRequest],
                RequestedAuthority = HookAuthority.ManagedBlocking,
                RequestedFailureMode = HookFailureMode.FailClosed,
            },
        ]));
        var grant = new HookManagedPolicyGrant
        {
            HandlerIdentity = handler.Identity,
            HookPoints = [HookPoint.BeforeModelRequest],
            AllowedDenialCodes = ["summary-denied"],
            FailureMode = HookFailureMode.FailClosed,
            AuthoritySource = "test-machine-policy",
        };
        return new HookCoordinator(
            [handler],
            [adapter],
            new HookPolicyEvaluator(store, [grant]),
            store,
            new TestSanitizer(),
            NullLogger<HookCoordinator>.Instance,
            timeProvider: new TestClock());
    }

    private sealed class MemoryTestContextAssembler : IContextAssembler
    {
        private readonly bool _sensitive;

        public MemoryTestContextAssembler(bool sensitive)
        {
            _sensitive = sensitive;
        }

        public Task<ContextAssemblyResult> AssembleAsync(ContextAssemblyRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ContextAssemblyResult(
                request.Task.Intent,
                WorkloadClass.General,
                new ModelCapabilitySet(),
                new ModelSelectionConstraints { ContainsSensitiveData = _sensitive },
                null,
                TestContextInspection.Create() with { RunId = request.RunId, TokenBudget = 8192 }));
        }

        public ContextInspectionProjection? GetInspection(RunId runId) => null;

        public void InvalidateInspections()
        {
        }
    }

    private sealed class MemoryPolicyAdapter : IHookHandlerAdapter
    {
        public bool BlockSummary { get; init; }

        public ConcurrentQueue<HookInvocationEnvelope> Invocations { get; } = [];

        public HookAdapterKind Kind => HookAdapterKind.Executable;

        public Task<HookHandlerResult> InvokeAsync(HookHandlerDescriptor descriptor, HookInvocationEnvelope envelope, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Enqueue(envelope);
            return Task.FromResult<HookHandlerResult>(BlockSummary
                && envelope.HookPoint == HookPoint.BeforeModelRequest
                && envelope.Payload["workload"] == "Summary"
                    ? new HookDenyResult("summary-denied", "Summary disclosure is not permitted.")
                    : new HookAcknowledgeResult());
        }
    }

    private sealed class MemoryHookStore : IHookStore
    {
        public ConcurrentQueue<HookAuditRecord> Records { get; } = [];

        public Task<HookRepositoryApproval?> GetApprovalAsync(string repositoryIdentity, HookHandlerIdentity identity, CancellationToken cancellationToken = default)
            => Task.FromResult<HookRepositoryApproval?>(null);

        public Task SaveApprovalAsync(HookRepositoryApproval approval, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RevokeApprovalAsync(string repositoryIdentity, HookHandlerId handlerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task AppendAuditAsync(HookAuditRecord record, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Records.Enqueue(record);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<HookAuditRecord>> QueryAuditAsync(string? repositoryIdentity, HookHandlerId? handlerId, int maximumCount, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<HookAuditRecord>>([.. Records]);
    }
}
