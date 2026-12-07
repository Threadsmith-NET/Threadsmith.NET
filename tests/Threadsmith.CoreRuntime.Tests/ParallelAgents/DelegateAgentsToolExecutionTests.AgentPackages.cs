namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Json.Schema;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class DelegateAgentsToolExecutionTests
{
    /// <summary>Custom selectors share ordinary scheduling, preserve exact identity and retain compatible classification.</summary>
    [Theory]
    [InlineData(AgentRunStatus.Completed)]
    [InlineData(AgentRunStatus.Failed)]
    [InlineData(AgentRunStatus.Cancelled)]
    public async Task AgentPackages_MixedSelectorsJoinAndRoundTrip(AgentRunStatus status)
    {
        var token = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        await using var scheduler = CreateScheduler();
        var checkpoints = new RecordingCheckpointStore();
        var coordinator = new DelegationCoordinator(scheduler, checkpoints, events, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var catalog = new StubAgentCatalog();
        catalog.Packages.Add("Custom.Auditor", StubAgentCatalog.CreatePackage("Custom.Auditor"));
        var fixture = CreateTool(coordinator, new FixedRunnerFactory(new PackageStatusRunner(status)), agents: catalog);
        var input = CreateInput(2);
        input = input with { Agents = [input.Agents[0] with { AgentId = "securityReviewer" }, input.Agents[1] with { AgentId = "Custom.Auditor" }] };

        var plan = await fixture.Plans.CreateResolvedAsync(input, fixture.Context, token);
        var restored = JsonSerializer.Deserialize<DelegationPlan>(JsonSerializer.Serialize(plan))!;
        var result = await fixture.Tool.ExecuteAsync(input, fixture.Context, token);

        var shipped = Assert.Single(result.Value.Children, child => child.AgentId == "securityReviewer");
        var custom = Assert.Single(result.Value.Children, child => child.AgentId == "Custom.Auditor");
        Assert.Equal("SecurityReviewer", shipped.Role);
        Assert.Equal("Explorer", custom.Role);
        Assert.NotEqual(result.Value.Children[0].AssignmentId, result.Value.Children[1].AssignmentId);
        Assert.All(result.Value.Children, child => Assert.Equal(status.ToString(), child.Status));
        Assert.Equal("Custom.Auditor", restored.Assignments[1].AgentId!.Value);
        Assert.Equal(plan.Assignments[1].Package!.Identity, restored.Assignments[1].Package!.Identity);
        Assert.Equal(plan.Assignments[1].Package!.Persona, restored.Assignments[1].Package!.Persona);
        var schema = JsonSchema.FromText(fixture.Tool.Definition.OutputSchema!.JsonSchema);
        var evaluation = schema.Evaluate(JsonSerializer.SerializeToNode(result.Value), new EvaluationOptions { RequireFormatValidation = true });
        Assert.True(evaluation.IsValid, JsonSerializer.Serialize(evaluation));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var children = json.RootElement.GetProperty("children").EnumerateArray().ToArray();
        Assert.Equal("SecurityReviewer", Assert.Single(children, child => child.GetProperty("agentId").GetString() == "securityReviewer").GetProperty("role").GetString());
        Assert.Equal("Explorer", Assert.Single(children, child => child.GetProperty("agentId").GetString() == "Custom.Auditor").GetProperty("role").GetString());

        // Round-trip the actual joined checkpoint with the persistence serializer's enum representation.
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var stored = JsonSerializer.Deserialize<DelegationCheckpoint>(JsonSerializer.Serialize(checkpoints.History[^1], options), options)!;
        Assert.Equal(2, stored.ChildOutcomes.Count);
        foreach (var outcome in stored.ChildOutcomes)
        {
            var assignment = Assert.Single(stored.Assignments, item => item.AssignmentId == outcome.AssignmentId);
            Assert.Equal(assignment.AgentId, outcome.AgentId);
            Assert.Equal(status, outcome.Status);
            Assert.Equal(assignment.AgentId, assignment.Package!.Identity.AgentId);
        }

        // Old records only contained shipped classifications; missing package fields stay absent.
        var shippedAssignment = Assert.Single(stored.Assignments, assignment => assignment.Role == AgentRole.SecurityReviewer);
        var legacy = stored with
        {
            Assignments = [shippedAssignment],
            ChildOutcomes = [Assert.Single(stored.ChildOutcomes, outcome => outcome.AssignmentId == shippedAssignment.AssignmentId)],
        };
        var legacyJson = JsonSerializer.SerializeToNode(legacy, options)!;
        var assignmentJson = legacyJson["Assignments"]![0]!.AsObject();
        assignmentJson.Remove("AgentId");
        assignmentJson.Remove("Package");
        legacyJson["ChildOutcomes"]![0]!.AsObject().Remove("AgentId");
        var restoredLegacy = legacyJson.Deserialize<DelegationCheckpoint>(options)!;
        Assert.Null(Assert.Single(restoredLegacy.Assignments).AgentId);
        Assert.Null(Assert.Single(restoredLegacy.Assignments).Package);
        Assert.Null(Assert.Single(restoredLegacy.ChildOutcomes).AgentId);
        var legacyPlan = plan with
        {
            DelegationId = restoredLegacy.DelegationId,
            Provenance = restoredLegacy.Provenance,
            Assignments = restoredLegacy.Assignments,
        };
        var projection = new DelegateAgentsResultProjector(new DelegateAgentsOptions(), TestPromptLoader.Instance).Project(legacyPlan, restoredLegacy);
        var projectedLegacy = Assert.Single(projection.Result.Children);
        Assert.Equal("securityReviewer", projectedLegacy.AgentId);
        Assert.Equal("SecurityReviewer", projectedLegacy.Role);
        Assert.Equal(status.ToString(), projectedLegacy.Status);
    }

    /// <summary>Unknown, differently cased and disabled selectors never reach the runner.</summary>
    [Theory]
    [InlineData("missing", false)]
    [InlineData("Explorer", false)]
    [InlineData("explorer", true)]
    public async Task AgentPackages_UnavailableSelectorRefusesBeforeScheduling(string id, bool disabled)
    {
        await using var events = new DomainEventStream();
        await using var scheduler = CreateScheduler();
        var coordinator = new DelegationCoordinator(scheduler, new RecordingCheckpointStore(), events, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var catalog = new StubAgentCatalog();
        if (disabled)
        {
            catalog.Disabled.Add(id);
        }

        var fixture = CreateTool(coordinator, new FixedRunnerFactory(new CompletedResponseRunner()), agents: catalog);
        var input = CreateInput(1);
        input = input with { Agents = [input.Agents[0] with { AgentId = id }] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Tool.ExecuteAsync(input, fixture.Context, TestContext.Current.CancellationToken));
    }

    /// <summary>Named optional tools narrow caller inheritance; an unmet requirement rejects before any child is scheduled.</summary>
    [Fact]
    public async Task ToolAuthority_PackageDeclarationsNarrowAdmission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        await using var scheduler = CreateScheduler();
        var checkpoints = new RecordingCheckpointStore();
        var coordinator = new DelegationCoordinator(scheduler, checkpoints, events, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var catalog = new StubAgentCatalog();
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        package = package with
        {
            Requirements = package.Requirements with { InheritAvailableTools = false, OptionalTools = ["read_file", "run_process"] },
        };
        catalog.Packages.Add(package.Identity.AgentId.Value, package);
        var registry = new ToolRegistry([new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer())]);
        var fixture = CreateTool(
            coordinator,
            new FixedRunnerFactory(new CompletedResponseRunner()),
            agents: catalog,
            registrations: registry.GetRegistrations(SessionId.New(), RunId.New()));
        var input = CreateInput(1);
        input = input with { Agents = [input.Agents[0] with { AgentId = package.Identity.AgentId.Value }] };

        var plan = await fixture.Plans.CreateResolvedAsync(input, fixture.Context, ct);
        Assert.Equal(["read_file"], Assert.Single(plan.Assignments).Policy.AllowedToolIds);

        catalog.Packages[package.Identity.AgentId.Value] = package with
        {
            Requirements = package.Requirements with { OptionalTools = [], InheritAvailableTools = false },
        };
        var empty = await fixture.Plans.CreateResolvedAsync(input, fixture.Context, ct);
        Assert.Empty(Assert.Single(empty.Assignments).Policy.AllowedToolIds);

        catalog.Packages[package.Identity.AgentId.Value] = package with
        {
            Requirements = package.Requirements with { RequiredTools = ["run_process"] },
        };
        var failure = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Tool.ExecuteAsync(input, fixture.Context, ct));
        Assert.Contains("run_process", failure.Message, StringComparison.Ordinal);
        Assert.Empty(checkpoints.History);
    }

    /// <summary>The advertised catalog exposes only selectable metadata, never persona bytes.</summary>
    [Fact]
    public async Task AgentPackages_AdvertisementRefreshesWithoutPersonaDisclosure()
    {
        await using var events = new DomainEventStream();
        await using var scheduler = CreateScheduler();
        var coordinator = new DelegationCoordinator(scheduler, new RecordingCheckpointStore(), events, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var catalog = new StubAgentCatalog();
        var package = StubAgentCatalog.CreatePackage("Custom.Auditor");
        catalog.Packages.Add(package.Identity.AgentId.Value, package);
        var fixture = CreateTool(coordinator, new FixedRunnerFactory(new CompletedResponseRunner()), agents: catalog);

        var description = fixture.Tool.Definition.DescriptionResolver!();
        Assert.Contains(package.Identity.AgentId.Value, description, StringComparison.Ordinal);
        Assert.DoesNotContain(package.Persona, description, StringComparison.Ordinal);
        catalog.Disabled.Add(package.Identity.AgentId.Value);
        Assert.DoesNotContain(package.Identity.AgentId.Value, fixture.Tool.Definition.DescriptionResolver!(), StringComparison.Ordinal);
    }

    /// <summary>Package identity never replaces run identity for queue limits or targeted cancellation.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentPackages_MixedQueueCancelsOnlySelectedRun(bool singleSlot)
    {
        var ct = TestContext.Current.CancellationToken;
        // Set the capacity observed by the barriers explicitly for each scheduling case.
        var slots = singleSlot ? 1 : 3;
        var options = new AgentSchedulerOptions { MaximumActiveChildren = slots, MaximumActiveChildrenPerParent = slots };

        // Hold admitted children while the parent targets one queued or running assignment.
        await using var events = new DomainEventStream();
        await using var scheduler = new AgentRunScheduler(options, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var checkpoints = new RecordingCheckpointStore();
        var coordinator = new DelegationCoordinator(scheduler, checkpoints, events, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var runner = new PackageBarrierRunner();
        var catalog = new StubAgentCatalog();
        catalog.Packages.Add("Custom.Auditor", StubAgentCatalog.CreatePackage("Custom.Auditor"));
        var fixture = CreateTool(coordinator, new FixedRunnerFactory(runner), agents: catalog);
        var input = CreateInput(3);
        input = input with { Agents = [input.Agents[0], input.Agents[1] with { AgentId = "Custom.Auditor" }, input.Agents[2] with { AgentId = "Custom.Auditor" }] };
        var execution = fixture.Tool.ExecuteAsync(input, fixture.Context, ct);
        try
        {
            await DelegationTestProgress.WaitAsync(runner.Entered.Reader.ReadAsync(ct).AsTask(), execution, ct);
            var running = await checkpoints.ChildrenRunning.WaitAsync(ct);
            if (!singleSlot)
            {
                await DelegationTestProgress.WaitAsync(runner.Entered.Reader.ReadAsync(ct).AsTask(), execution, ct);
                await DelegationTestProgress.WaitAsync(runner.Entered.Reader.ReadAsync(ct).AsTask(), execution, ct);
            }

            Assert.False(execution.IsCompleted);
            Assert.Equal(singleSlot ? 1 : 3, runner.MaximumActive);

            // Resolve one particular child run, not its shared package ID, to the existing cancel command.
            var customRuns = running.Assignments.Where(assignment => assignment.AgentId?.Value == "Custom.Auditor").ToArray();
            Assert.Equal(2, customRuns.Length);
            Assert.NotEqual(customRuns[0].ChildRunId, customRuns[1].ChildRunId);
            var targetRunId = customRuns[0].ChildRunId;
            var target = Assert.Single(running.Assignments, assignment => assignment.ChildRunId == targetRunId);
            Assert.True(await coordinator.HandleAsync(new CancelAgentAssignmentCommand(running.DelegationId, target.AssignmentId), ct));
            runner.Release.TrySetResult();
            var result = await execution.WaitAsync(ct);

            // Both surviving runs join normally, including the second instance of the same package.
            Assert.Equal(DelegateAgentsStatus.Partial, result.Value.Status);
            Assert.Equal("Cancelled", Assert.Single(result.Value.Children, child => child.AssignmentId == target.AssignmentId.Value.ToString("D")).Status);
            Assert.Equal("Completed", Assert.Single(result.Value.Children, child => child.AssignmentId == customRuns[1].AssignmentId.Value.ToString("D")).Status);
            Assert.Equal(2, result.Value.Children.Count(child => child.Status == "Completed"));
            Assert.Equal(singleSlot ? 1 : 3, runner.MaximumActive);
            var schema = JsonSchema.FromText(fixture.Tool.Definition.OutputSchema.JsonSchema);
            Assert.True(schema.Evaluate(JsonSerializer.SerializeToNode(result.Value)).IsValid);
        }
        finally
        {
            runner.Release.TrySetResult();
            await execution.WaitAsync(ct);
        }
    }

    private sealed class PackageBarrierRunner : IAgentAssignmentRunner
    {
        private readonly Lock _gate = new();
        private int _active;
        private int _maximumActive;

        public Channel<AgentAssignment> Entered { get; } = Channel.CreateUnbounded<AgentAssignment>();

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaximumActive
        {
            get
            {
                lock (_gate)
                {
                    return _maximumActive;
                }
            }
        }

        public async Task<AgentRunOutcome> RunAsync(DelegationPlan plan, AgentAssignment assignment, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _maximumActive = Math.Max(_maximumActive, ++_active);
            }

            // Publish entry only after recording active ownership, and retain it until released or cancelled.
            try
            {
                await Entered.Writer.WriteAsync(assignment, cancellationToken);
                await Release.Task.WaitAsync(cancellationToken);
                return CreateCompletedOutcome(plan, assignment);
            }
            finally
            {
                lock (_gate)
                {
                    _active--;
                }
            }
        }
    }

    private sealed class PackageStatusRunner : IAgentAssignmentRunner
    {
        private readonly AgentRunStatus _status;

        public PackageStatusRunner(AgentRunStatus status)
        {
            _status = status;
        }

        public Task<AgentRunOutcome> RunAsync(DelegationPlan plan, AgentAssignment assignment, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateCompletedOutcome(plan, assignment) with { Status = _status });
        }
    }
}
