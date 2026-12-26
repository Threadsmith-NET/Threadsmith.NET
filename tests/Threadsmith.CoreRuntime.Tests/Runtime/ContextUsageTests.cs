namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Diagnostics;
using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Runs;
using Threadsmith.Interaction.Sessions;
using Threadsmith.Interaction.Themes;
using Threadsmith.Models;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Hosting;
using TUIKit.Input;
using TUIKit.Terminal;
using Xunit;

/// <summary>Checks additive accounting, shared query ownership and native presentation input.</summary>
[Collection("TUIKit terminal")]
public static class ContextUsageTests
{
    /// <summary>Summary dispatch is accounted separately without replacing the prepared MAIN map.</summary>
    [Fact]
    public static void SummaryPreparationPreservesOrdinaryUsageComparison()
    {
        // Capture an actual prepared ordinary request and its matching report.
        var usage = new SessionUsageProjection();
        var session = SessionId.New();
        var id = new ModelRequestUsageId(RunId.New(), "conversation", 1, Guid.NewGuid());
        var ordinary = usage.ObservePreparedRequest(session, id, Request(id.RunId), 16000);
        ordinary.SubmissionObserver?.Invoke();
        usage.Observe(session, id, new ModelUsage(40, 1));

        // A later auxiliary request in the same run and round has independent accounting.
        var summary = id with { Stage = "active-turn-compaction", InvocationId = Guid.NewGuid() };
        var auxiliary = usage.ObservePreparedRequest(session, summary, Request(id.RunId), 8000);
        auxiliary.SubmissionObserver?.Invoke();
        usage.Observe(session, summary, new ModelUsage(30, 2));

        // The map remains ordinary even though the cumulative total includes both.
        var snapshot = Assert.IsType<ContextUsageSnapshot>(usage.GetRequestStatus(session)?.ContextUsage);
        Assert.Equal(id.InvocationId, snapshot.InvocationId);
        Assert.Equal(40, snapshot.ObservedInputTokens);
        Assert.Equal(70, usage.GetSnapshot(session).InputTokens);
    }

    /// <summary>Both native layouts keep the provider report beside the admission estimate.</summary>
    [Theory]
    [InlineData(140, 40)]
    [InlineData(80, 16)]
    public static void NativeModalShowsInputComparisonInFullAndCompactLayouts(int width, int height)
    {
        // Arrange fixed metadata and an in-memory viewport, without terminal input or clocks.
        var snapshot = new ContextUsageSnapshot
        {
            RunId = RunId.New(),
            InvocationId = Guid.NewGuid(),
            Stage = "conversation",
            CapturedAt = DateTimeOffset.UnixEpoch,
            InputTokens = 100,
            ContextWindow = 1000,
            ObservedInputTokens = 40,
            HasUsageObservation = true,
            EstimationBasis = "Test estimate.",
            Components = [new("input", "Conversation", "User", "Messages", 100)],
        };
        var modal = new ContextUsageModal(snapshot, _ => CellStyle.Default, () => { }, () => { });
        var buffer = new CellBuffer(width, height);

        // Act through the native presentation path.
        modal.Render(new BufferSurface(buffer));
        var text = Read(buffer);

        // Assert the comparison remains visible when graph space is not available.
        Assert.Contains("Estimated input 100", text, StringComparison.Ordinal);
        Assert.Contains("Provider-reported input: 40 tokens", text, StringComparison.Ordinal);
        Assert.Contains("Estimate - reported:", text, StringComparison.Ordinal);
    }

    /// <summary>Eviction releases detailed metadata while preserving numeric status and accounting ownership.</summary>
    [Fact]
    public static void RequestDetailRetentionIsBoundedWithoutErasingUsageStatus()
    {
        // Arrange more sessions than the detail retention limit.
        var usage = new SessionUsageProjection(maximumContextSnapshots: 2);
        var sessions = Enumerable.Range(0, 3).Select(_ => SessionId.New()).ToArray();

        // Act by preparing one request per session.
        foreach (var session in sessions)
        {
            var run = RunId.New();
            usage.ObservePreparedRequest(session, new ModelRequestUsageId(run, "conversation", 0, Guid.NewGuid()), Request(run), 10000);
        }

        // Assert that eviction removes detail but retains numeric status.
        Assert.Null(usage.GetRequestStatus(sessions[0])?.ContextUsage);
        Assert.NotNull(usage.GetRequestStatus(sessions[0])?.ContextTokens);
        Assert.All(sessions.Skip(1), session => Assert.NotNull(usage.GetRequestStatus(session)?.ContextUsage));
    }

    /// <summary>Occurrence and source attribution cannot change existing estimates or message serialization.</summary>
    [Fact]
    public static void EstimatesPreserveRepeatedOccurrencesAndAdditiveSourcesWithoutSerializingProvenance()
    {
        // Arrange repeated message content with separate source ranges and tool sizes.
        var message = new ModelMessage
        {
            Role = ModelMessageRole.Developer,
            SectionId = "repository-instructions",
            Content = [new ModelContentPart { Content = "aaaaabbbbbbb" }],
            Sources = [new("Repository instructions", "AGENTS.md", 0, 5), new("Appended prompts", "append.md", 5, 7)],
        };
        var tools = new[]
        {
            new ModelToolDefinition { Name = "small", Description = "small", ArgumentsJsonSchema = "{}" },
            new ModelToolDefinition { Name = "large", Description = new string('x', 1000), ArgumentsJsonSchema = "{}" },
        };

        // Act with and without source attribution.
        var estimate = ModelWireEstimator.Estimate([message, message], tools, ToolTransportMode.Native, 1, 100);
        var plain = ModelWireEstimator.Estimate([message with { Sources = [] }, message with { Sources = [] }], tools, ToolTransportMode.Native, 1, 100);

        // Assert unchanged estimates and additive component totals.
        Assert.Equal(plain.WireInputTokens, estimate.WireInputTokens);
        Assert.Equal(JsonSerializer.Serialize(message with { Sources = [] }), JsonSerializer.Serialize(message));
        Assert.Equal(estimate.WireInputTokens, estimate.Components.Sum(item => item.Tokens));
        var messageComponents = estimate.Components.Where(item => item.Container == "Messages").ToArray();
        Assert.NotEqual(messageComponents[0].Id, messageComponents[1].Id);
        Assert.All(messageComponents, item => Assert.Equal(item.Tokens, item.Children.Sum(child => child.Tokens)));
        Assert.All(estimate.Components.TakeWhile(item => item.Container != "Messages"), item => Assert.Equal("Native tools", item.Container));
        Assert.True(estimate.Components.Single(item => item.Label == "large").Tokens > estimate.Components.Single(item => item.Label == "small").Tokens);

        // Check category totals and percentage formatting separately.
        var categories = ContextUsageFormatter.Categories(Snapshot(estimate));
        Assert.Equal(estimate.WireInputTokens, categories.Sum(item => item.Tokens));
        Assert.Equal(2, categories.Single(item => item.Category == "Appended prompts").Tokens);
        Assert.Equal("<0.1%", ContextUsageFormatter.Percent(1, long.MaxValue));
        Assert.Equal("100.0%", ContextUsageFormatter.Percent(long.MaxValue, long.MaxValue));
        Assert.Equal("?%", ContextUsageFormatter.Percent(0, 0));
    }

    /// <summary>Both user entry points use the same query and cannot assemble new context.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task TypedAndGestureCommandsUseSameReadOnlySnapshotQuery(bool gesture)
    {
        // Arrange a captured request and an assembler that permits inspection only.
        var usage = new SessionUsageProjection();
        var assembler = new InspectionOnlyAssembler();
        var dispatcher = new InspectionDispatcher(new ConversationContextApplication(assembler, usage));
        var run = RunId.New();
        var request = Request(run);
        var identity = new ModelRequestUsageId(run, "conversation", 2, Guid.NewGuid());
        var observed = usage.ObservePreparedRequest(dispatcher.SessionId, identity, request, 16000);
        var prepared = usage.GetRequestStatus(dispatcher.SessionId)?.ContextUsage;
        Assert.NotNull(prepared);
        Assert.False(prepared.DispatchStarted);

        // Advance dispatch state without mutating the previously captured request snapshot.
        observed.SubmissionObserver?.Invoke();
        var submitted = usage.GetRequestStatus(dispatcher.SessionId)?.ContextUsage;
        Assert.NotNull(submitted);
        Assert.True(submitted.DispatchStarted);
        Assert.False(prepared.DispatchStarted);

        // Child preparation must not replace the session's submitted conversation snapshot.
        var child = RunId.New();
        usage.RegisterChild(dispatcher.SessionId, child);
        usage.ObservePreparedRequest(dispatcher.SessionId, identity with { RunId = child, InvocationId = Guid.NewGuid() }, Request(child), 8000);
        Assert.Same(submitted, usage.GetRequestStatus(dispatcher.SessionId)?.ContextUsage);

        // Act through the shared interaction coordinator.
        var surface = new RecordingSurface(gesture);
        await using var events = new DomainEventStream();
        var coordinator = new InteractionCoordinator(new InteractionPresenter(dispatcher, new InMemoryProjectionStore()), events, surface, sessionUsage: usage);
        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TestContext.Current.CancellationToken);

        // Assert that both entry points inspect the existing snapshot only.
        Assert.Same(submitted, Assert.Single(surface.Snapshots));
        Assert.Equal(1, dispatcher.Queries);
        Assert.Equal(run, Assert.Single(assembler.Reads));
        Assert.Equal(submitted.InputTokens, usage.GetRequestStatus(dispatcher.SessionId)?.ContextTokens);

        // Restore counters without restoring transient request detail.
        usage.Restore(dispatcher.SessionId, new SessionDurableUsage(0, 0, false, false, false));
        Assert.Null(usage.GetRequestStatus(dispatcher.SessionId));
    }

    /// <summary>Large conversations retain final-row navigation and bounded rendering after resize.</summary>
    [Fact]
    public static void NativeModalHandlesLargeInventoryWithoutFullListRendering()
    {
        // Arrange a large inventory with terminal controls in display labels.
        var components = Enumerable.Range(0, 1000)
            .Select(index => new ContextUsageComponent($"message:{index}", "Conversation", $"User {index} 中文 é\u001b[2J", "Messages", 10L + index))
            .Concat(Enumerable.Range(0, 200)
                .Select(index => new ContextUsageComponent($"tool:{index}", "Tools", $"tool:{index}", "Native tools", 20L + index)))
            .ToArray();
        var snapshot = Snapshot(new ModelWireEstimate
        {
            WireInputTokens = (int)components.Sum(item => item.Tokens),
            Components = components,
        });

        // Act through navigation and resize while recording allocations.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var modal = new ContextUsageModal(snapshot, _ => CellStyle.Default, () => { }, () => { });
        var buffer = new CellBuffer(80, 24);
        modal.Render(new BufferSurface(buffer));
        modal.HandleKey(new KeyEvent(KeyCode.End, 0, KeyModifiers.None));
        modal.Render(new BufferSurface(buffer));
        Assert.Contains("tool:199 · 219 tokens", Read(buffer), StringComparison.Ordinal);
        buffer.Resize(160, 50);
        modal.Render(new BufferSurface(buffer));
        var rendered = Read(buffer);
        Assert.Contains("tool:199 · 219 tokens", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', rendered);

        // Assert bounded rendering allocation after the final row remains visible.
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"1,200 entries: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {allocated:N0} allocated bytes.");
        Assert.True(allocated < 10_000_000, $"Unexpected full-inventory rendering allocation: {allocated:N0}");
    }

    /// <summary>A deterministically synthesized double click reaches host input actions without consuming drafts or requesting steering.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task SynthesizedMouseRouteRequestsMapAndPreservesDraft(bool active)
    {
        // Arrange an observed terminal with test-owned cancellation.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var backend = new ObservedBackend(120, 35);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], timeout.Cancel, backend);
        await surface.RunAsync(
            async token =>
        {
            // Arrange a draft in either composer or active-run input mode.
            var read = surface.ReadComposerAsync(new ComposerRequest("MAIN > "), token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.FeedInput("draft");
            _ = await backend.WaitForOutputAsync("draft", token);
            IActiveRunInputLease? lease = null;

            // Transfer the submitted draft to active-run input when requested.
            if (active)
            {
                backend.FeedInput("\r");
                Assert.Equal("draft", (await read).Text);
                lease = surface.BeginActiveRunInput(new FakeTimeProvider());
            }

            // Act by routing a deterministic double click through native input.
            var clicks = new ClickSynthesizer();
            _ = clicks.RegisterPress(MouseButton.Left, 117, 3, 0);
            var clickCount = clicks.RegisterPress(MouseButton.Left, 117, 3, 1);
            var application = (TuiApplication)typeof(TuiKitSurface).GetField("_app", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
            var route = typeof(TuiKitSurface).GetMethod("RouteMouse", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Action<MouseEvent>>(surface);
            application.Post(() => route(new(MouseEventKind.Press, MouseButton.Left, 117, 3, KeyModifiers.None, clickCount)));

            // Assert that the current input owner receives the map request.
            if (lease is not null)
            {
                Assert.Equal(ActiveRunInputSignal.ContextMap, await lease.ReadAsync(token));
                await lease.DisposeAsync();
            }

            // Read the map request from the idle composer.
            else
            {
                Assert.Equal(InteractionInputKind.ContextMap, (await read).Kind);
            }

            // Dismiss the map while presentation continues, then recover any unsubmitted draft.
            var modal = surface.ShowContextUsageAsync(Snapshot(Request(RunId.New()).WireEstimate!), token);
            await surface.PresentAsync(new PresentationBatch([new PresentationTextItem([new("execution still flows\n", PresentationTextRole.Default)])]), token);
            backend.FeedInput("\u001b[27u");
            await modal;

            // Recover the unsubmitted draft for the idle composer.
            if (!active)
            {
                var draft = surface.ReadComposerAsync(new ComposerRequest("MAIN > "), token);
                await surface.PresentAsync(new PresentationBatch([]), token);
                backend.FeedInput("\r");
                Assert.Equal("draft", (await draft).Text);
            }
        },
            timeout.Token);
    }

    private static ModelStreamRequest Request(RunId run)
    {
        var messages = new[] { new ModelMessage { Role = ModelMessageRole.User, SectionId = "current-user", Content = [new ModelContentPart { Content = "hello" }] } };
        return new ModelStreamRequest { RunId = run, Input = "hello", Messages = messages, WireEstimate = ModelWireEstimator.Estimate(messages, [], ToolTransportMode.Native, 0, 100) };
    }

    private static ContextUsageSnapshot Snapshot(ModelWireEstimate estimate)
    {
        // Build presentation detail from the existing wire estimate.
        return new()
        {
            RunId = RunId.New(),
            InvocationId = Guid.NewGuid(),
            Stage = "conversation",
            CapturedAt = DateTimeOffset.UtcNow,
            InputTokens = estimate.WireInputTokens,
            ContextWindow = 1_000_000,
            OutputReserve = 100,
            StablePrefixTokens = estimate.Components.Take(estimate.StablePrefixComponentCount).Sum(item => item.Tokens),
            StablePrefixComponentCount = estimate.StablePrefixComponentCount,
            Components = estimate.Components,
            EstimationBasis = estimate.EstimationBasis,
        };
    }

    private static string Read(CellBuffer buffer)
    {
        return string.Join('\n', Enumerable.Range(0, buffer.Height).Select(y => string.Concat(Enumerable.Range(0, buffer.Width).Select(x => buffer.Get(x, y).Grapheme))));
    }

    private sealed class InspectionOnlyAssembler : IContextAssembler
    {
        public List<RunId> Reads { get; } = [];

        public Task<ContextAssemblyResult> AssembleAsync(ContextAssemblyRequest request, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Inspection must never assemble context.");
        }

        public void InvalidateInspections()
        {
            throw new InvalidOperationException("Inspection must not mutate context.");
        }

        public ContextInspectionProjection? GetInspection(RunId runId)
        {
            Reads.Add(runId);
            return null;
        }
    }

    private sealed class InspectionDispatcher : ICommandDispatcher
    {
        private readonly ConversationContextApplication _application;

        public InspectionDispatcher(ConversationContextApplication application)
        {
            _application = application;
        }

        public SessionId SessionId { get; } = SessionId.New();

        public int Queries { get; private set; }

        public async Task<TResponse> DispatchAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
        {
            // Route inspection commands to the read-only application query.
            if (command is GetContextInspectionCommand query)
            {
                Queries++;
                return (TResponse)(object)(await _application.HandleAsync(query, cancellationToken))!;
            }

            // Return the fixed session for the remaining setup command.
            Assert.IsType<CreateSessionCommand>(command);
            return (TResponse)(object)SessionId;
        }
    }

    private sealed class RecordingSurface : IInteractionSurface, IContextUsageSurface
    {
        private readonly bool _gesture;

        public RecordingSurface(bool gesture)
        {
            _gesture = gesture;
        }

        private int _reads;

        public List<ContextUsageSnapshot?> Snapshots { get; } = [];

        public InteractionSurfaceCapabilities Capabilities { get; } = new();

        public Task<InteractionInput> ReadComposerAsync(ComposerRequest request, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_reads++ > 0
            ? new InteractionInput(true, "/quit", cancellationToken)
            : new InteractionInput(true, _gesture ? string.Empty : "/context map", cancellationToken, _gesture ? InteractionInputKind.ContextMap : InteractionInputKind.Submission));
        }

        public Task ShowContextUsageAsync(ContextUsageSnapshot? snapshot, CancellationToken cancellationToken = default)
        {
            Snapshots.Add(snapshot);
            return Task.CompletedTask;
        }

        public Task<InteractionSelectionResult> SelectAsync(InteractionSelectionRequest request, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("No selector expected.");
        }

        public Task PresentAsync(PresentationBatch batch, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task PresentSessionStatusAsync(SessionStatusSnapshot status, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task PresentActivityUntilAsync(InteractionActivity activity, Task operation, CancellationToken cancellationToken = default)
        {
            return operation.WaitAsync(cancellationToken);
        }
    }
}
