namespace Threadsmith.CoreRuntime.Tests.Planning;

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Policies.Commands;
using Threadsmith.Policies.Contracts;
using Threadsmith.Policies.Evaluation;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

/// <summary>Plan 80 ordinary-loop grouping, eligibility, replacement, and inspection tests.</summary>
public static partial class Plan80ActiveTurnContinuationTests
{
    /// <summary>Pressure uses the selected provider ID even when the display name is unrelated.</summary>
    [Fact]
    public static void MainAndChildResolveProviderModelForImagePressure()
    {
        // Use the ordinary catalog with a profile alias unrelated to the provider model.
        var profile = CreateProfile() with { ModelId = "gpt-5.5", ContextWindow = 240_000 };
        var catalog = new ConfiguredModelCatalog([profile]);
        var resolver = new ModelResolver(catalog, new InMemoryModelPreferenceSnapshotProvider());
        var selector = new AgentModelSelector(catalog, new DefaultModelSelectionPolicy(catalog));

        // Both routes select the same profile, independently of display labels and GUIDs.
        var main = resolver.Resolve(WorkloadClass.General, new(), new(), profile.Id);
        var child = selector.Preview(AgentRole.Explorer, profile.Id, profile.DefaultReasoningLevel, AgentResourceBudget.CreateTelemetryOnly(TimeSpan.Zero));
        Assert.Equal(profile.ModelId, main.ModelId);
        Assert.Equal(profile.ModelId, child.ModelId);
    }

    /// <summary>Replay envelopes preserve duplicate tool names by ordinal across two parent continuation rounds and clear at completion.</summary>
    [Fact]
    public static async Task Replay_envelopes_bind_duplicate_parent_tools_by_ordinal_and_clear_on_success()
    {
        // Arrange isolated storage for the parent replay sequence.
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-plan104-main-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        // Exercise parent replay while retaining ownership of fixture storage.
        try
        {
            await using var events = new DomainEventStream();
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var budget = new ExecutionBudget(new BudgetDimensions(100_000, 100, TimeSpan.MaxValue));
            var registry = new ToolRegistry([new TestDeterministicOutputTool("tool output")]);
            var pipeline = new ToolInvocationPipeline(
                registry,
                new DefaultPolicyEngine(),
                new DenyApprovalPolicy(),
                events,
                sanitizer,
                NullLogger<ToolInvocationPipeline>.Instance,
                budget,
                timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var profile = CreateProfile();

            // Compose the parent session with the selected profile and scripted signed rounds.
            var model = new ReplayTwoRoundProvider();
            var application = new SessionApplication(
                events,
                model,
                budget,
                sanitizer,
                NullLogger<SessionApplication>.Instance,
                pipeline,
                (_, _) => Task.FromResult(new ToolInvocationContext
                {
                    RepositoryPath = root,
                    TrustLevel = RepositoryTrustLevel.TrustedRead,
                    RequestedBy = "model",
                }),
                CreateAssembler(events, evidence, new ModelResolver(new ConfiguredModelCatalog([profile]), new InMemoryModelPreferenceSnapshotProvider()), sanitizer),
                evidence,
                registry,
                profile.Id,
                new ExecutionLimits { MaxModelRounds = 5 },
                correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
                prompts: TestPromptLoader.Instance);
            var dispatcher = new CommandDispatcher([application]);
            var sessionId = await dispatcher.DispatchAsync(new CreateSessionCommand("plan-104-main"));

            // Act
            var runId = await dispatcher.DispatchAsync(new SubmitRequestCommand(sessionId, "inspect twice"));

            // Assert
            Assert.True(await dispatcher.DispatchAsync(new WaitForRunCommand(runId)));
            Assert.Equal(3, model.Requests.Count);
            var firstContinuation = model.Requests[1];
            var firstCalls = firstContinuation.Messages.Where(message => message.ModelRound == 0 && message.Role == ModelMessageRole.Assistant).ToArray();
            var firstResults = firstContinuation.Messages.Where(message => message.ModelRound == 0 && message.Role == ModelMessageRole.Tool).ToArray();
            Assert.Equal(2, firstCalls.Length);
            Assert.Equal(2, firstResults.Length);
            Assert.All(firstResults, result => Assert.False(result.IsError));
            Assert.Equal(firstCalls.Select(call => call.ToolCallId), firstResults.Select(result => result.ToolCallId));
            Assert.All(firstCalls, call => Assert.Equal("deterministic_output", call.ToolName));
            var secondCall = Assert.Single(model.Requests[2].Messages, message => message.ModelRound == 1 && message.Role == ModelMessageRole.Assistant);
            var secondResult = Assert.Single(model.Requests[2].Messages, message => message.ModelRound == 1 && message.Role == ModelMessageRole.Tool);
            Assert.Equal(secondCall.ToolCallId, secondResult.ToolCallId);
            var transientState = model.FirstTransientState;
            Assert.NotNull(transientState);
            Assert.Empty(transientState.Responses);
        }

        // Remove the isolated parent replay fixture.
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A managed compaction pre-hook denial prevents candidate provider I/O.</summary>
    [Fact]
    public static async Task Managed_compaction_hook_denial_blocks_candidate_provider()
    {
        // Arrange a managed hook that blocks summary dispatch.
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-plan80-hook-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        // Exercise managed-hook denial through the ordinary parent loop.
        try
        {
            await using var events = new DomainEventStream();
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var toolBudget = new ExecutionBudget(new BudgetDimensions(
                1_000_000,
                100,
                TimeSpan.FromMinutes(2)));
            var registry = new ToolRegistry([new TestDeterministicOutputTool(new string('x', 256))]);
            var pipeline = new ToolInvocationPipeline(
                registry,
                new DefaultPolicyEngine(),
                new DenyApprovalPolicy(),
                events,
                sanitizer,
                NullLogger<ToolInvocationPipeline>.Instance,
                toolBudget,
                timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var profile = CreateProfile();
            var resolver = new ModelResolver(
                new ConfiguredModelCatalog([profile]),
                new InMemoryModelPreferenceSnapshotProvider());
            var assembler = CreateAssembler(events, evidence, resolver, sanitizer);

            // Configure pressure so the managed hook observes a summary attempt.
            var model = new ToolsThenTextProvider();
            var policy = new ActiveTurnCompactionPolicy
            {
                PressureTargetPercent = 1,
                OutputReserveTokens = 128,
                SummaryBudgetTokens = 256,
                MaximumRenderedSummaryCharacters = 1_024,
                MinimumSavingsTokens = 1,
                RetainedRecentTokens = 64,
            };

            // Observe compaction lifecycle separately from provider execution.
            var candidateProvider = new RequestCandidateProvider();
            var activityEvents = new List<IDomainEvent>();
            await using var activitySubscription = events.Subscribe(
                (domainEvent, _) =>
                {
                    // Retain only compaction lifecycle events for the assertion.
                    if (domainEvent is ActiveTurnCompactionStarted or ActiveTurnCompactionCompleted)
                    {
                        activityEvents.Add(domainEvent);
                    }

                    return Task.CompletedTask;
                });
            var compactor = new ActiveTurnCompactor(
                candidateProvider,
                new ActiveTurnCompactionValidator(policy, sanitizer, TestPromptLoader.Instance),
                policy,
                TestPromptLoader.Instance);

            // Compose ordinary session execution with the denying hook.
            var hooks = new RecordingHookCoordinator { BlockActiveTurnCompaction = true };
            var application = new SessionApplication(
                events,
                model,
                UnboundedBudget.Instance,
                sanitizer,
                NullLogger<SessionApplication>.Instance,
                pipeline,
                (_, _) => Task.FromResult(new ToolInvocationContext
                {
                    RepositoryPath = root,
                    TrustLevel = RepositoryTrustLevel.TrustedRead,
                    RequestedBy = "model",
                }),
                assembler,
                evidence,
                registry,
                profile.Id,
                new ExecutionLimits { MaxModelRounds = 5 },
                hooks: hooks,
                activeTurnCompactor: compactor,
                activeTurnCompactionPolicy: policy,
                correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
                prompts: TestPromptLoader.Instance);
            var dispatcher = new CommandDispatcher([application]);
            var sessionId = await dispatcher.DispatchAsync(new CreateSessionCommand("plan-80-hook"));
            var runId = await dispatcher.DispatchAsync(
                new SubmitRequestCommand(sessionId, "Inspect the repository thoroughly."));

            // Act and assert hook denial before candidate provider I/O.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                dispatcher.DispatchAsync(new WaitForRunCommand(runId)));

            Assert.Equal(2, model.Requests.Count);
            Assert.Empty(candidateProvider.Requests);
            Assert.Collection(
                activityEvents,
                domainEvent => Assert.IsType<ActiveTurnCompactionStarted>(domainEvent),
                domainEvent => Assert.Equal(
                    ActiveTurnCompactionInspectionStatus.ProviderFailure,
                    Assert.IsType<ActiveTurnCompactionCompleted>(domainEvent).Status));

            // Verify the exact denied boundary and its stage metadata.
            var candidateHookInvocations = hooks.Invocations
                .Where(invocation => string.Equals(
                    invocation.Payload?["stage"],
                    "active-turn-compaction",
                    StringComparison.Ordinal))
                .ToArray();
            var denied = Assert.Single(candidateHookInvocations);
            Assert.Equal(HookPoint.BeforeModelRequest, denied.Point);
        }

        // Remove the isolated managed-hook fixture.
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The conversation path does not spend its final call on a summary without continuation headroom.</summary>
    [Fact]
    public static async Task Summary_without_two_call_headroom_is_not_dispatched()
    {
        // Arrange a budget that rejects combined summary and continuation admission.
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-plan113-admission-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        // Exercise summary admission with the rejecting operation budget.
        try
        {
            await using var events = new DomainEventStream();
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var operationBudget = new RejectCombinedBudget();
            var toolBudget = new ExecutionBudget(new BudgetDimensions(
                1_000_000,
                100,
                TimeSpan.FromMinutes(2)));
            var registry = new ToolRegistry([new TestDeterministicOutputTool(new string('x', 256))]);
            var pipeline = new ToolInvocationPipeline(
                registry,
                new DefaultPolicyEngine(),
                new DenyApprovalPolicy(),
                events,
                sanitizer,
                NullLogger<ToolInvocationPipeline>.Instance,
                toolBudget,
                timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var profile = CreateProfile();
            var assembler = CreateAssembler(
                events,
                evidence,
                new ModelResolver(
                    new ConfiguredModelCatalog([profile]),
                    new InMemoryModelPreferenceSnapshotProvider()),
                sanitizer);

            // Make summary pressure eligible while combined call admission stays denied.
            var model = new ToolsThenTextProvider { ToolRounds = 2 };
            var policy = new ActiveTurnCompactionPolicy
            {
                PressureTargetPercent = 1,
                OutputReserveTokens = 128,
                SummaryBudgetTokens = 256,
                MaximumRenderedSummaryCharacters = 1_024,
                MinimumSavingsTokens = 1,
                RetainedRecentTokens = 64,
            };
            var candidateProvider = new RequestCandidateProvider();
            var compactor = new ActiveTurnCompactor(
                candidateProvider,
                new ActiveTurnCompactionValidator(policy, sanitizer, TestPromptLoader.Instance),
                policy,
                TestPromptLoader.Instance);
            var application = new SessionApplication(
                events,
                model,
                operationBudget,
                sanitizer,
                NullLogger<SessionApplication>.Instance,
                pipeline,
                (_, _) => Task.FromResult(new ToolInvocationContext
                {
                    RepositoryPath = root,
                    TrustLevel = RepositoryTrustLevel.TrustedRead,
                    RequestedBy = "model",
                }),
                assembler,
                evidence,
                registry,
                profile.Id,
                new ExecutionLimits { MaxModelRounds = 5 },
                activeTurnCompactor: compactor,
                activeTurnCompactionPolicy: policy,
                correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
                prompts: TestPromptLoader.Instance);
            var dispatcher = new CommandDispatcher([application]);

            // Act through the parent loop until the summary admission check.
            var sessionId = await dispatcher.DispatchAsync(new CreateSessionCommand("plan-113-admission"));
            var runId = await dispatcher.DispatchAsync(
                new SubmitRequestCommand(sessionId, "Inspect the repository thoroughly."));

            Assert.True(await dispatcher.DispatchAsync(new WaitForRunCommand(runId)));

            // Assert that raw continuation stays active without summary I/O.
            Assert.Equal(3, model.Requests.Count);
            Assert.Empty(candidateProvider.Requests);
            Assert.Contains(
                model.Requests[^1].Messages,
                message => message.ToolCallId == "host-tool-1-1"
                    && message.Role == ModelMessageRole.Tool);
            Assert.Equal(0, model.Requests[^1].HistoryRewriteGeneration);
            Assert.Contains(operationBudget.Checks, delta => delta.Calls == 2);
            Assert.Equal(
                ActiveTurnCompactionInspectionStatus.BudgetAdmissionRejected,
                assembler.GetInspection(runId)?.ActiveTurnCompaction?.Status);
        }

        // Remove the isolated combined-admission fixture.
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The summary headroom check applies the existing delivered-result reducer before rejecting capacity.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(8192, false)]
    [InlineData(0, true)]
    public static async Task Summary_continuation_headroom_uses_delivered_result_capacity_fallback(int additionalPromptCharacters, bool replaceGoal)
    {
        // Arrange the requested prompt size and isolated continuation fixture.
        var ct = TestContext.Current.CancellationToken;
        var prompts = TestPromptLoader.Instance.WithPrompt(
            PromptFileNames.SystemRepositoryInspection,
            TestPromptLoader.Instance.Get(PromptFileNames.SystemRepositoryInspection)
                + new string('p', additionalPromptCharacters));
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-plan113-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        // Exercise continuation capacity fallback within isolated storage.
        try
        {
            await using var events = new DomainEventStream();
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var budget = new ExecutionBudget(new BudgetDimensions(
                1_000_000,
                100,
                TimeSpan.MaxValue));
            var registry = new ToolRegistry(
                [new VariableDeterministicOutputTool()]);
            var pipeline = new ToolInvocationPipeline(
                registry,
                new DefaultPolicyEngine(),
                new DenyApprovalPolicy(),
                events,
                sanitizer,
                NullLogger<ToolInvocationPipeline>.Instance,
                budget,
                timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));

            // Size continuation capacity from the assembled envelope before adding result payloads.
            var measurementProfile = CreateProfile() with { ContextWindow = 65_536 };
            var envelopeTokens = await CompactionFixtureSizing.MeasureEnvelopeAsync(
                CreateAssembler(
                    events,
                    evidence,
                    new ModelResolver(
                        new ConfiguredModelCatalog([measurementProfile]),
                        new InMemoryModelPreferenceSnapshotProvider()),
                    sanitizer,
                    prompts),
                registry,
                measurementProfile,
                root,
                "Inspect the repository thoroughly.",
                TestContext.Current.CancellationToken);
            var largeResultTokens = TokenEstimator.Estimate(JsonSerializer.Serialize(
                new TestDeterministicOutput(new string('x', 5_000))));
            var recentResultTokens = TokenEstimator.Estimate(JsonSerializer.Serialize(
                new TestDeterministicOutput(new string('y', 2_500))));

            // The fallback cases fit the results but not the added summary framing. The goal
            // case needs capacity for the preserved goal context and the next request's reply.
            var goalContextHeadroom = replaceGoal ? 512 : 0;
            var profile = measurementProfile with
            {
                ContextWindow = envelopeTokens + largeResultTokens + recentResultTokens + goalContextHeadroom
                    + measurementProfile.EffectiveRequestOutputTokenReserve,
            };
            var assembler = CreateAssembler(
                events,
                evidence,
                new ModelResolver(
                    new ConfiguredModelCatalog([profile]),
                    new InMemoryModelPreferenceSnapshotProvider()),
                sanitizer,
                prompts);

            // Configure three delivered rounds before the optional live goal replacement.
            var model = new ToolsThenTextProvider
            {
                ToolRounds = 3,
                FinalText = replaceGoal ? "All requested work is complete." : "Inspection complete.",
            };
            var policy = new ActiveTurnCompactionPolicy
            {
                PressureTargetPercent = 70,
                OutputReserveTokens = 128,
                SummaryBudgetTokens = 256,
                MaximumRenderedSummaryCharacters = 256,
                MinimumSavingsTokens = 1,
                RetainedRecentTokens = 800,

                // A goal-only prefix cannot save tokens; reassess once a tool group is eligible.
                FailureBackoffRounds = replaceGoal ? 0 : 2,
            };
            var candidateProvider = new RequestCandidateProvider();
            var compactor = new ActiveTurnCompactor(
                candidateProvider,
                new ActiveTurnCompactionValidator(policy, sanitizer, prompts),
                policy,
                prompts);
            var application = new SessionApplication(
                events,
                model,
                budget,
                sanitizer,
                NullLogger<SessionApplication>.Instance,
                pipeline,
                (_, _) => Task.FromResult(new ToolInvocationContext
                {
                    RepositoryPath = root,
                    TrustLevel = RepositoryTrustLevel.TrustedRead,
                    RequestedBy = "model",
                }),
                assembler,
                evidence,
                registry,
                profile.Id,
                new ExecutionLimits { MaxModelRounds = 5 },
                activeTurnCompactor: compactor,
                activeTurnCompactionPolicy: policy,
                correctiveMessages: new CorrectiveMessageFactory(prompts),
                prompts: prompts);

            // Attach the optional goal replacement at the compacted-request boundary.
            var dispatcher = new CommandDispatcher([application]);
            var sessionId = await dispatcher.DispatchAsync(new CreateSessionCommand("plan-113-fallback"), ct);
            const string original = "Check the original fixture";
            const string replacement = "Check the replacement fixture";

            // Install the original goal and the optional replacement callback.
            if (replaceGoal)
            {
                await dispatcher.DispatchAsync(new SessionGoalCommand(sessionId, SessionGoalAction.Set, original), ct);
                model.BeforeReplyAsync = async (request, token) =>
                {
                    // Replace the goal when the compacted request reaches the provider.
                    if (model.Requests.Count == 4)
                    {
                        var inspection = assembler.GetInspection(request.RunId)?.ActiveTurnCompaction;
                        Assert.True(request.Messages.Any(message => message.SectionId == "active-turn-summary"), $"Expected an applied summary: {inspection?.Status}, {inspection?.Rationale}");
                        Assert.Contains(request.Messages, message => message.SectionId == "session-goal" && message.GetModelVisibleContent().Contains(original, StringComparison.Ordinal));
                        await dispatcher.DispatchAsync(new SessionGoalCommand(sessionId, SessionGoalAction.Set, replacement), token);
                    }
                };
            }

            // Act through ordinary continuation and capacity fallback.
            var runId = await dispatcher.DispatchAsync(
                new SubmitRequestCommand(sessionId, "Inspect the repository thoroughly."), ct);

            Assert.True(await dispatcher.DispatchAsync(new WaitForRunCommand(runId), ct));

            // Assert successful compaction and the requested final goal state.
            Assert.NotEmpty(candidateProvider.Requests);
            Assert.Equal(replaceGoal ? 5 : 4, model.Requests.Count);

            // Verify the replacement goal and stop before the unchanged-goal checks.
            if (replaceGoal)
            {
                var final = model.Requests[^1];
                Assert.Contains(final.Messages, message => message.SectionId == "active-turn-summary");
                Assert.Contains(final.Messages, message => message.SectionId == "session-goal" && message.GetModelVisibleContent().Contains(replacement, StringComparison.Ordinal));
                Assert.DoesNotContain(final.Messages, message => message.GetModelVisibleContent().Contains(original, StringComparison.Ordinal));
                return;
            }

            // Check delivered-result reduction when the goal is unchanged.
            Assert.Equal(
                ActiveTurnCompactionInspectionStatus.EmergencyReduction,
                assembler.GetInspection(runId)?.ActiveTurnCompaction?.Status);
            Assert.Equal(1, model.Requests[^1].HistoryRewriteGeneration);
            Assert.Contains(
                model.Requests[^1].Messages,
                message => message.SectionId == "active-turn-summary");
            Assert.Contains(
                model.Requests[^1].Messages,
                message => message.Role == ModelMessageRole.Tool
                    && message.GetModelVisibleContent().Contains(
                        "\"isTruncated\":true",
                        StringComparison.Ordinal));
        }

        // Remove the isolated capacity-fallback fixture.
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The baseline uses actual native-validation projection and opaque pipeline delivery messages.</summary>
    [Fact]
    public static async Task Admission_baseline_replays_actual_pipeline_model_results()
    {
        // Arrange native-validation and opaque-result boundaries in isolated storage.
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-plan113-baseline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        // Exercise actual pipeline result projections in isolated storage.
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src"));
            await File.WriteAllTextAsync(
                Path.Combine(root, "src", "Threadsmith.sln"),
                string.Empty);
            const string hiddenValidationOutputPrefix = "hidden-native-validation-output:";
            var hiddenValidationOutput = hiddenValidationOutputPrefix + new string('v', 20_000);
            var opaqueOutput = new string('p', 2_000);
            var shell = OperatingSystem.IsWindows() ? "pwsh" : "bash";
            var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
            var policy = new EffectiveSessionPolicy
            {
                BindingId = Guid.NewGuid(),
                Generation = 1,
                Fingerprint = "baseline-projection-fixture",
                RepositoryPath = root,
                MaximumTrust = RepositoryTrustLevel.TrustedBuild,
                ReadFolders = [root],
                AllowedExecutables = [shell, "dotnet"],
                RequireShellApproval = false,
                ResourceLimits = ImmutableDictionary<string, int>.Empty.Add("tools:parallel:maximumConcurrency", 4),
                CommandPolicies = ImmutableDictionary<string, PolicySnapshot>.Empty.Add(shell, PolicyCompiler.Compile(ShippedCommandPolicy.CreateDefaults(), null, null, platform, shell)),
            };
            await using var events = new DomainEventStream();
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var budget = new ExecutionBudget(new BudgetDimensions(
                1_000_000,
                100,
                TimeSpan.FromMinutes(2)));
            var registry = new ToolRegistry(
            [
                new DotNetBuildTool(
                    new BaselineNativeValidationService(hiddenValidationOutput),
                    TestPromptLoader.Instance),
                new RunProcessTool(
                    new BaselineProcessManager(opaqueOutput),
                    TestPromptLoader.Instance,
                    requireApproval: false,
                    shellExecutable: shell),
            ]);
            var pipeline = new ToolInvocationPipeline(
                registry,
                new DefaultPolicyEngine(),
                new AllowApprovalPolicy(),
                events,
                sanitizer,
                NullLogger<ToolInvocationPipeline>.Instance,
                budget,
                timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var profile = CreateProfile() with { ContextWindow = 65_536 };

            // Share usage accounting with the ordinary model and tool continuation path.
            var usage = new SessionUsageProjection();
            var model = new BaselineProjectionProvider();
            var application = new SessionApplication(
                events,
                model,
                budget,
                sanitizer,
                NullLogger<SessionApplication>.Instance,
                pipeline,
                (_, _) => Task.FromResult(new ToolInvocationContext
                {
                    RepositoryPath = root,
                    TrustLevel = RepositoryTrustLevel.TrustedBuild,
                    ApprovedRoots = ["."],
                    AllowedExecutables = policy.AllowedExecutables,
                    SecurityPolicy = policy,
                    RequestedBy = "plan-113-baseline",
                }),
                CreateAssembler(
                    events,
                    evidence,
                    new ModelResolver(
                        new ConfiguredModelCatalog([profile]),
                        new InMemoryModelPreferenceSnapshotProvider()),
                    sanitizer),
                evidence,
                registry,
                profile.Id,
                new ExecutionLimits { MaxModelRounds = 4 },
                sessionUsage: usage,
                correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
                prompts: TestPromptLoader.Instance);
            var dispatcher = new CommandDispatcher([application]);

            // Act by collecting native-validation output followed by opaque evidence.
            var sessionId = await dispatcher.DispatchAsync(new CreateSessionCommand("plan-113-baseline"));
            var runId = await dispatcher.DispatchAsync(
                new SubmitRequestCommand(sessionId, "Build, then collect opaque evidence."));

            Assert.True(await dispatcher.DispatchAsync(new WaitForRunCommand(runId)));
            Assert.Equal(3, model.Requests.Count);

            // Assert the exact model-facing result projection for both tools.
            var projected = Assert.Single(
                model.Requests[1].Messages,
                message => message.Role == ModelMessageRole.Tool
                    && message.ToolName == "dotnet_build");
            var opaque = Assert.Single(
                model.Requests[2].Messages,
                message => message.Role == ModelMessageRole.Tool
                    && message.ToolName == "run_process");
            var projectedContent = projected.GetModelVisibleContent();
            var opaqueContent = opaque.GetModelVisibleContent();
            Assert.False(projected.IsError, projectedContent);
            Assert.False(opaque.IsError, opaqueContent);
            Assert.DoesNotContain(hiddenValidationOutputPrefix, projectedContent, StringComparison.Ordinal);
            Assert.Contains("\"success\":true", projectedContent, StringComparison.Ordinal);
            Assert.Contains(opaqueOutput, opaqueContent, StringComparison.Ordinal);

            // Check admission and usage against the actual delivered content.
            Assert.True(opaque.GetModelVisibleContentLength() > projected.GetModelVisibleContentLength());
            var previousEstimate = Assert.IsType<ModelWireEstimate>(model.Requests[1].WireEstimate);
            var finalEstimate = Assert.IsType<ModelWireEstimate>(model.Requests[2].WireEstimate);
            Assert.True(finalEstimate.WireInputTokens > previousEstimate.WireInputTokens);
            var usageSnapshot = usage.GetSnapshot(sessionId);
            Assert.Equal(45, usageSnapshot.TotalTokens);
        }

        // Remove the isolated baseline-projection fixture.
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Inline sibling results are buffered behind every sibling call and ordered by call ordinal.</summary>
    [Fact]
    public static async Task Inline_rejected_sibling_results_follow_their_correlated_assistant_calls()
    {
        // Arrange sibling calls that both receive inline rejection results.
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-plan80-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        // Exercise sibling-result ordering within isolated storage.
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "evidence.txt"), "evidence");
            await using var events = new DomainEventStream();
            var sanitizer = new SecretOutputSanitizer();
            var evidence = new EvidenceStore(events, sanitizer);
            var budget = new ExecutionBudget(new BudgetDimensions(
                1_000_000,
                100,
                TimeSpan.FromMinutes(2)));
            var registry = new ToolRegistry([new ListFilesTool(TestPromptLoader.Instance)]);
            var pipeline = new ToolInvocationPipeline(
                registry,
                new DefaultPolicyEngine(),
                new DenyApprovalPolicy(),
                events,
                sanitizer,
                NullLogger<ToolInvocationPipeline>.Instance,
                budget,
                timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var profile = CreateProfile();
            var assembler = CreateAssembler(
                events,
                evidence,
                new ModelResolver(
                    new ConfiguredModelCatalog([profile]),
                    new InMemoryModelPreferenceSnapshotProvider()),
                sanitizer);

            // Use the ordinary session loop to produce correlated sibling rejection messages.
            var model = new PendingThenInlineSiblingProvider();
            var application = new SessionApplication(
                events,
                model,
                budget,
                sanitizer,
                NullLogger<SessionApplication>.Instance,
                pipeline,
                (_, _) => Task.FromResult(new ToolInvocationContext
                {
                    RepositoryPath = root,
                    TrustLevel = RepositoryTrustLevel.TrustedRead,
                    RequestedBy = "model",
                }),
                assembler,
                null,
                registry,
                profile.Id,
                new ExecutionLimits { MaxModelRounds = 3 },
                correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
                prompts: TestPromptLoader.Instance);
            var dispatcher = new CommandDispatcher([application]);

            // Act through the ordinary batch and continuation path.
            var sessionId = await dispatcher.DispatchAsync(new CreateSessionCommand("plan-80-order"));
            var runId = await dispatcher.DispatchAsync(
                new SubmitRequestCommand(sessionId, "Inspect the repository."));

            Assert.True(await dispatcher.DispatchAsync(new WaitForRunCommand(runId)));

            // Assert call-result correlation in ordinal order.
            Assert.Equal(2, model.Requests.Count);
            var continuation = model.Requests[1].Messages
                .Where(message => message.ToolCallId?.StartsWith(
                    "host-tool-1-",
                    StringComparison.Ordinal) == true)
                .ToArray();
            Assert.Collection(
                continuation,
                message =>
                {
                    Assert.Equal(ModelMessageRole.Assistant, message.Role);
                    Assert.Equal("host-tool-1-1", message.ToolCallId);
                },
                message =>
                {
                    Assert.Equal(ModelMessageRole.Tool, message.Role);
                    Assert.Equal("host-tool-1-1", message.ToolCallId);
                    Assert.True(message.IsError);
                },
                message =>
                {
                    Assert.Equal(ModelMessageRole.Assistant, message.Role);
                    Assert.Equal("host-tool-1-2", message.ToolCallId);
                },
                message =>
                {
                    Assert.Equal(ModelMessageRole.Tool, message.Role);
                    Assert.Equal("host-tool-1-2", message.ToolCallId);
                    Assert.True(message.IsError);
                });
        }

        // Remove the isolated sibling-call fixture after the run.
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ContextAssembler CreateAssembler(
        IDomainEventStream events,
        IEvidenceStore evidence,
        IModelResolver resolver,
        IOutputSanitizer sanitizer,
        IPromptLoader? prompts = null)
    {
        // Compose the ordinary bounded assembler with the supplied dependencies.
        return new ContextAssembler(
            evidence,
            new TokenEstimator(),
            new ContextPolicy(),
            new PromptAppendLoader(sanitizer),
            sanitizer,
            events,
            prompts ?? TestPromptLoader.Instance,
            new ContextAssemblerOptions { MaximumTokens = 32_000 },
            resolver);
    }

    private static ActiveTurnCompactionCandidateProfile CreateCompactionCandidateProfile(
        ModelProfileId profileId)
    {
        // Build an independent bounded summary profile for fixture admission.
        return new ActiveTurnCompactionCandidateProfile
        {
            ProfileId = profileId,
            ContextWindowTokens = 2_048,
            OutputReserveTokens = 128,
            ReasoningLevel = ReasoningLevel.None,
            SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
            Cost = new ModelCostMetadata(),
        };
    }

    private static ModelProfile CreateProfile()
    {
        // Build the ordinary test model with tool and structured-output support.
        return new ModelProfile
        {
            Id = ModelProfileId.New(),
            Name = "plan-80-test",
            Provider = "openai-compatible",
            Endpoint = new Uri("https://plan80.example.test/v1/chat/completions"),
            ModelId = "plan-80-test",
            ContextWindow = 4_096,
            MaximumOutputTokens = 4_096,
            RequestOutputTokenReserve = 128,
            Capabilities = new ModelCapabilitySet
            {
                Streaming = true,
                StructuredOutput = true,
                ToolCalls = true,
            },
            SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
            IntendedWorkloadClasses = [WorkloadClass.General, WorkloadClass.Planning],
        };
    }

    private sealed class RequestCandidateProvider : IActiveTurnCompactionCandidateProvider
    {
        private readonly TimeSpan _elapsed;
        private readonly ManualTimeProvider? _timeProvider;

        public RequestCandidateProvider()
        {
        }

        public RequestCandidateProvider(ManualTimeProvider timeProvider, TimeSpan elapsed)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(elapsed, TimeSpan.Zero);
            _timeProvider = timeProvider;
            _elapsed = elapsed;
        }

        public List<ActiveTurnCompactionRequest> Requests { get; } = [];

        public IActiveTurnCompactionCandidateAttempt PrepareCandidate(
            ActiveTurnCompactionRequest request)
        {
            return new RequestCandidateAttempt(this, request);
        }

        private sealed class RequestCandidateAttempt : IActiveTurnCompactionCandidateAttempt
        {
            private readonly RequestCandidateProvider _owner;
            private readonly ActiveTurnCompactionRequest _request;
            private ModelStreamRequest _preparedRequest;

            public RequestCandidateAttempt(
                RequestCandidateProvider owner,
                ActiveTurnCompactionRequest request)
            {
                // Retain the candidate source and construct a bounded request message.
                _owner = owner;
                _request = request;
                var messages = new[]
                {
                    new ModelMessage
                    {
                        Role = ModelMessageRole.User,
                        SectionId = "candidate:instruction",
                        Content = [new ModelContentPart { Content = "Create a bounded summary." }],
                    },
                };

                // Capture the prepared request for admission and submission observers.
                _preparedRequest = new ModelStreamRequest
                {
                    RunId = request.RunId,
                    Input = "Create a bounded summary.",
                    ResolvedProfileId = request.CandidateProfile?.ProfileId ?? request.ProfileId,
                    Messages = messages,
                    MaximumOutputTokens = 100,
                    WireEstimate = ModelWireEstimator.Estimate(
                        messages,
                        [],
                        ToolTransportMode.Native,
                        stablePrefixMessageCount: 0,
                        outputReserveTokens: 100),
                };
            }

            public ModelUsage? ObservedUsage => null;

            public ModelRequestAdmissionEstimate AdmissionEstimate { get; } = new(100, 100, 1);

            public ModelStreamRequest PreparedRequest => _preparedRequest;

            public int SelectedGroupCount => _request.EligiblePrefix.Count;

            public void SetSubmissionObserver(Action? submissionObserver)
            {
                _preparedRequest = _preparedRequest with
                {
                    SubmissionObserver = submissionObserver,
                };
            }

            public Task<ActiveTurnCandidateGeneration> ExecuteAsync(
                CancellationToken cancellationToken = default)
            {
                // Start the prepared attempt and advance only the fixture-owned clock.
                cancellationToken.ThrowIfCancellationRequested();
                _preparedRequest.SubmissionObserver?.Invoke();
                _owner._timeProvider?.Advance(_owner._elapsed);

                // Extend prior coverage and file tracking with the newly eligible prefix.
                _owner.Requests.Add(_request);
                var covered = (_request.PriorSummary?.CoveredGroupSequences ?? [])
                    .Concat(_request.EligiblePrefix.Select(group => group.Sequence))
                    .ToArray();
                var filesRead = (_request.PriorSummary?.FilesRead ?? [])
                    .Concat(_request.EligiblePrefix.SelectMany(group => group.FilesRead))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var filesChanged = (_request.PriorSummary?.FilesChanged ?? [])
                    .Concat(_request.EligiblePrefix.SelectMany(group => group.FilesChanged))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                // Return one updated summary with complete cumulative metadata.
                var candidate = new ActiveTurnCompactionCandidate
                {
                    PriorSummaryVersion = _request.PriorSummary?.Version ?? 0,
                    ThroughGroupSequence = _request.EligiblePrefix[^1].Sequence,
                    CoveredGroupSequences = covered,
                    SummaryText = "## Goal\nContinue the active repository inspection.\n\n## Progress\n### Done\n- Summarized earlier delivered tool activity.\n\n### In Progress\n- Continue with retained raw tool activity.\n\n### Blocked\n- None.",
                    FilesRead = filesRead,
                    FilesChanged = filesChanged,
                };
                return Task.FromResult(new ActiveTurnCandidateGeneration(candidate, null));
            }
        }
    }

    private sealed class VariableDeterministicOutputTool :
        Tool<TestDeterministicOutputInput, TestDeterministicOutput>
    {
        private readonly ToolDefinition _definition = new()
        {
            Id = "deterministic_output",
            Version = "1.0",
            Description = "Returns a sequence-dependent deterministic test output.",
            Category = ToolCategory.FileRead,
            InputSchema = new ToolSchema(
                nameof(TestDeterministicOutputInput),
                1,
                "{\"type\":\"object\",\"properties\":{\"sequence\":{\"type\":\"integer\"}},\"required\":[\"sequence\"],\"additionalProperties\":false}"),
            OutputSchema = new ToolSchema(nameof(TestDeterministicOutput), 1, "{\"type\":\"object\"}"),
            RequiredTrust = RepositoryTrustLevel.UntrustedInspection,
            SideEffect = ToolSideEffect.ReadOnly,
            Idempotency = ToolIdempotency.Idempotent,
            SupportsCancellation = true,
            Timeout = TimeSpan.FromSeconds(5),
            MaximumOutputBytes = 8_192,
        };

        public override ToolDefinition Definition => _definition;

        public override Task<ToolExecution<TestDeterministicOutput>> ExecuteAsync(
            TestDeterministicOutputInput input,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = input.Sequence <= 2
                ? new string('x', 5_000)
                : new string('y', 2_500);
            return Task.FromResult(new ToolExecution<TestDeterministicOutput>(
                new TestDeterministicOutput(content),
                []));
        }

        protected override void ValidateInput(TestDeterministicOutputInput input)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(input.Sequence);
        }
    }

    private sealed class BaselineNativeValidationService(string capturedOutput) :
        INativeValidationToolService
    {
        public IReadOnlyList<string> ConfiguredNetworkHosts => [];

        public IReadOnlyList<string> ConfiguredSecretReferences => [];

        public Task<ValidationToolResult> BuildAsync(
            string repositoryPath,
            RunId runId,
            BuildToolRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Return captured output through the ordinary validation result contract.
            return Task.FromResult(new ValidationToolResult(
                "plan-113-build",
                ValidationInvocationKind.Build,
                ValidationAuthority.Exploratory,
                true,
                request.TargetPath,
                ["build", "--no-restore"],
                [],
                capturedOutput,
                0,
                TimeSpan.FromMilliseconds(25),
                false,
                false));
        }

        public Task<NuGetDependencyHealthResult> InspectPackagesAsync(
            string repositoryPath,
            RunId runId,
            NuGetDependencyHealthRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<NuGetDependencyHealthResult>(new NotSupportedException());
        }

        public Task<ValidationToolResult> AnalyzeAsync(
            string repositoryPath,
            RunId runId,
            AnalyzerToolRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<ValidationToolResult>(new NotSupportedException());
        }

        public Task<ValidationToolResult> CheckFormatAsync(
            string repositoryPath,
            RunId runId,
            FormatCheckRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<ValidationToolResult>(new NotSupportedException());
        }

        public Task<DiagnosticQueryResult> QueryDiagnosticsAsync(
            string repositoryPath,
            DiagnosticQuery query,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<DiagnosticQueryResult>(new NotSupportedException());
        }

        public Task<TestDiscoveryResult> DiscoverTestsAsync(
            string repositoryPath,
            RunId runId,
            TestDiscoveryRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<TestDiscoveryResult>(new NotSupportedException());
        }

        public string ResolveTestProjectPath(string repositoryPath, DiscoveredTestId testId)
        {
            throw new NotSupportedException();
        }

        public Task<TargetedTestResult> RunTargetedTestAsync(
            string repositoryPath,
            RunId runId,
            TargetedTestRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<TargetedTestResult>(new NotSupportedException());
        }
    }

    private sealed class BaselineProcessManager(string output) : IProcessManager
    {
        public IReadOnlyList<ActiveProcessInfo> ActiveProcesses => [];

        public Task<ProcessExecutionResult> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Return scripted opaque output without launching a process.
            return Task.FromResult(new ProcessExecutionResult(
                113,
                0,
                output,
                string.Empty,
                false,
                false,
                false,
                TimeSpan.FromMilliseconds(25)));
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            return Interlocked.Read(ref _timestamp);
        }

        public void Advance(TimeSpan elapsed)
        {
            // Keep manual time monotonic before advancing the fixture timestamp.
            if (elapsed < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(elapsed));
            }

            _ = Interlocked.Add(ref _timestamp, elapsed.Ticks);
        }
    }

    private sealed record HookInvocation(
        HookPoint Point,
        Guid OperationId,
        IReadOnlyDictionary<string, string>? Payload);

    private sealed class RecordingHookCoordinator : IHookCoordinator
    {
        public IReadOnlyList<HookHandlerDescriptor> Handlers => [];

        public bool BlockActiveTurnCompaction { get; init; }

        public List<HookInvocation> Invocations { get; } = [];

        public HookHandlerDescriptor? GetHandler(HookHandlerId handlerId)
        {
            return null;
        }

        public Task<HookBoundaryDecision> InvokeAsync(
            HookPoint point,
            SessionId sessionId,
            RunId? runId,
            string? repositoryIdentity,
            Guid operationId,
            int generation,
            IReadOnlyDictionary<string, string>? payload = null,
            IReadOnlyList<ExecutionArtifactReference>? artifacts = null,
            IReadOnlyList<string>? callChain = null,
            RepositoryStorageBinding? storageBinding = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add(new HookInvocation(point, operationId, payload));

            // Block only the configured summary pre-request boundary.
            var block = BlockActiveTurnCompaction
                && point == HookPoint.BeforeModelRequest
                && payload is not null
                && payload.TryGetValue("stage", out var stage)
                && string.Equals(stage, "active-turn-compaction", StringComparison.Ordinal);
            return Task.FromResult(new HookBoundaryDecision(
                block ? HookDecisionKind.Block : HookDecisionKind.Continue,
                [],
                []));
        }

        public Task<HookBoundaryDecision> InvokeHandlerAsync(
            HookHandlerId handlerId,
            HookPoint point,
            SessionId sessionId,
            RunId? runId,
            string? repositoryIdentity,
            Guid operationId,
            int generation,
            IReadOnlyDictionary<string, string>? payload = null,
            IReadOnlyList<ExecutionArtifactReference>? artifacts = null,
            IReadOnlyList<string>? callChain = null,
            CancellationToken cancellationToken = default)
        {
            // Use the same recorded decision path for a targeted handler invocation.
            return InvokeAsync(
                point,
                sessionId,
                runId,
                repositoryIdentity,
                operationId,
                generation,
                payload,
                artifacts,
                callChain,
                cancellationToken: cancellationToken);
        }

        public bool SetEnabled(HookHandlerId handlerId, bool enabled)
        {
            return false;
        }
    }

    private sealed class RecordingBudget : IBudget
    {
        private readonly Lock _gate = new();
        private BudgetDimensions _used = new(0, 0, TimeSpan.Zero);

        public List<BudgetDimensions> Accruals { get; } = [];

        public BudgetStatus Accrue(BudgetDimensions delta)
        {
            // Record accrual and cumulative usage as one locked operation.
            lock (_gate)
            {
                Accruals.Add(delta);
                _used = Add(_used, delta);
                return new BudgetStatus(false, _used, null);
            }
        }

        public BudgetStatus Check(BudgetDimensions delta)
        {
            // Read prospective usage under the budget lock.
            lock (_gate)
            {
                return new BudgetStatus(false, Add(_used, delta), null);
            }
        }

        private static BudgetDimensions Add(BudgetDimensions current, BudgetDimensions delta)
        {
            return new BudgetDimensions(
                current.Tokens + delta.Tokens,
                current.Calls + delta.Calls,
                current.WallClock + delta.WallClock,
                current.Cost + delta.Cost);
        }
    }

    private sealed class RejectCombinedBudget : IBudget
    {
        private readonly Lock _gate = new();
        private BudgetDimensions _used = new(0, 0, TimeSpan.Zero);

        public List<BudgetDimensions> Checks { get; } = [];

        public BudgetStatus Accrue(BudgetDimensions delta)
        {
            // Update cumulative usage under the budget lock.
            lock (_gate)
            {
                _used = Add(_used, delta);
                return new BudgetStatus(false, _used, null);
            }
        }

        public BudgetStatus Check(BudgetDimensions delta)
        {
            // Check combined admission while the budget state is stable.
            lock (_gate)
            {
                // Record and reject combined two-call admission as one atomic decision.
                Checks.Add(delta);
                var rejected = delta.Calls >= 2;
                return new BudgetStatus(
                    rejected,
                    Add(_used, delta),
                    rejected ? "Two-call admission rejected for test." : null)
                {
                    ExhaustedDimensions = rejected
                        ? BudgetExhaustionDimension.Calls
                        : BudgetExhaustionDimension.None,
                };
            }
        }

        private static BudgetDimensions Add(BudgetDimensions current, BudgetDimensions delta)
        {
            return new BudgetDimensions(
                current.Tokens + delta.Tokens,
                current.Calls + delta.Calls,
                current.WallClock + delta.WallClock,
                current.Cost + delta.Cost);
        }
    }

    private sealed class PendingThenInlineSiblingProvider : IModelProvider
    {
        public List<ModelStreamRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelChunk> StreamAsync(
            ModelStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();

            // Request both sibling inspections before finishing the continuation.
            if (Requests.Count == 1)
            {
                const string arguments = "{\"path\":\".\",\"maximumEntries\":10}";
                yield return new ModelChunk
                {
                    Output = new ToolRequestModelOutput("list_files", arguments),
                    FinishReason = ModelFinishReason.ToolCalls,
                };
                yield return new ModelChunk
                {
                    Output = new ToolRequestModelOutput("list_files", arguments),
                    FinishReason = ModelFinishReason.ToolCalls,
                };
                yield break;
            }

            // Finish after the sibling tool request round.
            yield return new ModelChunk
            {
                Text = "Inspection complete.",
                FinishReason = ModelFinishReason.Stop,
            };
        }
    }

    private sealed class ReplayTwoRoundProvider : IModelProvider
    {
        public ModelRequestTransientState? FirstTransientState { get; private set; }

        public List<ModelStreamRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelChunk> StreamAsync(
            ModelStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            FirstTransientState ??= request.TransientState;
            await Task.Yield();

            // Emit duplicate tool names with distinct native wire identities.
            if (request.ToolContinuationRound == 0)
            {
                yield return new ModelChunk { ResponseEnvelope = CreateEnvelope(request, ["wire-0", "wire-1"]) };
                yield return new ModelChunk { Output = new ToolRequestModelOutput("deterministic_output", "{\"sequence\":1}") };
                yield return new ModelChunk { Output = new ToolRequestModelOutput("deterministic_output", "{\"sequence\":2}") };
                yield break;
            }

            // Continue with one later signed tool call.
            if (request.ToolContinuationRound == 1)
            {
                yield return new ModelChunk { ResponseEnvelope = CreateEnvelope(request, ["wire-2"]) };
                yield return new ModelChunk { Output = new ToolRequestModelOutput("deterministic_output", "{\"sequence\":3}") };
                yield break;
            }

            // Finish after both signed tool rounds have been delivered.
            yield return new ModelChunk { Text = "Replay sequence complete.", FinishReason = ModelFinishReason.Stop };
        }

        private static ModelResponseReplayEnvelope CreateEnvelope(
            ModelStreamRequest request,
            IReadOnlyList<string> wireToolIds)
        {
            // Bind the scripted native response to the exact host request round.
            return new ModelResponseReplayEnvelope(
                new ModelReplayBinding
                {
                    ProviderId = "test",
                    ModelId = "test",
                    ProfileId = request.ResolvedProfileId ?? throw new InvalidOperationException("A profile is required."),
                    RunId = request.RunId,
                    ModelRound = request.ToolContinuationRound,
                    CredentialGeneration = "test",
                    ToolInventoryDigest = "test-tools",
                    InstructionDigest = "test-instructions",
                    NormalizedRoundDigest = "test-round",
                },
                [1],
                wireToolIds,
                retainedOutputTokens: 1);
        }
    }

    private sealed class ToolsThenTextProvider : IModelProvider
    {
        public List<ModelStreamRequest> Requests { get; } = [];

        public int ToolRounds { get; init; } = 2;

        public string? Commentary { get; init; }

        public string FinalText { get; init; } = "Inspection complete.";

        public Func<ModelStreamRequest, CancellationToken, Task>? BeforeReplyAsync { get; set; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(
            ModelStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();

            // Let the fixture change live state at the observed request boundary.
            if (BeforeReplyAsync is { } beforeReply)
            {
                await beforeReply(request, cancellationToken);
            }

            // Emit the configured tool rounds before the final response.
            if (Requests.Count <= ToolRounds)
            {
                // Emit commentary before the tool call when it is configured.
                if (Commentary is not null)
                {
                    yield return new ModelChunk { Text = Commentary };
                }

                yield return new ModelChunk
                {
                    Output = new ToolRequestModelOutput(
                        "deterministic_output",
                        $"{{\"sequence\":{Requests.Count}}}"),
                    Usage = new ModelUsage(10, 5),
                    FinishReason = ModelFinishReason.ToolCalls,
                };
                yield break;
            }

            // Finish after all configured tool rounds.
            yield return new ModelChunk
            {
                Text = FinalText,
                Usage = new ModelUsage(10, 5),
                FinishReason = ModelFinishReason.Stop,
            };
        }
    }

    private sealed class BaselineProjectionProvider : IModelProvider
    {
        public List<ModelStreamRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelChunk> StreamAsync(
            ModelStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();

            // Collect native validation first to establish the projected baseline.
            if (Requests.Count == 1)
            {
                yield return new ModelChunk
                {
                    Output = new ToolRequestModelOutput(
                        "dotnet_build",
                        "{\"targetPath\":\"src/Threadsmith.sln\"}"),
                    Usage = new ModelUsage(10, 5),
                    FinishReason = ModelFinishReason.ToolCalls,
                };
                yield break;
            }

            // Add opaque process output on the next round for size comparison.
            if (Requests.Count == 2)
            {
                yield return new ModelChunk
                {
                    Output = new ToolRequestModelOutput(
                        "run_process",
                        "{\"command\":\"dotnet --version\"}"),
                    Usage = new ModelUsage(10, 5),
                    FinishReason = ModelFinishReason.ToolCalls,
                };
                yield break;
            }

            // Finish after both baseline tool results have been delivered.
            yield return new ModelChunk
            {
                Text = "Baseline complete.",
                Usage = new ModelUsage(10, 5),
                FinishReason = ModelFinishReason.Stop,
            };
        }
    }
}
