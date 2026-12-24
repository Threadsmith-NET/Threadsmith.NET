namespace Threadsmith.Tui.TuiKit;

using System.Globalization;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using TUIKit;
using TUIKit.Input;
using TUIKit.Widgets;

/// <summary>Chronological history with selectable summaries and bounded local scrolling.</summary>
internal sealed class AutomaticMemoryHistoryView : IWidget
{
    private readonly Func<PresentationTextRole, CellStyle> _style;
    private readonly CachedTextRun[] _text = [.. Enumerable.Range(0, 128).Select(_ => new CachedTextRun())];
    private readonly List<Row> _rows = [];
    private readonly List<int> _starts = [];
    private AutomaticMemoryHistorySnapshot? _snapshot;
    private AutomaticTurnSummary[] _entries;
    private int _width;
    private int _top;
    private int _page = 1;
    private int _selected;

    /// <summary>Initializes a new instance of the <see cref="AutomaticMemoryHistoryView"/> class.</summary>
    internal AutomaticMemoryHistoryView(AutomaticMemoryHistorySnapshot? snapshot, Func<PresentationTextRole, CellStyle> style)
    {
        _snapshot = snapshot;
        _entries = Order(snapshot);
        _style = style;
    }

    /// <summary>Gets the selected summary only when it is visible and has stored identity.</summary>
    internal AutomaticTurnSummary? Selected
    {
        get
        {
            if (_selected < 0 || _selected >= _entries.Length || !IsSelectionVisible())
            {
                return null;
            }

            var entry = _entries[_selected];
            return entry.Revision > 0 ? entry : null;
        }
    }

    /// <summary>Gets the boundary used to load this page, for refresh after a change.</summary>
    internal AutomaticHistoryCursor? Cursor => _snapshot?.Cursor;

    /// <inheritdoc />
    public Size Measure(Size available) => available;

    /// <inheritdoc />
    public void Render(ISurface surface)
    {
        // Reflow only after history changes or the terminal width changes.
        _page = Math.Max(0, surface.Size.Height);
        if (_width != surface.Size.Width)
        {
            Reflow(surface.Size.Width);
            ClampTop();
            RevealSelection();
        }

        // Keep a visible selection and mark each of its wrapped rows.
        ClampTop();
        FollowViewport();
        for (var index = 0; index < Math.Min(_page, _rows.Count - _top); index++)
        {
            var row = _rows[_top + index];
            var selected = row.Entry >= 0 && row.Entry == _selected;
            var prefix = selected ? "> " : "  ";
            var text = row.Entry < 0 ? row.Text : prefix + row.Text;
            var role = selected ? PresentationTextRole.SelectionPrompt : PresentationTextRole.Memory;
            _text[index % _text.Length].Draw(surface, 0, index, text, _style(role));
        }
    }

    /// <summary>Replaces the immutable history projection after a host action.</summary>
    internal void Update(AutomaticMemoryHistorySnapshot? snapshot, bool atEnd = false, bool preserveSelection = false)
    {
        // Keep the edited item selected by ID. After forgetting it, choose a neighbor from the same page.
        var id = _selected < _entries.Length && _selected >= 0 ? _entries[_selected].Id : default;
        var keepPage = preserveSelection && _snapshot?.Cursor == snapshot?.Cursor;
        _snapshot = snapshot;
        _entries = Order(snapshot);
        _width = 0;
        _rows.Clear();
        if (keepPage)
        {
            var retained = Array.FindIndex(_entries, item => item.Id == id);
            _selected = retained >= 0 ? retained : Math.Clamp(_selected, 0, Math.Max(0, _entries.Length - 1));
        }
        else
        {
            _selected = atEnd ? Math.Max(0, _entries.Length - 1) : 0;
            _top = atEnd ? int.MaxValue : 0;
        }
    }

    /// <summary>Moves the visible page within the retained rows.</summary>
    internal AutomaticHistoryCursor? Scroll(int delta)
    {
        var previous = _top;
        var bottom = Math.Max(0, _rows.Count - _page);
        _top = (int)Math.Clamp((long)_top + delta, 0, bottom);
        FollowViewport();
        if (delta == 0 || previous != _top)
        {
            return null;
        }

        return delta < 0 ? _snapshot?.Newer : _snapshot?.Older;
    }

    /// <summary>Selects summaries or scrolls within and between history pages.</summary>
    internal AutomaticHistoryCursor? HandleKey(KeyEvent key)
    {
        return key.Code switch
        {
            KeyCode.Home when _snapshot?.Newer is not null => new(false),
            KeyCode.End when _snapshot?.Older is not null => new(true),
            KeyCode.Up => MoveSelection(-1),
            KeyCode.Down => MoveSelection(1),
            KeyCode.PageUp => Scroll(-_page),
            KeyCode.PageDown => Scroll(_page),
            KeyCode.Home => JumpToEnd(oldest: false),
            KeyCode.End => JumpToEnd(oldest: true),
            _ => null,
        };
    }

    private static AutomaticTurnSummary[] Order(AutomaticMemoryHistorySnapshot? snapshot)
        => snapshot?.Entries.OrderByDescending(item => item.CompletedUtc).ToArray() ?? [];

    private AutomaticHistoryCursor? MoveSelection(int delta)
    {
        var next = _selected + delta;
        if (next < 0 || next >= _starts.Count)
        {
            return Scroll(delta);
        }

        _selected = next;
        RevealSelection();
        return null;
    }

    private AutomaticHistoryCursor? JumpToEnd(bool oldest)
    {
        _selected = oldest ? Math.Max(0, _entries.Length - 1) : 0;
        _top = oldest ? Math.Max(0, _rows.Count - _page) : 0;
        return null;
    }

    private void ClampTop() => _top = Math.Clamp(_top, 0, Math.Max(0, _rows.Count - _page));

    private bool IsSelectionVisible() => _rows.Skip(_top).Take(_page).Any(row => row.Entry == _selected);

    private void RevealSelection()
    {
        if (_selected >= 0 && _selected < _starts.Count && !IsSelectionVisible())
        {
            _top = _starts[_selected];
            ClampTop();
        }
    }

    private void FollowViewport()
    {
        if (IsSelectionVisible())
        {
            return;
        }

        for (var index = _top; index < Math.Min(_top + _page, _rows.Count); index++)
        {
            if (_rows[index].Entry >= 0)
            {
                _selected = _rows[index].Entry;
                return;
            }
        }
    }

    private void Reflow(int width)
    {
        // Show status even when collection is disabled or the host has no history service.
        _width = width;
        _rows.Clear();
        _starts.Clear();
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

        // Keep history metadata and mark the range of rows belonging to each selected summary.
        for (var index = 0; index < _entries.Length; index++)
        {
            var entry = _entries[index];
            _rows.Add(new(string.Empty, -1));
            _starts.Add(_rows.Count);
            Add(entry.CompletedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) + " | " + entry.Kind, width, index);
            Add(entry.Summary, width, index);
            if (entry.Concepts.Count > 0)
            {
                Add(string.Join(" · ", entry.Concepts), width, index);
            }
        }

        if (_entries.Length == 0)
        {
            Add("No automatic summaries.", width);
        }
    }

    private void Add(string text, int width, int entry = -1)
    {
        var textWidth = Math.Max(1, entry < 0 ? width : width - 2);
        foreach (var line in TranscriptView.Safe(text).ReplaceLineEndings("\n").Split('\n'))
        {
            _rows.AddRange(ModalFrame.Wrap(line, textWidth).Select(wrapped => new Row(wrapped, entry)));
        }
    }

    private sealed record Row(string Text, int Entry);
}
