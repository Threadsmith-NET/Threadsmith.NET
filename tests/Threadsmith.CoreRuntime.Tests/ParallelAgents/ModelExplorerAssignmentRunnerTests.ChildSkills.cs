namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Threadsmith.App;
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
    /// <summary>Verified native and Claude skills share one child slot, evidence owner, and cancellation lifetime.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task ChildSkills_RealPackagesCompleteOrCancelWithinOneChild(bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        using var files = new ChildSkillFiles();
        await files.CreateAsync(ct);
        using var packages = new DelegationPackageFiles();
        const string agentId = "Custom.SkillReader";
        await packages.AddAsync(SkillScope.User, agentId, ct);
        var payload = Path.GetFullPath(Environment.GetEnvironmentVariable("THREADSMITH_TEST_APP_PAYLOAD") ?? AppContext.BaseDirectory);
        var prompts = await DeployedPromptLoader.LoadAsync(payload, ct);
        var userProfile = Path.Combine(files.Root, "profile");
        var installedPackage = Directory.CreateDirectory(Path.Combine(userProfile, ".threadsmith", "agents", agentId)).FullName;
        foreach (var name in new[] { "agent.json", "persona.md" })
        {
            File.Copy(Path.Combine(packages.Package(SkillScope.User, agentId), name), Path.Combine(installedPackage, name));
        }

        using var configuration = new ConfigurationManager();
        using var agents = ApplicationComposition.CreateAgentCatalog(configuration, files.Root, payload, new(), new(), userProfile);
        await agents.RefreshAsync(ct);
        await DelegationPackageFiles.EnableAsync(agents, agentId, ct);
        var originalPackage = await agents.ResolveAsync(new(agentId), ct);
        var catalog = new CompatibleSkillCatalog(
            new SkillCatalog([new SkillCatalogSource(SkillScope.Maintained, files.NativeRoot, "fixture", IsMaintained: true)]),
            new ClaudeSkillCompatibilityCatalog([new ClaudeSkillRoot(SkillScope.Repository, files.ClaudeRoot, "fixture-claude", true)]));
        await catalog.RefreshAsync(ct);
        var policy = new FileSkillTrustPolicyProvider(Path.Combine(files.Root, "policy.json"), new SkillTrustPolicySnapshot());
        var verifier = new CompatibleSkillPackageVerifier(new SkillPackageVerifier(policy), catalog, policy);
        var claude = await verifier.VerifyAsync(await catalog.ResolveAsync(ChildSkillFiles.ClaudeSelector, ct), ct);
        await policy.SetEnabledAsync(claude, enabled: true, ct);

        // Compose the existing skill and child execution paths over one snapshot store and pipeline.
        await using var events = new DomainEventStream();
        var observed = new ConcurrentQueue<IDomainEvent>();
        var skillTerminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStarted = new TaskCompletionSource<AgentRunLifecycleObserved>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminals = 0;
        await using var subscription = events.Subscribe((item, _) =>
        {
            observed.Enqueue(item);
            if (item is AgentRunLifecycleObserved { Status: AgentRunStatus.Running } child)
            {
                childStarted.TrySetResult(child);
            }

            if (item is SkillInvocationCompleted && Interlocked.Increment(ref terminals) == (cancel ? 1 : 2))
            {
                skillTerminal.TrySetResult();
            }

            return Task.CompletedTask;
        });
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var registry = new ToolRegistry([new ReadFileTool(prompts, sanitizer)]);
        var pipeline = CreatePipeline(registry, events, sanitizer);
        var snapshots = new ConversationToolSnapshotStore();
        var profile = CreateProfile();
        profile = profile with { ContextWindow = 128_000, Capabilities = profile.Capabilities with { StructuredOutput = true } };
        string[] ids = ["read_file", "inspect_skill", "invoke_skill"];
        var assignment = CreateAssignment(profile.Id, ids);
        var plan = CreatePlan(assignment);
        plan = plan with { Provenance = plan.Provenance with { RepositoryIdentity = files.Root } };
        var parent = CreateParentContext(plan, ids);
        parent = parent with
        {
            Invocation = parent.Invocation with
            {
                RepositoryPath = files.Root,
                ApprovedRoots = [files.Root],
                VisibleSourceFrontier = null,
            },
        };
        var modelCatalog = new ConfiguredModelCatalog([profile]);
        var compatibility = new SkillCompatibilityEvaluator(registry, modelCatalog, "1.0.0");
        var procedureProvider = new ChildSkillReadProvider(files.ReadPath, cancel);
        var procedures = new ModelSkillProcedureRunner(
            procedureProvider,
            registry,
            pipeline,
            sanitizer,
            (_, _) => Task.FromResult(parent.Invocation),
            prompts,
            catalog: modelCatalog,
            snapshots: snapshots);
        var state = new ChildSkillStateStore();
        await using var workflow = new SkillWorkflowOrchestrator(
            catalog,
            verifier,
            compatibility,
            new CompatibleSkillContentLoader(new SkillContentLoader(sanitizer, prompts), catalog, sanitizer),
            new BoundedJsonSchemaValidator(),
            procedures,
            prompts,
            state,
            (_, _) => Task.FromResult(new SkillInvocationHostContext
            {
                WorkspaceId = parent.Invocation.WorkspaceId,
                Trust = RepositoryTrustLevel.TrustedRead,
                Phase = RunPhase.EvidenceCollection,
            }),
            events,
            snapshots,
            timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch),
            tools: registry);
        var application = new SkillApplication(
            catalog,
            verifier,
            policy,
            compatibility,
            workflow,
            state,
            new SkillPackageInstaller(Path.Combine(files.Root, "store"), Path.Combine(files.Root, "quarantine")));
        registry.RegisterOrReplace(new InspectSkillTool(application, application, prompts, new BoundedJsonSchemaValidator()), new(ToolActivitySourceKind.BuiltIn));
        registry.RegisterOrReplace(new InvokeSkillTool(workflow, prompts, catalog: catalog, state: state), new(ToolActivitySourceKind.BuiltIn));
        var provider = new ChildSkillOuterProvider();
        var factory = new ModelExplorerAssignmentRunnerFactory(
            new AgentContextAssembler(evidence),
            new AgentFindingAdmission(evidence),
            new AgentModelSelector(modelCatalog, new DefaultModelSelectionPolicy(modelCatalog)),
            provider,
            pipeline,
            evidence,
            new StubInstructionProvider(),
            snapshots,
            sanitizer,
            CreateOptions(),
            prompts,
            agents: agents);
        await using var scheduler = CreateScheduler();
        var coordinator = new DelegationCoordinator(
            scheduler,
            DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints(),
            events,
            timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));

        var fixture = DelegateAgentsToolExecutionTests.CreateTool(
            coordinator,
            factory,
            CreateOptions(),
            prompts,
            agents: agents,
            registrations: registry.GetRegistrations(parent.SessionId, parent.RunId),
            registry: registry,
            toolSnapshots: snapshots,
            repositoryPath: files.Root,
            models: CreateSelector(profile));
        parent = fixture.Context with
        {
            Invocation = fixture.Context.Invocation with
            {
                ModelProfileId = profile.Id,
                ApprovedRoots = [files.Root],
                VisibleSourceFrontier = null,
            },
        };
        var input = new DelegateAgentsInput
        {
            SharedContext = "Read the assigned fixture using the two skills.",
            Agents = [new() { AgentId = agentId, Task = "Complete both read-only skills.", ToolAccess = DelegateAgentToolAccess.ReadOnly }],
        };

        // Cancel only after the inner model is observably active; cleanup always joins before disposing files.
        var running = fixture.Tool.ExecuteAsync(input, parent, ct);
        try
        {
            if (cancel)
            {
                await Task.WhenAny(procedureProvider.Entered.Task, running).WaitAsync(ct);
                if (!procedureProvider.Entered.Task.IsCompleted)
                {
                    Assert.Fail(JsonSerializer.Serialize(await running));
                }

                var active = await childStarted.Task.WaitAsync(ct);
                Assert.Equal(procedureProvider.Requests[0].RunId, active.ChildRunId);
                Assert.True(await coordinator.HandleAsync(new CancelAgentAssignmentCommand(active.DelegationId, active.AssignmentId), ct));
            }

            var joined = await running.WaitAsync(ct);
            var outcome = Assert.Single(joined.Value.Children);
            var activeChild = await childStarted.Task.WaitAsync(ct);
            var childRunId = activeChild.ChildRunId;
            Assert.Equal(agentId, outcome.AgentId);
            Assert.Equal(cancel ? "Cancelled" : "Completed", outcome.Status);
            Assert.Equal(activeChild.AssignmentId.Value.ToString("D"), outcome.AssignmentId);
            Assert.Equal(originalPackage.Persona, Assert.Single(provider.Requests[0].Messages, message => message.SectionId == "child-role-amendment").GetModelVisibleContent());
            await skillTerminal.Task.WaitAsync(ct);
            Assert.All(procedureProvider.Requests, request => Assert.Equal(childRunId, request.RunId));
            Assert.DoesNotContain(procedureProvider.Requests.SelectMany(request => request.Tools), tool => tool.Name == "delegate_agents");
            Assert.All(state.Checkpoints.Values, checkpoint =>
            {
                Assert.True(checkpoint.IsChildAgent);
                Assert.Equal(childRunId, checkpoint.RunId);
            });
            var progress = observed.OfType<SkillWorkflowCheckpointWritten>().ToArray();
            Assert.NotEmpty(progress);
            Assert.All(progress, item =>
            {
                Assert.Equal(childRunId, item.RunId);
                Assert.NotNull(item.InvokingToolInvocationId);
            });
            if (cancel)
            {
                Assert.True(procedureProvider.Stopped);
                Assert.Single(state.Checkpoints);
                Assert.Equal(SkillInvocationStatus.Cancelled, Assert.Single(state.Checkpoints.Values).Status);
            }
            else
            {
                Assert.Equal(2, state.Checkpoints.Count);
                Assert.All(state.Checkpoints.Values, checkpoint => Assert.Equal(SkillInvocationStatus.Completed, checkpoint.Status));
                Assert.Equal(3, state.Checkpoints.Values.Sum(checkpoint => checkpoint.Steps.Count));
                Assert.Equal(6, procedureProvider.Requests.Count);
                Assert.Equal(5, provider.Requests.Count);
                Assert.Contains(evidence.Snapshot(parent.SessionId), item => item.RunId == childRunId && item.Content.Contains("child-skill-read-marker", StringComparison.Ordinal));
                Assert.Equal("Both skills completed.", outcome.Summary);

                // A validly rehashed persona still needs explicit approval before another launch.
                const string replacement = "Updated custom skill-reader persona.";
                var packagePath = installedPackage;
                var manifestPath = Path.Combine(packagePath, "agent.json");
                var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, ct))!;
                var bytes = Encoding.UTF8.GetBytes(replacement);
                manifest["assets"]![0]!["bytes"] = bytes.Length;
                manifest["assets"]![0]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                await File.WriteAllBytesAsync(Path.Combine(packagePath, "persona.md"), bytes, ct);
                await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(), ct);
                var requests = provider.Requests.Count;
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Tool.ExecuteAsync(input, parent, ct));
                Assert.Equal(requests, provider.Requests.Count);
                await DelegationPackageFiles.EnableAsync(agents, agentId, ct);
                var reapproved = await agents.ResolveAsync(new(agentId), ct);
                Assert.NotEqual(originalPackage.Identity.Digest, reapproved.Identity.Digest);
                Assert.Equal(replacement, reapproved.Persona);
                var relaunched = await fixture.Tool.ExecuteAsync(input, parent, ct);
                Assert.Equal("Completed", Assert.Single(relaunched.Value.Children).Status);
                Assert.Equal(replacement, Assert.Single(provider.Requests[^1].Messages, message => message.SectionId == "child-role-amendment").GetModelVisibleContent());
            }
        }
        finally
        {
            procedureProvider.Release.TrySetResult();
            try
            {
                await running;
            }
            finally
            {
                snapshots.Release(parent.Invocation.ModelVisibleToolSnapshotId!.Value);
            }
        }
    }

    private sealed class ChildSkillOuterProvider : IModelProvider
    {
        public List<ModelStreamRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            await Task.Yield();
            if (Requests.Count is > 1 and <= 5)
            {
                var previous = request.Messages.Last(message => message.Role == ModelMessageRole.Tool);
                Assert.False(previous.IsError, previous.GetModelVisibleContent());
                if (previous.ToolName == "invoke_skill")
                {
                    using var envelope = JsonDocument.Parse(previous.GetModelVisibleContent());
                    var result = envelope.RootElement.GetProperty("content");
                    Assert.Equal("Completed", result.GetProperty("status").GetString());
                    var output = result.GetProperty("output");
                    Assert.Equal(Requests.Count == 3 ? "Native read completed." : "Claude read completed.", output.GetProperty("summary").GetString());
                }
            }

            var selector = Requests.Count <= 2 ? ChildSkillFiles.NativeSelector : ChildSkillFiles.ClaudeSelector;
            yield return new ModelChunk
            {
                Output = Requests.Count switch
                {
                    1 or 3 => new ToolRequestModelOutput("inspect_skill", JsonSerializer.Serialize(new { selector })),
                    2 or 4 => new ToolRequestModelOutput("invoke_skill", JsonSerializer.Serialize(new { selector, input = new { } })),
                    5 => new TextModelOutput("Both skills completed."),
                    _ => new TextModelOutput("Reapproved persona accepted."),
                },
            };
        }
    }

    private sealed class ChildSkillReadProvider : IModelProvider
    {
        private readonly string _path;
        private readonly bool _block;

        public ChildSkillReadProvider(string path, bool block)
        {
            _path = path;
            _block = block;
        }

        public List<ModelStreamRequest> Requests { get; } = [];

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Stopped { get; private set; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            Entered.TrySetResult();
            try
            {
                if (_block)
                {
                    await Release.Task.WaitAsync(cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Assert.Contains(request.Tools, tool => tool.Name == "read_file");
                if (request.ToolContinuationRound > 0)
                {
                    Assert.Contains(request.Messages, message => message.Role == ModelMessageRole.Tool && message.GetModelVisibleContent().Contains("child-skill-read-marker", StringComparison.Ordinal));
                }

                yield return new ModelChunk
                {
                    Output = request.ToolContinuationRound == 0
                        ? new ToolRequestModelOutput("read_file", JsonSerializer.Serialize(new { path = _path }))
                        : null,
                    Text = request.ToolContinuationRound == 0
                        ? null
                        : JsonSerializer.Serialize(new { summary = Requests.Count <= 4 ? "Native read completed." : "Claude read completed." }),
                };
            }
            finally
            {
                Stopped = true;
            }
        }
    }

    private sealed class ChildSkillFiles : IDisposable
    {
        public const string NativeSelector = "Maintained:child-read";
        public const string ClaudeSelector = "claude:Repository:child-read";

        private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "threadsmith-child-skills", Guid.NewGuid().ToString("N"));

        public string NativeRoot => Path.Combine(Root, "native");

        public string ClaudeRoot => Path.Combine(Root, "claude");

        public string ReadPath => Path.Combine(Root, "input.txt");

        public async Task CreateAsync(CancellationToken cancellationToken)
        {
            // Build a real hashed two-step native package and a Claude adapter input in isolated roots.
            var native = Path.Combine(NativeRoot, "child-read");
            var claude = Path.Combine(ClaudeRoot, "child-read");
            Directory.CreateDirectory(native);
            Directory.CreateDirectory(claude);
            await File.WriteAllTextAsync(ReadPath, "child-skill-read-marker", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(claude, "SKILL.md"), "---\nname: child-read\ndescription: Read the assigned fixture.\nallowed-tools: Read\n---\nRead the fixture and summarize.\n", cancellationToken);
            var assets = new List<SkillAssetMetadata>();
            foreach (var (name, content, kind) in new[]
            {
                ("instructions.md", "Read the assigned fixture and summarize.", "instructions"),
                ("output.json", "{\"type\":\"object\",\"properties\":{\"summary\":{\"type\":\"string\"}},\"required\":[\"summary\"],\"additionalProperties\":false}", "output-schema"),
            })
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                await File.WriteAllBytesAsync(Path.Combine(native, name), bytes, cancellationToken);
                assets.Add(new SkillAssetMetadata { Path = name, Bytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), Kind = kind, Required = true });
            }

            var step = new SkillWorkflowStep { StepId = "read", Kind = SkillWorkflowStepKind.InvokeProcedure, InstructionAsset = "instructions.md", OutputSchemaAsset = "output.json" };
            var metadata = new SkillManifestMetadata
            {
                SkillId = new("child-read"), PackageId = "fixture.child-read", Version = "1.0.0", DisplayName = "Child read", Description = "Read-only child integration fixture.",
                Publisher = "Fixture", License = "Apache-2.0", Assets = assets,
                Requirements = new SkillRequirementSet { RequiredTools = ["read_file"], MinimumTrust = RepositoryTrustLevel.TrustedRead, MinimumHostVersion = "1.0.0", MaximumHostVersion = "2.0.0" },
                Workflow = new SkillWorkflowDefinition { WorkflowId = "child-read", Steps = [step, step with { StepId = "summarize", DependsOn = ["read"] }] },
            };
            await File.WriteAllTextAsync(Path.Combine(native, "skill.json"), JsonSerializer.Serialize(metadata, _json), cancellationToken);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class ChildSkillStateStore : ISkillStateStore
    {
        public Dictionary<SkillInvocationId, SkillWorkflowCheckpoint> Checkpoints { get; } = [];

        public Task SaveCheckpointAsync(SkillWorkflowCheckpoint checkpoint, SkillCheckpointVersion? expectedVersion, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Checkpoints[checkpoint.InvocationId] = checkpoint;
            return Task.CompletedTask;
        }

        public Task<SkillWorkflowCheckpoint?> GetCheckpointAsync(SkillInvocationId invocationId, CancellationToken cancellationToken = default) => Task.FromResult(Checkpoints.GetValueOrDefault(invocationId));

        public Task SaveVerificationAsync(SkillVerificationRecord verification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<SkillVerificationRecord?> GetVerificationAsync(SkillDigest digest, SkillScope scope, string source, CancellationToken cancellationToken = default) => Task.FromResult<SkillVerificationRecord?>(null);

        public Task SavePinAsync(SkillId skillId, SkillPackageIdentity identity, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<SkillPackageIdentity?> GetPinAsync(SkillId skillId, CancellationToken cancellationToken = default) => Task.FromResult<SkillPackageIdentity?>(null);

        public Task<bool> HasActivePackageReferenceAsync(SkillPackageIdentity identity, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
