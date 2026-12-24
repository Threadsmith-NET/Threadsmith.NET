namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Sessions;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using Xunit;

/// <summary>Exercises resume commands through retained semantic rendering.</summary>
public static class SessionResumePresentationTests
{
    /// <summary>Direct, picker, and current-session resume replace the old output and follow the last exchange.</summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public static async Task Resume_replaces_output_with_chronological_messages_and_follows_tail(bool picker, bool current, bool renderMarkdown)
    {
        var token = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var dispatcher = new HistoryDispatcher(current);
        var surface = new HistorySurface(picker ? "/resume" : $"/resume {dispatcher.Target.Value:D}");
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new EmptyProjectionStore()),
            events,
            surface,
            displayOptions: new InteractionDisplayOptions(RenderMarkdown: renderMarkdown),
            sessionLifecycleAvailable: true);

        await coordinator.RunAsync(cancellationToken: token);

        Assert.Equal(1, surface.Replacements);
        Assert.DoesNotContain("previous output", surface.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Threadsmith.NET", surface.Output, StringComparison.Ordinal);
        Assert.Contains("You > first question", surface.Output, StringComparison.Ordinal);
        Assert.Contains("first answer", surface.Output, StringComparison.Ordinal);
        Assert.Contains("You > last question", surface.Output, StringComparison.Ordinal);
        Assert.Contains("last answer", surface.Output, StringComparison.Ordinal);
        Assert.Equal(!renderMarkdown, surface.Output.Contains("**last answer**", StringComparison.Ordinal));
        Assert.True(surface.Output.IndexOf("first question", StringComparison.Ordinal) < surface.Output.IndexOf("first answer", StringComparison.Ordinal));
        Assert.True(surface.Output.IndexOf("first answer", StringComparison.Ordinal) < surface.Output.IndexOf("last question", StringComparison.Ordinal));
        Assert.True(surface.View.AtBottom);
        Assert.Equal(0, surface.View.NewCount);
        Assert.Empty(surface.View.SelectedText());
        var query = Assert.IsType<GetConversationStateCommand>(dispatcher.HistoryQuery);
        Assert.True(query.IncludeBodies);
        Assert.NotNull(query.HistoryWindow);
        Assert.Equal(dispatcher.Target, query.SessionId);

        // Reflow the restored transcript and navigate it without resurrecting the replaced output.
        foreach (var width in new[] { 40, 100 })
        {
            var cells = new CellBuffer(width, 8);
            surface.View.Render(new BufferSurface(cells));
            Assert.Contains("last answer", TUIKit.Testing.Snapshot.ToText(cells), StringComparison.Ordinal);
            surface.View.HandleKey(KeyEvent.Special(KeyCode.Home));
            surface.View.Render(new BufferSurface(cells));
            Assert.DoesNotContain("previous output", surface.Output, StringComparison.Ordinal);
            surface.View.HandleKey(KeyEvent.Special(KeyCode.End));
        }
    }

    /// <summary>The first live status after resume starts one blank line below the archived answer.</summary>
    [Theory]
    [InlineData(true, true, "")]
    [InlineData(false, false, "\n")]
    [InlineData(true, true, "\r\n\r\n")]
    public static async Task Resume_separates_semantic_confidence_from_history(bool startup, bool renderMarkdown, string ending)
    {
        // Publish the status only after the restored transcript is on the surface.
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var dispatcher = new HistoryDispatcher(false) { LastAnswer = "last answer" + ending };
        var surface = new HistorySurface(startup ? "/quit" : $"/resume {dispatcher.Target.Value:D}", startup)
        {
            OnRestoredInput = token => events.PublishAsync(
                new SemanticConfidenceChanged(dispatcher.Target, DateTimeOffset.MaxValue, "PartialCompilation"), token),
        };
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new EmptyProjectionStore()),
            events,
            surface,
            showSessionStatus: false,
            sessionLifecycleAvailable: true,
            displayOptions: new InteractionDisplayOptions(RenderMarkdown: renderMarkdown),
            timeProvider: clock,
            startupSessionId: startup ? dispatcher.Target : null);

        // RunAsync joins the presentation drain before returning.
        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("last answer\n\nThreadsmith: Semantic confidence: PartialCompilation", surface.Output, StringComparison.Ordinal);
    }

    /// <summary>The resume picker shows a spaced preview and keeps model metadata in the full review.</summary>
    [Fact]
    public static async Task Resume_picker_separates_preview_from_model_details()
    {
        await using var events = new DomainEventStream();
        var model = new SessionModelSelectionRecord
        {
            ProviderId = "test-provider",
            ProfileId = new ModelProfileId(Guid.NewGuid()),
            ReasoningLevel = "High",
        };
        var dispatcher = new HistoryDispatcher(current: true) { PickerModel = model };
        var surface = new HistorySurface("/resume");
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new EmptyProjectionStore()),
            events,
            surface,
            sessionLifecycleAvailable: true);

        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        var selection = Assert.IsType<InteractionSelectionRequest>(surface.Selection);
        Assert.Equal("Resume session", selection.Title);
        Assert.True(selection.SpaceBetweenOptions);
        var option = Assert.Single(selection.Options);
        Assert.Equal(dispatcher.Target.Value.ToString("D"), option.Id);
        var rows = option.Label.Split('\n');
        Assert.Equal(2, rows.Length);
        Assert.StartsWith("Idle (current)", rows[0], StringComparison.Ordinal);
        Assert.Contains(option.Id, rows[0], StringComparison.Ordinal);
        Assert.Equal("Preview: Latest visible message", rows[1]);
        Assert.DoesNotContain(model.ProviderId, option.Label, StringComparison.Ordinal);
        Assert.Equal($"Model: test-provider/{model.ProfileId.Value:D} (high)", option.Details);
    }

    /// <summary>Rejected transitions leave the visible conversation available.</summary>
    [Fact]
    public static async Task Failed_resume_preserves_output()
    {
        var token = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var dispatcher = new HistoryDispatcher(false) { Fail = true };
        var surface = new HistorySurface($"/resume {dispatcher.Target.Value:D}");
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new EmptyProjectionStore()),
            events,
            surface,
            sessionLifecycleAvailable: true);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(cancellationToken: token));

        Assert.Equal(0, surface.Replacements);
        Assert.Contains("previous output", surface.Output, StringComparison.Ordinal);
        Assert.Equal("Session unavailable", failure.Message);
        Assert.Null(dispatcher.HistoryQuery);
    }

    /// <summary>Startup restores the same bounded transcript before reading input and creates no extra session.</summary>
    [Fact]
    public static async Task Startup_resume_restores_before_composer()
    {
        await using var events = new DomainEventStream();
        var dispatcher = new HistoryDispatcher(false);
        var surface = new HistorySurface("/quit", startup: true);
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new EmptyProjectionStore()),
            events,
            surface,
            sessionLifecycleAvailable: true,
            displayOptions: new InteractionDisplayOptions(RenderMarkdown: false),
            startupSessionId: dispatcher.Target);

        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, dispatcher.NewSessions);
        Assert.Equal(1, surface.Replacements);
        Assert.Contains("first question", surface.FirstComposerOutput, StringComparison.Ordinal);
        Assert.Contains("last answer", surface.FirstComposerOutput, StringComparison.Ordinal);
        Assert.Contains("Resumed session", surface.FirstComposerOutput, StringComparison.Ordinal);
        Assert.NotNull(dispatcher.HistoryQuery?.HistoryWindow);
        Assert.True(dispatcher.HistoryQuery?.IncludeBodies);
    }

    /// <summary>A missing startup session fails without creating a replacement or prompting for input.</summary>
    [Fact]
    public static async Task Startup_resume_failure_does_not_open_composer()
    {
        await using var events = new DomainEventStream();
        var dispatcher = new HistoryDispatcher(false) { Fail = true };
        var surface = new HistorySurface("/quit", startup: true);
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new EmptyProjectionStore()),
            events,
            surface,
            sessionLifecycleAvailable: true,
            startupSessionId: dispatcher.Target);

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, dispatcher.NewSessions);
        Assert.Null(surface.FirstComposerOutput);
        Assert.Null(dispatcher.HistoryQuery);
    }

    /// <summary>Both resume entry points continue through ordinary execution exactly once.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public static async Task Pending_goal_continues_once_after_restore_before_composer(bool startup, bool readOnly, bool blocked)
    {
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var dispatcher = new HistoryDispatcher(false) { PendingGoal = true, ReadOnly = readOnly, BlockAdmission = blocked, RunEvents = events };
        var surface = new HistorySurface(startup ? "/quit" : $"/resume {dispatcher.Target.Value:D}", startup);
        dispatcher.OnSubmit = submission =>
        {
            Assert.Equal(dispatcher.Target, submission.SessionId);
            Assert.Equal("continue", submission.Request);
            Assert.Equal(1, surface.Replacements);
            Assert.Equal(startup ? 0 : 1, surface.ComposerReads);
        };
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new EmptyProjectionStore()),
            events,
            surface,
            sessionLifecycleAvailable: true,
            timeProvider: clock,
            startupSessionId: startup ? dispatcher.Target : null);

        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(readOnly ? 0 : 1, dispatcher.Submissions);
        Assert.Equal(startup ? 1 : 2, surface.ComposerReads);
        if (!readOnly)
        {
            Assert.Contains("Continuing restored goal.", surface.Output, StringComparison.Ordinal);
            Assert.Contains(blocked ? "Admission blocked" : "resumed work finished", surface.Output, StringComparison.Ordinal);
        }
    }

    private sealed class HistoryDispatcher : ICommandDispatcher
    {
        private readonly SessionId _source = SessionId.New();
        private readonly RunId _run = RunId.New();

        internal HistoryDispatcher(bool current)
        {
            Target = current ? _source : SessionId.New();
        }

        internal bool PendingGoal { get; init; }

        internal bool BlockAdmission { get; init; }

        internal IDomainEventStream? RunEvents { get; init; }

        internal Action<SubmitRequestCommand>? OnSubmit { get; set; }

        internal int Submissions { get; private set; }

        internal SessionId Target { get; }

        internal int NewSessions { get; private set; }

        internal bool Empty { get; init; }

        internal bool Expired { get; init; }

        internal string LastAnswer { get; init; } = "**last answer**\n";

        internal bool Fail { get; init; }

        internal bool ReadOnly { get; init; }

        internal SessionModelSelectionRecord? PickerModel { get; init; }

        internal GetConversationStateCommand? HistoryQuery { get; private set; }

        public Task<TResponse> DispatchAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object result;
            switch (command)
            {
                case CreateNewSessionCommand:
                    NewSessions++;
                    result = new SessionTransitionResult { Kind = SessionTransitionKind.New, ActiveSession = Entry(_source) };
                    break;
                case ListResumableSessionsCommand:
                    result = new[] { Entry(Target) with { Preview = "Latest visible message", ModelSelection = PickerModel } };
                    break;
                case ResumeSessionCommand resume:
                    Assert.Equal(Target, resume.SessionId);
                    if (Fail)
                    {
                        throw new InvalidOperationException("Session unavailable");
                    }

                    result = new SessionTransitionResult
                    {
                        Kind = SessionTransitionKind.Resume,
                        ActiveSession = Entry(Target) with { IsWritable = !ReadOnly, State = ReadOnly ? SessionLifecycleState.Legacy : SessionLifecycleState.Active },
                    };
                    break;
                case SessionGoalCommand goal:
                    {
                        Assert.Equal(Target, goal.SessionId);
                        result = new SessionGoalResult(PendingGoal ? "unfinished goal" : null);
                        break;
                    }

                case SubmitRequestCommand submission:
                    {
                        Submissions++;
                        OnSubmit?.Invoke(submission);
                        if (BlockAdmission)
                        {
                            throw new InvalidOperationException("Admission blocked");
                        }

                        result = _run;
                        break;
                    }

                case WaitForRunCommand wait:
                    {
                        Assert.Equal(_run, wait.RunId);
                        return CompleteRunAsync<TResponse>(cancellationToken);
                    }

                case GetConversationStateCommand history:
                    HistoryQuery = history;
                    result = new ConversationStateSnapshot
                    {
                        SessionId = Target,
                        Messages = Empty ? [] :
                        [
                            Message(1, ConversationRole.User, "first question"),
                            Message(2, ConversationRole.Assistant, "## first answer\n" + string.Join('\n', Enumerable.Repeat("older line", 20))),
                            Message(3, ConversationRole.User, "last question"),
                            Message(4, ConversationRole.Assistant, Expired ? null : LastAnswer),
                        ],
                    };
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected command: {command.GetType().Name}");
            }

            return Task.FromResult((TResponse)result);
        }

        private async Task<TResponse> CompleteRunAsync<TResponse>(CancellationToken cancellationToken)
        {
            var events = RunEvents ?? throw new InvalidOperationException("Run events unavailable");
            await events.PublishAsync(new ModelOutputObserved(Target, DateTimeOffset.UnixEpoch, "resumed work finished"), cancellationToken);
            await events.PublishAsync(new RunCompleted(Target, DateTimeOffset.UnixEpoch, _run, true), cancellationToken);
            return (TResponse)(object)true;
        }

        private static SessionCatalogEntry Entry(SessionId sessionId)
        {
            return new SessionCatalogEntry
            {
                SessionId = sessionId,
                RepositoryIdentity = "repo",
                RepositoryDisplayName = "repo",
                CreatedAt = DateTimeOffset.UnixEpoch,
                UpdatedAt = DateTimeOffset.UnixEpoch,
                State = SessionLifecycleState.Idle,
            };
        }

        private ConversationMessage Message(long sequence, ConversationRole role, string? content)
        {
            return new ConversationMessage
            {
                Id = ConversationMessageId.New(),
                SessionId = Target,
                RunId = RunId.New(),
                Sequence = sequence,
                Role = role,
                Content = content,
                ContentHash = "hash",
                EstimatedTokens = 1,
                OccurredAt = DateTimeOffset.UnixEpoch,
            };
        }
    }

    private sealed class EmptyProjectionStore : IProjectionStore
    {
        public Task ApplyAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<TProjection?> GetAsync<TProjection>(ProjectionKey key, CancellationToken cancellationToken = default)
            where TProjection : class, IProjection => Task.FromResult<TProjection?>(null);
    }

    private sealed class HistorySurface : IInteractionSurface
    {
        private readonly Queue<string> _inputs;
        private readonly bool _startup;

        internal HistorySurface(string command, bool startup = false)
        {
            _startup = startup;
            _inputs = new(startup ? [command] : [command, "/quit"]);
        }

        public InteractionSurfaceCapabilities Capabilities { get; } = new();

        internal string? FirstComposerOutput { get; private set; }

        internal TranscriptView View { get; } = new();

        internal int ComposerReads { get; private set; }

        internal int Replacements { get; private set; }

        internal InteractionSelectionRequest? Selection { get; private set; }

        internal string Output => string.Join('\n', View.Lines);

        internal Func<CancellationToken, Task>? OnRestoredInput { get; init; }

        public async Task<InteractionInput> ReadComposerAsync(ComposerRequest request, CancellationToken cancellationToken = default)
        {
            // Capture the initial view before replacing the previous conversation.
            ComposerReads++;
            FirstComposerOutput ??= Output;
            if (!_startup && _inputs.Count == 2)
            {
                View.EchoInput("old > ", "previous output");
                View.Render(new BufferSurface(new CellBuffer(60, 8)));
                View.HandleKey(KeyEvent.Special(KeyCode.Home));
                View.HandleKey(KeyEvent.Char('a', KeyModifiers.Ctrl));
            }

            // Let late events arrive between history replacement and the next command.
            if (Replacements > 0 && OnRestoredInput is not null)
            {
                await OnRestoredInput(cancellationToken);
            }

            return new InteractionInput(true, _inputs.Dequeue(), cancellationToken);
        }

        public Task<InteractionSelectionResult> SelectAsync(InteractionSelectionRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Selection = request;
            return Task.FromResult(new InteractionSelectionResult(request.Options[0].Id, false));
        }

        public Task PresentAsync(PresentationBatch batch, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (batch.ReplaceOutput)
            {
                Replacements++;
            }

            View.Present(batch);
            return Task.CompletedTask;
        }

        public Task PresentSessionStatusAsync(SessionStatusSnapshot status, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task PresentActivityUntilAsync(InteractionActivity activity, Task operation, CancellationToken cancellationToken = default)
            => operation.WaitAsync(cancellationToken);
    }
}
