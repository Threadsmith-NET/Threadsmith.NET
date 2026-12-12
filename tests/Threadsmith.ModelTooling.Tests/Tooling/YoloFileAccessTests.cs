namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

/// <summary>Checks session-only filesystem permission bypass and retained boundaries.</summary>
public static class YoloFileAccessTests
{
    /// <summary>The same restrictive policy and contexts apply again after YOLO is off.</summary>
    [Fact]
    public static async Task FileAccessRestoresRestrictionsAfterYoloIsOffAsync()
    {
        // Keep the policy, tool instances, and invocation fixed across both transitions.
        using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        var external = fixture.Write(fixture.External, "document.txt", "needle external");
        fixture.Write(fixture.Repository, "AGENTS.md", "needle protected");
        fixture.Write(fixture.Repository, "obj/hidden.txt", "needle excluded");
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var list = new ListFilesTool(TestPromptLoader.Instance);
        var search = new SearchTextTool(TestPromptLoader.Instance);
        var write = fixture.CreateWriteTool();
        var policy = new DefaultPolicyEngine();
        var snapshot = fixture.Binding.Current;

        // Check both admission and actual I/O, not permission decisions alone.
        foreach (var enabled in new[] { false, true, false })
        {
            Assert.True(fixture.Binding.YoloMode.TrySetEnabled(enabled));
            foreach (var path in new[] { external, "AGENTS.md" })
            {
                var readInput = new ReadFileInput { Path = path };
                var listInput = new ListFilesInput { Path = path };
                var searchInput = new SearchTextInput { Path = path, Query = "needle" };
                var writeInput = new WriteFileInput(path, "needle replacement", Overwrite: true);
                Assert.Equal(enabled, policy.Evaluate(read, readInput, fixture.Context.Invocation).IsAllowed);
                Assert.Equal(enabled, policy.Evaluate(list, listInput, fixture.Context.Invocation).IsAllowed);
                Assert.Equal(enabled, policy.Evaluate(search, searchInput, fixture.Context.Invocation).IsAllowed);
                Assert.Equal(enabled, policy.Evaluate(write, writeInput, fixture.Context.Invocation).IsAllowed);
                if (!enabled)
                {
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => read.ExecuteAsync(readInput, fixture.Context, ct));
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => list.ExecuteAsync(listInput, fixture.Context, ct));
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => search.ExecuteAsync(searchInput, fixture.Context, ct));
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => write.ExecuteAsync(writeInput, fixture.Context, ct));
                    continue;
                }

                // Verify successful reads and writes reach the intended file.
                Assert.Contains("needle", Assert.Single((await read.ExecuteAsync(readInput, fixture.Context, ct)).Value.Lines));
                Assert.Single((await list.ExecuteAsync(listInput, fixture.Context, ct)).Value.Files);
                Assert.Single((await search.ExecuteAsync(searchInput, fixture.Context, ct)).Value.Matches);
                await write.ExecuteAsync(writeInput, fixture.Context, ct);
                Assert.Equal("needle replacement", await File.ReadAllTextAsync(Path.GetFullPath(path, fixture.Repository), ct));
            }

            // Recursive traversal must include normally excluded directories only while YOLO is on.
            var listing = await list.ExecuteAsync(new ListFilesInput(), fixture.Context, ct);
            var matches = await search.ExecuteAsync(new SearchTextInput { Query = "needle" }, fixture.Context, ct);
            Assert.Equal(enabled, listing.Value.Files.Any(file => file.Path == "obj/hidden.txt"));
            Assert.Equal(enabled, matches.Value.Matches.Any(match => match.Path == "obj/hidden.txt"));
            Assert.Equal(enabled, listing.Value.Files.Any(file => file.Path == "AGENTS.md"));
            Assert.Equal(enabled, matches.Value.Matches.Any(match => match.Path == "AGENTS.md"));
            Assert.Same(snapshot, fixture.Binding.Current);
            Assert.Empty(snapshot.ReadFolders);
            Assert.Empty(snapshot.WriteFolders);
            Assert.Equal(17, snapshot.MutationConsentRevision);
        }
    }

    /// <summary>Both search engines preserve external identity for directory and file requests.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task ExternalSearchKeepsAbsoluteIdentityAndReadBackAsync(bool useRipgrep)
    {
        // A basename-only result would read the repository decoy instead of the external document.
        using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        var document = fixture.Write(fixture.External, "nested/document.txt", "header\nprefix needle external\n");
        var decoy = fixture.Write(fixture.Repository, "document.txt", "repository decoy");
        var sibling = fixture.Write(fixture.External, "nested/other.txt", "not a match");
        var manager = new RecordingSearchProcessManager(document, decoy, sibling);
        var search = new SearchTextTool(TestPromptLoader.Instance, processManager: useRipgrep ? manager : null, ripgrepExecutable: "fake-rg");
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        Assert.True(fixture.Binding.YoloMode.TrySetEnabled(true));

        // Directory and explicit-file search use different process roots and scope checks.
        foreach (var path in new[] { Path.GetDirectoryName(document), document })
        {
            var input = new SearchTextInput { Path = path, Query = "needle" };
            Assert.True(new DefaultPolicyEngine().Evaluate(search, input, fixture.Context.Invocation).IsAllowed);
            var result = await search.ExecuteAsync(input, fixture.Context, ct);
            var match = Assert.Single(result.Value.Matches);
            Assert.Equal(document, match.Path);
            Assert.True(Path.IsPathFullyQualified(match.Path));
            Assert.Equal(2, match.Line);
            Assert.Equal(8, match.Column);
            Assert.Equal("prefix needle external", match.Text);
            Assert.Equal(new ToolProvenanceSource("file", document, "L2"), Assert.Single(result.Sources));
            Assert.False(result.Value.IsTruncated);
            var content = await read.ExecuteAsync(new ReadFileInput { Path = match.Path }, fixture.Context, ct);
            Assert.Equal(document, content.Value.Path);
            Assert.Equal(["header", "prefix needle external"], content.Value.Lines);
        }

        // The fake supplies out-of-scope records; only the requested document can survive projection.
        Assert.Equal(useRipgrep ? 2 : 0, manager.Requests.Count);
        Assert.All(manager.Requests, request =>
        {
            Assert.Equal("fake-rg", request.FileName);
            Assert.Equal(ProcessRequestOrigin.Host, request.Origin);
            Assert.Equal(Path.GetDirectoryName(document), request.WorkingDirectory);
            Assert.Contains("--fixed-strings", request.Arguments);
            Assert.Contains("--no-ignore", request.Arguments);
        });
        if (useRipgrep)
        {
            Assert.Equal(".", manager.Requests[0].Arguments[^1]);
            Assert.Equal("document.txt", manager.Requests[1].Arguments[^1]);
        }
    }

    /// <summary>YOLO does not enable denied tools or remove overwrite and child scope checks.</summary>
    [Fact]
    public static async Task YoloRetainsOverwriteToolDenialAndChildScopeAsync()
    {
        // Overwrite remains opt-in even when external writes need no folder grant.
        using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        var destination = fixture.Write(fixture.External, "existing.txt", "original");
        var write = fixture.CreateWriteTool();
        Assert.True(fixture.Binding.YoloMode.TrySetEnabled(true));
        await Assert.ThrowsAsync<IOException>(() => write.ExecuteAsync(new WriteFileInput(destination, "replacement"), fixture.Context, ct));
        Assert.Equal("original", await File.ReadAllTextAsync(destination, ct));

        // Shared-workspace children still need direct-write permission and an admitted mutation path.
        var child = fixture.Context with
        {
            Invocation = fixture.Context.Invocation with
            {
                IsChildAgent = true,
                ChildAssignmentMode = AgentRunMode.SharedWorkspace,
                ChildDeclaredToolIds = ["write_file"],
                ChildMutationRoots = ["allowed"],
                AllowDirectWrites = false,
            },
        };
        var outside = new WriteFileInput("outside.txt", "forbidden");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => write.ExecuteAsync(outside, child, ct));
        child = child with { Invocation = child.Invocation with { AllowDirectWrites = true } };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => write.ExecuteAsync(outside, child, ct));
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "outside.txt")));
        await write.ExecuteAsync(new WriteFileInput("allowed/child.txt", "allowed"), child, ct);
        Assert.Equal("allowed", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "allowed/child.txt"), ct));

        // Use the ordinary registry and pipeline to prove an explicit tool denial wins over YOLO.
        fixture.Binding.Publish(fixture.Binding.Current with { Generation = 2, DeniedTools = ["write_file"] });
        var invocation = fixture.Context.Invocation with { SecurityPolicy = fixture.Binding.Current };
        var input = new WriteFileInput("denied.txt", "forbidden");
        var policy = new DefaultPolicyEngine();
        Assert.False(policy.Evaluate(write, input, invocation).IsAllowed);
        await using var events = new DomainEventStream();
        var pipeline = new ToolInvocationPipeline(
            new ToolRegistry([write]),
            policy,
            new CommandPolicyCoordinator(),
            events,
            new SecretOutputSanitizer(),
            NullLogger<ToolInvocationPipeline>.Instance,
            timeProvider: new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        var result = await pipeline.InvokeAsync(
            new ToolInvocationRequest
            {
                SessionId = fixture.Context.SessionId,
                RunId = fixture.Context.RunId,
                ToolId = "write_file",
                ArgumentsJson = JsonSerializer.Serialize(input),
                Context = invocation,
            },
            ct);
        Assert.False(result.Succeeded);
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "denied.txt")));
    }

    /// <summary>Child ceilings reject linked publication endpoints while the parent keeps unrestricted YOLO access.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task YoloChildCannotWriteThroughDirectoryLinksAsync(bool linkIsAssignmentRoot)
    {
        // Put the link either at the frozen root or beneath it, targeting a fixture-owned external directory.
        using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        var link = Path.Combine(fixture.Repository, linkIsAssignmentRoot ? "allowed" : "allowed/linked");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try
        {
            await CreateDirectoryLinkAsync(link, fixture.External, ct);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"Symbolic-link creation is unavailable: {exception.GetType().Name}.");
        }

        // Both ordinary admission and the atomic writer's revalidation use the same child scope.
        try
        {
            Assert.True(fixture.Binding.YoloMode.TrySetEnabled(true));
            var write = fixture.CreateWriteTool();
            var input = new WriteFileInput(Path.Combine(link, "result.txt"), "parent");
            var child = fixture.Context with
            {
                Invocation = fixture.Context.Invocation with
                {
                    IsChildAgent = true,
                    ChildAssignmentMode = AgentRunMode.SharedWorkspace,
                    ChildDeclaredToolIds = ["write_file"],
                    ChildMutationRoots = ["allowed"],
                    AllowDirectWrites = true,
                },
            };
            Assert.False(new DefaultPolicyEngine().Evaluate(write, input, child.Invocation).IsAllowed);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => write.ExecuteAsync(input, child, ct));
            Assert.False(File.Exists(Path.Combine(fixture.External, "result.txt")));

            // No child scope is imposed on the parent, including its linked external destination.
            await write.ExecuteAsync(input, fixture.Context, ct);
            Assert.Equal("parent", await File.ReadAllTextAsync(Path.Combine(fixture.External, "result.txt"), ct));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static async Task CreateDirectoryLinkAsync(string link, string target, CancellationToken cancellationToken)
    {
        // Unix supports unprivileged symbolic links; Windows junctions need no developer-mode grant.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // Reuse the repository's explicit mklink pattern with drained pipes and caller cancellation.
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", Path.GetFullPath(link), Path.GetFullPath(target) })
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        Assert.True(process.Start());
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(output, error);
            throw;
        }

        Assert.True(process.ExitCode == 0, await output + await error);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;

        public Fixture()
        {
            // Keep both roots under one owned physical temporary directory.
            _root = Directory.CreateDirectory(Path.Combine(TestTemporaryPath.PhysicalPath(), "threadsmith-yolo-files-" + Guid.NewGuid().ToString("N"))).FullName;
            Repository = Directory.CreateDirectory(Path.Combine(_root, "repository")).FullName;
            External = Directory.CreateDirectory(Path.Combine(_root, "external")).FullName;
            Binding = new SessionPolicyBinding();
            Binding.Publish(new EffectiveSessionPolicy
            {
                BindingId = Guid.NewGuid(),
                Generation = 1,
                RepositoryPath = Repository,
                Fingerprint = "yolo-files",
                MaximumTrust = RepositoryTrustLevel.TrustedRead,
                ReadFolders = [],
                WriteFolders = [],
                MutationRoots = [],
                ProhibitedPaths = ["AGENTS.md", "obj/**"],
                MutationConsentRevision = 17,
            });

            // Reuse one invocation so transitions cannot pass through replacement authority.
            Context = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), new ToolInvocationContext
            {
                RepositoryPath = Repository,
                TrustLevel = RepositoryTrustLevel.TrustedRead,
                RequestedBy = "test",
                ApprovedRoots = ["."],
                ProhibitedPaths = Binding.Current.ProhibitedPaths,
                SecurityPolicy = Binding.Current,
                PolicyBinding = Binding,
            });
        }

        public string Repository { get; }

        public string External { get; }

        public SessionPolicyBinding Binding { get; }

        public ToolExecutionContext Context { get; }

        public WriteFileTool CreateWriteTool()
        {
            var configuration = new ConfigurationBuilder().Build();
            return new WriteFileTool(new WriteFileConfiguration(configuration, configuration, Repository), new UnusedConversationStore(), TestPromptLoader.Instance);
        }

        public void Dispose()
        {
            // Refuse cleanup outside this fixture's owned root.
            if (!Path.GetFileName(_root).StartsWith("threadsmith-yolo-files-", StringComparison.Ordinal)
                || !string.Equals(Path.GetDirectoryName(_root), TestTemporaryPath.PhysicalPath(), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Unexpected fixture cleanup root.");
            }

            Directory.Delete(_root, recursive: true);
        }

        internal string Write(string root, string relativePath, string content)
        {
            Assert.True(root == Repository || root == External);
            var path = Path.GetFullPath(relativePath, root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }
    }

    private sealed class RecordingSearchProcessManager : IProcessManager
    {
        private readonly string _document;
        private readonly string _decoy;
        private readonly string _sibling;

        public RecordingSearchProcessManager(string document, string decoy, string sibling)
        {
            _document = document;
            _decoy = decoy;
            _sibling = sibling;
        }

        public IReadOnlyList<ActiveProcessInfo> ActiveProcesses => [];

        internal List<ProcessExecutionRequest> Requests { get; } = [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            // Return completed synthetic output; never launch a process or install a deadline.
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            var paths = request.Arguments[^1] == "." ? new[] { _document, _decoy } : [_document, _decoy, _sibling];
            var records = paths.Select(path => JsonSerializer.Serialize(new
            {
                type = "match",
                data = new
                {
                    path = new { text = Path.GetRelativePath(request.WorkingDirectory, path) },
                    lines = new { text = "prefix needle external\n" },
                    line_number = 2,
                    submatches = new[] { new { start = 7, end = 13 } },
                },
            }));
            return Task.FromResult(new ProcessExecutionResult(42, 0, string.Join('\n', records) + "\n", string.Empty, false, false, false, TimeSpan.Zero));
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
