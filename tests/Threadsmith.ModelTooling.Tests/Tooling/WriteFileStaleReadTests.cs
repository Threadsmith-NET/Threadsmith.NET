namespace Threadsmith.ModelTooling.Tests.Tooling;

using Microsoft.Extensions.Configuration;
using Threadsmith.Core;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

/// <summary>Checks that write_file rejects overwrites of files changed after the writing agent read them.</summary>
public static class WriteFileStaleReadTests
{
    /// <summary>A parallel agent's write makes another agent's earlier read stale until that agent reads again.</summary>
    [Fact]
    public static async Task WriteFileRejectsOverwriteAfterAnotherAgentChangedTheReadFileAsync()
    {
        // Arrange: two agents in one operation read the same file.
        var ct = TestContext.Current.CancellationToken;
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "notes.md");
            await File.WriteAllTextAsync(path, "original", ct);
            await using var scope = new ToolOperationScope(ct);
            var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
            var write = CreateWriteTool(root);
            var first = RunId.New();
            var second = RunId.New();
            await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, CreateContext(root, scope, first), ct);
            await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, CreateContext(root, scope, second), ct);

            // Act
            await write.ExecuteAsync(new WriteFileInput("notes.md", "from second", Overwrite: true), CreateContext(root, scope, second), ct);
            var error = await Assert.ThrowsAsync<IOException>(() =>
                write.ExecuteAsync(new WriteFileInput("notes.md", "from first", Overwrite: true), CreateContext(root, scope, first), ct));

            // Assert: the stale overwrite leaves the other agent's content in place.
            Assert.Contains("'notes.md' changed or was removed after you last read it", error.Message, StringComparison.Ordinal);
            Assert.Equal("from second", await File.ReadAllTextAsync(path, ct));

            // A fresh read admits the retry, and the agent's own write keeps its observation current.
            await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, CreateContext(root, scope, first), ct);
            await write.ExecuteAsync(new WriteFileInput("notes.md", "from first", Overwrite: true), CreateContext(root, scope, first), ct);
            await write.ExecuteAsync(new WriteFileInput("notes.md", "again", Overwrite: true), CreateContext(root, scope, first), ct);
            Assert.Equal("again", await File.ReadAllTextAsync(path, ct));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>An external change rejects an agent that read the file, while an agent that never read it may still overwrite.</summary>
    [Fact]
    public static async Task WriteFileRejectsOverwriteAfterExternalChangeButAllowsUnreadFileAsync()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "notes.md");
            await File.WriteAllTextAsync(path, "original", ct);
            await using var scope = new ToolOperationScope(ct);
            var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
            var write = CreateWriteTool(root);
            var reader = RunId.New();
            var unread = RunId.New();
            await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, CreateContext(root, scope, reader), ct);
            await File.WriteAllTextAsync(path, "edited in an IDE", ct);

            // Act and assert
            await Assert.ThrowsAsync<IOException>(() =>
                write.ExecuteAsync(new WriteFileInput("notes.md", "stale", Overwrite: true), CreateContext(root, scope, reader), ct));
            Assert.Equal("edited in an IDE", await File.ReadAllTextAsync(path, ct));
            await write.ExecuteAsync(new WriteFileInput("notes.md", "blind", Overwrite: true), CreateContext(root, scope, unread), ct);
            Assert.Equal("blind", await File.ReadAllTextAsync(path, ct));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRoot()
    {
        return Directory.CreateDirectory(Path.Combine(TestTemporaryPath.PhysicalPath(), "threadsmith-stale-write-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    private static WriteFileTool CreateWriteTool(string repository)
    {
        var configuration = new ConfigurationBuilder().Build();
        return new WriteFileTool(new WriteFileConfiguration(configuration, configuration, repository), new UnusedConversationStore(), TestPromptLoader.Instance);
    }

    private static ToolExecutionContext CreateContext(string repository, ToolOperationScope scope, RunId runId)
    {
        return new(ToolInvocationId.New(), SessionId.New(), runId, new ToolInvocationContext
        {
            RepositoryPath = repository,
            TrustLevel = RepositoryTrustLevel.TrustedRead,
            RequestedBy = "test",
            OperationScope = scope,
        });
    }

    private sealed class UnusedConversationStore : IConversationStore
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
