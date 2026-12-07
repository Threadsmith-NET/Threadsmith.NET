namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Workspaces;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>Fresh runtime owners recover the four-file partial effect before admission or retry.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingCreationReopensAndRecoversBeforeDependentEditOrSameEffectRetry(bool retryOriginal)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("Example", "Changed", false);
        byte[] bytes = [0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes("class Recovered { }\r\n")];
        var record = await SeedPartialCreationAsync(fixture, command, bytes, ct);
        var preserved = await CaptureFinalFilesAsync(fixture, ct);
        await fixture.ReopenAsync(ct);
        var activities = new List<string>();
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            if (item is ExecutionSideEffectRecorded)
            {
                activities.Add(JsonSerializer.Serialize(item));
            }

            return Task.CompletedTask;
        });

        var receipt = await fixture.Application.HandleAsync(retryOriginal ? command : fixture.Replace("Changed", "Following", false), ct);

        Assert.Equal(SourceEditStatus.Applied, receipt.Status);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(fixture.Repository, "Recovered.cs"), ct));
        Assert.Equal("class Recovered { }\r\n", await fixture.Workspace.ReadBaselineTextAsync("Recovered.cs", ct));
        Assert.Equal(SourceEditStatus.Applied, (await fixture.Store.GetEffectAsync(record.EffectId, ct))!.Receipt!.Status);
        Assert.Empty(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
        Assert.Equal(retryOriginal ? 0 : 1, fixture.Commits.Count);
        foreach (var (path, content, timestamp) in preserved.Where(item => retryOriginal || item.Path != "Example.cs"))
        {
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(fixture.Repository, path), ct));
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(Path.Combine(fixture.Repository, path)));
        }

        // Replay the original effect without rewriting the recovered creation or exposing its payload.
        var createdAt = File.GetLastWriteTimeUtc(Path.Combine(fixture.Repository, "Recovered.cs"));
        var replay = await fixture.Application.HandleAsync(command, ct);
        Assert.Equal(record.EffectId, replay.EffectId);
        Assert.Equal(SourceEditStatus.Applied, replay.Status);
        Assert.Equal(createdAt, File.GetLastWriteTimeUtc(Path.Combine(fixture.Repository, "Recovered.cs")));
        Assert.DoesNotContain("CreationContent", JsonSerializer.Serialize(receipt), StringComparison.Ordinal);
        Assert.All(activities, activity => Assert.DoesNotContain(Convert.ToBase64String(bytes), activity, StringComparison.Ordinal));
    }

    /// <summary>Final bytes survive receipt failure and are recognized without another publication.</summary>
    [Fact]
    public async Task RecoveryPublicationSurvivesReceiptFailureAndAllFinalRestartDoesNotRewrite()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("Example", "Changed", false);
        await SeedPartialCreationAsync(fixture, command, [], ct);
        await fixture.ReopenAsync(ct);
        var application = fixture.CreateApplication(new FailingCompletionStore(fixture.Store));

        var pending = await application.HandleAsync(command, ct);

        Assert.Equal(SourceEditStatus.Applied, pending.Status);
        Assert.False(pending.DurableOutcomeRecorded);
        Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(fixture.Repository, "Recovered.cs"), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => application.HandleAsync(fixture.Replace("Changed", "Following", false), ct));

        // Restart after receipt persistence fails and recognize already-final files without publication.
        var preserved = await CaptureFinalFilesAsync(fixture, ct);
        var timestamp = File.GetLastWriteTimeUtc(Path.Combine(fixture.Repository, "Recovered.cs"));
        await fixture.ReopenAsync(ct);
        Assert.Equal(SourceEditStatus.Applied, (await fixture.Application.HandleAsync(command, ct)).Status);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(Path.Combine(fixture.Repository, "Recovered.cs")));
        foreach (var (path, content, modified) in preserved)
        {
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(fixture.Repository, path), ct));
            Assert.Equal(modified, File.GetLastWriteTimeUtc(Path.Combine(fixture.Repository, path)));
        }

        Assert.Empty(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
        Assert.Equal(0, fixture.Commits.Count);
    }

    /// <summary>Missing evidence, conflicts, unsupported operations, and denied trust remain fenced.</summary>
    [Theory]
    [InlineData("legacy")]
    [InlineData("hash")]
    [InlineData("length")]
    [InlineData("subset")]
    [InlineData("unexpected")]
    [InlineData("replacement")]
    [InlineData("directory")]
    [InlineData("trust")]
    public async Task IneligibleRecoveryPreservesFilesAndKeepsIntentUnresolved(string obstacle)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("Example", "Changed", false);
        var record = await SeedPartialCreationAsync(fixture, command, Encoding.UTF8.GetBytes("recover exactly"), ct, obstacle);
        await fixture.ReopenAsync(ct, obstacle == "trust" ? RepositoryTrustLevel.TrustedRead : RepositoryTrustLevel.TrustedMutation);

        var receipt = await fixture.Application.HandleAsync(command, ct);

        Assert.Equal(SourceEditStatus.RecoveryRequired, receipt.Status);
        Assert.Contains("blocked", receipt.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Recovered.cs")));
        Assert.Equal(0, fixture.Commits.Count);
        Assert.Equal(record.EffectId, Assert.Single(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct)).EffectId);
        Assert.Equal(obstacle == "unexpected" ? "external" : "class Changed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
    }

    /// <summary>Every creation is validated before the first recovery publication.</summary>
    [Fact]
    public async Task InvalidSecondCreationIsRejectedBeforeAnyPublication()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("Example", "Changed", false);
        await SeedPartialCreationAsync(fixture, command, Encoding.UTF8.GetBytes("first"), ct, "second-corrupt");
        await fixture.ReopenAsync(ct);

        var receipt = await fixture.Application.HandleAsync(command, ct);

        Assert.Equal(SourceEditStatus.RecoveryRequired, receipt.Status);
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Recovered.cs")));
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Second.cs")));
    }

    /// <summary>Durable byte payloads precede writing and stay out of ordinary projections.</summary>
    [Fact]
    public async Task CreationBytesAreDurableBeforeWriterAndExcludedFromReceiptsAndSnapshots()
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
                    new CreateFileMutationProposal
                    {
                        RelativePath = "Added.cs",
                        Content = new() { Text = "exact payload\n", Encoding = FileTextEncoding.Utf8Bom, Newline = FileNewline.CrLf },
                    },
                ],
            },
        };
        byte[] expected = [0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes("exact payload\r\n")];
        var observed = false;
        await using var subscription = fixture.Events.Subscribe(async (item, token) =>
        {
            if (item is ExecutionSideEffectRecorded { State: ExecutionOperationState.Pending })
            {
                var intent = (await fixture.Store.GetEffectAsync(command.EffectId, token))!;
                Assert.Null(intent.CreationContent);
                Assert.True(intent.HasCreationContent);
                var creation = Assert.Single((await fixture.Store.GetCreationContentAsync(command.EffectId, token))!);
                Assert.Equal(expected, creation.Bytes);
                Assert.Equal(expected.LongLength, creation.Length);
                Assert.False(File.Exists(Path.Combine(fixture.Repository, "Added.cs")));
                var json = await fixture.Artifacts.ReadAsync(intent.SnapshotArtifact!, token);
                Assert.DoesNotContain("FinalBytes", json, StringComparison.Ordinal);
                Assert.DoesNotContain("CreationContent", json, StringComparison.Ordinal);
                Assert.DoesNotContain(Convert.ToBase64String(expected), json, StringComparison.Ordinal);
                observed = true;
            }
        });

        var receipt = await fixture.Application.HandleAsync(command, ct);

        Assert.True(observed);
        Assert.Equal(SourceEditStatus.Applied, receipt.Status);
        Assert.DoesNotContain(Convert.ToBase64String(expected), JsonSerializer.Serialize(receipt), StringComparison.Ordinal);
        await fixture.ReopenAsync(ct);
        Assert.Equal(expected, Assert.Single((await fixture.Store.GetCreationContentAsync(command.EffectId, ct))!).Bytes);
    }

    /// <summary>Exact selection retains an empty approved creation but no excluded content.</summary>
    [Fact]
    public async Task CaptureRetainsOnlyApprovedActualCreations()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct, approvalPolicy: MutationApprovalPolicy.ReviewAll);
        var selected = new Mutation { MutationId = MutationId.New(), Type = MutationType.CreateFile, RelativePath = "Chosen.cs", ReplacementText = string.Empty };
        var excluded = new Mutation { MutationId = MutationId.New(), Type = MutationType.CreateFile, RelativePath = "Excluded.cs", ReplacementText = "excluded" };
        var staged = await fixture.Workspace.StageAsync(
            new MutationSet
            {
                MutationSetId = MutationSetId.New(),
                SessionId = fixture.SessionId,
                RunId = fixture.RunId,
                WorkspaceId = fixture.WorkspaceId,
                BaselineCapturedAt = fixture.Workspace.Baseline.CapturedAt,
                Mutations = [selected, excluded],
                Rationale = "Approve one creation only.",
            },
            ct);

        var snapshot = await fixture.Workspace.CaptureEffectAsync(
            staged.MutationSet.MutationSetId,
            new() { Level = MutationApprovalLevel.SelectedMutations, ApprovalId = staged.ApprovalId, SelectedMutations = [selected.MutationId] },
            ct);

        var creation = Assert.Single(snapshot.CreationContent!);
        Assert.Equal(selected.MutationId, creation.MutationId);
        Assert.Equal("Chosen.cs", creation.RelativePath);
        Assert.Empty(creation.Bytes);
        Assert.Equal(Hash(string.Empty), creation.Sha256, ignoreCase: true);
        Assert.Single(snapshot.Endpoints);
    }

    /// <summary>Failed initial persistence cannot start an unjournaled creation.</summary>
    [Fact]
    public async Task InitialIntentPersistenceFailurePreventsWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("unused", "unused", false);
        command = command with
        {
            Instructions = command.Instructions with
            {
                Mutations = [new CreateFileMutationProposal { RelativePath = "Never.cs", Content = new() { Text = "never written" } }],
            },
        };
        var application = fixture.CreateApplication(new FailingCompletionStore(fixture.Store) { FailIntent = true });

        await Assert.ThrowsAsync<IOException>(() => application.HandleAsync(command, ct));

        Assert.Equal(0, fixture.Commits.Count);
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Never.cs")));
        Assert.Equal("class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Null(await fixture.Store.GetEffectAsync(command.EffectId, ct));
    }

    /// <summary>Recovery notifies the requesting semantic binding without relying on the original session or watchers.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSessionReceivesRecoveredPathsBeforeDependentEdit(bool alreadyFinal)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var original = fixture.Replace("Example", "Changed", false);
        var bytes = Encoding.UTF8.GetBytes("class Recovered { }");
        await SeedPartialCreationAsync(fixture, original, bytes, ct);
        if (alreadyFinal)
        {
            await File.WriteAllBytesAsync(Path.Combine(fixture.Repository, "Recovered.cs"), bytes, ct);
        }

        await fixture.ReopenAsync(ct);
        var dependent = fixture.Replace("Changed", "Following", false) with { SessionId = SessionId.New(), RunId = RunId.New() };
        await using var refresh = new NotifiedRecoveryRefresh(dependent.SessionId, fixture.WorkspaceId);
        var application = fixture.CreateApplication(refresh: refresh);
        var editing = application.HandleAsync(dependent, ct);
        SourceEditReceipt receipt;
        try
        {
            await refresh.Entered.Task.WaitAsync(ct);
            Assert.Equal(0, fixture.Commits.Count);
            Assert.Null((await fixture.Store.GetEffectAsync(original.EffectId, ct))!.Receipt);
            Assert.Equal("class Recovered { }", await fixture.Workspace.ReadBaselineTextAsync("Recovered.cs", ct));
        }
        finally
        {
            refresh.Release.TrySetResult();
#pragma warning disable VSTHRD003 // This test starts the edit and owns the semantic refresh barrier; join before fixture cleanup.
            receipt = await editing;
#pragma warning restore VSTHRD003
        }

        Assert.Equal(SourceEditStatus.Applied, receipt.Status);
        Assert.Equal("class Recovered { }", refresh.VisibleRecoveredText);
        Assert.Contains(refresh.Changes, change => change.SessionId == dependent.SessionId && change.Path == Path.Combine(fixture.Repository, "Recovered.cs") && change.Kind == SemanticFileChangeKind.Created);
        Assert.Equal(1, fixture.Commits.Count);
    }

    private sealed class NotifiedRecoveryRefresh : ISemanticRefreshCoordinator
    {
        private readonly SessionId _sessionId;
        private readonly WorkspaceId _workspaceId;

        public NotifiedRecoveryRefresh(SessionId sessionId, WorkspaceId workspaceId)
        {
            _sessionId = sessionId;
            _workspaceId = workspaceId;
        }

        public List<SemanticFileChange> Changes { get; } = [];

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? VisibleRecoveredText { get; private set; }

        public CancellationToken RefreshToken { get; private set; }

        public bool IsCurrent(SessionId sessionId) => sessionId == _sessionId && Changes.Count == 0;

        public bool TryGetWorkspaceId(SessionId sessionId, out WorkspaceId workspaceId)
        {
            workspaceId = _workspaceId;
            return sessionId == _sessionId;
        }

        public bool TryAdmitCurrent(SessionId sessionId, WorkspaceId expectedWorkspaceId, Func<bool> admit) => sessionId == _sessionId && expectedWorkspaceId == _workspaceId && admit();

        public Task BindAsync(SemanticLoadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task UnbindAsync(SessionId sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask ObserveChangeAsync(SemanticFileChange change, CancellationToken cancellationToken = default)
        {
            Assert.Equal(_sessionId, change.SessionId);
            Changes.Add(change);
            return ValueTask.CompletedTask;
        }

        public async Task<SemanticRefreshResult> EnsureCurrentAsync(SessionId sessionId, SemanticRefreshReason reason, CancellationToken cancellationToken = default)
        {
            Assert.Equal(_sessionId, sessionId);
            if (Changes.Count > 0)
            {
                RefreshToken = cancellationToken;
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                var recovered = Assert.Single(Changes, change => Path.GetFileName(change.Path) == "Recovered.cs");
                VisibleRecoveredText = await File.ReadAllTextAsync(recovered.Path, cancellationToken);
            }

            return new(SemanticRefreshId.New(), _workspaceId, reason, SemanticRefreshMode.Incremental, Changes.Count, 1, 1, SemanticConfidenceLevel.FullSemantic, TimeSpan.Zero, true);
        }

        public Task<SemanticRefreshResult> ForceRefreshAsync(SessionId sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<MutationEffectRecord> SeedPartialCreationAsync(
        EditFixture fixture,
        ApplySourceEditCommand command,
        byte[] bytes,
        CancellationToken ct,
        string? obstacle = null)
    {
        var creationId = MutationId.New();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var creation = new MutationCreationContent(creationId, "Recovered.cs", bytes.LongLength, hash, bytes);
        if (obstacle == "hash")
        {
            creation = creation with { Bytes = Encoding.UTF8.GetBytes("corrupt") };
        }
        else if (obstacle == "length")
        {
            creation = creation with { Length = bytes.LongLength + 1 };
        }
        else if (obstacle == "subset")
        {
            creation = creation with { MutationId = MutationId.New() };
        }

        List<MutationEndpointSnapshot> endpoints =
        [
            new("Example.cs", Hash("class Example { }"), Hash("class Changed { }")),
            new("Two.cs", Hash("class Two { }"), Hash("class TwoChanged { }")),
            new("Three.cs", Hash("class Three { }"), Hash("class ThreeChanged { }")),
            new("Recovered.cs", obstacle == "replacement" ? Hash("original") : null, hash),
        ];
        List<MutationCreationContent> creations = [creation];
        List<MutationId> applied = [MutationId.New(), MutationId.New(), MutationId.New(), creationId];
        if (obstacle == "second-corrupt")
        {
            var secondId = MutationId.New();
            applied.Add(secondId);
            endpoints.Add(new("Second.cs", null, Hash("second")));
            creations.Add(new(secondId, "Second.cs", 6, Hash("second"), Encoding.UTF8.GetBytes("broken")));
        }

        // Journal the complete effect before simulating only its already-published file changes.
        var snapshot = new MutationEffectSnapshot(MutationSetId.New(), applied, endpoints);
        var artifact = await fixture.Artifacts.PublishAsync(fixture.SessionId, "mutationEffectSnapshot", JsonSerializer.Serialize(snapshot), ct);
        var record = new MutationEffectRecord
        {
            EffectId = command.EffectId,
            SessionId = command.SessionId,
            RunId = command.RunId,
            WorkspaceId = command.WorkspaceId,
            RepositoryIdentity = RepositoryIdentity.Create(fixture.Repository),
            RequestIdentity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command.Instructions))),
            MutationSetId = snapshot.MutationSetId,
            SnapshotArtifact = artifact,
            CreationContent = obstacle == "legacy" ? null : creations,
        };
        Assert.True(await fixture.Store.TryBeginEffectAsync(record, ct));
        await File.WriteAllTextAsync(fixture.SourcePath, obstacle == "unexpected" ? "external" : "class Changed { }", ct);
        await File.WriteAllTextAsync(Path.Combine(fixture.Repository, "Two.cs"), "class TwoChanged { }", ct);
        await File.WriteAllTextAsync(Path.Combine(fixture.Repository, "Three.cs"), "class ThreeChanged { }", ct);
        if (obstacle == "directory")
        {
            Directory.CreateDirectory(Path.Combine(fixture.Repository, "Recovered.cs"));
        }

        return record;
    }

    private static async Task<IReadOnlyList<(string Path, byte[] Content, DateTime Modified)>> CaptureFinalFilesAsync(EditFixture fixture, CancellationToken ct)
    {
        var result = new List<(string Path, byte[] Content, DateTime Modified)>();
        foreach (var path in new[] { "Example.cs", "Two.cs", "Three.cs" })
        {
            var fullPath = Path.Combine(fixture.Repository, path);
            File.SetLastWriteTimeUtc(fullPath, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            result.Add((path, await File.ReadAllBytesAsync(fullPath, ct), File.GetLastWriteTimeUtc(fullPath)));
        }

        return result;
    }
}
