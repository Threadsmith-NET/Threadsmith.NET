namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Text;
using System.Text.Json;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using Xunit;

/// <summary>Complete approval evidence has bounded retention independent of the session transcript.</summary>
[Collection("TUIKit terminal")]
public static class ChoiceReviewRetentionTests
{
    /// <summary>Maximum escaped evidence survives both default and deliberately tiny session limits.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void MaximumEscapedRequestRemainsExactAcrossReviewAndResize(bool tinySessionLimits)
    {
        // Arrange a maximum-byte body whose JSON escapes exceed normal transcript capacity.
        const string title = "Approve HTTP POST?";
        const string url = "https://example.test/EXACTDESTINATION?value=exact";
        const string beginning = "BODYBEGIN";
        const string ending = "BODYEND";
        var body = beginning + new string('<', (128 * 1024) - beginning.Length - ending.Length) + ending;
        var details = JsonSerializer.Serialize(
            new { Method = "POST", Url = url, ContentType = "text/plain; charset=utf-8", Body = body },
            JsonSerializerOptions.Web);
        var limits = tinySessionLimits
            ? new TuiResourceLimits { MaximumTranscriptBytes = 32, MaximumTranscriptLines = 1, MaximumTranscriptLineCharacters = 1 }
            : new TuiResourceLimits();
        string? copied = null;
        var modal = new ChoiceModal(
            title,
            [new("deny", "Deny"), new("approve", "Approve"), new("session", "ApproveSession")],
            limits,
            reviewDetails: details)
        {
            CopyRequested = text =>
            {
                copied = text;
                return true;
            },
        };
        var expected = title + "\n\n" + details + "\n\nSelected option: Deny";
        Assert.Equal(128 * 1024, Encoding.UTF8.GetByteCount(body));
        Assert.True(Encoding.UTF8.GetByteCount(details) > new TuiResourceLimits().MaximumTranscriptBytes);

        // Act and assert through the same review, navigation and copy commands as the UI.
        Assert.True(modal.OpenReview());
        var first = Render(modal, 110, 30);
        Assert.Contains("EXACTDESTINATION", first, StringComparison.Ordinal);
        Assert.Contains(beginning, first, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.False(modal.IsClosed);
        modal.HandleKey(KeyEvent.Char('a', KeyModifiers.Ctrl));
        modal.HandleKey(KeyEvent.Special(KeyCode.F6));
        Assert.Equal(expected, copied);

        Render(modal, 60, 20);
        modal.HandleKey(KeyEvent.Char('a', KeyModifiers.Ctrl));
        modal.HandleKey(KeyEvent.Special(KeyCode.F6));
        Assert.Equal(expected, copied);
        modal.HandleKey(KeyEvent.Special(KeyCode.End));
        var last = Render(modal, 60, 20);
        Assert.Contains(ending, new string([.. last.Where(char.IsLetterOrDigit)]), StringComparison.Ordinal);
        Assert.DoesNotContain("Older visible output omitted", last, StringComparison.Ordinal);

        modal.HandleKey(KeyEvent.Special(KeyCode.F2));
        modal.HandleKey(KeyEvent.Special(KeyCode.F2));
        Render(modal, 110, 30);
        modal.HandleKey(KeyEvent.Char('a', KeyModifiers.Ctrl));
        modal.HandleKey(KeyEvent.Special(KeyCode.F6));
        Assert.Equal(expected, copied);
        Assert.False(modal.IsClosed);
        modal.HandleKey(KeyEvent.Special(KeyCode.Escape));
        Assert.True(modal.IsClosed);

        // The same document still exceeds the unchanged ordinary transcript limits.
        var ordinary = new TranscriptView(limits);
        ordinary.Present(new PresentationBatch([new PresentationTextItem([new(tinySessionLimits ? "AB" : details, PresentationTextRole.Default)])]));
        Assert.True(ordinary.Evicted > 0);
        Assert.InRange(ordinary.RetainedBytes, 0, limits.MaximumTranscriptBytes);
        Assert.InRange(ordinary.Count, 0, limits.MaximumTranscriptLines);
    }

    /// <summary>Evidence outside the dedicated bound cannot leave approval choices available.</summary>
    [Fact]
    public static void OversizedCompleteReviewCancelsInsteadOfOfferingApproval()
    {
        // Arrange
        var modal = new ChoiceModal(
            "Approve HTTP POST?",
            [new("approve", "Approve")],
            reviewDetails: new string('x', 1024 * 1024));

        // Act
        var available = modal.OpenReview();

        // Assert
        Assert.False(available);
        Assert.True(modal.IsClosed);
    }

    private static string Render(ChoiceModal modal, int width, int height)
    {
        var cells = new CellBuffer(width, height);
        modal.Render(new BufferSurface(cells));
        return TUIKit.Testing.Snapshot.ToText(cells);
    }
}
