namespace Threadsmith.CoreRuntime.Tests.Skills;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Skills;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class SkillSubsystemTests
{
    /// <summary>Required dependencies cannot raise child authority even when present in its snapshot.</summary>
    [Theory]
    [InlineData("write_file", false)]
    [InlineData("run_process", false)]
    [InlineData("delegate_agents", false)]
    [InlineData("write_file", true)]
    [InlineData("run_process", true)]
    [InlineData("delegate_agents", true)]
    public async Task ChildSkillAdmission_RequiredToolsCannotRaiseAuthority(string toolId, bool inherited)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var tool = new ChildAdmissionTool(toolId);
        var registry = new ToolRegistry([tool]);
        var snapshots = new ConversationToolSnapshotStore();
        var request = PermissionPlan().Request;
        var context = PermissionContext() with
        {
            IsChildAgent = true,
            ChildAssignmentMode = inherited ? AgentRunMode.SharedWorkspace : AgentRunMode.ReadOnlyBaseline,
            ChildDeclaredToolIds = [],
            TrustLevel = RepositoryTrustLevel.TrustedBuild,
            AllowDirectWrites = true,
            AllowedToolIds = [toolId],
        };
        Assert.True(ConversationToolAvailability.IsAdvertised(tool.Definition, context with { IsChildAgent = false }));
        var snapshot = snapshots.Capture(request.SessionId, request.RunId, [registry.GetRegistration(toolId)], context);
        var candidate = ChildAdmissionCandidate(request.Selector, [toolId]);
        var runner = new ChildAdmissionRunner(snapshots);
        await using var events = new DomainEventStream();
        await using var workflow = CreateChildAdmissionWorkflow(candidate, runner, snapshots, registry, new InMemorySkillStateStore(), events);
        try
        {
            var failure = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.InvokeAsync(
                request with { CallerToolSnapshotId = snapshot }, cancellationToken));

            Assert.Contains(toolId, failure.Message, StringComparison.Ordinal);
            Assert.Empty(runner.Plans);
        }
        finally
        {
            snapshots.Release(snapshot);
        }
    }

    /// <summary>The actual maintained review package cannot acquire nested delegation in a child.</summary>
    [Fact]
    public async Task ChildSkillAdmission_MaintainedReviewRequiresForbiddenDelegation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var catalog = new SkillCatalog([new SkillCatalogSource(SkillScope.Maintained, MaintainedRoot(), "maintained", IsMaintained: true)]);
        await catalog.RefreshAsync(cancellationToken);
        var verifier = new SkillPackageVerifier(new SkillTrustPolicySnapshot());
        var candidate = await verifier.VerifyAsync(catalog.Resolve("Maintained:review"), cancellationToken);
        Assert.True(candidate.Enabled, candidate.VerificationReason);
        Assert.Contains("delegate_agents", candidate.Metadata.Requirements.RequiredTools);
        var request = PermissionPlan().Request with
        {
            Selector = "Maintained:review",
            InputJson = "{\"mode\":\"specialInstructions\",\"instructions\":\"Review the assigned code.\"}",
        };
        var snapshots = new ConversationToolSnapshotStore();
        var tool = new ChildAdmissionTool("delegate_agents");
        var registry = new ToolRegistry([tool]);
        var snapshot = snapshots.Capture(request.SessionId, request.RunId, [registry.GetRegistration("delegate_agents")], PermissionContext() with { IsChildAgent = true });
        var runner = new ChildAdmissionRunner(snapshots);
        await using var events = new DomainEventStream();
        await using var workflow = new SkillWorkflowOrchestrator(
            catalog,
            verifier,
            new CompatibleEvaluator(),
            new SkillContentLoader(new SecretOutputSanitizer(), TestPromptLoader.Instance),
            new BoundedJsonSchemaValidator(),
            runner,
            TestPromptLoader.Instance,
            new InMemorySkillStateStore(),
            (_, _) => Task.FromResult(new SkillInvocationHostContext { Trust = RepositoryTrustLevel.TrustedRead, Phase = RunPhase.EvidenceCollection }),
            events,
            snapshots,
            timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch),
            tools: registry);
        try
        {
            var failure = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.InvokeAsync(
                request with { CallerToolSnapshotId = snapshot }, cancellationToken));
            Assert.Contains("delegate_agents", failure.Message, StringComparison.Ordinal);
            Assert.Empty(runner.Plans);
            Assert.Equal(0, tool.Executions);
        }
        finally
        {
            snapshots.Release(snapshot);
        }
    }

    /// <summary>A later host handoff prevents the entire child workflow from starting.</summary>
    [Fact]
    public async Task ChildSkillAdmission_HostHandoffIsRejectedBeforeEarlierProcedure()
    {
        var request = PermissionPlan().Request;
        var candidate = ChildAdmissionCandidate(request.Selector, []);
        candidate = candidate with
        {
            Metadata = candidate.Metadata with
            {
                Workflow = candidate.Metadata.Workflow with
                {
                    Steps = [PermissionStep(), new SkillWorkflowStep
                    {
                        StepId = "host",
                        Kind = SkillWorkflowStepKind.AskUserInput,
                        DependsOn = [PermissionStep().StepId],
                    }],
                },
            },
        };
        var snapshots = new ConversationToolSnapshotStore();
        var snapshot = snapshots.Capture(request.SessionId, request.RunId, [], PermissionContext() with { IsChildAgent = true });
        var runner = new ChildAdmissionRunner(snapshots);
        await using var events = new DomainEventStream();
        await using var workflow = CreateChildAdmissionWorkflow(candidate, runner, snapshots, new ToolRegistry([]), new InMemorySkillStateStore(), events);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.InvokeAsync(
                request with { CallerToolSnapshotId = snapshot }, TestContext.Current.CancellationToken));
            Assert.Empty(runner.Plans);
        }
        finally
        {
            snapshots.Release(snapshot);
        }
    }

    /// <summary>Steps retain exact registrations; released child authority cannot resume as a parent.</summary>
    [Fact]
    public async Task ChildSkillAdmission_RetainsSnapshotAcrossStepsAndRefusesParentRecovery()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var request = PermissionPlan().Request;
        var candidate = ChildAdmissionCandidate(request.Selector, ["child_read"]);
        candidate = candidate with
        {
            Metadata = candidate.Metadata with
            {
                Workflow = candidate.Metadata.Workflow with
                {
                    Steps = [PermissionStep(), PermissionStep() with { StepId = "summary", DependsOn = [PermissionStep().StepId] }],
                },
            },
        };
        var snapshots = new ConversationToolSnapshotStore();
        var context = PermissionContext() with { IsChildAgent = true };
        var registry = new ToolRegistry([new ChildAdmissionTool("child_read")]);
        var registration = registry.GetRegistration("child_read");
        var snapshot = snapshots.Capture(request.SessionId, request.RunId, [registration], context);
        var runner = new ChildAdmissionRunner(snapshots) { ExpectedRegistration = registration };
        var state = new InMemorySkillStateStore();
        await using var events = new DomainEventStream();
        await using var workflow = CreateChildAdmissionWorkflow(candidate, runner, snapshots, registry, state, events);
        try
        {
            var result = await workflow.InvokeAsync(request with { CallerToolSnapshotId = snapshot }, cancellationToken);

            Assert.Equal(SkillInvocationStatus.Completed, result.Status);
            Assert.True(result.Checkpoint.IsChildAgent);
            Assert.Equal(2, runner.Plans.Count);
            var captured = Assert.IsType<Guid>(runner.Plans[0].Request.CallerToolSnapshotId);
            Assert.NotEqual(snapshot, captured);
            Assert.Equal(captured, runner.Plans[1].Request.CallerToolSnapshotId);
            Assert.Throws<InvalidOperationException>(() => snapshots.Resolve(captured, request.SessionId, request.RunId));
            Assert.Same(context, snapshots.ResolveContext(snapshot, request.SessionId, request.RunId));

            // Model a persisted interrupted boundary; neither recovery entry point may borrow parent authority.
            var interrupted = result.Checkpoint with
            {
                InvocationId = SkillInvocationId.New(),
                WorkflowId = SkillWorkflowId.New(),
                Status = SkillInvocationStatus.Cancelled,
            };
            await state.SaveCheckpointAsync(interrupted, expectedVersion: null, cancellationToken);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ResumeAsync(interrupted.InvocationId, cancellationToken));
            Assert.Contains("owning child", failure.Message, StringComparison.Ordinal);
            var waiting = interrupted with
            {
                InvocationId = SkillInvocationId.New(),
                WorkflowId = SkillWorkflowId.New(),
                Status = SkillInvocationStatus.AwaitingHost,
            };
            await state.SaveCheckpointAsync(waiting, expectedVersion: null, cancellationToken);
            failure = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ContinueAsync(waiting.InvocationId, "{}", cancellationToken));
            Assert.Contains("owning child", failure.Message, StringComparison.Ordinal);
            Assert.Equal(2, runner.Plans.Count);
        }
        finally
        {
            snapshots.Release(snapshot);
        }
    }

    private static SkillCatalogCandidate ChildAdmissionCandidate(string selector, IReadOnlyList<string> requiredTools)
    {
        var identity = PackageIdentity() with { SkillId = new SkillId(selector) };
        return new SkillCatalogCandidate
        {
            Identity = identity,
            Metadata = new SkillManifestMetadata
            {
                SkillId = identity.SkillId,
                PackageId = identity.PackageId,
                Version = identity.Version,
                Publisher = identity.Publisher,
                DisplayName = "Child admission",
                Description = "In-memory child authority fixture.",
                License = "Apache-2.0",
                Assets = [],
                Requirements = new SkillRequirementSet { RequiredTools = requiredTools, MinimumHostVersion = "1.0.0", MaximumHostVersion = "2.0.0" },
                Workflow = new SkillWorkflowDefinition { WorkflowId = "child-admission", Steps = [PermissionStep()] },
            },
            Provenance = new SkillPackageProvenance
            {
                Scope = SkillScope.User,
                Source = "test",
                PackageRoot = AppContext.BaseDirectory,
                DiscoveredAt = DateTimeOffset.UtcNow,
            },
            Verification = SkillVerificationState.DigestAllowlisted,
            VerificationReason = "test boundary",
            Enabled = true,
        };
    }

    private static SkillWorkflowOrchestrator CreateChildAdmissionWorkflow(
        SkillCatalogCandidate candidate,
        ISkillProcedureRunner runner,
        IConversationToolSnapshotStore snapshots,
        IToolRegistry registry,
        ISkillStateStore state,
        IDomainEventStream events)
    {
        return new SkillWorkflowOrchestrator(
            new FixedCatalog([candidate]),
            new PassThroughVerifier(),
            new CompatibleEvaluator(),
            new SkillContentLoader(new SecretOutputSanitizer()),
            new BoundedJsonSchemaValidator(),
            runner,
            TestPromptLoader.Instance,
            state,
            (_, _) => Task.FromResult(new SkillInvocationHostContext { Trust = RepositoryTrustLevel.TrustedRead, Phase = RunPhase.EvidenceCollection }),
            events,
            snapshots,
            timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow),
            tools: registry);
    }

    private sealed class ChildAdmissionRunner : ISkillProcedureRunner
    {
        private readonly IConversationToolSnapshotStore _snapshots;

        public ChildAdmissionRunner(IConversationToolSnapshotStore snapshots)
        {
            _snapshots = snapshots;
        }

        public List<SkillInvocationPlan> Plans { get; } = [];

        public ToolRegistration? ExpectedRegistration { get; init; }

        public Task<SkillProcedureResult> RunAsync(
            SkillInvocationPlan plan,
            SkillWorkflowStep step,
            int iteration,
            IReadOnlyList<SkillContextSegment> content,
            string inputJson,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Assert.IsType<Guid>(plan.Request.CallerToolSnapshotId);
            Assert.True(_snapshots.ResolveContext(snapshot, plan.Request.SessionId, plan.Request.RunId)?.IsChildAgent);
            if (ExpectedRegistration is { } expected)
            {
                var actual = Assert.Single(_snapshots.Resolve(snapshot, plan.Request.SessionId, plan.Request.RunId));
                Assert.Same(expected.Tool, actual.Tool);
                Assert.Same(expected.Implementation, actual.Implementation);
                Assert.Equal(expected.Source, actual.Source);
            }

            Plans.Add(plan);
            return Task.FromResult(new SkillProcedureResult("{}", 1, 0));
        }
    }

    private sealed class ChildAdmissionTool : Tool<PermissionProbeInput, PermissionProbeOutput>
    {
        public ChildAdmissionTool(string id)
        {
            Definition = new PermissionProbeTool().Definition with { Id = id, SubagentAvailable = true, Category = ToolCategory.FileRead, SideEffect = ToolSideEffect.ReadOnly };
        }

        public override ToolDefinition Definition { get; }

        public int Executions { get; private set; }

        public override Task<ToolExecution<PermissionProbeOutput>> ExecuteAsync(
            PermissionProbeInput input,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Executions++;
            return Task.FromResult(new ToolExecution<PermissionProbeOutput>(new(), []));
        }

        protected override void ValidateInput(PermissionProbeInput input)
        {
            ArgumentNullException.ThrowIfNull(input);
        }
    }
}
