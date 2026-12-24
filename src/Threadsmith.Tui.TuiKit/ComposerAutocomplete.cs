namespace Threadsmith.Tui.TuiKit;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using TUIKit;
using TUIKit.Input;
using TUIKit.Widgets;

/// <summary>Keeps transient suggestion selection and dismissal separate from the editable draft.</summary>
internal sealed class ComposerAutocomplete : IDisposable, ISuggestionProvider
{
    private const int MaximumRows = 6;
    private readonly ComposerCommandCompletion _completion;
    private readonly AutocompleteOverlay _overlay;
    private readonly Action<string> _accept;
    private readonly TuiKitCommandDiscovery _discovery;
    private readonly Func<RepositoryMentionCatalog?>? _mentionSource;
    private IReadOnlyList<ComposerMentionSuggestion> _mentionSuggestions = [];
    private IReadOnlyList<string> _mentionLabels = [];
    private Observation? _observed;
    private bool _continuingType;

    /// <summary>Initializes a new instance of the <see cref="ComposerAutocomplete"/> class.</summary>
    internal ComposerAutocomplete(TuiKitCommandDiscovery discovery, ComposerCommandCompletion completion, Action<string> accept, Func<RepositoryMentionCatalog?>? mentionSource = null)
    {
        _completion = completion;
        _accept = accept;
        _discovery = discovery;
        _mentionSource = mentionSource;
        _overlay = new AutocompleteOverlay(this) { MaxRows = MaximumRows };
        _overlay.Accepted += _accept;
    }

    /// <summary>Gets the unchanged draft targeted by the current suggestions.</summary>
    internal ComposerCompletionTarget? Target { get; private set; }

    /// <summary>Gets the unchanged draft and exact catalog targeted by mention suggestions.</summary>
    internal ComposerMentionTarget? MentionTarget { get; private set; }

    /// <summary>Gets whether suggestions currently own navigation and acceptance keys.</summary>
    internal bool IsVisible => _overlay.IsVisible;

    /// <inheritdoc />
    public void Dispose()
    {
        _overlay.Accepted -= _accept;
        _overlay.Hide();
        Target = null;
        MentionTarget = null;
        _mentionSuggestions = [];
        _mentionLabels = [];
        _observed = null;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Suggest(string input)
    {
        return MentionTarget is null ? _discovery.Suggest(input) : _mentionLabels;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> SuggestAsync(string input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Suggest(input));
    }

    /// <summary>Retry an empty result on redraw, never a visible selection or dismissed list.</summary>
    internal void CatalogPublished()
    {
        if (Target is null && _mentionSuggestions.Count == 0 && _observed is { Enabled: true } observation
            && observation.Buffer.Text.Contains('@'))
        {
            _observed = null;
        }
    }

    /// <summary>Recomputes only after a destination change, preserving navigation and dismissal across frames.</summary>
    internal void Refresh(ComposerBuffer buffer, ComposerPurpose purpose, long epoch, bool enabled, bool preserveVisibleMention = false)
    {
        // Acceptance must use the row already shown, not a new row at a changed destination.
        if (preserveVisibleMention && IsVisible && MentionTarget is not null)
        {
            return;
        }

        // Unrelated frames and catalog publication alone must not reset selection or dismissal.
        var observation = new Observation(buffer, buffer.Revision, buffer.Caret, buffer.Anchor, purpose, epoch, enabled);
        if (observation == _observed)
        {
            return;
        }

        // Slash command matching is unchanged and takes priority over mention matching.
        _observed = observation;
        Target = enabled ? _completion.Capture(buffer, purpose, epoch) : null;
        MentionTarget = enabled && Target is null
            ? ComposerMentionCompletion.Capture(buffer, purpose, epoch, _mentionSource?.Invoke())
            : null;
        _mentionSuggestions = MentionTarget is { } mention ? ComposerMentionCompletion.Suggest(mention) : [];
        _mentionLabels = _mentionSuggestions.Select(suggestion => suggestion.Label).ToArray();
        if (Target is { } target)
        {
            _overlay.SetInput(target.Prefix);
        }
        else if (MentionTarget is { } mentionTarget)
        {
            _overlay.SetInput("@" + mentionTarget.Query);
        }
        else
        {
            _overlay.Hide();
        }
    }

    /// <summary>Resolves the selected display row and checks the current publication before editing.</summary>
    internal bool TryApplyMention(ComposerBuffer buffer, ComposerPurpose purpose, long epoch, string label)
    {
        var suggestion = _mentionSuggestions.FirstOrDefault(item => string.Equals(item.Label, label, StringComparison.Ordinal));
        return MentionTarget is { } target && suggestion is not null
            && ComposerMentionCompletion.TryApply(target, buffer, purpose, epoch, _mentionSource?.Invoke(), suggestion, _continuingType);
    }

    /// <summary>Gives suggestions first refusal only for unmodified keys.</summary>
    internal bool HandleKey(KeyEvent key)
    {
        // TUIKit's overlay ignores modifiers; modified editor keys must retain their meaning.
        var mention = MentionTarget;
        if (key.Modifiers != KeyModifiers.None)
        {
            return false;
        }

        // Only a type can continue into a member lookup. Leave other rows to normal caret movement.
        if (key.Code == KeyCode.Right && IsVisible && mention is not null && _overlay.SelectedSuggestion is { } label
            && _mentionSuggestions.Any(item => item.TypeName is not null && item.Label == label))
        {
            _observed = null;
            _continuingType = true;
            try
            {
                _accept(label);
            }
            finally
            {
                _continuingType = false;
            }

            return true;
        }

        // Route final insertion and navigation through the standard overlay.
        var handled = _overlay.HandleKey(key);
        if (handled && key.Code is KeyCode.Tab or KeyCode.Enter && mention is not null && ReferenceEquals(mention, MentionTarget))
        {
            // A rejected stale selection has consumed its key. Allow the next frame to recover.
            _observed = null;
        }

        return handled;
    }

    /// <summary>Anchors suggestions within the composer or transcript without covering persistent rows.</summary>
    internal void Render(BufferSurface root, Rect composer, Rect output, (int X, int Y) caret, TuiKitStyles styles)
    {
        if (!_overlay.IsVisible)
        {
            return;
        }

        // Prefer a framed list below the caret, then one above the composer.
        var rows = Math.Min(MaximumRows, _overlay.Suggestions.Count);
        var availableBelow = composer.Height - caret.Y - 1;
        var below = availableBelow >= rows + 2 || (availableBelow >= rows && output.Height < rows + 2);
        var pane = below ? composer : output;
        var available = below ? availableBelow : output.Height;
        if (available <= 0 || pane.Width <= 0)
        {
            return;
        }

        // On short screens keep suggestion rows even if the frame cannot fit.
        _overlay.MaxRows = Math.Min(MaximumRows, available);
        rows = Math.Min(rows, available);
        var frame = available >= rows + 2 && pane.Width >= 5 ? 1 : 0;
        var inset = pane.Width >= 5 ? frame + 1 : 0;
        var width = Math.Min(pane.Width, _overlay.Suggestions.Max(UnicodeWidth.GetWidth) + (2 * inset));
        var height = rows + (2 * frame);
        var left = Math.Clamp(composer.Left + caret.X, pane.Left, pane.Left + pane.Width - width);
        var top = below ? composer.Top + caret.Y + 1 : output.Top + output.Height - height;

        // Clear transcript text from the padding and the ends of shorter rows.
        var normal = styles.Resolve(PresentationTextRole.AutocompletePanel);
        var highlight = styles.Resolve(PresentationTextRole.AutocompleteHighlight);
        var panel = new Rect(left, top, width, height);
        if (frame != 0)
        {
            var border = styles.ResolveInPane(PresentationTextRole.AutocompleteBorder, PresentationTextRole.AutocompletePanel);
            WorkspaceLayout.DrawFrame(root.CreateView(panel), normal, border);
        }
        else
        {
            root.Fill(panel, Cell.Blank(normal));
        }

        // Let TUIKit scroll and render selection inside the list, never over the frame.
        _overlay.Style = normal;
        _overlay.HighlightStyle = highlight == normal ? highlight.WithAttribute(CellAttributes.Reverse, true) : highlight;
        var list = new Rect(left + inset, top + frame, width - (2 * inset), rows);
        _overlay.RenderAt(root.CreateView(list), 0, rows);
    }

    private readonly record struct Observation(ComposerBuffer Buffer, int Revision, int Caret, int Anchor, ComposerPurpose Purpose, long Epoch, bool Enabled);
}
