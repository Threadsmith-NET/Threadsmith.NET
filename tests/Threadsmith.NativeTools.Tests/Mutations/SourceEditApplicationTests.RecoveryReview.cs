namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Text;
using Threadsmith.Core;
using Threadsmith.Workspaces;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>Failure inspection cannot complete a cancelled partial write.</summary>
    [Fact]
    public async Task CancelledWriterWithFailedCompensationOnlyInspectsUntilLaterLiveRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var command = fixture.Replace("unused", "unused", false);
        command = command with
        {
            Instructions = command.Instructions with
            {
                Mutations =
                [
                    new CreateFileMutationProposal { RelativePath = "First.cs", Content = new() { Text = "first" } },
                    new CreateFileMutationProposal { RelativePath = "Second.cs", Content = new() { Text = "second" } },
                ],
            },
        };
        fixture.Commits.WriteOverride = async (_, token) =>
        {
            await File.WriteAllTextAsync(Path.Combine(fixture.Repository, "First.cs"), "first", token);
            await caller.CancelAsync();

            // Model the writer boundary after cancellation and failed compensation leaves First final.
            throw new AggregateException(new OperationCanceledException(token), new IOException("Compensation failed."));
        };

        var receipt = await fixture.Application.HandleAsync(command, caller.Token);

        Assert.Equal(SourceEditStatus.RecoveryRequired, receipt.Status);
        Assert.Contains("cancelled", receipt.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "First.cs"), ct));
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Second.cs")));
        Assert.Equal(command.EffectId, Assert.Single(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct)).EffectId);

        // A narrower child cannot replay this identity or recover the unrelated creation before its own edit.
        var scoped = fixture.Replace("Example", "Changed", false) with
        {
            MutationScope = new(fixture.Repository, ["Example.cs"]),
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Application.HandleAsync(
            command with { MutationScope = scoped.MutationScope }, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Application.HandleAsync(scoped, ct));
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Second.cs")));
        Assert.Equal("class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Equal(1, fixture.Commits.Count);

        // Retry under live authority to finish the missing creation after cancellation left it unresolved.
        fixture.Commits.WriteOverride = null;
        Assert.Equal(SourceEditStatus.Applied, (await fixture.Application.HandleAsync(command, ct)).Status);
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "Second.cs"), ct));
        Assert.Equal(1, fixture.Commits.Count);
    }

    /// <summary>Writer-failure recovery releases its refresh wait and edit lease on caller cancellation.</summary>
    [Fact]
    public async Task WriterFailureRefreshHonorsCancellationAndLiveRetryDoesNotReplayWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var command = fixture.Replace("unused", "unused", false);
        command = command with
        {
            Instructions = command.Instructions with
            {
                Mutations = [new CreateFileMutationProposal { RelativePath = "Recovered.cs", Content = new() { Text = "class Recovered { }" } }],
            },
        };
        var path = Path.Combine(fixture.Repository, "Recovered.cs");
        fixture.Commits.WriteOverride = async (_, token) =>
        {
            await File.WriteAllTextAsync(path, "class Recovered { }", token);
            throw new IOException("Writer failed after publishing final bytes.");
        };
        await using var refresh = new NotifiedRecoveryRefresh(fixture.SessionId, fixture.WorkspaceId);
        var application = fixture.CreateApplication(refresh: refresh);
        var editing = application.HandleAsync(command, caller.Token);
        try
        {
            await refresh.Entered.Task.WaitAsync(ct);
            Assert.Equal(caller.Token, refresh.RefreshToken);
            Assert.False(editing.IsCompleted);
            await caller.CancelAsync();

            var receipt = await editing.WaitAsync(ct);

            Assert.False(refresh.Release.Task.IsCompleted);
            Assert.Equal(SourceEditStatus.RecoveryRequired, receipt.Status);
            Assert.True(receipt.DurableOutcomeRecorded);
            Assert.Contains("cancelled recovery publication", receipt.Detail, StringComparison.Ordinal);
            Assert.Equal(SourceEditStatus.RecoveryRequired, (await fixture.Store.GetEffectAsync(command.EffectId, ct))!.Receipt!.Status);
            Assert.Single(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
            Assert.Equal("class Recovered { }", await File.ReadAllTextAsync(path, ct));
            var modified = File.GetLastWriteTimeUtc(path);

            // A live invocation must acquire the same lease and finish semantic publication without writing again.
            await using var liveRefresh = new NotifiedRecoveryRefresh(fixture.SessionId, fixture.WorkspaceId);
            liveRefresh.Release.TrySetResult();
            var retry = await fixture.CreateApplication(refresh: liveRefresh).HandleAsync(command, ct);
            Assert.Equal(SourceEditStatus.Applied, retry.Status);
            Assert.Equal("class Recovered { }", liveRefresh.VisibleRecoveredText);
            Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
            Assert.Equal(1, fixture.Commits.Count);
            Assert.Empty(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
        }
        finally
        {
            refresh.Release.TrySetResult();
#pragma warning disable VSTHRD003 // This test owns the refresh barrier and joins its edit before disposing the fixture.
            await editing;
#pragma warning restore VSTHRD003
        }
    }

    /// <summary>Required semantic freshness is independent of advisory observation allowances.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RequiredRecoveryRefreshOutlivesOptionalObservationWindow(int allowance)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("Example", "Changed", false);
        await SeedPartialCreationAsync(fixture, command, Encoding.UTF8.GetBytes("class Recovered { }"), ct);
        await fixture.ReopenAsync(ct);
        var clock = new FakeTimeProvider();
        await using var refresh = new NotifiedRecoveryRefresh(fixture.SessionId, fixture.WorkspaceId);
        var application = fixture.CreateApplication(refresh: refresh, editOptions: new() { ImmediateObservationMilliseconds = allowance }, timeProvider: clock);
        var editing = application.HandleAsync(command, ct);
        SourceEditReceipt receipt;
        try
        {
            await refresh.Entered.Task.WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(editing.IsCompleted);
            Assert.Null((await fixture.Store.GetEffectAsync(command.EffectId, ct))!.Receipt);
        }
        finally
        {
            refresh.Release.TrySetResult();
#pragma warning disable VSTHRD003 // This test owns the recovery refresh barrier and joins before fixture disposal.
            receipt = await editing;
#pragma warning restore VSTHRD003
        }

        Assert.Equal(SourceEditStatus.Applied, receipt.Status);
        Assert.Equal("class Recovered { }", refresh.VisibleRecoveredText);
    }

    /// <summary>Both retry and repository admission respect current authority for all-final intents.</summary>
    [Theory]
    [InlineData(false, "trust")]
    [InlineData(true, "trust")]
    [InlineData(false, "scope")]
    [InlineData(true, "scope")]
    [InlineData(false, "tool")]
    [InlineData(true, "tool")]
    [InlineData(false, "generation")]
    [InlineData(true, "generation")]
    public async Task AllFinalRecoveryRequiresCurrentAuthorityBeforePublication(bool retryOriginal, string obstacle)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("Example", "Changed", false);
        var bytes = Encoding.UTF8.GetBytes("class Recovered { }");
        await SeedPartialCreationAsync(fixture, command, bytes, ct);
        await File.WriteAllBytesAsync(Path.Combine(fixture.Repository, "Recovered.cs"), bytes, ct);
        var binding = new SessionPolicyBinding();
        binding.Publish(new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = fixture.Repository,
            Fingerprint = "all-final-test",
            MaximumTrust = RepositoryTrustLevel.TrustedMutation,
            MutationRoots = [fixture.Repository],
            DeniedTools = obstacle == "tool" ? ["edit_source"] : [],
        });
        var policy = new MutationApprovalPolicyService(policyBinding: binding);
        await fixture.ReopenAsync(
            ct,
            obstacle == "trust" ? RepositoryTrustLevel.TrustedRead : RepositoryTrustLevel.TrustedMutation,
            mutationPolicy: policy,
            prohibited: obstacle == "scope" ? ["Recovered.cs"] : null);
        if (obstacle == "generation")
        {
            binding.Invalidate();
        }

        await using var refresh = new NotifiedRecoveryRefresh(fixture.SessionId, fixture.WorkspaceId);
        var application = fixture.CreateApplication(refresh: refresh);
        var request = retryOriginal ? command : fixture.Replace("Changed", "Following", false);
        if (retryOriginal)
        {
            Assert.Equal(SourceEditStatus.RecoveryRequired, (await application.HandleAsync(request, ct)).Status);
        }
        else
        {
            await Assert.ThrowsAnyAsync<Exception>(() => application.HandleAsync(request, ct));
        }

        Assert.Empty(refresh.Changes);
        Assert.Equal(0, fixture.Commits.Count);
        var record = (await fixture.Store.GetEffectAsync(command.EffectId, ct))!;
        Assert.True(record.Receipt is null or { Status: SourceEditStatus.RecoveryRequired });
        Assert.Single(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(fixture.Repository, "Recovered.cs"), ct));
    }

    /// <summary>All-final case-only moves recover after a missing receipt without rewriting their files.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaseOnlyMoveWithLostReceiptResolvesOnRetryAndRepositoryAdmission(bool retryOriginal)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("unused", "unused", false);
        command = command with
        {
            Instructions = command.Instructions with
            {
                Mutations =
                [
                    new MoveFileMutationProposal { RelativePath = "Example.cs", DestinationRelativePath = "example.cs" },
                    new ReplaceTextMutationProposal { RelativePath = "example.cs", ExpectedText = "Example", ReplacementText = "Changed" },
                ],
            },
        };
        var initial = await fixture.CreateApplication(effects: new FailingCompletionStore(fixture.Store)).HandleAsync(command, ct);
        Assert.Equal(SourceEditStatus.Applied, initial.Status);
        Assert.False(initial.DurableOutcomeRecorded);
        await fixture.ReopenAsync(ct);
        var request = command;
        if (!retryOriginal)
        {
            request = fixture.Replace("Changed", "Following", false);
            request = request with
            {
                Instructions = request.Instructions with
                {
                    Mutations = [new ReplaceTextMutationProposal { RelativePath = "example.cs", ExpectedText = "Changed", ReplacementText = "Following" }],
                },
            };
        }

        Assert.Equal(SourceEditStatus.Applied, (await fixture.Application.HandleAsync(request, ct)).Status);
        Assert.Equal(SourceEditStatus.Applied, (await fixture.Store.GetEffectAsync(command.EffectId, ct))!.Receipt!.Status);
        Assert.Equal(retryOriginal ? 0 : 1, fixture.Commits.Count);
        Assert.Equal(retryOriginal ? "class Changed { }" : "class Following { }", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "example.cs"), ct));
        Assert.Equal("example.cs", Path.GetFileName(Assert.Single(Directory.EnumerateFiles(fixture.Repository))));
    }

    /// <summary>Ordered lifecycles retain one final creation payload with the last creation identity.</summary>
    [Fact]
    public async Task OrderedCreateDeleteCreateCapturesOneFinalPayloadAndRecoversIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var first = new Mutation { MutationId = MutationId.New(), Type = MutationType.CreateFile, RelativePath = "Rolling.cs", ReplacementText = "discarded" };
        var delete = new Mutation { MutationId = MutationId.New(), Type = MutationType.DeleteFile, RelativePath = "Rolling.cs", ExpectedText = "discarded" };
        var last = new Mutation { MutationId = MutationId.New(), Type = MutationType.CreateFile, RelativePath = "Rolling.cs", ReplacementText = "final" };
        var replace = new Mutation { MutationId = MutationId.New(), Type = MutationType.ReplaceText, RelativePath = "Example.cs", ExpectedText = "Example", ReplacementText = "Changed", StartOffset = 6, Length = 7 };
        var staged = await fixture.Workspace.StageAsync(
            new MutationSet
            {
                MutationSetId = MutationSetId.New(),
                SessionId = fixture.SessionId,
                RunId = fixture.RunId,
                WorkspaceId = fixture.WorkspaceId,
                BaselineCapturedAt = fixture.Workspace.Baseline.CapturedAt,
                Mutations = [first, delete, last, replace],
                Rationale = "Ordered creation lifecycle.",
            },
            ct);

        // Capture the staged lifecycle's final creation evidence before simulating a partial publication.
        var snapshot = await fixture.Workspace.CaptureEffectAsync(
            staged.MutationSet.MutationSetId,
            new() { Level = MutationApprovalLevel.PolicyAutoApproved, ApprovalId = staged.ApprovalId },
            ct);
        var creation = Assert.Single(snapshot.CreationContent!);
        Assert.Equal(last.MutationId, creation.MutationId);
        Assert.Equal(Encoding.UTF8.GetBytes("final"), creation.Bytes);
        await File.WriteAllTextAsync(fixture.SourcePath, "class Changed { }", ct);

        Assert.Equal(MutationEffectReconciliation.Applied, await fixture.Workspace.RecoverMissingCreationsAsync(snapshot, snapshot.CreationContent!, fixture.SessionId, ct));
        Assert.Equal("final", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "Rolling.cs"), ct));
    }
}
