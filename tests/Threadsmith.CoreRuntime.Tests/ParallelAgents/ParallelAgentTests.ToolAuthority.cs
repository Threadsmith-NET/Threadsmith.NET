namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Collections.Immutable;
using Threadsmith.Core;
using Threadsmith.Policies.Commands;
using Threadsmith.Policies.Contracts;
using Threadsmith.Policies.Evaluation;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ParallelAgentTests
{
    /// <summary>Mode and named declarations constrain direct dispatch independently of planning.</summary>
    [Theory]
    [InlineData("write_file", ToolCategory.FileWrite, ToolSideEffect.WritesFiles)]
    [InlineData("edit_source", ToolCategory.FileWrite, ToolSideEffect.WritesFiles)]
    [InlineData("run_process", ToolCategory.ProcessExecution, ToolSideEffect.ExecutesCode)]
    public void ToolAuthority_PrivilegedToolsRequireDeclarationAndInherit(string id, ToolCategory category, ToolSideEffect sideEffect)
    {
        var tool = new ScopeProbeTool(id, category, sideEffect);
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        package = package with { Requirements = package.Requirements with { OptionalTools = [id] } };
        var assignment = CreateAssignment(AgentRole.Explorer, "src/A.cs") with
        {
            Mode = AgentRunMode.SharedWorkspace,
            Package = package,
            Policy = CreatePolicy() with { AllowedToolIds = [id] },
        };
        var parent = new ToolInvocationContext
        {
            RepositoryPath = Environment.CurrentDirectory,
            TrustLevel = RepositoryTrustLevel.FullyTrustedAutomation,
            AllowedToolIds = [id],
            RequestedBy = "model",
        };
        var policy = new DefaultPolicyEngine();
        var child = AgentToolPolicy.Scope(parent, CreatePlan(assignment), assignment, parent.RepositoryPath);

        Assert.True(policy.Evaluate(tool, "src/A.cs", child).IsAllowed);
        Assert.False(policy.Evaluate(tool, "src/B.cs", child).IsAllowed);
        Assert.Equal(parent.ApprovedRoots, child.ApprovedRoots);

        // Missing declarations and read-only assignments cannot recover authority from allowed IDs.
        foreach (var restricted in new[]
        {
            assignment with { Package = null },
            assignment with { Mode = AgentRunMode.ReadOnlyBaseline },
        })
        {
            var context = AgentToolPolicy.Scope(parent, CreatePlan(restricted), restricted, parent.RepositoryPath);
            Assert.False(policy.Evaluate(tool, "src/A.cs", context).IsAllowed);
        }

        // A directly constructed child context lacks host-owned mode/scope and fails closed.
        Assert.False(policy.Evaluate(tool, "src/A.cs", parent with { IsChildAgent = true }).IsAllowed);
    }

    /// <summary>Recursive delegation stays unavailable even when a supplied definition claims child support.</summary>
    [Fact]
    public void ToolAuthority_RecursiveDelegationCannotBeEnabledByDefinition()
    {
        var tool = new ScopeProbeTool("delegate_agents", ToolCategory.FileRead, ToolSideEffect.ReadOnly);
        var parent = new ToolInvocationContext
        {
            RepositoryPath = Environment.CurrentDirectory,
            TrustLevel = RepositoryTrustLevel.TrustedRead,
            RequestedBy = "model",
        };
        var child = parent with { IsChildAgent = true };
        var policy = new DefaultPolicyEngine();

        Assert.True(policy.Evaluate(tool, "src/A.cs", parent).IsAllowed);
        Assert.False(policy.Evaluate(tool, "src/A.cs", child).IsAllowed);
    }

    /// <summary>Process cwd uses execution-location policy without increasing a file-scoped child's write roots.</summary>
    [Fact]
    public void ToolAuthority_ProcessLocationDoesNotBroadenMutationScope()
    {
        var repository = Path.GetFullPath(Environment.CurrentDirectory);
        var shell = OperatingSystem.IsWindows() ? "cmd" : "sh";
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var snapshot = PolicyCompiler.Compile(ShippedCommandPolicy.CreateDefaults(), null, null, platform, shell) with
        {
            Rules =
            [
                new PolicyRule
                {
                    Id = "fixture-git",
                    Policy = PolicyOutcome.ApprovalRequired,
                    Matchers = [new PolicyMatcher { Type = PolicyMatcherType.Executable, Value = "git" }],
                },
            ],
        };
        var security = new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            Fingerprint = "fixture-process-scope",
            RepositoryPath = repository,
            MaximumTrust = RepositoryTrustLevel.FullyTrustedAutomation,
            ReadFolders = [repository],
            AllowedExecutables = [shell, "git"],
            CommandPolicies = ImmutableDictionary<string, PolicySnapshot>.Empty.Add(shell, snapshot),
        };
        var parent = new ToolInvocationContext
        {
            RepositoryPath = repository,
            TrustLevel = security.MaximumTrust,
            SecurityPolicy = security,
            ApprovedRoots = [repository],
            AllowedExecutables = security.AllowedExecutables,
            RequestedBy = "model",
        };
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        package = package with { Requirements = package.Requirements with { OptionalTools = ["run_process", "write_file"] } };
        var assignment = CreateAssignment(AgentRole.Explorer, "src/A.cs") with
        {
            Mode = AgentRunMode.SharedWorkspace,
            Package = package,
            Policy = CreatePolicy() with
            {
                AllowedToolIds = ["run_process", "write_file"],
                TrustCeiling = RepositoryTrustLevel.FullyTrustedAutomation,
            },
        };
        var child = AgentToolPolicy.Scope(parent, CreatePlan(assignment), assignment, repository);
        var tool = new RunProcessTool(new UnusedProcessManager(), TestPromptLoader.Instance, shellExecutable: shell);
        var input = new RunProcessInput { Command = "git --version", WorkingDirectory = repository };
        var policy = new DefaultPolicyEngine();

        var decision = policy.Evaluate(tool, input, child);

        Assert.True(decision.IsAllowed, decision.Reason);
        Assert.Equal(ApprovalLevel.User, decision.RequiredApproval);
        Assert.False(policy.Evaluate(tool, input with { WorkingDirectory = Path.GetFullPath("..", repository) }, child).IsAllowed);
        Assert.False(policy.Evaluate(new ScopeProbeTool("write_file", ToolCategory.FileWrite, ToolSideEffect.WritesFiles), "src/B.cs", child).IsAllowed);
        Assert.False(policy.Evaluate(tool, input, child with { SecurityPolicy = null }).IsAllowed);
        Assert.False(policy.Evaluate(tool, input, child with { AllowedExecutables = [] }).IsAllowed);
    }

    /// <summary>A YOLO parent can assign beyond normal roots, but its child can mutate only the frozen assignment.</summary>
    [Fact]
    public void ToolAuthority_YoloParentDoesNotRestrictOrExpandFrozenChildScope()
    {
        // Use disjoint parent permission and assignment roots, without executing a tool or touching disk.
        var binding = new SessionPolicyBinding();
        var tool = new ScopeProbeTool("write_file", ToolCategory.FileWrite, ToolSideEffect.WritesFiles);
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        package = package with { Requirements = package.Requirements with { OptionalTools = ["write_file"] } };
        var assignment = CreateAssignment(AgentRole.Explorer, "assigned/A.cs") with
        {
            Mode = AgentRunMode.SharedWorkspace,
            Package = package,
            Policy = CreatePolicy() with { AllowedToolIds = ["write_file"] },
        };
        var plan = CreatePlan(assignment);
        var parent = new ToolInvocationContext
        {
            RepositoryPath = Environment.CurrentDirectory,
            TrustLevel = RepositoryTrustLevel.FullyTrustedAutomation,
            ApprovedRoots = ["normal-only"],
            AllowedToolIds = ["write_file"],
            RequestedBy = "model",
            PolicyBinding = binding,
        };

        // Normal policy denies the disjoint assignment; YOLO derives exactly its frozen file root.
        Assert.Throws<UnauthorizedAccessException>(() => AgentToolPolicy.Scope(parent, plan, assignment, parent.RepositoryPath));
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        var child = AgentToolPolicy.Scope(parent, plan, assignment, parent.RepositoryPath);
        Assert.Equal(["assigned/A.cs"], child.ChildMutationRoots);
        var policy = new DefaultPolicyEngine();
        Assert.True(policy.Evaluate(tool, "assigned/A.cs", child).IsAllowed);
        Assert.False(policy.Evaluate(tool, "assigned/B.cs", child).IsAllowed);
        Assert.True(policy.Evaluate(tool, "assigned/B.cs", parent).IsAllowed);
        Assert.True(binding.YoloMode.TrySetEnabled(false));
        Assert.Throws<UnauthorizedAccessException>(() => AgentToolPolicy.Scope(parent, plan, assignment, parent.RepositoryPath));
    }

    private sealed class UnusedProcessManager : IProcessManager
    {
        public IReadOnlyList<ActiveProcessInfo> ActiveProcesses => [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Policy tests must not launch processes.");
    }

    private sealed class ScopeProbeTool : Tool<string, string>
    {
        public ScopeProbeTool(string id, ToolCategory category, ToolSideEffect sideEffect)
        {
            Definition = new ReadFileTool(TestPromptLoader.Instance, new Threadsmith.Telemetry.SecretOutputSanitizer()).Definition with
            {
                Id = id,
                Category = category,
                SideEffect = sideEffect,
                SubagentAvailable = true,
            };
        }

        public override ToolDefinition Definition { get; }

        public override Task<ToolExecution<string>> ExecuteAsync(string input, ToolExecutionContext context, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Policy probes never execute.");

        protected override IReadOnlyList<string> GetResourcePaths(string input, ToolInvocationContext context) => [input];

        protected override void ValidateInput(string input) => ArgumentException.ThrowIfNullOrWhiteSpace(input);
    }
}
