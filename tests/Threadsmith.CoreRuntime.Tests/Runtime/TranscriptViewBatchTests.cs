namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Collections;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Markdown;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using Xunit;

/// <summary>Checks batched feedback placement without repeated retained-history projection.</summary>
[Collection("TUIKit terminal")]
public sealed class TranscriptViewBatchTests
{
    /// <summary>Multiple placements replay history once while preserving retained controls and selection.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultipleFeedbackPlacementsReprojectHistoryOnce(bool insert)
    {
        // Arrange retained Markdown, both check slots, and a selection across streaming items.
        var history = new ObservedSegments("Retained history\n");
        var effect = Guid.NewGuid();
        var compiler = new EditFeedbackRow(effect, EditFeedbackStage.PostCompiler, SemanticCheckId.New());
        var analyzer = new EditFeedbackRow(effect, EditFeedbackStage.PostAnalyzer, SemanticCheckId.New());
        const string source = "**Retained Markdown**\n\n```csharp\nvar value = 1;\n```\n";
        var parsed = new MarkdownParser().Parse(source);
        var items = new List<PresentationItem>
        {
            new PresentationTextItem(history),
            new PresentationMarkdownItem(Assert.IsType<MarkdownDocument>(parsed.Document), source, parsed.SafeSource, false),
            new PresentationTextItem([new("Applied\n", PresentationTextRole.Status)]) { EditFeedback = new(effect, EditFeedbackStage.Applied) },
        };
        if (!insert)
        {
            items.Add(CheckItem(compiler with { StartsCheck = true }, "Compiler checking", "Old compiler detail"));
            items.Add(CheckItem(analyzer with { StartsCheck = true }, "Analyzer checking", "Old analyzer detail"));
        }

        items.Add(new PresentationTextItem([new("Copy ", PresentationTextRole.Default)]));
        items.Add(new PresentationTextItem([new("this answer", PresentationTextRole.Default)]));
        var view = new TranscriptView();
        view.Present(new PresentationBatch(items));
        view.HandleKey(KeyEvent.Special(KeyCode.Home));
        var screen = Render(view);
        if (!insert)
        {
            ClickHeader(view, screen, "Compiler checking");
            screen = Render(view);
            Assert.Contains("Old compiler detail", screen, StringComparison.Ordinal);
        }

        var selectedRow = Array.FindIndex(screen.Split('\n'), line => line.Contains("Copy this answer", StringComparison.Ordinal));
        Assert.True(selectedRow >= 0);
        view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, 0, selectedRow, KeyModifiers.None, 1));
        view.HandleMouse(new MouseEvent(MouseEventKind.Release, MouseButton.Left, 9, selectedRow, KeyModifiers.None, 1));
        Assert.Equal("Copy this", view.SelectedText());
        var unseen = view.NewCount;
        history.Reset();

        // Act in reverse stage order, then continue the existing streamed answer in the same batch.
        view.Present(new PresentationBatch([
            CheckItem(analyzer with { Revision = 1 }, "Analyzer complete", "Final analyzer detail"),
            CheckItem(compiler with { Revision = 1 }, "Compiler complete", "Final compiler detail"),
            new PresentationTextItem([new(" plus ", PresentationTextRole.Default)]),
            new PresentationTextItem([new("streamed\n", PresentationTextRole.Default)]),
        ]));

        // Assert direct replay work before another render, without a public test-only counter.
        Assert.Equal(1, history.Enumerations);
        Assert.Equal("Copy this", view.SelectedText());
        Assert.True(view.NewCount > unseen);
        Assert.False(view.AtBottom);
        screen = Render(view);
        Assert.Contains("Retained Markdown", screen, StringComparison.Ordinal);
        Assert.Contains("var value = 1;", screen, StringComparison.Ordinal);
        Assert.Contains("Copy this answer plus streamed", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("checking", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("Old compiler detail", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("Final compiler detail", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("Final analyzer detail", screen, StringComparison.Ordinal);
        Assert.Single(view.Lines, line => line.Contains("Compiler complete", StringComparison.Ordinal));
        Assert.Single(view.Lines, line => line.Contains("Analyzer complete", StringComparison.Ordinal));
        var applied = screen.IndexOf("Applied", StringComparison.Ordinal);
        var compilerRow = screen.IndexOf("Compiler complete", StringComparison.Ordinal);
        var analyzerRow = screen.IndexOf("Analyzer complete", StringComparison.Ordinal);
        var answer = screen.IndexOf("Copy this answer", StringComparison.Ordinal);
        Assert.True(applied >= 0 && applied < compilerRow && compilerRow < analyzerRow && analyzerRow < answer, screen);

        // Both replacement disclosures start collapsed and remain actionable after reflow.
        ClickHeader(view, screen, "Compiler complete");
        screen = Render(view, 80);
        Assert.Contains("Final compiler detail", screen, StringComparison.Ordinal);
        ClickHeader(view, screen, "Analyzer complete");
        screen = Render(view, 80);
        Assert.Contains("Final analyzer detail", screen, StringComparison.Ordinal);
        Assert.Contains("Copy this answer plus streamed", screen, StringComparison.Ordinal);
    }

    /// <summary>Obsolete feedback and ordinary tail appends do not rebuild retained history.</summary>
    [Fact]
    public void IgnoredChecksAndAppendOnlyItemsDoNotReprojectHistory()
    {
        // Arrange a current check and an observable retained item.
        var history = new ObservedSegments("Retained history\n");
        var check = new EditFeedbackRow(Guid.NewGuid(), EditFeedbackStage.PostCompiler, SemanticCheckId.New(), Revision: 2);
        var view = new TranscriptView();
        view.Present(new PresentationBatch([
            new PresentationTextItem(history),
            CheckItem(check, "Compiler current", "Current detail"),
        ]));
        Render(view);
        history.Reset();

        // Act with an obsolete completion and ordinary streaming fragments.
        view.Present(new PresentationBatch([
            CheckItem(check with { CheckId = SemanticCheckId.New(), Revision = 1 }, "Compiler obsolete", "Obsolete detail"),
            new PresentationTextItem([new("stream", PresentationTextRole.Default)]),
            new PresentationTextItem([new("ing\n", PresentationTextRole.Default)]),
        ]));
        view.Present(new PresentationBatch([]));

        // Assert that neither ignored feedback nor tail appends rebuild retained history.
        Assert.Equal(0, history.Enumerations);
        var screen = Render(view);
        Assert.Contains("Compiler current", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiler obsolete", screen, StringComparison.Ordinal);
        Assert.Contains("streaming", screen, StringComparison.Ordinal);
    }

    /// <summary>Deferred rebuilding preserves the visible suffix of oversized streamed output.</summary>
    [Fact]
    public void BatchReprojectionPreservesUnretainedStreamingTail()
    {
        // Arrange two retained check rows within a small metadata and display budget.
        const int budget = 256;
        var effect = Guid.NewGuid();
        var compiler = new EditFeedbackRow(effect, EditFeedbackStage.PostCompiler, SemanticCheckId.New());
        var analyzer = new EditFeedbackRow(effect, EditFeedbackStage.PostAnalyzer, SemanticCheckId.New());
        var view = new TranscriptView(new TuiResourceLimits { MaximumTranscriptBytes = budget });
        view.Present(new PresentationBatch([
            new PresentationTextItem([new("Compiler checking\n", PresentationTextRole.Status)]) { EditFeedback = compiler },
            new PresentationTextItem([new("Analyzer checking\n", PresentationTextRole.Status)]) { EditFeedback = analyzer },
        ]));
        Render(view);
        var oversized = string.Concat(Enumerable.Repeat(new string('x', 160) + "\n", 3)) + "visible tail\n";

        // Act with two replacements followed by a nonretained item and another streaming fragment.
        view.Present(new PresentationBatch([
            new PresentationTextItem([new("Compiler complete\n", PresentationTextRole.Status)]) { EditFeedback = compiler },
            new PresentationTextItem([new("Analyzer complete\n", PresentationTextRole.Status)]) { EditFeedback = analyzer },
            new PresentationTextItem([new(oversized, PresentationTextRole.Default)]),
            new PresentationTextItem([new("continued", PresentationTextRole.Default)]),
        ]));

        // Assert that the bounded visible suffix is not lost or reordered by the deferred rebuild.
        var screen = Render(view);
        Assert.Contains("visible tail", screen, StringComparison.Ordinal);
        Assert.Contains("continued", screen, StringComparison.Ordinal);
        Assert.True(screen.IndexOf("visible tail", StringComparison.Ordinal) < screen.IndexOf("continued", StringComparison.Ordinal), screen);
        Assert.DoesNotContain("checking", screen, StringComparison.Ordinal);
        Assert.InRange(view.RetainedBytes, 0, budget);
        Assert.True(view.Evicted > 0);
        Assert.DoesNotContain("Compiler", Render(view, 80), StringComparison.Ordinal);
    }

    private static PresentationTextItem CheckItem(EditFeedbackRow row, string summary, string detail)
    {
        return new([new(detail + "\n", PresentationTextRole.Status)])
        {
            EditFeedback = row,
            Disclosure = new(row.Stage.ToString(), summary, PresentationTextRole.Status, 0),
        };
    }

    private static string Render(TranscriptView view, int width = 160)
    {
        var buffer = new CellBuffer(width, 40);
        view.Render(new BufferSurface(buffer));
        return TUIKit.Testing.Snapshot.ToText(buffer);
    }

    private static void ClickHeader(TranscriptView view, string screen, string summary)
    {
        var row = Array.FindIndex(screen.Split('\n'), line => line.Contains(summary, StringComparison.Ordinal));
        Assert.True(row >= 0);
        Assert.True(view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, 1, row, KeyModifiers.None, 1)));
    }

    private sealed class ObservedSegments : IReadOnlyList<PresentationTextSegment>
    {
        private readonly PresentationTextSegment[] _segments;

        internal ObservedSegments(string text)
        {
            _segments = [new(text, PresentationTextRole.Default)];
        }

        public int Count => _segments.Length;

        public PresentationTextSegment this[int index] => _segments[index];

        internal int Enumerations { get; private set; }

        public IEnumerator<PresentationTextSegment> GetEnumerator()
        {
            Enumerations++;
            return ((IEnumerable<PresentationTextSegment>)_segments).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        internal void Reset() => Enumerations = 0;
    }
}
