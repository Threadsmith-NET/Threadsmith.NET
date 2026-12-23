namespace Threadsmith.Tui.TuiKit;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using TUIKit;
using TUIKit.Modals;

internal sealed partial class TuiKitSurface : IAutomaticMemoryNotificationSurface
{
    private readonly NotificationCenter _evaluationToast = CreateEvaluationToast();
    private Func<bool>? _evaluationActive;

    /// <inheritdoc />
    public void PostAutomaticMemoryActivity(AutomaticMemoryActivity activity, Func<bool> isActive)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(isActive);
        _app.Post(() =>
        {
            // One worker streams at a time. Always dismiss, even after switching sessions.
            _evaluationActive = activity.Evaluating && isActive() ? isActive : null;
            if (activity.RecordedKind is { } kind && isActive())
            {
                _app.Notify($"Automatic memory: {kind} recorded", NotificationSeverity.Success);
            }
        });
    }

    /// <inheritdoc />
    public async Task<bool> TryPresentAutomaticMemoryAsync(AutomaticTurnSummary summary, Func<AutomaticTurnSummary, bool> isCurrent, CancellationToken cancellationToken = default)
    {
        // Snapshot caller-owned concepts before crossing the UI queue.
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(isCurrent);
        summary = summary with { Concepts = summary.Concepts.ToArray() };
        var presented = false;

        // Recheck input ownership and source identity on the UI owner. A missed attempt is discarded.
        await EnqueueAsync(
            () =>
        {
            if (!CanEdit || _startupBlocked || _app.Modals.IsActive
                || _read?.Task.IsCompleted != false || _activeInput is not null
                || !ReferenceEquals(Composer, OrdinaryComposer) || !ReferenceEquals(Agents.Selected, Agents.Main)
                || Composer.Text.Length != 0 || _draftImages.Count != 0 || _failedImageSubmission is not null
                || !isCurrent(summary))
            {
                return;
            }

            // This is local output only: no domain event, assistant message, or composer change.
            var concepts = summary.Concepts.Count == 0 ? string.Empty : string.Join(" · ", summary.Concepts) + "\n";
            Agents.Present(new PresentationBatch([
                new PresentationTextItem([
                    new("Automatic memory · " + summary.Kind + "\n", PresentationTextRole.Status),
                    new(TranscriptView.Safe(summary.Summary) + "\n", PresentationTextRole.Memory),
                    new(TranscriptView.Safe(concepts), PresentationTextRole.Status),
                ]),
            ]));
            presented = true;
        },
            cancellationToken);
        return presented;
    }

    private static NotificationCenter CreateEvaluationToast()
    {
        var center = new NotificationCenter();
        center.Add("Evaluating turn for memory…", NotificationSeverity.Info, 0, 1);
        return center;
    }

    private void RenderNotifications(BufferSurface root, Rect output)
    {
        // Freeze only the evaluation chip's clock. Other toasts retain their native expiration.
        var now = _app.NowMilliseconds;
        NotificationOverlay.Render(root.CreateView(output), _app.Notifications, now, ResolveOutputStyle);
        if (_evaluationActive?.Invoke() != true)
        {
            return;
        }

        // Stack below any unrelated notices without changing their order or lifetime.
        var row = _app.Notifications.Active(now).Count;
        if (row < output.Height)
        {
            var area = new Rect(output.Left, output.Top + row, output.Width, 1);
            NotificationOverlay.Render(root.CreateView(area), _evaluationToast, 0, ResolveOutputStyle);
        }
    }
}
