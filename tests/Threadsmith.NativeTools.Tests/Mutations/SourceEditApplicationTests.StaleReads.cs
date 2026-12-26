namespace Threadsmith.NativeTools.Tests.Mutations;

using Microsoft.Extensions.Configuration;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

// Checks that edit_source rejects plans based on file contents that changed after the agent read them.
public sealed partial class SourceEditApplicationTests
{
    /// <summary>A parallel agent's edit makes another agent's earlier read stale until that agent reads again.</summary>
    [Fact]
    public async Task EditSource_RejectsEditAfterAnotherAgentChangedTheReadFile()
    {
        // Arrange: two agents in one operation read the same file.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var edit = new SourceEditTool(fixture.Application, TestPromptLoader.Instance);
        var first = RunId.New();
        var second = RunId.New();
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, first), ct);
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, second), ct);

        // Act: the second agent edits first; the first agent's anchor text still matches.
        var winner = await edit.ExecuteAsync(CreateStaleReadEdit("Example", "Changed"), CreateStaleReadContext(fixture, scope, second), ct);
        var stale = await edit.ExecuteAsync(CreateStaleReadEdit("{ }", "{ int Value; }"), CreateStaleReadContext(fixture, scope, first), ct);

        // Assert: the stale plan is rejected without writing.
        Assert.Equal(SourceEditStatus.Applied, winner.Value.Status);
        Assert.Equal(SourceEditStatus.Conflict, stale.Value.Status);
        Assert.Contains("'Example.cs' changed or was removed before the edit could be completed", stale.Value.Detail, StringComparison.Ordinal);
        Assert.Equal("class Changed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));

        // A fresh read admits the retry, and the agent's own edit keeps its observation current.
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, first), ct);
        var retry = await edit.ExecuteAsync(CreateStaleReadEdit("{ }", "{ int Value; }"), CreateStaleReadContext(fixture, scope, first), ct);
        var followUp = await edit.ExecuteAsync(CreateStaleReadEdit("Value", "Count"), CreateStaleReadContext(fixture, scope, first), ct);
        Assert.Equal(SourceEditStatus.Applied, retry.Value.Status);
        Assert.Equal(SourceEditStatus.Applied, followUp.Value.Status);
        Assert.Equal("class Changed { int Count; }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
    }

    /// <summary>An external change rejects an agent that read the file, while an agent that never read it may still edit.</summary>
    [Fact]
    public async Task EditSource_RejectsEditAfterExternalChangeButAllowsUnreadFile()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var edit = new SourceEditTool(fixture.Application, TestPromptLoader.Instance);
        var reader = RunId.New();
        var unread = RunId.New();
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, reader), ct);
        await File.WriteAllTextAsync(fixture.SourcePath, "class Example { int External; }", ct);

        // Act
        var stale = await edit.ExecuteAsync(CreateStaleReadEdit("Example", "Changed"), CreateStaleReadContext(fixture, scope, reader), ct);
        var blind = await edit.ExecuteAsync(CreateStaleReadEdit("Example", "Changed"), CreateStaleReadContext(fixture, scope, unread), ct);

        // Assert
        Assert.Equal(SourceEditStatus.Conflict, stale.Value.Status);
        Assert.Equal(SourceEditStatus.Applied, blind.Value.Status);
        Assert.Equal("class Changed { int External; }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
    }

    [Fact]
    public async Task EditSource_UnreadExistingFileWriteEstablishesObservation()
    {
        // Arrange: do not read the existing file before the first edit.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var run = RunId.New();
        var edit = new SourceEditTool(fixture.Application, TestPromptLoader.Instance);
        var context = CreateStaleReadContext(fixture, scope, run);
        var tracker = Assert.IsType<FileReadTracker>(FileReadTracker.For(context.Invocation));
        Assert.Null(tracker.GetObserved(run, fixture.SourcePath));

        // Act: author the file without a read, then change it outside the tools.
        var authored = await edit.ExecuteAsync(CreateStaleReadEdit("Example", "Authored"), context, ct);
        Assert.Equal(SourceEditStatus.Applied, authored.Value.Status);
        Assert.Equal(Hash("class Authored { }"), tracker.GetObserved(run, fixture.SourcePath), ignoreCase: true);
        await File.WriteAllTextAsync(fixture.SourcePath, "class Authored { int External; }", ct);
        var stale = await edit.ExecuteAsync(CreateStaleReadEdit("Authored", "FollowUp"), CreateStaleReadContext(fixture, scope, run), ct);

        // Assert: the matching anchor does not permit a stale follow-up write.
        Assert.Equal(SourceEditStatus.Conflict, stale.Value.Status);
        Assert.Contains("'Example.cs' changed or was removed before the edit could be completed", stale.Value.Detail, StringComparison.Ordinal);
        Assert.Equal("class Authored { int External; }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Equal(1, fixture.Commits.Count);
    }

    [Fact]
    public async Task EditSource_RenameRejectsStaleExpandedReferenceFile()
    {
        // Arrange: create the reference through the real tool so its baseline is registered.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var semantic = new ExpandedRenameEngine();
        var edit = new SourceEditTool(fixture.CreateApplication(semanticMutations: semantic), TestPromptLoader.Instance);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var first = RunId.New();
        var second = RunId.New();
        var seed = await edit.ExecuteAsync(
            new SourceEditInput
            {
                Rationale = "Create a reference for the rename.",
                Mutations = [new CreateFileMutationProposal { RelativePath = "Reference.cs", Content = new() { Text = "Example Value;" } }],
            },
            CreateStaleReadContext(fixture, scope, second),
            ct);
        Assert.Equal(SourceEditStatus.Applied, seed.Value.Status);
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, first), ct);
        await read.ExecuteAsync(new ReadFileInput { Path = "Reference.cs" }, CreateStaleReadContext(fixture, scope, first), ct);

        // Act: another run changes the secondary file, but leaves both rename anchors intact.
        var winner = await edit.ExecuteAsync(
            new SourceEditInput
            {
                Rationale = "Add a comment to the reference file.",
                Mutations = [new ReplaceTextMutationProposal { RelativePath = "Reference.cs", ExpectedText = "Value;", ReplacementText = "Value; // changed" }],
            },
            CreateStaleReadContext(fixture, scope, second),
            ct);
        var stale = await edit.ExecuteAsync(
            new SourceEditInput
            {
                Rationale = "Rename Example and its references.",
                Mutations = [new RenameSymbolMutationProposal { RelativePath = "Example.cs", RelatedSymbolId = "T:Example", ReplacementText = "Renamed" }],
            },
            CreateStaleReadContext(fixture, scope, first),
            ct);

        // Assert: materialization used the current baseline, but the first run has a stale view of the reference.
        Assert.Equal(SourceEditStatus.Applied, winner.Value.Status);
        Assert.Equal(1, semantic.RenameCount);
        Assert.Equal(Hash("Example Value; // changed"), semantic.ReferenceBaselineSha256, ignoreCase: true);
        Assert.Equal(SourceEditStatus.Conflict, stale.Value.Status);
        Assert.Contains("'Reference.cs' changed or was removed before the edit could be completed", stale.Value.Detail, StringComparison.Ordinal);
        Assert.Equal("class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Equal("Example Value; // changed", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "Reference.cs"), ct));
        Assert.Equal(2, fixture.Commits.Count);
    }

    [Fact]
    public async Task EditSource_RenameAcceptsFreshReadOfExternallyChangedExpandedEndpoint()
    {
        // Arrange: register a reference in the baseline, then change only its byte encoding outside the host.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var semantic = new ExpandedRenameEngine();
        var edit = new SourceEditTool(fixture.CreateApplication(semanticMutations: semantic), TestPromptLoader.Instance);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var context = CreateStaleReadContext(fixture, scope, RunId.New());
        var seed = await edit.ExecuteAsync(
            new SourceEditInput
            {
                Rationale = "Create a reference for the rename.",
                Mutations = [new CreateFileMutationProposal { RelativePath = "Reference.cs", Content = new() { Text = "Example Value;" } }],
            },
            context,
            ct);
        Assert.Equal(SourceEditStatus.Applied, seed.Value.Status);
        var reference = Path.Combine(fixture.Repository, "Reference.cs");
        await File.WriteAllTextAsync(reference, "Example Value;", new System.Text.UTF8Encoding(true), ct);
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, context, ct);
        await read.ExecuteAsync(new ReadFileInput { Path = "Reference.cs" }, context, ct);

        // Act: the fresh read must not be rejected against the reference's old baseline identity.
        var renamed = await edit.ExecuteAsync(
            new SourceEditInput
            {
                Rationale = "Rename using freshly read reference bytes.",
                Mutations = [new RenameSymbolMutationProposal { RelativePath = "Example.cs", RelatedSymbolId = "T:Example", ReplacementText = "Renamed" }],
            },
            CreateStaleReadContext(fixture, scope, context.RunId),
            ct);

        // Assert: refreshed endpoints retain their encoding and both requested edits are published.
        Assert.Equal(SourceEditStatus.Applied, renamed.Value.Status);
        Assert.Equal("class Renamed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Equal("Renamed Value;", await File.ReadAllTextAsync(reference, ct));
        Assert.Equal(new byte[] { 239, 187, 191 }, (await File.ReadAllBytesAsync(reference, ct))[..3]);
    }

    [Fact]
    public async Task EditSource_BlocksArtifactPublicationUntilCommitThenRejectsStaleWriter()
    {
        // Arrange: both tools target the same Markdown file in one operation.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var edit = new SourceEditTool(fixture.Application, TestPromptLoader.Instance);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var configuration = new ConfigurationBuilder().Build();
        var write = new WriteFileTool(new WriteFileConfiguration(configuration, configuration, fixture.Repository), new UnusedStaleReadConversationStore(), TestPromptLoader.Instance);
        var first = RunId.New();
        var second = RunId.New();
        var seed = await edit.ExecuteAsync(
            new SourceEditInput
            {
                Rationale = "Create the shared notes file.",
                Mutations = [new CreateFileMutationProposal { RelativePath = "notes.md", Content = new() { Text = "original" } }],
            },
            CreateStaleReadContext(fixture, scope, first),
            ct);
        Assert.Equal(SourceEditStatus.Applied, seed.Value.Status);
        await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, CreateStaleReadContext(fixture, scope, first), ct);
        await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, CreateStaleReadContext(fixture, scope, second), ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Hold publication at an explicit commit boundary.
        fixture.Commits.WriteOverride = async (command, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return await fixture.Workspace.CommitAsync(command.MutationSetId, command.Approval, token);
        };

        // Act: hold the source commit, then start the competing artifact write.
        var sourceWrite = edit.ExecuteAsync(
            new SourceEditInput
            {
                Rationale = "Update the notes through the source writer.",
                Mutations = [new ReplaceTextMutationProposal { RelativePath = "notes.md", ExpectedText = "original", ReplacementText = "source winner" }],
            },
            CreateStaleReadContext(fixture, scope, first),
            ct);
        Task<ToolExecution<WriteFileOutput>>? artifactWrite = null;
        IOException? rejected = null;
        var notes = Path.Combine(fixture.Repository, "notes.md");
        try
        {
            await Task.WhenAny(entered.Task, sourceWrite).WaitAsync(ct);
            Assert.True(entered.Task.IsCompletedSuccessfully);
            Assert.False(sourceWrite.IsCompleted);
            artifactWrite = write.ExecuteAsync(new WriteFileInput("notes.md", "artifact loser", Overwrite: true), CreateStaleReadContext(fixture, scope, second), ct);
            Assert.False(artifactWrite.IsCompleted);
            Assert.Collection(
                Directory.EnumerateFiles(fixture.Repository).Select(path => Path.GetFileName(path)).OrderBy(name => name, StringComparer.Ordinal),
                name => Assert.Equal("Example.cs", name),
                name => Assert.Equal("notes.md", name));
            Assert.Equal("original", await File.ReadAllTextAsync(notes, ct));
        }
        finally
        {
            // Always release and join both calls before the fixture removes its files.
            release.TrySetResult();
            var pending = new List<Task> { sourceWrite };

            // Join the artifact write if it started.
            if (artifactWrite is not null)
            {
                pending.Add(artifactWrite);
            }

            try
            {
                await Task.WhenAll(pending);
            }
            catch (IOException exception)
            {
                rejected = exception;
            }
        }

        // Assert: the source write wins and the queued stale artifact cannot replace its bytes.
        Assert.Equal(SourceEditStatus.Applied, (await sourceWrite).Value.Status);
        Assert.NotNull(artifactWrite);
        Assert.True(artifactWrite.IsFaulted);
        Assert.Contains("'notes.md' changed or was removed after you last read it", Assert.IsType<IOException>(rejected).Message, StringComparison.Ordinal);
        Assert.Equal("source winner", await File.ReadAllTextAsync(notes, ct));
        Assert.Equal(2, fixture.Commits.Count);
    }

    private static ToolExecutionContext CreateStaleReadContext(EditFixture fixture, ToolOperationScope scope, RunId runId)
    {
        // Bind observations to the shared operation and the requesting run.
        return new(ToolInvocationId.New(), fixture.SessionId, runId, new ToolInvocationContext
        {
            RepositoryPath = fixture.Repository,
            WorkspaceId = fixture.WorkspaceId,
            TrustLevel = RepositoryTrustLevel.TrustedMutation,
            RequestedBy = "model",
            OperationScope = scope,
        });
    }

    private static SourceEditInput CreateStaleReadEdit(string expected, string replacement)
    {
        return new()
        {
            Rationale = "Apply the requested source edit.",
            Mutations = [new ReplaceTextMutationProposal { RelativePath = "Example.cs", ExpectedText = expected, ReplacementText = replacement }],
        };
    }

    private sealed class ExpandedRenameEngine : ISemanticMutationEngine
    {
        private static readonly string[] _paths = ["Example.cs", "Reference.cs"];

        public int RenameCount { get; private set; }

        public string? ReferenceBaselineSha256 { get; private set; }

        public Task<SemanticMutationResult> RenameSymbolAsync(RenameSymbolMutationRequest request, CancellationToken cancellationToken = default)
        {
            // Emit concrete declaration and reference edits against the host baseline, without starting Roslyn.
            cancellationToken.ThrowIfCancellationRequested();
            RenameCount++;
            ReferenceBaselineSha256 = request.Baseline.Files.Single(file => file.RelativePath == "Reference.cs").Sha256;
            var mutations = _paths.Select(path => new Mutation
            {
                MutationId = MutationId.New(),
                Type = MutationType.ReplaceText,
                RelativePath = path,
                BaselineSha256 = request.Baseline.Files.Single(file => file.RelativePath == path).Sha256,
                StartOffset = path == "Example.cs" ? 6 : 0,
                Length = "Example".Length,
                ExpectedText = "Example",
                ReplacementText = request.NewName,
                RelatedSymbolId = request.SymbolId,
            }).ToArray();

            // Keep the real materializer responsible for range checks and endpoint expansion.
            var set = new MutationSet
            {
                MutationSetId = MutationSetId.New(),
                SessionId = request.SessionId,
                RunId = request.RunId,
                WorkspaceId = request.WorkspaceId,
                BaselineCapturedAt = request.Baseline.CapturedAt,
                Mutations = mutations,
                Rationale = request.Rationale,
            };
            return Task.FromResult(new SemanticMutationResult(set, [], SemanticConfidenceLevel.PartialCompilation));
        }

        public Task<SemanticMutationResult> ReplaceSyntaxNodeAsync(SyntaxReplacementMutationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class UnusedStaleReadConversationStore : IConversationStore
    {
        public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(SessionId sessionId, IReadOnlyCollection<ConversationMessageId> messageIds, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ConversationMessage> ArchiveMessageAsync(ConversationMessage message, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ConversationStateSnapshot> GetSnapshotAsync(SessionId sessionId, bool includeBodies = true, ConversationHistoryWindow? historyWindow = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> RemoveMessageBodiesOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SetModeAsync(SessionId sessionId, ConversationContextMode mode, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
