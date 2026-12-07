namespace Threadsmith.CoreRuntime.Tests.Planning;

using System.Security.Cryptography;
using System.Text;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Tools;
using Xunit;

/// <summary>Archive displacement preserves admission, authorization, and ownership.</summary>
public static class EvidenceArchiveStoreTests
{
    /// <summary>Recovery reads a page only after metadata acceptance and does not repopulate residency.</summary>
    [Fact]
    public static async Task DisplacedRecoveryChecksAuthorityAndPreservesCopiedOwnership()
    {
        // Arrange: storage and sanitization are pure fakes; no event subscribers or deadlines.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var first = CreateEvidence(SessionId.New(), RunId.New(), 1);
        var second = CreateEvidence(first.SessionId, first.RunId, 2);
        await store.AddBatchAsync([first, second], ct);

        // Act and assert: a rejected predicate must not even parse the invalid line request.
        var rejected = await store.ReadPageAsync(
            first.SessionId,
            first.EvidenceId,
            metadata =>
            {
                Assert.Empty(metadata.Content);
                Assert.Equal(first.Provenance, metadata.Provenance);
                return false;
            },
            99,
            null,
            1,
            3,
            ct);
        Assert.NotNull(rejected);
        Assert.Null(rejected.Page);
        Assert.Equal(0, archive.PayloadReads);
        Assert.Null(await store.ReadPageAsync(SessionId.New(), first.EvidenceId, static _ => true, 1, null, 1, 3, ct));
        Assert.Equal(0, archive.PayloadReads);
        var read = await store.ReadPageAsync(first.SessionId, first.EvidenceId, static _ => true, 1, null, 1, 3, ct);
        var page = Assert.IsType<TextEvidenceReadResult>(read?.Page);
        var rest = await store.ReadPageAsync(first.SessionId, first.EvidenceId, static _ => true, page.NextLine!.Value, null, page.NextColumn!.Value, 20, ct);
        Assert.Equal(first.Content, page.Content + rest?.Page?.Content);
        Assert.Single(store.Snapshot(first.SessionId));

        // Copy ownership before releasing the source run and session residency.
        var destination = SessionId.New();
        await store.CopySessionAsync(first.SessionId, destination, ct);
        await store.ReleaseRunAsync(first.SessionId, first.RunId!.Value, ct);
        await store.ReleaseSessionAsync(first.SessionId, ct);
        await store.ReleaseSessionAsync(first.SessionId, ct);
        Assert.Empty(store.Snapshot(first.SessionId));
        Assert.Equal(first.Content, (await store.FindAsync(first.SessionId, first.EvidenceId, ct))?.Content);
        var copied = await store.FindAsync(destination, first.EvidenceId, ct);
        Assert.Equal(destination, copied?.SessionId);
        Assert.Equal(first.Content, copied?.Content);
        Assert.Equal(0, archive.SessionDeletes);
    }

    /// <summary>Child delivery grants govern displaced evidence, including inherited evidence after child release.</summary>
    [Fact]
    public static async Task ChildRecoveryRequiresDeliveryAndPreservesParentAccessAfterRelease()
    {
        // Arrange: exercise the real reader with pure storage and prompt boundaries.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var parent = CreateEvidence(SessionId.New(), RunId.New(), 1);
        var child = CreateEvidence(parent.SessionId, RunId.New(), 2);
        var neutral = CreateEvidence(parent.SessionId, null, 3);
        await store.AddBatchAsync([parent, child, neutral], ct);
        var context = new ToolExecutionContext(
            ToolInvocationId.New(),
            child.SessionId,
            child.RunId!.Value,
            new ToolInvocationContext { RepositoryPath = Path.GetFullPath("."), RequestedBy = "model", IsChildAgent = true });
        var denied = new ChildAgentEvidenceTool(store, child.SessionId, child.RunId.Value, new HashSet<EvidenceId>(), new PromptFake());
        var allowed = new ChildAgentEvidenceTool(store, child.SessionId, child.RunId.Value, new HashSet<EvidenceId> { parent.EvidenceId, child.EvidenceId }, new PromptFake());

        // Act and assert: knowing an ID does not permit archive reads.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.ExecuteAsync(new(parent.EvidenceId.Value), context, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => allowed.ExecuteAsync(new(parent.EvidenceId.Value), context with { SessionId = SessionId.New() }, ct));
        Assert.Equal(0, archive.PayloadReads);
        var recovered = await allowed.ExecuteAsync(new(child.EvidenceId.Value, StartLine: 2), context, ct);
        Assert.Equal("beta", recovered.Value);
        Assert.Equal(new ToolProvenanceSource("evidence", child.EvidenceId.Value.ToString("D")), Assert.Single(recovered.Sources));

        await store.ReleaseRunAsync(child.SessionId, child.RunId.Value, ct);
        await store.ReleaseRunAsync(child.SessionId, child.RunId.Value, ct);
        Assert.Equal(neutral.EvidenceId, Assert.Single(store.Snapshot(child.SessionId)).EvidenceId);
        Assert.Equal(child.RunId, (await store.FindMetadataAsync(child.SessionId, child.EvidenceId, ct))?.RunId);
        Assert.Equal(parent.Content, (await allowed.ExecuteAsync(new(parent.EvidenceId.Value), context, ct)).Value);
        Assert.Equal(2, archive.PayloadReads);
    }

    /// <summary>Rejected and cancelled stages cannot expose replacements or new identities.</summary>
    [Fact]
    public static async Task PrecommitRejectionAndCancellationLeaveOriginalVisible()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var original = CreateEvidence(SessionId.New(), RunId.New(), 1);
        var replacement = original with { Content = "replacement" };
        var added = CreateEvidence(original.SessionId, original.RunId, 2);
        await store.AddAsync(original, ct);

        // Act: reject after staging, then cancel after a second stage is prepared but before commit.
        Assert.False(await store.TryAddBatchAsync([replacement, added], static () => false, ct));
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        archive.AfterStage = async _ =>
        {
            staged.SetResult();

            // Deliberately return the stage ID after cancellation to exercise caller-side cleanup.
            await resume.Task.WaitAsync(ct);
        };
        var arbiterCalled = false;
        var admission = store.TryAddBatchAsync([replacement, added], () => arbiterCalled = true, cancellation.Token);
        await staged.Task.WaitAsync(ct);
        await cancellation.CancelAsync();
        resume.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admission.WaitAsync(ct));

        // Assert
        // Admission cancellation can precede abandoned publication cleanup. The read joins
        // the store's archive gate before inspecting the fake's completed discard count.
        var retained = await store.FindAsync(original.SessionId, original.EvidenceId, ct);
        Assert.False(arbiterCalled);
        Assert.Equal(1, archive.Activations);
        Assert.Equal(2, archive.Discards);
        Assert.Equal(original.Content, retained?.Content);
        Assert.Null(await store.FindAsync(added.SessionId, added.EvidenceId, ct));
    }

    /// <summary>Activation failure cannot restore an old revision or bypass resident limits.</summary>
    [Fact]
    public static async Task ArchiveFailurePreservesCommittedDispositionAndBoundsFallback()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var original = CreateEvidence(SessionId.New(), RunId.New(), 1);
        await store.AddAsync(original, ct);
        archive.FailActivation = true;
        var other = CreateEvidence(original.SessionId, original.RunId, 2);

        // Act
        var accepted = await store.TryAddBatchAsync([original with { Content = "new" }, other], static () => true, ct);

        // Assert
        Assert.True(accepted);
        Assert.Single(store.Snapshot(original.SessionId));
        Assert.Null(await store.FindAsync(original.SessionId, original.EvidenceId, ct));
        Assert.Equal(other.Content, (await store.FindAsync(other.SessionId, other.EvidenceId, ct))?.Content);
        Assert.Equal(0, archive.PayloadReads);

        // Recreating the store must not resurrect the old persisted revision after failed replacement.
        var recreated = CreateStore(events, archive);
        Assert.Null(await recreated.FindMetadataAsync(original.SessionId, original.EvidenceId, ct));
        Assert.Null(await recreated.ReadPageAsync(original.SessionId, original.EvidenceId, static _ => true, 1, null, 1, 20, ct));
        Assert.Equal(0, archive.PayloadReads);
    }

    /// <summary>Changes queued during staging reject late evidence and update archived metadata without payload reads.</summary>
    [Fact]
    public static async Task InvalidationDuringStagingSurvivesDisplacementAndSessionCopy()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var original = CreateEvidence(SessionId.New(), RunId.New(), 1);
        await store.AddAsync(original, ct);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        archive.AfterStage = async token =>
        {
            staged.SetResult();
            await resume.Task.WaitAsync(token);
        };
        var late = CreateEvidence(original.SessionId, original.RunId, 2);

        // Act
        var admission = store.AddAsync(late, ct);
        await staged.Task.WaitAsync(ct);
        store.QueueInvalidation(original.SessionId, "source", "Changed", DateTimeOffset.UnixEpoch.AddSeconds(1));
        resume.SetResult();
        await admission;
        await store.ApplyInvalidationsAsync(original.SessionId, ct);
        var destination = SessionId.New();
        await store.CopySessionAsync(original.SessionId, destination, ct);

        // Assert
        Assert.True((await store.FindMetadataAsync(original.SessionId, original.EvidenceId, ct))?.IsStale);
        Assert.True((await store.FindMetadataAsync(original.SessionId, late.EvidenceId, ct))?.IsStale);
        Assert.True((await store.FindMetadataAsync(destination, original.EvidenceId, ct))?.IsStale);
        Assert.Equal(0, archive.PayloadReads);
        Assert.Single(store.Snapshot(destination));
    }

    /// <summary>Caller validation failures propagate without disabling unrelated archive recovery.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static async Task RecoveryPredicateFailureDoesNotDisableArchive(bool resident)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var first = CreateEvidence(SessionId.New(), RunId.New(), 1);
        var second = CreateEvidence(first.SessionId, first.RunId, 2);
        await store.AddBatchAsync([first, second], ct);
        var requested = resident ? second : first;

        // Act: this exception is deliberately not an ArgumentException, as with tool validation.
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadPageAsync(
            requested.SessionId,
            requested.EvidenceId,
            static _ => throw new InvalidOperationException("Caller validation failed"),
            1,
            null,
            1,
            20,
            ct));

        // Assert
        Assert.Equal(0, archive.PayloadReads);
        var recovered = await store.ReadPageAsync(first.SessionId, first.EvidenceId, static _ => true, 1, null, 1, 20, ct);
        Assert.Equal(first.Content, recovered?.Page?.Content);
        Assert.Equal(1, archive.PayloadReads);
    }

    /// <summary>Selection merges resident and archived metadata without restoring payloads or unrelated runs.</summary>
    [Theory]
    [InlineData(EvidenceArchiveOrder.ParentContext)]
    [InlineData(EvidenceArchiveOrder.ChildContext)]
    public static async Task CandidateSelectionPreservesOrderingAndRunIsolation(EvidenceArchiveOrder order)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var first = CreateEvidence(SessionId.New(), RunId.New(), 1) with { Relevance = 0.5 };
        var neutral = CreateEvidence(first.SessionId, null, 2) with { Kind = EvidenceKind.Decision };
        var resident = CreateEvidence(first.SessionId, first.RunId, 3) with { Relevance = 1 };
        await store.AddBatchAsync(
            [first, CreateEvidence(first.SessionId, RunId.New(), 4), CreateEvidence(SessionId.New(), first.RunId, 5), neutral, resident], ct);

        List<EvidenceCandidate> candidates = [];
        await foreach (var candidate in store.QueryCandidatesAsync(first.SessionId, first.RunId!.Value, order, cancellationToken: ct))
        {
            candidates.Add(candidate);
        }

        EvidenceId[] expected = order == EvidenceArchiveOrder.ParentContext
            ? [neutral.EvidenceId, resident.EvidenceId, first.EvidenceId]
            : [resident.EvidenceId, first.EvidenceId, neutral.EvidenceId];
        Assert.Equal(expected, candidates.Select(item => item.Metadata.EvidenceId));
        Assert.All(candidates, item =>
        {
            Assert.Empty(item.Metadata.Content);
            Assert.Equal(TokenEstimator.Estimate(first.Content), item.Metadata.EstimatedTokens);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(first.Content))), item.ContentHash);
        });
        Assert.Equal(0, archive.PayloadReads);
    }

    /// <summary>Replacement between archive pages cannot deliver an identity twice.</summary>
    [Fact]
    public static async Task CandidateSelectionDeduplicatesReplacementBehindCursor()
    {
        // Arrange: MoveNext is the explicit barrier between descriptor selection and replacement.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var first = CreateEvidence(SessionId.New(), RunId.New(), 1) with { Relevance = 1 };
        var second = CreateEvidence(first.SessionId, first.RunId, 2) with { Relevance = 0.75 };
        var third = CreateEvidence(first.SessionId, first.RunId, 3) with { Relevance = 0.5 };
        var resident = CreateEvidence(first.SessionId, first.RunId, 4) with { Relevance = 0 };
        await store.AddBatchAsync([first, second, third, resident], ct);

        // Act
        List<EvidenceId> selected = [];
        await foreach (var candidate in store.QueryCandidatesAsync(first.SessionId, first.RunId!.Value, EvidenceArchiveOrder.ChildContext, cancellationToken: ct))
        {
            selected.Add(candidate.Metadata.EvidenceId);
            if (selected.Count == 1)
            {
                Assert.Equal(first.EvidenceId, candidate.Metadata.EvidenceId);
                await store.AddAsync(first with { Relevance = 0.25 }, ct);
            }
        }

        // Assert
        Assert.Equal(new[] { first.EvidenceId, second.EvidenceId, third.EvidenceId, resident.EvidenceId }, selected);
        Assert.Equal(0, archive.PayloadReads);
    }

    /// <summary>Replacement eligibility and size are checked before reading archived payloads.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static async Task CandidateRecoveryRejectsReplacementBeforePayloadRead(bool sensitiveReplacement)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var original = CreateEvidence(SessionId.New(), RunId.New(), 1) with { Relevance = 1 };
        await store.AddBatchAsync([original, CreateEvidence(original.SessionId, original.RunId, 2)], ct);
        await using var candidates = store.QueryCandidatesAsync(original.SessionId, original.RunId!.Value, EvidenceArchiveOrder.ChildContext, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await candidates.MoveNextAsync());
        var candidate = candidates.Current;
        Assert.Equal(original.EvidenceId, candidate.Metadata.EvidenceId);
        var replacement = sensitiveReplacement
            ? original with { Sensitivity = EvidenceSensitivity.Sensitive }
            : original with { Content = "changed body", EstimatedTokens = 1000 };

        // Act: cover both resident and displaced revisions at the same explicit selection barrier.
        await store.AddAsync(replacement, ct);
        Assert.Null(await store.FindCandidateAsync(candidate, ct));
        await store.ReleaseRunAsync(original.SessionId, original.RunId.Value, ct);
        Assert.Null(await store.FindCandidateAsync(candidate, ct));

        // Assert: rejection does not disable unrelated authorized host recovery.
        Assert.Equal(0, archive.PayloadReads);
        Assert.Equal(replacement.Content, (await store.FindAsync(original.SessionId, original.EvidenceId, ct))?.Content);
        Assert.Equal(1, archive.PayloadReads);
    }

    /// <summary>An unavailable stronger item cannot suppress a recoverable duplicate.</summary>
    [Fact]
    public static async Task ParentContextIncludesAvailableDuplicateAfterMissingArchiveBody()
    {
        // Arrange: all external boundaries are in-memory; no prompts, repository files, or models are loaded.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var first = CreateEvidence(SessionId.New(), RunId.New(), 1) with { Relevance = 1 };
        var resident = CreateEvidence(first.SessionId, first.RunId, 2);
        await store.AddBatchAsync([first, resident], ct);
        archive.UnavailablePayload = first.EvidenceId;
        var assembler = new ContextAssembler(
            store,
            new TokenEstimator(),
            new ContextPolicy(),
            new EmptyAppendLoader(),
            new PassthroughSanitizer(),
            events,
            new PromptFake(),
            instructionResolver: new EmptyInstructionResolver());

        // Act
        var result = await assembler.AssembleAsync(
            new()
            {
                SessionId = first.SessionId,
                RunId = first.RunId!.Value,
                Task = new("Use retained evidence.", [], null),
                RepositoryPath = Path.GetFullPath("."),
            },
            ct);

        // Assert
        var included = Assert.Single(result.Inspection.Evidence, item => item.Included);
        Assert.Equal(resident.EvidenceId, included.EvidenceId);
        Assert.Contains(result.Inspection.Evidence, item => item.EvidenceId == first.EvidenceId && !item.Included);
        Assert.Equal(1, archive.PayloadReads);
    }

    /// <summary>Overflow protects archived and late source observations without expiring new or neutral evidence.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task InvalidationOverflowProtectsLateProducerAndReleasedArchive(bool exceedBytes)
    {
        // Arrange: tiny policy limits, pure storage, no subscriber or regex deadlines.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = new EvidenceStore(
            events,
            new PassthroughSanitizer(),
            new()
            {
                MaximumItems = 1,
                MaximumInvalidationEntries = exceedBytes ? 4096 : 4,
                MaximumInvalidationBytes = exceedBytes ? 1 : 8192,
            },
            archive);
        var original = CreateEvidence(SessionId.New(), RunId.New(), 1);
        await store.AddAsync(original, ct);
        store.QueueInvalidation(original.SessionId, "source", "first source edit", DateTimeOffset.UnixEpoch.AddSeconds(1));
        await store.ApplyInvalidationsAsync(original.SessionId, ct);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        archive.AfterStage = async token =>
        {
            staged.SetResult();
            await resume.Task.WaitAsync(token);
        };
        var late = CreateEvidence(original.SessionId, original.RunId, 2) with { InvalidationKeys = ["other"] };
        var admission = store.AddAsync(late, ct);
        await staged.Task.WaitAsync(ct);

        // Act: lose exact history while an older observation is staged, then finish that producer.
        store.QueueInvalidation(SessionId.New(), "different-path", "second source edit", DateTimeOffset.UnixEpoch.AddSeconds(2));
        archive.AfterStage = null;
        resume.SetResult();
        await admission;
        var fresh = CreateEvidence(original.SessionId, original.RunId, 3) with
        {
            CollectedAt = DateTimeOffset.UnixEpoch.AddSeconds(3),
            SemanticObservedAt = DateTimeOffset.UnixEpoch.AddSeconds(3),
        };
        var neutral = CreateEvidence(original.SessionId, original.RunId, 4) with { InvalidationKeys = [] };
        await store.AddBatchAsync([fresh, neutral], ct);
        await store.ReleaseAllAsync(ct);

        // Assert: metadata recovery does not restore payload residency or lose the overflow cutoff.
        Assert.Empty(store.Snapshot(original.SessionId));
        Assert.True((await store.FindMetadataAsync(original.SessionId, original.EvidenceId, ct))?.IsStale);
        var retainedLate = await store.FindMetadataAsync(late.SessionId, late.EvidenceId, ct);
        Assert.True(retainedLate?.IsStale);
        Assert.Contains("retention limits", retainedLate?.StaleReason);
        Assert.False((await store.FindMetadataAsync(fresh.SessionId, fresh.EvidenceId, ct))?.IsStale);
        Assert.False((await store.FindMetadataAsync(neutral.SessionId, neutral.EvidenceId, ct))?.IsStale);
        Assert.Equal(0, archive.PayloadReads);
    }

    /// <summary>A queued admission creates no sanitized payload copy, and cancellation releases it before preparation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task QueuedAdmissionWaitsBeforePreparingPayload(bool cancelAfterAcquisition)
    {
        // Arrange: no subscribers or real-clock deadlines; retain the actual publication tasks.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new TrackingEventStream();
        var archive = new ArchiveFake();
        var sanitizer = new RecordingSanitizer();
        var store = new EvidenceStore(events, sanitizer, archive: archive);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        archive.AfterStage = async token =>
        {
            staged.SetResult();
            await resume.Task.WaitAsync(token);
        };
        var first = CreateEvidence(SessionId.New(), RunId.New(), 1) with { Content = "first payload" };
        var second = CreateEvidence(first.SessionId, first.RunId, 2) with { Content = "second payload" };
        var firstAdmission = store.AddAsync(first, ct);
        await staged.Task.WaitAsync(ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Act: force both orders at the gate, including cancellation after successful acquisition
        // but before the acquired-gate continuation may prepare the second payload.
        var handoff = new PausedContinuationContext();
        var secondAdmission = cancelAfterAcquisition
            ? handoff.Run(() => store.AddAsync(second, cancellation.Token))
            : store.AddAsync(second, cancellation.Token);
        try
        {
            if (cancelAfterAcquisition)
            {
                archive.AfterStage = null;
                resume.TrySetResult();
                await firstAdmission;
                await handoff.WaitForPostAsync(ct);
            }

            await cancellation.CancelAsync();
        }
        finally
        {
            archive.AfterStage = null;
            resume.TrySetResult();
            handoff.Release();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondAdmission.WaitAsync(ct));
        await firstAdmission;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.Publications[1].WaitAsync(ct));

        // Assert: caller cancellation alone is not proof the underlying producer has settled.
        Assert.Contains(first.Content, sanitizer.Inputs);
        Assert.DoesNotContain(second.Content, sanitizer.Inputs);
        Assert.Null(await store.FindAsync(second.SessionId, second.EvidenceId, ct));
        Assert.Equal(1, archive.Activations);
    }

    /// <summary>Item and byte admission limits fail before copies, stage writes, or caller disposition.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task OversizedAdmissionDoesNotPrepareOrClaim(bool exceedBytes)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var sanitizer = new RecordingSanitizer();
        var store = new EvidenceStore(
            events,
            sanitizer,
            new()
            {
                MaximumAdmissionItems = exceedBytes ? 2 : 1,
                MaximumAdmissionBytes = exceedBytes ? 1 : 8192,
            },
            archive);
        var first = CreateEvidence(SessionId.New(), RunId.New(), 1);
        var second = CreateEvidence(first.SessionId, first.RunId, 2);
        var claimed = false;

        // Act
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.TryAddBatchAsync([first, second], () => claimed = true, ct));

        // Assert
        Assert.False(claimed);
        Assert.Empty(sanitizer.Inputs);
        Assert.Empty(store.Snapshot(first.SessionId));
        Assert.Equal(0, archive.Activations);
    }

    /// <summary>Batch admission traverses metadata once per session, not once per source item.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public static async Task SourceBatchTraversesEachSessionOnceWithoutPayloadReads()
    {
        // Only repository path-case detection touches disk; all archive data remains in memory.
        using var repository = new RepositoryDirectory();
        var provenance = new EvidenceProvenance { Source = "test", RepositoryPath = repository.Path };
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var session = SessionId.New();
        var otherSession = SessionId.New();
        var run = RunId.New();
        var history = Enumerable.Range(1, 4).Select(index =>
            CreateEvidence(session, run, index) with { Provenance = provenance, FileDependencies = [new("old.cs", "old")] }).ToArray();
        await store.AddBatchAsync(history, ct);
        await store.AddBatchAsync(Enumerable.Range(1, 4).Select(index => CreateEvidence(otherSession, run, index)).ToArray(), ct);
        var before = archive.DescriptorQueries;

        // Act: each source item has an unrelated path. Batch size must not multiply archive queries.
        await store.AddBatchAsync(
            [
                CreateEvidence(session, run, 5) with { Provenance = provenance, FileDependencies = [new("first.cs", "one")] },
                CreateEvidence(session, run, 6) with { Provenance = provenance, FileDependencies = [new("second.cs", "two")] },
                CreateEvidence(otherSession, run, 5) with { Provenance = provenance, FileDependencies = [new("third.cs", "three")] },
            ],
            ct);

        // Assert: two nonempty pages and one terminating query per affected session.
        Assert.Equal(6, archive.DescriptorQueries - before);
        Assert.Equal(0, archive.PayloadReads);
        Assert.False((await store.FindMetadataAsync(session, history[0].EvidenceId, ct))?.IsStale);
    }

    /// <summary>Archive-first reconciliation retains ordered source freshness and identity replacement semantics.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public static async Task SourceBatchPreservesOrderedSupersessionAndReplacement()
    {
        using var repository = new RepositoryDirectory();
        var provenance = new EvidenceProvenance { Source = "test", RepositoryPath = repository.Path };
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var original = CreateEvidence(SessionId.New(), RunId.New(), 1) with
        {
            Provenance = provenance,
            FileDependencies = [new("source.cs", "old", ObservedAt: DateTimeOffset.UnixEpoch.AddSeconds(2))],
        };
        var replaced = CreateEvidence(original.SessionId, original.RunId, 2) with
        {
            Provenance = provenance,
            FileDependencies = [new("replaced.cs", "old", ObservedAt: DateTimeOffset.UnixEpoch.AddSeconds(10))],
        };
        await store.AddBatchAsync([original, replaced, CreateEvidence(original.SessionId, original.RunId, 3)], ct);
        var newer = CreateEvidence(original.SessionId, original.RunId, 4) with
        {
            Provenance = provenance,
            FileDependencies = [new("source.cs", "new", ObservedAt: DateTimeOffset.UnixEpoch.AddSeconds(3))],
        };
        var older = CreateEvidence(original.SessionId, original.RunId, 5) with
        {
            Provenance = provenance,
            FileDependencies = [new("source.cs", "older", ObservedAt: DateTimeOffset.UnixEpoch.AddSeconds(1))],
        };
        var afterReplacement = CreateEvidence(original.SessionId, original.RunId, 6) with
        {
            Provenance = provenance,
            FileDependencies = [new("replaced.cs", "new", ObservedAt: DateTimeOffset.UnixEpoch.AddSeconds(1))],
        };

        await store.AddBatchAsync([newer, older, replaced with { FileDependencies = [] }, afterReplacement], ct);

        Assert.True((await store.FindMetadataAsync(original.SessionId, original.EvidenceId, ct))?.IsStale);
        Assert.False((await store.FindMetadataAsync(newer.SessionId, newer.EvidenceId, ct))?.IsStale);
        Assert.True((await store.FindMetadataAsync(older.SessionId, older.EvidenceId, ct))?.IsStale);
        Assert.False((await store.FindMetadataAsync(afterReplacement.SessionId, afterReplacement.EvidenceId, ct))?.IsStale);
        Assert.Equal(0, archive.PayloadReads);
    }

    /// <summary>Item limits terminate enumeration; token-only exclusions still allow later candidates.</summary>
    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(1, false, 1)]
    [InlineData(1, true, 2)]
    public static async Task ChildSelectionStopsAtItemBudgetButSkipsOversizedCandidates(int itemLimit, bool skipFirstPage, int expectedQueries)
    {
        // No scheduler/model is started; all evidence storage and sanitization stay in memory.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var archive = new ArchiveFake();
        var store = CreateStore(events, archive);
        var session = SessionId.New();
        var run = RunId.New();
        var evidence = Enumerable.Range(1, 6).Select(index => CreateEvidence(session, run, index) with
        {
            Relevance = 1.0 / index,
            Content = skipFirstPage && index <= 2 ? new string('x', 1000) : "small",
        }).ToArray();
        await store.AddBatchAsync(evidence, ct);
        await store.ReleaseRunAsync(session, run, ct);
        var assignment = new AgentAssignment
        {
            AssignmentId = AgentAssignmentId.New(),
            ChildRunId = RunId.New(),
            Mode = default,
            Objective = "Read",
            OutputSchema = AgentAssignment.ResponseSchema,
            StoppingCondition = "Done",
            Deadline = DateTimeOffset.MaxValue,
            Scope = new(),
            Policy = new() { ModelSelectionRationale = "test", ContextPolicyVersion = "1", ToolPolicyVersion = "1" },
            Budget = new() { EvidenceItems = itemLimit, ModelTokens = 100, WallTime = TimeSpan.Zero },
        };
        var plan = new DelegationPlan
        {
            DelegationId = DelegationId.New(),
            Provenance = new() { SessionId = session, ParentRunId = run, RepositoryIdentity = "test", WorkspaceId = WorkspaceId.New() },
            Assignments = [assignment],
            ParentBudget = assignment.Budget,
            AcceptedAt = DateTimeOffset.UnixEpoch,
        };
        var before = archive.DescriptorQueries;

        var result = await new AgentContextAssembler(store).AssembleAsync(plan, assignment, ct);

        Assert.Equal(expectedQueries, archive.DescriptorQueries - before);
        Assert.Equal(itemLimit, result.Evidence.Count);
        Assert.Equal(itemLimit, archive.PayloadReads);
        if (itemLimit != 0)
        {
            Assert.Equal(evidence[skipFirstPage ? 2 : 0].EvidenceId, Assert.Single(result.Evidence).EvidenceId);
        }
    }

    private sealed class RepositoryDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("threadsmith-evidence-review-");

        public string Path => _directory.FullName;

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private static EvidenceStore CreateStore(IDomainEventStream events, IEvidenceArchiveStore archive) =>
        new(events, new PassthroughSanitizer(), new() { MaximumItems = 1, MaximumBytes = 8192 }, archive);

    private static Evidence CreateEvidence(SessionId session, RunId? run, int ordinal) => new()
    {
        EvidenceId = new(new Guid(ordinal, 0, 0, new byte[8])),
        SessionId = session,
        RunId = run,
        Content = "alpha\nbeta",
        Provenance = new() { Source = "unit-test" },
        CollectedAt = DateTimeOffset.UnixEpoch,
        SemanticObservedAt = DateTimeOffset.UnixEpoch,
        InvalidationKeys = ["source"],
    };

    private sealed class PassthroughSanitizer : IOutputSanitizer
    {
        public string Sanitize(string value) => value;
    }

    // Holds the acquired-gate continuation until cancellation is observable; later posts run normally.
    private sealed class PausedContinuationContext : SynchronizationContext
    {
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _posted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private (SendOrPostCallback Callback, object? State)? _pending;
        private bool _released;

        public Task WaitForPostAsync(CancellationToken cancellationToken) =>
            _posted.Task.WaitAsync(cancellationToken);

        public T Run<T>(Func<T> action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                return action();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_gate)
            {
                if (!_released && _pending is null)
                {
                    _pending = (d, state);
                    _posted.TrySetResult();
                    return;
                }
            }

#pragma warning disable VSTHRD001 // Test scheduler only: forward later continuations to the thread pool, not a UI thread.
            base.Post(d, state);
#pragma warning restore VSTHRD001
        }

        public void Release()
        {
            (SendOrPostCallback Callback, object? State)? pending;
            lock (_gate)
            {
                _released = true;
                pending = _pending;
                _pending = null;
            }

            if (pending is { } continuation)
            {
                continuation.Callback(continuation.State);
            }
        }
    }

    // Records the real event-stream operations, not merely the caller's cancellable waits.
    private sealed class TrackingEventStream : IDomainEventStream
    {
        private readonly DomainEventStream _inner = new(timeProvider: new FakeTimeProvider());

        public List<Task> Publications { get; } = [];

        public IDomainEventSubscription Subscribe(Func<IDomainEvent, CancellationToken, Task> handler, int capacity = 256) =>
            _inner.Subscribe(handler, capacity);

        public Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default) =>
            _inner.PublishAsync(domainEvent, cancellationToken);

        public Task PublishCommittedBatchAsync(
            IReadOnlyList<IDomainEvent> domainEvents,
            Func<CancellationToken, Task<bool>> tryCommitAsync,
            CancellationToken cancellationToken = default)
        {
            var publication = _inner.PublishCommittedBatchAsync(domainEvents, tryCommitAsync, cancellationToken);
            Publications.Add(publication);
            return publication;
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class RecordingSanitizer : IOutputSanitizer
    {
        public List<string> Inputs { get; } = [];

        public string Sanitize(string value)
        {
            Inputs.Add(value);
            return value;
        }
    }

    private sealed class PromptFake : IPromptLoader
    {
        public string Get(string promptFileName) => "Test policy.";

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => string.Join('\n', tokens.Values);
    }

    private sealed class EmptyAppendLoader : IPromptAppendLoader
    {
        public Task<IReadOnlyList<PromptAppendSegment>> LoadAsync(PromptAppendLoadRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PromptAppendSegment>>([]);

        public void QueueInvalidation(string repositoryPath, string path)
        {
        }

        public void QueueRepositoryInvalidation(string repositoryPath)
        {
        }
    }

    private sealed class EmptyInstructionResolver : IRepositoryInstructionResolver
    {
        public Task<RepositoryInstructionBundle> ResolveAsync(string repositoryPath, string? workingScope, IReadOnlyList<PromptAppendSegment> promptAppends, IReadOnlyList<string> prohibitedPaths, long trustGeneration, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RepositoryInstructionBundle { RepositoryRoot = repositoryPath, WorkingScope = ".", Digest = "unit" });

        public void InvalidateRepository(string repositoryPath)
        {
        }
    }

    // Stores opaque metadata only. Freshness, authorization, and residency stay in the real store.
    private sealed class ArchiveFake : IEvidenceArchiveStore
    {
        private readonly Dictionary<Guid, EvidenceArchiveWrite[]> _stages = [];
        private readonly Dictionary<(SessionId Session, EvidenceId Id), EvidenceArchiveWrite> _live = [];

        public Func<CancellationToken, Task>? AfterStage { get; set; }

        public bool FailActivation { get; set; }

        public EvidenceId? UnavailablePayload { get; set; }

        public int PayloadReads { get; private set; }

        public int DescriptorQueries { get; private set; }

        public int Activations { get; private set; }

        public int Discards { get; private set; }

        public int SessionDeletes { get; private set; }

        public async Task<Guid> StageEvidenceAsync(IReadOnlyList<EvidenceArchiveWrite> items, CancellationToken cancellationToken = default)
        {
            var id = Guid.NewGuid();
            _stages.Add(id, [.. items]);
            if (AfterStage is { } afterStage)
            {
                await afterStage(cancellationToken);
            }

            return id;
        }

        public Task ActivateEvidenceAsync(Guid stageId, CancellationToken cancellationToken = default)
        {
            if (FailActivation)
            {
                throw new IOException("Injected activation failure");
            }

            foreach (var item in _stages[stageId])
            {
                _live[(item.SessionId, item.EvidenceId)] = item;
            }

            _stages.Remove(stageId);
            Activations++;
            return Task.CompletedTask;
        }

        public Task DiscardEvidenceStageAsync(Guid stageId, CancellationToken cancellationToken = default)
        {
            _stages.Remove(stageId);
            Discards++;
            return Task.CompletedTask;
        }

        public Task<EvidenceArchiveRecord?> FindEvidenceAsync(SessionId sessionId, EvidenceId evidenceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_live.TryGetValue((sessionId, evidenceId), out var item) ? Descriptor(item) : null);

        public Task<IReadOnlyList<EvidenceArchiveRecord>> QueryEvidenceAsync(EvidenceArchiveQuery query, EvidenceArchiveCursor? after = null, CancellationToken cancellationToken = default)
        {
            DescriptorQueries++;
            return Task.FromResult<IReadOnlyList<EvidenceArchiveRecord>>(_live.Values
                .Where(item => item.SessionId == query.SessionId
                    && (query.AllRuns || item.RunId == query.RunId || (query.IncludeRunNeutral && item.RunId is null))
                    && (after is null || Compare(item, after, query.Order) > 0))
                .OrderBy(item => item, Comparer<EvidenceArchiveWrite>.Create((left, right) => Compare(left, Descriptor(right).Continuation, query.Order)))
                .Take(2).Select(Descriptor).ToArray());
        }

        public Task<TextEvidenceReadResult?> ReadEvidencePageAsync(EvidenceArchiveRecord record, int startLine, int? endLine, int startColumn, int maximumCharacters = CapturedTextDocument.MaximumReadCharacters, CancellationToken cancellationToken = default)
        {
            PayloadReads++;
            return Task.FromResult(record.EvidenceId != UnavailablePayload && _live.TryGetValue((record.SessionId, record.EvidenceId), out var item) && Descriptor(item) == record
                ? new CapturedTextDocument(item.Content).Read(startLine, endLine, startColumn, maximumCharacters)
                : null);
        }

        public Task UpdateEvidenceMetadataAsync(SessionId sessionId, EvidenceId evidenceId, string metadata, CancellationToken cancellationToken = default)
        {
            if (_live.TryGetValue((sessionId, evidenceId), out var item))
            {
                _live[(sessionId, evidenceId)] = item with { Metadata = metadata };
            }

            return Task.CompletedTask;
        }

        public Task CopyEvidenceSessionAsync(SessionId sourceSessionId, SessionId destinationSessionId, CancellationToken cancellationToken = default)
        {
            foreach (var item in _live.Values.Where(item => item.SessionId == sourceSessionId).ToArray())
            {
                _live[(destinationSessionId, item.EvidenceId)] = item with { SessionId = destinationSessionId };
            }

            return Task.CompletedTask;
        }

        public Task ReleaseEvidenceSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
        {
            SessionDeletes++;
            foreach (var key in _live.Keys.Where(key => key.Session == sessionId).ToArray())
            {
                _live.Remove(key);
            }

            return Task.CompletedTask;
        }

        public Task PruneEvidenceArchiveAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.CompletedTask;

        private static int Compare(EvidenceArchiveWrite item, EvidenceArchiveCursor cursor, EvidenceArchiveOrder order)
        {
            if (order == EvidenceArchiveOrder.ParentContext && item.IsDecision != cursor.IsDecision)
            {
                return cursor.IsDecision.CompareTo(item.IsDecision);
            }

            if (order != EvidenceArchiveOrder.Identity && item.Relevance != cursor.Relevance)
            {
                return cursor.Relevance.CompareTo(item.Relevance);
            }

            if (order == EvidenceArchiveOrder.ParentContext && item.CollectedAt != cursor.CollectedAt)
            {
                return item.CollectedAt.CompareTo(cursor.CollectedAt);
            }

            return item.EvidenceId.Value.CompareTo(cursor.EvidenceId.Value);
        }

        private static EvidenceArchiveRecord Descriptor(EvidenceArchiveWrite item) => new(
            item.SessionId,
            item.EvidenceId,
            item.Metadata,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.Content))),
            Encoding.UTF8.GetByteCount(item.Content),
            2,
            new(item.IsDecision, item.Relevance, item.CollectedAt, item.EvidenceId));
    }
}
