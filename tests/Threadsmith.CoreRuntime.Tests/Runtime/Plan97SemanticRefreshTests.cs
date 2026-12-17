namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Cli;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Commands;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Sessions;
using Xunit;

/// <summary>Verifies semantic-refresh command parity and serialized TUI lifecycle projection.</summary>
public static class Plan97SemanticRefreshTests
{
    /// <summary>Admission progress is presented before an awaited request obtains its run identity.</summary>
    [Fact]
    public static async Task SubmitDisplaysProgressBeforeAdmissionCompletes()
    {
        var dispatcher = new RecordingDispatcher(SessionId.New(), CreateResult(SemanticRefreshReason.Manual));
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new InteractionController(
            new InteractionPresenter(dispatcher, new InMemoryProjectionStore()),
            async (label, operation, token) =>
        {
            Assert.Contains("Preparing request", label, StringComparison.Ordinal);
            presented.TrySetResult();
            await operation(token).WaitAsync(token);
        });
        await controller.OpenAsync("refresh-test", TestContext.Current.CancellationToken);
        var submission = controller.SubmitAsync("review", TestContext.Current.CancellationToken);
        await presented.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(submission.IsCompleted);
        Assert.Null(controller.ActiveRunId);

        // Release admission only after observing progress without an active run identity.
        var run = RunId.New();
        dispatcher.Submission.SetResult(run);
        Assert.Equal(run, await submission);
        Assert.Equal(run, controller.ActiveRunId);
    }

    /// <summary>The TUI controller forces refresh through the host command boundary without submitting a request.</summary>
    [Fact]
    public static async Task InteractionController_ForceSemanticRefresh_DispatchesLocalCommand()
    {
        var sessionId = SessionId.New();
        var expected = CreateResult(SemanticRefreshReason.Manual);
        var dispatcher = new RecordingDispatcher(sessionId, expected);
        var controller = new InteractionController(
            new InteractionPresenter(dispatcher, new InMemoryProjectionStore()));
        _ = await controller.OpenAsync("refresh-test");

        var actual = await controller.ForceSemanticRefreshAsync();

        Assert.Equal(expected, actual);
        var command = Assert.IsType<ForceSemanticRefreshCommand>(dispatcher.Commands[^1]);
        Assert.Equal(sessionId, command.SessionId);
        Assert.DoesNotContain(dispatcher.Commands, item => item is SubmitRequestCommand);
    }

    /// <summary>The headless surface exposes the same force-refresh command and structured result.</summary>
    [Fact]
    public static async Task HeadlessShell_ForceSemanticRefresh_DispatchesSharedCommand()
    {
        var sessionId = SessionId.New();
        var expected = CreateResult(SemanticRefreshReason.Manual);
        var dispatcher = new RecordingDispatcher(sessionId, expected);
        var shell = new HeadlessShell(
            dispatcher,
            new InMemoryProjectionStore(),
            TextWriter.Null);

        var actual = await shell.ForceSemanticRefreshAsync(sessionId);

        Assert.Equal(expected, actual);
        var command = Assert.IsType<ForceSemanticRefreshCommand>(Assert.Single(dispatcher.Commands));
        Assert.Equal(sessionId, command.SessionId);
    }

    /// <summary>Interactive and headless recovery share the explicit command boundary.</summary>
    [Fact]
    public static async Task RecoveryAdaptersDispatchSharedCommandWithoutModelRun()
    {
        // Arrange the controller and headless adapters over one recording boundary.
        var token = TestContext.Current.CancellationToken;
        var sessionId = SessionId.New();
        var dispatcher = new RecordingDispatcher(sessionId, CreateResult(SemanticRefreshReason.Manual));
        var controller = new InteractionController(new InteractionPresenter(dispatcher, new InMemoryProjectionStore()));
        await controller.OpenAsync("recovery-test", token);
        var shell = new HeadlessShell(dispatcher, new InMemoryProjectionStore(), TextWriter.Null);

        // Act through both public surfaces.
        Assert.Same(dispatcher.Recovery, await controller.RecoverValidationBaselineAsync(token));
        Assert.Same(dispatcher.Recovery, await shell.RecoverValidationBaselineAsync(sessionId, token));

        // Assert command parity, token propagation, and no model-run ownership.
        Assert.Equal(2, dispatcher.Commands.OfType<RecoverValidationBaselineCommand>().Count());
        Assert.All(dispatcher.Commands.OfType<RecoverValidationBaselineCommand>(), command => Assert.Equal(sessionId, command.SessionId));
        Assert.Equal(token, dispatcher.LastToken);
        Assert.Null(controller.ActiveRunId);
        Assert.DoesNotContain(dispatcher.Commands, command => command is SubmitRequestCommand);
    }

    /// <summary>Only an explicit Yes accepts a new diagnostic checkpoint.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(null, false)]
    [InlineData(1, true)]
    public static async Task RecoveryRequiresExplicitYes(int? choice, bool dispatchExpected)
    {
        // Arrange a real coordinator input loop without filesystem or model work.
        await using var events = new DomainEventStream();
        var dispatcher = new RecordingDispatcher(SessionId.New(), CreateResult(SemanticRefreshReason.Manual));
        var surface = new RecoverySurface("/validation_recover", choice);
        var coordinator = new InteractionCoordinator(new InteractionPresenter(dispatcher, new InMemoryProjectionStore()), events, surface);

        // Act until the scripted quit command completes the input loop.
        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert default-No ordering and a warning before any selection.
        var selection = Assert.Single(surface.Selections);
        Assert.Equal(["No", "Yes"], selection.Options.Select(option => option.Label));
        Assert.Contains("accepts current compiler and analyzer diagnostics", surface.OutputAtSelection, StringComparison.Ordinal);
        Assert.Contains("does not validate earlier edits", surface.OutputAtSelection, StringComparison.Ordinal);
        Assert.Contains("build or test results", surface.OutputAtSelection, StringComparison.Ordinal);
        Assert.Equal(dispatchExpected ? 1 : 0, dispatcher.Commands.OfType<RecoverValidationBaselineCommand>().Count());
        Assert.DoesNotContain(dispatcher.Commands, command => command is SubmitRequestCommand or ForceSemanticRefreshCommand);
        if (dispatchExpected)
        {
            Assert.Contains(dispatcher.Recovery.Detail, surface.Output, StringComparison.Ordinal);
            Assert.Contains("CS9999", surface.Output, StringComparison.Ordinal);
            Assert.Contains("checkpoint warning", surface.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("Consolidated Edit Feedback", surface.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("recorded as applied", surface.Output, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("recovery cancelled", surface.Output, StringComparison.Ordinal);
        }
    }

    /// <summary>Unsupported arguments cannot bypass recovery confirmation.</summary>
    [Fact]
    public static async Task RecoveryRejectsArgumentsBeforeConfirmation()
    {
        // Arrange a recognized command with an unsupported argument.
        await using var events = new DomainEventStream();
        var dispatcher = new RecordingDispatcher(SessionId.New(), CreateResult(SemanticRefreshReason.Manual));
        var surface = new RecoverySurface("/validation_recover yes", 1);
        var coordinator = new InteractionCoordinator(new InteractionPresenter(dispatcher, new InMemoryProjectionStore()), events, surface);

        // Act through the catalog-backed parser and local command loop.
        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert no confirmation, recovery, or model request was admitted.
        Assert.True(InteractiveCommandCatalog.TryGet("/validation_recover", out var descriptor));
        Assert.Equal("/validation_recover", descriptor?.Usage);
        Assert.Empty(surface.Selections);
        Assert.DoesNotContain(dispatcher.Commands, command => command is RecoverValidationBaselineCommand or SubmitRequestCommand);
        Assert.Contains("/validation_recover", surface.Output, StringComparison.Ordinal);
    }

    /// <summary>Incomplete recovery reports current findings without claiming acceptance.</summary>
    [Fact]
    public static async Task RecoveryReportsFailedAcceptanceWithFreshDiagnostics()
    {
        // Arrange a failed checkpoint that still supplies current diagnostic evidence.
        await using var events = new DomainEventStream();
        var dispatcher = new RecordingDispatcher(SessionId.New(), CreateResult(SemanticRefreshReason.Manual));
        dispatcher.Recovery = dispatcher.Recovery with { Established = false, Detail = "Baseline not established: incomplete coverage." };
        var surface = new RecoverySurface("/validation_recover", 1);
        var coordinator = new InteractionCoordinator(new InteractionPresenter(dispatcher, new InMemoryProjectionStore()), events, surface);

        // Act through explicit confirmation.
        await coordinator.RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert failure is separate from the fresh diagnostics and earlier edit validation.
        Assert.Single(dispatcher.Commands.OfType<RecoverValidationBaselineCommand>());
        Assert.Contains(dispatcher.Recovery.Detail, surface.Output, StringComparison.Ordinal);
        Assert.Contains("not established", surface.Output, StringComparison.Ordinal);
        Assert.Contains("CS9999", surface.Output, StringComparison.Ordinal);
        Assert.Contains("does not validate earlier edits", surface.Output, StringComparison.Ordinal);
    }

    private static SemanticRefreshResult CreateResult(SemanticRefreshReason reason)
    {
        return new SemanticRefreshResult(
            SemanticRefreshId.New(),
            WorkspaceId.New(),
            reason,
            SemanticRefreshMode.Full,
            ChangedFileCount: 0,
            DirtyVersion: 1,
            AppliedVersion: 1,
            SemanticConfidenceLevel.FullSemantic,
            TimeSpan.FromMilliseconds(12),
            WasRefreshed: true);
    }

    private sealed class RecoverySurface : IInteractionSurface
    {
        private readonly Queue<string> _inputs;
        private readonly int? _choice;
        private readonly List<PresentationBatch> _batches = [];

        public RecoverySurface(string command, int? choice)
        {
            _inputs = new Queue<string>([command, "/quit"]);
            _choice = choice;
        }

        public InteractionSurfaceCapabilities Capabilities { get; } = new();

        public List<InteractionSelectionRequest> Selections { get; } = [];

        public string OutputAtSelection { get; private set; } = string.Empty;

        public string Output => string.Concat(_batches.SelectMany(batch => batch.Items)
            .OfType<PresentationTextItem>().SelectMany(item => item.Segments).Select(segment => segment.Text));

        public Task<InteractionInput> ReadComposerAsync(ComposerRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new InteractionInput(true, _inputs.Dequeue(), CancellationToken.None));
        }

        public Task<InteractionSelectionResult> SelectAsync(InteractionSelectionRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Selections.Add(request);
            OutputAtSelection = Output;
            return Task.FromResult(_choice is { } index
                ? new InteractionSelectionResult(request.Options[index].Id)
                : new InteractionSelectionResult(null, IsCancelled: true));
        }

        public Task PresentAsync(PresentationBatch batch, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _batches.Add(batch);
            return Task.CompletedTask;
        }

        public Task PresentSessionStatusAsync(SessionStatusSnapshot status, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task PresentActivityUntilAsync(InteractionActivity activity, Task operation, CancellationToken cancellationToken = default) =>
            operation.WaitAsync(cancellationToken);
    }

    private sealed class RecordingDispatcher : ICommandDispatcher
    {
        private readonly SemanticRefreshResult _result;
        private readonly SessionId _sessionId;

        public RecordingDispatcher(SessionId sessionId, SemanticRefreshResult result)
        {
            _sessionId = sessionId;
            _result = result;
        }

        public List<object> Commands { get; } = [];

        public CancellationToken LastToken { get; private set; }

        public ValidationBaselineRecoveryResult Recovery { get; set; } = new(
            true,
            new SourceEditAnalysis
            {
                EffectId = Guid.NewGuid(),
                ProjectsInScope = 1,
                ProjectsAnalyzed = 1,
                CurrentWarnings = 1,
                Diagnostics =
                [
                    new SourceEditDiagnostic("CS9999", "checkpoint warning", "Example.cs", 1, "Example", "net11.0", "unknown")
                    {
                        Severity = DiagnosticSeverity.Warning,
                    },
                ],
            },
            "Current diagnostics accepted as a new baseline.");

        public TaskCompletionSource<RunId> Submission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<TResponse> DispatchAsync<TResponse>(
            ICommand<TResponse> command,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(command);
            LastToken = cancellationToken;
            if (command is SubmitRequestCommand)
            {
                return (TResponse)(object)await Submission.Task.WaitAsync(cancellationToken);
            }

            object response = command switch
            {
                CreateSessionCommand => _sessionId,
                ForceSemanticRefreshCommand => _result,
                RecoverValidationBaselineCommand => Recovery,
                _ => throw new InvalidOperationException($"Unexpected command {command.GetType().Name}."),
            };
            return (TResponse)response;
        }
    }
}
