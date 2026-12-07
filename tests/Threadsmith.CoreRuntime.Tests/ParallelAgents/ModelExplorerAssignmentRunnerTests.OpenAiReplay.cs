namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Net;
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
    /// <summary>Child requests retain provider reasoning through two real tool executions.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, false, true, true)]
    [InlineData(false, true, false, true, true)]
    [InlineData(false, false, false, false, false, true)]
    [InlineData(true, false, false, false, false, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(false, false, false, false, true, true)]
    public async Task RunAsync_OpenAiReasoning_PreservesAndReleasesReplay(bool codex, bool cancelAfterTool, bool exceedCapacity, bool reasoningAlias = false, bool openRouter = false, bool compact = false)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = cancellation.Token;
        await using var events = new DomainEventStream();
        var observed = new List<IDomainEvent>();
        await using var subscription = events.Subscribe(async (item, _) =>
        {
            observed.Add(item);
            if (cancelAfterTool && item is ToolInvocationCompleted)
            {
                await cancellation.CancelAsync();
            }
        });
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var tool = new InspectMetadataTool(compact ? new string('e', 2048) : "Compiler-backed metadata.");
        var registry = new ToolRegistry([tool]);
        var catalog = ReasoningReplayFixture.Catalog(codex, contextWindow: exceedCapacity ? 9000 : 200000, reasoningAlias: reasoningAlias, openRouter: openRouter);
        var profile = Assert.Single(catalog.ModelCatalog.Profiles);
        using var handler = new OpenAiReplayHandler(codex, tool.Definition.Id) { ExceedCapacity = exceedCapacity, ReasoningAlias = reasoningAlias, OpenRouter = openRouter };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new ReplayTrackingProvider(new ConfiguredModelProvider(client, catalog, (_, _) => Task.FromResult<string?>("fixture-key"), timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow))) { Summarize = compact };
        var assignment = CreateAssignment(profile.Id, [tool.Definition.Id]);
        assignment = assignment with { Policy = assignment.Policy with { ReasoningLevel = "low" } };
        var plan = CreatePlan(assignment);
        var options = compact ? CreateOptions() with
        {
            Compaction = new ChildAgentCompactionOptions { TriggerTokens = 1, TriggerPercent = 0, RecentTokens = 1, MinimumSavingsTokens = 1 },
        } : CreateOptions();
        var runner = new ModelExplorerAssignmentRunner(
            new AgentContextAssembler(evidence),
            new AgentFindingAdmission(evidence),
            new AgentModelSelector(catalog.ModelCatalog, new DefaultModelSelectionPolicy(catalog.ModelCatalog), new ReasoningReplayFixture.InstructionResolver(catalog)),
            provider,
            CreatePipeline(registry, events, sanitizer),
            evidence,
            new StubInstructionProvider(),
            sanitizer,
            options,
            CreateParentContext(plan, [tool.Definition.Id]),
            registry.GetRegistrations(plan.Provenance.SessionId, plan.Provenance.ParentRunId),
            TestPromptLoader.Instance);

        if (cancelAfterTool)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(plan, assignment, ct));
            Assert.Single(handler.Requests);
            Assert.All(provider.Requests, request => Assert.False(request.TransientState?.HasResponses));
            return;
        }

        if (exceedCapacity)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(plan, assignment, ct));
            Assert.Single(handler.Requests);
            Assert.Single(provider.Requests);
            var estimate = provider.PreparedRequests[^1].WireEstimate!;
            var allowance = Assert.Single(estimate.Components, item => item.Id == "retained-allowance");
            Assert.True(estimate.TotalCapacityTokens > profile.ContextWindow);
            Assert.True(estimate.TotalCapacityTokens - allowance.Tokens <= profile.ContextWindow);
            Assert.All(provider.Requests, request => Assert.False(request.TransientState?.HasResponses));
            return;
        }

        var outcome = await runner.RunAsync(plan, assignment, ct);

        Assert.Equal(AgentRunStatus.Completed, outcome.Status);
        Assert.Equal("Inspection complete.", outcome.Response);
        Assert.Equal(2, outcome.Usage.ToolCalls);
        Assert.Equal(3, handler.Requests.Count);
        ReasoningReplayFixture.AssertReplay(handler.Requests[1], codex, 1, reasoningAlias, openRouter);
        if (compact)
        {
            Assert.Equal(1, provider.Summaries);
            Assert.Equal(1, provider.Requests[2].HistoryRewriteGeneration);
            var body = handler.Requests[2].GetRawText();
            Assert.DoesNotContain(codex || openRouter ? "opaque-0-state" : "private-0-state", body, StringComparison.Ordinal);
            Assert.Contains(codex || openRouter ? "opaque-1-state" : "private-1-state", body, StringComparison.Ordinal);
        }
        else
        {
            ReasoningReplayFixture.AssertReplay(handler.Requests[2], codex, 2, reasoningAlias, openRouter);
        }

        // Check retained-capacity accounting separately from wire replay and payload cleanup.
        Assert.All(provider.Requests.Skip(1), request =>
        {
            var allowance = Assert.Single(request.WireEstimate!.Components, item => item.Id == "retained-allowance");
            Assert.True(openRouter ? allowance.Tokens >= 0 : allowance.Tokens > 0);
            Assert.Equal(request.WireEstimate.WireInputTokens, request.WireEstimate.Components.Sum(item => item.Tokens));
        });
        Assert.DoesNotContain("opaque-", JsonSerializer.Serialize(observed), StringComparison.Ordinal);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(outcome), StringComparison.Ordinal);
        Assert.All(provider.Requests, request => Assert.False(request.TransientState?.HasResponses));
    }

    /// <summary>Replay state from other rounds cannot require an envelope on an ordinary or rejected response.</summary>
    [Theory]
    [InlineData(false, 0, "success")]
    [InlineData(true, 0, "success")]
    [InlineData(false, 1, "success")]
    [InlineData(true, 1, "success")]
    [InlineData(false, 1, "duplicate")]
    [InlineData(true, 1, "duplicate")]
    [InlineData(false, 1, "malformed")]
    [InlineData(true, 1, "malformed")]
    [InlineData(false, 0, "success", true)]
    [InlineData(false, 1, "success", true)]
    [InlineData(false, 1, "duplicate", true)]
    [InlineData(false, 1, "malformed", true)]
    [InlineData(false, 0, "orphaned", true)]
    [InlineData(false, 1, "orphaned", true)]
    public async Task RunAsync_MixedReplayRounds_PreserveHistoryAndCorrections(bool codex, int ordinaryRound, string outcome, bool openRouter = false)
    {
        // Arrange: three tool rounds, including one without private reasoning, then a final answer.
        await using var events = new DomainEventStream();
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var tool = new InspectMetadataTool();
        var registry = new ToolRegistry([tool]);
        var catalog = ReasoningReplayFixture.Catalog(codex, openRouter: openRouter);
        var profile = Assert.Single(catalog.ModelCatalog.Profiles);
        using var handler = new OpenAiReplayHandler(codex, tool.Definition.Id)
        {
            OpenRouter = openRouter,
            ToolRounds = 3,
            OrdinaryRound = ordinaryRound,
            OrdinaryOutcome = outcome,
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new ReplayTrackingProvider(new ConfiguredModelProvider(client, catalog, (_, _) => Task.FromResult<string?>("fixture-key"), timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow)));
        var assignment = CreateAssignment(profile.Id, [tool.Definition.Id]);
        assignment = assignment with { Policy = assignment.Policy with { ReasoningLevel = "low" } };
        var plan = CreatePlan(assignment);
        var runner = new ModelExplorerAssignmentRunner(
            new AgentContextAssembler(evidence),
            new AgentFindingAdmission(evidence),
            new AgentModelSelector(catalog.ModelCatalog, new DefaultModelSelectionPolicy(catalog.ModelCatalog), new ReasoningReplayFixture.InstructionResolver(catalog)),
            provider,
            CreatePipeline(registry, events, sanitizer),
            evidence,
            new StubInstructionProvider(),
            sanitizer,
            CreateOptions(),
            CreateParentContext(plan, [tool.Definition.Id]),
            registry.GetRegistrations(plan.Provenance.SessionId, plan.Provenance.ParentRunId),
            TestPromptLoader.Instance);

        // Act.
        var result = await runner.RunAsync(plan, assignment, TestContext.Current.CancellationToken);

        // Assert: retained rounds use original wire IDs; other protocols project unsigned rounds with host IDs.
        Assert.Equal("Inspection complete.", result.Response);
        Assert.Equal(outcome == "success" ? 0 : 1, result.Usage.Corrections);
        Assert.Equal(4, handler.Requests.Count);
        var messages = provider.Requests[^1].Messages;
        var calls = messages.Where(message => message.Role == ModelMessageRole.Assistant && message.ToolCallId is not null).ToArray();
        Assert.Equal(outcome is "malformed" or "orphaned" ? 2 : 3, calls.Length);
        if (outcome == "orphaned")
        {
            Assert.DoesNotContain("private-path", JsonSerializer.Serialize(provider.Requests.Select(request => request.Messages)), StringComparison.Ordinal);
        }

        // Compare protocol-specific wire identities while preserving the retained reasoning rounds.
        var expectedIds = calls.Select(message => !openRouter && message.ModelRound == ordinaryRound ? message.ToolCallId : $"wire-{message.ModelRound}").ToArray();
        var wire = handler.Requests[^1];
        if (codex || openRouter)
        {
            var items = wire.GetProperty("input").EnumerateArray().Where(item => item.TryGetProperty("type", out _)).ToArray();
            Assert.Equal(expectedIds, items.Where(item => item.GetProperty("type").GetString() == "function_call").Select(item => item.GetProperty("call_id").GetString()));
            Assert.Equal(expectedIds, items.Where(item => item.GetProperty("type").GetString() == "function_call_output").Select(item => item.GetProperty("call_id").GetString()));
            Assert.Equal(
                Enumerable.Range(0, 3).Where(round => round != ordinaryRound).Select(round => $"opaque-{round}-state"),
                items.Where(item => item.GetProperty("type").GetString() == "reasoning").Select(item => item.GetProperty("encrypted_content").GetString()));
        }
        else
        {
            var items = wire.GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal(expectedIds, items.Where(item => item.TryGetProperty("tool_calls", out _)).SelectMany(item => item.GetProperty("tool_calls").EnumerateArray()).Select(item => item.GetProperty("id").GetString()));
            Assert.Equal(expectedIds, items.Where(item => item.GetProperty("role").GetString() == "tool").Select(item => item.GetProperty("tool_call_id").GetString()));
            Assert.Equal(
                Enumerable.Range(0, 3).Where(round => round != ordinaryRound).Select(round => $"private-{round}-state"),
                items.Where(item => item.TryGetProperty("reasoning_content", out _)).Select(item => item.GetProperty("reasoning_content").GetString()));
        }

        Assert.Equal(outcome == "duplicate" ? 1 : 0, messages.Count(message => message.Role == ModelMessageRole.Tool && message.IsError == true));
        Assert.All(provider.Requests, request => Assert.False(request.TransientState?.HasResponses));
    }

    private sealed class ReplayTrackingProvider : IModelProvider, IModelRequestPreparationResolver
    {
        private readonly ConfiguredModelProvider _inner;

        internal ReplayTrackingProvider(ConfiguredModelProvider inner)
        {
            _inner = inner;
        }

        internal List<ModelStreamRequest> Requests { get; } = [];

        internal List<ModelStreamRequest> PreparedRequests { get; } = [];

        internal bool Summarize { get; init; }

        internal int Summaries { get; private set; }

        public ModelStreamRequest Prepare(ModelStreamRequest request)
        {
            var prepared = _inner.Prepare(request);
            PreparedRequests.Add(prepared);
            return prepared;
        }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Summarize && request.Messages.Any(message => message.SectionId == "active-turn-compaction-policy"))
            {
                Summaries++;
                yield return new ModelChunk { Text = "## Goal\nInspect behavior.\n## Critical Context\nEarlier metadata inspection completed." };
                yield return new ModelChunk { Usage = new ModelUsage(10, 2) };
                yield break;
            }

            Requests.Add(request);
            await foreach (var chunk in _inner.StreamAsync(request, cancellationToken))
            {
                yield return chunk;
            }
        }
    }

    private sealed class OpenAiReplayHandler : HttpMessageHandler
    {
        private readonly bool _codex;
        private readonly string _tool;

        internal OpenAiReplayHandler(bool codex, string tool)
        {
            _codex = codex;
            _tool = tool;
        }

        internal List<JsonElement> Requests { get; } = [];

        internal bool ExceedCapacity { get; init; }

        internal bool ReasoningAlias { get; init; }

        internal bool OpenRouter { get; init; }

        internal int ToolRounds { get; init; } = 2;

        internal int OrdinaryRound { get; init; } = -1;

        internal string OrdinaryOutcome { get; init; } = "success";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Requests.Add(document.RootElement.Clone());
            Assert.True(Requests.Count <= ToolRounds + 1, "Unexpected retry or extra model round.");
            var round = Requests.Count - 1;
            var arguments = round == OrdinaryRound && OrdinaryOutcome == "malformed"
                ? "{invalid"
                : JsonSerializer.Serialize(new { path = $"src/round-{(round == OrdinaryRound && OrdinaryOutcome == "duplicate" ? 0 : round)}.cs" });
            var stream = round < ToolRounds
                ? ReasoningReplayFixture.Stream(_codex, round, _tool, arguments, reasoning: round != OrdinaryRound, openRouter: OpenRouter, orphanedArguments: round == OrdinaryRound && OrdinaryOutcome == "orphaned")
                : ReasoningReplayFixture.Final(_codex, OpenRouter);
            stream = stream.Replace("reasoning_content", ReasoningAlias ? "reasoning" : "reasoning_content", StringComparison.Ordinal);
            if (ExceedCapacity)
            {
                stream = OpenRouter
                    ? stream.Replace("opaque-0-state", new string('r', 16000), StringComparison.Ordinal)
                    : _codex
                    ? stream.Replace("\"output_tokens\":40", "\"output_tokens\":4000", StringComparison.Ordinal)
                    : stream.Replace("private-0-", new string('r', 16000), StringComparison.Ordinal);
            }

            return new(HttpStatusCode.OK) { Content = ReasoningReplayFixture.FragmentedContent(stream) };
        }
    }
}
