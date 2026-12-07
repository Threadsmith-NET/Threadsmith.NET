namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
    /// <summary>Queries immutable snapshots through a fake external analyzer; no files, clocks or processes are used.</summary>
    [Fact]
    public static async Task RetainedEditDiagnosticsPageExactRevisionWithFiltersWithoutRunningValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var sessionId = SessionId.New();
        var runId = RunId.New();
        var workspaceId = WorkspaceId.New();
        var finding = new SourceEditDiagnostic("CS0246", "Missing reference", "Example.cs", 1, "Example", "net10.0", "unknown");
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            Revision = 81,
            CommittedGeneration = 144,
            ProjectsAnalyzed = 70,
            ProjectsInScope = 70,
            CurrentErrors = 132,
            CurrentWarnings = 0,
            Diagnostics = [finding with { Code = "OTHER" }, .. Enumerable.Range(1, 130).Select(line => finding with { Line = line }), finding with { File = "../Outside.cs" }],
        };
        var analyzer = new QueryAnalyzer(sessionId, runId, workspaceId, analysis);
        var tool = new DiagnosticQueryTool(new ReceiptValidationService(), TestPromptLoader.Instance, editAnalyzer: analyzer);
        var context = new ToolExecutionContext(ToolInvocationId.New(), sessionId, RunId.New(), new()
        {
            RepositoryPath = Path.Combine(Path.GetTempPath(), "threadsmith-diagnostic-query-" + Guid.NewGuid().ToString("N")),
            WorkspaceId = workspaceId,
            RequestedBy = "model",
            TrustLevel = RepositoryTrustLevel.TrustedRead,
        });
        var input = new DiagnosticQueryInput { EditEffectId = analysis.EffectId, EditRevision = analysis.Revision, RunId = runId.Value, Project = "Example", File = "Example.cs", Code = "CS0246" };

        var first = await tool.ExecuteAsync(input, context, ct);
        var second = await tool.ExecuteAsync(input with { DiagnosticOffset = first.Value.NextDiagnosticOffset!.Value }, context, ct);
        var last = await tool.ExecuteAsync(input with { DiagnosticOffset = second.Value.NextDiagnosticOffset!.Value }, context, ct);

        Assert.Null(first.Value.Total);
        Assert.Equal(63, first.Value.EditAnalysis!.Diagnostics.Count);
        Assert.Equal(64, first.Value.NextDiagnosticOffset);
        Assert.Equal(64, second.Value.EditAnalysis!.Diagnostics[0].Line);
        Assert.Equal(130, last.Value.EditAnalysis!.Diagnostics[^1].Line);
        Assert.Null(last.Value.NextDiagnosticOffset);
        Assert.Equal(132, first.Value.EditAnalysis.CurrentErrors);
        Assert.True(first.IsTruncated);
        Assert.True(Encoding.UTF8.GetByteCount(first.ModelResultContent!) <= SourceEditAnalysisProjection.MaximumFeedbackBytes);
        using var projected = JsonDocument.Parse(first.ModelResultContent!);
        Assert.Equal(JsonValueKind.Null, projected.RootElement.GetProperty("OmittedDiagnosticCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, projected.RootElement.GetProperty("TotalMatchingDiagnostics").ValueKind);
        Assert.Equal(analysis.Diagnostics, analyzer.Analysis.Diagnostics);

        // Remove the file filter without broadening authorization beyond the repository.
        var unrestricted = await tool.ExecuteAsync(input with { File = null, DiagnosticOffset = 128 }, context, ct);
        Assert.Equal(3, unrestricted.Value.EditAnalysis!.Diagnostics.Count);
        Assert.DoesNotContain(unrestricted.Value.EditAnalysis.Diagnostics, item => item.File == "../Outside.cs");

        await Assert.ThrowsAsync<ToolArgumentValidationException>(() => tool.ExecuteAsync(input with { EditRevision = 80 }, context, ct));
        await Assert.ThrowsAsync<ToolArgumentValidationException>(() => tool.ExecuteAsync(input with { RunId = Guid.NewGuid() }, context, ct));
        await Assert.ThrowsAsync<ToolArgumentValidationException>(() => tool.ExecuteAsync(input, context with { SessionId = SessionId.New() }, ct));
        await Assert.ThrowsAsync<ToolArgumentValidationException>(() => tool.ExecuteAsync(input, context with { Invocation = context.Invocation with { WorkspaceId = WorkspaceId.New() } }, ct));
        await Assert.ThrowsAsync<ToolArgumentValidationException>(() => tool.ExecuteAsync(input, context with { Invocation = context.Invocation with { IsChildAgent = true } }, ct));
    }

    /// <summary>Same-run and carried ordinary-run feedback preserve the analyzer owner through consumption and recovery.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public static async Task RetainedEditDiagnosticsRecoverAfterAutomaticFeedbackFlood(bool carriedFeedback, bool completesDuringResponse)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var analyzer = new AdvisoryAnalyzer([]) { PendingAnalyzers = carriedFeedback };
        var edits = fixture.CreateApplication(analyzer: analyzer);
        var provider = new FeedbackRecoveryProvider
        {
            CarriedFeedbackRunId = carriedFeedback ? fixture.RunId : null,
            FeedbackInitiallyPending = completesDuringResponse,
            FeedbackObserved = () =>
            {
                if (carriedFeedback)
                {
                    Assert.Null(edits.TakeFeedback(fixture.SessionId, fixture.RunId));
                }
            },
        };
        var sanitizer = new SecretOutputSanitizer();
        var registry = new ToolRegistry([
            new SourceEditTool(edits, TestPromptLoader.Instance),
            new DiagnosticQueryTool(new ReceiptValidationService(), TestPromptLoader.Instance, editAnalyzer: analyzer),
        ]);
        var clock = new FakeTimeProvider();
        var pipeline = new ToolInvocationPipeline(registry, new DefaultPolicyEngine(), new UnexpectedApproval(), fixture.Events, sanitizer, NullLogger<ToolInvocationPipeline>.Instance, timeProvider: clock);
        var evidence = new EvidenceStore(fixture.Events, sanitizer);
        var assembler = new ContextAssembler(evidence, new TokenEstimator(), new ContextPolicy(), new PromptAppendLoader(sanitizer), sanitizer, fixture.Events, TestPromptLoader.Instance);
        var feedbackPublished = false;
        void PublishFeedbackFlood()
        {
            var latest = Assert.IsType<SourceEditAnalysis>(analyzer.Latest);
            feedbackPublished = true;
            analyzer.Publish(latest with
            {
                Revision = latest.Revision + 1,
                CurrentErrors = 19686,
                ErrorComparisonAvailable = false,
                Analyzers = new(),
                Diagnostics = Enumerable.Range(1, 19686).Select(line => new SourceEditDiagnostic("CS0246", "Missing reference", "Example.cs", line, "Example", "net10.0", "unknown")).ToArray(),
            });
        }

        // Publish the flood at the selected response boundary for same-run or carried feedback.
        provider.FirstResponseObserved = completesDuringResponse ? PublishFeedbackFlood : null;
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            if (item is ToolInvocationCompleted { Succeeded: true } && !feedbackPublished && analyzer.Latest is { CommittedGeneration: not null })
            {
                PublishFeedbackFlood();
            }

            return Task.CompletedTask;
        });
        if (carriedFeedback)
        {
            await edits.HandleAsync(fixture.Replace("Example", "Changed", false), ct);
            edits.CompleteRun(fixture.RunId);
            if (!completesDuringResponse)
            {
                PublishFeedbackFlood();
            }
        }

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
            correctiveMessages: new CorrectiveMessageFactory(TestPromptLoader.Instance),
            prompts: TestPromptLoader.Instance,
            sourceEdits: edits,
            outputClock: clock);
        sessions.RegisterRestoredSession(fixture.SessionId);

        var run = await sessions.HandleAsync(new SubmitRequestCommand(fixture.SessionId, "Apply the edit and inspect feedback."), ct);
        Assert.Equal(carriedFeedback, await sessions.HandleAsync(new WaitForRunCommand(run), ct));

        Assert.Equal(carriedFeedback && !completesDuringResponse ? 2 : 3, provider.RequestCount);
        Assert.Equal(19686, analyzer.Latest!.Diagnostics.Count);
        Assert.Equal("class Changed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
    }

    private sealed class FeedbackRecoveryProvider : IModelProvider
    {
        public int RequestCount { get; private set; }

        public RunId? CarriedFeedbackRunId { get; init; }

        public bool FeedbackInitiallyPending { get; init; }

        public Action? FirstResponseObserved { get; set; }

        public Action? FeedbackObserved { get; init; }

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.CompletedTask;
            RequestCount++;
            if (RequestCount == 1 && CarriedFeedbackRunId is null)
            {
                yield return new() { Output = new ToolRequestModelOutput("edit_source", "{\"rationale\":\"Apply edit\",\"mutations\":[{\"type\":\"ReplaceText\",\"relativePath\":\"Example.cs\",\"expectedText\":\"Example\",\"replacementText\":\"Changed\"}]}"), FinishReason = ModelFinishReason.ToolCalls };
            }
            else if (RequestCount == 1 && FeedbackInitiallyPending)
            {
                FirstResponseObserved?.Invoke();
                yield return new() { Text = "The prior edit's checks are still pending.", FinishReason = ModelFinishReason.Stop };
            }
            else if (RequestCount == (CarriedFeedbackRunId is null || FeedbackInitiallyPending ? 2 : 1))
            {
                var content = Assert.Single(request.Messages, message => message.SectionId == "source-edit-feedback").GetModelVisibleContent();
                using var feedback = JsonDocument.Parse(content[content.IndexOf('{', StringComparison.Ordinal)..]);
                Assert.Equal(19686, feedback.RootElement.GetProperty("CurrentErrors").GetInt32());
                Assert.Equal(19685, feedback.RootElement.GetProperty("OmittedDiagnosticCount").GetInt32());
                Assert.True(Encoding.UTF8.GetByteCount(feedback.RootElement.GetRawText()) <= SourceEditAnalysisProjection.MaximumFeedbackBytes);
                var recovery = feedback.RootElement.GetProperty("Recovery");
                if (CarriedFeedbackRunId is { } originalRunId)
                {
                    Assert.Equal(originalRunId.Value, recovery.GetProperty("runId").GetGuid());
                    Assert.NotEqual(originalRunId, request.RunId);
                }

                FeedbackObserved?.Invoke();
                yield return new()
                {
                    Output = new ToolRequestModelOutput("diagnostic_query", JsonSerializer.Serialize(new
                    {
                        editEffectId = recovery.GetProperty("editEffectId").GetGuid(),
                        editRevision = recovery.GetProperty("editRevision").GetInt64(),
                        runId = recovery.GetProperty("runId").GetGuid(),
                        diagnosticOffset = 19685,
                        code = "CS0246",
                    })),
                    FinishReason = ModelFinishReason.ToolCalls,
                };
            }
            else
            {
                var result = Assert.Single(request.Messages, message => message.Role == ModelMessageRole.Tool && message.ToolName == "diagnostic_query");
                Assert.False(result.IsError);
                using var page = JsonDocument.Parse(result.GetModelVisibleContent());
                Assert.Equal(19686, page.RootElement.GetProperty("Diagnostics")[0].GetProperty("Line").GetInt32());
                yield return new() { Text = "Validation remains incomplete: compiler errors have unknown origin.", FinishReason = ModelFinishReason.Stop };
            }
        }
    }

    private sealed class QueryAnalyzer : ISourceEditAnalyzer
    {
        private readonly SessionId _sessionId;
        private readonly RunId _runId;
        private readonly WorkspaceId _workspaceId;

        public QueryAnalyzer(SessionId sessionId, RunId runId, WorkspaceId workspaceId, SourceEditAnalysis analysis)
        {
            _sessionId = sessionId;
            _runId = runId;
            _workspaceId = workspaceId;
            Analysis = analysis;
        }

        public SourceEditAnalysis Analysis { get; }

        public SourceEditAnalysis? GetLatestAnalysis(SessionId sessionId, RunId runId, WorkspaceId workspaceId, Guid effectId) =>
            sessionId == _sessionId && runId == _runId && workspaceId == _workspaceId && effectId == Analysis.EffectId ? Analysis : null;

        public bool HasSemanticInputs(WorkspaceId workspaceId, string repositoryPath, MutationEffectSnapshot snapshot) => throw new NotSupportedException();

        public Task<SourceEditAnalysis?> AnalyzeCandidateAsync(ApplySourceEditCommand command, string repositoryPath, MutationEffectSnapshot snapshot, TimeSpan immediateAllowance, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void ConfirmApplied(WorkspaceId workspaceId, Guid effectId) => throw new NotSupportedException();

        public void DiscardCandidate(WorkspaceId workspaceId, Guid effectId) => throw new NotSupportedException();
    }
}
