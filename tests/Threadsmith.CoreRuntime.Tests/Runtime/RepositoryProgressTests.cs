namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Cli;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Coordination;
using Xunit;

/// <summary>Progress owns the wait before repository and solution operations complete.</summary>
public static class RepositoryProgressTests
{
    /// <summary>Read trust, not project discovery, controls baseline capture for the destination session.</summary>
    [Theory]
    [InlineData(RepositoryTrustLevel.TrustedMutation, null)]
    [InlineData(RepositoryTrustLevel.TrustedRead, "Example.csproj")]
    [InlineData(RepositoryTrustLevel.UntrustedInspection, null)]
    public static async Task InteractiveOpenCapturesBaselineForTrustedWorkspace(RepositoryTrustLevel trust, string? candidate)
    {
        // Simulate switching repositories, where the destination owns a different session.
        var ct = TestContext.Current.CancellationToken;
        var handler = new GatedRepositoryHandler(candidate) { Destination = SessionId.New() };
        var dispatcher = new CommandDispatcher([handler]);
        var controller = new InteractionController(new InteractionPresenter(dispatcher, new InMemoryProjectionStore()));
        await controller.OpenAsync("source", ct);
        handler.OpenGate.SetResult();
        handler.SolutionGate.SetResult();

        // Neither a missing project nor a sole candidate should trigger the selector.
        var result = await controller.OpenRepositoryWorkflowAsync(
            "repo",
            _ => throw new InvalidOperationException("Unexpected trust prompt."),
            (_, _) => throw new InvalidOperationException("Unexpected solution prompt."),
            requestedTrust: trust,
            cancellationToken: ct);

        // A selected solution must precede capture; inspection must never start it.
        Assert.Equal(candidate, result.Solution?.SolutionPath);
        Assert.Equal(candidate is not null, handler.SolutionStarted);
        if (trust == RepositoryTrustLevel.UntrustedInspection)
        {
            Assert.Empty(handler.Baselines);
            return;
        }

        var baseline = Assert.Single(handler.Baselines);
        Assert.Equal(handler.Destination, baseline.SessionId);
        Assert.Equal(result.Repository?.WorkspaceId, baseline.WorkspaceId);
        Assert.Equal(candidate is not null, handler.SelectedAtCapture);
    }

    /// <summary>With no project, headless submission requires a baseline but not compiler readiness.</summary>
    [Fact]
    public static async Task HeadlessOpenWithoutProjectSubmitsAfterBaseline()
    {
        // A completed projection with no compiler coverage would reject a semantic request.
        var handler = new GatedRepositoryHandler(null);
        handler.OpenGate.SetResult();
        handler.SolutionGate.SetResult();
        var projections = new InMemoryProjectionStore();
        projections.ReplaceSession(new SessionProjection
        {
            Key = new ProjectionKey("session", handler.Session.Value.ToString("D")),
            SessionId = handler.Session,
            Name = "repo",
            Phase = RunPhase.Completion,
            IsSemanticLoadComplete = true,
            SemanticConfidence = SemanticConfidenceLevel.None,
        });
        await using var output = new StringWriter();
        var shell = new HeadlessShell(new CommandDispatcher([handler]), projections, output);

        // Run the ordinary request path, not an intelligence-only command.
        var exit = await shell.RunRepositoryRequestAsync(
            "CLI", "repo", RepositoryTrustLevel.TrustedMutation, null, "Edit .gitignore", TestContext.Current.CancellationToken);

        // Submission must observe the registered workspace, without a solution load.
        Assert.Equal(0, exit);
        Assert.False(handler.SolutionStarted);
        Assert.Equal(handler.Session, Assert.Single(handler.Baselines).SessionId);
        Assert.True(handler.BaselineAtSubmission);
        Assert.DoesNotContain("Semantic confidence:", output.ToString(), StringComparison.Ordinal);
    }

    private sealed class GatedRepositoryHandler :
        ICommandHandler<CreateSessionCommand, SessionId>,
        ICommandHandler<GetRepositoryTrustCommand, RepositoryTrustState?>,
        ICommandHandler<OpenRepositoryCommand, RepositoryOpenResult>,
        ICommandHandler<SelectSolutionCommand, SolutionSelectionResult>,
        ICommandHandler<RecordBaselineCommand, WorkspaceBaseline>,
        ICommandHandler<SubmitRequestCommand, RunId>,
        ICommandHandler<WaitForRunCommand, bool>,
        ICommandHandler<TakeRepositoryIntelligenceRefreshCommand, bool>
    {
        private readonly WorkspaceId _workspace = WorkspaceId.New();
        private readonly string? _candidate;

        internal GatedRepositoryHandler(string? candidate)
        {
            _candidate = candidate;
        }

        internal TaskCompletionSource OpenGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource SolutionGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal SessionId Session { get; } = SessionId.New();

        internal SessionId? Destination { get; init; }

        internal List<RecordBaselineCommand> Baselines { get; } = [];

        internal bool SelectedAtCapture { get; private set; }

        internal bool BaselineAtSubmission { get; private set; }

        internal bool SolutionStarted { get; private set; }

        public Task<SessionId> HandleAsync(CreateSessionCommand command, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Session);
        }

        public Task<RepositoryTrustState?> HandleAsync(GetRepositoryTrustCommand command, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<RepositoryTrustState?>(null);
        }

        public async Task<RepositoryOpenResult> HandleAsync(OpenRepositoryCommand command, CancellationToken cancellationToken = default)
        {
            await OpenGate.Task.WaitAsync(cancellationToken);
            return new RepositoryOpenResult(
                _workspace,
                command.RepositoryPath,
                new RepositoryTrustState(command.RepositoryPath, command.RequestedTrust, DateTimeOffset.UtcNow),
                new RepositoryConfigurationSnapshot(null, [], []),
                null,
                _candidate is null ? [] : [_candidate])
            {
                SessionId = Destination ?? command.SessionId,
            };
        }

        public async Task<SolutionSelectionResult> HandleAsync(SelectSolutionCommand command, CancellationToken cancellationToken = default)
        {
            SolutionStarted = true;
            await SolutionGate.Task.WaitAsync(cancellationToken);
            return new SolutionSelectionResult(_workspace, command.SolutionPath, ["net10.0"]);
        }

        public Task<WorkspaceBaseline> HandleAsync(RecordBaselineCommand command, CancellationToken cancellationToken = default)
        {
            Baselines.Add(command);
            SelectedAtCapture = SolutionStarted;
            return Task.FromResult(new WorkspaceBaseline(_workspace, "repo", DateTimeOffset.UtcNow, []));
        }

        public Task<RunId> HandleAsync(SubmitRequestCommand command, CancellationToken cancellationToken = default)
        {
            BaselineAtSubmission = Baselines.Contains(new RecordBaselineCommand(command.SessionId, _workspace));
            return Task.FromResult(RunId.New());
        }

        public Task<bool> HandleAsync(WaitForRunCommand command, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }

        public Task<bool> HandleAsync(TakeRepositoryIntelligenceRefreshCommand command, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(false);
        }
    }
}
