namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using Xunit;

/// <summary>Exercises structured semantic disclosures through the retained terminal widget.</summary>
[Collection("TUIKit terminal")]
public sealed class SemanticDisclosureTests
{
    /// <summary>Mouse expansion preserves findings, brackets, copy, and reflow.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClickExpandsBracketedEvidenceAndSurvivesResize(bool finalized)
    {
        var item = CreateItem("candidate", finalized);
        var view = new TranscriptView();
        view.Present(new PresentationBatch([new PresentationTextItem([new("Unterminated answer", PresentationTextRole.Default)]), item]));
        var screen = Render(view);
        Assert.DoesNotContain("CS5001", screen, StringComparison.Ordinal);
        Assert.Contains("3 errors", screen, StringComparison.Ordinal);
        Assert.Equal(PresentationTextRole.Error, item.Disclosure!.Role);
        Assert.Contains("CS5001", string.Concat(TranscriptView.Project(item, 160).Select(segment => segment.Text)), StringComparison.Ordinal);

        ClickHeader(view, screen, "[+]");
        screen = Render(view);
        Assert.Contains("Unterminated answer", screen, StringComparison.Ordinal);
        Assert.Contains("CS5001", screen, StringComparison.Ordinal);
        Assert.Contains("├", screen, StringComparison.Ordinal);
        Assert.Contains("└", screen, StringComparison.Ordinal);
        Assert.Contains("[-]", screen, StringComparison.Ordinal);
        view.HandleKey(KeyEvent.Char('a', KeyModifiers.Ctrl));
        Assert.Contains("CS5001", view.SelectedText(), StringComparison.Ordinal);
        screen = Render(view, 80);
        Assert.Contains("CS5001", screen, StringComparison.Ordinal);
        ClickHeader(view, screen, "[-]");
        Assert.DoesNotContain("CS5001", Render(view), StringComparison.Ordinal);
        Assert.Contains("Unterminated answer", string.Join(' ', view.Lines), StringComparison.Ordinal);
    }

    /// <summary>Late results settle under their own edit across an early post-check, a failed run and reflow.</summary>
    [Fact]
    public void LatePostChecksStayWithTheirAppliedEdit()
    {
        // Supply lifecycle events in the observed order, including a post-check that beats the receipt.
        var view = new TranscriptView();
        var transcript = new ConversationTranscript(string.Empty);
        var effect = Guid.NewGuid();
        var session = SessionId.New();
        var run = RunId.New();
        var now = DateTimeOffset.UnixEpoch;
        var analyzer = new SemanticCheckStarted(session, now, run, SemanticCheckId.New(), SemanticCheckPhase.PostMutation, "advisory edit analyzers") { EffectId = effect };
        var compiler = analyzer with { CheckName = "advisory edit analysis", SemanticCheckId = SemanticCheckId.New() };
        var tool = new ToolInvocationStarted(session, now, ToolInvocationId.New(), "edit_source", run);
        var receipt = new SourceEditReceipt(effect, MutationSetId.New(), SourceEditStatus.Applied, ["Example.cs"], "Applied") { PostEditFeedbackPending = true };
        Apply(tool);
        var retired = analyzer with { SemanticCheckId = SemanticCheckId.New() };
        Apply(retired);
        Apply(analyzer);
        Apply(new ToolInvocationCompleted(session, now, tool.ToolInvocationId, true, System.Text.Json.JsonSerializer.Serialize(receipt)));
        Apply(compiler);

        // Expiring the wait reports incomplete validation without losing later check identities.
        Apply(new DiagnosticObserved(session, now, "AdvisorySemanticFeedback", "Validation incomplete.") { IncompleteSemanticEffectId = effect });
        Assert.Equal(2, view.Lines.Count(line => line.Contains("incomplete at the final-feedback deadline", StringComparison.Ordinal)));
        Apply(Complete(retired, SemanticCheckOutcome.Cancelled) with { Analysis = new() { EffectId = effect, Revision = 5, Obsolete = true } });
        Assert.Equal(2, view.Lines.Count(line => line.Contains("incomplete at the final-feedback deadline", StringComparison.Ordinal)));
        Apply(new RunCompleted(session, now, run, false));
        Assert.Equal(2, view.Lines.Count(line => line.Contains("result outstanding when the run ended", StringComparison.Ordinal)));

        // Let the second edit become visible before delivering the first edit's results in reverse order.
        var nextTool = tool with { ToolInvocationId = ToolInvocationId.New(), RunId = RunId.New() };
        Apply(nextTool);
        var nextReceipt = receipt with { EffectId = Guid.NewGuid(), ChangedFiles = ["Second.cs"], PostEditFeedbackPending = false };
        Apply(new ToolInvocationCompleted(session, now, nextTool.ToolInvocationId, true, System.Text.Json.JsonSerializer.Serialize(nextReceipt)));
        Apply(Complete(analyzer, SemanticCheckOutcome.Skipped));
        Apply(Complete(compiler, SemanticCheckOutcome.Cancelled));

        // Both retained history and its reflow show each terminal outcome once under the original receipt.
        foreach (var width in new[] { 160, 100 })
        {
            var screen = Render(view, width);
            var applied = screen.IndexOf("Example.cs", StringComparison.Ordinal);
            var compilerRow = screen.IndexOf("Compiler Checks:", StringComparison.Ordinal);
            var analyzerRow = screen.IndexOf("Analyzer Checks:", StringComparison.Ordinal);
            var second = screen.IndexOf("Second.cs", StringComparison.Ordinal);
            Assert.True(applied >= 0 && applied < compilerRow && compilerRow < analyzerRow && analyzerRow < second, screen);
            Assert.DoesNotContain("result outstanding", screen, StringComparison.Ordinal);
            Assert.Contains("cancelled", screen, StringComparison.Ordinal);
            Assert.Contains("skipped", screen, StringComparison.Ordinal);
        }

        SemanticCheckCompleted Complete(SemanticCheckStarted start, SemanticCheckOutcome outcome) =>
            new(session, now, run, start.SemanticCheckId, start.Phase, start.CheckName, outcome) { Analysis = new() { EffectId = effect } };

        void Apply(IDomainEvent item) => PresentEvent(transcript, view, item);
    }

    /// <summary>Verified promotion displays the complete edit in order with the ordinary expandable diagnostic blocks.</summary>
    [Fact]
    public void PromotedEditShowsBothPhasesBetweenPreviewAndCompletion()
    {
        // Arrange one edit with independently identifiable compiler and analyzer findings.
        var transcript = new ConversationTranscript(string.Empty);
        var view = new TranscriptView();
        var session = SessionId.New();
        var run = RunId.New();
        var now = DateTimeOffset.UnixEpoch;
        var set = MutationSetId.New();
        var approval = ApprovalId.New();
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(), ProjectsInScope = 1, ProjectsAnalyzed = 1, CompilerCompletedSuccessfully = true,
            CurrentErrors = 1, CurrentWarnings = 0, Analyzers = new() { Status = "completed", ReportableFindings = 1 },
            Diagnostics = [new("CS1001", "Compiler finding", "Example.cs", 1, "Example", "net11.0", "initial"),
                new("CA1001", "Analyzer finding", "Example.cs", 1, "Example", "net11.0", "initial") { Producer = "analyzer" }],
        };
        var tool = new ToolInvocationStarted(session, now, ToolInvocationId.New(), "edit_source", run);
        var compiler = new SemanticCheckCompleted(
            session,
            now,
            run,
            SemanticCheckId.New(),
            SemanticCheckPhase.PreMutation,
            "advisory edit analysis",
            SemanticCheckOutcome.Completed) { Analysis = analysis };
        var receipt = new SourceEditReceipt(analysis.EffectId, set, SourceEditStatus.Applied, ["Example.cs"], "Applied")
        {
            Analysis = analysis with { CandidateReused = true, CommittedGeneration = 2 },
        };

        // Replay the actual proposal, reversed pre-check arrivals, grouped write and promoted tool receipt.
        Apply(tool);
        Apply(new MutationSetProposed(session, now, set, new(set, "diff", [], 1, 1), MutationApprovalLevel.PolicyAutoApproved, approval));
        Apply(compiler with { CheckName = "advisory edit analyzers", SemanticCheckId = SemanticCheckId.New() });
        Apply(compiler);
        Apply(new MutationApplied(session, now, MutationId.New(), set, "Example.cs"));
        Apply(new ApprovalGranted(session, now, approval));
        Apply(new ToolInvocationCompleted(session, now, tool.ToolInvocationId, true, System.Text.Json.JsonSerializer.Serialize(receipt)));
        Apply(new ModelOutputObserved(session, now, "Edit finished."));

        // Read the rendered terminal in order, then expand the committed result to inspect its evidence.
        var screen = Render(view);
        var remaining = screen.AsSpan();
        foreach (var marker in new[] { "Mutation preview", "Compiler Checks: pre-mutation", "Analyzer Checks: pre-mutation", "MUTATION:",
            "Compiler Checks: post-mutation", "Analyzer Checks: post-mutation", "TOOLS: edit_source", "Edit finished." })
        {
            var offset = remaining.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(offset >= 0, $"Missing or misplaced {marker} in {screen}");
            remaining = remaining[(offset + marker.Length)..];
        }

        Assert.Contains("pre-edit result reused", screen, StringComparison.Ordinal);
        ClickHeader(view, screen, "Analyzer Checks: post-mutation");
        Assert.Contains("CA1001", Render(view), StringComparison.Ordinal);
        Assert.DoesNotContain("CS1001", Render(view), StringComparison.Ordinal);

        // A later delivery of the same revision retains the user's expanded analyzer detail.
        Apply(new DiagnosticObserved(session, now, "AdvisorySemanticFeedback", "Final feedback") { EditAnalysis = receipt.Analysis });
        Assert.Contains("CA1001", Render(view), StringComparison.Ordinal);
        Assert.Single(view.Lines, line => line.Contains("Analyzer Checks: post-mutation", StringComparison.Ordinal));

        void Apply(IDomainEvent item) => PresentEvent(transcript, view, item);
    }

    /// <summary>A replayed receipt cannot strand the original check or clear a selection in a later message.</summary>
    [Fact]
    public void RetriedReceiptPreservesCheckAndSelection()
    {
        // Put the retry between the pending row and two items sharing a selected line.
        var effect = Guid.NewGuid();
        var check = new EditFeedbackRow(effect, EditFeedbackStage.PostCompiler, SemanticCheckId.New());
        var receipt = new PresentationTextItem([new("Applied\n", PresentationTextRole.Status)]) { EditFeedback = new(effect, EditFeedbackStage.Applied) };
        var pending = new PresentationTextItem([new("Checking\n", PresentationTextRole.Status)]) { EditFeedback = check with { StartsCheck = true } };
        var view = new TranscriptView();
        view.Present(new PresentationBatch([receipt, pending, receipt, new PresentationTextItem([new("Copy ", PresentationTextRole.Default)]),
            new PresentationTextItem([new("this answer", PresentationTextRole.Default)])]));

        // Select across the item boundary, then grow the check by two lines.
        var row = Array.FindIndex(Render(view).Split('\n'), line => line.Contains("Copy this answer", StringComparison.Ordinal));
        Assert.True(row >= 0);
        view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, 0, row, KeyModifiers.None, 1));
        view.HandleMouse(new MouseEvent(MouseEventKind.Release, MouseButton.Left, 9, row, KeyModifiers.None, 1));
        Assert.Equal("Copy this", view.SelectedText());
        var result = new PresentationTextItem([new("Completed\nDetail\nMore detail\n", PresentationTextRole.Status)]) { EditFeedback = check with { Revision = 1 } };
        view.Present(new PresentationBatch([result]));

        // The result replaced the original slot while both receipts and the exact selection survived.
        Assert.Equal(["Applied", "Completed", "Detail", "More detail", "Applied", "Copy this answer"], view.Lines);
        Assert.Equal("Copy this", view.SelectedText());
    }

    /// <summary>Keyboard navigation reaches each block and replacement resets state.</summary>
    [Fact]
    public void KeyboardCanChooseSecondHeaderAndReplacementResetsExpansion()
    {
        var view = new TranscriptView();
        var first = CreateItem("first", false, "CS1001");
        var second = CreateItem("second", false, "CS1002");
        view.Present(new PresentationBatch([first, second]));
        Render(view);
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Down, KeyModifiers.Ctrl)));
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Down, KeyModifiers.Ctrl)));
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Enter)));
        var screen = Render(view);
        Assert.Contains("CS1002", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("CS1001", screen, StringComparison.Ordinal);

        // Replace the retained output to verify expansion state does not follow the reused item.
        view.Present(new PresentationBatch([second]) { ReplaceOutput = true });
        Assert.DoesNotContain("CS1002", Render(view), StringComparison.Ordinal);
    }

    /// <summary>Bounded retention discloses omissions and evicted content stays evicted.</summary>
    [Fact]
    public void OversizedDetailsRemainVisibleAsBoundedOmissionAndCannotResurrect()
    {
        var view = new TranscriptView(new TuiResourceLimits { MaximumTranscriptBytes = 512 });
        var item = CreateItem("large", false);
        item = item with { Segments = [.. item.Segments, new(new string('x', 4000), PresentationTextRole.Muted)] };
        view.Present(new PresentationBatch([item]));
        Assert.Contains("Details omitted by transcript retention limits", Render(view), StringComparison.Ordinal);
        Assert.DoesNotContain("[+]", string.Join(' ', view.Lines), StringComparison.Ordinal);
        Assert.InRange(view.RetainedBytes, 0, 512);
        Assert.Contains("Details omitted", Render(view, 80), StringComparison.Ordinal);
        view.Present(new PresentationBatch([new PresentationTextItem([new(new string('z', 700), PresentationTextRole.Default)])]));
        Assert.DoesNotContain("Compiler Checks", Render(view), StringComparison.Ordinal);
        Assert.DoesNotContain("Compiler Checks", Render(view, 160), StringComparison.Ordinal);
    }

    /// <summary>Reducing retention cannot turn a surviving detail row into a disclosure header.</summary>
    [Fact]
    public void ReducedBudgetKeepsRealHeaderAndDisclosesOmittedDetails()
    {
        var view = new TranscriptView();
        view.Present(new PresentationBatch([CreateItem("shrinking budget", false)]));
        Render(view);
        view.SetRetentionBudget(8192, 5);
        var screen = Render(view);
        ClickHeader(view, screen, "[+]");
        screen = Render(view);
        Assert.Contains("[-]", screen, StringComparison.Ordinal);
        Assert.Contains("Details omitted", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("CS5001", screen, StringComparison.Ordinal);
        ClickHeader(view, screen, "[-]");
        Assert.Contains("[+]", Render(view), StringComparison.Ordinal);
    }

    private static PresentationTextItem CreateItem(string name, bool finalized, string code = "CS5001")
    {
        var analysis = new SourceEditAnalysis
        {
            EffectId = Guid.NewGuid(),
            CommittedGeneration = 5,
            CandidateReused = finalized,
            ProjectsAnalyzed = 5,
            ProjectsInScope = 5,
            CurrentErrors = 3,
            CurrentWarnings = 0,
            ErrorComparisonAvailable = true,
            SyntaxDocumentsAnalyzed = 1,
            SyntaxErrors = 0,
            Diagnostics = [new(code, "Missing entry point", "Example.cs", 1, "Example", "net10.0", "initial")],
        };
        IDomainEvent domainEvent = finalized
            ? new DiagnosticObserved(SessionId.New(), DateTimeOffset.UtcNow, "AdvisorySemanticFeedback", "summary") { EditAnalysis = analysis }
            : new SemanticCheckCompleted(SessionId.New(), DateTimeOffset.UtcNow, RunId.New(), SemanticCheckId.New(), SemanticCheckPhase.PreMutation, name, SemanticCheckOutcome.Completed) { Analysis = analysis };
        return ProjectEvent(DomainEventJson.Deserialize(DomainEventJson.GetDiscriminator(domainEvent), 1, DomainEventJson.Serialize(domainEvent)));
    }

    private static void PresentEvent(ConversationTranscript transcript, TranscriptView view, IDomainEvent item)
    {
        // Restore the same payload used by live and historical presentation.
        var restored = DomainEventJson.Deserialize(DomainEventJson.GetDiscriminator(item), 1, DomainEventJson.Serialize(item));
        var before = transcript.Length;
        var changed = transcript.Apply(restored);
        var items = new List<PresentationItem>(transcript.ChecksBeforeEvent);

        // Present the check rows and their owning event together, as MAIN does.
        var segments = new List<PresentationTextSegment>();
        InteractionEventSegments.Append(segments, restored, changed ? transcript.GetTextSince(before) : string.Empty);
        if (segments.Count > 0)
        {
            items.Add(new PresentationTextItem(segments)
            {
                EditFeedback = transcript.EditFeedback,
                Disclosure = InteractionEventSegments.CreateDisclosure(restored, segments),
            });
        }

        view.Present(new PresentationBatch(items));
    }

    private static PresentationTextItem ProjectEvent(IDomainEvent domainEvent)
    {
        var transcript = new ConversationTranscript(string.Empty);
        Assert.True(transcript.Apply(domainEvent));
        var segments = new List<PresentationTextSegment>();
        InteractionEventSegments.Append(segments, domainEvent, transcript.Text);
        return new(segments) { Disclosure = InteractionEventSegments.CreateDisclosure(domainEvent, segments) };
    }

    private static string Render(TranscriptView view, int width = 160)
    {
        var buffer = new CellBuffer(width, 40);
        view.Render(new BufferSurface(buffer));
        return TUIKit.Testing.Snapshot.ToText(buffer);
    }

    private static void ClickHeader(TranscriptView view, string screen, string marker)
    {
        var row = Array.FindIndex(screen.Split('\n'), line => line.Contains(marker, StringComparison.Ordinal));
        Assert.True(row >= 0);
        Assert.True(view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, 1, row, KeyModifiers.None, 1)));
    }
}
