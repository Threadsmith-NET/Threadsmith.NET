namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Persistence;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>An upstream run failure must not be misreported as a compiler or edit-finalization failure.</summary>
    [Fact]
    public async Task UpstreamFailureDoesNotEmitMisleadingEditCompletionDiagnostic()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var observed = new ConcurrentQueue<IDomainEvent>();
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            observed.Enqueue(item);
            return Task.CompletedTask;
        });
        await fixture.Application.HandleAsync(fixture.Replace("Example", "Changed", false), ct);
        var outcome = await fixture.Application.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Failed, ct);
        Assert.Equal(ExecutionCheckpointPhase.Failed, outcome?.Status);
        Assert.DoesNotContain(observed.OfType<DiagnosticObserved>(), item => item.Code == "SourceEditCompletionFailed");
        Assert.Contains(observed.OfType<ExecutionOutcomeRecorded>(), item => item.Status == ExecutionCheckpointPhase.Failed);
    }

    /// <summary>An unresolved disk effect cannot become a successful ordinary conversation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversationCannotSucceedWithUnresolvedEffects(bool earlierAppliedEdit)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var failAt = earlierAppliedEdit ? 2 : 1;
        fixture.Commits.AfterCommit = () =>
        {
            if (fixture.Commits.Count == failAt)
            {
                File.WriteAllText(fixture.SourcePath, "class External { }");
                throw new IOException("Injected uncertain write outcome.");
            }
        };

        // Route the uncertain writer outcome through ordinary tool and conversation execution.
        var sanitizer = new SecretOutputSanitizer();
        var edits = fixture.Application;
        var registry = new ToolRegistry([new SourceEditTool(edits, TestPromptLoader.Instance)]);
        var pipeline = new ToolInvocationPipeline(registry, new DefaultPolicyEngine(), new UnexpectedApproval(), fixture.Events, sanitizer, NullLogger<ToolInvocationPipeline>.Instance, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var evidence = new EvidenceStore(fixture.Events, sanitizer);
        var assembler = new ContextAssembler(evidence, new TokenEstimator(), new ContextPolicy(), new PromptAppendLoader(sanitizer), sanitizer, fixture.Events, TestPromptLoader.Instance);
        var observed = new ConcurrentQueue<IDomainEvent>();
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            observed.Enqueue(item);
            return Task.CompletedTask;
        });
        var sessions = new SessionApplication(
            fixture.Events,
            new CompletionProvider(failAt),
            UnboundedBudget.Instance,
            sanitizer,
            NullLogger<SessionApplication>.Instance,
            pipeline,
            (_, _) => Task.FromResult(new ToolInvocationContext
            {
                RepositoryPath = fixture.Repository,
                WorkspaceId = fixture.WorkspaceId,
                TrustLevel = RepositoryTrustLevel.TrustedMutation,
                RequestedBy = "model",
            }),
            contextAssembler: assembler,
            evidenceStore: evidence,
            toolRegistry: registry,
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            sourceEdits: edits,
            outputClock: new FakeTimeProvider());
        sessions.RegisterRestoredSession(fixture.SessionId);
        var run = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, "Apply the edits."), ct);

        Assert.False(await sessions.HandleAsync(new WaitForRunCommand(run), ct));
        Assert.False(Assert.Single(observed.OfType<RunCompleted>()).Succeeded);
        Assert.Contains(observed.OfType<DiagnosticObserved>(), item => item.Code == "SourceEditCompletionFailed" && item.Message.Contains("unresolved", StringComparison.Ordinal));
        Assert.Single(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
    }

    /// <summary>Only late actionable findings delay a goal finish, including delivery after a round-limit pause.</summary>
    [Theory]
    [InlineData("compiler", 3, false)]
    [InlineData("compiler", 3, true)]
    [InlineData("analyzer", 2, false)]
    [InlineData("clean", 2, false)]
    [InlineData("clean-continue", 3, false)]
    [InlineData("same-run-stop", 3, true)]
    [InlineData("unconfirmed-reply", 3, false)]
    [InlineData("known", 2, false)]
    [InlineData("replacement", 3, false)]
    [InlineData("resumed", 2, false)]
    [InlineData("assessment", 3, false)]
    public async Task GoalHandlesLateEditDiagnosticsAtCompletion(string producer, int maxRounds, bool interruptBeforeRetry)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var finding = new SourceEditDiagnostic("LATE001", "Late diagnostic", "Example.cs", 1, "Example", "net10.0", "introduced")
        {
            Producer = producer == "analyzer" ? "analyzer" : "compiler",
        };
        var analyzer = new AdvisoryAnalyzer([])
        {
            InitialDiagnostic = producer switch { "known" => finding, "replacement" => finding with { Code = "EARLIER001" }, _ => null },
        };
        var edits = fixture.CreateApplication(analyzer: analyzer);
        var calls = 0;
        var stopEditingRun = producer == "same-run-stop";
        var continueAfterClean = producer == "clean-continue";
        var cleanUpdate = producer == "clean" || continueAfterClean;
        var duringAssessment = producer == "assessment";
        var resumed = producer == "resumed";
        var provider = new CompletionProvider(1)
        {
            FinalText = duringAssessment ? "Which target should I validate?" : "All requested work is complete.",
            FirstFinalImage = duringAssessment,
            FirstFinalText = duringAssessment ? "The edit is complete." : continueAfterClean ? "Requested work remains." : null,
            UnconfirmedRound = producer == "unconfirmed-reply" ? 3 : null,
            RequestObserved = request =>
            {
                if (++calls == 2 && !stopEditingRun && !duringAssessment)
                {
                    // Publish after the second request has been assembled, before the closing statement.
                    var clean = CreateCleanCompletionAnalysis(analyzer);
                    analyzer.Publish(cleanUpdate ? clean : clean with
                    {
                        Diagnostics = [finding],
                        CurrentErrors = finding.Producer == "compiler" ? 1 : 0,
                        Analyzers = clean.Analyzers with { Errors = finding.Producer == "analyzer" ? 1 : 0 },
                    });
                }
                else if (resumed && calls == 3)
                {
                    Assert.Contains(request.Messages, message => message.SectionId == "source-edit-feedback"
                        && message.GetModelVisibleContent().Contains("LATE001", StringComparison.Ordinal));
                    var prior = Assert.IsType<SourceEditAnalysis>(analyzer.Latest);
                    analyzer.Publish(prior with { Revision = prior.Revision + 1, CurrentErrors = 2, Diagnostics = [finding, finding with { Code = "LATE002" }] });
                }
            },
        };
        var assessor = new CompletionProvider(0)
        {
            FirstFinalText = "STOP",
            FinalText = "WAIT",
            RequestObserved = _ =>
            {
                if (calls == 2)
                {
                    analyzer.Publish(CreateCleanCompletionAnalysis(analyzer) with { Diagnostics = [finding], CurrentErrors = 1 });
                }
            },
        };

        // Share the scripted feedback producers with the normal goal-execution pipeline.
        var prompts = TestPromptLoader.Instance;
        var sanitizer = new SecretOutputSanitizer();
        var registry = new ToolRegistry([new SourceEditTool(edits, prompts)]);
        var clock = new FakeTimeProvider();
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
            limits: new ExecutionLimits { MaxModelRounds = maxRounds },
            correctiveMessages: new CorrectiveMessageFactory(prompts),
            prompts: prompts,
            sourceEdits: edits,
            goalAssessmentProvider: duringAssessment ? assessor : null,
            conversationStore: duringAssessment ? archive : null,
            imageArtifacts: duringAssessment ? new GeneratedImageStore() : null,
            outputClock: clock);
        sessions.RegisterRestoredSession(fixture.SessionId);
        const string goal = "Edit Example.cs";
        await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Set, goal), ct);
        var observations = new ConcurrentQueue<SourceEditAnalysis>();
        var visibleEvents = new ConcurrentQueue<IDomainEvent>();
        await using var observe = fixture.Events.Subscribe((item, _) =>
        {
            visibleEvents.Enqueue(item);
            if (item is DiagnosticObserved { EditAnalysis: { } analysis })
            {
                observations.Enqueue(analysis);
            }

            return Task.CompletedTask;
        });

        // Interrupt claimed feedback before dispatch, then verify the next run receives it.
        if (interruptBeforeRetry)
        {
            await InterruptBeforeFeedbackDispatchAsync(startWithEdit: stopEditingRun);
            var dispatchedBeforeStop = stopEditingRun ? 1 : 2;
            Assert.Equal(dispatchedBeforeStop, provider.Requests.Count);
            var retry = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, "Continue"), ct);
            Assert.True(await sessions.HandleAsync(new WaitForRunCommand(retry), ct));
            Assert.Contains(provider.Requests[dispatchedBeforeStop].Messages, message => message.SectionId == "source-edit-feedback"
                && message.GetModelVisibleContent().Contains("LATE001", StringComparison.Ordinal));
            Assert.Null((await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Show), ct)).DisplayText);
            return;
        }

        var run = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, goal), ct);
        var succeeded = await sessions.HandleAsync(new WaitForRunCommand(run), ct);

        // A superseded closing statement must never appear in the visible model output.
        if (producer is "compiler" or "assessment")
        {
            var events = visibleEvents.ToArray();
            var feedback = Array.FindIndex(events, item => item is DiagnosticObserved { EditAnalysis.Diagnostics.Count: > 0 });
            Assert.True(feedback >= 0);
            var priorText = string.Concat(events.Take(feedback).OfType<ModelOutputObserved>().Select(item => item.Text));
            Assert.DoesNotContain(provider.FinalText, priorText, StringComparison.Ordinal);
            var answer = string.Concat(events.OfType<ModelOutputObserved>().Select(item => item.Text));
            Assert.Equal(1, answer.Split(provider.FinalText, StringSplitOptions.None).Length - 1);
        }

        // The final image belongs to its own artifact record. Only the reviewed question precedes WAIT.
        if (duringAssessment)
        {
            var text = string.Concat(visibleEvents.OfType<ModelOutputObserved>().Select(item => item.Text));
            Assert.False(succeeded);
            Assert.Equal(3, provider.Requests.Count);
            Assert.DoesNotContain(provider.FirstFinalText!, text, StringComparison.Ordinal);
            var pause = text.IndexOf("Goal paused", StringComparison.Ordinal);
            Assert.True(pause > text.IndexOf(provider.FinalText, StringComparison.Ordinal));
            Assert.DoesNotContain(archive.Messages, entry => entry.Message.Content == provider.FirstFinalText);
            var question = Assert.Single(archive.Messages, entry => entry.Message.Content == provider.FinalText);
            Assert.False(question.Token.CanBeCanceled);
            Assert.Single(archive.Messages, entry => entry.Message.Images.Count > 0);
            Assert.Equal(goal, (await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Show), ct)).DisplayText);
            return;
        }

        if (producer == "unconfirmed-reply")
        {
            Assert.False(succeeded);
            Assert.Equal(3, provider.Requests.Count);
            Assert.Equal(goal, (await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Show), ct)).DisplayText);
            Assert.Contains(provider.Requests[2].Messages, message => message.SectionId == "source-edit-feedback"
                && message.GetModelVisibleContent().Contains("LATE001", StringComparison.Ordinal));

            var resume = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, "Continue"), ct);
            Assert.True(await sessions.HandleAsync(new WaitForRunCommand(resume), ct));
            Assert.Contains(provider.Requests[3].Messages, message => message.SectionId == "source-edit-feedback"
                && message.GetModelVisibleContent().Contains("LATE001", StringComparison.Ordinal));
            Assert.Null((await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Show), ct)).DisplayText);
            return;
        }

        var paused = (producer == "analyzer" && maxRounds == 2) || resumed;
        Assert.Equal(cleanUpdate, succeeded);
        Assert.Equal(paused ? goal : null, (await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Show), ct)).DisplayText);
        Assert.Equal(maxRounds, provider.Requests.Count);
        if (paused)
        {
            if (!resumed)
            {
                await InterruptBeforeFeedbackDispatchAsync();
            }

            Assert.Equal(2, provider.Requests.Count);
            var resume = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, "Continue"), ct);
            Assert.True(await sessions.HandleAsync(new WaitForRunCommand(resume), ct));
            Assert.Null((await sessions.HandleAsync(new SessionGoalCommand(fixture.SessionId, SessionGoalAction.Show), ct)).DisplayText);
            if (resumed)
            {
                Assert.Equal(4, provider.Requests.Count);
                Assert.Contains(provider.Requests[3].Messages, message => message.SectionId == "source-edit-feedback"
                    && message.GetModelVisibleContent().Contains("LATE002", StringComparison.Ordinal));
            }
        }

        if (continueAfterClean)
        {
            Assert.Contains(observations, analysis => analysis is { Pending: false, CurrentErrors: 0 });
            Assert.DoesNotContain(provider.Requests[2].Messages, message => message.SectionId == "source-edit-feedback");
        }
        else if (!cleanUpdate && producer != "known")
        {
            Assert.Contains(provider.Requests[2].Messages, message => message.SectionId == "source-edit-feedback"
                && message.GetModelVisibleContent().Contains("LATE001", StringComparison.Ordinal));
        }

        async Task InterruptBeforeFeedbackDispatchAsync(bool startWithEdit = false)
        {
            var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var subscription = fixture.Events.Subscribe(async (item, _) =>
            {
                if (startWithEdit && item is ToolInvocationCompleted { Succeeded: true })
                {
                    var current = CreateCleanCompletionAnalysis(analyzer);
                    analyzer.Publish(current with { Diagnostics = [finding], CurrentErrors = 1 });
                }

                if (item is DiagnosticObserved { Code: "AdvisorySemanticFeedback", EditAnalysis: { } analysis }
                    && analysis.Diagnostics.Any(diagnostic => diagnostic.Code == "LATE001"))
                {
                    claimed.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
            });
            var interrupted = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, startWithEdit ? goal : "Continue"), ct);
            var done = sessions.HandleAsync(new WaitForRunCommand(interrupted), ct);
            try
            {
                Assert.Same(claimed.Task, await Task.WhenAny(done, claimed.Task).WaitAsync(ct));
                Assert.True(await sessions.HandleAsync(new CancelRunCommand(fixture.SessionId, interrupted), ct));
            }
            finally
            {
                release.TrySetResult();
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => done.WaitAsync(ct));
        }
    }

    /// <summary>Completion records source effects and advisory errors without launching validation.</summary>
    [Fact]
    public async Task CompletionRecordsCumulativePathsWithoutAutomaticValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var observed = new ConcurrentQueue<IDomainEvent>();
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            observed.Enqueue(item);
            return Task.CompletedTask;
        });
        var analyzer = new AdvisoryAnalyzer([]);
        var edits = fixture.CreateApplication(analyzer: analyzer);
        await edits.HandleAsync(fixture.Replace("Example", "Changed", false), ct);
        var create = fixture.Replace(string.Empty, string.Empty, false) with
        {
            Instructions = new()
            {
                Rationale = "Add a second file.",
                Mutations = [new CreateFileMutationProposal { RelativePath = "Second.cs", Content = new() { Text = "class Second { }" } }],
            },
        };
        await edits.HandleAsync(create, ct);
        analyzer.Publish(analyzer.Latest! with
        {
            Revision = analyzer.Latest!.Revision + 1,
            CurrentErrors = 1,
            Diagnostics = [new("CS5001", "Existing entry-point error", null, null, "Example", "net10.0", "initial")],
        });

        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Completed, outcome!.Status);
        Assert.Equal(new[] { "Example.cs", "Second.cs" }, outcome.ChangedFiles);
        Assert.Null(outcome.Validation);
        Assert.Contains(outcome.ResidualRisks, risk => risk.Contains("reportable findings: 1 current errors", StringComparison.Ordinal));
        Assert.DoesNotContain(observed, item => item is BuildStarted or TestRunCompleted);
    }

    /// <summary>A clean committed-only graph replacement does not turn a completed run into a failure.</summary>
    [Fact]
    public async Task CleanGraphChangingEditRecordsCompletedOutcomeWithoutOriginComparison()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]);
        var edits = fixture.CreateApplication(analyzer: analyzer);
        var command = fixture.Replace(string.Empty, string.Empty, false) with
        {
            Instructions = new()
            {
                Rationale = "Add a source file to the graph.",
                Mutations = [new CreateFileMutationProposal { RelativePath = "Added.cs", Content = new() { Text = "class Added { }" } }],
            },
        };

        // Apply through the writer, then publish the clean replacement graph's committed-only evidence.
        Assert.Equal(SourceEditStatus.Applied, (await edits.HandleAsync(command, ct)).Status);
        analyzer.Publish(analyzer.Latest! with
        {
            Revision = analyzer.Latest!.Revision + 1,
            CommittedGeneration = 2,
            CandidateInputsComplete = false,
            ErrorComparisonAvailable = false,
            Omissions = ["Previous and initial error origins are unavailable across this graph replacement."],
        });
        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.NotNull(outcome);
        Assert.Equal(ExecutionCheckpointPhase.Completed, outcome.Status);
        Assert.Equal(["Added.cs"], outcome.ChangedFiles);
        Assert.Equal("class Added { }", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "Added.cs"), ct));
        Assert.Null(outcome.Validation);
    }

    /// <summary>A temporary obsolete snapshot does not retire delivery before its graph replacement arrives.</summary>
    [Fact]
    public async Task PendingGraphReplacementRetainsFeedbackDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]);
        await using var refresh = new StubEditRefresh(fixture.WorkspaceId);
        var edits = fixture.CreateApplication(analyzer: analyzer, refresh: refresh);
        var command = fixture.Replace("Example", "Changed", false);
        await edits.HandleAsync(command, ct);
        analyzer.Publish(new()
        {
            EffectId = command.EffectId,
            Revision = 1,
            CommittedGeneration = 1,
            Pending = true,
            Obsolete = true,
        });

        refresh.Current = false;
        Assert.Null(edits.TakeFeedback(fixture.SessionId, fixture.RunId));

        analyzer.Publish(new()
        {
            EffectId = command.EffectId,
            Revision = 2,
            CommittedGeneration = 2,
            Diagnostics = [new("CS0246", "Missing type", "Example.cs", 1, "Example", "net10.0", "unknown")],
            CurrentErrors = 1,
        });
        var feedback = edits.TakeFeedback(fixture.SessionId, fixture.RunId);

        Assert.NotNull(feedback);
        Assert.Equal(2, feedback.Revision);
        Assert.Contains(feedback.Diagnostics, diagnostic => diagnostic.Code == "CS0246");
    }

    /// <summary>Replay and external source changes never trigger automatic verification or claim validation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionWithoutValidationPreservesSourceEvidence(bool replay)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var edits = fixture.CreateApplication();
        var command = fixture.Replace("Example", "Changed", false);
        await edits.HandleAsync(command, ct);
        if (replay)
        {
            edits = fixture.CreateApplication();
            await edits.HandleAsync(command, ct);
        }
        else
        {
            await File.WriteAllTextAsync(fixture.SourcePath, "class External { }", ct);
        }

        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Completed, outcome!.Status);
        Assert.Null(outcome.Validation);
        if (!replay)
        {
            Assert.Null(outcome.FinalDiff);
            Assert.Contains(outcome.ResidualRisks, risk => risk.Contains("Current source differs", StringComparison.Ordinal));
        }
    }

    /// <summary>Identical before/after identities still prove a final source state without a build.</summary>
    [Fact]
    public async Task UnchangedByteEditRecordsOutcomeWithoutValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var edits = fixture.CreateApplication();
        await edits.HandleAsync(fixture.Replace("Example", "Example", false), ct);

        var outcome = await edits.RecordRunOutcomeAsync(fixture.SessionId, fixture.RunId, ExecutionCheckpointPhase.Completed, ct);

        Assert.Equal(ExecutionCheckpointPhase.Completed, outcome!.Status);
        Assert.Null(outcome.Validation);
        Assert.DoesNotContain(outcome.ResidualRisks, risk => risk.Contains("differs", StringComparison.Ordinal));
    }

    private sealed class AdvisoryAnalyzer : ISourceEditAnalyzer
    {
        private readonly IReadOnlyList<string> _omissions;
        private readonly bool _pending;
        private SourceEditAnalysis? _analysis;
        private ApplySourceEditCommand? _command;

        public AdvisoryAnalyzer(IReadOnlyList<string> omissions, bool pending = false)
        {
            _omissions = omissions;
            _pending = pending;
        }

        public SourceEditAnalysis? Latest => _analysis;

        public Action? BeforeRead { get; set; }

        public Action? AfterRead { get; set; }

        public bool PendingAnalyzers { get; init; }

        public SourceEditDiagnostic? InitialDiagnostic { get; init; }

        public bool HasSemanticInputs(WorkspaceId workspaceId, string repositoryPath, MutationEffectSnapshot snapshot)
        {
            return true;
        }

        public Task<SourceEditAnalysis?> AnalyzeCandidateAsync(ApplySourceEditCommand command, string repositoryPath, MutationEffectSnapshot snapshot, TimeSpan immediateAllowance, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Admit a completed pre-check before simulating delayed committed feedback.
            _command = command;
            _analysis = new()
            {
                EffectId = command.EffectId,
                CompilerCompletedSuccessfully = true,
                ReferenceClosureHealthy = true,
                ProjectsAnalyzed = 1,
                ProjectsInScope = 1,
                ErrorComparisonAvailable = true,
                CurrentErrors = InitialDiagnostic is null ? 0 : 1,
                Diagnostics = InitialDiagnostic is null ? [] : [InitialDiagnostic],
                CurrentWarnings = 0,
                Omissions = _omissions,
            };

            // Return the evidence used for admission.
            return Task.FromResult<SourceEditAnalysis?>(_analysis);
        }

        public SourceEditAnalysis? GetLatestAnalysis(SessionId sessionId, RunId runId, WorkspaceId workspaceId, Guid effectId)
        {
            BeforeRead?.Invoke();
            var snapshot = _command is { } owner && owner.SessionId == sessionId && owner.RunId == runId
                && owner.WorkspaceId == workspaceId && owner.EffectId == effectId ? _analysis : null;
            AfterRead?.Invoke();
            return snapshot;
        }

        public void Publish(SourceEditAnalysis analysis)
        {
            _analysis = analysis;
        }

        public void ConfirmApplied(WorkspaceId workspaceId, Guid effectId)
        {
            _analysis = _analysis! with
            {
                CommittedGeneration = 1,
                Pending = _pending,
                Analyzers = PendingAnalyzers ? new() { Status = "pending", DocumentsInScope = 1 } : new(),
            };
        }

        public void DiscardCandidate(WorkspaceId workspaceId, Guid effectId)
        {
            _analysis = null;
        }
    }

    private sealed class CompletionProvider : IModelProvider
    {
        private readonly int _editCount;
        private int _round;

        public CompletionProvider(int editCount)
        {
            _editCount = editCount;
        }

        public bool ValidateAfterEdits { get; init; }

        public bool Targeted { get; init; }

        public bool Analyzer { get; init; }

        public bool ValidateBeforeEdits { get; init; }

        public List<ModelStreamRequest> Requests { get; } = [];

        public Action<ModelStreamRequest>? RequestObserved { get; init; }

        public string FinalText { get; init; } = "Done.";

        public ModelFinishReason FinalFinishReason { get; init; } = ModelFinishReason.Stop;

        public string? FirstFinalText { get; init; }

        public bool FirstFinalImage { get; init; }

        public Action? AfterReply { get; init; }

        public int? UnconfirmedRound { get; init; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Notify the fixture at the same request boundary as the real provider.
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            RequestObserved?.Invoke(request);
            await Task.Yield();
            _round++;

            // Supply a scripted validation tool call in its configured round.
            if (ValidateAfterEdits && _round == (ValidateBeforeEdits ? 1 : _editCount + 1))
            {
                yield return new() { Output = new ToolRequestModelOutput(Targeted ? "test_run_targeted" : Analyzer ? "dotnet_analyzers" : "dotnet_build", Targeted ? "{\"testId\":\"selected-test\"}" : "{\"targetPath\":\"Example.csproj\"}"), FinishReason = ModelFinishReason.ToolCalls };
                yield break;
            }

            // A final image may accompany the closing text without requesting a continuation.
            var editRound = _round - (ValidateBeforeEdits ? 1 : 0);
            if (editRound > _editCount)
            {
                var reply = editRound == _editCount + 1 ? FirstFinalText ?? FinalText : FinalText;
                var image = FirstFinalImage && editRound == _editCount + 1
                    ? new GeneratedModelImage { ResponseItemId = "diagram", Bytes = new byte[] { 1 } } : null;
                yield return new() { Text = reply, GeneratedImage = image, FinishReason = _round == UnconfirmedRound ? ModelFinishReason.Other : FinalFinishReason };
                AfterReply?.Invoke();
                yield break;
            }

            // Emit the next edit only after handling validation and terminal-reply rounds.
            var arguments = JsonSerializer.Serialize(new
            {
                rationale = "Apply requested edit.",
                mutations = new[] { new { type = "ReplaceText", relativePath = "Example.cs", expectedText = editRound == 1 ? "Example" : "Changed", replacementText = editRound == 1 ? "Changed" : "Final" } },
            });
            yield return new() { Output = new ToolRequestModelOutput("edit_source", arguments), FinishReason = ModelFinishReason.ToolCalls };
        }
    }

    private sealed class GeneratedImageStore : IImageArtifactStore
    {
        public Task<ImageArtifact> StoreImageAsync(Stream content, SessionId sessionId, string source, string? responseId = null, long maximumBytes = ImageArtifactLimits.MaximumBytes, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ImageArtifact { Id = "diagram", MediaType = "image/png", ContentHash = "test", ByteLength = 1, Width = 1, Height = 1, Source = source, ResponseId = responseId });
        }
    }

    private sealed class RecordingAnswerArchive : IConversationStore
    {
        public List<(ConversationMessage Message, CancellationToken Token)> Messages { get; } = [];

        public Task<ConversationMessage> ArchiveMessageAsync(ConversationMessage message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Messages.Add((message, cancellationToken));
            return Task.FromResult(message);
        }

        public Task<ConversationStateSnapshot> GetSnapshotAsync(SessionId sessionId, bool includeBodies = true, ConversationHistoryWindow? historyWindow = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConversationStateSnapshot { SessionId = sessionId });

        public Task SetModeAsync(SessionId sessionId, ConversationContextMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(SessionId sessionId, IReadOnlyCollection<ConversationMessageId> messageIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> RemoveMessageBodiesOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ReceiptValidationService : INativeValidationToolService
    {
        public bool Timeout { get; init; }

        public IReadOnlyList<string> ConfiguredNetworkHosts => [];

        public IReadOnlyList<string> ConfiguredSecretReferences => [];

        public Task<ValidationToolResult> BuildAsync(string repositoryPath, RunId runId, BuildToolRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Timeout)
            {
                throw new OperationCanceledException();
            }

            return Task.FromResult(new ValidationToolResult("build-1", ValidationInvocationKind.Build, ValidationAuthority.Exploratory, true, request.TargetPath, ["build", request.TargetPath], [], "build complete", 0, TimeSpan.Zero, false, false));
        }

        public Task<ValidationToolResult> AnalyzeAsync(string repositoryPath, RunId runId, AnalyzerToolRequest request, CancellationToken cancellationToken = default) => throw new OperationCanceledException();

        public Task<ValidationToolResult> CheckFormatAsync(string repositoryPath, RunId runId, FormatCheckRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<NuGetDependencyHealthResult> InspectPackagesAsync(string repositoryPath, RunId runId, NuGetDependencyHealthRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<DiagnosticQueryResult> QueryDiagnosticsAsync(string repositoryPath, DiagnosticQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TestDiscoveryResult> DiscoverTestsAsync(string repositoryPath, RunId runId, TestDiscoveryRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public string ResolveTestProjectPath(string repositoryPath, DiscoveredTestId testId) => "Example.csproj";

        public Task<TargetedTestResult> RunTargetedTestAsync(string repositoryPath, RunId runId, TargetedTestRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var test = new DiscoveredTest(request.TestId, "Example.Test", "Example.csproj", null, "Example", "Test", new Dictionary<string, string>());
            return Task.FromResult(new TargetedTestResult(test, "FullyQualifiedName=Example.Test", ValidationAuthority.Exploratory, TestOutcome.Passed, 1, 0, 0, string.Empty, TimeSpan.Zero, false, false, []));
        }
    }

    private sealed class FailingReceiptStore : IMutationEffectStore
    {
        private readonly IMutationEffectStore _store;

        public FailingReceiptStore(IMutationEffectStore store)
        {
            _store = store;
        }

        public Task<bool> TryBeginEffectAsync(MutationEffectRecord record, CancellationToken cancellationToken = default) => _store.TryBeginEffectAsync(record, cancellationToken);

        public Task<MutationEffectRecord?> GetEffectAsync(Guid effectId, CancellationToken cancellationToken = default) => _store.GetEffectAsync(effectId, cancellationToken);

        public Task CompleteEffectAsync(Guid effectId, SourceEditReceipt receipt, CancellationToken cancellationToken = default) => _store.CompleteEffectAsync(effectId, receipt, cancellationToken);

        public Task<IReadOnlyList<MutationEffectRecord>> GetUnresolvedEffectsAsync(string repositoryIdentity, CancellationToken cancellationToken = default) => _store.GetUnresolvedEffectsAsync(repositoryIdentity, cancellationToken);

        public IAsyncEnumerable<MutationEffectRecord> ReadRunEffectsAsync(SessionId sessionId, RunId runId, CancellationToken cancellationToken = default) => throw new IOException("Cumulative evidence unavailable");

        public Task<IReadOnlyList<MutationCreationContent>?> GetCreationContentAsync(Guid effectId, CancellationToken cancellationToken = default) => _store.GetCreationContentAsync(effectId, cancellationToken);

        public IAsyncEnumerable<MutationEffectRecord> ReadUnresolvedEffectsAsync(string repositoryIdentity, CancellationToken cancellationToken = default) => _store.ReadUnresolvedEffectsAsync(repositoryIdentity, cancellationToken);
    }
}
