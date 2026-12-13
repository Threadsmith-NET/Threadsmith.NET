namespace Threadsmith.Tui.TuiKit;

using TUIKit;
using TUIKit.Content;

/// <summary>Deterministic half-second blink phase, sampled by the existing render loop.</summary>
internal sealed class YoloModeIndicator
{
    private readonly CachedTextRun _label = new();

    /// <summary>Paints the label over the freshly redrawn composer frame without touching its corner.</summary>
    internal void Render(ISurface surface, bool enabled, DateTimeOffset now, CellStyle style)
    {
        var bounds = WorkspaceLayout.YoloIndicator(surface.Size);
        if (enabled && bounds.Width > 0 && (now.UtcTicks / TimeSpan.TicksPerMillisecond / 500) % 2 == 0)
        {
            _label.Draw(surface, bounds.Left, bounds.Top, "YOLO", style);
        }
    }
}
