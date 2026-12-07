namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Models.OpenAiCompatible;
using Threadsmith.Skills;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Threadsmith.Tools.PullRequests;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    private static readonly string[] _reviewPackageIds = ["securityReviewer", "testReviewer", "performanceReviewer", "bugReviewer", "architectureReviewer"];
    private static readonly string[] _reviewCoverage = ["Example.cs"];
    private static readonly string[] _reviewLimitations = ["architecture coverage unavailable"];

    /// <summary>The deployed review workflow delegates once, joins all specialists, and retains incomplete coverage.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Integration")]
    public async Task MaintainedReview_ParentWorkflowJoinsPublishedPackages(bool partial, bool capturedPr)
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = Environment.GetEnvironmentVariable("THREADSMITH_TEST_APP_PAYLOAD");
        IPromptLoader prompts = payload is null ? TestPromptLoader.Instance : await DeployedPromptLoader.LoadAsync(payload, ct);
        payload ??= AppContext.BaseDirectory;
        var root = Directory.CreateTempSubdirectory("threadsmith-review-installation-").FullName;
        try
        {
            // Read actual packaged definitions; there is no canned skill procedure or child-runner replacement.
            await File.WriteAllTextAsync(Path.Combine(root, "Example.cs"), "class Example { }\n", ct);
            using var agents = new AgentCatalog([new(SkillScope.Maintained, Path.Combine(payload, "agents"), "application:agents", IsMaintained: true)], Path.Combine(root, "agent-policy.json"));
            var personas = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var id in _reviewPackageIds)
            {
                personas[id] = (await agents.ResolveAsync(new(id), ct)).Persona;
            }

            var skills = new SkillCatalog([new(SkillScope.Maintained, Path.Combine(payload, "MaintainedSkills"), "application:skills", IsMaintained: true)]);
            await skills.RefreshAsync(ct);
            await using var events = new DomainEventStream();
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var snapshots = new ConversationToolSnapshotStore();
            var processes = new ReviewProcessBoundary();
            var shell = OperatingSystem.IsWindows() ? "cmd" : "sh";
            var registry = new ToolRegistry([new RunProcessTool(processes, prompts, requireApproval: false, shellExecutable: shell)]);
            await using var operation = new ToolOperationScope(ct);
            var prProvider = new ReviewPrProvider();
            if (capturedPr)
            {
                var prOptions = new PrFetchOptions
                {
                    TimeoutSeconds = 0,
                    Providers = new Dictionary<string, PullRequestProviderOptions>
                    {
                        ["fixture"] = new() { Type = prProvider.Type, Enabled = true },
                    },
                };
                registry.RegisterOrReplace(new PrFetchTool([prProvider], prOptions, prompts), new(ToolActivitySourceKind.BuiltIn));
            }

            var pipeline = CreatePipeline(registry, events, sanitizer);
            var profile = CreateRoleProfile();
            profile = profile with { ContextWindow = 128_000, Capabilities = profile.Capabilities with { StructuredOutput = true } };
            var models = new ConfiguredModelCatalog([profile]);
            var specialistId = ModelProfileId.New();
            var trusted = new EffectiveModelProviderCatalog(
                new ModelProviderCatalogConfiguration
                {
                    Providers =
                    [
                        new OpenAiCompatibleProviderConfiguration
                        {
                            Id = "review-specialist",
                            Name = "review-specialist",
                            BaseUri = new Uri("https://review.invalid/v1"),
                            Models =
                            [
                                new OpenAiCompatibleModelConfiguration
                                {
                                    Id = specialistId,
                                    Name = "specialist",
                                    ModelId = "specialist",
                                    ContextWindow = 128_000,
                                    MaximumOutputTokens = 4_096,
                                    Capabilities = profile.Capabilities,
                                    SupportedReasoningLevels = [ReasoningLevel.None],
                                },
                            ],
                        },
                    ],
                },
                new ModelProviderRegistry([new OpenAiCompatibleProviderRegistration()]));
            var routes = new AgentRoleModelPolicy(trusted, [new(AgentRole.SecurityReviewer, "review-specialist", specialistId, ReasoningLevel.None)]);
            var selector = new AgentModelSelector(models, new DefaultModelSelectionPolicy(models), roleModels: routes);
            var lead = new ReviewLeadProvider(partial, capturedPr);
            var expectedProfiles = _reviewPackageIds.ToDictionary(id => id, id => id == "securityReviewer" ? specialistId : profile.Id, StringComparer.Ordinal);
            var children = new ReviewSpecialistProvider(personas, expectedProfiles, root, partial, lead);
            var options = CreateOptions();
            var runners = new ModelExplorerAssignmentRunnerFactory(
                new AgentContextAssembler(evidence),
                new AgentFindingAdmission(evidence),
                selector,
                children,
                pipeline,
                evidence,
                new StubInstructionProvider(),
                snapshots,
                sanitizer,
                options,
                prompts,
                trustedModels: children,
                agents: agents);
            await using var scheduler = DelegateAgentsToolExecutionTests.CreateScheduler();
            var coordinator = new DelegationCoordinator(scheduler, DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints(), events, timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
            var fixture = DelegateAgentsToolExecutionTests.CreateTool(coordinator, runners, options, prompts, agents: agents, registry: registry, toolSnapshots: snapshots, repositoryPath: root, models: selector);
            registry.RegisterOrReplace(fixture.Tool, new(ToolActivitySourceKind.BuiltIn));
            var policy = CreateOperationPolicy(root, shell, "dotnet") with { AllowedNetworkHosts = [prProvider.ApiHost] };
            var context = fixture.Context.Invocation with
            {
                ModelProfileId = profile.Id,
                SecurityPolicy = policy,
                AllowedExecutables = policy.AllowedExecutables,
                ApprovedRoots = [root],
                AllowedNetworkHosts = [prProvider.ApiHost],
                OperationScope = operation,
            };
            var procedures = new ModelSkillProcedureRunner(lead, registry, pipeline, sanitizer, (_, _) => Task.FromResult(context), prompts, catalog: models, snapshots: snapshots);
            var state = new ChildSkillStateStore();
            await using var workflow = new SkillWorkflowOrchestrator(
                skills,
                new SkillPackageVerifier(new SkillTrustPolicySnapshot()),
                new SkillCompatibilityEvaluator(registry, models, "1.0.0"),
                new SkillContentLoader(sanitizer, prompts),
                new BoundedJsonSchemaValidator(),
                procedures,
                prompts,
                state,
                (_, _) => Task.FromResult(new SkillInvocationHostContext { WorkspaceId = context.WorkspaceId, RepositoryPath = root, Trust = RepositoryTrustLevel.TrustedBuild, Phase = RunPhase.EvidenceCollection, ModelProfileId = profile.Id }),
                events,
                snapshots,
                timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch),
                tools: registry);

            // Invoke from the parent with its exact tool snapshot. The lead resumes only after the five-way join.
            var snapshot = snapshots.Capture(fixture.Context.SessionId, fixture.Context.RunId, registry.GetRegistrations(fixture.Context.SessionId, fixture.Context.RunId), context);
            try
            {
                var result = await workflow.InvokeAsync(
                    new SkillInvocationRequest
                    {
                        InvocationId = SkillInvocationId.New(), SessionId = fixture.Context.SessionId, RunId = fixture.Context.RunId,
                        WorkspaceId = context.WorkspaceId, CallerToolSnapshotId = snapshot, Selector = "Maintained:review",
                        InputJson = capturedPr
                            ? JsonSerializer.Serialize(new { mode = "pullRequest", url = ReviewPrProvider.Url })
                            : "{\"mode\":\"specialInstructions\",\"instructions\":\"Review the local Example.cs change; preserve the checkout.\"}",
                        HostBudget = new SkillBudget(),
                    },
                    ct);
                Assert.True(result.Status == SkillInvocationStatus.Completed, JsonSerializer.Serialize(result));
                Assert.Equal(capturedPr ? 3 : 2, lead.Requests);
                Assert.Equal(capturedPr ? 1 : 0, prProvider.DiffAcquisitions);
                Assert.Equal(capturedPr ? 1 : 0, lead.Fetches);
                if (capturedPr)
                {
                    Assert.Equal(5, children.EvidenceReads.Count);
                    Assert.All(children.EvidenceReads.Values, snapshotId => Assert.Equal(lead.SnapshotId, snapshotId));
                }

                Assert.Equal(1, lead.Delegations);
                Assert.Equal(5, children.Runs.Count);
                Assert.Equal(_reviewPackageIds.Order(StringComparer.Ordinal), children.Runs.Values.Order(StringComparer.Ordinal));
                var process = Assert.Single(processes.Requests);
                Assert.Equal("testReviewer", children.Runs[process.RunId]);
                Assert.Contains(" build Example.csproj --no-restore", string.Join(' ', process.Arguments), StringComparison.Ordinal);
                Assert.Contains(partial ? "architectureReviewer: partial" : "Five specialists completed", result.Response, StringComparison.Ordinal);
                Assert.DoesNotContain("clean review", result.Response, StringComparison.OrdinalIgnoreCase);
                Assert.False(Assert.Single(state.Checkpoints.Values).IsChildAgent);
            }
            finally
            {
                snapshots.Release(snapshot);
                snapshots.Release(fixture.Context.Invocation.ModelVisibleToolSnapshotId!.Value);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ReviewLeadProvider : IModelProvider
    {
        private readonly bool _partial;
        private readonly bool _capturedPr;

        public ReviewLeadProvider(bool partial, bool capturedPr)
        {
            _partial = partial;
            _capturedPr = capturedPr;
        }

        public Guid? SnapshotId { get; private set; }

        public int Fetches { get; private set; }

        public int Requests { get; private set; }

        public int Delegations { get; private set; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            await Task.Yield();
            if (_capturedPr && Requests == 1)
            {
                Assert.Contains(request.Tools, tool => tool.Name == "pr_fetch");
                Fetches++;
                yield return new ModelChunk
                {
                    Output = new ToolRequestModelOutput("pr_fetch", JsonSerializer.Serialize(new { url = ReviewPrProvider.Url, kind = "diff" })),
                };
                yield break;
            }

            if (Requests == (_capturedPr ? 2 : 1))
            {
                if (_capturedPr)
                {
                    var fetched = Assert.Single(request.Messages, item => item.Role == ModelMessageRole.Tool && item.ToolName == "pr_fetch");
                    Assert.False(fetched.IsError, fetched.GetModelVisibleContent());
                    using var captured = JsonDocument.Parse(fetched.GetModelVisibleContent());
                    SnapshotId = captured.RootElement.GetProperty(nameof(PrFetchOutput.SnapshotId)).GetGuid();
                }

                Assert.Contains(request.Tools, tool => tool.Name == "delegate_agents");
                Delegations++;
                yield return new ModelChunk
                {
                    Output = new ToolRequestModelOutput("delegate_agents", JsonSerializer.Serialize(new
                    {
                        sharedContext = "Review Example.cs. Preserve files. Only testReviewer may build or test. Return status, summary, findings, coverage and limitations."
                            + (SnapshotId is { } snapshot ? $" Read captured PR snapshot {snapshot:D} with read_agent_evidence; do not refetch the PR." : string.Empty),
                        agents = _reviewPackageIds.Select(role => new { role, task = "Review the local change using your specialty.", toolAccess = "inherit" }),
                    })),
                };
                yield break;
            }

            var message = Assert.Single(request.Messages, item => item.Role == ModelMessageRole.Tool && item.ToolName == "delegate_agents");
            Assert.False(message.IsError, message.GetModelVisibleContent());
            var responses = message.GetModelVisibleContent().Split('\n')
                .Where(line => line.StartsWith("{\"status\":", StringComparison.Ordinal))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .ToArray();
            Assert.Equal(5, responses.Length);
            string? receivedLimitation = null;
            foreach (var id in _reviewPackageIds)
            {
                var response = Assert.Single(responses, item => item.GetProperty("summary").GetString() == id + " result");
                var incomplete = _partial && id == "architectureReviewer";
                Assert.Equal(incomplete ? "partial" : "complete", response.GetProperty("status").GetString());
                Assert.Equal(_reviewCoverage, response.GetProperty("coverage").EnumerateArray().Select(item => item.GetString()));
                var limitations = response.GetProperty("limitations").EnumerateArray().Select(item => item.GetString()).ToArray();
                Assert.Equal(incomplete ? _reviewLimitations : [], limitations);
                if (incomplete)
                {
                    receivedLimitation = Assert.Single(limitations);
                }
            }

            yield return new ModelChunk
            {
                Text = JsonSerializer.Serialize(new
                {
                    succeeded = true,
                    delivery = "inline",
                    response = receivedLimitation is not null
                        ? $"architectureReviewer: partial; {receivedLimitation}. Review incomplete."
                        : "Five specialists completed; fixture process validation only.",
                }),
            };
        }
    }

    private sealed class ReviewSpecialistProvider : IModelProvider
    {
        private readonly IReadOnlyDictionary<string, string> _personas;
        private readonly IReadOnlyDictionary<string, ModelProfileId> _profiles;
        private readonly string _root;
        private readonly bool _partial;

        private readonly ReviewLeadProvider _lead;

        public ReviewSpecialistProvider(IReadOnlyDictionary<string, string> personas, IReadOnlyDictionary<string, ModelProfileId> profiles, string root, bool partial, ReviewLeadProvider lead)
        {
            _personas = personas;
            _profiles = profiles;
            _root = root;
            _partial = partial;
            _lead = lead;
        }

        public ConcurrentDictionary<RunId, string> Runs { get; } = new();

        public ConcurrentDictionary<RunId, Guid> EvidenceReads { get; } = new();

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var persona = Assert.Single(request.Messages, message => message.SectionId == "child-role-amendment");
            var id = Assert.Single(_personas, item => item.Value == persona.GetModelVisibleContent()).Key;
            Assert.Equal(_profiles[id], request.ResolvedProfileId);
            Assert.Equal(ModelMessageRole.User, persona.Role);
            Assert.DoesNotContain(request.Tools, tool => tool.Name is "delegate_agents" or "pr_fetch");
            Runs.TryAdd(request.RunId, id);
            await Task.Yield();
            if (_lead.SnapshotId is { } snapshotId)
            {
                Assert.Contains(request.Messages, message => message.SectionId == "child-assignment"
                    && message.GetModelVisibleContent().Contains(snapshotId.ToString("D"), StringComparison.Ordinal));
                var read = request.Messages.SingleOrDefault(message => message.Role == ModelMessageRole.Tool && message.ToolName == ChildAgentEvidenceTool.ToolId);
                if (read is null)
                {
                    Assert.Contains(request.Tools, tool => tool.Name == ChildAgentEvidenceTool.ToolId);
                    yield return new ModelChunk
                    {
                        Output = new ToolRequestModelOutput(ChildAgentEvidenceTool.ToolId, JsonSerializer.Serialize(new { evidenceId = snapshotId })),
                    };
                    yield break;
                }

                Assert.False(read.IsError, read.GetModelVisibleContent());
                Assert.Contains("+captured-review-change", read.GetModelVisibleContent(), StringComparison.Ordinal);
                Assert.DoesNotContain(ReviewPrProvider.Diff, read.GetModelVisibleContent(), StringComparison.Ordinal);
                Assert.Contains("startColumn=", read.GetModelVisibleContent(), StringComparison.Ordinal);
                EvidenceReads.TryAdd(request.RunId, snapshotId);
            }

            if (id == "testReviewer" && !request.Messages.Any(message => message.Role == ModelMessageRole.Tool && message.ToolName == "run_process"))
            {
                Assert.Contains(request.Tools, tool => tool.Name == "run_process");
                yield return new ModelChunk { Output = new ToolRequestModelOutput("run_process", JsonSerializer.Serialize(new { command = "dotnet build Example.csproj --no-restore", workingDirectory = _root })) };
                yield break;
            }

            if (id == "testReviewer")
            {
                var result = Assert.Single(request.Messages, message => message.Role == ModelMessageRole.Tool && message.ToolName == "run_process");
                Assert.False(result.IsError, result.GetModelVisibleContent());
                Assert.Contains("fixture build completed", result.GetModelVisibleContent(), StringComparison.Ordinal);
            }

            yield return new ModelChunk
            {
                Output = new TextModelOutput(JsonSerializer.Serialize(new
                {
                    status = _partial && id == "architectureReviewer" ? "partial" : "complete",
                    summary = id + " result",
                    findings = Array.Empty<object>(),
                    coverage = _reviewCoverage,
                    limitations = _partial && id == "architectureReviewer" ? _reviewLimitations : [],
                })),
            };
        }
    }

    private sealed class ReviewPrProvider : IPullRequestProvider
    {
        public const string Url = "https://review.example/org/repo/pull/1";
        public static readonly string Diff = "diff --git a/Example.cs b/Example.cs\n+captured-review-change\n" + new string('x', 14_000);

        public string Type => "fixture";

        public string WebHost => "review.example";

        public string ApiHost => "api.review.example";

        public IReadOnlyList<string> DefaultUrlPatterns => ["https://review.example/*"];

        public int DiffAcquisitions { get; private set; }

        public void ValidateConfiguration(PullRequestProviderOptions options) => Assert.Equal(Type, options.Type);

        public PullRequestTarget ParseUrl(string url)
        {
            Assert.Equal(Url, url);
            return new(url, "/pull/1", "org/repo", "1");
        }

        public Task<PullRequestMetadata> GetMetadataAsync(PullRequestTarget target, PullRequestProviderOptions options, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new PullRequestMetadata(Url, "org/repo", "1", "Fixture review", string.Empty, "open", "org/repo", "source", "org/repo", "destination", "revision", 1));
        }

        public async IAsyncEnumerable<PullRequestPage> ReadPagesAsync(PullRequestTarget target, PullRequestProviderOptions options, PrFetchKind kind, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new("files", [new("Example.cs", null, "modified")], string.Empty, []);
            if (kind == PrFetchKind.Diff)
            {
                DiffAcquisitions++;
                yield return new("diff", [], Diff, []);
            }
        }
    }

    private sealed class ReviewProcessBoundary : IProcessManager
    {
        public ConcurrentQueue<ProcessExecutionRequest> Requests { get; } = new();

        public IReadOnlyList<ActiveProcessInfo> ActiveProcesses => [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Enqueue(request);
            return Task.FromResult(new ProcessExecutionResult(1, 0, "fixture build completed", string.Empty, false, false, false, TimeSpan.Zero));
        }
    }
}
