namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Skills;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>A delegated model reaches real exact review and receives a transactional edit receipt.</summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("implementer", true)]
    [InlineData("Custom.Editor", true)]
    [InlineData("Custom.Editor", false)]
    public async Task ChildScope_ModelRunnerUsesRealEditorAndExactReview(string agentId, bool approve)
    {
        // Arrange: connect the child tools to the real edit application.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var handler = new RecordingChildEditHandler(fixture.Application);
        var tool = new SourceEditTool(handler, TestPromptLoader.Instance);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var registry = new ToolRegistry([tool, read]);
        var sanitizer = new SecretOutputSanitizer();
        var pipeline = new ToolInvocationPipeline(registry, new DefaultPolicyEngine(), new UnexpectedApproval(), fixture.Events, sanitizer, NullLogger<ToolInvocationPipeline>.Instance, timeProvider: new FakeTimeProvider());
        var evidence = new EvidenceStore(fixture.Events, sanitizer);
        var provider = new ChildEditProvider();

        // Define the child package and model configuration.
        var package = new AgentVerifiedSnapshot
        {
            Identity = new(new(agentId), "fixture.editor", "1.0.0", new("sha256", new string('a', 64)), "fixture"),
            Provenance = new() { Scope = SkillScope.User, Source = "fixture", PackageRoot = fixture.Repository, DiscoveredAt = DateTimeOffset.UnixEpoch },
            Description = "Edit the scoped fixture.",
            Persona = "Perform the requested edit.",
            Requirements = new() { MinimumHostVersion = "1.0.0", MaximumHostVersion = "1.999.999", OptionalTools = ["edit_source", "read_file"], InheritAvailableTools = true },
        };
        using var shippedCatalog = new AgentCatalog([new(SkillScope.Maintained, Path.Combine(AppContext.BaseDirectory, "agents"), "application:agents", IsMaintained: true)], Path.Combine(fixture.Repository, "agent-policy.json"));
        IAgentCatalog catalog = agentId == "implementer" ? shippedCatalog : new ChildEditCatalog(package);
        package = await catalog.ResolveAsync(new(agentId), ct);
        var profile = new ModelProfile
        {
            Id = ModelProfileId.New(), Name = "child-edit", Provider = "fixture", Endpoint = new("https://example.test/v1/chat"), ModelId = "fixture",
            ContextWindow = 32768, MaximumOutputTokens = 4096, RequestOutputTokenReserve = 1024,
            Capabilities = new() { Streaming = true, ToolCalls = true }, SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
            IntendedWorkloadClasses = [WorkloadClass.General], SupportedReasoningLevels = [ReasoningLevel.None],
        };
        var models = new ConfiguredModelCatalog([profile]);

        // Bind the child assignment to its file and tool scope.
        var assignment = new AgentAssignment
        {
            AssignmentId = AgentAssignmentId.New(), ChildRunId = RunId.New(), AgentId = package.Identity.AgentId, Package = package,
            Role = AgentRole.Explorer, Mode = AgentRunMode.SharedWorkspace, Objective = "Edit the fixture.", Tasks = ["Rename the type using edit_source."],
            InitialContext = "Only Example.cs is assigned.", OutputSchema = AgentAssignment.ResponseSchema, StoppingCondition = "Return after the receipt.",
            Deadline = DateTimeOffset.MaxValue, Scope = new() { Files = ["Example.cs"], IsOwnershipProven = true },
            Policy = new()
            {
                AllowedToolIds = ["edit_source", "read_file"], DeniedToolIds = ["delegate_agents"], TrustCeiling = RepositoryTrustLevel.TrustedMutation,
                ModelProfileId = profile.Id, ReasoningLevel = nameof(ReasoningLevel.None), ModelSelectionRationale = "fixture",
                ContextPolicyVersion = "agent-context/2", ToolPolicyVersion = "fixture",
            },
            Budget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.FromMinutes(1)),
        };
        var plan = new DelegationPlan
        {
            DelegationId = DelegationId.New(), Assignments = [assignment], ParentBudget = assignment.Budget, AcceptedAt = DateTimeOffset.UnixEpoch,
            Provenance = new() { SessionId = fixture.SessionId, ParentRunId = fixture.RunId, RepositoryIdentity = fixture.Repository, BaselineIdentity = "fixture", WorkspaceId = fixture.WorkspaceId },
        };
        var parent = new ToolExecutionContext(ToolInvocationId.New(), fixture.SessionId, fixture.RunId, new()
        {
            RepositoryPath = fixture.Repository, WorkspaceId = fixture.WorkspaceId, TrustLevel = RepositoryTrustLevel.TrustedMutation,
            ApprovedRoots = ["."], AllowedToolIds = ["edit_source", "read_file"], RequireApprovalToolIds = ["edit_source"], RequestedBy = "model:parent",
            OperationScope = scope,
        });

        // Prepare the runner and observe exact review requests.
        var runner = new ModelExplorerAssignmentRunner(
            new AgentContextAssembler(evidence),
            new AgentFindingAdmission(evidence),
            new AgentModelSelector(models, new DefaultModelSelectionPolicy(models)),
            provider,
            pipeline,
            evidence,
            new ChildEditInstructions(),
            sanitizer,
            new DelegateAgentsOptions { ChildBudget = assignment.Budget },
            parent,
            registry.GetRegistrations(parent.SessionId, parent.RunId),
            TestPromptLoader.Instance,
            agents: catalog);
        var review = new TaskCompletionSource<MutationSetProposed>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            // Capture the exact review request.
            if (item is MutationSetProposed proposed)
            {
                review.TrySetResult(proposed);
            }

            return Task.CompletedTask;
        });

        // Observe the exact review event rather than relying on scheduling delays.
        using var childCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = runner.RunAsync(plan, assignment, childCancellation.Token);
        var resolved = false;
        try
        {
            await Task.WhenAny(review.Task, run).WaitAsync(ct);
            Assert.True(review.Task.IsCompletedSuccessfully, "The child terminated without requesting exact review.");
            var proposed = await review.Task.WaitAsync(ct);
            Assert.Equal(assignment.ChildRunId, proposed.RunId);
            Assert.False(run.IsCompleted);
            Assert.Equal("class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));

            // Act: approve or reject the proposed edit.
            if (approve)
            {
                await fixture.Application.HandleAsync(new AuthorizeSourceEditCommand(fixture.SessionId, proposed.MutationSetId, new() { Level = MutationApprovalLevel.EntireSet, ApprovalId = proposed.ApprovalId }), ct);
            }

            // Reject the proposed edit when approval is not given.
            else
            {
                Assert.True(await fixture.Application.HandleAsync(new RejectSourceEditCommand(fixture.SessionId, proposed.MutationSetId), ct));
            }

            // Assert: compare the receipt, disk content, and recorded evidence.
            resolved = true;
            var outcome = await run.WaitAsync(ct);
            Assert.Equal(AgentRunStatus.Completed, outcome.Status);
            Assert.Equal(package.Identity.AgentId, outcome.AgentId);
            Assert.Equal(approve ? SourceEditStatus.Applied : SourceEditStatus.Denied, Assert.IsType<SourceEditReceipt>(handler.Receipt).Status);
            Assert.Equal(approve ? 1 : 0, fixture.Commits.Count);
            Assert.Equal(approve ? "class Changed { }" : "class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
            Assert.Equal(3, provider.Requests.Count);
            Assert.Contains(provider.Requests[0].Tools, definition => definition.Name == "edit_source");
            Assert.Contains(provider.Requests[0].Tools, definition => definition.Name == "read_file");
            Assert.Contains(evidence.Snapshot(fixture.SessionId), item => item.RunId == assignment.ChildRunId && item.Content.Contains("MutationSetId", StringComparison.Ordinal));
        }
        finally
        {
            // Release pending review and join the child before workspace disposal.
            try
            {
                // Release an unresolved review before cancellation.
                if (!resolved && !run.IsCompleted && review.Task.IsCompletedSuccessfully)
                {
                    var proposed = await review.Task;

                    // Cleanup must release review even when the test's cancellation token is already cancelled.
                    await fixture.Application.HandleAsync(new RejectSourceEditCommand(fixture.SessionId, proposed.MutationSetId), CancellationToken.None);
                }
            }
            finally
            {
                await childCancellation.CancelAsync();
                try
                {
                    // Join the underlying run, not a cancellable wait, before disposing the workspace.
                    await run;
                }
                catch (OperationCanceledException) when (childCancellation.IsCancellationRequested)
                {
                    // The cancelled child has fully unwound its transactional resources.
                }
            }
        }
    }

    private sealed class RecordingChildEditHandler(SourceEditApplication application) : ICommandHandler<ApplySourceEditCommand, SourceEditReceipt>
    {
        public SourceEditReceipt? Receipt { get; private set; }

        public async Task<SourceEditReceipt> HandleAsync(ApplySourceEditCommand command, CancellationToken cancellationToken = default)
        {
            Receipt = await application.HandleAsync(command, cancellationToken);
            return Receipt;
        }
    }

    private sealed class ChildEditProvider : IModelProvider
    {
        public List<ModelStreamRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Record each request and enforce the expected conversation length.
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            Assert.True(Requests.Count <= 3, "The fixture allows a read, one edit, and one final response.");
            await Task.Yield();

            // Return the read, edit, and final response in order.
            ModelOutput output = Requests.Count switch
            {
                1 => new ToolRequestModelOutput("read_file", """{"path":"Example.cs"}"""),
                2 => new ToolRequestModelOutput("edit_source", """{"rationale":"Change the type name","mutations":[{"relativePath":"Example.cs","type":"ReplaceText","expectedText":"Example","replacementText":"Changed"}]}"""),
                _ => new TextModelOutput("Reviewed edit receipt."),
            };
            yield return new()
            {
                Output = output,
                Usage = new ModelUsage(20, 10),
            };
        }
    }

    private sealed class ChildEditInstructions : IChildAgentInstructionProvider
    {
        public Task<RepositoryInstructionBundle> GetAsync(DelegationPlan plan, AgentAssignment assignment, ToolInvocationContext parentContext, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new RepositoryInstructionBundle { RepositoryRoot = parentContext.RepositoryPath, WorkingScope = ".", Digest = "fixture" });
        }
    }

    private sealed class ChildEditCatalog(AgentVerifiedSnapshot package) : IAgentCatalog
    {
        public IReadOnlyList<AgentCatalogCandidate> Snapshot => [];

        public Task<IReadOnlyList<AgentCatalogCandidate>> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot);

        public Task<AgentVerifiedSnapshot> ResolveAsync(AgentId agentId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(package.Identity.AgentId, agentId);
            return Task.FromResult(package);
        }

        public Task RevalidateAsync(AgentVerifiedSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Same(package, snapshot);
            return Task.CompletedTask;
        }
    }
}
