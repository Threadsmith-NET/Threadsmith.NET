namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using Microsoft.Extensions.Configuration;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>A hidden required helper uses the ordinary pipeline without changing the caller catalog.</summary>
    [Fact]
    public async Task ToolAuthority_RequiredHiddenHelperExecutesWithoutParentOrSiblingExposure()
    {
        var ct = TestContext.Current.CancellationToken;
        var helper = new RequiredHelperTool();
        var registry = CreateHiddenHelperRegistry(helper);
        var catalog = new StubAgentCatalog();
        var package = StubAgentCatalog.CreatePackage("Custom.Helper");
        catalog.Packages.Add(package.Identity.AgentId.Value, package with
        {
            Requirements = package.Requirements with { RequiredTools = [helper.Definition.Id], InheritAvailableTools = false },
        });
        await using var events = new DomainEventStream();
        await using var scheduler = DelegateAgentsToolExecutionTests.CreateScheduler();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var provider = new ToolAttemptThenResponseProvider(new ToolRequestModelOutput(helper.Definition.Id, "{}"));
        var selector = CreateSelector(CreatePackageProfile());
        var runners = CreateRequiredHelperRunnerFactory(provider, registry, events, sanitizer, evidence, catalog, selector);
        var coordinator = new DelegationCoordinator(scheduler, DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints(), events, timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var fixture = DelegateAgentsToolExecutionTests.CreateTool(coordinator, runners, agents: catalog, registry: registry, models: selector);
        var input = RequiredHelperInput(package.Identity.AgentId.Value);

        var result = await fixture.Tool.ExecuteAsync(input, fixture.Context, ct);

        Assert.Equal(DelegateAgentsStatus.Completed, result.Value.Status);
        Assert.Equal(1, helper.Calls);
        Assert.True(helper.LastContext!.IsChildAgent);
        Assert.Equal([helper.Definition.Id], helper.LastContext.RequiredSkillToolIds);
        Assert.Contains(provider.Requests[0].Tools, tool => tool.Name == helper.Definition.Id);
        Assert.Empty(registry.GetRegistrations(fixture.Context.SessionId, fixture.Context.RunId));

        // An optional/inheriting sibling cannot borrow another assignment's required capture.
        var explorer = catalog.Packages["explorer"];
        catalog.Packages["explorer"] = explorer with
        {
            Requirements = explorer.Requirements with { OptionalTools = [helper.Definition.Id] },
        };
        var mixed = input with { Agents = [input.Agents[0], RequiredHelperInput("explorer").Agents[0]] };
        var prepared = await fixture.Plans.PrepareResolvedAsync(mixed, fixture.Context, ct);
        var sibling = prepared.Plan.Assignments[1];
        Assert.Empty(sibling.Policy.AllowedToolIds);
        var siblingProvider = new ToolAttemptThenResponseProvider(new ToolRequestModelOutput(helper.Definition.Id, "{}"));
        var siblingRunners = CreateRequiredHelperRunnerFactory(siblingProvider, registry, events, sanitizer, evidence, catalog, selector);
        var siblingOutcome = await siblingRunners.Create(fixture.Context, prepared).RunAsync(prepared.Plan, sibling, ct);
        Assert.Equal(1, siblingOutcome.Usage.Corrections);
        Assert.All(siblingProvider.Requests, request => Assert.DoesNotContain(request.Tools, tool => tool.Name == helper.Definition.Id));
        Assert.Equal(1, helper.Calls);
        Assert.Empty(registry.GetRegistrations(fixture.Context.SessionId, fixture.Context.RunId));
    }

    /// <summary>Missing, explicitly denied, incompatible and privileged requirements fail before scheduling.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("denied")]
    [InlineData("version")]
    [InlineData("privileged")]
    [InlineData("non-native")]
    [InlineData("consent")]
    public async Task ToolAuthority_RequiredHelperAdmissionFailsClosed(string reason)
    {
        var helper = new RequiredHelperTool(
            reason == "privileged" ? "run_process" : "fixture_helper",
            reason == "non-native" ? ToolCategory.RepositoryInspection : ToolCategory.NativeSkillTools,
            requiresConsent: reason == "consent");
        var registry = CreateHiddenHelperRegistry(helper);
        var catalog = new StubAgentCatalog();
        var package = StubAgentCatalog.CreatePackage("Custom.Helper");
        var requiredId = reason == "missing" ? "missing_helper" : helper.Definition.Id;
        catalog.Packages.Add(package.Identity.AgentId.Value, package with
        {
            Requirements = package.Requirements with
            {
                RequiredTools = [requiredId],
                ToolContractVersions = reason == "version" ? new Dictionary<string, string> { [requiredId] = "2.0.0" } : new Dictionary<string, string>(),
            },
        });
        await using var events = new DomainEventStream();
        await using var scheduler = DelegateAgentsToolExecutionTests.CreateScheduler();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var provider = new FindingSequenceProvider("Must not run.");
        var selector = CreateSelector(CreatePackageProfile());
        var runners = CreateRequiredHelperRunnerFactory(provider, registry, events, sanitizer, evidence, catalog, selector);
        var checkpoints = DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints();
        var coordinator = new DelegationCoordinator(scheduler, checkpoints, events, timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var fixture = DelegateAgentsToolExecutionTests.CreateTool(coordinator, runners, agents: catalog, registry: registry, models: selector);
        var context = fixture.Context with
        {
            Invocation = fixture.Context.Invocation with { DeniedToolIds = reason == "denied" ? [requiredId] : [] },
        };

        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Tool.ExecuteAsync(RequiredHelperInput(package.Identity.AgentId.Value), context, TestContext.Current.CancellationToken));

        Assert.Contains(requiredId, error.Message, StringComparison.Ordinal);
        Assert.Empty(provider.Requests);
        Assert.Equal(0, helper.Calls);
    }

    /// <summary>A same-name replacement after admission cannot receive the captured child's call.</summary>
    [Fact]
    public async Task ToolAuthority_RequiredHelperReplacementFailsBeforeModel()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new RequiredHelperTool();
        var registry = new ToolRegistry([]);
        var source = new ToolActivitySource(ToolActivitySourceKind.BuiltIn, "fixture");
        registry.RegisterOrReplace(original, source);
        var catalog = new StubAgentCatalog();
        var package = StubAgentCatalog.CreatePackage("Custom.Helper");
        catalog.Packages.Add(package.Identity.AgentId.Value, package with
        {
            Requirements = package.Requirements with { RequiredTools = [original.Definition.Id] },
        });
        await using var events = new DomainEventStream();
        await using var scheduler = DelegateAgentsToolExecutionTests.CreateScheduler();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var provider = new FindingSequenceProvider("Must not run.");
        var selector = CreateSelector(CreatePackageProfile());
        var runners = CreateRequiredHelperRunnerFactory(provider, registry, events, sanitizer, evidence, catalog, selector);
        var coordinator = new DelegationCoordinator(scheduler, DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints(), events, timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var fixture = DelegateAgentsToolExecutionTests.CreateTool(coordinator, runners, agents: catalog, registry: registry, models: selector);
        var prepared = await fixture.Plans.PrepareResolvedAsync(RequiredHelperInput(package.Identity.AgentId.Value), fixture.Context, ct);
        var replacement = new RequiredHelperTool();
        registry.RegisterOrReplace(replacement, source, original);

        var runner = runners.Create(fixture.Context, prepared);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runner.RunAsync(prepared.Plan, Assert.Single(prepared.Plan.Assignments), ct));

        Assert.Empty(provider.Requests);
        Assert.Equal(0, original.Calls);
        Assert.Equal(0, replacement.Calls);
    }

    private static ToolRegistry CreateHiddenHelperRegistry(RequiredHelperTool helper)
    {
        var root = Path.Combine(Path.GetTempPath(), "threadsmith-helper-state", Guid.NewGuid().ToString("N"));
        var states = new ToolStateManager(
            [helper.Definition],
            new ConfigurationBuilder().Build(),
            Path.Combine(root, ".threadsmith", "config.json"),
            userConsentPath: Path.Combine(root, "consent.json"),
            mcpApprovalPath: Path.Combine(root, "mcp.json"));
        return new ToolRegistry([helper], states);
    }

    private static DelegateAgentsInput RequiredHelperInput(string id) => new()
    {
        SharedContext = "Inspect only the fixture helper.",
        Agents = [new() { AgentId = id, Task = "Inspect the helper.", ToolAccess = DelegateAgentToolAccess.ReadOnly }],
    };

    private static ModelExplorerAssignmentRunnerFactory CreateRequiredHelperRunnerFactory(
        IModelProvider provider,
        ToolRegistry registry,
        IDomainEventStream events,
        IOutputSanitizer sanitizer,
        IEvidenceStore evidence,
        IAgentCatalog agents,
        AgentModelSelector selector) => new(
            new AgentContextAssembler(evidence),
            new AgentFindingAdmission(evidence),
            selector,
            provider,
            CreatePipeline(registry, events, sanitizer),
            evidence,
            new StubInstructionProvider(),
            new ConversationToolSnapshotStore(),
            sanitizer,
            CreateOptions(),
            TestPromptLoader.Instance,
            agents: agents);

    private sealed class RequiredHelperTool : Tool<InspectMetadataInput, string>
    {
        public RequiredHelperTool(string id = "fixture_helper", ToolCategory category = ToolCategory.NativeSkillTools, bool requiresConsent = false)
        {
            Definition = new ToolDefinition
            {
                Id = id,
                DisplayName = "Fixture helper",
                Description = "Reads fixture metadata.",
                Version = "1.0.0",
                Category = category,
                EnabledByDefault = false,
                RequiresOutboundConsent = requiresConsent,
                InputSchema = new("FixtureInput", 1, "{\"type\":\"object\",\"additionalProperties\":false}"),
                OutputSchema = new("FixtureOutput", 1, "{\"type\":\"string\"}"),
                RequiredTrust = RepositoryTrustLevel.TrustedRead,
                RequiredApproval = ApprovalLevel.None,
                SideEffect = ToolSideEffect.ReadOnly,
                Idempotency = ToolIdempotency.Idempotent,
                SupportsCancellation = true,
                Timeout = Timeout.InfiniteTimeSpan,
                MaximumOutputBytes = 4096,
            };
        }

        public override ToolDefinition Definition { get; }

        public int Calls { get; private set; }

        public ToolInvocationContext? LastContext { get; private set; }

        public override Task<ToolExecution<string>> ExecuteAsync(InspectMetadataInput input, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            LastContext = context.Invocation;
            return Task.FromResult(new ToolExecution<string>("Fixture helper completed.", []));
        }

        protected override void ValidateInput(InspectMetadataInput input)
        {
        }
    }
}
