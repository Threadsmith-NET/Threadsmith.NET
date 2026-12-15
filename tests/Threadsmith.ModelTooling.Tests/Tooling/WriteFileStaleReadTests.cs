namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Security.Cryptography;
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

    /// <summary>An image artifact cannot replace newer bytes at the path from which it was read.</summary>
    [Fact]
    public static async Task WriteFileRejectsImageOverwriteAfterExternalReplacementAsync()
    {
        // Arrange: keep the image read and artifact export in the same session and run.
        var ct = TestContext.Current.CancellationToken;
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "diagram.png");
            var original = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGP4z8AARAwQCgAf7gP9i18U1AAAAABJRU5ErkJggg==");
            var replacement = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9h8AAAAASUVORK5CYII=");
            await File.WriteAllBytesAsync(path, original, ct);
            await using var scope = new ToolOperationScope(ct);
            var context = CreateContext(root, scope, RunId.New());
            var artifacts = new MemoryImageStore();
            var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer(), artifacts: artifacts);
            var write = CreateWriteTool(root, artifacts);
            var result = await read.ExecuteAsync(new ReadFileInput { Path = "diagram.png" }, context, ct);
            var image = Assert.IsType<ImageArtifact>(result.Value.Image);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original)), result.Value.ContentDigest);

            // Act: replace the image outside the tool, then try to export the old artifact to that path.
            await File.WriteAllBytesAsync(path, replacement, ct);
            var error = await Assert.ThrowsAsync<IOException>(() =>
                write.ExecuteAsync(new WriteFileInput("diagram.png", Overwrite: true, ArtifactId: image.Id), context, ct));

            // Assert: reject the stale overwrite and keep all replacement bytes.
            Assert.Contains("'diagram.png' changed or was removed after you last read it", error.Message, StringComparison.Ordinal);
            Assert.Equal(replacement, await File.ReadAllBytesAsync(path, ct));

            // The same session can still export the artifact to a different path with its exact original bytes.
            await write.ExecuteAsync(new WriteFileInput("copy.png", ArtifactId: image.Id), context, ct);
            Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(root, "copy.png"), ct));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Contending writers wait for the shared mutation lease, then only one can replace their shared read.</summary>
    [Fact]
    public static async Task WriteFileSerializesContendingWritersAndRejectsTheStaleWriterAsync()
    {
        // Arrange: both runs observe the same bytes before either writer can enter publication.
        var ct = TestContext.Current.CancellationToken;
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "notes.md");
            await File.WriteAllTextAsync(path, "original", ct);
            await using var scope = new ToolOperationScope(ct);
            var first = CreateContext(root, scope, RunId.New());
            var second = CreateContext(root, scope, RunId.New());
            var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
            var write = CreateWriteTool(root);
            await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, first, ct);
            await read.ExecuteAsync(new ReadFileInput { Path = "notes.md" }, second, ct);
            var tracker = Assert.IsType<FileReadTracker>(FileReadTracker.For(first.Invocation));
            using var heldLease = await tracker.AcquireMutationAsync(ct);

            // Act: start both calls while the mutation lease is held. No timer or scheduler delay controls the order.
            var firstWrite = write.ExecuteAsync(new WriteFileInput("notes.md", "from first", Overwrite: true), first, ct);
            var secondWrite = write.ExecuteAsync(new WriteFileInput("notes.md", "from second", Overwrite: true), second, ct);
            IOException? failure = null;
            try
            {
                Assert.False(firstWrite.IsCompleted);
                Assert.False(secondWrite.IsCompleted);
                Assert.Single(Directory.EnumerateFiles(root));
                Assert.Equal("original", await File.ReadAllTextAsync(path, ct));
            }
            finally
            {
                // Release both writers and join them even if an assertion fails, before root cleanup.
                heldLease.Dispose();
                try
                {
                    await Task.WhenAll(firstWrite, secondWrite);
                }
                catch (IOException exception)
                {
                    failure = exception;
                }
            }

            // Assert: exactly one write succeeds and the rejected writer cannot discard its bytes.
            Assert.NotEqual(firstWrite.IsCompletedSuccessfully, secondWrite.IsCompletedSuccessfully);
            var error = Assert.IsType<IOException>(failure);
            Assert.Contains("'notes.md' changed or was removed after you last read it", error.Message, StringComparison.Ordinal);
            Assert.Equal(firstWrite.IsCompletedSuccessfully ? "from first" : "from second", await File.ReadAllTextAsync(path, ct));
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

    private static WriteFileTool CreateWriteTool(string repository, IImageArtifactStore? artifacts = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        return new WriteFileTool(new WriteFileConfiguration(configuration, configuration, repository), new UnusedConversationStore(), TestPromptLoader.Instance, artifacts: artifacts);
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

    private sealed class MemoryImageStore : IImageArtifactStore
    {
        private readonly Dictionary<(SessionId SessionId, string Id), (ImageArtifact Artifact, byte[] Bytes)> _images = [];

        public async Task<ImageArtifact> StoreImageAsync(Stream content, SessionId sessionId, string source, string? responseId = null, long maximumBytes = ImageArtifactLimits.MaximumBytes, CancellationToken cancellationToken = default)
        {
            // Capture the complete stream so the test exercises both prefix rewind and original-byte hashing.
            await using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var bytes = buffer.ToArray();
            var artifact = new ImageArtifact
            {
                Id = Guid.NewGuid().ToString("N"),
                ContentHash = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                MediaType = "image/png",
                ByteLength = bytes.Length,
                Width = 2,
                Height = 2,
                Source = source,
                ResponseId = responseId,
            };

            // Keep session ownership at the artifact boundary without a database or a heavy host.
            _images.Add((sessionId, artifact.Id), (artifact, bytes));
            return artifact;
        }

        public Task<ImageArtifact> GetImageAsync(string artifactId, SessionId sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_images[(sessionId, artifactId)].Artifact);
        }

        public Task<ReadOnlyMemory<byte>> ReadImageAsync(ImageArtifact artifact, SessionId sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ReadOnlyMemory<byte>>(_images[(sessionId, artifact.Id)].Bytes);
        }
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
