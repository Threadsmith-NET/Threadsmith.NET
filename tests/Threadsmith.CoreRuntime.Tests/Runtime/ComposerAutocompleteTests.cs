namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Commands;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Themes;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using Xunit;

/// <summary>Checks transient overlay state without depending on terminal frame timing.</summary>
public static class ComposerAutocompleteTests
{
    /// <summary>Redraws preserve navigation and dismissal until the destination changes.</summary>
    [Fact]
    public static void SelectionAndDismissalSurviveUnchangedFrames()
    {
        string? accepted = null;
        var discovery = new TuiKitCommandDiscovery([new("/first", "first", "first"), new("/final", "final", "final")], _ => { });
        var buffer = new ComposerBuffer();
        buffer.Insert("/fi");
        using var overlay = new ComposerAutocomplete(discovery, new ComposerCommandCompletion(discovery), value => accepted = value);
        overlay.Refresh(buffer, ComposerPurpose.Conversation, 1, true);
        overlay.HandleKey(KeyEvent.Special(KeyCode.Down));
        overlay.Refresh(buffer, ComposerPurpose.Conversation, 1, true);
        overlay.HandleKey(KeyEvent.Special(KeyCode.Tab));
        Assert.Equal("/final", accepted);
        Assert.False(overlay.IsVisible);

        overlay.Refresh(buffer, ComposerPurpose.Conversation, 2, true);
        Assert.True(overlay.IsVisible);
        overlay.HandleKey(KeyEvent.Special(KeyCode.Escape));
        overlay.Refresh(buffer, ComposerPurpose.Conversation, 2, true);
        Assert.False(overlay.IsVisible);
        buffer.Insert("r");
        overlay.Refresh(buffer, ComposerPurpose.Conversation, 2, true);
        Assert.True(overlay.IsVisible);
        overlay.Refresh(buffer, ComposerPurpose.Conversation, 2, false);
        Assert.False(overlay.IsVisible);
        overlay.Refresh(buffer, ComposerPurpose.Secondary, 3, true);
        Assert.False(overlay.IsVisible);
    }

    /// <summary>Both suggestion providers paint a padded panel over existing text, even when labels clip.</summary>
    [Theory]
    [InlineData("/")]
    [InlineData("@")]
    public static void SuggestionsShareThemedFrameAndSelection(string prefix)
    {
        // Arrange six suggestions over a filled transcript, including an overlong file label.
        var catalog = new RepositoryMentionCatalog(["A.cs", "B.cs", "C.cs", "D.cs", "E.cs", new string('F', 60) + ".cs"], []);
        var discovery = new TuiKitCommandDiscovery(InteractiveCommandCatalog.All, _ => { });
        using var overlay = new ComposerAutocomplete(discovery, new ComposerCommandCompletion(discovery), _ => { }, () => catalog);
        var buffer = new ComposerBuffer();
        buffer.Insert(prefix);
        overlay.Refresh(buffer, ComposerPurpose.Conversation, 1, true);
        var styles = new TuiKitStyles(BuiltInThemes.CreateDefault(), false);
        var cells = new CellBuffer(42, 14);
        cells.Fill(new Rect(0, 0, 42, 14), Cell.Glyph("X", CellStyle.Default, 1));

        // Render a flipped popup at the right edge of an inset pane.
        overlay.Render(new BufferSurface(cells), new Rect(1, 10, 40, 3), new Rect(1, 1, 40, 8), (39, 0), styles);
        var rows = TUIKit.Testing.Snapshot.ToText(cells).Split('\n');
        var left = rows[1].IndexOf('╭');

        // The frame and both padding columns must survive clipping and selection.
        Assert.True(left >= 1);
        Assert.EndsWith("╮X", rows[1], StringComparison.Ordinal);
        Assert.EndsWith("╯X", rows[8], StringComparison.Ordinal);
        Assert.Equal('╰', rows[8][left]);
        Assert.All(rows[2..8], row =>
        {
            Assert.Equal("│ ", row.Substring(left, 2));
            Assert.EndsWith(" │X", row, StringComparison.Ordinal);
        });
        var panel = styles.Resolve(PresentationTextRole.AutocompletePanel);
        Assert.Equal(Color.FromRgb(0x181C1C), panel.Background);
        Assert.Equal(panel, cells.Get(left + 1, 2).Style);
        Assert.Equal(panel, cells.Get(left + 2, 3).Style);
        Assert.Equal(panel.Background, cells.Get(left, 1).Style.Background);
        Assert.Equal(Color.FromRgb(0x476B64), cells.Get(left, 1).Style.Foreground);
        Assert.Equal(styles.Resolve(PresentationTextRole.AutocompleteHighlight), cells.Get(left + 2, 2).Style);
    }

    /// <summary>Short and flipped lists preserve reserved rows and show whole names near the right edge.</summary>
    [Theory]
    [InlineData("/rea", 1)]
    [InlineData("/", 6)]
    public static void OverlayDoesNotCoverBordersOrStatus(string prefix, int expectedRows)
    {
        var discovery = new TuiKitCommandDiscovery(InteractiveCommandCatalog.All, _ => { });
        var buffer = new ComposerBuffer();
        buffer.Insert(prefix);
        using var overlay = new ComposerAutocomplete(discovery, new ComposerCommandCompletion(discovery), _ => { });
        overlay.Refresh(buffer, ComposerPurpose.Conversation, 1, true);
        var cells = new CellBuffer(40, 12);
        cells.Fill(new Rect(0, 0, 40, 12), Cell.Glyph("X", CellStyle.Default, 1));
        overlay.Render(new BufferSurface(cells), new Rect(0, 7, 40, 4), new Rect(0, 0, 40, 6), (39, 0), new TuiKitStyles(BuiltInThemes.CreateDefault(), true));
        var rows = TUIKit.Testing.Snapshot.ToText(cells).Split('\n');
        Assert.Equal(expectedRows, rows.Count(row => row.Contains('/')));
        Assert.Equal(new string('X', 40), rows[6]);
        Assert.Equal(new string('X', 40), rows[11]);
        Assert.Contains(discovery.Suggest(prefix)[0], string.Join('\n', rows), StringComparison.Ordinal);
    }
}
