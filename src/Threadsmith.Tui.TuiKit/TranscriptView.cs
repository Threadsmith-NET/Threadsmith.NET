namespace Threadsmith.Tui.TuiKit;

using System.Globalization;
using System.Text;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Markdown;
using Threadsmith.Interaction.Presentation;
using TUIKit;
using TUIKit.Input;
using TUIKit.Unicode;
using TUIKit.Widgets;

// This bounded projection is deliberately independent of durable session history.

/// <summary>Retains a bounded, selectable transcript independently of durable session history.</summary>
internal sealed partial class TranscriptView : IWidget, IFocusable, IMouseAware
{
    /// <summary>Initializes a new instance of the <see cref="TranscriptView"/> class.</summary>
    internal TranscriptView(TuiResourceLimits? limits = null)
    {
        _limits = limits ?? new();
        _limits.Validate();
        _byteBudget = _limits.MaximumTranscriptBytes;
        _lineBudget = _limits.MaximumTranscriptLines;
    }

    /// <summary>Maximum retained logical line chunks.</summary>
    internal const int LineLimit = 1024;

    /// <summary>Maximum retained UTF-8 text size.</summary>
    internal const int ByteLimit = 512 * 1024;

    private const int RowGlyphCacheLimit = 512;
    private readonly TuiResourceLimits _limits;
    private static readonly string[] _asciiGlyphs = CreateAsciiGlyphs();
    private readonly CachedTextRun _evictionNotice = new();
    private readonly CachedTextRun _activityHeader = new();
    private readonly CachedTextRun _activityDetail = new();
    private readonly Dictionary<InteractionActivity, ActivityIndicator> _toolIndicators = new(ReferenceEqualityComparer.Instance);
    private readonly LinkedList<RetainedItem> _items = [];
    private readonly List<Line> _lines = [];
    private readonly List<Row> _rows = [];
    private readonly Dictionary<RowKey, DisplayGlyph[]> _rowGlyphs = [];
    private readonly List<RowKey> _rowGlyphRemovals = [];
    private readonly Dictionary<long, List<StyledRange>> _styles = [];
    private readonly HashSet<string> _expandedDisclosures = new(StringComparer.Ordinal);
    private readonly Dictionary<long, DisclosureHeader> _disclosureHeaders = [];
    private readonly Dictionary<long, string> _disclosureLines = [];
    private string? _focusedDisclosure;
    private long _activityTick;
    private int _transcriptStartRow;
    private int _activityTop;
    private int _activityBottom;
    private int _width;
    private int _height = 12;
    private int _top;
    private long _nextId;
    private bool _selectingWithMouse;
    private Point? _anchor;
    private Point? _end;
    private long? _clearBeforeId;
    private PresentationItem? _clearFirstItem;
    private bool _clearPending;
    private int _itemBytes;
    private int _byteBudget = ByteLimit;
    private int _lineBudget = LineLimit;

    /// <inheritdoc/>
    public Size Measure(Size available)
    {
        return available;
    }

    /// <inheritdoc/>
    public void Render(ISurface surface)
    {
        InvalidateBlockActions();
        if (surface.Size.Width < 2 || surface.Size.Height < 1)
        {
            return;
        }

        var topId = TopId;
        surface.Fill(new Rect(0, 0, surface.Size.Width, surface.Size.Height), Cell.Blank(ResolveStyle(PresentationTextRole.OutputStreamPaneRole)));
        if (_width != surface.Size.Width)
        {
            _width = surface.Size.Width;
            ReprojectRetainedItems(topId);
        }

        // Reserve notice and transient activity space before positioning the retained transcript.
        var notice = Evicted > 0 && (GoalActivityFrame is null || surface.Size.Height > 2) ? 1 : 0;
        _transcriptStartRow = notice;
        var availableActivityRows = Math.Max(0, surface.Size.Height - notice - (GoalActivityFrame is null ? 1 : 2));
        var activityRows = (int)Math.Min(ToolActivities.Sum(activity => 2L + activity.ToolProgress.Count), availableActivityRows);
        var rowCount = _rows.Count;
        var goalRows = 0;
        if (GoalActivityFrame is not null)
        {
            while (rowCount > 0 && _rows[rowCount - 1].Line.Text.Length == 0)
            {
                rowCount--;
            }

            var remaining = surface.Size.Height - notice - activityRows;
            goalRows = remaining >= 3 ? 2 : Math.Min(1, remaining);
        }

        var transcriptRows = surface.Size.Height - notice - activityRows - goalRows;
        _height = Math.Max(1, transcriptRows);
        _top = AtBottom ? Math.Max(0, rowCount - _height) : Math.Min(_top, Math.Max(0, rowCount - _height));
        if (_clearBeforeId is { } clearBefore)
        {
            var firstNew = _rows.FindIndex(row => row.Line.Id >= clearBefore);
            _top = Math.Max(_top, firstNew < 0 ? _rows.Count : firstNew);
        }

        if (notice > 0)
        {
            _evictionNotice.Draw(surface, 0, 0, "[Older visible output omitted; session history is authoritative]", CellStyle.Default);
        }

        // Draw retained rows using logical selection coordinates, independent of soft wrapping.
        var hasSelection = _anchor is not null && _end is not null;
        var (first, last) = OrderedSelection();
        for (var index = _top; index < Math.Min(rowCount, _top + transcriptRows); index++)
        {
            var row = _rows[index];
            var selected = hasSelection && row.Line.Id >= first.Line && row.Line.Id <= last.Line;
            DrawRow(surface, index - _top + notice, row, selected, first, last);
        }

        // Reconcile and animate transient tools without adding timer frames to retained history.
        foreach (var stale in _toolIndicators.Keys.Where(key => !ToolActivities.Any(activity => ReferenceEquals(activity, key))).ToArray())
        {
            _toolIndicators.Remove(stale);
        }

        var tick = Environment.TickCount64 / 250;
        var advance = tick != _activityTick;
        _activityTick = tick;
        var activityRow = notice + Math.Min(transcriptRows, Math.Max(0, rowCount - _top));
        _activityTop = activityRow;
        if (GoalActivityFrame is { } goalFrame && goalRows > 0)
        {
            activityRow += goalRows;
            if (activityRow <= surface.Size.Height)
            {
                _activityHeader.Draw(surface, 0, activityRow - 1, goalFrame, ResolveStyle(PresentationTextRole.Status));
            }
        }

        _activityBottom = activityRow + activityRows;
        var visibleTools = Math.Min(ToolActivities.Count, activityRows);
        for (var index = 0; index < visibleTools; index++)
        {
            if (index == visibleTools - 1 && visibleTools < ToolActivities.Count)
            {
                _activityHeader.Draw(surface, 0, activityRow, $" + {ToolActivities.Count - index} more tools running", ResolveStyle(PresentationTextRole.Status));
                break;
            }

            var activity = ToolActivities[index];
            if (!_toolIndicators.TryGetValue(activity, out var indicator))
            {
                indicator = new ActivityIndicator();
                _toolIndicators.Add(activity, indicator);
            }

            if (advance)
            {
                indicator.Tick();
            }

            var phrase = FitActivity(activity, surface.Size.Width - 2);
            if (indicator.CurrentPhrase != phrase)
            {
                indicator.Phrases = [phrase];
            }

            // TUIKit explicitly supports CurrentLine for embedding animated activity in scrollback.
            _activityHeader.Draw(surface, 0, activityRow++, indicator.CurrentLine, ResolveStyle(PresentationTextRole.Status));
            var remainingHeaders = visibleTools - index - 1;
            var detailRows = Math.Min(1 + activity.ToolProgress.Count, _activityBottom - activityRow - remainingHeaders);
            for (var detailIndex = 0; detailIndex < detailRows; detailIndex++)
            {
                var lastDetail = detailIndex == detailRows - 1;
                var entry = detailIndex == 0
                    ? new PresentationTextSegment(activity.ToolDetail ?? string.Empty, PresentationTextRole.Muted)
                    : activity.ToolProgress[detailIndex - 1];
                if (lastDetail && detailRows < 1 + activity.ToolProgress.Count)
                {
                    entry = new PresentationTextSegment($"{1 + activity.ToolProgress.Count - detailIndex} more status lines", PresentationTextRole.Muted);
                }

                _activityDetail.Draw(surface, 0, activityRow++, (lastDetail ? "   \u2514 " : "   \u2502 ") + entry.Text, ResolveStyle(entry.Role));
            }
        }
    }

    /// <inheritdoc/>
    public bool HandleKey(KeyEvent key)
    {
        InvalidateBlockActions();
        if (key.Modifiers == KeyModifiers.Ctrl && key.Code is KeyCode.Up or KeyCode.Down)
        {
            return FocusDisclosure(key.Code == KeyCode.Down);
        }

        if (key.Modifiers == KeyModifiers.None && (key.Code == KeyCode.Enter || (key.Code == KeyCode.Character && key.Rune == ' ')))
        {
            var visibleHeaders = _rows.Skip(_top).Take(_height)
                .Select(row => GetActionableHeader(row.Line.Id)).OfType<string>();
            var target = visibleHeaders.FirstOrDefault(id => id == _focusedDisclosure) ?? visibleHeaders.FirstOrDefault();
            return target is not null && ActivateControl(target);
        }

        if (key.Modifiers.HasFlag(KeyModifiers.Shift) && _rows.Count > _top
            && key.Code is KeyCode.Left or KeyCode.Right or KeyCode.Up or KeyCode.Down
                or KeyCode.Home or KeyCode.End or KeyCode.PageUp or KeyCode.PageDown)
        {
            ExtendSelection(key);
            return true;
        }

        switch (key.Code)
        {
            case KeyCode.Escape:
                _anchor = _end = null;
                return true;
            case KeyCode.PageUp:
                Scroll(-_height);
                return true;
            case KeyCode.PageDown:
                Scroll(_height);
                return true;
            case KeyCode.Up:
                Scroll(-1);
                return true;
            case KeyCode.Down:
                Scroll(1);
                return true;
            case KeyCode.Home:
                _clearBeforeId = null;
                AtBottom = false;
                _top = 0;
                return true;
            case KeyCode.End:
                _clearBeforeId = null;
                AtBottom = true;
                NewCount = 0;
                return true;
            case KeyCode.Character when key.Rune == 'a' && key.Modifiers.HasFlag(KeyModifiers.Ctrl):
                if (_lines.Count > 0)
                {
                    _anchor = new Point(_lines[0].Id, 0);
                    _end = new Point(_lines[^1].Id, _lines[^1].Text.Length);
                }

                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc/>
    public bool HandleMouse(MouseEvent mouse)
    {
        if (mouse.Kind == MouseEventKind.Press && mouse.Button == MouseButton.Left)
        {
            _selectingWithMouse = false;
            if (mouse.Modifiers == KeyModifiers.None && _blockClicks.HitTest(mouse.X, mouse.Y) is { } hit)
            {
                return ActivateBlock(hit.Action);
            }
        }

        if (mouse.Kind == MouseEventKind.Wheel)
        {
            Scroll(mouse.Button == MouseButton.WheelUp ? -3 : 3);
            return true;
        }

        var overActivity = mouse.Y >= _activityTop && mouse.Y < _activityBottom;
        if (mouse.Kind == MouseEventKind.Release)
        {
            if (mouse.Button == MouseButton.Left)
            {
                if (_selectingWithMouse && !overActivity && _anchor is not null && _rows.Count > _top)
                {
                    MoveSelectionEnd(mouse);
                }

                _selectingWithMouse = false;
            }

            return true;
        }

        if (overActivity || (mouse.Kind == MouseEventKind.Move && !_selectingWithMouse))
        {
            return true;
        }

        if (mouse.Button != MouseButton.Left || _rows.Count <= _top)
        {
            return false;
        }

        var clickedRow = TranscriptRowAt(mouse.Y);
        if (mouse.Kind == MouseEventKind.Press && mouse.Modifiers == KeyModifiers.None
            && clickedRow >= _top && clickedRow < Math.Min(_rows.Count, _top + _height)
            && HitDisclosure(_rows[clickedRow], mouse.X) is { } disclosure)
        {
            return ActivateControl(disclosure);
        }

        MoveSelectionEnd(mouse);
        if (mouse.Kind == MouseEventKind.Press)
        {
            _selectingWithMouse = true;
            if (!mouse.Modifiers.HasFlag(KeyModifiers.Shift))
            {
                _anchor = _end;
            }
        }

        return true;
    }

    /// <summary>Gets or sets the current goal spinner frame without retaining it in the transcript.</summary>
    internal string? GoalActivityFrame { get; set; }

    /// <summary>Gets or sets the transient tool blocks rendered after visible output without retaining timer frames.</summary>
    internal IReadOnlyList<InteractionActivity> ToolActivities { get; set; } = [];

    /// <summary>Gets or sets semantic role resolution for the current theme.</summary>
    internal Func<PresentationTextRole, CellStyle> ResolveStyle { get; set; } = _ => CellStyle.Default;

    /// <summary>Appends semantic output while preserving streaming chunk continuity.</summary>
    internal void Present(PresentationBatch batch)
    {
        InvalidateBlockActions();
        if (batch.ReplaceOutput)
        {
            _items.Clear();
            _lines.Clear();
            _rows.Clear();
            _rowGlyphs.Clear();
            _rowGlyphRemovals.Clear();
            _styles.Clear();
            _expandedDisclosures.Clear();
            _sourcePreviews.Clear();
            _sourceDocument = null;
            _disclosureHeaders.Clear();
            _disclosureLines.Clear();
            _focusedDisclosure = null;
            _fencedRows.Clear();
            _fencedIds.Clear();
            _retiredFencedItems.Clear();
            _toolIndicators.Clear();
            ToolActivities = [];
            _itemBytes = RetainedBytes = 0;
            _nextId = 0;
            _top = 0;
            _anchor = _end = null;
            _clearBeforeId = null;
            _clearFirstItem = null;
            _clearPending = false;
            Evicted = 0;
            AtBottom = true;
            NewCount = 0;
        }

        // Capture selection before placement changes invalidate the retained item coordinates.
        var top = TopId;
        var anchor = CaptureSelectionPoint(_anchor);
        var end = CaptureSelectionPoint(_end);
        List<(PresentationItem Item, LinkedListNode<RetainedItem>? Node)>? trailingAppends = null;

        // Admit each item's retained metadata before projecting its visible content and controls.
        foreach (var incoming in batch.Items)
        {
            var item = PrepareRetentionItem(incoming);
            if (!_clearPending && item is PresentationTextItem { EditFeedback: { } row } edit && PlaceEditFeedback(edit, row, out var changed))
            {
                if (changed)
                {
                    trailingAppends ??= [];
                    trailingAppends.Clear();
                }

                continue;
            }

            if (_clearPending)
            {
                _clearFirstItem = item;
                _clearPending = false;
            }

            var retained = Retain(item);
            AppendRetainedItem(item, retained);
            trailingAppends?.Add((item, retained));
        }

        if (trailingAppends is null)
        {
            return;
        }

        // Rebuild once, then replay the suffix after the last placement. A nonretained streaming
        // item can still have a visible tail, so it must not disappear from this batch's projection.
        var unseen = NewCount;
        var evicted = Evicted;
        var firstTrailing = trailingAppends.Select(entry => entry.Node).FirstOrDefault(node => node?.List == _items);
        ReprojectRetainedItems(top, firstTrailing);
        foreach (var entry in trailingAppends)
        {
            AppendRetainedItem(entry.Item, entry.Node?.List == _items ? entry.Node : null);
        }

        NewCount = unseen;
        Evicted = evicted;

        // Restore selection only if both original selected items survived replacement and eviction.
        if (RestoreSelectionPoint(anchor) is { } first && RestoreSelectionPoint(end) is { } last)
        {
            _anchor = first;
            _end = last;
        }
    }

    /// <summary>Retains an input echo with exactly one blank line before it, including after reflow.</summary>
    internal void EchoInput(string prompt, string text)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(text);
        Present(new PresentationBatch([new PresentationUserInputItem(prompt, text)]));
    }

    /// <summary>Projects shared semantic items using the existing Markdown layout rules.</summary>
    internal static IReadOnlyList<PresentationTextSegment> Project(
        PresentationItem item,
        int width,
        Action<PresentationTextSegment, MarkdownCodeBlock, string, int>? frameRow = null)
    {
        IReadOnlyList<PresentationTextSegment> segments;
        bool startsAnswer;
        switch (item)
        {
            case PresentationUserInputItem echo:
                return [new(echo.Prompt, PresentationTextRole.ComposerPrompt), new(echo.Text + "\n", PresentationTextRole.UserPrompt)];
            case PresentationTextItem text:
                return text.Segments;
            case PresentationSourceItem source:
                segments = [new(source.SafeSource, PresentationTextRole.Default)];
                startsAnswer = source.StartsAnswerBlock;
                break;
            case PresentationMarkdownItem markdown:
                try
                {
                    segments = TuiMarkdownLayout.Format(markdown.Document, width, markdown.RawSource, frameRow);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    segments = [new(markdown.SafeSource, PresentationTextRole.Default)];
                }

                startsAnswer = markdown.StartsAnswerBlock;
                break;
            default:
                throw new InvalidOperationException("Interactive output requires safe semantic presentation.");
        }

        return startsAnswer ? [new("\n", PresentationTextRole.Default), .. segments] : segments;
    }

    /// <summary>Gets the retained UTF-8 text size.</summary>
    internal int RetainedBytes { get; private set; }

    /// <summary>Gets the retained logical chunk count.</summary>
    internal int Count => _lines.Count;

    /// <summary>Gets the number of evicted chunks.</summary>
    internal long Evicted { get; private set; }

    /// <summary>Gets whether the viewport follows incoming output.</summary>
    internal bool AtBottom { get; private set; } = true;

    /// <summary>Gets the number of unseen output updates.</summary>
    internal int NewCount { get; private set; }

    /// <summary>Gets the stable identifier of the top visible chunk.</summary>
    internal long? TopId => _rows.Count > _top ? _rows[_top].Line.Id : null;

    /// <summary>Gets retained logical text for diagnostics.</summary>
    internal IReadOnlyList<string> Lines => _lines.Select(line => line.Text).ToArray();

    /// <summary>Gets only validated targets belonging to retained, projected text.</summary>
    internal IReadOnlyList<Uri> Links => _styles.Values.SelectMany(ranges => ranges)
        .Select(range => range.Link).OfType<Uri>().DistinctBy(link => link.AbsoluteUri, StringComparer.Ordinal).Take(_limits.MaximumLinks).ToArray();

    /// <summary>Starts a fresh viewport while keeping bounded history available above it.</summary>
    internal void ClearView()
    {
        InvalidateBlockActions();
        _clearBeforeId = _nextId;
        _clearPending = true;
        _clearFirstItem = null;
        _anchor = _end = null;
        AtBottom = true;
        NewCount = 0;
    }

    /// <summary>Returns selected source text without inserting soft-wrap line breaks.</summary>
    internal string SelectedText()
    {
        if (_anchor is null || _end is null)
        {
            return string.Empty;
        }

        var (first, last) = OrderedSelection();
        if (_sourceDocument is { } source)
        {
            return source.CopyRange(SourceDisplayOffset(first), SourceDisplayOffset(last));
        }

        var selected = new StringBuilder();
        var firstLine = true;
        foreach (var line in _lines)
        {
            if (line.Id < first.Line || line.Id > last.Line)
            {
                continue;
            }

            _fencedRows.TryGetValue(line.Id, out var frame);
            if (frame is { Part: not 1 })
            {
                continue; // Frame rows are decoration, not selectable answer characters.
            }

            if (!firstLine && !line.Continued)
            {
                selected.Append('\n');
            }

            firstLine = false;
            var start = Math.Max(line.Id == first.Line ? first.Offset : 0, frame?.DecorationCharacters ?? 0);
            var end = line.Id == last.Line ? last.Offset : line.Text.Length;
            selected.Append(line.Text.AsSpan(start, Math.Max(0, end - start)));
        }

        return selected.ToString();
    }

    /// <summary>Removes terminal control sequences while preserving text and line endings.</summary>
    internal static string Safe(string text)
    {
        var normalized = text.ReplaceLineEndings("\n");
        var unsafeIndex = normalized.AsSpan().IndexOfAnyInRange('\0', '\u001f');
        if (unsafeIndex < 0 && normalized.AsSpan().IndexOfAnyInRange('\u007f', '\u009f') < 0)
        {
            return normalized;
        }

        var safe = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (!char.IsControl(character) || character == '\n')
            {
                safe.Append(character);
            }
            else
            {
                safe.Append(character == '\t' ? "    " : "?");
            }
        }

        return safe.ToString();
    }

    /// <summary>Shares the aggregate child retention budget without disturbing surviving selection anchors.</summary>
    internal void SetRetentionBudget(int bytes, int lines)
    {
        InvalidateBlockActions();
        _byteBudget = Math.Clamp(bytes, 0, _limits.MaximumTranscriptBytes);
        _lineBudget = Math.Clamp(lines, 0, _limits.MaximumTranscriptLines);
        TrimRetainedItems();

        Trim();
        _rowGlyphs.Clear();
    }

    private bool PlaceEditFeedback(PresentationTextItem item, EditFeedbackRow row, out bool changed)
    {
        // Search backwards through the visible retained items for an existing row or insertion point.
        changed = false;
        var replaced = false;
        var insertionFound = false;
        LinkedListNode<RetainedItem>? before = null;
        for (var node = _items.Last; node is not null; node = node.Previous)
        {
            var previous = node.Value.Item;
            if (previous is PresentationTextItem { EditFeedback: { } sibling } && sibling.EffectId == row.EffectId)
            {
                // A matching phase takes precedence over any insertion point, including a later retry receipt.
                if (sibling.Stage == row.Stage)
                {
                    if (row.Stage is EditFeedbackStage.Applied or EditFeedbackStage.Completed)
                    {
                        return false;
                    }

                    // Replaying the same promoted result must preserve its expanded findings.
                    if (row.CheckId is null && sibling.CheckId is null && sibling.Revision >= row.Revision)
                    {
                        return true;
                    }

                    if (sibling.CheckId != row.CheckId && !row.StartsCheck
                        && (sibling.Revision is null || row.Revision is null || sibling.Revision >= row.Revision))
                    {
                        return true;
                    }

                    // Replace the established row and retire its previous disclosure.
                    if (ReferenceEquals(previous, _clearFirstItem))
                    {
                        _clearFirstItem = item;
                    }

                    RemoveDisclosure(previous);
                    _itemBytes -= PresentationBytes(previous);
                    node.Value = new(item, default);
                    before = null;
                    replaced = true;
                    break;
                }

                // Remember a fallback position while continuing the search for an existing check.
                if (!insertionFound)
                {
                    if (sibling.Stage < row.Stage)
                    {
                        insertionFound = true;
                        if (row.Stage != EditFeedbackStage.Applied && (sibling.Stage >= EditFeedbackStage.Applied || row.Stage < EditFeedbackStage.Applied))
                        {
                            before ??= node.Next;
                        }
                    }
                    else
                    {
                        before = node;
                    }
                }
            }

            if (ReferenceEquals(previous, _clearFirstItem))
            {
                break;
            }
        }

        // The tail uses the ordinary append path. An interior update reuses the reflow projection.
        if (before is not null)
        {
            if (ReferenceEquals(before.Value.Item, _clearFirstItem))
            {
                _clearFirstItem = item;
            }

            _items.AddBefore(before, new RetainedItem(item, default));
        }
        else if (!replaced)
        {
            return false;
        }

        _itemBytes += PresentationBytes(item);
        TrimRetainedItems();
        changed = true;
        return true;
    }

    private SelectionBookmark? CaptureSelectionPoint(Point? point)
    {
        // Selection endpoints are relative to the retained item, including items sharing a logical line.
        if (point is { } cursor)
        {
            for (var node = _items.Last; node is not null; node = node.Previous)
            {
                var start = node.Value.Start;
                if (start.Line < cursor.Line || (start.Line == cursor.Line && start.Offset <= cursor.Offset))
                {
                    var offset = cursor.Line == start.Line ? cursor.Offset - start.Offset : cursor.Offset;
                    return new(node, node.Value.Item, cursor.Line - start.Line, offset);
                }
            }
        }

        // A missing or already evicted endpoint cannot be mapped to the new projection.
        return null;
    }

    private Point? RestoreSelectionPoint(SelectionBookmark? bookmark)
    {
        // Discard the bookmark if eviction or replacement removed its original item.
        if (bookmark is not { } saved || saved.Node.List != _items || !ReferenceEquals(saved.Item, saved.Node.Value.Item))
        {
            return null;
        }

        // Rebase the cursor on the new line ids and check rendered-line retention independently.
        var start = saved.Node.Value.Start;
        var lineId = start.Line + saved.LineOffset;
        var offset = saved.LineOffset == 0 ? start.Offset + saved.CharacterOffset : saved.CharacterOffset;
        return _lines.Any(line => line.Id == lineId && offset <= line.Text.Length) ? new Point(lineId, offset) : null;
    }

    private LinkedListNode<RetainedItem>? Retain(PresentationItem item)
    {
        var bytes = PresentationBytes(item);
        var node = _items.AddLast(new RetainedItem(item, default));
        _itemBytes += bytes;
        TrimRetainedItems();

        // The newest item survives unless eviction empties the retained history.
        return node.List is null ? null : node;
    }

    private void TrimRetainedItems()
    {
        while (_items.Count > _lineBudget || _itemBytes > _byteBudget)
        {
            var removed = _items.First?.Value.Item ?? throw new InvalidOperationException("Missing retained transcript item.");
            _items.RemoveFirst();
            _itemBytes -= PresentationBytes(removed);
            RemoveDisclosure(removed);
        }
    }

    private static int PresentationBytes(PresentationItem item)
    {
        return item switch
        {
            PresentationUserInputItem echo => Encoding.UTF8.GetByteCount(echo.Prompt) + Encoding.UTF8.GetByteCount(echo.Text) + 1,
            PresentationTextItem text => text.Segments.Sum(segment => Encoding.UTF8.GetByteCount(segment.Text))
                + (text.Disclosure is { } disclosure
                    ? Encoding.UTF8.GetByteCount(disclosure.Summary) + Encoding.UTF8.GetByteCount(disclosure.Id)
                        + Encoding.UTF8.GetByteCount(disclosure.Header?.Text ?? string.Empty)
                    : 0)
                + (text.SourceDetail?.Source is { } script ? Encoding.UTF8.GetByteCount(script) : 0),
            PresentationSourceItem source => Encoding.UTF8.GetByteCount(source.SafeSource),
            PresentationMarkdownItem markdown => Encoding.UTF8.GetByteCount(markdown.SafeSource)
                + (ReferenceEquals(markdown.RawSource, markdown.SafeSource) ? 0 : Encoding.UTF8.GetByteCount(markdown.RawSource))
                + FencedMetadataBytes(markdown.Document.Blocks),
            _ => 0,
        };
    }

    private void ReprojectRetainedItems(long? previousTopId, LinkedListNode<RetainedItem>? stopBefore = null)
    {
        InvalidateBlockActions();
        _fencedRows.Clear();
        var followedTail = AtBottom;
        var unseen = NewCount;
        var evicted = Evicted;
        var previousTop = previousTopId is { } id ? FindFirstRow(id) : 0;
        var previousRowCount = Math.Max(1, _rows.Count);

        // Rebuild width-dependent rows and controls from retained items, preserving the clear boundary.
        _lines.Clear();
        _rows.Clear();
        _rowGlyphs.Clear();
        _styles.Clear();
        _disclosureHeaders.Clear();
        _disclosureLines.Clear();
        _anchor = _end = null;
        var cleared = _clearBeforeId is not null;
        _clearBeforeId = cleared ? 0 : null;
        RetainedBytes = 0;
        _nextId = 0;
        AtBottom = true;
        for (var node = _items.First; node is not null && node != stopBefore; node = node.Next)
        {
            var item = node.Value.Item;
            if (cleared && ReferenceEquals(item, _clearFirstItem))
            {
                _clearBeforeId = _nextId;
            }

            AppendItem(item, node);
        }

        if (cleared && _clearPending)
        {
            _clearBeforeId = _nextId;
        }

        // Restore follow and unread state after replay, approximating the prior scroll position.
        AtBottom = followedTail;
        NewCount = unseen;
        Evicted = evicted;
        _top = followedTail || _rows.Count == 0
            ? Math.Max(0, _rows.Count - _height)
            : Math.Clamp((int)((long)Math.Max(0, previousTop) * _rows.Count / previousRowCount), 0, _rows.Count - 1);
    }

    private void DrawRow(ISurface surface, int y, Row row, bool selected, Point first, Point last)
    {
        var selectionStart = selected ? Math.Max(row.Start, row.Line.Id == first.Line ? first.Offset : row.Start) : -1;
        var selectionEnd = selected ? Math.Min(row.End, row.Line.Id == last.Line ? last.Offset : row.End) : -1;
        _styles.TryGetValue(row.Line.Id, out var ranges);
        var rangeIndex = 0;
        if (ranges is not null)
        {
            while (rangeIndex < ranges.Count && ranges[rangeIndex].End <= row.Start)
            {
                rangeIndex++;
            }
        }

        var focused = _focusedDisclosure is not null && _disclosureHeaders.TryGetValue(row.Line.Id, out var header)
            && header.Id == _focusedDisclosure ? header : (DisclosureHeader?)null;
        var x = _fencedRows.TryGetValue(row.Line.Id, out var fencedRow) && fencedRow.Part == 1 && fencedRow.DecorationCharacters == 0
            ? UnicodeWidth.GetWidth(fencedRow.Prefix) + 2 : 0;
        foreach (var glyph in GetRowGlyphs(row))
        {
            if (x + glyph.Width > surface.Size.Width)
            {
                break;
            }

            while (ranges is not null && rangeIndex < ranges.Count && ranges[rangeIndex].End <= glyph.Offset)
            {
                rangeIndex++;
            }

            var style = ranges is not null && rangeIndex < ranges.Count && ranges[rangeIndex].Start <= glyph.Offset
                ? ResolveStyle(ranges[rangeIndex].Role).WithHyperlink(ranges[rangeIndex].Link)
                : row.Line.Style;
            if (_sourceDocument is not null)
            {
                // Full-source tokens share the code pane background, not the modal chrome.
                style = style.WithBackground(ResolveStyle(PresentationTextRole.OutputStreamPaneRole).Background);
            }

            if (focused is { } control && control.Contains(glyph.Offset))
            {
                style = style.WithAttribute(CellAttributes.Underline, true);
            }

            if (glyph.Offset >= selectionStart && glyph.Offset < selectionEnd)
            {
                style = style.WithAttribute(CellAttributes.Reverse, true);
            }

            var text = glyph.Text ?? _asciiGlyphs[row.Line.Text[glyph.Offset]];
            surface.Set(x, y, Cell.Glyph(text, style, glyph.Width));
            if (glyph.Width == 2)
            {
                surface.Set(x + 1, y, Cell.Continuation(style));
            }

            x += glyph.Width;
        }

        DrawFencedFrame(surface, y, row);
    }

    private string? HitDisclosure(Row row, int x)
    {
        if (!_disclosureHeaders.TryGetValue(row.Line.Id, out var header) || header.Id.StartsWith("fence:", StringComparison.Ordinal))
        {
            return null;
        }

        if (header.End is null)
        {
            return header.Id;
        }

        if (x < 0 || x >= _width)
        {
            return null;
        }

        var column = 0;
        foreach (var glyph in GetRowGlyphs(row))
        {
            column += glyph.Width;
            if (x < column)
            {
                return column <= _width && header.Contains(glyph.Offset) ? header.Id : null;
            }
        }

        return null;
    }

    private DisplayGlyph[] GetRowGlyphs(Row row)
    {
        var key = new RowKey(row.Line.Id, row.Start, row.End);
        if (_rowGlyphs.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (_rowGlyphs.Count >= _limits.MaximumGlyphCacheRows)
        {
            _rowGlyphs.Clear();
        }

        var graphemes = Graphemes.Split(row.Line.Text[row.Start..row.End]);
        var glyphs = new DisplayGlyph[graphemes.Count];
        var offset = row.Start;
        for (var index = 0; index < graphemes.Count; index++)
        {
            var grapheme = graphemes[index];
            var width = Math.Clamp(grapheme.Width, 1, 2);
            var text = grapheme.Text.Length == 1 && grapheme.Text[0] < 128
                ? null
                : grapheme.Width == 0 ? "\u25cc" + grapheme.Text : grapheme.Text;
            glyphs[index] = new DisplayGlyph(offset, width, text);
            offset += grapheme.Text.Length;
        }

        _rowGlyphs.Add(key, glyphs);
        return glyphs;
    }

    private int TranscriptRowAt(int surfaceRow) => _top + surfaceRow - _transcriptStartRow;

    private void MoveSelectionEnd(MouseEvent mouse)
    {
        var row = _rows[Math.Clamp(TranscriptRowAt(mouse.Y), 0, _rows.Count - 1)];
        var offset = row.Start;
        var column = _fencedRows.TryGetValue(row.Line.Id, out var frame) && frame.Part == 1 && frame.DecorationCharacters == 0
            ? UnicodeWidth.GetWidth(frame.Prefix) + 2 : 0;
        foreach (var (element, width) in Elements(row.Line.Text, row.Start, row.End))
        {
            if (column + width > mouse.X)
            {
                break;
            }

            offset += element.Length;
            column += width;
        }

        _end = new Point(row.Line.Id, offset);
    }

    private static IEnumerable<(string Element, int Width)> Elements(string text, int start = 0, int? end = null)
    {
        var elements = StringInfo.GetTextElementEnumerator(text, start);
        var limit = end ?? text.Length;
        while (elements.MoveNext() && elements.ElementIndex < limit)
        {
            var element = elements.GetTextElement();
            yield return (element, Math.Clamp(Graphemes.MeasureWidth(element), 1, 2));
        }
    }

    private void ExtendSelection(KeyEvent key)
    {
        _end ??= new Point(_rows[_top].Line.Id, _rows[_top].Start);
        _anchor ??= _end;
        var end = _end.Value;
        var rowIndex = FindRow(end);
        if (rowIndex < 0)
        {
            // Eviction removed the previous endpoint; start at the retained viewport.
            rowIndex = _top;
            _anchor = _end = new Point(_rows[rowIndex].Line.Id, _rows[rowIndex].Start);
            end = _end.Value;
        }

        var current = _rows[rowIndex];
        var offset = end.Offset;
        if (key.Code is KeyCode.Left or KeyCode.Right)
        {
            var boundaries = StringInfo.ParseCombiningCharacters(current.Line.Text);
            if (key.Code == KeyCode.Left && offset > 0)
            {
                offset = boundaries.Last(value => value < offset);
            }
            else if (key.Code == KeyCode.Right && offset < current.Line.Text.Length)
            {
                offset = boundaries.FirstOrDefault(value => value > offset, current.Line.Text.Length);
            }
            else
            {
                rowIndex = Math.Clamp(rowIndex + (key.Code == KeyCode.Left ? -1 : 1), 0, _rows.Count - 1);
                current = _rows[rowIndex];
                offset = key.Code == KeyCode.Left ? current.End : current.Start;
            }
        }
        else if (key.Code is KeyCode.Home or KeyCode.End)
        {
            offset = key.Code == KeyCode.Home ? current.Start : current.End;
        }
        else
        {
            var column = Elements(current.Line.Text, current.Start, offset).Sum(element => element.Width);
            var direction = key.Code is KeyCode.Up or KeyCode.PageUp ? -1 : 1;
            var distance = key.Code is KeyCode.PageUp or KeyCode.PageDown ? _height : 1;
            rowIndex = Math.Clamp(rowIndex + (direction * distance), 0, _rows.Count - 1);
            current = _rows[rowIndex];
            offset = current.Start;
            foreach (var (element, width) in Elements(current.Line.Text, current.Start, current.End))
            {
                if (width > column)
                {
                    break;
                }

                offset += element.Length;
                column -= width;
            }
        }

        _end = new Point(current.Line.Id, offset);
        var caretRow = FindRow(new Point(current.Line.Id, offset));
        _top = Math.Clamp(_top, Math.Max(0, caretRow - _height + 1), caretRow);
        AtBottom = false;
    }

    private (Point First, Point Last) OrderedSelection()
    {
        return _anchor is { } anchor && _end is { } end
        ? (anchor.Line < end.Line || (anchor.Line == end.Line && anchor.Offset <= end.Offset) ? (anchor, end) : (end, anchor))
        : (new Point(0, 0), new Point(0, 0));
    }

    private void Scroll(int amount)
    {
        InvalidateBlockActions();
        _clearBeforeId = null;
        _top = Math.Clamp(_top + amount, 0, Math.Max(0, _rows.Count - _height));
        AtBottom = _top == Math.Max(0, _rows.Count - _height);
        if (AtBottom)
        {
            NewCount = 0;
        }
    }

    private void Wrap(Line line)
    {
        var start = 0;
        var end = 0;
        var column = 0;
        foreach (var grapheme in Graphemes.Split(line.Text))
        {
            var width = Math.Clamp(grapheme.Width, 1, 2);
            if (column + width > _width && end > start)
            {
                _rows.Add(new Row(line, start, end));
                start = end;
                column = 0;
            }

            end += grapheme.Text.Length;
            column += width;
        }

        _rows.Add(new Row(line, start, end));
    }

    private void AppendRetainedItem(PresentationItem item, LinkedListNode<RetainedItem>? node)
    {
        if (node is null && item is PresentationTextItem { Disclosure: not null } or PresentationTextItem { SourceDetail: not null })
        {
            return;
        }

        AppendItem(item, node);
        if (node is null && item is PresentationMarkdownItem markdown)
        {
            RemoveFencedSource(markdown);
        }
    }

    private void AppendItem(PresentationItem item, LinkedListNode<RetainedItem>? node)
    {
        // Source views render their document directly. Normalize spacing for ordinary input echoes.
        if (_sourceDocument is { } sourceDocument)
        {
            AppendSourceDocument(sourceDocument);
            return;
        }

        if (item is PresentationUserInputItem)
        {
            NormalizeInputBoundary();
        }

        // Record the actual start after input spacing, before segments can share or create lines.
        if (node is not null)
        {
            var start = _lines.Count > 0 ? new Point(_lines[^1].Id, _lines[^1].Text.Length) : new Point(_nextId, 0);
            node.Value = new(item, start);
        }

        // Project the segments and associate interactive headers and fenced blocks with their rows.
        var frames = new Dictionary<PresentationTextSegment, FencedRow>(ReferenceEqualityComparer.Instance);
        var blocks = new Dictionary<MarkdownFencedBody, FencedBlock>(ReferenceEqualityComparer.Instance);
        var firstId = _nextId;
        var scriptBlockStart = _lines.LastOrDefault() is { Text.Length: 0 } tail ? tail.Id : _nextId;
        PresentationTextSegment? disclosureHeader = null;
        var segments = item is PresentationTextItem { Disclosure: { } } disclosureItem
            ? ProjectDisclosure(disclosureItem, header => disclosureHeader = header) : Project(item, _width > 0 ? _width : 80, (segment, code, prefix, part) =>
            {
                if (item is PresentationMarkdownItem markdown && code.FencedBody is { } body)
                {
                    if (!blocks.TryGetValue(body, out var owner))
                    {
                        owner = new FencedBlock(markdown, body, code.Language ?? "text", GetBlockId(markdown, body.Ordinal));
                        blocks.Add(body, owner);
                    }

                    frames.Add(segment, new FencedRow(owner, prefix, part == 3 ? 1 : part, part == 3));
                }
            });
        var openToolBlock = item is PresentationTextItem { SourceDetail: not null, Segments.Count: > 0 } script
            ? InteractionPresentationFormatter.ContinueToolBlock(script.Segments[^1].Text, script.EndsWithToolDetailPlaceholder)
            : null;
        foreach (var segment in segments)
        {
            var display = openToolBlock is not null && item is PresentationTextItem text && ReferenceEquals(segment, text.Segments[^1])
                ? segment with { Text = openToolBlock } : segment;
            display.Validate();
            var controlId = ReferenceEquals(segment, disclosureHeader) && item is PresentationTextItem { Disclosure: { } heading }
                ? heading.Id
                : null;
            AppendContent(display, frames.GetValueOrDefault(segment), controlId);
        }

        // Register the rendered detail rows after line identities have been assigned.
        if (item is PresentationTextItem { Disclosure: { } disclosure })
        {
            var lines = _lines.Where(line => line.Id >= firstId && !string.IsNullOrEmpty(line.Text)).ToArray();
            foreach (var line in lines)
            {
                _disclosureLines[line.Id] = disclosure.Id;
            }
        }

        AppendScriptSource(item, openToolBlock, scriptBlockStart);
    }

    private IEnumerable<PresentationTextSegment> ProjectDisclosure(PresentationTextItem item, Action<PresentationTextSegment> observeHeader)
    {
        var disclosure = item.Disclosure ?? throw new InvalidOperationException("Missing disclosure metadata.");
        var expanded = _expandedDisclosures.Contains(disclosure.Id);
        foreach (var segment in ProjectDisclosurePrefix(item, expanded))
        {
            yield return segment;
        }

        var header = new PresentationTextSegment($"[{(expanded ? '-' : '+')}] {disclosure.Summary}\n", disclosure.Role);
        observeHeader(header);
        yield return header;
        if (!expanded)
        {
            yield break;
        }

        if (!FitsDisclosure(item))
        {
            yield return new("   └ Details omitted by transcript retention limits.\n", PresentationTextRole.Warning);
            yield break;
        }

        foreach (var segment in ProjectDisclosureDetails(item))
        {
            yield return segment;
        }
    }

    private static IEnumerable<PresentationTextSegment> ProjectDisclosureDetails(PresentationTextItem item)
    {
        var disclosure = item.Disclosure ?? throw new InvalidOperationException("Missing disclosure metadata.");
        var skip = disclosure.DetailsOffset;
        foreach (var segment in item.Segments)
        {
            if (skip < segment.Text.Length)
            {
                yield return segment with { Text = segment.Text[Math.Max(0, skip)..] };
            }

            skip = Math.Max(0, skip - segment.Text.Length);
        }
    }

    private static IEnumerable<PresentationTextSegment> ProjectDisclosurePrefix(PresentationTextItem item, bool expanded)
    {
        var disclosure = item.Disclosure ?? throw new InvalidOperationException("Missing disclosure metadata.");
        if (!disclosure.PreserveHeader)
        {
            yield return new("\n", PresentationTextRole.Default);
            yield break;
        }

        if (disclosure.Header is { } header)
        {
            yield return new("\n", PresentationTextRole.Default);
            yield return header;
        }

        var remaining = disclosure.DetailsOffset;
        foreach (var segment in item.Segments)
        {
            if (remaining <= 0)
            {
                break;
            }

            var length = Math.Min(remaining, segment.Text.Length);
            yield return segment with { Text = segment.Text[..length] };
            remaining -= length;
        }

        yield return new(InteractionPresentationFormatter.ToolBlockDetailIndent + (expanded ? "│ " : "└ "), PresentationTextRole.Muted);
    }

    private PresentationItem PrepareRetentionItem(PresentationItem item)
    {
        if (item is PresentationTextItem { SourceDetail: { Source: { } source } detail } sourceItem
            && (source.Length > Threadsmith.Core.ToolSourceDetail.MaximumCharacters || PresentationBytes(item) > _byteBudget))
        {
            item = sourceItem with
            {
                SourceDetail = detail with { Source = null, Availability = Threadsmith.Core.ToolSourceAvailability.RetentionLimitExceeded },
            };
        }

        if (item is not PresentationTextItem { Disclosure: { } disclosure } text)
        {
            return item;
        }

        if (FitsDisclosure(text))
        {
            return item;
        }

        return new PresentationTextItem([
            .. ProjectDisclosurePrefix(text, expanded: true),
            new(disclosure.Summary + "\n", disclosure.Role),
            new("   └ Details omitted by transcript retention limits.\n", PresentationTextRole.Warning),
        ])
        { EditFeedback = text.EditFeedback };
    }

    private bool FitsDisclosure(PresentationTextItem item)
    {
        var disclosure = item.Disclosure ?? throw new InvalidOperationException("Missing disclosure metadata.");
        return PresentationBytes(item) <= _byteBudget
            && FitsDisclosure(string.Concat(ProjectDisclosurePrefix(item, expanded: true).Select(segment => segment.Text))
                + "[-] " + disclosure.Summary + "\n" + string.Concat(ProjectDisclosureDetails(item).Select(segment => segment.Text)));
    }

    private bool FitsDisclosure(string projection)
    {
        var safe = Safe(projection);
        if (Encoding.UTF8.GetByteCount(safe) > _byteBudget)
        {
            return false;
        }

        long chunks = 0;
        foreach (var range in safe.AsSpan().Split('\n'))
        {
            var line = safe.AsSpan()[range];
            while (line.Length > _limits.MaximumTranscriptLineCharacters)
            {
                var boundary = 0;
                while (boundary < _limits.MaximumTranscriptLineCharacters)
                {
                    var length = StringInfo.GetNextTextElementLength(line[boundary..]);
                    if (length > _limits.MaximumTranscriptLineCharacters - boundary)
                    {
                        if (boundary == 0)
                        {
                            boundary = length;
                        }

                        break;
                    }

                    boundary += length;
                }

                line = line[boundary..];
                chunks++;
            }

            // Include an empty writable tail when a full chunk ends at a segment boundary.
            chunks += line.Length == _limits.MaximumTranscriptLineCharacters ? 2 : 1;
            if (chunks > _lineBudget)
            {
                return false;
            }
        }

        return true;
    }

    private bool FocusDisclosure(bool forward)
    {
        var headers = _disclosureHeaders.Where(pair => (_clearBeforeId is null || pair.Key >= _clearBeforeId)
                && GetActionableHeader(pair.Key) is not null)
            .OrderBy(pair => pair.Key).DistinctBy(pair => pair.Value.Id, StringComparer.Ordinal).ToArray();
        if (headers.Length == 0)
        {
            return false;
        }

        var current = Array.FindIndex(headers, pair => pair.Value.Id == _focusedDisclosure);
        var next = current < 0 ? (forward ? 0 : headers.Length - 1) : Math.Clamp(current + (forward ? 1 : -1), 0, headers.Length - 1);
        _focusedDisclosure = headers[next].Value.Id;
        var row = FindFirstRow(headers[next].Key);
        _top = Math.Clamp(_top, Math.Max(0, row - _height + 1), row);
        AtBottom = false;
        return true;
    }

    private bool ToggleDisclosure(string id)
    {
        if (!_items.Select(entry => entry.Item).OfType<PresentationTextItem>().Any(item => item.Disclosure?.Id == id || ScriptControlId(item.SourceDetail) == id))
        {
            return false;
        }

        var header = _disclosureHeaders.FirstOrDefault(pair => pair.Value.Id == id).Key;
        var offset = Math.Max(0, FindFirstRow(header) - _top);
        if (!_expandedDisclosures.Add(id))
        {
            _expandedDisclosures.Remove(id);
        }

        ReprojectRetainedItems(TopId);
        var newHeader = _disclosureHeaders.FirstOrDefault(pair => pair.Value.Id == id).Key;
        _top = Math.Max(0, FindFirstRow(newHeader) - offset);
        AtBottom = false;
        _focusedDisclosure = id;
        return true;
    }

    private void RemoveDisclosure(PresentationItem item)
    {
        if (item is PresentationMarkdownItem markdown)
        {
            RemoveFencedSource(markdown);
        }

        RemoveScriptSource(item);
        if (ReferenceEquals(item, _clearFirstItem))
        {
            _clearFirstItem = null;
        }

        if (item is not PresentationTextItem { Disclosure: { } disclosure })
        {
            return;
        }

        _expandedDisclosures.Remove(disclosure.Id);
        if (_focusedDisclosure == disclosure.Id)
        {
            _focusedDisclosure = null;
        }

        for (var index = _lines.Count - 1; index >= 0; index--)
        {
            var line = _lines[index];
            if (_disclosureLines.GetValueOrDefault(line.Id) != disclosure.Id)
            {
                continue;
            }

            _lines.RemoveAt(index);
            RetainedBytes -= line.Bytes;
            _styles.Remove(line.Id);
            _disclosureLines.Remove(line.Id);
            _disclosureHeaders.Remove(line.Id);
            _top = Math.Max(0, _top - RemoveRows(line.Id));
            Evicted++;
            if (_anchor?.Line == line.Id || _end?.Line == line.Id)
            {
                _anchor = _end = null;
            }
        }
    }

    private void NormalizeInputBoundary()
    {
        while (_lines.Count > 0 && string.IsNullOrWhiteSpace(_lines[^1].Text) && !_fencedRows.ContainsKey(_lines[^1].Id))
        {
            var line = _lines[^1];
            _lines.RemoveAt(_lines.Count - 1);
            RetainedBytes -= line.Bytes;
            _styles.Remove(line.Id);
            RemoveRows(line.Id);
            if (_anchor?.Line == line.Id || _end?.Line == line.Id)
            {
                _anchor = _end = null;
            }
        }

        // One empty separator row and one writable row for the echo. Removing the previous
        // empty tail first makes this exact rather than dependent on preceding event newlines.
        AddLine(string.Empty, CellStyle.Default, false);
        AddLine(string.Empty, CellStyle.Default, false);
    }

    private void AppendContent(PresentationTextSegment segment, FencedRow? frame = null, string? controlId = null)
    {
        var safe = Safe(segment.Text);
        if (safe.Length > 0 && safe[0] != '\n' && _lines.Count > 0
            && _fencedRows.TryGetValue(_lines[^1].Id, out var previousFrame) && previousFrame.Part == 2)
        {
            AddLine(string.Empty, CellStyle.Default, false);
        }

        var partStart = 0;
        var partIndex = 0;
        while (true)
        {
            if (_lines.Count == 0 || partIndex > 0)
            {
                AddLine(string.Empty, CellStyle.Default, false);
            }

            var newline = safe.IndexOf('\n', partStart);
            var partLength = (newline < 0 ? safe.Length : newline) - partStart;
            var text = safe.AsSpan(partStart, partLength);
            var offset = 0;
            do
            {
                if (_lines.Count == 0)
                {
                    AddLine(string.Empty, CellStyle.Default, true);
                }

                if (_lines[^1].Text.Length >= _limits.MaximumTranscriptLineCharacters)
                {
                    AddLine(string.Empty, CellStyle.Default, true);
                }

                if (text.IsEmpty)
                {
                    break;
                }

                var line = _lines[^1];
                var remaining = text[offset..];
                var length = Math.Min(_limits.MaximumTranscriptLineCharacters - line.Text.Length, remaining.Length);
                if (length < remaining.Length)
                {
                    var boundary = 0;
                    while (boundary < length)
                    {
                        var elementLength = StringInfo.GetNextTextElementLength(remaining[boundary..]);
                        if (elementLength > length - boundary)
                        {
                            if (boundary == 0)
                            {
                                boundary = elementLength;
                            }

                            break;
                        }

                        boundary += elementLength;
                    }

                    length = boundary;
                }

                var fragment = remaining[..length].ToString();

                // A pathological combining sequence must not defeat bounded retention.
                if (Encoding.UTF8.GetByteCount(fragment) > _limits.MaximumTranscriptBytes)
                {
                    fragment = "[oversized grapheme omitted]";
                }

                var appendedBytes = Encoding.UTF8.GetByteCount(fragment)
                    + (frame is not null && !_fencedRows.ContainsKey(_lines[^1].Id) ? 64 : 0);
                if (fragment.Length > 0)
                {
                    if (!_styles.TryGetValue(line.Id, out var ranges))
                    {
                        ranges = [];
                        _styles.Add(line.Id, ranges);
                    }

                    var range = new StyledRange(line.Text.Length, line.Text.Length + fragment.Length, segment.Role, segment.LinkTarget);
                    if (ranges.Count > 0 && ranges[^1].End == range.Start && ranges[^1].Role == range.Role
                        && string.Equals(ranges[^1].Link?.AbsoluteUri, range.Link?.AbsoluteUri, StringComparison.Ordinal))
                    {
                        ranges[^1] = ranges[^1] with { End = range.End };
                    }
                    else
                    {
                        ranges.Add(range);
                    }

                    if (controlId is not null)
                    {
                        _disclosureHeaders[line.Id] = new(controlId, range.Start, range.End);
                    }

                    if (!AtBottom)
                    {
                        NewCount++;
                    }
                }

                // Publish the fragment and frame ownership before rewrapping and enforcing retention.
                var replacement = line with
                {
                    Text = line.Text + fragment,
                    Bytes = line.Bytes + appendedBytes,
                    Continued = line.Continued || (frame?.SoftWrapped == true && offset == 0),
                };
                _lines[^1] = replacement;
                if (frame is not null)
                {
                    _fencedRows[line.Id] = frame with
                    {
                        DecorationCharacters = frame.Part == 1 ? Math.Clamp(frame.Prefix.Length + 2 - offset, 0, fragment.Length) : fragment.Length,
                    };
                    frame.Block.FirstId = Math.Min(frame.Block.FirstId, line.Id);
                    frame.Block.LastId = line.Id;
                    if (frame.Part == 0 && !line.Continued)
                    {
                        frame.Block.HeaderId = line.Id;
                        _disclosureHeaders[line.Id] = new(BlockControlId(frame.Block));
                    }
                }

                RetainedBytes += appendedBytes;
                RemoveRows(line.Id);
                if (_width > 0)
                {
                    Wrap(replacement);
                }

                offset += length;
                Trim();
            }
            while (offset < text.Length);

            if (newline < 0)
            {
                break;
            }

            partStart = newline + 1;
            partIndex++;
        }
    }

    private void AddLine(string text, CellStyle style, bool continued)
    {
        var line = new Line(_nextId++, text, style, Encoding.UTF8.GetByteCount(text), continued);
        _lines.Add(line);
        RetainedBytes += line.Bytes;
        if (_width > 0)
        {
            Wrap(line);
        }

        if (!AtBottom)
        {
            NewCount++;
        }

        Trim();
    }

    private void Trim()
    {
        while (_lines.Count > _lineBudget || RetainedBytes > _byteBudget)
        {
            var first = _lines[0];
            RetainedBytes -= first.Bytes;
            _lines.RemoveAt(0);
            _styles.Remove(first.Id);
            _fencedRows.Remove(first.Id);
            InvalidateBlockActions();
            _disclosureHeaders.Remove(first.Id);
            _disclosureLines.Remove(first.Id);
            var removed = RemoveRows(first.Id);
            _top = Math.Max(0, _top - removed);
            Evicted++;
        }
    }

    private readonly record struct RetainedItem(PresentationItem Item, Point Start);

    private readonly record struct SelectionBookmark(LinkedListNode<RetainedItem> Node, PresentationItem Item, long LineOffset, int CharacterOffset);

    private sealed record Line(long Id, string Text, CellStyle Style, int Bytes, bool Continued);

    private int RemoveRows(long lineId)
    {
        var first = FindFirstRow(lineId);
        if (first < 0)
        {
            RemoveCachedRows(lineId);
            return 0;
        }

        var low = first;
        var high = _rows.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (_rows[middle].Line.Id <= lineId)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        var count = low - first;
        _rows.RemoveRange(first, count);
        RemoveCachedRows(lineId);

        return count;
    }

    private int FindFirstRow(long lineId)
    {
        var low = 0;
        var high = _rows.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (_rows[middle].Line.Id < lineId)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low < _rows.Count && _rows[low].Line.Id == lineId ? low : -1;
    }

    private int FindRow(Point point)
    {
        var first = FindFirstRow(point.Line);
        if (first < 0)
        {
            return -1;
        }

        var low = first;
        var high = _rows.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            var row = _rows[middle];
            if (row.Line.Id < point.Line || (row.Line.Id == point.Line && row.End < point.Offset))
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low < _rows.Count
            && _rows[low].Line.Id == point.Line
            && _rows[low].Start <= point.Offset
            && _rows[low].End >= point.Offset
                ? low
                : -1;
    }

    private void RemoveCachedRows(long lineId)
    {
        _rowGlyphRemovals.Clear();
        foreach (var key in _rowGlyphs.Keys)
        {
            if (key.LineId == lineId)
            {
                _rowGlyphRemovals.Add(key);
            }
        }

        foreach (var key in _rowGlyphRemovals)
        {
            _rowGlyphs.Remove(key);
        }
    }

    private static string FitActivity(InteractionActivity activity, int width)
    {
        var text = activity.Format();
        if (Graphemes.MeasureWidth(text) <= width)
        {
            return text;
        }

        var elapsed = text[activity.Label.Length..];
        var available = Math.Max(0, width - Graphemes.MeasureWidth(elapsed) - 1);
        var label = new StringBuilder();
        foreach (var glyph in Graphemes.Split(activity.Label))
        {
            if (glyph.Width > available)
            {
                break;
            }

            label.Append(glyph.Text);
            available -= glyph.Width;
        }

        return label + "…" + elapsed;
    }

    private static string[] CreateAsciiGlyphs()
    {
        var glyphs = new string[128];
        for (var index = 0; index < glyphs.Length; index++)
        {
            glyphs[index] = new string((char)index, 1);
        }

        return glyphs;
    }

    private readonly record struct Row(Line Line, int Start, int End);

    private readonly record struct RowKey(long LineId, int Start, int End);

    private readonly record struct DisplayGlyph(int Offset, int Width, string? Text);

    private readonly record struct Point(long Line, int Offset);

    private readonly record struct StyledRange(int Start, int End, PresentationTextRole Role, Uri? Link);

    private readonly record struct DisclosureHeader(string Id, int Start = 0, int? End = null)
    {
        public bool Contains(int offset) => offset >= Start && (End is not { } end || offset < end);
    }
}
