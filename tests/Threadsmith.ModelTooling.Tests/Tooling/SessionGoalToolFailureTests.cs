namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

/// <summary>Checks goal recovery against the registered tool's side effects.</summary>
public static class SessionGoalToolFailureTests
{
    /// <summary>Read failures reach the model while uncertain mutations still require inspection.</summary>
    [Theory]
    [InlineData(ToolSideEffect.ReadOnly, ToolErrorClassification.Timeout)]
    [InlineData(ToolSideEffect.ReadOnly, ToolErrorClassification.Cancelled)]
    [InlineData(ToolSideEffect.WritesFiles, ToolErrorClassification.Timeout)]
    [InlineData(ToolSideEffect.ExecutesCode, ToolErrorClassification.Cancelled)]
    public static async Task UnconfirmedToolOutcomePausesOnlyWhenEffectsArePossible(
        ToolSideEffect sideEffect,
        ToolErrorClassification failure)
    {
        // Arrange a goal and a tool with an unconfirmed outcome.
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var tool = new FailedTool(sideEffect, failure);
        var registry = new ToolRegistry([tool]);
        var model = new RecoveryModel();
        var app = CreateApplication(events, registry, model, clock);
        var session = await app.HandleAsync(new CreateSessionCommand("tool failure"), cancellationToken);
        const string goal = "Inspect the repository and report the result.";
        await app.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, goal), cancellationToken);

        // Act through the ordinary goal loop.
        var run = await app.HandleAsync(new SubmitRequestCommand(session, goal), cancellationToken);

        // Assert recovery only when no uncertain effects require inspection.
        if (sideEffect == ToolSideEffect.ReadOnly)
        {
            Assert.True(await app.HandleAsync(new WaitForRunCommand(run), cancellationToken));
            Assert.Equal(2, model.Calls);
            Assert.Null((await app.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), cancellationToken)).DisplayText);
        }

        // Keep the goal when uncertain effects require inspection.
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => app.HandleAsync(new WaitForRunCommand(run), cancellationToken));
            Assert.Contains("Inspect its effects before resuming", error.Message, StringComparison.Ordinal);
            Assert.Equal(1, model.Calls);
            Assert.Equal(goal, (await app.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), cancellationToken)).DisplayText);
        }

        // Check that recovery does not repeat the failed tool.
        Assert.Equal(1, tool.Calls);
    }

    /// <summary>Denied actions stay denied while the goal can finish through a sequence of permitted tools.</summary>
    [Theory]
    [InlineData(ToolErrorClassification.PolicyDenied)]
    [InlineData(ToolErrorClassification.ApprovalDenied)]
    [InlineData(ToolErrorClassification.DirectAuthorizationRequired)]
    public static async Task DeniedToolReturnsFeedbackAndContinuesWithPermittedAlternatives(ToolErrorClassification failure)
    {
        // Exercise policy and approval rejection before dispatch, plus tool-owned direct authorization.
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var denied = new FailedTool(
            ToolSideEffect.WritesFiles,
            failure,
            failure == ToolErrorClassification.ApprovalDenied ? ApprovalLevel.User : ApprovalLevel.None);
        var discover = new AlternativeTool("discover_target");
        var inspect = new AlternativeTool("inspect_target");
        var model = new AlternativeToolsModel();
        var app = CreateApplication(
            events,
            new ToolRegistry([denied, discover, inspect]),
            model,
            clock,
            failure == ToolErrorClassification.PolicyDenied ? [denied.Definition.Id] : []);
        var session = await app.HandleAsync(new CreateSessionCommand("denial recovery"), cancellationToken);
        const string goal = "Discover the target, inspect it, and report the result.";
        await app.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Set, goal), cancellationToken);

        // The worker receives the denied result before selecting each permitted step.
        var run = await app.HandleAsync(new SubmitRequestCommand(session, goal), cancellationToken);
        Assert.True(await app.HandleAsync(new WaitForRunCommand(run), cancellationToken));

        // No rejected policy/approval action runs, and successful recovery completes the goal.
        Assert.Equal(failure == ToolErrorClassification.DirectAuthorizationRequired ? 1 : 0, denied.Calls);
        Assert.Equal(1, discover.Calls);
        Assert.Equal(1, inspect.Calls);
        Assert.Equal(4, model.Calls);
        Assert.Null((await app.HandleAsync(new SessionGoalCommand(session, SessionGoalAction.Show), cancellationToken)).DisplayText);
    }

    private static SessionApplication CreateApplication(
        DomainEventStream events,
        ToolRegistry registry,
        IModelProvider model,
        FakeTimeProvider clock,
        IReadOnlyList<string>? deniedToolIds = null)
    {
        // Share the ordinary policy, tool pipeline, and goal context without real I/O or deadlines.
        var prompts = TestPromptLoader.Instance;
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var profile = new ModelProfile
        {
            Id = ModelProfileId.New(),
            Name = "fixture",
            Provider = "fixture",
            ModelId = "fixture",
            Endpoint = new Uri("https://example.test/v1/"),
            ContextWindow = 200000,
            MaximumOutputTokens = 4096,
            SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
            Capabilities = new ModelCapabilitySet { Streaming = true, ToolCalls = true, StructuredOutput = true },
        };

        // Compose context and tool execution over the same profile and event stream.
        var resolver = new ModelResolver(new ConfiguredModelCatalog([profile]), new InMemoryModelPreferenceSnapshotProvider());
        var assembler = new ContextAssembler(evidence, new TokenEstimator(), new ContextPolicy(), new PromptAppendLoader(sanitizer), sanitizer, events, prompts, modelResolver: resolver);
        var pipeline = new ToolInvocationPipeline(
            registry,
            new DefaultPolicyEngine(),
            new DenyApprovalPolicy(),
            events,
            sanitizer,
            NullLogger<ToolInvocationPipeline>.Instance,
            timeProvider: clock);

        // Return the ordinary session path with the configured denial policy.
        return new SessionApplication(
            events,
            model,
            UnboundedBudget.Instance,
            sanitizer,
            NullLogger<SessionApplication>.Instance,
            toolPipeline: pipeline,
            toolContextFactory: (_, _) => Task.FromResult(new ToolInvocationContext
            {
                RepositoryPath = Path.GetTempPath(),
                TrustLevel = RepositoryTrustLevel.FullyTrustedAutomation,
                RequestedBy = "model",
                DeniedToolIds = deniedToolIds ?? [],
            }),
            contextAssembler: assembler,
            evidenceStore: evidence,
            toolRegistry: registry,
            correctiveMessages: new CorrectiveMessageFactory(prompts),
            prompts: prompts,
            outputClock: clock);
    }

    private sealed class AlternativeToolsModel : IModelProvider
    {
        internal int Calls { get; private set; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Advance the model round after honoring cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            Calls++;

            // Each continuation sees the preceding result, including the initial denial as an error.
            if (Calls > 1)
            {
                var previousTool = Calls switch { 2 => "failed_tool", 3 => "discover_target", _ => "inspect_target" };
                var result = Assert.Single(request.Messages, message => message.Role == ModelMessageRole.Tool && message.ToolName == previousTool);
                Assert.Equal(Calls == 2, result.IsError);
                Assert.False(string.IsNullOrWhiteSpace(result.GetModelVisibleContent()));
            }

            // Request each permitted next step after inspecting the preceding result.
            if (Calls <= 3)
            {
                var nextTool = Calls switch { 1 => "failed_tool", 2 => "discover_target", _ => "inspect_target" };
                yield return new ModelChunk { Output = new ToolRequestModelOutput(nextTool, "{}"), FinishReason = ModelFinishReason.ToolCalls };
                yield break;
            }

            // Finish only after both alternative tools complete.
            Assert.Equal(4, Calls);
            yield return new ModelChunk { Text = "All requested work is complete.", FinishReason = ModelFinishReason.Stop };
        }
    }

    private sealed class AlternativeTool : Tool<DateTimeInput, string>
    {
        internal AlternativeTool(string id)
        {
            // Define a read-only alternative with no operational deadline.
            Definition = ToolDefinitionFactory.Create<DateTimeInput, string>(
                id,
                "Collect permitted evidence.",
                ToolCategory.RepositoryInspection,
                RepositoryTrustLevel.TrustedRead,
                ApprovalLevel.None,
                ToolSideEffect.ReadOnly,
                Timeout.InfiniteTimeSpan,
                4096);
        }

        public override ToolDefinition Definition { get; }

        internal int Calls { get; private set; }

        public override Task<ToolExecution<string>> ExecuteAsync(DateTimeInput input, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(new ToolExecution<string>("Permitted evidence collected.", []));
        }

        protected override void ValidateInput(DateTimeInput input)
        {
        }
    }

    private sealed class RecoveryModel : IModelProvider
    {
        internal int Calls { get; private set; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Advance the model round after honoring cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            Calls++;

            // Request the failing tool on the first round only.
            if (Calls == 1)
            {
                yield return new ModelChunk { Output = new ToolRequestModelOutput("failed_tool", "{}"), FinishReason = ModelFinishReason.ToolCalls };
                yield break;
            }

            // Verify failure feedback before completing the recovered goal.
            Assert.Equal(2, Calls);
            Assert.Contains(request.Messages, message => message.Role == ModelMessageRole.Tool
                && message.ToolName == "failed_tool"
                && message.GetModelVisibleContent().Contains(FailedTool.FailureMessage, StringComparison.Ordinal));
            yield return new ModelChunk { Text = "All requested work is complete.", FinishReason = ModelFinishReason.Stop };
        }
    }

    private sealed class FailedTool : Tool<DateTimeInput, string>
    {
        internal const string FailureMessage = "The tool did not confirm its result.";
        private readonly ToolErrorClassification _failure;

        internal FailedTool(ToolSideEffect sideEffect, ToolErrorClassification failure, ApprovalLevel requiredApproval = ApprovalLevel.None)
        {
            _failure = failure;
            Definition = new DateTimeTool(TestPromptLoader.Instance).Definition with
            {
                Id = "failed_tool",
                SideEffect = sideEffect,
                RequiredApproval = requiredApproval,
            };
        }

        public override ToolDefinition Definition { get; }

        internal int Calls { get; private set; }

        public override Task<ToolExecution<string>> ExecuteAsync(DateTimeInput input, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            throw new ToolExecutionException(FailureMessage, _failure);
        }

        protected override void ValidateInput(DateTimeInput input)
        {
        }
    }
}
