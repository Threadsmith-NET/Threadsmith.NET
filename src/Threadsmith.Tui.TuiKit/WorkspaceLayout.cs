namespace Threadsmith.Tui.TuiKit;

using TUIKit;
using TUIKit.Layout;

/// <summary>Single source of border/content geometry for render, input, selection, and overlays.</summary>
internal static class WorkspaceLayout
{
    /// <summary>Builds workspace rows while preserving at least two output text rows.</summary>
    internal static Layout Create(Size size, bool composerExpanded = false)
    {
        if (!ModalFrame.Fits(size))
        {
            return new LayoutBuilder().Fill("transcript").Build();
        }

        var composerHeight = composerExpanded && CanExpandComposer(size)
            ? size.Height / 2
            : DefaultComposerHeight(size);
        return new LayoutBuilder().DockTop("title", 1).DockTop("tabs", 1)
            .DockBottom("status", 1).DockBottom("composer", composerHeight).Fill("transcript").Build();
    }

    /// <summary>Requires a larger editor and room for output beneath its header and borders.</summary>
    internal static bool CanExpandComposer(Size size)
    {
        var expandedHeight = size.Height / 2;

        // Title, tabs, and status each reserve one terminal row.
        var outputSize = new Size(size.Width, Math.Max(0, size.Height - 3 - expandedHeight));
        return ModalFrame.Fits(size) && expandedHeight > DefaultComposerHeight(size)
            && OutputContent(outputSize).Height >= 2;
    }

    /// <summary>Shares the toggle's top-border cell between painting and hit testing.</summary>
    internal static Rect ComposerToggle(Size terminalSize)
    {
        return CanExpandComposer(terminalSize) ? new Rect(terminalSize.Width - 3, 0, 1, 1) : default;
    }

    /// <summary>Gets the unpadded status row immediately inside the output border.</summary>
    internal static Rect OutputHeader(Size size)
    {
        return new(1, 1, Math.Max(0, size.Width - 2), 1);
    }

    /// <summary>Gets streamed content below the header separator, with no reserved hint row.</summary>
    internal static Rect OutputContent(Size size)
    {
        return new(2, 3, Math.Max(0, size.Width - 4), Math.Max(0, size.Height - (size.Height >= 7 ? 5 : 4)));
    }

    /// <summary>Gets the existing border area used only for transient activity and actionable notices.</summary>
    internal static Rect OutputNotice(Size size)
    {
        return new(2, Math.Max(0, size.Height - 1), Math.Max(0, size.Width - 4), 1);
    }

    /// <summary>Reserves four bottom-border cells immediately before the composer corner.</summary>
    internal static Rect YoloIndicator(Size size)
    {
        return size.Width >= 6 && size.Height >= 2 ? new Rect(size.Width - 5, size.Height - 1, 4, 1) : default;
    }

    /// <summary>Gets the exact editor rectangle within the composer border.</summary>
    internal static Rect ComposerContent(Size size)
    {
        return new Padding(2, 1, 2, size.Height >= 4 ? 2 : 1).Deflate(new Rect(0, 0, size.Width, size.Height));
    }

    /// <summary>Gets the content of a single-row bar with horizontal padding.</summary>
    internal static Rect RowContent(Size size)
    {
        return Padding.Symmetric(1, 0).Deflate(new Rect(0, 0, size.Width, Math.Min(1, size.Height)));
    }

    /// <summary>Places modal headings immediately below the border, retaining side and bottom padding.</summary>
    internal static Rect ModalContent(Size size)
    {
        return new Padding(2, 1, 2, 2).Deflate(new Rect(0, 0, size.Width, size.Height));
    }

    /// <summary>Places scrollable modal content between the shared heading and footer rows.</summary>
    internal static Rect ModalBody(Size size, bool spaceAfterSubtitle = false)
    {
        var top = spaceAfterSubtitle ? 4 : 3;
        return new Rect(0, top, size.Width, Math.Max(1, size.Height - top - 2));
    }

    /// <summary>Draws one clipped frame without altering the inner widget's origin.</summary>
    internal static void DrawFrame(ISurface surface, CellStyle style, CellStyle? border = null)
    {
        var frame = new Rect(0, 0, surface.Size.Width, surface.Size.Height);
        surface.Fill(frame, Cell.Blank(style));
        surface.DrawBox(frame, border ?? style, BorderStyle.Rounded);
    }

    /// <summary>Translates a mouse event into a measured content rectangle.</summary>
    internal static TUIKit.Input.MouseEvent Translate(TUIKit.Input.MouseEvent mouse, Rect rect)
    {
        return new(mouse.Kind, mouse.Button, mouse.X - rect.Left, mouse.Y - rect.Top, mouse.Modifiers, mouse.ClickCount);
    }

    private static int DefaultComposerHeight(Size size)
    {
        return Math.Clamp(size.Height - 9, 3, 8);
    }
}
