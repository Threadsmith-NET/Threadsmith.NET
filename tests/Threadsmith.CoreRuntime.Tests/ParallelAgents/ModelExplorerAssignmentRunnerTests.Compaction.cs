namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Runtime.CompilerServices;
using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>Defaults match main-loop pressure and account for output reserve without an absolute trigger.</summary>
    [Theory]
    [InlineData(8_000, 0)]
    [InlineData(16_000, 1)]
    public async Task History_DefaultTrigger_UsesMainLoopPressure(int outputReserve, int expectedGeneration)
    {
        // Arrange delivered history under the default child policy.
        var options = new ChildAgentCompactionOptions();
        Assert.Equal(0, options.TriggerTokens);
        Assert.Equal(new ActiveTurnCompactionPolicy().PressureTargetPercent, options.TriggerPercent);
        var messages = new List<ModelMessage> { HistoryMessage("original task", ModelMessageRole.User) };
        var history = new ChildAgentHistory(messages, options, new SummaryPrompts());

        // Record complete exchanges before measuring default pressure.
        for (var round = 0; round < 3; round++)
        {
            var start = messages.Count;
            messages.Add(ChildAgentPrompt.CreateToolCallMessage($"call-{round}", new ToolRequestModelOutput("inspect", "{}")));
            messages.Add(ChildAgentPrompt.CreateToolResultMessage($"call-{round}", "inspect", new string('x', 70_000)));
            history.RecordExchange(start, round, [EvidenceId.New()]);
            history.MarkDelivered();
        }

        // Select the child capacity and output reserve for the pressure check.
        var assignment = CreateAssignment(ModelProfileId.New(), []);
        var model = new AgentModelSelection(assignment.Policy.ModelProfileId, ReasoningLevel.None, [])
        {
            ContextWindowTokens = 80_000,
            MaximumOutputTokens = 16_000,
            OutputReserveTokens = outputReserve,
        };

        // Act at the selected output reserve and verify the pressure boundary.
        var tools = ModelWireEstimator.EstimateTools([], ToolTransportMode.Native);
        Assert.InRange(ModelWireEstimator.Estimate(messages, tools, 0, outputReserve).WireInputTokens, 48_001, 53_999);
        await PrepareHistoryAsync(history, assignment, model, 3, new SuccessfulCompactor(), TestContext.Current.CancellationToken);

        // Assert whether preparation replaced the eligible prefix.
        Assert.Equal(expectedGeneration, history.RewriteGeneration);
    }

    /// <summary>Initial compaction preserves a user tail on the native Anthropic wire with thinking enabled.</summary>
    [Fact]
    public async Task History_InitialEvidence_CompactsBeforeFirstDelivery()
    {
        // Arrange initial evidence that exceeds the selected child capacity.
        var task = HistoryMessage("fixed assignment", ModelMessageRole.User);
        var initial = HistoryMessage(new string('e', 80_000), ModelMessageRole.User) with { SectionId = "child-initial-evidence" };
        var messages = new List<ModelMessage> { task, initial };
        var history = new ChildAgentHistory(messages, new ChildAgentCompactionOptions(), TestPromptLoader.Instance);
        var evidenceId = EvidenceId.New();
        history.RecordInitialEvidence([evidenceId]);
        var catalog = CreateNativeChildCatalog(contextWindow: 20_000);
        var profile = Assert.Single(catalog.ModelCatalog.Profiles);
        var assignment = CreateAssignment(profile.Id, []);
        var model = new AgentModelSelection(assignment.Policy.ModelProfileId, ReasoningLevel.Low, [])
        {
            ContextWindowTokens = 20_000,
            MaximumOutputTokens = 4_096,
            OutputReserveTokens = 4_096,
        };

        // Act before any history reaches the provider.
        await PrepareHistoryAsync(history, assignment, model, 0, new SuccessfulCompactor(), TestContext.Current.CancellationToken);

        // Assert that the task and evidence identity survive the replacement.
        Assert.Equal(1, history.RewriteGeneration);
        Assert.Contains(task, messages);
        Assert.DoesNotContain(initial, messages);
        Assert.Contains(messages, message => message.SectionId == "child-evidence-index");
        Assert.True(ModelWireEstimator.Estimate(messages, [], ToolTransportMode.Native, 0, model.OutputReserveTokens).TotalCapacityTokens < model.ContextWindowTokens);

        // Inspect the serialized request after native mapping, not just the host message roles.
        using var handler = new NativeChildHandler("inspect");
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new ConfiguredModelProvider(client, catalog, (_, _) => Task.FromResult<string?>("fixture-key"), timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var request = new ModelStreamRequest
        {
            RunId = assignment.ChildRunId,
            Input = assignment.Objective,
            ResolvedProfileId = profile.Id,
            ReasoningLevel = model.ReasoningLevel,
            Messages = messages,
            HistoryRewriteGeneration = history.RewriteGeneration,
            Tools = [new ModelToolDefinition { Name = "inspect", Description = "Inspect a path.", ArgumentsJsonSchema = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}}}" }],
        };

        // Drain the native stream and release each response envelope.
        await foreach (var chunk in provider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
            chunk.ResponseEnvelope?.Dispose();
        }

        // Assert the native user tail and summary content after serialization.
        var wire = Assert.Single(handler.Requests);
        Assert.Equal("adaptive", wire.GetProperty("thinking").GetProperty("type").GetString());
        var wireMessages = wire.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("user", wireMessages[^1].GetProperty("role").GetString());
        var wireContent = wire.GetProperty("messages").GetRawText();
        Assert.Contains("fixed assignment", wireContent, StringComparison.Ordinal);
        Assert.Contains("Working notes about completed inspections.", wireContent, StringComparison.Ordinal);
        Assert.Contains(evidenceId.Value.ToString("D"), wireContent, StringComparison.Ordinal);
    }

    /// <summary>Off switches avoid auxiliary calls; rejected replacements keep exact history and back off.</summary>
    [Theory]
    [InlineData(false, false, 0, 0)]
    [InlineData(true, false, 0, 0)]
    [InlineData(true, true, 0, 1)]
    [InlineData(true, false, 1, 1)]
    public async Task History_DisabledOrFailed_KeepsOriginalMessages(bool enabled, bool trigger, int percent, int expectedAttempts)
    {
        // Arrange a failing summary provider and the requested trigger settings.
        var options = new ChildAgentCompactionOptions
        {
            Enabled = enabled,
            TriggerTokens = trigger ? 1 : 0,
            TriggerPercent = percent,
            RecentTokens = 1,
            MinimumSavingsTokens = 1,
        };
        var messages = new List<ModelMessage>
        {
            HistoryMessage("unchanged task", ModelMessageRole.User),
            HistoryMessage(new string('i', 4_000), ModelMessageRole.User) with { SectionId = "child-initial-evidence" },
        };
        var history = new ChildAgentHistory(messages, options, new SummaryPrompts());
        history.RecordInitialEvidence([EvidenceId.New()]);
        AddDeliveredExchange(history, 0);
        AddDeliveredExchange(history, 1);

        // Capture exact history and model limits before the failing attempt.
        var original = messages.ToArray();
        var compactor = new FailingCompactor();
        var assignment = CreateAssignment(ModelProfileId.New(), []);
        var model = new AgentModelSelection(assignment.Policy.ModelProfileId, ReasoningLevel.None, [])
        {
            ContextWindowTokens = 64_000,
            MaximumOutputTokens = 4_096,
            OutputReserveTokens = 1_024,
        };

        // Act twice to check disabled calls and failure backoff.
        await PrepareHistoryAsync(history, assignment, model, 2, compactor, TestContext.Current.CancellationToken);
        await PrepareHistoryAsync(history, assignment, model, 3, compactor, TestContext.Current.CancellationToken);

        // Assert that no rejected attempt changes the history.
        Assert.Equal(expectedAttempts, compactor.Attempts);
        Assert.Equal(original, messages);
        Assert.Equal(0, history.RewriteGeneration);
    }

    /// <summary>Evidence lookup rejects sibling, unknown, stale, and cross-session identities.</summary>
    [Fact]
    public async Task EvidenceRead_OnlyPreviouslyDeliveredAndCurrentEvidenceIsAccessible()
    {
        // Arrange evidence delivered to one child in one session.
        await using var events = new DomainEventStream();
        var store = new EvidenceStore(events, new SecretOutputSanitizer());
        var assignment = CreateAssignment(ModelProfileId.New(), []);
        var plan = CreatePlan(assignment);
        var id = EvidenceId.New();
        await store.AddAsync(CreateParentEvidence(plan, id, "exact code", EvidenceSensitivity.None) with { InvalidationKeys = ["repository"] });
        var tool = new ChildAgentEvidenceTool(store, plan.Provenance.SessionId, assignment.ChildRunId, new HashSet<EvidenceId> { id }, TestPromptLoader.Instance);
        var context = CreateParentContext(plan, []) with { RunId = assignment.ChildRunId };

        // Act and assert access for the owner and rejection for other identities.
        var result = await tool.ExecuteAsync(new ChildAgentEvidenceInput(id.Value), context);
        Assert.Equal("exact code", result.Value);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync(new ChildAgentEvidenceInput(Guid.NewGuid()), context));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync(new ChildAgentEvidenceInput(id.Value), context with { RunId = RunId.New() }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync(new ChildAgentEvidenceInput(id.Value), context with { SessionId = SessionId.New() }));

        // Invalidate previously accessible evidence independently of identity-based rejection.
        store.QueueInvalidation(plan.Provenance.SessionId, "repository", "changed");
        await store.ApplyInvalidationsAsync(plan.Provenance.SessionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(new ChildAgentEvidenceInput(id.Value), context));
    }

    /// <summary>Only provider framing pushes the second request over capacity despite low image pressure.</summary>
    [Theory]
    [InlineData(256, 0)]
    [InlineData(255, 1)]
    public async Task History_ImagePressure_UsesPreparedCapacity(int headroom, int expectedCalls)
    {
        // Pin a screenshot outside an eligible text prefix large enough for an optional summary.
        var image = new ImageArtifact
        {
            Id = "screenshot",
            ContentHash = "unused",
            MediaType = "image/png",
            ByteLength = 100,
            Width = 1024,
            Height = 1024,
            Source = "unit-test",
        };
        var pinned = HistoryMessage("inspect", ModelMessageRole.User);
        pinned = pinned with { Content = ModelImages.Append(pinned.Content, [image]) };
        var evidence = HistoryMessage(new string('e', 12_000), ModelMessageRole.User) with { SectionId = "child-initial-evidence" };
        var history = new ChildAgentHistory([pinned, evidence], new(), new SummaryPrompts());
        history.RecordInitialEvidence([EvidenceId.New()]);

        // Both preliminary requests fit. The provider adds the same framing on every preparation.
        var assignment = CreateAssignment(ModelProfileId.New(), []);
        var neutral = ModelWireEstimator.Estimate(history.Messages, [], ToolTransportMode.Native, 0, 1024);
        var capacity = neutral.WireInputTokens + headroom;
        var model = new AgentModelSelection(assignment.Policy.ModelProfileId, ReasoningLevel.None, [])
        {
            ModelId = "claude-sonnet-4-6",
            ContextWindowTokens = capacity + neutral.OutputReserveTokens,
            MaximumOutputTokens = 4096,
            OutputReserveTokens = neutral.OutputReserveTokens,
        };
        var provider = new FramingProvider { FramingTokens = 256 };
        var compactor = new SuccessfulCompactor();
        var template = ChildAgentModelLoop.CreateRequest(Guid.Empty, assignment, model, [], 0, null);

        // Exercise the real child decision and MAIN's shared gate on the identical prepared input.
        var chosen = await history.PrepareAsync(
            assignment, model, template, provider, compactor, new NoopCompactionObserver(), TestContext.Current.CancellationToken);
        var before = neutral with { WireInputTokens = neutral.WireInputTokens + provider.FramingTokens };
        var main = ActiveTurnPressure.AssessPrepared(new(), capacity, before, [pinned, evidence], model.ModelId, null, false, false);

        // Below-target pressure suppresses an optional call but cannot override hard capacity.
        Assert.True(neutral.WireInputTokens > main.TargetTokens);
        Assert.True(main.InputTokens < main.TargetTokens);
        Assert.Equal(expectedCalls == 1, main.UnderPressure);
        Assert.Equal(expectedCalls == 1, main.IsRequired);
        Assert.Equal(expectedCalls, compactor.Attempts);
        Assert.Equal(expectedCalls == 1 ? before.WireInputTokens : 0, compactor.BeforeInputTokens);
        Assert.Equal(1 + expectedCalls, provider.Preparations);
        Assert.Equal(expectedCalls, chosen.HistoryRewriteGeneration);
        Assert.Same(pinned, chosen.Messages[0]);
        Assert.Equal(expectedCalls == 0, chosen.Messages.Contains(evidence));
        var final = Assert.IsType<ModelWireEstimate>(chosen.WireEstimate);
        Assert.True(final.TotalCapacityTokens <= model.ContextWindowTokens);
        Assert.Equal(ModelWireEstimator.Estimate(chosen.Messages, [], ToolTransportMode.Native, 0, 1024).WireInputTokens + 256, final.WireInputTokens);
    }

    /// <summary>Passing the round gate alone cannot rearm optional compaction after a successful rewrite.</summary>
    [Fact]
    public async Task History_Recompaction_RequiresGrowthAfterActivation()
    {
        // Keep the ordinary threshold low so only growth controls the second attempt.
        var options = new ChildAgentCompactionOptions { TriggerTokens = 1, RecentTokens = 1, MinimumSavingsTokens = 1 };
        var history = new ChildAgentHistory([HistoryMessage("task", ModelMessageRole.User)], options, new SummaryPrompts());
        var assignment = CreateAssignment(ModelProfileId.New(), []);
        var model = new AgentModelSelection(assignment.Policy.ModelProfileId, ReasoningLevel.None, [])
        {
            ContextWindowTokens = 64_000,
            MaximumOutputTokens = 4096,
            OutputReserveTokens = 1024,
        };
        var compactor = new SuccessfulCompactor();
        AddDeliveredExchange(history, 0);
        AddDeliveredExchange(history, 1);
        await PrepareHistoryAsync(history, assignment, model, 2, compactor, TestContext.Current.CancellationToken);
        Assert.Equal(1, history.RewriteGeneration);

        // One extra exchange adds about 2,000 tokens, short of the required 3,149.
        AddDeliveredExchange(history, 3);
        await PrepareHistoryAsync(history, assignment, model, 5, compactor, TestContext.Current.CancellationToken);
        Assert.Equal(1, compactor.Attempts);

        // The second exchange crosses the growth threshold without any further round backoff.
        AddDeliveredExchange(history, 5);
        await PrepareHistoryAsync(history, assignment, model, 6, compactor, TestContext.Current.CancellationToken);
        Assert.Equal(2, compactor.Attempts);
        Assert.Equal(2, history.RewriteGeneration);
    }

    /// <summary>Repeated summaries preserve steering and replace the prior summary instead of accumulating it.</summary>
    [Fact]
    public async Task History_RepeatedCompaction_PreservesSteeringAndRecentPairs()
    {
        // Arrange delivered exchanges with steering pinned outside the summary.
        var task = HistoryMessage("original task", ModelMessageRole.User);
        var messages = new List<ModelMessage> { task };
        var options = new ChildAgentCompactionOptions
        {
            TriggerTokens = 1,
            TriggerPercent = 0,
            RecentTokens = 1,
            Summary = new ActiveTurnCompactionPolicy { RecompactionGrowthPercent = 0 },
            MinimumSavingsTokens = 1,
        };
        var history = new ChildAgentHistory(messages, options, new SummaryPrompts());
        AddDeliveredExchange(history, 0);
        AddDeliveredExchange(history, 1);
        var steering = HistoryMessage("Keep the public API unchanged", ModelMessageRole.User);
        messages.Add(steering);
        var compactor = new SuccessfulCompactor();
        var assignment = CreateAssignment(ModelProfileId.New(), []);
        var model = new AgentModelSelection(assignment.Policy.ModelProfileId, ReasoningLevel.None, [])
        {
            ContextWindowTokens = 64_000,
            MaximumOutputTokens = 4_096,
            OutputReserveTokens = 1_024,
        };
        await PrepareHistoryAsync(history, assignment, model, 2, compactor, TestContext.Current.CancellationToken);

        // Isolate round spacing from the separate growth gate.
        AddDeliveredExchange(history, 3);
        await PrepareHistoryAsync(history, assignment, model, 3, compactor, TestContext.Current.CancellationToken);
        Assert.Equal(1, compactor.Attempts);
        Assert.Equal(1, history.RewriteGeneration);
        await PrepareHistoryAsync(history, assignment, model, 5, compactor, TestContext.Current.CancellationToken);
        Assert.Equal(2, compactor.Attempts);

        // Assert replacement rather than accumulation, with steering and recent pairs intact.
        Assert.Equal(2, history.RewriteGeneration);
        Assert.Same(task, messages[0]);
        Assert.Single(messages, message => ReferenceEquals(message, steering));
        Assert.Single(messages, message => message.SectionId == "active-turn-summary");
        Assert.Single(messages, message => message.SectionId == "child-evidence-index");
        Assert.Equal(2, messages.Count(message => message.ToolCallId == "call-3"));
        Assert.DoesNotContain(messages, message => message.ToolCallId is "call-0" or "call-1");
    }

    /// <summary>A small total target cannot consume recent retention, including the newest-exchange-only option.</summary>
    [Theory]
    [InlineData(200, 250, 2)]
    [InlineData(0, 250, 2)]
    [InlineData(200, 0, 1)]
    public async Task History_SmallTotalTarget_PreservesConfiguredRecentExchanges(int targetTokens, int recentTokens, int retainedGroups)
    {
        // Arrange complete exchanges under the requested retention policy.
        var task = HistoryMessage(new string('t', 800), ModelMessageRole.User);
        var messages = new List<ModelMessage> { task };
        var options = new ChildAgentCompactionOptions
        {
            TriggerTokens = 1,
            TriggerPercent = 0,
            TargetTokens = targetTokens,
            RecentTokens = recentTokens,
            MinimumSavingsTokens = 1,
        };
        var history = new ChildAgentHistory(messages, options, TestPromptLoader.Instance);

        // Record enough complete exchanges to test recent-tail retention.
        for (var round = 0; round < 3; round++)
        {
            var start = messages.Count;
            messages.Add(ChildAgentPrompt.CreateToolCallMessage($"call-{round}", new ToolRequestModelOutput("inspect", "{}")));
            messages.Add(ChildAgentPrompt.CreateToolResultMessage($"call-{round}", "inspect", new string('x', 800)));
            history.RecordExchange(start, round, [EvidenceId.New()]);
            history.MarkDelivered();
        }

        // Capture the required tail before preparing the replacement.
        var retained = messages.TakeLast(retainedGroups * 2).ToArray();
        var assignment = CreateAssignment(ModelProfileId.New(), []);
        var model = new AgentModelSelection(assignment.Policy.ModelProfileId, ReasoningLevel.None, [])
        {
            ContextWindowTokens = 64_000,
            MaximumOutputTokens = 4_096,
            OutputReserveTokens = 1_024,
        };
        await PrepareHistoryAsync(history, assignment, model, 3, new SuccessfulCompactor(), TestContext.Current.CancellationToken);

        // Assert that total targets do not consume the required recent tail.
        Assert.Equal(1, history.RewriteGeneration);
        Assert.Same(task, messages[0]);
        Assert.Equal(retained, messages.Where(message => message.ToolCallId is not null));
        Assert.Single(messages, message => message.SectionId == "active-turn-summary");
    }

    /// <summary>Duplicate-property evidence remains accepted as sanitized text instead of aborting collection.</summary>
    [Theory]
    [InlineData("{\"duplicate\":\"password=fixture-secret\",\"duplicate\":\"second\"}")]
    [InlineData("{\"outer\":{\"duplicate\":\"password=fixture-secret\",\"duplicate\":\"second\"}}")]
    public async Task EvidenceStore_DuplicateJsonProperties_FallBackToSanitizedText(string content)
    {
        // Arrange evidence storage with secret sanitization enabled.
        await using var events = new DomainEventStream();
        var store = new EvidenceStore(events, new SecretOutputSanitizer());
        var plan = CreatePlan(CreateAssignment(ModelProfileId.New(), []));

        // Act with duplicate JSON properties.
        await store.AddAsync(CreateParentEvidence(plan, EvidenceId.New(), content, EvidenceSensitivity.None));

        // Assert that sanitized evidence remains available as text.
        var stored = Assert.Single(store.Snapshot(plan.Provenance.SessionId));
        Assert.DoesNotContain("fixture-secret", stored.Content, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", stored.Content, StringComparison.Ordinal);
    }

    private static void AddDeliveredExchange(ChildAgentHistory history, int round)
    {
        var messages = history.Messages;
        var start = messages.Count;
        messages.Add(ChildAgentPrompt.CreateToolCallMessage($"call-{round}", new ToolRequestModelOutput("inspect", "{}")));
        messages.Add(ChildAgentPrompt.CreateToolResultMessage($"call-{round}", "inspect", new string('x', 8_000)));
        history.RecordExchange(start, round, [EvidenceId.New()]);
        history.MarkDelivered();
    }

    private static Task<ModelStreamRequest> PrepareHistoryAsync(
        ChildAgentHistory history,
        AgentAssignment assignment,
        AgentModelSelection model,
        int round,
        IActiveTurnCompactor compactor,
        CancellationToken cancellationToken)
    {
        var template = ChildAgentModelLoop.CreateRequest(Guid.Empty, assignment, model, [], round, null);
        return history.PrepareAsync(assignment, model, template, new FramingProvider(), compactor, new NoopCompactionObserver(), cancellationToken);
    }

    private static ModelMessage HistoryMessage(string text, ModelMessageRole role)
    {
        return new()
        {
            Role = role,
            SectionId = "test-pinned",
            Content = [new ModelContentPart { Content = text }],
        };
    }

    private sealed class CompactingProvider : IModelProvider
    {
        private readonly string _toolId;
        private readonly IModelSelectionPolicy _selection;
        private int _round;

        public CompactingProvider(string toolId, ModelProfile profile)
        {
            _toolId = toolId;
            _selection = new DefaultModelSelectionPolicy(new ConfiguredModelCatalog([profile]));
        }

        public List<ModelStreamRequest> Requests { get; } = [];

        public int Summaries { get; private set; }

        public EvidenceId FirstEvidenceId { get; set; }

        public bool RepeatAfterCompaction { get; init; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Record the request and verify selected-model consistency.
            Requests.Add(request);
            Assert.Equal(request.ResolvedProfileId, _selection.Resolve(new ModelSelectionRequest
            {
                WorkloadClass = request.WorkloadClass,
                RequiredCapabilities = request.RequiredCapabilities,
                Constraints = request.SelectionConstraints,
                PreferredProfileId = request.ResolvedProfileId,
            }).ProfileId);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();

            // Return a summary for auxiliary requests and scripted activity otherwise.
            if (request.Messages.Any(message => message.SectionId == "active-turn-compaction-policy"))
            {
                Summaries++;
                yield return new ModelChunk { Text = "## Goal\nInspect behavior.\n## Critical Context\nThe metadata inspection succeeded; continue from recent evidence." };
            }

            // Continue the ordinary inspection sequence outside summary requests.
            else
            {
                // Capture the first evidence identity after its tool result arrives.
                if (_round == 1 && FirstEvidenceId == default)
                {
                    using var content = JsonDocument.Parse(request.Messages.Last(message => message.Role == ModelMessageRole.Tool).GetModelVisibleContent());
                    FirstEvidenceId = new EvidenceId(content.RootElement.GetProperty("evidenceId").GetGuid());
                }

                // Select the next inspection or evidence recovery step.
                if (_round < 2)
                {
                    yield return new ModelChunk { Output = new ToolRequestModelOutput(_toolId, JsonSerializer.Serialize(new { path = $"src/File{_round}.cs" })) };
                }

                // Recover earlier evidence and request the next inspection.
                else if (_round == 2)
                {
                    yield return new ModelChunk { Output = new ToolRequestModelOutput(ChildAgentEvidenceTool.ToolId, JsonSerializer.Serialize(new { evidenceId = FirstEvidenceId.Value })) };
                    yield return new ModelChunk { Output = new ToolRequestModelOutput(_toolId, JsonSerializer.Serialize(new { path = $"src/File{(RepeatAfterCompaction ? 0 : _round)}.cs" })) };
                }

                // Finish after the scripted inspection rounds.
                else
                {
                    yield return new ModelChunk { Text = "An unrestricted final response." };
                }

                // Advance only the ordinary activity round.
                _round++;
            }

            // Supply usage for either request type.
            yield return new ModelChunk { Usage = new ModelUsage(10, 2) };
        }
    }

    private sealed class FailingCompactor : IActiveTurnCompactor
    {
        public int Attempts { get; private set; }

        public Task<ActiveTurnCompactionResult> CompactAsync(ActiveTurnCompactionRequest request, IActiveTurnCompactionAttemptObserver attemptObserver, CancellationToken cancellationToken = default)
        {
            Attempts++;
            throw new ModelProviderException("Test provider failure");
        }
    }

    private sealed class SummaryPrompts : IPromptLoader
    {
        public string Get(string promptFileName) => throw new NotSupportedException();

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => tokens["SummaryContent"];
    }

    private sealed class FramingProvider : IModelProvider, IModelRequestPreparationResolver
    {
        public int FramingTokens { get; init; }

        public int Preparations { get; private set; }

        public ModelStreamRequest Prepare(ModelStreamRequest request)
        {
            Preparations++;
            var estimate = request.WireEstimate ?? throw new InvalidOperationException();
            return request with { WireEstimate = estimate with { WireInputTokens = estimate.WireInputTokens + FramingTokens } };
        }

        public IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class SuccessfulCompactor : IActiveTurnCompactor
    {
        public int Attempts { get; private set; }

        public int BeforeInputTokens { get; private set; }

        public Task<ActiveTurnCompactionResult> CompactAsync(ActiveTurnCompactionRequest request, IActiveTurnCompactionAttemptObserver attemptObserver, CancellationToken cancellationToken = default)
        {
            // Capture the attempted input before constructing the replacement summary.
            Attempts++;
            BeforeInputTokens = request.BeforeInputTokens;

            // Carry forward cumulative coverage and read-file metadata.
            return Task.FromResult(new ActiveTurnCompactionResult
            {
                Outcome = ActiveTurnCompactionOutcome.Completed,
                Rationale = "test summary",
                Summary = new ActiveTurnCompactionSummary
                {
                    Version = (request.PriorSummary?.Version ?? 0) + 1,
                    ThroughGroupSequence = request.EligiblePrefix[^1].Sequence,
                    CoveredGroupSequences = (request.PriorSummary?.CoveredGroupSequences ?? []).Concat(request.EligiblePrefix.Select(group => group.Sequence)).ToArray(),
                    Content = "Working notes about completed inspections.",
                    ContentHash = "test-summary",
                    FilesRead = request.EligiblePrefix.SelectMany(group => group.FilesRead).ToArray(),
                    FilesChanged = [],
                },
            });
        }
    }

    private sealed class NoopCompactionObserver : IActiveTurnCompactionAttemptObserver
    {
        public Task BeforeProviderCallAsync(ActiveTurnCompactionRequest request, int attempt, Guid invocationId, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task AfterProviderCallAsync(ActiveTurnCompactionRequest request, int attempt, Guid invocationId, ActiveTurnCompactionAttemptOutcome outcome, ModelUsage? usage, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
