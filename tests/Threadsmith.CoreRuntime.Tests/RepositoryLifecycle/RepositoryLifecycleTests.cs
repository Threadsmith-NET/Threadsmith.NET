namespace Threadsmith.CoreRuntime.Tests.RepositoryLifecycle;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Cli;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Sessions;
using Threadsmith.Persistence;
using Threadsmith.Workspaces;
using Xunit;

/// <summary>Verifies the Milestone 2 repository lifecycle and trust boundary.</summary>
public static class RepositoryLifecycleTests
{
    /// <summary>Trust lookup never exposes a permissive candidate, including a failed lookup.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task PolicyBinding_TrustLookupKeepsExecutionUnavailable(bool failLookup)
    {
        await using var repository = await TemporaryRepository.CreateAsync();
        await using var events = new DomainEventStream();
        var facts = new GatedFactsStore(failLookup);
        var binding = new SessionPolicyBinding();
        var initial = new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = repository.RootPath,
            Fingerprint = "initial",
            EditableRoots = [repository.RootPath],
            MutationRoots = [repository.RootPath],
        };
        binding.Publish(initial);
        var lifecycle = new RepositoryLifecycle(
            events,
            facts,
            new DotNetEnvironmentResolver(),
            policyBinding: binding,
            repositoryOpened: (_, _) =>
            {
                binding.Publish(initial with { Generation = 2 });
                Assert.Equal(RepositoryTrustLevel.UntrustedInspection, binding.Current.MaximumTrust);
                return Task.CompletedTask;
            });
        var ct = TestContext.Current.CancellationToken;
        var opening = lifecycle.HandleAsync(
            new OpenRepositoryCommand(SessionId.New(), repository.RootPath, RepositoryTrustLevel.FullyTrustedAutomation)
            {
                TrustCeiling = RepositoryTrustLevel.UntrustedInspection,
            },
            ct);
        await facts.Entered.Task.WaitAsync(ct);
        Assert.Throws<UnauthorizedAccessException>(() => binding.Current);

        // Release trust lookup only after checking that no candidate policy is exposed.
        facts.Release.SetResult();
        if (failLookup)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => opening.WaitAsync(ct));
            Assert.Throws<UnauthorizedAccessException>(() => binding.Current);
        }
        else
        {
            Assert.Equal(RepositoryTrustLevel.UntrustedInspection, (await opening).Trust.Level);
            Assert.Equal(RepositoryTrustLevel.UntrustedInspection, binding.Current.MaximumTrust);
        }

        Assert.Throws<UnauthorizedAccessException>(() => binding.Validate(initial));
    }

    /// <summary>Persistent policy refuses a linked repository configuration directory.</summary>
    [Fact]
    public static async Task MutationApprovalPolicy_LinkedConfigurationDirectory_RejectsPersistence()
    {
        await using var repository = await TemporaryRepository.CreateAsync();
        Directory.Delete(Path.Combine(repository.RootPath, ".threadsmith"), recursive: true);
        await using var link = await TemporaryDirectoryLink.CreateAsync(
            repository.RootPath,
            ".threadsmith");
        var configurationPath = Path.Combine(link.LinkPath, "config.json");
        var policy = new MutationApprovalPolicyService(
            new ConfigurationBuilder().Build(),
            configurationPath);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            policy.SetPolicyAsync(MutationApprovalPolicy.AlwaysTrustRepo));

        Assert.False(File.Exists(Path.Combine(link.TargetPath, "config.json")));
    }

    /// <summary>Repository initialization is confined, minimal, valid, and idempotent.</summary>
    [Fact]
    public static async Task RepositoryInitializer_CreatesMinimalConfigurationWithoutOverwrite()
    {
        var repositoryPath = Path.Combine(Path.GetTempPath(), $"threadsmith-m2-init-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryPath);
        try
        {
            var before = await RepositoryInitializer.GetStatusAsync(repositoryPath);
            var created = await RepositoryInitializer.InitializeAsync(repositoryPath);
            var repeated = await RepositoryInitializer.InitializeAsync(repositoryPath);
            var after = await RepositoryInitializer.GetStatusAsync(repositoryPath);

            Assert.True(before.ShouldOfferInitialization);
            Assert.True(created.Created);
            Assert.False(repeated.Created);
            Assert.True(after.HasConfigurationDirectory);
            Assert.False(after.ShouldOfferInitialization);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(created.ConfigurationPath));
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("solution").GetProperty("path").ValueKind);
            Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("tools").GetProperty("disabled").ValueKind);
        }
        finally
        {
            Directory.Delete(repositoryPath, recursive: true);
        }
    }

    /// <summary>Repository initialization rejects a linked configuration directory before writing.</summary>
    [Fact]
    public static async Task RepositoryInitializer_LinkedConfigurationDirectory_IsRejected()
    {
        var repositoryPath = Path.Combine(Path.GetTempPath(), $"threadsmith-m2-init-link-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryPath);
        try
        {
            await using var linkedDirectory = await TemporaryDirectoryLink.CreateAsync(
                repositoryPath,
                ".threadsmith");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RepositoryInitializer.InitializeAsync(repositoryPath));
            Assert.Empty(Directory.EnumerateFiles(linkedDirectory.TargetPath));
        }
        finally
        {
            Directory.Delete(repositoryPath, recursive: true);
        }
    }

    private sealed class RepositoryConsoleSurface : IInteractionSurface
    {
        private readonly Queue<InteractionInput> _inputs;

        private readonly Queue<int> _selections;

        private readonly StringBuilder _output = new();

        private readonly List<string> _transientStatuses = [];

        public RepositoryConsoleSurface(
            IEnumerable<string> inputs,
            IEnumerable<int>? selections = null)
        {
            _inputs = new Queue<InteractionInput>(inputs.Select(text => new InteractionInput(
                true,
                text,
                CancellationToken.None)));
            _selections = new Queue<int>(selections ?? []);
        }

        public string Output => _output.ToString();

        public InteractionSurfaceCapabilities Capabilities { get; } = new();

        public IReadOnlyList<string> TransientStatuses => _transientStatuses;

        public string Prompt { get; private set; } = string.Empty;

        public async Task<InteractionInput> ReadComposerAsync(
            ComposerRequest request,
            CancellationToken cancellationToken = default)
        {
            await SetPromptAsync(request.Prompt, cancellationToken);
            return await ReadAsync(cancellationToken);
        }

        public async Task<InteractionSelectionResult> SelectAsync(
            InteractionSelectionRequest request,
            CancellationToken cancellationToken = default)
        {
            var selected = await SelectAsync(request.Title, request.Options.Select(option => option.Label).ToArray(), cancellationToken);
            return selected < 0 || selected >= request.Options.Count
                ? new InteractionSelectionResult(null, IsCancelled: true)
                : new InteractionSelectionResult(request.Options[selected].Id);
        }

        public async Task PresentAsync(PresentationBatch batch, CancellationToken cancellationToken = default)
        {
            foreach (var item in batch.Items)
            {
                switch (item)
                {
                    case PresentationTextItem textItem:
                        foreach (var segment in textItem.Segments)
                        {
                            await WriteAsync(segment.Text, segment.Role, cancellationToken);
                        }

                        break;
                    case PresentationSourceItem sourceItem:
                        await WriteAsync(sourceItem.SafeSource, cancellationToken: cancellationToken);
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported repository test output: {item.GetType().Name}");
                }
            }
        }

        public Task PresentSessionStatusAsync(SessionStatusSnapshot status, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD003", Justification = "The coordinator owns the operation represented by this test surface.")]
        public Task PresentActivityUntilAsync(InteractionActivity activity, Task operation, CancellationToken cancellationToken = default)
        {
            return ShowStatusUntilAsync(activity.Format(), operation, cancellationToken);
        }

        public Task SetPromptAsync(
            string prompt,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Prompt = prompt;
            return Task.CompletedTask;
        }

        public Task<InteractionInput> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_inputs.Dequeue());
        }

        public Task<int> SelectAsync(
            string title,
            IReadOnlyList<string> choices,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = _selections.Count > 0
                ? _selections.Dequeue()
                : choices.Count - 1;
            return Task.FromResult(selection);
        }

        public async Task ShowStatusUntilAsync(
            string text,
            Task operation,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            ArgumentNullException.ThrowIfNull(operation);
            cancellationToken.ThrowIfCancellationRequested();
            _transientStatuses.Add(text);
            await operation.WaitAsync(cancellationToken);
        }

        public Task WriteAsync(
            string text,
            PresentationTextRole role = PresentationTextRole.Default,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _output.Append(text);
            return Task.CompletedTask;
        }
    }

    private sealed class RepositoryHarness : IAsyncDisposable
    {
        private readonly string _databasePath;
        private readonly IDomainEventSubscription _eventSubscription;
        private readonly IDomainEventSubscription _persistenceSubscription;
        private readonly IDomainEventSubscription _projectionSubscription;
        private readonly SemanticEngineRegistry _semanticEngines;
        private readonly SemanticLifecycleObserver _semanticObserver;
        private readonly IDomainEventSubscription _semanticSubscription;

        private RepositoryHarness(
            string databasePath,
            DomainEventStream events,
            IDomainEventSubscription eventSubscription,
            IDomainEventSubscription persistenceSubscription,
            IDomainEventSubscription projectionSubscription,
            SemanticEngineRegistry semanticEngines,
            SemanticLifecycleObserver semanticObserver,
            IDomainEventSubscription semanticSubscription,
            SqliteRepositoryFactsStore facts,
            SqliteEventStore eventStore,
            InMemoryProjectionStore projections,
            RepositoryLifecycle lifecycle,
            List<IDomainEvent> observedEvents)
        {
            _databasePath = databasePath;
            _eventSubscription = eventSubscription;
            _persistenceSubscription = persistenceSubscription;
            _projectionSubscription = projectionSubscription;
            _semanticEngines = semanticEngines;
            _semanticObserver = semanticObserver;
            _semanticSubscription = semanticSubscription;
            Events = events;
            Facts = facts;
            EventStore = eventStore;
            Projections = projections;
            Lifecycle = lifecycle;
            ObservedEvents = observedEvents;
        }

        public DomainEventStream Events { get; }

        public SqliteEventStore EventStore { get; }

        public SqliteRepositoryFactsStore Facts { get; }

        public RepositoryLifecycle Lifecycle { get; }

        public List<IDomainEvent> ObservedEvents { get; }

        public InMemoryProjectionStore Projections { get; }

        public static async Task<RepositoryHarness> CreateAsync(
            string repositoryPath,
            bool useExternalDatabase = false)
        {
            var databasePath = useExternalDatabase
                ? Path.Combine(Path.GetTempPath(), $"threadsmith-m2-facts-{Guid.NewGuid():N}.db")
                : Path.Combine(repositoryPath, ".threadsmith", "facts.db");
            var facts = new SqliteRepositoryFactsStore($"Data Source={databasePath};Pooling=False");
            await facts.InitializeAsync();
            var eventStore = new SqliteEventStore($"Data Source={databasePath};Pooling=False");
            await eventStore.InitializeAsync();

            // Attach event capture and durable projections after initializing their storage.
            var events = new DomainEventStream();
            var observedEvents = new List<IDomainEvent>();
            var projections = new InMemoryProjectionStore();
            var eventSubscription = events.Subscribe((domainEvent, _) =>
            {
                observedEvents.Add(domainEvent);
                return Task.CompletedTask;
            });
            var persistenceSubscription = events.Subscribe(eventStore.AppendAsync);
            var projectionSubscription = events.Subscribe(projections.ApplyAsync);

            // Compose semantic lifecycle observation over the same repository event stream.
            var semanticEngines = new SemanticEngineRegistry(events, NullLoggerFactory.Instance, TestPromptLoader.Instance, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var semanticObserver = new SemanticLifecycleObserver(
                semanticEngines,
                events,
                NullLogger<SemanticLifecycleObserver>.Instance);
            var semanticSubscription = events.Subscribe(semanticObserver.ObserveAsync);
            var lifecycle = new RepositoryLifecycle(events, facts, new DotNetEnvironmentResolver());
            return new RepositoryHarness(
                databasePath,
                events,
                eventSubscription,
                persistenceSubscription,
                projectionSubscription,
                semanticEngines,
                semanticObserver,
                semanticSubscription,
                facts,
                eventStore,
                projections,
                lifecycle,
                observedEvents);
        }

        public async ValueTask DisposeAsync()
        {
            await _semanticSubscription.DisposeAsync();
            await _semanticObserver.DisposeAsync();
            await _semanticEngines.DisposeAsync();
            await _eventSubscription.DisposeAsync();
            await _persistenceSubscription.DisposeAsync();
            await _projectionSubscription.DisposeAsync();
            await Events.DisposeAsync();

            // Remove fixture storage only after all subscriptions and semantic owners have retired.
            if (File.Exists(_databasePath))
            {
                File.Delete(_databasePath);
            }
        }
    }

    private sealed class CreateSessionHandler : ICommandHandler<CreateSessionCommand, SessionId>
    {
        private readonly IDomainEventStream _events;

        public CreateSessionHandler(IDomainEventStream events)
        {
            _events = events;
        }

        public async Task<SessionId> HandleAsync(
            CreateSessionCommand command,
            CancellationToken cancellationToken = default)
        {
            var sessionId = SessionId.New();
            await _events.PublishAsync(
                new SessionCreated(sessionId, DateTimeOffset.UtcNow, command.Name),
                cancellationToken);
            return sessionId;
        }
    }

    private sealed class TemporaryDirectoryLink : IAsyncDisposable
    {
        private TemporaryDirectoryLink(string name, string linkPath, string targetPath)
        {
            Name = name;
            LinkPath = linkPath;
            TargetPath = targetPath;
        }

        public string LinkPath { get; }

        public string Name { get; }

        public string TargetPath { get; }

        public static async Task<TemporaryDirectoryLink> CreateAsync(
            string repositoryPath,
            string? requestedName = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
            var name = requestedName ?? $"linked-{Guid.NewGuid():N}";
            if (name.Contains(Path.DirectorySeparatorChar)
                || name.Contains(Path.AltDirectorySeparatorChar))
            {
                throw new ArgumentException("Link names must be one path segment.", nameof(requestedName));
            }

            var linkPath = Path.Combine(repositoryPath, name);
            var targetPath = Path.Combine(Path.GetTempPath(), $"threadsmith-m2-external-{Guid.NewGuid():N}");
            Directory.CreateDirectory(targetPath);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    using var process = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.System),
                                "cmd.exe"),
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        },
                    };
                    process.StartInfo.ArgumentList.Add("/d");
                    process.StartInfo.ArgumentList.Add("/c");
                    process.StartInfo.ArgumentList.Add("mklink");
                    process.StartInfo.ArgumentList.Add("/J");
                    process.StartInfo.ArgumentList.Add(linkPath);
                    process.StartInfo.ArgumentList.Add(targetPath);

                    if (!process.Start())
                    {
                        throw new InvalidOperationException("Unable to start the Windows junction command.");
                    }

                    var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                    var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
                    await process.WaitForExitAsync(cancellationToken);
                    var output = await outputTask;
                    var error = await errorTask;
                    if (process.ExitCode != 0)
                    {
                        throw new IOException(
                            $"Unable to create the Windows test junction. {error}{output}".Trim());
                    }
                }
                else
                {
                    Directory.CreateSymbolicLink(linkPath, targetPath);
                }

                return new TemporaryDirectoryLink(name, linkPath, targetPath);
            }
            catch
            {
                if (Directory.Exists(linkPath))
                {
                    Directory.Delete(linkPath);
                }

                if (Directory.Exists(targetPath))
                {
                    Directory.Delete(targetPath, recursive: true);
                }

                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(LinkPath))
            {
                Directory.Delete(LinkPath);
            }

            // Validate the owned target independently of removing the directory link itself.
            var fullTargetPath = Path.GetFullPath(TargetPath);
            var tempPath = Path.GetFullPath(Path.GetTempPath());
            if (!fullTargetPath.StartsWith(tempPath, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(fullTargetPath).StartsWith(
                    "threadsmith-m2-external-",
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Refusing to remove an unexpected linked test directory.");
            }

            if (Directory.Exists(fullTargetPath))
            {
                Directory.Delete(fullTargetPath, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class GatedFactsStore(bool failLookup) : IRepositoryFactsStore
    {
        public Task<RepositoryTrustState?> GetTrustAsync(string repositoryPath, CancellationToken cancellationToken = default) => Task.FromResult<RepositoryTrustState?>(null);

        public Task SetTrustAsync(RepositoryTrustState trust, CancellationToken cancellationToken = default) => Task.CompletedTask;

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<RepositoryFacts?> GetAsync(string repositoryPath, CancellationToken cancellationToken = default)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (failLookup)
            {
                throw new InvalidDataException("fixture trust lookup failed");
            }

            return null;
        }

        public Task UpsertAsync(RepositoryFacts facts, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TemporaryRepository : IAsyncDisposable
    {
        private TemporaryRepository(string rootPath, string solutionPath, string configurationPath)
        {
            RootPath = rootPath;
            SolutionPath = solutionPath;
            ConfigurationPath = configurationPath;
        }

        public string ConfigurationPath { get; }

        public string RootPath { get; }

        public string SolutionPath { get; }

        public static async Task<TemporaryRepository> CreateAsync()
        {
            var rootPath = Path.Combine(Path.GetTempPath(), $"threadsmith-m2-{Guid.NewGuid():N}");
            var appDirectory = Path.Combine(rootPath, "src", "App");
            var libDirectory = Path.Combine(rootPath, "src", "Lib");
            var configDirectory = Path.Combine(rootPath, ".threadsmith");
            Directory.CreateDirectory(appDirectory);
            Directory.CreateDirectory(libDirectory);
            Directory.CreateDirectory(configDirectory);
            Directory.CreateDirectory(Path.Combine(appDirectory, "obj"));
            var solutionPath = Path.Combine(rootPath, "Sample.sln");
            var configurationPath = Path.Combine(configDirectory, "config.json");
            const string solutionContent = """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App", "src\App\App.csproj", "{11111111-1111-1111-1111-111111111111}"
                EndProject
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Lib", "src\Lib\Lib.csproj", "{22222222-2222-2222-2222-222222222222}"
                EndProject
                Global
                EndGlobal
                """;
            const string appProjectContent = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFrameworks>net10.0;net9.0</TargetFrameworks></PropertyGroup>
                </Project>
                """;
            const string libProjectContent = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """;
            const string configurationContent = """
                {
                  "solution": { "path": "Sample.sln" },
                  "editableRoots": [ "src" ],
                  "prohibitedPaths": [ "**/*.env", ".threadsmith/secrets/" ]
                }
                """;

            // Publish the complete project, configuration, source and generated-file fixture.
            await File.WriteAllTextAsync(solutionPath, solutionContent);
            await File.WriteAllTextAsync(Path.Combine(appDirectory, "App.csproj"), appProjectContent);
            await File.WriteAllTextAsync(Path.Combine(libDirectory, "Lib.csproj"), libProjectContent);
            await File.WriteAllTextAsync(Path.Combine(appDirectory, "Program.cs"), "public class Program { }");
            await File.WriteAllTextAsync(Path.Combine(libDirectory, "Service.cs"), "public class Service { }");
            await File.WriteAllTextAsync(Path.Combine(appDirectory, "obj", "Generated.cs"), "generated");
            await File.WriteAllTextAsync(configurationPath, configurationContent);
            return new TemporaryRepository(rootPath, solutionPath, configurationPath);
        }

        public ValueTask DisposeAsync()
        {
            var fullPath = Path.GetFullPath(RootPath);
            var tempPath = Path.GetFullPath(Path.GetTempPath());
            if (!fullPath.StartsWith(tempPath, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(fullPath).StartsWith("threadsmith-m2-", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Refusing to remove an unexpected test directory.");
            }

            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
