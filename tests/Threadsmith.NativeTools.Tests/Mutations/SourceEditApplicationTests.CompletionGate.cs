namespace Threadsmith.NativeTools.Tests.Mutations;

using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>Incomplete final-source evidence cannot validate an applied edit.</summary>
    [Theory]
    [InlineData("pending")]
    [InlineData("obsolete")]
    [InlineData("uncommitted")]
    [InlineData("wrong-effect")]
    [InlineData("zero-projects")]
    [InlineData("partial-projects")]
    [InlineData("omitted-projects")]
    [InlineData("warnings-unavailable")]
    [InlineData("retention-truncated")]
    [InlineData("projection-truncated")]
    [InlineData("partial-analyzer-documents")]
    [InlineData("analyzer-truncated")]
    public static async Task CompletionGateRejectsIncompleteFinalAnalysis(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]);
        var edits = fixture.CreateApplication(analyzer: analyzer);
        await edits.HandleAsync(fixture.Replace("Example", "Changed", false), ct);
        var clean = CreateCleanCompletionAnalysis(analyzer);
        analyzer.Publish(scenario switch
        {
            "pending" => clean with { Pending = true },
            "obsolete" => clean with { Obsolete = true },
            "uncommitted" => clean with { CommittedGeneration = null },
            "wrong-effect" => clean with { EffectId = Guid.NewGuid() },
            "zero-projects" => clean with { ProjectsAnalyzed = 0, ProjectsInScope = 0 },
            "partial-projects" => clean with { ProjectsInScope = 2 },
            "omitted-projects" => clean with { ProjectsOmitted = 1 },
            "warnings-unavailable" => clean with { CurrentWarnings = null },
            "retention-truncated" => clean with { FindingRetentionTruncated = true },
            "projection-truncated" => clean with { FindingProjectionTruncated = true },
            "partial-analyzer-documents" => clean with { Analyzers = clean.Analyzers with { DocumentsInScope = 2 } },
            "analyzer-truncated" => clean with { Analyzers = clean.Analyzers with { Truncated = true } },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        });

        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Failed, outcome!.Status);
        Assert.Contains(outcome.ResidualRisks, risk => risk.StartsWith("Validation incomplete:", StringComparison.Ordinal));
        Assert.Equal("class Changed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
    }

    /// <summary>Compiler completion cannot hide an incomplete enabled analyzer check.</summary>
    [Theory]
    [InlineData("pending")]
    [InlineData("partial")]
    [InlineData("unavailable")]
    [InlineData("skipped")]
    [InlineData("cancelled")]
    [InlineData("timed-out")]
    [InlineData("failed")]
    public static async Task CompletionGateRejectsIncompleteAnalyzersDespiteCompleteCompiler(string status)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]);
        var edits = fixture.CreateApplication(analyzer: analyzer);
        await edits.HandleAsync(fixture.Replace("Example", "Changed", false), ct);
        var clean = CreateCleanCompletionAnalysis(analyzer);
        analyzer.Publish(clean with { Analyzers = clean.Analyzers with { Status = status } });

        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Failed, outcome!.Status);
    }

    /// <summary>Current-state evidence without a baseline cannot excuse remaining errors or warnings.</summary>
    [Theory]
    [InlineData("compiler", DiagnosticSeverity.Error)]
    [InlineData("compiler", DiagnosticSeverity.Warning)]
    [InlineData("analyzer", DiagnosticSeverity.Warning)]
    public static async Task CompletionGateRejectsUnknownFindingsWithoutComparison(string producer, DiagnosticSeverity severity)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]);
        var edits = fixture.CreateApplication(analyzer: analyzer);
        await edits.HandleAsync(fixture.Replace("Example", "Changed", false), ct);
        var clean = CreateCleanCompletionAnalysis(analyzer);
        var compiler = producer == "compiler";
        analyzer.Publish(clean with
        {
            ErrorComparisonAvailable = false,
            CurrentErrors = compiler && severity == DiagnosticSeverity.Error ? 1 : 0,
            CurrentWarnings = compiler && severity == DiagnosticSeverity.Warning ? 1 : 0,
            Analyzers = clean.Analyzers with { ReportableFindings = compiler ? 0 : 1, NewFindings = null, ResolvedFindings = null },
            Diagnostics = [new("TEST001", "Unknown graph-refresh finding", "Example.cs", 1, "Example", "net10.0", "unknown") { Severity = severity, Producer = producer }],
        });

        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Failed, outcome!.Status);
    }

    /// <summary>Consuming an unavailable notice does not erase its validation obligation.</summary>
    [Fact]
    public static async Task CompletionGateRetainsUnavailableOwnerAfterFeedbackConsumption()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]);
        var edits = fixture.CreateApplication(analyzer: analyzer);
        var command = fixture.Replace("Example", "Changed", false);
        await edits.HandleAsync(command, ct);
        analyzer.DiscardCandidate(fixture.WorkspaceId, command.EffectId);
        Assert.NotNull(edits.TakeFeedback(fixture.SessionId, fixture.RunId));
        Assert.Null(edits.TakeFeedback(fixture.SessionId, fixture.RunId));

        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Failed, outcome!.Status);
    }

    /// <summary>Zero wait skips observation time but cannot turn pending checks into success or loop forever.</summary>
    [Fact]
    public static async Task ZeroFinalWaitStillRejectsPendingValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([], pending: true) { PendingAnalyzers = true };
        var edits = fixture.CreateApplication(analyzer: analyzer, editOptions: new() { FinalFeedbackWaitMilliseconds = 0 });

        // A successful disk receipt explicitly reports the outstanding committed-source checks.
        var command = fixture.Replace("Example", "Changed", false);
        var receipt = await edits.HandleAsync(command, ct);
        Assert.True(receipt.PostEditFeedbackPending);
        Assert.True((await edits.HandleAsync(command, ct)).PostEditFeedbackPending);

        // An immediate feedback decision still leaves the run's review obligation outstanding.
        var pending = await edits.WaitForFinalFeedbackAsync(fixture.SessionId, fixture.RunId, ct);
        Assert.True(pending!.Pending);
        Assert.Null(await edits.WaitForFinalFeedbackAsync(fixture.SessionId, fixture.RunId, ct));
        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Failed, outcome!.Status);
        Assert.Contains(outcome.ResidualRisks, risk => risk == "Validation incomplete: final semantic feedback was not reviewed before the run ended.");
        Assert.DoesNotContain(outcome.ResidualRisks, risk => risk.Contains("round budget", StringComparison.Ordinal));

        // Pass the still-pending check to a receiving run with a single closing round.
        edits.CompleteRun(fixture.RunId);
        await VerifyCarriedReplyAsync(fixture, edits, analyzer, ct);

        // The same retry observes settled feedback without executing a second write.
        Assert.False((await edits.HandleAsync(command, ct)).PostEditFeedbackPending);
        Assert.Equal(1, fixture.Commits.Count);
    }

    /// <summary>A provider-limit pause preserves deferred partial results without completing the edited goal.</summary>
    [Fact]
    public static async Task GoalPublishesDeferredPartialAnswerAtProviderLimit()
    {
        // Arrange an edited goal whose clean feedback settles before the partial response is returned.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]);
        var edits = fixture.CreateApplication(analyzer: analyzer);
        var requests = 0;
        var provider = new CompletionProvider(1)
        {
            FinalText = "The source edit is applied. Remaining work: update the caller.",
            FinalFinishReason = ModelFinishReason.Length,
            RequestObserved = _ =>
            {
                if (++requests == 2)
                {
                    analyzer.Publish(CreateCleanCompletionAnalysis(analyzer));
                }
            },
        };
        var prompts = TestPromptLoader.Instance;
        var sanitizer = new SecretOutputSanitizer();
        var clock = new FakeTimeProvider();
        var registry = new ToolRegistry([new SourceEditTool(edits, prompts)]);
        var pipeline = new ToolInvocationPipeline(registry, new DefaultPolicyEngine(), new UnexpectedApproval(), fixture.Events, sanitizer, NullLogger<ToolInvocationPipeline>.Instance, timeProvider: clock);
        var evidence = new EvidenceStore(fixture.Events, sanitizer);
        var assembler = new ContextAssembler(evidence, new TokenEstimator(), new ContextPolicy(), new PromptAppendLoader(sanitizer), sanitizer, fixture.Events, prompts);
        var archive = new RecordingAnswerArchive();
        var sessions = new SessionApplication(
            fixture.Events,
            provider,
            UnboundedBudget.Instance,
            sanitizer,
            NullLogger<SessionApplication>.Instance,
            pipeline,
            (_, _) => Task.FromResult(new ToolInvocationContext { RepositoryPath = fixture.Repository, WorkspaceId = fixture.WorkspaceId, TrustLevel = RepositoryTrustLevel.TrustedMutation, RequestedBy = "model" }),
            contextAssembler: assembler,
            evidenceStore: evidence,
            toolRegistry: registry,
            limits: new ExecutionLimits { MaxModelRounds = 3 },
            conversationStore: archive,
            correctiveMessages: new CorrectiveMessageFactory(prompts),
            prompts: prompts,
            sourceEdits: edits,
            outputClock: clock);
        sessions.RegisterRestoredSession(fixture.SessionId);
        const string goal = "Edit Example.cs and update its caller.";
        await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Set, goal), ct);
        var events = new System.Collections.Concurrent.ConcurrentQueue<IDomainEvent>();
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            events.Enqueue(item);
            return Task.CompletedTask;
        });

        // Act through the normal edit tool, feedback reconciliation, and goal-pause path.
        var run = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, goal), ct);
        await sessions.HandleAsync(new WaitForRunCommand(run), ct);

        // Assert exact delivery and archival, with the answer before the pause notice.
        const string marker = "\n[Incomplete: the provider reached its output limit.]";
        const string pause = "Goal paused: the provider did not confirm a complete reply.";
        var expected = provider.FinalText + marker;
        var visible = string.Concat(events.OfType<ModelOutputObserved>().Select(item => item.Text));
        Assert.Equal(expected + $"\n\n{pause}\n", visible);
        var saved = Assert.Single(archive.Messages, entry => entry.Message.Content == expected);
        Assert.Equal(ConversationRole.Assistant, saved.Message.Role);
        Assert.Equal(run, saved.Message.RunId);
        Assert.False(saved.Token.CanBeCanceled);
        Assert.Collection(
            archive.Messages.Where(entry => entry.Message.Role == ConversationRole.Assistant && entry.Message.Receipt is null),
            entry => Assert.Equal(expected, entry.Message.Content),
            entry => Assert.Equal(pause, entry.Message.Content));
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(1, fixture.Commits.Count);
        Assert.Equal("class Changed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Equal(goal, (await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Show), ct)).DisplayText);
    }

    private static async Task VerifyCarriedReplyAsync(EditFixture fixture, SourceEditApplication edits, AdvisoryAnalyzer analyzer, CancellationToken ct)
    {
        // Both attempts inherit the same edit. The first provider fails after delivering a text fragment.
        var archive = new RecordingAnswerArchive();
        var requests = 0;
        var provider = new CompletionProvider(0)
        {
            FirstFinalText = "Partial answer.",
            FinalText = "Premature closing answer.",
            RequestObserved = _ =>
            {
                if (++requests == 2)
                {
                    analyzer.Publish(CreateCleanCompletionAnalysis(analyzer));
                }
            },
            AfterReply = () =>
            {
                if (requests == 1)
                {
                    throw new IOException("Interrupted model response.");
                }
            },
        };
        var sessions = new SessionApplication(
            fixture.Events,
            provider,
            UnboundedBudget.Instance,
            new SecretOutputSanitizer(),
            NullLogger<SessionApplication>.Instance,
            limits: new ExecutionLimits { MaxModelRounds = 1 },
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            sourceEdits: edits,
            conversationStore: archive,
            outputClock: new FakeTimeProvider());
        sessions.RegisterRestoredSession(fixture.SessionId);

        // Observe publication before joining each run so failures cannot race the assertions.
        var events = new System.Collections.Concurrent.ConcurrentQueue<IDomainEvent>();
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            events.Enqueue(item);
            return Task.CompletedTask;
        });
        var interrupted = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, "Check the previous edit."), ct);
        await Assert.ThrowsAsync<IOException>(() => sessions.HandleAsync(new WaitForRunCommand(interrupted), ct));
        Assert.Contains(events.OfType<ModelOutputObserved>(), item => item.Text == provider.FirstFinalText);
        Assert.Single(archive.Messages, entry => entry.Message.Content == provider.FirstFinalText && entry.Message.RunId == interrupted);

        // Feedback settles during the last allowed round of the second run, which owns no disk receipt.
        var receiving = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, "Finish the review."), ct);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => sessions.HandleAsync(new WaitForRunCommand(receiving), ct));
        Assert.Contains("feedback from an earlier edit", failure.Message, StringComparison.Ordinal);
        Assert.Contains(events.OfType<RunCompleted>(), item => item.RunId == receiving && !item.Succeeded);
        Assert.DoesNotContain(events.OfType<ModelOutputObserved>(), item => item.Text == provider.FinalText);
        Assert.DoesNotContain(archive.Messages, entry => entry.Message.Content == provider.FinalText);
    }

    private static SourceEditAnalysis CreateCleanCompletionAnalysis(AdvisoryAnalyzer analyzer)
    {
        var applied = Assert.IsType<SourceEditAnalysis>(analyzer.Latest);
        Assert.NotNull(applied.CommittedGeneration);
        return applied with
        {
            Revision = applied.Revision + 1,
            Pending = false,
            Obsolete = false,
            ProjectsAnalyzed = 1,
            ProjectsInScope = 1,
            ErrorComparisonAvailable = true,
            CurrentErrors = 0,
            CurrentWarnings = 0,
            NewErrors = 0,
            Diagnostics = [],
            Omissions = [],
            Analyzers = new() { Status = "completed", DocumentsInScope = 1, DocumentsAnalyzed = 1 },
        };
    }
}
