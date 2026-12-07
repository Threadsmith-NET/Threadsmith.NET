namespace Threadsmith.Architecture.Tests.Architecture;

using Microsoft.Extensions.Configuration;
using Threadsmith.App;
using Threadsmith.Core;
using TUIKit.Terminal;
using Xunit;

/// <summary>Checks startup resume grammar, shell quoting, and output after terminal restoration.</summary>
[Collection("TUIKit terminal")]
public static class SessionResumeCommandTests
{
    /// <summary>Resume is validated before side effects and never becomes conversational input.</summary>
    [Fact]
    public static void Resume_is_host_intent_and_requires_interactive_mode()
    {
        var id = SessionId.New();
        var parsed = CommandLineParser.Parse(["--tui", "--resume", id.Value.ToString("D")]);
        Assert.Null(parsed.Error);
        var options = Assert.IsType<CommandLineOptions>(parsed.Options);
        Assert.Equal(id, options.RequestedSession);
        Assert.Empty(options.RequestArguments);
        Assert.NotNull(CommandLineParser.Parse(["--resume", id.Value.ToString("D")]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume"]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume", "invalid"]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume", Guid.Empty.ToString("D")]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume", id.Value.ToString("D"), "--resume", id.Value.ToString("D")]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume", id.Value.ToString("D"), "--mcp", "list"]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume", id.Value.ToString("D"), "--codex-status"]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume", id.Value.ToString("D"), "request"]).Error);
    }

    /// <summary>Launcher and path arguments remain literal in PowerShell and POSIX shells.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Command_quotes_paths_and_handles_dotnet_and_apphost(bool windows)
    {
        var repository = Path.GetFullPath("repo O'Brien $value; `literal`");
        var session = Entry(repository);
        const string assembly = "host path/Threadsmith.App.dll";
        var command = SessionResumeCommand.Create(session, repository, "project path/app.sln", "dotnet", assembly, windows, "original repo/history.db", "original repo/artifacts");
        var escapedRepository = repository.Replace("'", windows ? "''" : "'\\''", StringComparison.Ordinal);
        Assert.Equal(
            (windows ? "& " : string.Empty)
                + $"'dotnet' '{assembly}' '--tui' '--repository' '{escapedRepository}' '--solution' 'project path/app.sln' '--resume' '{session.SessionId.Value:D}'"
                + " '--resume-database' 'original repo/history.db' '--resume-artifacts' 'original repo/artifacts'",
            command);
        var apphost = SessionResumeCommand.Create(session, repository, null, "host path/threadsmith", assembly, windows, "history.db", "artifacts");
        Assert.StartsWith((windows ? "& " : string.Empty) + "'host path/threadsmith' '--tui'", apphost, StringComparison.Ordinal);
        Assert.DoesNotContain(assembly, apphost, StringComparison.Ordinal);
        Assert.Null(SessionResumeCommand.Create(null, repository, null, "threadsmith", assembly, windows, "history.db", "artifacts"));
        Assert.Null(SessionResumeCommand.Create(session, Path.GetFullPath("different-repo"), null, "threadsmith", assembly, windows, "history.db", "artifacts"));
        Assert.Null(SessionResumeCommand.Create(session, repository, null, "threadsmith\nunsafe", assembly, windows, "history.db", "artifacts"));
    }

    /// <summary>Smart quotes and command separators stay inside each literal path argument.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void Command_preserves_smart_apostrophes_without_allowing_command_separators(bool windows)
    {
        const string payload = "O'Brien \u2018\u2019\u201A\u201B; Write-Output injected #";
        const string windowsLiteral = "'O''Brien \u2018\u2018\u2019\u2019\u201A\u201A\u201B\u201B; Write-Output injected #'";
        const string posixLiteral = "'O'\\''Brien \u2018\u2019\u201A\u201B; Write-Output injected #'";
        var repository = Path.GetFullPath(payload);
        var session = Entry(repository);

        var command = SessionResumeCommand.Create(session, repository, payload, payload, "app.dll", windows, payload, payload);

        var literal = windows ? windowsLiteral : posixLiteral;
        var prefix = Path.GetDirectoryName(repository) + Path.DirectorySeparatorChar;
        Assert.Equal(
            (windows ? "& " : string.Empty) + literal
                + " '--tui' '--repository' '" + prefix + literal[1..]
                + " '--solution' " + literal
                + $" '--resume' '{session.SessionId.Value:D}'"
                + " '--resume-database' " + literal
                + " '--resume-artifacts' " + literal,
            command);
    }

    /// <summary>Shell identity, not the host OS or terminal, determines resume syntax.</summary>
    [Fact]
    public static void Resume_command_uses_launch_shell_dialect()
    {
        var repository = Path.GetFullPath("repo O'Brien & friends");
        var session = Entry(repository);
        var cmd = SessionResumeCommand.Create(session, repository, null, "threadsmith.exe", "app.dll", ResumeShell.Cmd, "history.db", "artifacts");
        var powerShell = SessionResumeCommand.Create(session, repository, null, "threadsmith.exe", "app.dll", ResumeShell.PowerShell, "history.db", "artifacts");
        var posix = SessionResumeCommand.Create(session, repository, null, "threadsmith", "app.dll", ResumeShell.Posix, "history.db", "artifacts");

        Assert.StartsWith("\"threadsmith.exe\" \"--tui\"", cmd, StringComparison.Ordinal);
        Assert.Contains("\"" + repository + "\"", cmd, StringComparison.Ordinal);
        Assert.StartsWith("& 'threadsmith.exe' '--tui'", powerShell, StringComparison.Ordinal);
        Assert.StartsWith("'threadsmith' '--tui'", posix, StringComparison.Ordinal);
        Assert.Equal((ResumeShell.Cmd, "Command Prompt"), ResumeShellDetection.Identify("cmd.exe", true));
        Assert.Equal((ResumeShell.PowerShell, "PowerShell"), ResumeShellDetection.Identify("pwsh.exe", true));
        Assert.Equal((ResumeShell.PowerShell, "PowerShell"), ResumeShellDetection.Identify("pwsh", false));
        Assert.Equal((ResumeShell.Posix, "zsh"), ResumeShellDetection.Identify("zsh", false));
        Assert.Equal(ResumeShell.Unknown, ResumeShellDetection.Identify("fish", false).Shell);
    }

    /// <summary>cmd does not reinterpret an untrusted path through expansion or broken quoting.</summary>
    [Fact]
    public static void Cmd_unsafe_arguments_do_not_produce_a_command()
    {
        foreach (var value in new[] { "folder%TEMP%", "folder!name!", "folder^name", "folder\"name", "folder\\" })
        {
            var repository = Path.GetFullPath("repo");
            var session = Entry(repository);
            Assert.Null(SessionResumeCommand.Create(session, repository, value, "threadsmith.exe", "app.dll", ResumeShell.Cmd, "history.db", "artifacts"));
        }
    }

    /// <summary>Graceful and cancelled shutdown emit one command after the terminal stops.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task Exit_command_is_written_after_terminal_cleanup_including_cancellation(bool cancel)
    {
        using var backend = new HeadlessBackend(100, 30);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var output = new RestoredTerminalWriter(backend);
        string? command = null;
        var run = InteractiveFrontendRunner.RunStartupAsync(
            async (_, progress, token) =>
            {
                progress.MarkReady();
                try
                {
                    if (cancel)
                    {
                        await cancellation.CancelAsync();
                        token.ThrowIfCancellationRequested();
                    }

                    return 0;
                }
                finally
                {
                    command = "threadsmith --tui --resume saved-session";
                }
            },
            cancellation,
            backend,
            resumeCommand: () => command,
            exitOutput: output,
            resumeShellLabel: "Command Prompt");

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.WaitAsync(TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Equal(0, await run);
        }

        Assert.Contains("To resume this session (Command Prompt):", output.ToString(), StringComparison.Ordinal);
        Assert.Contains(command!, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, output.Writes);
    }

    /// <summary>Terminal-first cancellation must join host cleanup before reading the final session command.</summary>
    [Fact]
    public static async Task Cancellation_waits_for_host_cleanup_and_captures_final_session()
    {
        using var backend = new StoppedBackend();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var output = new RestoredTerminalWriter(backend.Input);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = Path.GetFullPath("initial-repo");
        var active = Entry(repository);
        var initialId = active.SessionId;
        string? command = null;
        var run = InteractiveFrontendRunner.RunStartupAsync(
            async (_, progress, token) =>
            {
                progress.MarkReady();
                entered.SetResult();
                try
                {
                    await pending.Task.WaitAsync(token);
                    return 0;
                }
                finally
                {
                    await releaseCleanup.Task.WaitAsync(TestContext.Current.CancellationToken);
                    command = SessionResumeCommand.Create(active, repository, "final.sln", "threadsmith", "app.dll", false, "original.db", "original-artifacts");
                }
            },
            cancellation,
            backend,
            resumeCommand: () => command,
            exitOutput: output);
        try
        {
            // Stop the terminal while host cleanup remains blocked.
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            repository = Path.GetFullPath("final-repo");
            active = Entry(repository);
            await cancellation.CancelAsync();
            await backend.Stopped.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
            Assert.Equal(string.Empty, output.ToString());

            // Let host cleanup capture the final session before checking exit output.
            releaseCleanup.SetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.WaitAsync(TestContext.Current.CancellationToken));
            Assert.Contains(active.SessionId.Value.ToString("D"), output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(initialId.Value.ToString("D"), output.ToString(), StringComparison.Ordinal);
            Assert.Contains(repository, output.ToString(), StringComparison.Ordinal);
            Assert.Contains("original.db", output.ToString(), StringComparison.Ordinal);
            Assert.Equal(1, output.Writes);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await cancellation.CancelAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Shutdown without a durable session does not print a misleading resume command.</summary>
    [Fact]
    public static async Task Exit_before_session_activation_prints_no_command()
    {
        using var backend = new HeadlessBackend(100, 30);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var output = new RestoredTerminalWriter(backend);

        Assert.Equal(0, await InteractiveFrontendRunner.RunStartupAsync(
            (_, _, _) => Task.FromResult(0), cancellation, backend, resumeCommand: () => null, exitOutput: output));

        Assert.Equal(string.Empty, output.ToString());
    }

    /// <summary>The relaunch overrides use the same resolved stores as persistence initialization.</summary>
    [Fact]
    public static void Persistence_locations_remain_bound_to_startup_repository()
    {
        var paths = ConfigurationBootstrap.ResolvePaths(Path.GetFullPath("original-repo"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["persistence:path"] = "custom/history.db",
            ["persistence:artifactDirectory"] = "custom/artifacts",
        }).Build();
        using var configurationLifetime = configuration as IDisposable;

        var storage = ConfigurationBootstrap.ResolvePersistencePaths(configuration, paths);
        var finalRepository = Path.GetFullPath("final-repo");
        var active = Entry(finalRepository);
        var command = SessionResumeCommand.Create(active, finalRepository, null, "threadsmith", "app.dll", true, storage.DatabasePath, storage.ArtifactDirectory);

        Assert.Equal(Path.Combine(paths.RepositoryRoot, "custom", "history.db"), storage.DatabasePath);
        Assert.Equal(Path.Combine(paths.RepositoryRoot, "custom", "artifacts"), storage.ArtifactDirectory);
        Assert.Contains("'--resume-database' '" + storage.DatabasePath + "'", command, StringComparison.Ordinal);
        Assert.Contains("'--resume-artifacts' '" + storage.ArtifactDirectory + "'", command, StringComparison.Ordinal);
    }

    /// <summary>Resume storage pins win after ordinary configuration without changing process environment.</summary>
    [Fact]
    public static void Resume_storage_options_pin_absolute_locations_after_configuration()
    {
        var root = Path.Combine(Path.GetTempPath(), "threadsmith-resume-" + Guid.NewGuid().ToString("N"));
        var paths = ConfigurationBootstrap.ResolvePaths(root) with
        {
            MachineConfiguration = Path.Combine(root, "machine.json"),
            UserConfiguration = Path.Combine(root, "user.json"),
        };
        var database = Path.Combine(root, "original", "history.db");
        var artifacts = Path.Combine(root, "original", "artifacts");
        var id = SessionId.New().Value.ToString("D");
        string[] args = ["--tui", "--resume", id, "--resume-database", database, "--resume-artifacts", artifacts, "--set:persistence:path=relative.db"];
        var parsed = CommandLineParser.Parse(args);
        Assert.Null(parsed.Error);
        var options = Assert.IsType<CommandLineOptions>(parsed.Options);
        var configuration = ConfigurationBootstrap.Build(args, paths, options);
        using var configurationLifetime = configuration as IDisposable;

        var storage = ConfigurationBootstrap.ResolvePersistencePaths(configuration, paths);

        Assert.Equal(database, storage.DatabasePath);
        Assert.Equal(artifacts, storage.ArtifactDirectory);
        Assert.Empty(options.RequestArguments);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume-database", database]).Error);
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--resume", id, "--resume-database", "relative.db"]).Error);
        Assert.NotNull(CommandLineParser.Parse([.. args, "--resume-artifacts", artifacts]).Error);
    }

    private static SessionCatalogEntry Entry(string repository)
    {
        return new SessionCatalogEntry
        {
            SessionId = SessionId.New(),
            RepositoryIdentity = RepositoryIdentity.Create(repository),
            RepositoryDisplayName = "repo",
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            State = SessionLifecycleState.Idle,
        };
    }

    private sealed class StoppedBackend : ITerminalBackend
    {
        public HeadlessBackend Input { get; } = new(100, 30);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TerminalCapabilities Capabilities => Input.Capabilities;

        public TUIKit.Size Size => Input.Size;

        public bool IsInteractive => true;

        public void Start() => Input.Start();

        public void Stop()
        {
            Input.Stop();
            Stopped.TrySetResult();
        }

        public void Dispose() => Input.Dispose();

        public int ReadInput(byte[] buffer, int offset, int count) => Input.ReadInput(buffer, offset, count);

        public void Write(string data) => Input.Write(data);

        public void Flush() => Input.Flush();
    }

    private sealed class RestoredTerminalWriter : StringWriter
    {
        private readonly HeadlessBackend _backend;

        internal RestoredTerminalWriter(HeadlessBackend backend) => _backend = backend;

        internal int Writes { get; private set; }

        public override Task WriteLineAsync(string? value)
        {
            Assert.True(_backend.IsStopped);
            Writes++;
            return base.WriteLineAsync(value);
        }
    }
}
