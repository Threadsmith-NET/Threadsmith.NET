namespace Threadsmith.Architecture.Tests.Architecture;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.App;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Mcp;
using Threadsmith.Models;
using Threadsmith.Models.OpenAiCompatible;
using Threadsmith.Persistence;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Threadsmith.Workspaces;
using TUIKit.Terminal;
using Xunit;

/// <summary>Exercises session identity and model selection across the actual repository binding boundary.</summary>
[Collection("TUIKit terminal")]
public static class SessionRepositoryBindingTests
{
    /// <summary>Initial discovery preserves a resumed selection; switching roots still applies defaults.</summary>
    [Fact]
    public static async Task Startup_binding_preserves_restored_model_but_repository_switch_rebinds_defaults()
    {
        await using var fixture = new BindingFixture();
        var ct = TestContext.Current.CancellationToken;
        var saved = new SessionCatalogEntry
        {
            SessionId = SessionId.New(),
            RepositoryIdentity = RepositoryIdentity.Create(fixture.InitialRoot),
            RepositoryDisplayName = "initial",
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            State = SessionLifecycleState.Idle,
            ModelSelection = new SessionModelSelectionRecord
            {
                ProviderId = "fixture",
                ProfileId = fixture.SavedProfile,
                ReasoningLevel = "High",
            },
        };
        await fixture.Store.CreateAsync(saved, new SessionDurableUsage(0, 0, false, false, false), ct);

        // Resume restores the saved selection before initial repository discovery.
        await fixture.Controller.ResumeSessionAsync(saved.SessionId, ct);
        Assert.Equal(fixture.SavedProfile, fixture.Models.Current.Profile.Id);
        await fixture.Controller.OpenRepositoryAsync(fixture.InitialRoot, RepositoryTrustLevel.UntrustedInspection, ct);

        Assert.Equal(saved.SessionId, fixture.Lifecycle.ActiveSession?.SessionId);
        Assert.Equal(saved.SessionId, fixture.Controller.SessionId);
        Assert.Equal(fixture.SavedProfile, fixture.Models.Current.Profile.Id);
        Assert.Equal(ReasoningLevel.High, fixture.Models.Current.ReasoningLevel);
        Assert.Equal(ActiveModelSelectionSource.Explicit, fixture.Models.Current.Source);
        var restoredSelection = fixture.Lifecycle.ActiveSession?.ModelSelection;
        Assert.NotNull(restoredSelection);

        // The guard must not prevent a genuine subsequent repository switch.
        await fixture.Controller.OpenRepositoryAsync(fixture.TargetRoot, RepositoryTrustLevel.UntrustedInspection, ct);
        Assert.Equal(fixture.DefaultProfile, fixture.Models.Current.Profile.Id);
        Assert.Equal(ReasoningLevel.Medium, fixture.Models.Current.ReasoningLevel);
        Assert.Equal(ActiveModelSelectionSource.UserDefault, fixture.Models.Current.Source);
        Assert.NotEqual(saved.SessionId, fixture.Controller.SessionId);
        Assert.Equal(restoredSelection, (await fixture.Store.GetAsync(saved.SessionId, ct))?.ModelSelection);
    }

    /// <summary>The real repository transition supplies the final command after graceful or cancelled cleanup.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task Repository_switch_prints_destination_session_after_terminal_cleanup(bool cancel)
    {
        await using var fixture = new BindingFixture();
        using var backend = new HeadlessBackend(100, 30);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var output = new CleanupWriter(backend);
        string? command = null;
        SessionId? sourceId = null;
        SessionId? destinationId = null;
        var database = Path.Combine(fixture.InitialRoot, "history.db");
        var artifacts = Path.Combine(fixture.InitialRoot, "artifacts");
        var solution = Path.Combine(fixture.TargetRoot, "selected.sln");

        var run = InteractiveFrontendRunner.RunStartupAsync(
            async (_, progress, ct) =>
            {
                progress.MarkReady();
                await fixture.Controller.CreateNewSessionAsync(ct);
                sourceId = fixture.Controller.SessionId;
                var initial = await fixture.Controller.OpenRepositoryAsync(fixture.InitialRoot, RepositoryTrustLevel.UntrustedInspection, ct);
                await fixture.Events.PublishAsync(new SolutionLoaded(sourceId!.Value, DateTimeOffset.UnixEpoch, Path.Combine(fixture.InitialRoot, "old.sln"), initial.WorkspaceId, []), ct);

                var opened = await fixture.Controller.OpenRepositoryAsync(fixture.TargetRoot, RepositoryTrustLevel.UntrustedInspection, ct);
                var active = Assert.IsType<SessionCatalogEntry>(fixture.Lifecycle.ActiveSession);
                destinationId = active.SessionId;
                Assert.NotEqual(sourceId, destinationId);
                Assert.Equal(destinationId, opened.SessionId);
                Assert.Equal(destinationId, fixture.Controller.SessionId);
                Assert.Equal(destinationId, fixture.LastActivated);
                Assert.Equal(destinationId, fixture.ReadySession);
                var projection = Assert.IsType<SessionProjection>(fixture.Projections.GetSession(active.SessionId));
                Assert.Equal(fixture.TargetRoot, projection.RepositoryPath);
                Assert.Equal(opened.WorkspaceId, projection.WorkspaceId);
                Assert.Null(projection.SolutionPath);
                Assert.Equal(fixture.InitialRoot, fixture.Projections.GetSession(sourceId!.Value)?.RepositoryPath);

                // Compiler work is outside this fixture: publish its ordinary solution event.
                await fixture.Events.PublishAsync(new SolutionLoaded(active.SessionId, DateTimeOffset.UnixEpoch, solution, opened.WorkspaceId, []), ct);
                try
                {
                    if (cancel)
                    {
                        await cancellation.CancelAsync();
                        ct.ThrowIfCancellationRequested();
                    }

                    return 0;
                }
                finally
                {
                    projection = Assert.IsType<SessionProjection>(fixture.Projections.GetSession(active.SessionId));
                    command = SessionResumeCommand.Create(active, projection.RepositoryPath!, projection.SolutionPath, "threadsmith", "app.dll", false, database, artifacts);
                }
            },
            cancellation,
            backend,
            resumeCommand: () => command,
            exitOutput: output);

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.WaitAsync(TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Equal(0, await run);
        }

        Assert.NotNull(destinationId);
        Assert.Contains(destinationId.Value.Value.ToString("D"), output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sourceId!.Value.Value.ToString("D"), output.ToString(), StringComparison.Ordinal);
        Assert.Contains(solution, output.ToString(), StringComparison.Ordinal);
        Assert.Contains(database, output.ToString(), StringComparison.Ordinal);
        Assert.Contains(artifacts, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, output.Writes);
    }

    /// <summary>A successful transition releases source workspaces without releasing the active destination.</summary>
    [Fact]
    public static async Task Successful_transition_releases_only_source_workspaces()
    {
        await using var fixture = new BindingFixture();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Controller.CreateNewSessionAsync(ct);
        var source = fixture.Controller.SessionId;

        await fixture.Controller.CreateNewSessionAsync(ct);

        Assert.Equal(source, Assert.Single(fixture.ReleasedSessions));
        Assert.NotEqual(source, fixture.Lifecycle.ActiveSession?.SessionId);
    }

    /// <summary>A failed activation releases the prepared destination and preserves the active source.</summary>
    [Fact]
    public static async Task Failed_transition_releases_only_prepared_destination()
    {
        await using var fixture = new BindingFixture();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Controller.CreateNewSessionAsync(ct);
        var source = fixture.Controller.SessionId;
        var failure = new InvalidOperationException("Activation rejected.");
        fixture.Activation = _ => throw failure;

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Controller.CreateNewSessionAsync(ct)));

        Assert.Equal(fixture.LastActivated, Assert.Single(fixture.ReleasedSessions));
        Assert.NotEqual(source, fixture.LastActivated);
        Assert.Equal(source, fixture.Lifecycle.ActiveSession?.SessionId);
    }

    /// <summary>A failed same-session resume preserves the source workspaces and read-only state.</summary>
    [Fact]
    public static async Task Failed_same_session_resume_preserves_source_workspaces()
    {
        await using var fixture = new BindingFixture();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Controller.CreateNewSessionAsync(ct);
        var source = Assert.IsType<SessionCatalogEntry>(fixture.Lifecycle.ActiveSession);
        await fixture.Controller.CreateNewSessionAsync(ct);
        fixture.Restorer.IsLegacy = true;
        await fixture.Controller.ResumeSessionAsync(source.SessionId, ct);
        Assert.False(fixture.Lifecycle.ActiveSession!.IsWritable);
        fixture.ReleasedSessions.Clear();
        var failure = new InvalidOperationException("Activation rejected.");
        fixture.Activation = _ => throw failure;

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Controller.ResumeSessionAsync(source.SessionId, ct)));

        Assert.Empty(fixture.ReleasedSessions);
        Assert.Equal(source.SessionId, fixture.Lifecycle.ActiveSession?.SessionId);
        Assert.False(fixture.Lifecycle.ActiveSession!.IsWritable);
    }

    private sealed class BindingFixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "threadsmith-session-binding-" + Guid.NewGuid().ToString("N"));
        private readonly IDomainEventSubscription _projectionSubscription;

        internal BindingFixture()
        {
            InitialRoot = Path.Combine(_root, "initial");
            TargetRoot = Path.Combine(_root, "target");
            Directory.CreateDirectory(InitialRoot);
            Directory.CreateDirectory(TargetRoot);
            var configuration = new ConfigurationBuilder().Build();
            var sanitizer = new SecretOutputSanitizer();
            var prompts = new UnusedPrompts();
            _projectionSubscription = Events.Subscribe(Projections.ApplyAsync);

            // Compose session execution and model selection before attaching lifecycle callbacks.
            var sessions = new SessionApplication(
                Events,
                new UnusedModel(),
                new ExecutionBudget(new BudgetDimensions(100, 1, TimeSpan.MaxValue)),
                sanitizer,
                NullLogger<SessionApplication>.Instance,
                correctiveMessages: new CorrectiveMessageFactory(prompts),
                prompts: prompts);
            Models = new ActiveModelSelectionService(
                CreateCatalog(DefaultProfile, SavedProfile),
                new SessionModelPreferences(DefaultProfile, ReasoningLevel.Medium),
                Paths(InitialRoot).RepositoryConfiguration);
            Lifecycle = new SessionLifecycleApplication(
                InitialRoot,
                Store,
                Restorer,
                sessions,
                Projections,
                Events,
                new EvidenceStore(Events, sanitizer),
                new UnusedContextAssembler(),
                new SessionUsageProjection(),
                Models,
                sessionActivated: entry =>
                {
                    LastActivated = entry.SessionId;
                    Activation?.Invoke(entry);
                },
                releaseSessionWorkspaces: (sessionId, _) =>
                {
                    ReleasedSessions.Add(sessionId);
                    return Task.CompletedTask;
                });

            // Share one policy binding across tools and repository-scoped services.
            var policy = new SessionPolicyBinding();
            policy.Publish(SecurityPolicyConfigurationLoader.Load(Paths(InitialRoot), Guid.NewGuid(), 1));
            var tools = new ToolStateManager(
                [],
                configuration,
                Paths(InitialRoot).RepositoryConfiguration,
                userConsentPath: Path.Combine(_root, "consent.json"),
                mcpApprovalPath: Path.Combine(_root, "mcp.json"),
                policyBinding: policy);
            Bindings = new RepositoryScopedBindingCoordinator(
                InitialRoot,
                tools,
                Models,
                new MutationApprovalPolicyService(configuration, Paths(InitialRoot).RepositoryConfiguration),
                new RepositorySecretProvider(InitialRoot),
                new UnusedMcpManager(),
                memoryConfigurationLoader: _ => new ConfigurationBuilder().Build(),
                policyBinding: policy,
                configurationPaths: Paths);
            Bindings.AttachSessionLifecycle(Lifecycle);

            // Route controller commands through the real repository binding callbacks.
            var repository = new RepositoryLifecycle(
                Events,
                new MemoryFacts(),
                new DotNetEnvironmentResolver(),
                repositoryOpened: Bindings.BindRepositoryAsync,
                repositoryReady: (id, _, _) =>
                {
                    ReadySession = id;
                    return Task.CompletedTask;
                },
                policyBinding: policy,
                activeSession: () => Bindings.ActiveSessionId);
            Controller = new InteractionController(new InteractionPresenter(new CommandDispatcher([Lifecycle, repository]), Projections));
        }

        internal List<SessionId> ReleasedSessions { get; } = [];

        internal EmptyRestorer Restorer { get; } = new();

        internal Action<SessionCatalogEntry>? Activation { get; set; }

        internal string InitialRoot { get; }

        internal string TargetRoot { get; }

        internal ModelProfileId DefaultProfile { get; } = ModelProfileId.New();

        internal ModelProfileId SavedProfile { get; } = ModelProfileId.New();

        internal DomainEventStream Events { get; } = new();

        internal InMemoryProjectionStore Projections { get; } = new();

        internal MemoryLifecycleStore Store { get; } = new();

        internal ActiveModelSelectionService Models { get; }

        internal SessionLifecycleApplication Lifecycle { get; }

        internal RepositoryScopedBindingCoordinator Bindings { get; }

        internal InteractionController Controller { get; }

        internal SessionId? LastActivated { get; private set; }

        internal SessionId? ReadySession { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await Lifecycle.StopRunsAsync(TestContext.Current.CancellationToken);
            await _projectionSubscription.DisposeAsync();
            await Events.DisposeAsync();
            Directory.Delete(_root, recursive: true);
        }

        private ConfigurationPaths Paths(string repository) => ConfigurationBootstrap.ResolvePaths(repository) with
        {
            MachineConfiguration = Path.Combine(_root, "machine.json"),
            UserConfiguration = Path.Combine(_root, "user.json"),
            UserProviderCatalog = Path.Combine(_root, "providers.json"),
        };
    }

    private static EffectiveModelProviderCatalog CreateCatalog(ModelProfileId defaultProfile, ModelProfileId savedProfile)
    {
        return new EffectiveModelProviderCatalog(
            new ModelProviderCatalogConfiguration
            {
                Providers =
                [
                    new OpenAiCompatibleProviderConfiguration
                    {
                        Id = "fixture",
                        Name = "Fixture",
                        BaseUri = new Uri("https://fixture.invalid/v1"),
                        Models = new[] { defaultProfile, savedProfile }.Select(id => new OpenAiCompatibleModelConfiguration
                        {
                            Id = id,
                            Name = id.ToString(),
                            ModelId = "fixture",
                            Enabled = true,
                            Capabilities = new ModelCapabilitySet { Streaming = true, ToolCalls = true },
                            ContextWindow = 8192,
                            MaximumOutputTokens = 1024,
                            DefaultReasoningLevel = ReasoningLevel.Medium,
                            SupportedReasoningLevels = [ReasoningLevel.None, ReasoningLevel.Medium, ReasoningLevel.High],
                        }).ToArray(),
                    },
                ],
            },
            new ModelProviderRegistry([new OpenAiCompatibleProviderRegistration()]));
    }

    private sealed class MemoryLifecycleStore : ISessionLifecycleStore
    {
        private readonly Dictionary<SessionId, SessionCatalogEntry> _entries = [];

        public Task<SessionCatalogEntry> CreateAsync(SessionCatalogEntry entry, SessionDurableUsage usage, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _entries[entry.SessionId] = entry;
            return Task.FromResult(entry);
        }

        public Task<SessionCatalogEntry> CheckpointAsync(SessionCatalogEntry entry, SessionDurableUsage usage, CancellationToken cancellationToken = default) => CreateAsync(entry, usage, cancellationToken);

        public Task<SessionCatalogEntry?> GetAsync(SessionId sessionId, CancellationToken cancellationToken = default) => Task.FromResult(_entries.GetValueOrDefault(sessionId));

        public Task<IReadOnlyList<SessionCatalogEntry>> ListAsync(string repositoryIdentity, int maximumCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> TryUpdateGoalAsync(SessionId sessionId, long expectedRevision, string? goal, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SessionDurableUsage> GetUsageAsync(SessionId sessionId, CancellationToken cancellationToken = default) => Task.FromResult(new SessionDurableUsage(0, 0, false, false, false));

        public Task<SessionCatalogEntry> CloneAsync(SessionId sourceSessionId, SessionCatalogEntry destination, SessionDurableUsage usage, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class EmptyRestorer : ISessionRestorer
    {
        internal bool IsLegacy { get; set; }

        public async Task<SessionRestorationResult> RestoreAsync(SessionId sessionId, IProjectionStore projectionStore, CancellationToken cancellationToken = default)
        {
            await projectionStore.ApplyAsync(new SessionCreated(sessionId, DateTimeOffset.UnixEpoch, "saved"), cancellationToken);
            return new SessionRestorationResult { SessionId = sessionId, ReplayedEvents = 1, MigratedEvents = 0, LegacyEvents = 0, IsLegacy = IsLegacy, Succeeded = true };
        }
    }

    private sealed class MemoryFacts : IRepositoryFactsStore
    {
        private readonly Dictionary<string, RepositoryFacts> _facts = [];

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<RepositoryFacts?> GetAsync(string repositoryPath, CancellationToken cancellationToken = default) => Task.FromResult(_facts.GetValueOrDefault(repositoryPath));

        public Task SetTrustAsync(RepositoryTrustState trust, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertAsync(RepositoryFacts facts, CancellationToken cancellationToken = default)
        {
            _facts[facts.RepositoryPath] = facts;
            return Task.CompletedTask;
        }
    }

    private sealed class UnusedContextAssembler : IContextAssembler
    {
        public Task<ContextAssemblyResult> AssembleAsync(ContextAssemblyRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ContextInspectionProjection? GetInspection(RunId runId) => null;

        public void InvalidateInspections()
        {
        }
    }

    private sealed class UnusedModel : IModelProvider
    {
        public IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnusedPrompts : IPromptLoader
    {
        public string Get(string promptFileName) => throw new NotSupportedException();

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => throw new NotSupportedException();
    }

    private sealed class UnusedMcpManager : IMcpManager
    {
        public Task AutoConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RebindRepositoryAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<McpManagementResult> ExecuteAsync(McpManagementRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CleanupWriter : StringWriter
    {
        private readonly HeadlessBackend _backend;

        internal CleanupWriter(HeadlessBackend backend) => _backend = backend;

        internal int Writes { get; private set; }

        public override Task WriteLineAsync(string? value)
        {
            Assert.True(_backend.IsStopped);
            Writes++;
            return base.WriteLineAsync(value);
        }
    }
}
