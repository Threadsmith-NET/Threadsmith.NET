namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Sessions;
using Xunit;

/// <summary>Verifies ordered steering confirmation output at model-text boundaries.</summary>
public static class SteeringPresentationTests
{
    /// <summary>Submitted steering starts after prior output with a separating blank line.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public static async Task SubmissionFollowsPriorOutputWithBlankLine(bool renderMarkdown, bool reasoning)
    {
        // Arrange: all boundaries are in memory; the surface acknowledges rendered status.
        await using var events = new DomainEventStream();
        var dispatcher = new SessionDispatcher();
        var surface = new SteeringSurface(events, dispatcher.SessionId, reasoning);
        var coordinator = new InteractionCoordinator(
            new InteractionPresenter(dispatcher, new InMemoryProjectionStore()),
            events,
            surface,
            displayOptions: new InteractionDisplayOptions { RenderMarkdown = renderMarkdown });

        // Act
        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var output = string.Concat(surface.Items.Select(item => item switch
        {
            PresentationTextItem text => string.Concat(text.Segments.Select(segment => segment.Text)),
            PresentationSourceItem source => source.SafeSource,
            PresentationMarkdownItem markdown => markdown.SafeSource,
            _ => string.Empty,
        })).ReplaceLineEndings("\n");
        var previous = output.IndexOf("Prior output.", StringComparison.Ordinal);
        var confirmation = output.IndexOf("Steering submitted; resuming the run.", StringComparison.Ordinal);
        Assert.True(previous >= 0 && confirmation > previous, output);
        Assert.Equal("\n\n", output[(confirmation - 2)..confirmation]);
        Assert.Single(
            surface.Items.OfType<PresentationTextItem>().SelectMany(item => item.Segments),
            segment => segment.Role == PresentationTextRole.Status
                && segment.Text == "\n\nSteering submitted; resuming the run.\n");
    }

    private sealed class SessionDispatcher : ICommandDispatcher
    {
        internal SessionId SessionId { get; } = SessionId.New();

        public Task<TResponse> DispatchAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
        {
            Assert.IsType<CreateSessionCommand>(command);
            return Task.FromResult((TResponse)(object)SessionId);
        }
    }

    private sealed class SteeringSurface : IInteractionSurface
    {
        private readonly DomainEventStream _events;
        private readonly SessionId _sessionId;
        private readonly bool _reasoning;
        private readonly TaskCompletionSource _submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        internal SteeringSurface(DomainEventStream events, SessionId sessionId, bool reasoning)
        {
            _events = events;
            _sessionId = sessionId;
            _reasoning = reasoning;
        }

        public InteractionSurfaceCapabilities Capabilities { get; } = new();

        internal List<PresentationItem> Items { get; } = [];

        public async Task<InteractionInput> ReadComposerAsync(ComposerRequest request, CancellationToken cancellationToken = default)
        {
            if (_reasoning && _reads++ == 0)
            {
                return new InteractionInput(true, "/thinking on", cancellationToken);
            }

            var now = DateTimeOffset.UtcNow;
            DomainEvent prior = _reasoning
                ? new ModelReasoningObserved(_sessionId, now, "Prior output.")
                : new ModelOutputObserved(_sessionId, now, "Prior output.");
            await _events.PublishAsync(prior, cancellationToken);
            await _events.PublishAsync(new RunSteeringSubmitted(_sessionId, now, RunId.New(), SteeringPauseId.New(), 1, true), cancellationToken);

            // Keep the coordinator alive until presentation acknowledges the steering confirmation.
            await _submitted.Task.WaitAsync(cancellationToken);
            return new InteractionInput(true, "/quit", cancellationToken);
        }

        public Task PresentAsync(PresentationBatch batch, CancellationToken cancellationToken = default)
        {
            Items.AddRange(batch.Items);
            if (batch.Items.OfType<PresentationTextItem>().SelectMany(item => item.Segments)
                .Any(segment => segment.Text.Contains("Steering submitted;", StringComparison.Ordinal)))
            {
                _submitted.TrySetResult();
            }

            return Task.CompletedTask;
        }

        public Task<InteractionSelectionResult> SelectAsync(InteractionSelectionRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No selection expected.");

        public Task PresentSessionStatusAsync(SessionStatusSnapshot status, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PresentActivityUntilAsync(InteractionActivity activity, Task operation, CancellationToken cancellationToken = default)
            => operation.WaitAsync(cancellationToken);
    }
}
