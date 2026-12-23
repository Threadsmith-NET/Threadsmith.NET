namespace Threadsmith.Tui.TuiKit;

using System.Globalization;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using TUIKit;
using TUIKit.Input;
using TUIKit.Widgets;

/// <summary>Read-only, chronological history with local scrolling and safe text rendering.</summary>
internal sealed class AutomaticMemoryHistoryView : IWidget
{
    private readonly Func<PresentationTextRole, CellStyle> _style;
    private readonly CachedTextRun[] _text = [.. Enumerable.Range(0, 128).Select(_ => new CachedTextRun())];
    private readonly List<string> _rows = [];
    private AutomaticMemoryHistorySnapshot? _snapshot;
    private int _width;
    private int _top;
    private int _page = 1;

    /// <summary>Initializes a new instance of the <see cref="AutomaticMemoryHistoryView"/> class.</summary>
    internal AutomaticMemoryHistoryView(AutomaticMemoryHistorySnapshot? snapshot, Func<PresentationTextRole, CellStyle> style)
    {
        _snapshot = snapshot;
        _style = style;
    }

    /// <inheritdoc />
    public Size Measure(Size available) => available;

    /// <inheritdoc />
    public void Render(ISurface surface)
    {
        // Reflow only after history changes or the terminal width changes.
        if (_width != surface.Size.Width)
        {
            Reflow(surface.Size.Width);
        }

        // Draw the current page without changing focus or selecting an editable item.
        _page = Math.Max(0, surface.Size.Height);
        Scroll(0);
        for (var index = 0; index < Math.Min(_page, _rows.Count - _top); index++)
        {
            _text[index % _text.Length].Draw(surface, 0, index, _rows[_top + index], _style(PresentationTextRole.Memory));
        }
    }

    /// <summary>Replaces the immutable history projection after a host action.</summary>
    internal void Update(AutomaticMemoryHistorySnapshot? snapshot, bool atEnd = false)
    {
        _snapshot = snapshot;
        _width = 0;
        _top = atEnd ? int.MaxValue : 0;
    }

    /// <summary>Moves the visible page within the retained rows.</summary>
    internal AutomaticHistoryCursor? Scroll(int delta)
    {
        var previous = _top;
        var bottom = Math.Max(0, _rows.Count - _page);
        _top = (int)Math.Clamp((long)_top + delta, 0, bottom);
        if (delta == 0 || previous != _top)
        {
            return null;
        }

        return delta < 0 ? _snapshot?.Newer : _snapshot?.Older;
    }

    /// <summary>Handles read-only scrolling without an edit action.</summary>
    internal AutomaticHistoryCursor? HandleKey(KeyEvent key)
    {
        return key.Code switch
        {
            KeyCode.Home when _snapshot?.Newer is not null => new(false),
            KeyCode.End when _snapshot?.Older is not null => new(true),
            KeyCode.Up => Scroll(-1),
            KeyCode.Down => Scroll(1),
            KeyCode.PageUp => Scroll(-_page),
            KeyCode.PageDown => Scroll(_page),
            KeyCode.Home => Scroll(-_rows.Count),
            KeyCode.End => Scroll(_rows.Count),
            _ => null,
        };
    }

    private void Reflow(int width)
    {
        // Show status even when collection is disabled or the host has no history service.
        _width = width;
        _rows.Clear();
        if (_snapshot is null)
        {
            Add("Automatic memory history is not available.", width);
            return;
        }

        Add($"Automatic memory: {(_snapshot.Enabled ? "Enabled" : "Disabled")} | {_snapshot.CountLabel}", width);
        foreach (var warning in _snapshot.Warnings)
        {
            Add("Warning: " + warning, width);
        }

        // Keep original completion timestamps visible and use stable newest-first ordering.
        foreach (var entry in _snapshot.Entries.OrderByDescending(item => item.CompletedUtc))
        {
            _rows.Add(string.Empty);
            Add(entry.CompletedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) + " | " + entry.Kind, width);
            Add(entry.Summary, width);
            if (entry.Concepts.Count > 0)
            {
                Add(string.Join(" · ", entry.Concepts), width);
            }
        }

        if (_snapshot.Entries.Count == 0)
        {
            Add("No automatic summaries.", width);
        }
    }

    private void Add(string text, int width)
    {
        foreach (var line in TranscriptView.Safe(text).ReplaceLineEndings("\n").Split('\n'))
        {
            _rows.AddRange(ModalFrame.Wrap(line, Math.Max(1, width)));
        }
    }
}
