namespace Threadsmith.CoreRuntime.Tests.ExecutionOrchestration;

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Models.Anthropic;
using Xunit;

public sealed partial class SessionConversationTests
{
    /// <summary>Ordinary and automatic-only recall preserve signed reasoning across two refreshes.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnthropicConceptContinuation_PreservesReplayAcrossRecallChanges(bool matches, bool automaticOnly)
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new MemoryReplayHandler { EmitSecondTool = true };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new MemoryReplayProvider(client);
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches, automaticOnly);
        var run = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Inspect the repository"), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(run), ct));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(provider.Requests[0].HistoryRewriteGeneration, provider.Requests[1].HistoryRewriteGeneration);
        Assert.Equal(provider.Requests[0].Messages, provider.Requests[1].Messages.Take(provider.Requests[0].Messages.Count));

        Assert.Equal(provider.Requests[1].HistoryRewriteGeneration, provider.Requests[2].HistoryRewriteGeneration);
        Assert.Equal(provider.Requests[1].Messages, provider.Requests[2].Messages.Take(provider.Requests[1].Messages.Count));
        Assert.Equal(3, provider.RetainedResponses.Count);

        // Inspect native signed reasoning separately from the host-owned history projections.
        for (var round = 1; round <= 2; round++)
        {
            var thinking = handler.Requests[round].GetProperty("messages").EnumerateArray()
                .SelectMany(message => message.GetProperty("content").EnumerateArray())
                .Where(block => block.GetProperty("type").GetString() == "thinking").ToArray();
            Assert.Equal(
                Enumerable.Range(1, round).Select(index => $"private-memory-{index}"),
                thinking.Select(block => block.GetProperty("thinking").GetString()));
            Assert.Equal(
                Enumerable.Range(1, round).Select(index => $"signature-{index}"),
                thinking.Select(block => block.GetProperty("signature").GetString()));
        }

        // Check tool-result correlation and concept evidence against the same continuation.
        var blocks = handler.Requests[1].GetProperty("messages").EnumerateArray()
            .SelectMany(message => message.GetProperty("content").EnumerateArray()).ToArray();
        var toolUse = Assert.Single(blocks, block => block.GetProperty("type").GetString() == "tool_use");
        var toolId = toolUse.GetProperty("id").GetString();
        Assert.Contains(blocks, block => block.GetProperty("type").GetString() == "tool_result"
            && block.GetProperty("tool_use_id").GetString() == toolId);
        var memory = Assert.IsType<ConceptMemory>(scenario.Memory);
        Assert.Equal(3, memory.Requests.Count);
        Assert.Equal(
            provider.Requests[1].Messages.Count(message => message.SectionId == "repository-memory"),
            provider.Requests[2].Messages.Count(message => message.SectionId == "repository-memory"));
        Assert.Contains(memory.Requests, request => request.Concepts.Contains("cancellation"));
        Assert.Contains(memory.Requests, request => request.IntentConcepts is { } snapshot
            && snapshot.Concepts.Contains("cancellation") && snapshot.RunId == request.UserTurnId
            && snapshot.Epoch == request.IntentEpoch && snapshot.RepositoryIdentity == request.RepositoryIdentity);
        Assert.Equal(matches, provider.Requests[1].Messages.Any(message => message.SectionId == "repository-memory"
            && message.GetModelVisibleContent().Contains(memory.Entry.Text, StringComparison.Ordinal)));
        Assert.Equal(automaticOnly && matches, provider.Requests[1].Messages.Any(message => message.SectionId == "repository-memory"
            && message.GetModelVisibleContent().Contains("<automatic_turn_memories untrusted=\"true\">", StringComparison.Ordinal)));
    }

    /// <summary>Later memory replacement/removal appends a current snapshot without changing prior replay prefixes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnthropicMemoryRevisionContinuation_PreservesEarlierSnapshotsAsHistory(bool remove)
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new MemoryReplayHandler { EmitSecondTool = true };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new MemoryReplayProvider(client);
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches: true);
        var memory = Assert.IsType<ConceptMemory>(scenario.Memory);
        var originalText = memory.Entry.Text;
        handler.BeforeSecondResponse = () =>
        {
            memory.Entry = memory.Entry with { Text = "Updated cancellation guidance.", Revision = 2 };
            memory.Matches = !remove;
        };
        var run = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Inspect the repository"), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(run), ct));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(provider.Requests[1].Messages, provider.Requests[2].Messages.Take(provider.Requests[1].Messages.Count));
        Assert.All(provider.Requests, request => Assert.Equal(provider.Requests[0].HistoryRewriteGeneration, request.HistoryRewriteGeneration));
        var snapshots = provider.Requests[2].Messages.Where(message => message.SectionId == "repository-memory").ToArray();
        Assert.Equal(2, snapshots.Length);
        Assert.Contains(originalText, snapshots[0].GetModelVisibleContent(), StringComparison.Ordinal);
        Assert.DoesNotContain(originalText, snapshots[1].GetModelVisibleContent(), StringComparison.Ordinal);
        Assert.Equal(!remove, snapshots[1].GetModelVisibleContent().Contains(memory.Entry.Text, StringComparison.Ordinal));
        Assert.All(memory.Requests, request => Assert.Empty(request.RetainedMemories));
        Assert.Equal(6, memory.RevisionReads);
        Assert.Equal(0, memory.SnapshotReads);
    }

    /// <summary>Concepts and admitted ordinary or automatic memory reset for the next request.</summary>
    [Theory]
    [InlineData(SituationalConceptFilterMode.Off, true, false)]
    [InlineData(SituationalConceptFilterMode.Shadow, true, false)]
    [InlineData(SituationalConceptFilterMode.Enforce, false, false)]
    [InlineData(SituationalConceptFilterMode.Off, true, true)]
    public async Task UserRuns_ResetConceptRecall(SituationalConceptFilterMode mode, bool expansion, bool automaticOnly)
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new MemoryReplayHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new MemoryReplayProvider(client);
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches: true, automaticOnly: automaticOnly);
        scenario.Memory.FilterMode = mode;
        scenario.Memory.ExpansionEnabled = expansion;
        var first = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Inspect cancellation"), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(first), ct));
        var memory = Assert.IsType<ConceptMemory>(scenario.Memory);
        Assert.Equal(expansion, memory.Requests.Any(request => request.Concepts.Contains("cancellation")));
        Assert.Contains(memory.Requests, request => request.IntentConcepts is { } snapshot
            && snapshot.Concepts.Contains("cancellation") && snapshot.RunId == request.UserTurnId
            && snapshot.Epoch == request.IntentEpoch && snapshot.RepositoryIdentity == request.RepositoryIdentity);

        // Begin a fresh user run without carrying the prior turn's concept evidence.
        var count = memory.Requests.Count;
        var requestCount = provider.Requests.Count;
        var next = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Explain another topic"), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(next), ct));
        var subsequent = memory.Requests.Skip(count).ToArray();
        Assert.NotEmpty(subsequent);
        Assert.All(subsequent, request =>
        {
            Assert.Empty(request.Concepts);
            Assert.Empty(request.RetainedMemories);
            Assert.Empty(request.IntentConcepts?.Concepts ?? []);
        });
        Assert.All(provider.Requests.Skip(requestCount), request =>
            Assert.DoesNotContain(request.Messages, message => message.SectionId == "repository-memory"
                && message.GetModelVisibleContent().Contains(memory.Entry.Text, StringComparison.Ordinal)));
    }

    /// <summary>Shadow collects hints without introducing non-baseline retrieval or replay rewrites.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShadowWithoutDiscovery_PreservesFrozenContinuation(bool directRevisionAvailable)
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new MemoryReplayHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new MemoryReplayProvider(client);
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches: true);
        scenario.Memory.DirectRevisionAvailable = directRevisionAvailable;
        scenario.Memory.FilterMode = SituationalConceptFilterMode.Shadow;
        scenario.Memory.ExpansionEnabled = false;
        var run = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Inspect repository"), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(run), ct));
        Assert.Equal(2, provider.Requests.Count);
        Assert.Single(scenario.Memory.Requests);
        Assert.Equal(provider.Requests[0].Messages, provider.Requests[1].Messages.Take(provider.Requests[0].Messages.Count));
        Assert.Equal(provider.Requests[0].HistoryRewriteGeneration, provider.Requests[1].HistoryRewriteGeneration);
        Assert.Equal(4, scenario.Memory.RevisionReads);
        Assert.Equal(directRevisionAvailable ? 0 : 4, scenario.Memory.SnapshotReads);
    }

    /// <summary>The post-hook freshness boundary rebuilds stale memory before provider dispatch.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BeforeModelRequestMemoryMutation_RebuildsRequestBeforeDispatch(bool directRevisionAvailable)
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new MemoryReplayHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new MemoryReplayProvider(client);
        var hooks = new MemoryMutationHooks();
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches: true, hooks: hooks);
        scenario.Memory.DirectRevisionAvailable = directRevisionAvailable;
        var originalText = scenario.Memory.Entry.Text;
        const string updatedText = "Updated cancellation guidance from the before-request hook.";
        hooks.BeforeRequest = (invocation, _) =>
        {
            // Round one discovers the concept; round two has assembled the original memory.
            if (invocation == 2)
            {
                scenario.Memory.Entry = scenario.Memory.Entry with { Text = updatedText, Revision = 2 };
            }

            return Task.CompletedTask;
        };

        var run = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Inspect the repository"), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(run), ct));

        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(3, hooks.BeforeRequestCount);
        Assert.Equal(3, scenario.Memory.Requests.Count);
        Assert.Equal(6, scenario.Memory.RevisionReads);
        Assert.Equal(directRevisionAvailable ? 0 : 6, scenario.Memory.SnapshotReads);
        var currentSnapshot = provider.Requests[1].Messages.Last(message => message.SectionId == "repository-memory").GetModelVisibleContent();
        Assert.Contains(updatedText, currentSnapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(originalText, currentSnapshot, StringComparison.Ordinal);
    }

    /// <summary>Repreparing before dispatch updates the goal instructions and the profile used to read the final status.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(SessionGoalAction.Set)]
    [InlineData(SessionGoalAction.Cancel)]
    public async Task GoalRepreparedAfterHookUsesDispatchedProfile(SessionGoalAction? change)
    {
        var ct = TestContext.Current.CancellationToken;
        var preferred = ModelProfileId.New();
        var receiving = ModelProfileId.New();
        var preferences = new SessionModelPreferences(preferred, ReasoningLevel.None);
        var provider = new GoalStatusProvider(preferences);
        var hooks = new MemoryMutationHooks();
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches: true, hooks: hooks, preferences: preferences);
        const string initial = "Write the first greeting.";
        const string replacement = "Write a replacement greeting.";
        await scenario.Dispatcher.DispatchAsync(new SessionGoalCommand(scenario.SessionId, SessionGoalAction.Set, initial), ct);
        hooks.BeforeRequest = async (invocation, token) =>
        {
            if (invocation == 1)
            {
                preferences.SetReasoning(change == SessionGoalAction.Cancel ? ModelProfileId.New() : receiving, ReasoningLevel.None);
                scenario.Memory.Entry = scenario.Memory.Entry with { Revision = 2 };
                if (change is { } action)
                {
                    await scenario.Dispatcher.DispatchAsync(new SessionGoalCommand(scenario.SessionId, action, action == SessionGoalAction.Set ? replacement : null), token);
                }
            }
            else if (invocation == 2 && change == SessionGoalAction.Cancel)
            {
                preferences.SetReasoning(receiving, ReasoningLevel.None);
                scenario.Memory.Entry = scenario.Memory.Entry with { Revision = 3 };
            }
        };

        var run = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Write a greeting."), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(run), ct));
        var work = provider.Requests[0];
        Assert.Equal(receiving, work.ResolvedProfileId);
        if (change == SessionGoalAction.Cancel)
        {
            Assert.Single(provider.Requests);
            Assert.Single(work.Messages, message => message.SectionId == "session-goal-cleared");
            Assert.DoesNotContain(work.Messages, message => message.SectionId is "session-goal" or "session-goal-context");
        }
        else
        {
            var objective = Assert.Single(work.Messages, message => message.SectionId == "session-goal");
            Assert.Contains(change == SessionGoalAction.Set ? replacement : initial, objective.GetModelVisibleContent(), StringComparison.Ordinal);
            Assert.Single(work.Messages, message => message.SectionId == "session-goal-context");
            var status = Assert.Single(provider.Requests.Skip(1));
            Assert.Equal(receiving, status.ResolvedProfileId);
            Assert.Contains(status.Messages, message => message.SectionId == "goal-assessment");
        }
    }

    /// <summary>Changes the goal alone after request preparation and verifies what is actually dispatched.</summary>
    [Theory]
    [InlineData(SessionGoalAction.Set, "Write the replacement greeting.")]
    [InlineData(SessionGoalAction.Cancel, null)]
    public async Task GoalOnlyChangeInBeforeHookInvalidatesPreparedRequest(SessionGoalAction action, string? replacement)
    {
        const string original = "Write the original greeting.";
        var ct = TestContext.Current.CancellationToken;
        var preferences = new SessionModelPreferences(ModelProfileId.New(), ReasoningLevel.None);
        var provider = new GoalStatusProvider(preferences);
        var hooks = new MemoryMutationHooks();
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches: true, hooks: hooks, preferences: preferences);
        await scenario.Dispatcher.DispatchAsync(new SessionGoalCommand(scenario.SessionId, SessionGoalAction.Set, original), ct);
        hooks.BeforeRequest = async (invocation, token) =>
        {
            if (invocation == 1)
            {
                await scenario.Dispatcher.DispatchAsync(new SessionGoalCommand(scenario.SessionId, action, replacement), token);
            }
        };

        var run = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Write a greeting."), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(run), ct));
        var work = Assert.Single(provider.Requests, request => request.Messages.All(message => message.SectionId != "goal-assessment"));
        Assert.DoesNotContain(work.Messages, message => message.GetModelVisibleContent().Contains(original, StringComparison.Ordinal));
        if (replacement is null)
        {
            Assert.Single(provider.Requests);
            Assert.Single(work.Messages, message => message.SectionId == "session-goal-cleared");
        }
        else
        {
            var objective = Assert.Single(work.Messages, message => message.SectionId == "session-goal");
            Assert.Contains(replacement, objective.GetModelVisibleContent(), StringComparison.Ordinal);
        }
    }

    /// <summary>Revision lookup failure retains the established retrieval fallback without inventing a revision.</summary>
    [Fact]
    public async Task RevisionLookupFailureRetainsRetrievalFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new MemoryReplayHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new MemoryReplayProvider(client);
        await using var scenario = await ConversationScenario.CreateMemoryReplayAsync(provider, matches: true);
        scenario.Memory.RevisionFailure = new InvalidOperationException("Injected revision lookup failure.");
        var run = await scenario.Dispatcher.DispatchAsync(new SubmitRequestCommand(scenario.SessionId, "Inspect cancellation"), ct);
        Assert.True(await scenario.Dispatcher.DispatchAsync(new WaitForRunCommand(run), ct));
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(4, scenario.Memory.RevisionReads);
        Assert.Equal(0, scenario.Memory.SnapshotReads);
        Assert.Contains(provider.Requests[1].Messages, message => message.SectionId == "repository-memory"
            && message.GetModelVisibleContent().Contains(scenario.Memory.Entry.Text, StringComparison.Ordinal));
    }

    private sealed class MemoryMutationHooks : IHookCoordinator
    {
        public Func<int, CancellationToken, Task>? BeforeRequest { get; set; }

        public int BeforeRequestCount { get; private set; }

        public IReadOnlyList<HookHandlerDescriptor> Handlers => [];

        public HookHandlerDescriptor? GetHandler(HookHandlerId handlerId) => null;

        public bool SetEnabled(HookHandlerId handlerId, bool enabled) => false;

        public async Task<HookBoundaryDecision> InvokeAsync(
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
            if (point == HookPoint.BeforeModelRequest)
            {
                BeforeRequestCount++;
                if (BeforeRequest is { } beforeRequest)
                {
                    await beforeRequest(BeforeRequestCount, cancellationToken);
                }
            }

            return new HookBoundaryDecision(HookDecisionKind.Continue, [], []);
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
            throw new NotSupportedException();
        }
    }

    private sealed class ConceptMemory : IManagedRepositoryMemoryService, IHybridRepositoryMemoryRetriever, IRepositoryMemoryOptionsProvider
    {
        public bool DirectRevisionAvailable { get; set; } = true;

        public Exception? RevisionFailure { get; set; }

        public int RevisionReads { get; private set; }

        public int SnapshotReads { get; private set; }

        public SituationalConceptFilterMode FilterMode { get; set; }

        public bool ExpansionEnabled { get; set; } = true;

        public bool Matches { get; set; } = true;

        public bool AutomaticOnly { get; set; }

        public RepositoryMemoryEntry Entry { get; set; } = new()
        {
            Id = RepositoryMemoryId.New(),
            RepositoryIdentity = "test",
            Text = "Preserve iterator cancellation during subsequent edits.",
            ContentHash = "test",
            Revision = 1,
            Origin = RepositoryMemoryOrigin.Manual,
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };

        public List<RepositoryMemoryRetrievalRequest> Requests { get; } = [];

        public RepositoryMemoryOptions CaptureCurrent()
        {
            return new()
            {
                ConceptRecallEnabled = !AutomaticOnly && ExpansionEnabled,
                SituationalConceptFilterMode = FilterMode,
                AutomaticMemory = new()
                {
                    Enabled = AutomaticOnly,
                    Recall = new() { ConceptRecallEnabled = ExpansionEnabled },
                },
            };
        }

        public RepositoryMemoryOptions Capture(string repositoryIdentity)
        {
            return CaptureCurrent();
        }

        public Task<RepositoryMemoryRetrievalResult> RetrieveAsync(RepositoryMemoryRetrievalRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(new RepositoryMemoryRetrievalResult(Matches && request.Concepts.Contains("cancellation") ? [new(Entry, 1, null, null, null)] : [], [], Entry.Revision));
        }

        public Task<long?> GetRevisionAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RevisionReads++;
            return RevisionFailure is { } failure ? Task.FromException<long?>(failure)
                : Task.FromResult<long?>(DirectRevisionAvailable ? Entry.Revision : null);
        }

        public Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SnapshotReads++;
            return Task.FromResult(new RepositoryMemoryReadSnapshot(repositoryIdentity, Entry.Revision, Matches ? [Entry] : [], [], []));
        }

        public Task<RepositoryMemoryOperationResult> ExecuteAsync(RepositoryMemoryOperationRequest request, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<RepositoryMemoryId>> EnforceCapacityAsync(string repositoryIdentity, RepositoryMemoryOptions options, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<RepositoryMemoryId>>([]);
        }

        public Task RecordInclusionsAsync(string repositoryIdentity, RunId runId, IReadOnlyList<RepositoryMemoryInclusion> inclusions, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class GoalStatusProvider(SessionModelPreferences preferences) : IModelProvider, IModelRequestPreparationResolver
    {
        public List<ModelStreamRequest> Requests { get; } = [];

        public ModelStreamRequest Prepare(ModelStreamRequest request) =>
            request.Messages.Any(message => message.SectionId == "goal-assessment")
                ? request
                : request with { ResolvedProfileId = preferences.Capture().ProfileId };

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            await Task.CompletedTask;
            yield return new ModelChunk { Text = Requests.Count == 1 ? "Greeting delivered." : "STOP", FinishReason = ModelFinishReason.Stop };
        }
    }

    private sealed class MemoryReplayProvider : IModelProvider, IModelRequestPreparationResolver
    {
        private readonly IModelProvider _inner;
        private readonly ModelProfile _profile;
        private readonly ConfiguredModelDefinition _definition;

        public MemoryReplayProvider(HttpClient client)
        {
            _profile = new ModelProfile
            {
                Id = ModelProfileId.New(),
                Name = "memory replay fixture",
                Provider = "anthropic",
                ModelId = "claude-test",
                Endpoint = AnthropicProviderRegistration.MessagesEndpoint,
                ContextWindow = 200000,
                MaximumOutputTokens = 8192,
                RequestOutputTokenReserve = 4096,
                Capabilities = new ModelCapabilitySet { Streaming = true, ToolCalls = true },
                SupportedReasoningLevels = [ReasoningLevel.None],
                ReasoningCapability = new EffectiveReasoningCapability { SupportsReasoningOff = true },
                SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
                RetryPolicy = new ModelRetryPolicy { MaxAttempts = 1, Delay = TimeSpan.Zero },
            };

            // Bind compatibility metadata before activating the concrete test transport.
            var compatibility = new AnthropicModelCompatibility
            {
                ModelId = _profile.ModelId,
                SupportsStrictSchemas = true,
                SupportsReasoningOff = true,
                ThinkingMode = AnthropicThinkingMode.Disabled,
                Prices = new AnthropicModelPrices { InputPerMillionTokens = 2, CacheWritePerMillionTokens = 2.5m, CacheReadPerMillionTokens = 0.2m, OutputPerMillionTokens = 10 },
            };
            _definition = new ConfiguredModelDefinition
            {
                Profile = _profile,
                ProviderId = "memory-replay",
                Registration = new AnthropicProviderRegistration(),
                ProviderConfiguration = new AnthropicProviderConfiguration { Id = "memory-replay", Name = "fixture", Models = [] },
                ModelConfiguration = new AnthropicModelConfiguration { Id = _profile.Id, Name = _profile.Name, ModelId = _profile.ModelId, Compatibility = compatibility },
            };
            _inner = _definition.Registration.CreateProvider(new ModelProviderActivationContext
            {
                TimeProvider = new FakeTimeProvider(),
                HttpClient = client,
                Profile = _profile,
                ResolvedSecret = "test-key",
                ProviderConfiguration = _definition.ProviderConfiguration,
                ModelConfiguration = _definition.ModelConfiguration,
            });
        }

        public List<ModelStreamRequest> Requests { get; } = [];

        public List<ModelResponseReplayEnvelope> RetainedResponses { get; } = [];

        public ModelStreamRequest Prepare(ModelStreamRequest request)
        {
            return ModelRequestPreparation.Apply(
            _definition,
            request with { ResolvedProfileId = _profile.Id, ReasoningLevel = ReasoningLevel.None, ToolTransportMode = ToolTransportMode.Native, MaximumOutputTokens = 4096 });
        }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (request.TransientState is { HasResponses: true } state)
            {
                RetainedResponses.AddRange(state.Responses);
            }

            await foreach (var chunk in _inner.StreamAsync(request, cancellationToken))
            {
                yield return chunk;
            }
        }
    }

    private sealed class MemoryReplayHandler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        public bool EmitSecondTool { get; init; }

        public bool RepeatConcept { get; init; }

        public Action? BeforeSecondResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content ?? throw new InvalidOperationException("Missing request body.");
            using var document = JsonDocument.Parse(await content.ReadAsStringAsync(cancellationToken));
            Requests.Add(document.RootElement.Clone());
            if (Requests.Count == 2)
            {
                BeforeSecondResponse?.Invoke();
            }

            // Build a signed tool response for discovery rounds, otherwise emit terminal text.
            var toolResponse = Requests.Count == 1 || (EmitSecondTool && Requests.Count == 2);
            var stream = Event("message_start", new { type = "message_start", message = new { id = "memory-response", type = "message", role = "assistant", model = "claude-test", content = Array.Empty<object>(), usage = new { input_tokens = 100, output_tokens = 0 } } });
            if (toolResponse)
            {
                stream += Event("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = string.Empty, signature = string.Empty } });
                stream += Event("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = $"private-memory-{Requests.Count}" } });
                stream += Event("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = $"signature-{Requests.Count}" } });
                stream += Event("content_block_stop", new { type = "content_block_stop", index = 0 });
                var arguments = Requests.Count == 1 ? "{\"concepts\":[\"cancellation\"]}" : RepeatConcept ? "{\"path\":\".\",\"concepts\":[\"cancellation\"]}" : "{\"path\":\".\",\"concepts\":[\"logging\"]}";
                stream += Event("content_block_start", new { type = "content_block_start", index = 1, content_block = new { type = "tool_use", id = Requests.Count == 1 ? "wire-memory" : "wire-memory-2", name = "list_files", input = new { } } });
                stream += Event("content_block_delta", new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = arguments } });
            }
            else
            {
                stream += Event("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "Inspection complete." } });
            }

            // Close the active block and finish with matching terminal usage.
            stream += Event("content_block_stop", new { type = "content_block_stop", index = toolResponse ? 1 : 0 });
            stream += Event("message_delta", new { type = "message_delta", delta = new { stop_reason = toolResponse ? "tool_use" : "end_turn", stop_sequence = (string?)null }, usage = new { output_tokens = 25 } });
            stream += Event("message_stop", new { type = "message_stop" });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") };
        }

        private static string Event(string name, object value)
        {
            return "event: " + name + "\ndata: " + JsonSerializer.Serialize(value) + "\n\n";
        }
    }
}
