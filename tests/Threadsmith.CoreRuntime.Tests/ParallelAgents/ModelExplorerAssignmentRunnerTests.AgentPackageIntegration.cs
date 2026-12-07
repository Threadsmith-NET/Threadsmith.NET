namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Skills;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>Real user/repository roots and the omitted shipped selector use one ordinary execution path.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AgentPackages_RealCatalogLaunchesRootsAndRejectsCollision()
    {
        var token = TestContext.Current.CancellationToken;
        using var packages = new DelegationPackageFiles();
        await packages.AddAsync(SkillScope.Maintained, "explorer", token);
        await packages.AddAsync(SkillScope.User, "Custom.User", token);
        await packages.AddAsync(SkillScope.Repository, "Custom.Repository", token);
        using var catalog = packages.CreateCatalog();
        await DelegationPackageFiles.EnableAsync(catalog, "Custom.User", token);
        await DelegationPackageFiles.EnableAsync(catalog, "Custom.Repository", token);

        // Use existing composition with a real catalog and model loop; only the provider is external fake data.
        await using var events = new DomainEventStream();
        await using var scheduler = DelegateAgentsToolExecutionTests.CreateScheduler();
        var checkpoints = DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints();
        var coordinator = new DelegationCoordinator(scheduler, checkpoints, events, timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var provider = new PackagePersonaProvider();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var pipeline = CreatePipeline(new ToolRegistry([]), events, sanitizer);
        var profile = CreatePackageProfile();
        var factory = new PackageRunnerFactory(context => CreateRunner(provider, pipeline, evidence, sanitizer, profile, context, [], agents: catalog));
        var fixture = DelegateAgentsToolExecutionTests.CreateTool(coordinator, factory, agents: catalog, models: CreateSelector(profile));
        var input = JsonSerializer.Deserialize<DelegateAgentsInput>("""
            {"sharedContext":"Inspect this fixture only.","agents":[
              {"role":"Custom.User","task":"Report the user package.","toolAccess":"readOnly"},
              {"role":"Custom.Repository","task":"Report the repository package.","toolAccess":"readOnly"},
              {"task":"Report the default package.","toolAccess":"readOnly"}]}
            """)!;

        var execution = await fixture.Tool.ExecuteAsync(input, fixture.Context, token);

        Assert.Equal(DelegateAgentsStatus.Completed, execution.Value.Status);
        Assert.Equal(3, provider.Personas.Count);
        foreach (var id in new[] { "Custom.User", "Custom.Repository", "explorer" })
        {
            Assert.Single(execution.Value.Children, child => child.AgentId == id && child.Status == "Completed");
            Assert.Contains(DelegationPackageFiles.Persona(id), provider.Personas);
        }

        // A later cross-root collision is checked on resolution, not hidden by cached metadata.
        await packages.AddAsync(SkillScope.Repository, "Custom.User", token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Tool.ExecuteAsync(input, fixture.Context, token));
        Assert.Equal(3, provider.Personas.Count);
    }

    /// <summary>A real package modified behind a single active child cannot run its replacement persona.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AgentPackages_QueuedTamperingFailsWithoutModelRequest()
    {
        var token = TestContext.Current.CancellationToken;
        using var packages = new DelegationPackageFiles();
        await packages.AddAsync(SkillScope.Maintained, "explorer", token);
        await packages.AddAsync(SkillScope.User, "Custom.User", token);
        using var catalog = packages.CreateCatalog();
        await DelegationPackageFiles.EnableAsync(catalog, "Custom.User", token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runningCheckpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var events = new DomainEventStream();
        await using var subscription = events.Subscribe((observed, _) =>
        {
            if (observed is DelegationCheckpointWritten { Phase: DelegationCheckpointPhase.ChildrenRunning })
            {
                runningCheckpoint.TrySetResult();
            }

            return Task.CompletedTask;
        });
        await using var scheduler = new AgentRunScheduler(
            new AgentSchedulerOptions { MaximumActiveChildren = 1, MaximumActiveChildrenPerParent = 1 },
            timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var coordinator = new DelegationCoordinator(scheduler, DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints(), events, timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var provider = new PackagePersonaProvider(cancellationToken =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(cancellationToken);
        });
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var pipeline = CreatePipeline(new ToolRegistry([]), events, sanitizer);
        var profile = CreatePackageProfile();
        var factory = new PackageRunnerFactory(context => CreateRunner(provider, pipeline, evidence, sanitizer, profile, context, [], agents: catalog));
        var fixture = DelegateAgentsToolExecutionTests.CreateTool(coordinator, factory, agents: catalog, models: CreateSelector(profile));
        var input = JsonSerializer.Deserialize<DelegateAgentsInput>("""
            {"sharedContext":"Inspect only this fixture.","agents":[
              {"task":"Hold the first slot.","toolAccess":"readOnly"},
              {"role":"Custom.User","task":"Wait for the slot.","toolAccess":"readOnly"}]}
            """)!;

        // Observe scheduling and the occupied slot before changing the queued package.
        var running = fixture.Tool.ExecuteAsync(input, fixture.Context, token);
        try
        {
            await DelegationTestProgress.WaitAsync(entered.Task, running, token);
            await DelegationTestProgress.WaitAsync(runningCheckpoint.Task, running, token);
            Assert.False(running.IsCompleted);
            Assert.Single(provider.Personas);
            await File.WriteAllTextAsync(Path.Combine(packages.Package(SkillScope.User, "Custom.User"), "persona.md"), "Replacement must never execute.", token);
            release.TrySetResult();
            var result = await running;

            Assert.Equal(DelegateAgentsStatus.Partial, result.Value.Status);
            Assert.Equal("Failed", Assert.Single(result.Value.Children, child => child.AgentId == "Custom.User").Status);
            Assert.Equal(DelegationPackageFiles.Persona("explorer"), Assert.Single(provider.Personas));
        }
        finally
        {
            release.TrySetResult();
            await running.WaitAsync(token);
        }
    }

    private sealed class PackageRunnerFactory(Func<ToolExecutionContext, IAgentAssignmentRunner> create) : IExplorerAssignmentRunnerFactory
    {
        public IAgentAssignmentRunner Create(ToolExecutionContext parentContext) => create(parentContext);
    }

    private sealed class PackagePersonaProvider(Func<CancellationToken, Task>? beforeResponse = null) : IModelProvider
    {
        public ConcurrentQueue<string> Personas { get; } = new();

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var persona = Assert.Single(request.Messages, message => message.SectionId == "child-role-amendment");
            Assert.Equal(ModelMessageRole.User, persona.Role);
            Personas.Enqueue(persona.GetModelVisibleContent());
            if (beforeResponse is not null)
            {
                await beforeResponse(cancellationToken);
            }

            await Task.Yield();
            yield return new ModelChunk { Output = new TextModelOutput("Completed ordinary package request.") };
        }
    }

    private sealed class DelegationPackageFiles : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "threadsmith-delegation-packages", Guid.NewGuid().ToString("N"));
        private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        public static string Persona(string id) => "Fixture persona: " + id;

        public string Package(SkillScope scope, string id) => Path.Combine(_root, scope.ToString(), id);

        public AgentCatalog CreateCatalog() => new(
            [
                new(SkillScope.Maintained, Path.Combine(_root, "Maintained"), "application:agents", IsMaintained: true),
                new(SkillScope.User, Path.Combine(_root, "User"), "user:agents"),
                new(SkillScope.Repository, Path.Combine(_root, "Repository"), "repository:agents", IsRepositoryControlled: true),
            ],
            Path.Combine(_root, "agent-policy.json"));

        public static async Task EnableAsync(AgentCatalog catalog, string id, CancellationToken cancellationToken)
        {
            var verified = await catalog.HandleAsync(new VerifyAgentCommand(new(id)), cancellationToken);
            Assert.True((await catalog.HandleAsync(new SetAgentEnabledCommand(new(id), true, verified), cancellationToken)).Enabled);
        }

        public async Task AddAsync(SkillScope scope, string id, CancellationToken cancellationToken)
        {
            var path = Package(scope, id);
            Directory.CreateDirectory(path);
            var bytes = Encoding.UTF8.GetBytes(Persona(id));
            await File.WriteAllBytesAsync(Path.Combine(path, "persona.md"), bytes, cancellationToken);
            var manifest = new AgentManifestMetadata
            {
                AgentId = new(id),
                PackageId = "test." + id,
                Version = "1.0.0",
                DisplayName = id,
                Description = "Inspect a fixture assignment.",
                Publisher = "test",
                License = "Apache-2.0",
                Assets = [new() { Path = "persona.md", Bytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), Kind = "instructions" }],
                Requirements = new() { MinimumHostVersion = "1.0.0", MaximumHostVersion = "1.999.999", InheritAvailableTools = true },
                Workflow = new()
                {
                    WorkflowId = "assignment",
                    Steps = [new() { StepId = "assignment", Kind = SkillWorkflowStepKind.InvokeProcedure, InstructionAsset = "persona.md" }],
                },
            };
            await File.WriteAllTextAsync(Path.Combine(path, "agent.json"), JsonSerializer.Serialize(manifest, _json), cancellationToken);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }
}
