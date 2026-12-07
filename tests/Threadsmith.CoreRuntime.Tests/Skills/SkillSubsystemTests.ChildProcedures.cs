namespace Threadsmith.CoreRuntime.Tests.Skills;

using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Skills;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class SkillSubsystemTests
{
    /// <summary>Inline procedures share the child ledger and enforce denials before tool effects.</summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildSkillProcedure_SharesBudgetAndEnforcesPolicy(bool denied)
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new AgentBudgetLedger(new AgentResourceBudget { ModelTurns = 2, WallTime = TimeSpan.Zero });
        var observed = 0;
        var context = PermissionContext() with
        {
            IsChildAgent = true,
            ChildBudget = ledger,
            DeniedToolIds = denied ? ["permission_probe"] : [],
            ChildToolResult = (result, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Assert.Equal(!denied, result.Succeeded);
                observed++;
                return Task.CompletedTask;
            },
        };
        var tool = new ChildAdmissionTool("permission_probe");
        var registry = new ToolRegistry([tool]);
        var snapshots = new ConversationToolSnapshotStore();
        var plan = PermissionPlan();
        var snapshot = snapshots.Capture(plan.Request.SessionId, plan.Request.RunId, [registry.GetRegistration("permission_probe")], context);
        plan = plan with { Request = plan.Request with { CallerToolSnapshotId = snapshot } };
        var model = new PermissionModelProvider();
        var sanitizer = new SecretOutputSanitizer();
        await using var events = new DomainEventStream();
        var pipeline = new ToolInvocationPipeline(
            registry,
            new DefaultPolicyEngine(),
            new DenyApprovalPolicy(),
            events,
            sanitizer,
            NullLogger<ToolInvocationPipeline>.Instance,
            timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var runner = new ModelSkillProcedureRunner(
            model,
            registry,
            pipeline,
            sanitizer,
            (_, _) => throw new InvalidOperationException("Must not borrow parent context."),
            TestPromptLoader.Instance,
            snapshots: snapshots);
        try
        {
            var result = await runner.RunAsync(plan, PermissionStep(), 1, [], "{}", token);

            Assert.Contains("ok", result.OutputJson, StringComparison.Ordinal);
            Assert.Equal(denied ? 0 : 1, tool.Executions);
            Assert.Equal(1, observed);
            Assert.Equal(1, ledger.Snapshot.ToolCalls);
            // Dispatch denials return ordinary tool results, not preflight correction messages.
            Assert.Equal(0, ledger.Snapshot.Corrections);
            Assert.True(ledger.Snapshot.ModelTokens > 0);
            Assert.All(model.Requests, request => Assert.Equal(plan.Request.RunId, request.RunId));
            if (denied)
            {
                Assert.Empty(model.Requests[0].Tools);
                Assert.Contains(model.Requests[1].Messages, message => message.IsError == true);
            }

            // A later step cannot reset the child's aggregate model-turn budget.
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(plan, PermissionStep(), 2, [], "{}", token));
            Assert.Contains("model-turn budget", error.Message, StringComparison.Ordinal);
            Assert.Equal(2, model.Requests.Count);
        }
        finally
        {
            snapshots.Release(snapshot);
        }
    }

    /// <summary>Skill admission does not grant unrelated workflow or delegation operations.</summary>
    [Fact]
    public void ChildSkillProcedure_OnlySkillWorkflowOperationsAreReadOnlyEligible()
    {
        var context = PermissionContext() with { IsChildAgent = true };
        var definition = new ChildAdmissionTool("inspect_skill").Definition with { Category = ToolCategory.Workflow };
        Assert.True(ConversationToolAvailability.IsAdvertised(definition, context));
        Assert.True(ConversationToolAvailability.IsAdvertised(definition with { Id = "invoke_skill" }, context));
        Assert.False(ConversationToolAvailability.IsAdvertised(definition with { Id = "delegate_agents" }, context));
        Assert.False(ConversationToolAvailability.IsAdvertised(definition with { Id = "other_workflow" }, context));
        Assert.False(ConversationToolAvailability.IsAdvertised(definition with { Id = "invoke_skill", SideEffect = ToolSideEffect.WritesFiles }, context));
    }
}
