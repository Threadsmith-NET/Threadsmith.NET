namespace Threadsmith.Tui.TuiKit;

using System.Threading.Channels;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using TUIKit;
using TUIKit.Content;
using TUIKit.Input;
using TUIKit.Modals;
using TUIKit.Widgets;

/// <summary>Stored-memory browser using native tabs and independently scrolling columns.</summary>
internal sealed class RepositoryMemoryModal : Modal
{
    private readonly TabView _tabs = new();
    private readonly MemoryListView[] _lists;
    private readonly AutomaticMemoryHistoryView _history;
    private readonly Func<PresentationTextRole, CellStyle> _style;
    private readonly Action _interrupt;
    private readonly Action _toggleMouse;
    private readonly Func<bool> _canHandleMouse;
    private readonly CachedTextRun _title = new();
    private readonly Channel<MemoryRequest> _changes = Channel.CreateUnbounded<MemoryRequest>();
    private bool _confirmClear;
    private bool _clearSelected;
    private Rect _tabBounds;
    private bool _fits;
    private bool _busy;

    /// <summary>Gets whether mutation commands are available.</summary>
    internal bool CanManage { get; init; }

    /// <summary>Gets whether the host permits confirmed automatic history deletion.</summary>
    internal bool CanClearAutomaticHistory { get; init; }

    /// <summary>Gets whether individual automatic summaries can be changed.</summary>
    internal bool CanManageAutomaticHistory { get; init; }

    /// <summary>Gets serialized browser actions.</summary>
    internal ChannelReader<MemoryRequest> Changes => _changes.Reader;

    /// <summary>One browser action. A confirmed clear is distinct from any item deletion or paging request.</summary>
    internal sealed record MemoryRequest(RepositoryMemoryListItem? Item, bool Delete, int Tab, AutomaticHistoryCursor? Cursor = null, AutomaticTurnSummary? Automatic = null, bool ClearHistory = false);

    private string? _error;

    /// <summary>Initializes a new instance of the <see cref="RepositoryMemoryModal"/> class.</summary>
    internal RepositoryMemoryModal(RepositoryMemoryListSnapshot snapshot, Func<PresentationTextRole, CellStyle> style, Action interrupt, Action toggleMouse, Func<bool> canHandleMouse)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _style = style;
        _interrupt = interrupt;
        _toggleMouse = toggleMouse;
        _canHandleMouse = canHandleMouse;
        _lists = [
            new("Preferences", snapshot.Entries.Where(item => item.Ownership == RepositoryMemoryOwnership.Ordinary && item.MemoryType == RepositoryMemoryType.StandingPreference).ToArray(), snapshot.Warnings, style),
            new("Situational", snapshot.Entries.Where(item => item.Ownership == RepositoryMemoryOwnership.Ordinary && item.MemoryType == RepositoryMemoryType.Situational).ToArray(), snapshot.Warnings, style),
        ];
        foreach (var list in _lists)
        {
            _tabs.Add(list.Name, list);
        }

        _history = new AutomaticMemoryHistoryView(snapshot.AutomaticHistory, style);
        _tabs.Add("Automatic memories", _history);
    }

    /// <inheritdoc />
    public override bool HandleKey(KeyEvent key)
    {
        key = TuiKitInput.Normalize(key);
        if (_busy)
        {
            return true;
        }

        // Keep deletion separate from entry navigation, with No selected first.
        if (_confirmClear)
        {
            if (!_fits)
            {
                _confirmClear = false;
                _clearSelected = false;
                return true;
            }

            if (key.Code is KeyCode.Left or KeyCode.Right or KeyCode.Tab)
            {
                _clearSelected = !_clearSelected;
            }
            else if (key.Code is KeyCode.Enter or KeyCode.Escape)
            {
                _confirmClear = false;
                if (key.Code == KeyCode.Enter && _clearSelected)
                {
                    _busy = true;
                    _changes.Writer.TryWrite(new(null, false, 2, ClearHistory: true));
                }
            }

            return true;
        }

        // The automatic tab admits selected-item changes but never a manual append.
        if (_tabs.ActiveIndex == 2 && _fits && key.Code is KeyCode.Insert or KeyCode.Enter or KeyCode.F4 or KeyCode.Delete or KeyCode.F8)
        {
            if (CanClearAutomaticHistory && key.Code == KeyCode.F8)
            {
                _confirmClear = true;
                _clearSelected = false;
            }
            else if (CanManageAutomaticHistory && key.Code is KeyCode.Enter or KeyCode.F4 or KeyCode.Delete && _history.Selected is { } automatic)
            {
                _busy = _changes.Writer.TryWrite(new(null, key.Code == KeyCode.Delete, 2, _history.Cursor, automatic));
            }

            return true;
        }

        if (CanManage && _fits && key.Code == KeyCode.Insert)
        {
            _busy = true;
            _changes.Writer.TryWrite(new(null, false, _tabs.ActiveIndex));
        }
        else if (CanManage && _fits && key.Code is KeyCode.Enter or KeyCode.F4 or KeyCode.Delete)
        {
            if (_lists[_tabs.ActiveIndex].Selected is { } selected)
            {
                _busy = true;
                _changes.Writer.TryWrite(new(selected, key.Code == KeyCode.Delete, _tabs.ActiveIndex));
            }
        }
        else if (key.Code == KeyCode.Escape)
        {
            RequestClose(null);
        }
        else if (key.Code == KeyCode.Character && key.Rune == 'c' && key.Modifiers == KeyModifiers.Ctrl)
        {
            _interrupt();
        }
        else if (key.Code == KeyCode.F12)
        {
            _toggleMouse();
        }
        else if (_fits && !_tabs.HandleKey(key))
        {
            if (_tabs.ActiveIndex == 2)
            {
                RequestPage(_history.HandleKey(key));
            }
            else
            {
                _lists[_tabs.ActiveIndex].HandleKey(key);
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override bool HandlePaste(string text) => true;

    /// <inheritdoc />
    public override bool HandleMouse(MouseEvent mouse)
    {
        if (_busy || _confirmClear || !_fits || !_canHandleMouse() || mouse.X < _tabBounds.Left || mouse.X >= _tabBounds.Left + _tabBounds.Width
            || mouse.Y < _tabBounds.Top || mouse.Y >= _tabBounds.Top + _tabBounds.Height)
        {
            return true;
        }

        if (mouse.Kind == MouseEventKind.Wheel)
        {
            var delta = mouse.Button == MouseButton.WheelUp ? -3 : 3;
            if (_tabs.ActiveIndex == 2)
            {
                RequestPage(_history.Scroll(delta));
            }
            else
            {
                _lists[_tabs.ActiveIndex].Scroll(delta);
            }
        }
        else
        {
            _tabs.HandleMouse(WorkspaceLayout.Translate(mouse, _tabBounds));
        }

        return true;
    }

    /// <inheritdoc />
    public override void Render(ISurface surface)
    {
        var view = ModalFrame.Create(surface, _style(PresentationTextRole.Default), large: true);
        _fits = view is not null;
        if (view is null)
        {
            _confirmClear = false;
            _clearSelected = false;
            return;
        }

        var frame = ModalFrame.Bounds(surface.Size, large: true);
        var content = WorkspaceLayout.ModalContent(new Size(frame.Width, frame.Height));
        var category = _tabs.ActiveIndex == 2 ? "Automatic memories" : _lists[_tabs.ActiveIndex].Name;
        var title = _error is null ? $"{(view.Size.Width < 50 ? "Memories" : "Repository memories")} / {category}" : "Error: " + _error;
        var footer = _busy ? "Applying memory change..." : view.Size.Width < 80 ? "Ins: add Enter: edit Del: delete Esc" : "Ins: add  Enter/F4: edit  Del: delete  Tab: category  Up/Down: select  PgUp/PgDn: scroll  F2: IDs  Esc: close";
        if (_confirmClear)
        {
            title = "Clear all automatic history? Ordinary memories stay unchanged.";
            footer = _clearSelected ? "No  [Yes, clear]  Left/Right: choose  Enter: confirm  Esc: cancel" : "[No]  Yes, clear  Left/Right: choose  Enter: confirm  Esc: cancel";
        }
        else if (_tabs.ActiveIndex == 2)
        {
            footer = CanManageAutomaticHistory ? "Enter/F4: edit  Del: forget  " : string.Empty;
            footer += CanClearAutomaticHistory ? "F8: clear all  " : string.Empty;
            footer = _busy ? "Updating automatic history..." : footer + "Tab: category  Up/Down: select  PgUp/PgDn: scroll  Esc: close";
        }

        var body = ModalFrame.CreateBody(view, _title, _style, title, string.Empty, string.Empty, footer);
        var bodyBounds = ModalFrame.BodyBounds(view.Size, title, string.Empty, string.Empty, footer);
        _fits = body.Size.Height >= 4;
        if (!_fits)
        {
            _confirmClear = false;
            _clearSelected = false;
        }

        _tabBounds = new Rect(frame.Left + content.Left, frame.Top + content.Top + bodyBounds.Y, body.Size.Width, body.Size.Height);
        _tabs.ActiveStyle = _style(PresentationTextRole.AgentSelectedTabRole);
        _tabs.InactiveStyle = _style(PresentationTextRole.AgentNotSelectedTabRole);
        if (body.Size.Height > 0)
        {
            _tabs.Render(body);
        }
    }

    /// <summary>Reconciles host results without losing the active tab.</summary>
    internal void CompleteChange(RepositoryMemoryListSnapshot? snapshot, string? error = null, AutomaticMemoryHistorySnapshot? page = null, bool atEnd = false, bool preserveHistorySelection = false)
    {
        // Paging replaces only the automatic tab, leaving ordinary selection intact.
        _busy = false;
        _error = error;
        if (page is not null)
        {
            _history.Update(page, atEnd, preserveHistorySelection);
        }

        // Mutations refresh the full browser snapshot.
        if (snapshot is not null)
        {
            _lists[0].Update(snapshot.Entries.Where(item => item.Ownership == RepositoryMemoryOwnership.Ordinary && item.MemoryType == RepositoryMemoryType.StandingPreference).ToArray(), snapshot.Warnings);
            _lists[1].Update(snapshot.Entries.Where(item => item.Ownership == RepositoryMemoryOwnership.Ordinary && item.MemoryType == RepositoryMemoryType.Situational).ToArray(), snapshot.Warnings);
            _history.Update(snapshot.AutomaticHistory);
        }
    }

    private void RequestPage(AutomaticHistoryCursor? cursor)
    {
        if (cursor is not null)
        {
            _busy = _changes.Writer.TryWrite(new(null, false, 2, cursor));
        }
    }

    private sealed class MemoryListView : IWidget
    {
        private readonly Func<PresentationTextRole, CellStyle> _style;
        private readonly List<Row> _rows = [];
        private readonly Dictionary<RepositoryMemoryId, EntryLayout> _layouts = [];
        private readonly CachedTextRun[] _text = [.. Enumerable.Range(0, 128).Select(_ => new CachedTextRun())];
        private IReadOnlyList<RepositoryMemoryListItem> _entries;
        private IReadOnlyList<string> _warnings;
        private int _textIndex;
        private int _width;
        private int _top;
        private int _page = 1;
        private int _originX;
        private int _textX;
        private bool _fullIds;
        private int _selected;
        private RepositoryMemoryId? _rowEntry;
        private bool _reveal;

        internal RepositoryMemoryListItem? Selected => _entries.Count == 0 ? null : _entries[_selected];

        internal MemoryListView(string name, IReadOnlyList<RepositoryMemoryListItem> entries, IReadOnlyList<string> warnings, Func<PresentationTextRole, CellStyle> style)
        {
            Name = name;
            _entries = entries;
            _warnings = warnings;
            _style = style;
        }

        internal string Name { get; }

        public Size Measure(Size available) => available;

        public void Render(ISurface surface)
        {
            _textIndex = 0;
            if (_width != surface.Size.Width)
            {
                Reflow(surface.Size.Width);
            }

            var status = $"{_entries.Count} entries  |  {_rows.Count} lines";
            var statusRows = ModalFrame.Wrap(status, surface.Size.Width);
            var bodyTop = statusRows.Length + 1;
            _page = Math.Max(0, surface.Size.Height - bodyTop);
            Scroll(0);
            if (_reveal)
            {
                var row = _rows.FindIndex(item => item.Entry is { } id && id == Selected?.Id);
                if (row >= 0 && (row < _top || row >= _top + _page))
                {
                    _top = row;
                    Scroll(0);
                }

                _reveal = false;
            }

            ModalFrame.DrawLines(surface, _text[_textIndex++ % _text.Length], 0, statusRows, _style(PresentationTextRole.Status));
            Draw(surface, 0, statusRows.Length, "ID", PresentationTextRole.SelectionPrompt);
            Draw(surface, _originX, statusRows.Length, "Origin", PresentationTextRole.SelectionPrompt);
            Draw(surface, _textX, statusRows.Length, "Memory", PresentationTextRole.SelectionPrompt);
            for (var index = 0; index < Math.Min(_page, _rows.Count - _top); index++)
            {
                var row = _rows[_top + index];
                Draw(surface, 0, index + bodyTop, (row.Entry is not null && row.Entry == Selected?.Id ? ">" : " ") + row.Id, row.Entry is not null && row.Entry == Selected?.Id ? PresentationTextRole.SelectionPrompt : PresentationTextRole.Status);
                Draw(surface, _originX, index + bodyTop, row.Origin, PresentationTextRole.Status);
                Draw(surface, _textX, index + bodyTop, row.Text, row.Role);
            }
        }

        internal void Update(IReadOnlyList<RepositoryMemoryListItem> entries, IReadOnlyList<string> warnings)
        {
            if (_entries.SequenceEqual(entries) && _warnings.SequenceEqual(warnings, StringComparer.Ordinal))
            {
                return;
            }

            // Preserve selection by memory identity while retiring layouts for removed entries.
            var id = Selected?.Id;
            var retained = -1;
            var currentIds = entries.Select(entry => entry.Id).ToHashSet();
            foreach (var removed in _layouts.Keys.Where(key => !currentIds.Contains(key)).ToArray())
            {
                _layouts.Remove(removed);
            }

            for (var index = 0; index < entries.Count; index++)
            {
                if (entries[index].Id == id)
                {
                    retained = index;
                    break;
                }
            }

            _selected = retained >= 0 ? retained : Math.Clamp(_selected, 0, Math.Max(0, entries.Count - 1));
            _entries = entries;
            _warnings = warnings;
            _width = 0;
            _reveal = true;
        }

        internal void HandleKey(KeyEvent key)
        {
            if (key.Code == KeyCode.F2)
            {
                _fullIds = !_fullIds;
                _width = 0;
                return;
            }

            if (key.Code is KeyCode.Up or KeyCode.Down)
            {
                _selected = Math.Clamp(_selected + (key.Code == KeyCode.Up ? -1 : 1), 0, Math.Max(0, _entries.Count - 1));
                _reveal = true;
                return;
            }

            if (key.Code is KeyCode.Home or KeyCode.End)
            {
                _selected = key.Code == KeyCode.Home ? 0 : Math.Max(0, _entries.Count - 1);
            }

            Scroll(key.Code switch
            {
                KeyCode.Up => -1,
                KeyCode.Down => 1,
                KeyCode.PageUp => -_page,
                KeyCode.PageDown => _page,
                KeyCode.Home => -_rows.Count,
                KeyCode.End => _rows.Count,
                _ => 0,
            });
        }

        internal void Scroll(int delta) => _top = Math.Clamp(_top + delta, 0, Math.Max(0, _rows.Count - _page));

        private void Reflow(int width)
        {
            _width = width;
            _rows.Clear();
            _rowEntry = null;
            var wideIds = _fullIds && width >= 80;
            _originX = wideIds ? 38 : 10;
            _textX = _originX + 9;
            var textWidth = Math.Max(1, width - _textX);
            foreach (var warning in _warnings)
            {
                AddLines(string.Empty, string.Empty, "Warning: " + warning, textWidth, PresentationTextRole.Warning);
            }

            if (_entries.Count == 0)
            {
                AddLines(string.Empty, string.Empty, "No entries in this category.", textWidth, PresentationTextRole.Status);
            }

            foreach (var entry in _entries)
            {
                if (_layouts.TryGetValue(entry.Id, out var cached) && cached.Text == entry.Text
                    && cached.Origin == entry.Origin && cached.Width == width && cached.FullIds == _fullIds)
                {
                    _rows.AddRange(cached.Rows);
                }
                else
                {
                    var start = _rows.Count;
                    _rowEntry = entry.Id;
                    var id = entry.Id.Value.ToString("D");
                    AddLines(wideIds ? id : id[..8], entry.Origin.ToString().ToLowerInvariant(), entry.Text, textWidth, PresentationTextRole.Memory);
                    if (_fullIds && !wideIds)
                    {
                        AddLines(string.Empty, string.Empty, "ID: " + id, textWidth, PresentationTextRole.Status);
                    }

                    _layouts[entry.Id] = new(entry.Text, entry.Origin, width, _fullIds, [.. _rows.GetRange(start, _rows.Count - start)]);
                }

                _rows.Add(new(string.Empty, string.Empty, string.Empty, PresentationTextRole.Default, null));
            }

            if (_entries.Count > 0)
            {
                _rows.RemoveAt(_rows.Count - 1);
            }
        }

        private void AddLines(string id, string origin, string text, int width, PresentationTextRole role)
        {
            foreach (var paragraph in TranscriptView.Safe(text).ReplaceLineEndings("\n").Split('\n'))
            {
                var lines = paragraph.Length == 0 ? [string.Empty] : TextWrapper.Wrap(StyledText.From(paragraph), width).Select(line => line.ToPlainString()).ToArray();
                foreach (var line in lines)
                {
                    _rows.Add(new(id, origin, line, role, _rowEntry));
                    id = origin = string.Empty;
                }
            }
        }

        private void Draw(ISurface surface, int x, int y, string text, PresentationTextRole role)
        {
            if (y < surface.Size.Height)
            {
                _text[_textIndex++ % _text.Length].Draw(surface, x, y, text, _style(role));
            }
        }

        private sealed record EntryLayout(string Text, RepositoryMemoryOrigin Origin, int Width, bool FullIds, Row[] Rows);

        private sealed record Row(string Id, string Origin, string Text, PresentationTextRole Role, RepositoryMemoryId? Entry);
    }
}
