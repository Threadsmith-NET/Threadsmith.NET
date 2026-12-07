namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>Verified persona data stays below host instructions in the ordinary model loop.</summary>
    [Fact]
    public async Task AgentPackage_PersonaUsesLowerAuthorityAndExactIdentity()
    {
        var token = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var profile = CreateProfile();
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        var catalog = new StubAgentCatalog();
        catalog.Packages.Add(package.Identity.AgentId.Value, package);
        var assignment = CreateAssignment(profile.Id, []) with { AgentId = package.Identity.AgentId, Package = package };
        var plan = CreatePlan(assignment);
        var provider = new FindingSequenceProvider("Finished package assignment.");
        var registry = new ToolRegistry([]);
        var runner = CreateRunner(provider, CreatePipeline(registry, events, sanitizer), evidence, sanitizer, profile, CreateParentContext(plan, []), [], agents: catalog);

        var outcome = await runner.RunAsync(plan, assignment, cancellationToken: token);

        Assert.Equal(AgentRunStatus.Completed, outcome.Status);
        Assert.Equal(package.Identity.AgentId, outcome.AgentId);
        var request = Assert.Single(provider.Requests);
        var persona = Assert.Single(request.Messages, message => message.SectionId == "child-role-amendment");
        Assert.Equal(ModelMessageRole.User, persona.Role);
        Assert.Contains(persona.Content, part => part.Content == package.Persona);
        Assert.DoesNotContain(
            request.Messages.SkipWhile(message => message.Role is ModelMessageRole.System or ModelMessageRole.Developer),
            message => message.Role is ModelMessageRole.System or ModelMessageRole.Developer);
    }

    /// <summary>Captured allowed IDs cannot override read-only mode or missing privileged declarations.</summary>
    [Theory]
    [InlineData(AgentRunMode.ReadOnlyBaseline, true)]
    [InlineData(AgentRunMode.SharedWorkspace, false)]
    public async Task ToolAuthority_RunnerOmitsAndRejectsUnauthorizedProcess(AgentRunMode mode, bool declared)
    {
        await using var events = new DomainEventStream();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var profile = CreateProfile();
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        package = package with { Requirements = package.Requirements with { OptionalTools = declared ? ["run_process"] : [] } };
        var catalog = new StubAgentCatalog();
        catalog.Packages.Add(package.Identity.AgentId.Value, package);
        var tool = new InspectMetadataTool(toolId: "run_process");
        var registry = new ToolRegistry([tool]);
        var assignment = CreateAssignment(profile.Id, [tool.Definition.Id]) with
        {
            Mode = mode,
            AgentId = package.Identity.AgentId,
            Package = package,
        };
        var plan = CreatePlan(assignment);
        var provider = new ToolAttemptThenResponseProvider(new ToolRequestModelOutput(tool.Definition.Id, "{}"));
        var runner = CreateRunner(
            provider,
            CreatePipeline(registry, events, sanitizer),
            evidence,
            sanitizer,
            profile,
            CreateParentContext(plan, [tool.Definition.Id]),
            registry.GetRegistrations(plan.Provenance.SessionId, plan.Provenance.ParentRunId),
            agents: catalog);

        var outcome = await runner.RunAsync(plan, assignment, TestContext.Current.CancellationToken);

        Assert.Equal(1, outcome.Usage.Corrections);
        Assert.All(provider.Requests, request => Assert.DoesNotContain(request.Tools, definition => definition.Name == tool.Definition.Id));
        Assert.Null(tool.LastInvocationContext);
        Assert.Empty(evidence.Snapshot(plan.Provenance.SessionId));
    }

    /// <summary>A queued assignment cannot execute after disablement or replacement of its frozen package.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentPackage_ChangedAuthorityRefusesBeforeModel(bool disabled)
    {
        var token = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var profile = CreateProfile();
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        var catalog = new StubAgentCatalog();
        catalog.Packages.Add(package.Identity.AgentId.Value, package);
        var assignment = CreateAssignment(profile.Id, []) with { AgentId = package.Identity.AgentId, Package = package };
        var plan = CreatePlan(assignment);
        var provider = new FindingSequenceProvider("Must not run.");
        var registry = new ToolRegistry([]);
        var runner = CreateRunner(provider, CreatePipeline(registry, events, sanitizer), evidence, sanitizer, profile, CreateParentContext(plan, []), [], agents: catalog);
        if (disabled)
        {
            catalog.Disabled.Add(package.Identity.AgentId.Value);
        }
        else
        {
            catalog.Packages[package.Identity.AgentId.Value] = package with { Persona = "Replacement must not execute." };
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(plan, assignment, cancellationToken: token));
        Assert.Empty(provider.Requests);
        Assert.Equal(package.Persona, assignment.Package.Persona);
    }
}
