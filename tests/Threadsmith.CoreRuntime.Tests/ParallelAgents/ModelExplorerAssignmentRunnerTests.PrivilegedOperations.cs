namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Policies.Commands;
using Threadsmith.Policies.Contracts;
using Threadsmith.Policies.Evaluation;
using Threadsmith.Skills;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>Real artifact and process tools retain child scope, approval and executable policy.</summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("implementer")]
    [InlineData("Custom.Writer")]
    public async Task ToolAuthority_RealArtifactAndProcessRespectPermissions(string agentId)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("threadsmith-child-operations-").FullName;
        try
        {
            await using var events = new DomainEventStream(timeProvider: new FakeTimeProvider());
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var session = SessionId.New();
            var configuration = new ConfigurationBuilder().Build();
            var writer = new WriteFileTool(new WriteFileConfiguration(configuration, configuration, root), new UnusedArtifactConversationStore(), TestPromptLoader.Instance);
            var shell = OperatingSystem.IsWindows() ? "cmd" : "sh";
            var processes = new RecordingChildProcesses(new ProcessManager(sanitizer, NullLogger<ProcessManager>.Instance, new FakeTimeProvider()));
            var process = new RunProcessTool(processes, TestPromptLoader.Instance, requireApproval: false, shellExecutable: shell);
            var registry = new ToolRegistry([writer, process]);
            var pipeline = CreatePipeline(registry, events, sanitizer);
            var profile = CreateProfile();
            var package = StubAgentCatalog.CreatePackage(agentId);
            package = package with { Requirements = package.Requirements with { OptionalTools = ["write_file", "run_process"] } };
            var customCatalog = new StubAgentCatalog();
            customCatalog.Packages[agentId] = package;
            using var shippedCatalog = new AgentCatalog([new(SkillScope.Maintained, Path.Combine(AppContext.BaseDirectory, "agents"), "application:agents", IsMaintained: true)], Path.Combine(root, "agent-policy.json"));
            IAgentCatalog catalog = agentId == "implementer" ? shippedCatalog : customCatalog;
            package = await catalog.ResolveAsync(new(agentId), ct);
            var policy = CreateOperationPolicy(root, shell);
            var artifact = Path.Combine(root, "report.md");
            var outside = Path.Combine(root, "outside.md");
            await File.WriteAllTextAsync(outside, "preserve", ct);

            // Authorized work produces actual bytes and a real subprocess result, not policy-only probes.
            var written = await RunAsync("write_file", JsonSerializer.Serialize(new WriteFileInput("report.md", "child artifact")), false);
            Assert.Equal("child artifact", await File.ReadAllTextAsync(artifact, ct));
            Assert.Equal(1, written.Usage.ToolCalls);
            var executed = await RunAsync("run_process", JsonSerializer.Serialize(new RunProcessInput { Command = "git --version", WorkingDirectory = root }), false);
            Assert.Equal(1, executed.Usage.ToolCalls);
            Assert.Empty(processes.ActiveProcesses);
            Assert.Contains(evidence.Snapshot(session), item => item.RunId == executed.ChildRunId && item.Content.Contains("git version", StringComparison.Ordinal));

            // Declined approval, an outside-scope path and a non-allowlisted command cannot change targets.
            Assert.Equal(1, processes.Calls);
            await RunAsync("write_file", JsonSerializer.Serialize(new WriteFileInput("report.md", "denied", Overwrite: true)), true, expectSuccess: false);
            await RunAsync("write_file", JsonSerializer.Serialize(new WriteFileInput("outside.md", "denied", Overwrite: true)), false, expectSuccess: false);
            await RunAsync("run_process", JsonSerializer.Serialize(new RunProcessInput { Command = "touch denied.txt", WorkingDirectory = root }), false, expectSuccess: false);
            Assert.Equal(1, processes.Calls);
            Assert.Equal("child artifact", await File.ReadAllTextAsync(artifact, ct));
            Assert.Equal("preserve", await File.ReadAllTextAsync(outside, ct));
            Assert.False(File.Exists(Path.Combine(root, "denied.txt")));
            Assert.Empty(processes.ActiveProcesses);

            async Task<AgentRunOutcome> RunAsync(string toolId, string arguments, bool requireApproval, bool expectSuccess = true)
            {
                var assignment = CreateAssignment(profile.Id, [toolId]) with
                {
                    AgentId = package.Identity.AgentId,
                    Package = package,
                    Mode = AgentRunMode.SharedWorkspace,
                    Scope = new() { Files = ["report.md"], IsOwnershipProven = true },
                    Policy = CreateAssignment(profile.Id, [toolId]).Policy with { TrustCeiling = RepositoryTrustLevel.TrustedMutation },
                };
                var plan = CreatePlan(assignment);
                plan = plan with { Provenance = plan.Provenance with { RepositoryIdentity = root, SessionId = session } };
                var parent = CreateParentContext(plan, [toolId]);
                parent = parent with
                {
                    Invocation = parent.Invocation with
                    {
                        RepositoryPath = root,
                        SecurityPolicy = policy,
                        TrustLevel = RepositoryTrustLevel.TrustedMutation,
                        AllowedExecutables = policy.AllowedExecutables,
                        RequireApprovalToolIds = requireApproval ? [toolId] : [],
                    },
                };
                var provider = new ToolAttemptThenResponseProvider(new ToolRequestModelOutput(toolId, arguments));
                var runner = CreateRunner(provider, pipeline, evidence, sanitizer, profile, parent, registry.GetRegistrations(parent.SessionId, parent.RunId), agents: catalog);
                var completions = new ConcurrentQueue<ToolInvocationCompleted>();
                await using var subscription = events.Subscribe((item, _) =>
                {
                    if (item is ToolInvocationCompleted completed && completed.RunId == assignment.ChildRunId)
                    {
                        completions.Enqueue(completed);
                    }

                    return Task.CompletedTask;
                });
                var result = await runner.RunAsync(plan, assignment, ct);
                Assert.Equal(expectSuccess, Assert.Single(completions).Succeeded);
                Assert.Contains(provider.Requests[0].Tools, tool => tool.Name == toolId);
                Assert.Equal(AgentRunStatus.Completed, result.Status);
                return result;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static EffectiveSessionPolicy CreateOperationPolicy(string repository, string shell, string executable = "git")
    {
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var commands = PolicyCompiler.Compile(ShippedCommandPolicy.CreateDefaults(), null, null, platform, shell) with
        {
            Rules = [new() { Id = "fixture-command", Policy = PolicyOutcome.Allow, Matchers = [new() { Type = PolicyMatcherType.Executable, Value = executable }] }],
        };
        return new()
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            Fingerprint = "fixture-child-operations",
            RepositoryPath = repository,
            MaximumTrust = RepositoryTrustLevel.TrustedMutation,
            ReadFolders = [repository],
            MutationRoots = [repository],
            ResourceLimits = ImmutableDictionary<string, int>.Empty.Add("tools:parallel:maximumConcurrency", 1),
            RequireShellApproval = false,
            AllowedExecutables = [shell, executable],
            CommandPolicies = ImmutableDictionary<string, PolicySnapshot>.Empty.Add(shell, commands),
        };
    }

    private sealed class RecordingChildProcesses(IProcessManager inner) : IProcessManager
    {
        public int Calls { get; private set; }

        public IReadOnlyList<ActiveProcessInfo> ActiveProcesses => inner.ActiveProcesses;

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.RunAsync(request, cancellationToken);
        }
    }

    private sealed class UnusedArtifactConversationStore : IConversationStore
    {
        public Task<ConversationMessage> ArchiveMessageAsync(ConversationMessage message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SetModeAsync(SessionId sessionId, ConversationContextMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ConversationStateSnapshot> GetSnapshotAsync(SessionId sessionId, bool includeBodies = true, ConversationHistoryWindow? historyWindow = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(SessionId sessionId, IReadOnlyCollection<ConversationMessageId> messageIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> RemoveMessageBodiesOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
