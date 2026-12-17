namespace Threadsmith.ModelTooling.Tests.DotNet;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Xunit;

public static class ValidationBaselineRecoveryTests
{
    [Fact]
    public static async Task Checkpoint_accepts_selected_warnings_without_claiming_an_applied_edit()
    {
        // Arrange an in-memory compiler workspace with a selected warning and no analyzers.
        await using var fixture = new Fixture();

        // Act through the production check workers and acceptance boundary.
        var result = await fixture.RecoverAsync(TestContext.Current.CancellationToken);

        // Assert that findings remain visible, with no synthetic edit or committed generation.
        Assert.True(result.Established, result.Detail);
        var analysis = Assert.IsType<SourceEditAnalysis>(result.Analysis);
        Assert.Equal(1, analysis.CurrentWarnings);
        Assert.Equal("initial", Assert.Single(analysis.Diagnostics).Origin);
        Assert.Equal(Guid.Empty, analysis.EffectId);
        Assert.Null(analysis.CommittedGeneration);
        Assert.Contains("does not validate earlier edits", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public static async Task Later_edits_keep_new_warnings_introduced_after_the_checkpoint()
    {
        // Arrange an accepted checkpoint, then add another selected warning.
        await using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await fixture.RecoverAsync(ct)).Established);
        const string changed = "#warning accepted\n#warning introduced\n";
        var first = await fixture.AnalyzeAsync(changed, ct);
        Assert.Contains(first.Diagnostics, diagnostic => diagnostic.Origin == "introduced");
        fixture.PublishCandidate();

        // Act on the same final findings in a later edit.
        var later = await fixture.AnalyzeAsync(changed + "// later edit\n", ct);

        // Assert that a preceding finding does not become part of the initial checkpoint.
        Assert.Contains(later.Diagnostics, diagnostic => diagnostic.Message.Contains("accepted", StringComparison.Ordinal) && diagnostic.Origin == "initial");
        Assert.Contains(later.Diagnostics, diagnostic => diagnostic.Message.Contains("introduced", StringComparison.Ordinal) && diagnostic.Origin == "introduced");
    }

    [Fact]
    public static async Task Enabled_analyzers_accept_only_checkpoint_findings_and_keep_later_origins()
    {
        // Arrange one selected compiler warning and one analyzer warning in the loaded document.
        await using var fixture = new Fixture(analyzersEnabled: true, includeAnalyzer: true);
        var ct = TestContext.Current.CancellationToken;
        var checkpoint = await fixture.RecoverAsync(ct);
        Assert.True(checkpoint.Established, checkpoint.Detail);
        var accepted = Assert.IsType<SourceEditAnalysis>(checkpoint.Analysis);
        Assert.Equal("completed", accepted.Analyzers.Status);
        Assert.Equal("initial", Assert.Single(accepted.Diagnostics, diagnostic => diagnostic.Producer == "analyzer").Origin);

        // Add a new finding, publish that candidate, and then make another ordinary edit.
        const string changed = "#warning accepted\n#warning introduced\n";
        _ = await fixture.AnalyzeAsync(changed, ct);
        fixture.PublishCandidate();
        var later = await fixture.AnalyzeAsync(changed + "// later\n", ct);

        // Assert that analyzer origins follow the accepted checkpoint, not the preceding edit.
        Assert.Contains(later.Diagnostics, diagnostic => diagnostic.Producer == "analyzer" && diagnostic.Message == "accepted" && diagnostic.Origin == "initial");
        Assert.Contains(later.Diagnostics, diagnostic => diagnostic.Producer == "analyzer" && diagnostic.Message == "introduced" && diagnostic.Origin == "introduced");
    }

    [Fact]
    public static async Task Ordinary_graph_refresh_does_not_accept_a_new_baseline()
    {
        // Arrange an accepted checkpoint followed by the normal graph-replacement reset.
        await using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await fixture.RecoverAsync(ct)).Established);
        fixture.ResetGraphEvidence();

        // Act through ordinary edit analysis, without the recovery command.
        var result = await fixture.AnalyzeAsync("#warning accepted\n// refreshed\n", ct);

        // Assert that the graph reset cannot seed new initial origins.
        Assert.Equal("unknown", Assert.Single(result.Diagnostics).Origin);
    }

    [Fact]
    public static async Task Failed_fresh_checks_do_not_replace_the_checkpoint()
    {
        // Arrange one checkpoint and a compiler publication failure in a later recovery.
        var fail = false;
        await using var fixture = new Fixture(
            analyzersEnabled: true,
            includeAnalyzer: true,
            projectObserver: (_, _) => fail ? throw new InvalidOperationException("Test failure") : Task.CompletedTask);
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await fixture.RecoverAsync(ct)).Established);
        fixture.SetSource("#warning accepted\n#warning introduced\n");
        fail = true;

        // Act with failed fresh checks, then analyze an ordinary later edit.
        var recovery = await fixture.RecoverAsync(ct);
        fail = false;
        var later = await fixture.AnalyzeAsync("#warning accepted\n#warning introduced\n// later\n", ct);

        // Assert that neither compiler nor staged analyzer evidence accepted the second warning.
        Assert.False(recovery.Established);
        Assert.Contains(later.Diagnostics, diagnostic => diagnostic.Producer == "compiler" && diagnostic.Message.Contains("introduced", StringComparison.Ordinal) && diagnostic.Origin == "introduced");
        Assert.Contains(later.Diagnostics, diagnostic => diagnostic.Producer == "analyzer" && diagnostic.Message == "introduced" && diagnostic.Origin == "introduced");
    }

    [Fact]
    public static async Task Cancellation_at_the_project_boundary_does_not_accept_origins()
    {
        // Arrange a project barrier, not a timed wait.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = false;
        await using var fixture = new Fixture(projectObserver: async (_, token) =>
        {
            if (block)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        });
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await fixture.RecoverAsync(ct)).Established);
        fixture.SetSource("#warning accepted\n#warning introduced\n");
        block = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Cancel only after fresh project work reaches its publication boundary.
        var recovery = fixture.RecoverAsync(cancellation.Token);
        await entered.Task.WaitAsync(ct);
        await cancellation.CancelAsync();
#pragma warning disable VSTHRD003 // This test starts recovery above and owns its cancellation and completion.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery);
#pragma warning restore VSTHRD003
        block = false;
        var later = await fixture.AnalyzeAsync("#warning accepted\n#warning introduced\n// later\n", ct);

        // Assert that cancellation did not accept the second warning.
        Assert.Contains(later.Diagnostics, diagnostic => diagnostic.Message.Contains("introduced", StringComparison.Ordinal) && diagnostic.Origin == "introduced");
    }

    [Fact]
    public static async Task Truncated_checks_are_not_accepted()
    {
        await using var truncated = new Fixture(maximumRetained: 1);
        truncated.SetSource("#warning first\n#warning second\n");
        var bounded = await truncated.RecoverAsync(TestContext.Current.CancellationToken);
        Assert.False(bounded.Established);
        Assert.True(Assert.IsType<SourceEditAnalysis>(bounded.Analysis).DiagnosticsTruncated);
    }

    [Fact]
    public static async Task Recovery_does_not_carry_unrelated_projects_or_documents_into_later_edits()
    {
        // Seed a real sibling edit and the conservative scope left by a graph replacement.
        var ct = TestContext.Current.CancellationToken;
        var visits = new ConcurrentQueue<string>();
        await using var fixture = new Fixture(analyzersEnabled: true, includeAnalyzer: true, visit: visits.Enqueue);
        fixture.AddSibling();
        fixture.AddProject(new MemoryAnalyzerReference(visits.Enqueue));
        _ = await fixture.AnalyzeAsync("// previous edit\n", "Sibling.cs", ct);
        fixture.PublishCandidate();
        fixture.ResetGraphEvidence();
        visits.Clear();

        // The checkpoint must check every loaded document, including the unrelated project.
        var checkpoint = await fixture.RecoverAsync(ct);
        Assert.True(checkpoint.Established, checkpoint.Detail);
        Assert.Equal(3, visits.Distinct().Count());
        visits.Clear();

        // A new ordinary edit must visit only its own document and keep the checkpoint origin.
        var later = await fixture.AnalyzeAsync("#warning accepted\n// later\n", ct);
        Assert.Equal(1, later.ProjectsInScope);
        Assert.Equal(1, later.Analyzers.DocumentsInScope);
        Assert.Equal("Source.cs", Assert.Single(visits.Distinct()));
        Assert.Equal("initial", Assert.Single(later.Diagnostics, item => item.Producer == "analyzer").Origin);

        // Real edits made since acceptance are still carried into subsequent checks.
        fixture.PublishCandidate();
        visits.Clear();
        var next = await fixture.AnalyzeAsync("// second edit\n", "Sibling.cs", ct);
        Assert.Equal(2, next.Analyzers.DocumentsInScope);
        Assert.Contains("Source.cs", visits);
        Assert.DoesNotContain("Other1.cs", visits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task Healthy_empty_analyzer_groups_are_not_missing_coverage(bool mixed)
    {
        // The owner has no analyzers; the optional second project does.
        await using var fixture = new Fixture(analyzersEnabled: true);
        if (mixed)
        {
            fixture.AddProject(new MemoryAnalyzerReference());
        }

        // Verify discovery is distinguished from actual document execution.
        var checkpoint = await fixture.RecoverAsync(TestContext.Current.CancellationToken);
        Assert.True(checkpoint.Established, checkpoint.Detail);
        var analysis = Assert.IsType<SourceEditAnalysis>(checkpoint.Analysis);
        Assert.Equal(mixed ? "completed" : "skipped", analysis.Analyzers.Status);
        Assert.Equal(mixed ? 2 : 1, analysis.Analyzers.DocumentsInScope);
        Assert.Equal(mixed ? 1 : 0, analysis.Analyzers.DocumentsAnalyzed);
        Assert.Equal(1, analysis.Analyzers.DocumentsWithoutApplicableAnalyzers);
        Assert.Equal("initial", Assert.Single(analysis.Diagnostics).Origin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task Failed_analyzer_group_is_not_accepted_as_empty(bool failedDiscovery)
    {
        // Pair a healthy empty group with a second group that fails discovery or execution.
        await using var fixture = new Fixture(analyzersEnabled: true);
        fixture.AddProject(failedDiscovery
            ? new UnavailableAnalyzerReference()
            : new MemoryAnalyzerReference(_ => throw new InvalidOperationException("Test analyzer failure")));

        // A healthy compiler cannot compensate for missing analyzer evidence.
        var result = await fixture.RecoverAsync(TestContext.Current.CancellationToken);
        Assert.False(result.Established);
        var analysis = Assert.IsType<SourceEditAnalysis>(result.Analysis);
        Assert.True(analysis.CompilerCompletedSuccessfully);
        Assert.Equal("failed", analysis.Analyzers.Status);
        Assert.NotNull(analysis.Analyzers.FailureReason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public static async Task Exceeding_configured_or_hard_project_capacity_preserves_checkpoint(int configuredLimit)
    {
        // Accept one project, then exceed the active bound by exactly one instance.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new Fixture(maximumCachedProjects: configuredLimit);
        Assert.True((await fixture.RecoverAsync(ct)).Established);
        var limit = configuredLimit == 0 ? SemanticEngine.MaximumCompilerCachedProjects : configuredLimit;
        for (var index = 0; index < limit; index++)
        {
            fixture.AddProject();
        }

        // Refusal happens before checking any oversized scope.
        var refused = await fixture.RecoverAsync(ct);
        Assert.False(refused.Established);
        Assert.Null(refused.Analysis);
        Assert.Contains("project scope exceeds", refused.Detail, StringComparison.Ordinal);
        await AssertCheckpointPreservedAsync(fixture, false, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task Excess_distinct_origins_reject_complete_untruncated_results(bool analyzer)
    {
        // Exceed only the selected producer's fingerprint map, not report retention.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new Fixture(analyzersEnabled: analyzer, includeAnalyzer: analyzer);
        Assert.True((await fixture.RecoverAsync(ct)).Established);
        const int count = SemanticEngine.MaximumCompilerCachedFindingsPerSlot + 1;
        var prefix = analyzer ? "//marker " : "#warning ";
        fixture.SetSource(string.Concat(Enumerable.Range(0, count).Select(index => $"{prefix}distinct{index}\n")));

        // The worker must finish and deliver the complete findings before acceptance fails.
        var refused = await fixture.RecoverAsync(ct);
        Assert.False(refused.Established);
        var analysis = Assert.IsType<SourceEditAnalysis>(refused.Analysis);
        Assert.True(analysis.CompilerCompletedSuccessfully);
        Assert.False(analysis.DiagnosticsTruncated);
        Assert.Equal(count, analysis.Diagnostics.Count);
        Assert.Equal(analyzer ? count : 0, analysis.Analyzers.ReportableFindings);
        Assert.Equal(analyzer ? 0 : count, analysis.CurrentWarnings);
        await AssertCheckpointPreservedAsync(fixture, analyzer, ct);
    }

    private static async Task AssertCheckpointPreservedAsync(Fixture fixture, bool analyzer, CancellationToken cancellationToken)
    {
        // The immediately preceding snapshot already contains the new warning, unlike the checkpoint.
        const string text = "#warning accepted\n#warning introduced\n";
        fixture.SetSource(text);
        var later = await fixture.AnalyzeAsync(text + "// later\n", cancellationToken);
        Assert.Equal(analyzer ? 4 : 2, later.Diagnostics.Count);
        Assert.All(later.Diagnostics, item => Assert.Equal(item.Message.Contains("accepted", StringComparison.Ordinal) ? "initial" : "introduced", item.Origin));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly AdhocWorkspace _workspace = new();
        private readonly DomainEventStream _events = new();
        private readonly SemanticEngine _engine;
        private readonly DocumentId _document;
        private readonly SessionId _session = SessionId.New();
        private readonly RunId _run = RunId.New();
        private readonly string _root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "threadsmith-baseline-memory"));
        private readonly bool _analyzersEnabled;
        private Solution _solution;
        private Guid _effect;

        public Fixture(
            int maximumRetained = 0,
            bool analyzersEnabled = false,
            bool includeAnalyzer = false,
            Func<Guid, CancellationToken, Task>? projectObserver = null,
            int maximumCachedProjects = 0,
            Action<string>? visit = null)
        {
            // Install only in-memory compiler inputs. No solution load, restore, analyzer DLL or file read is needed.
            _analyzersEnabled = analyzersEnabled;
            var project = ProjectId.CreateNewId();
            _document = DocumentId.CreateNewId(project);
            _solution = _workspace.CurrentSolution.AddProject(project, "Owner", "Owner", LanguageNames.CSharp)
                .WithProjectCompilationOptions(project, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .AddDocument(_document, "Source.cs", SourceText.From("#warning accepted\n"), filePath: Path.Combine(_root, "Source.cs"));
            if (includeAnalyzer)
            {
                _solution = _solution.AddAnalyzerReference(project, new MemoryAnalyzerReference(visit));
            }

            _engine = new SemanticEngine(_events, NullLogger<SemanticEngine>.Instance, new MemoryPrompts(), resourceLimits: new()
            {
                EditAnalysis = new()
                {
                    CompilerWarningIds = ["CS1030"],
                    Analyzers = new() { Enabled = analyzersEnabled },
                    MaximumRetainedDiagnostics = maximumRetained,
                    MaximumCachedProjects = maximumCachedProjects,
                    CandidateLifetimeMilliseconds = Timeout.Infinite,
                },
            })
            {
                EditProjectAnalysisObserver = projectObserver,
            };

            // Existing compiler orchestration has no public in-memory load API. Seed its two input owners only.
            SetField("_solution", _solution);
            SetField("_preparation", new SemanticCompilationCoordinator(
                _solution,
                new SemanticPreparationLimits(),
                _solution.ProjectIds.ToHashSet(),
                (id, _) => Task.FromResult(new SemanticPreparationOutcome(id, true)),
                (_, _, _) => Task.CompletedTask));
        }

        public Task<ValidationBaselineRecoveryResult> RecoverAsync(CancellationToken cancellationToken)
            => _engine.RecoverValidationBaselineAsync(_session, _root, accept => accept(), cancellationToken);

        public void AddSibling()
        {
            _solution = _solution.AddDocument(DocumentId.CreateNewId(_document.ProjectId), "Sibling.cs", SourceText.From("// sibling\n"), filePath: Path.Combine(_root, "Sibling.cs"));
            SetField("_solution", _solution);
        }

        public void AddProject(AnalyzerReference? analyzer = null)
        {
            // Supply an independent project with one source document and no compiler findings.
            var id = ProjectId.CreateNewId();
            var name = $"Other{_solution.ProjectIds.Count}";
            _solution = _solution.AddProject(id, name, name, LanguageNames.CSharp)
                .WithProjectCompilationOptions(id, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .AddDocument(DocumentId.CreateNewId(id), name + ".cs", SourceText.From("// other\n"), filePath: Path.Combine(_root, name + ".cs"));

            // Use the same in-memory analyzer boundary as the primary project.
            if (analyzer is not null)
            {
                _solution = _solution.AddAnalyzerReference(id, analyzer);
            }

            SetField("_solution", _solution);
        }

        public Task<SourceEditAnalysis> AnalyzeAsync(string text, CancellationToken cancellationToken)
            => AnalyzeAsync(text, "Source.cs", cancellationToken);

        public async Task<SourceEditAnalysis> AnalyzeAsync(string text, string path, CancellationToken cancellationToken)
        {
            // Admit exact candidate bytes through the existing writer-analysis contract.
            var bytes = Encoding.UTF8.GetBytes(text);
            _effect = Guid.NewGuid();
            var command = new ApplySourceEditCommand(_session, _run, WorkspaceId.New(), _effect, new MutationProposalSet { Mutations = [], Rationale = "Test exact compiler candidate" });
            var snapshot = new MutationEffectSnapshot(
                MutationSetId.New(),
                [],
                [new(path, null, Convert.ToHexString(SHA256.HashData(bytes))) { FinalBytes = bytes }]);

            // Observe the actual terminal phase, not a successful-work wall-clock allowance.
            var completed = new TaskCompletionSource<SourceEditAnalysis>(TaskCreationOptions.RunContinuationsAsynchronously);
            var terminalCheck = _analyzersEnabled ? "advisory edit analyzers" : "advisory edit analysis";
            await using var subscription = _events.Subscribe((item, _) =>
            {
                if (item is SemanticCheckCompleted { Analysis: { } analysis } check
                    && check.CheckName == terminalCheck && analysis.EffectId == command.EffectId)
                {
                    completed.TrySetResult(analysis);
                }

                return Task.CompletedTask;
            });
            _ = await _engine.AnalyzeCandidateAsync(command, _root, snapshot, TimeSpan.Zero, cancellationToken);
            return await completed.Task.WaitAsync(cancellationToken);
        }

        public void PublishCandidate()
        {
            _solution = _engine.CaptureEditCandidateSnapshot(_effect);
            SetField("_solution", _solution);
            _engine.ConfirmEditApplied(_effect);
        }

        public void SetSource(string text)
        {
            _solution = _solution.WithDocumentText(_document, SourceText.From(text));
            SetField("_solution", _solution);
        }

        public void ResetGraphEvidence()
            => typeof(SemanticEngine).GetMethod("ResetEditAnalysisInputs", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_engine, null);

        public async ValueTask DisposeAsync()
        {
            await _engine.DisposeAsync();
            await _events.DisposeAsync();
            _workspace.Dispose();
        }

        private void SetField(string name, object value)
            => typeof(SemanticEngine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_engine, value);
    }

    private sealed class UnavailableAnalyzerReference : AnalyzerReference
    {
        public override string FullPath => string.Empty;

        public override object Id => this;

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => throw new InvalidOperationException("Test reference failure");

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
    }

    private sealed class MemoryAnalyzerReference : AnalyzerReference
    {
        private readonly Action<string>? _visit;

        public MemoryAnalyzerReference(Action<string>? visit = null)
        {
            _visit = visit;
        }

        public override string FullPath => string.Empty;

        public override object Id => this;

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [new MarkerAnalyzer(_visit)];

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => language == LanguageNames.CSharp ? GetAnalyzersForAllLanguages() : [];
    }

#pragma warning disable RS1001 // Supplied directly by the in-memory reference; not a discoverable compiler extension.
    private sealed class MarkerAnalyzer : DiagnosticAnalyzer
    {
#pragma warning disable RS2008 // In-memory fixture rule; no analyzer package is shipped.
        private static readonly DiagnosticDescriptor _rule = new("BASE001", "Marker", "{0}", "Test", Microsoft.CodeAnalysis.DiagnosticSeverity.Warning, isEnabledByDefault: true);
#pragma warning restore RS2008

        private readonly Action<string>? _visit;

        public MarkerAnalyzer(Action<string>? visit)
        {
            _visit = visit;
        }

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [_rule];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxTreeAction(tree =>
            {
                // Record actual tree execution; comment markers isolate analyzer-only findings.
                _visit?.Invoke(Path.GetFileName(tree.Tree.FilePath));
                foreach (var line in tree.Tree.GetText(tree.CancellationToken).Lines)
                {
                    var text = line.ToString();
                    if (text.StartsWith("#warning ", StringComparison.Ordinal) || text.StartsWith("//marker ", StringComparison.Ordinal))
                    {
                        tree.ReportDiagnostic(Microsoft.CodeAnalysis.Diagnostic.Create(_rule, Location.Create(tree.Tree, line.Span), text[9..]));
                    }
                }
            });
        }
    }

#pragma warning restore RS1001

    private sealed class MemoryPrompts : IPromptLoader
    {
        public string Get(string promptFileName) => promptFileName;

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => promptFileName;
    }
}
