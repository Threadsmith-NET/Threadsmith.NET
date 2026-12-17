namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Xunit;

/// <summary>Verifies producer-isolated semantic completion messages and combined final evidence.</summary>
public static class SemanticFeedbackScopeTests
{
    /// <summary>Each completion gets its own display budget; finalized feedback preserves both producers.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void ProducerSelectionPrecedesDisplayBounds(bool analyzer)
    {
        var compiler = Finding("CS0001", "compiler", DiagnosticSeverity.Warning);
        var analyzerFinding = Finding("AN0001", "analyzer", DiagnosticSeverity.Info);
        var analysis = CleanAnalysis() with
        {
            CurrentWarnings = 1,
            OutputFiltered = !analyzer,
            Omissions = ["Compiler omission", "Second compiler omission"],
            Analyzers = new() { Status = "completed", DocumentsAnalyzed = 1, DocumentsInScope = 1, ReportableFindings = 1, OutputFiltered = analyzer, Omissions = ["Analyzer omission", "Second analyzer omission"] },
            Diagnostics = analyzer ? [compiler, analyzerFinding] : [analyzerFinding, compiler],
        };
        var limits = new TuiResourceLimits { MaximumEditAnalysisFindings = 1, MaximumEditAnalysisOmissions = 1 };

        var (text, disclosure) = Project(Completion(analysis, analyzer), limits);

        Assert.Contains(analyzer ? "AN0001" : "CS0001", text, StringComparison.Ordinal);
        Assert.DoesNotContain(analyzer ? "CS0001" : "AN0001", text, StringComparison.Ordinal);
        Assert.Contains(analyzer ? "Analyzer omission" : "Compiler omission", text, StringComparison.Ordinal);
        Assert.DoesNotContain(analyzer ? "Compiler omission" : "Analyzer omission", text, StringComparison.Ordinal);
        Assert.Contains("1 additional omissions", text, StringComparison.Ordinal);
        Assert.Contains("exclusions filtered", text, StringComparison.Ordinal);
        Assert.Contains("exclusions apply", disclosure.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Findings shown are bounded", text, StringComparison.Ordinal);
        Assert.DoesNotContain("limited findings", disclosure.Summary, StringComparison.Ordinal);

        // Project finalized evidence separately to verify both producers survive consolidation.
        var finalized = new DiagnosticObserved(SessionId.New(), DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", "Feedback") { EditAnalysis = analysis };
        var (combinedText, combinedDisclosure) = Project(finalized);
        Assert.Contains("CS0001", combinedText, StringComparison.Ordinal);
        Assert.Contains("AN0001", combinedText, StringComparison.Ordinal);
        Assert.Contains("Compiler omission", combinedText, StringComparison.Ordinal);
        Assert.Contains("Analyzer omission", combinedText, StringComparison.Ordinal);
        Assert.Contains("1 analyzer findings", combinedDisclosure.Summary, StringComparison.Ordinal);
        Assert.Contains("1 warnings", combinedDisclosure.Summary, StringComparison.Ordinal);
        Assert.Equal(PresentationTextRole.Warning, combinedDisclosure.Role);
    }

    /// <summary>Recovery rows show their own findings and applicability, not the clean compiler result.</summary>
    [Fact]
    public static void RecoveryAnalyzerWarningSurvivesReplay()
    {
        // Arrange a clean compiler and mixed analyzer applicability.
        var analysis = CleanAnalysis() with
        {
            EffectId = Guid.Empty,
            CommittedGeneration = null,
            Analyzers = new()
            {
                Status = "completed",
                DocumentsAnalyzed = 1,
                DocumentsWithoutApplicableAnalyzers = 1,
                DocumentsInScope = 2,
                ReportableFindings = 1,
                Omissions = ["Analyzer omission"],
            },
            Diagnostics = [Finding("AN0001", "analyzer", DiagnosticSeverity.Warning)],
        };

        // Replay the engine's baseline completion through transcript and disclosure projection.
        var completed = Completion(analysis, true) with { Phase = SemanticCheckPhase.Baseline, CheckName = "validation baseline analyzer checks" };
        var (text, disclosure) = Project(completed);

        // Only the analyzer row should warn, without suggesting missing coverage.
        Assert.Contains("Analyzer Checks: manual validation baseline recovery", text, StringComparison.Ordinal);
        Assert.Contains("AN0001", text, StringComparison.Ordinal);
        Assert.Contains("Analyzer omission", text, StringComparison.Ordinal);
        Assert.Contains("1 with no applicable analyzers", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiler:", text, StringComparison.Ordinal);
        Assert.Contains("1 analyzer findings", disclosure.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage incomplete", disclosure.Summary, StringComparison.Ordinal);
        Assert.Equal(PresentationTextRole.Warning, disclosure.Role);

        // The matching compiler completion must not borrow the analyzer warning.
        var (compiler, compilerDisclosure) = Project(completed with { CheckName = "validation baseline compiler checks" });
        Assert.Contains("Compiler Checks: manual validation baseline recovery", compiler, StringComparison.Ordinal);
        Assert.DoesNotContain("AN0001", compiler, StringComparison.Ordinal);
        Assert.Equal(PresentationTextRole.ToolSuccess, compilerDisclosure.Role);
    }

    /// <summary>Analyzer failures retain their cause even when compiler evidence is healthy.</summary>
    [Fact]
    public static void RecoveryAnalyzerFailureShowsCause()
    {
        var analysis = CleanAnalysis() with { Analyzers = new() { Status = "failed", FailureReason = "Discovery failed" } };
        var completed = Completion(analysis, true) with
        {
            CheckName = "validation baseline analyzer checks",
            Phase = SemanticCheckPhase.Baseline,
            Outcome = SemanticCheckOutcome.Degraded,
        };

        // Verify retained failure details as well as the collapsed summary.
        var (text, disclosure) = Project(completed);
        Assert.Contains("Cause: Discovery failed", text, StringComparison.Ordinal);
        Assert.Contains("analyzers failed", disclosure.Summary, StringComparison.Ordinal);
        Assert.Equal(PresentationTextRole.Warning, disclosure.Role);
    }

    /// <summary>Display bounds preserve ordering and report overflow only when needed in every scope.</summary>
    [Theory]
    [InlineData("compiler", 0)]
    [InlineData("compiler", 3)]
    [InlineData("compiler", 4)]
    [InlineData("analyzer", 0)]
    [InlineData("analyzer", 3)]
    [InlineData("analyzer", 4)]
    [InlineData("combined", 0)]
    [InlineData("combined", 3)]
    [InlineData("combined", 4)]
    public static void DisplayBoundsPreserveFindingsAndOverflow(string scope, int count)
    {
        var analysis = CleanAnalysis() with
        {
            Diagnostics = Enumerable.Range(0, count)
                .Select(index => Finding($"OWN{index:0000}", scope == "analyzer" || (scope == "combined" && index % 2 == 0) ? "analyzer" : "compiler", DiagnosticSeverity.Info))
                .ToArray(),
        };
        IDomainEvent domainEvent = scope == "combined"
            ? new DiagnosticObserved(SessionId.New(), DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", "Feedback") { EditAnalysis = analysis }
            : Completion(analysis, scope == "analyzer");

        var (text, _) = Project(domainEvent, new TuiResourceLimits { MaximumEditAnalysisFindings = 3 });

        for (var index = 0; index < Math.Min(count, 3); index++)
        {
            Assert.Contains($"OWN{index:0000}", text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("OWN0003", text, StringComparison.Ordinal);
        Assert.Equal(count > 3, text.Contains("Findings shown are bounded", StringComparison.Ordinal));
    }

    /// <summary>Finding selection stops after one extra matching item rather than materializing all retained diagnostics.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void DisplaySelectionStopsAtFirstScopedOverflow(bool analyzer)
    {
        var diagnostics = new StubBoundedReadDiagnostics(analyzer);
        var analysis = CleanAnalysis() with { Diagnostics = diagnostics };

        // A failed operation supplies its own header role, isolating the display enumeration from severity scans.
        var completed = Completion(analysis, analyzer) with { Outcome = SemanticCheckOutcome.Failed };
        var started = new SemanticCheckStarted(completed.SessionId, completed.OccurredAt, completed.RunId, completed.SemanticCheckId, completed.Phase, completed.CheckName);

        var text = InteractionPresentationFormatter.FormatSemanticCheckCompletion(started, completed, false, new TuiResourceLimits { MaximumEditAnalysisFindings = 3 });

        Assert.Equal(5, diagnostics.ItemsRead);
        Assert.Contains("OWN0002", text, StringComparison.Ordinal);
        Assert.DoesNotContain("OWN0003", text, StringComparison.Ordinal);
        Assert.DoesNotContain("OTHER", text, StringComparison.Ordinal);
        Assert.Contains("Findings shown are bounded", text, StringComparison.Ordinal);
    }

    private static SourceEditAnalysis CleanAnalysis() => new()
    {
        EffectId = Guid.NewGuid(),
        CommittedGeneration = 1,
        ProjectsAnalyzed = 1,
        ProjectsInScope = 1,
        CurrentWarnings = 0,
        Analyzers = new() { Status = "completed", DocumentsAnalyzed = 1, DocumentsInScope = 1 },
    };

    private static SourceEditDiagnostic Finding(string code, string producer, DiagnosticSeverity severity) =>
        new(code, "Finding", "Example.cs", 1, "Example", "net10.0", "initial") { Producer = producer, Severity = severity };

    private static SemanticCheckCompleted Completion(SourceEditAnalysis analysis, bool analyzer) =>
        new(SessionId.New(), DateTimeOffset.UtcNow, RunId.New(), SemanticCheckId.New(), SemanticCheckPhase.PreMutation, analyzer ? "advisory edit analyzers" : "advisory edit analysis", SemanticCheckOutcome.Completed) { Analysis = analysis };

    private static (string Text, PresentationDisclosure Disclosure) Project(IDomainEvent domainEvent, TuiResourceLimits? limits = null)
    {
        // Exercise the same durable event path used by replay, not just formatter helpers.
        var restored = DomainEventJson.Deserialize(DomainEventJson.GetDiscriminator(domainEvent), 1, DomainEventJson.Serialize(domainEvent));
        var transcript = new ConversationTranscript(string.Empty, limits: limits);
        Assert.True(transcript.Apply(restored));
        var segments = new List<PresentationTextSegment>();
        InteractionEventSegments.Append(segments, restored, transcript.Text);
        var disclosure = InteractionEventSegments.CreateDisclosure(restored, segments);
        Assert.NotNull(disclosure);
        Assert.Contains(segments, segment => (segment.Text.Contains("Compiler Checks:", StringComparison.Ordinal) || segment.Text.Contains("Analyzer Checks:", StringComparison.Ordinal) || segment.Text.Contains("Consolidated Edit Feedback:", StringComparison.Ordinal)) && segment.Role == disclosure.Role);
        Assert.Equal(transcript.Text, string.Concat(segments.Select(segment => segment.Text)));
        return (transcript.Text, disclosure);
    }

    private sealed class StubBoundedReadDiagnostics : IReadOnlyList<SourceEditDiagnostic>
    {
        private readonly bool _analyzer;

        public StubBoundedReadDiagnostics(bool analyzer)
        {
            _analyzer = analyzer;
        }

        public int Count => 10000;

        public int ItemsRead { get; private set; }

        public SourceEditDiagnostic this[int index]
        {
            get
            {
                Assert.InRange(index, 0, 4);
                ItemsRead++;
                return index == 0
                    ? Finding("OTHER", _analyzer ? "compiler" : "analyzer", DiagnosticSeverity.Info)
                    : Finding($"OWN{index - 1:0000}", _analyzer ? "analyzer" : "compiler", DiagnosticSeverity.Info);
            }
        }

        public IEnumerator<SourceEditDiagnostic> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
            {
                yield return this[index];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
