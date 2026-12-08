namespace Threadsmith.Tui.TuiKit;

using Threadsmith.Core;
using Threadsmith.Interaction.Agents;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Models;
using TUIKit;
using TUIKit.Input;
using TUIKit.Widgets;

/// <summary>Owns workspace projection and routes input through one measured layout.</summary>
internal sealed partial class TuiKitSurface
{
    // Startup input gating and ownership of the current mouse gesture.
    private bool _startupBlocked = true;
    private string? _mouseOwner;

    /// <inheritdoc />
    public Task AttachAgentSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        return EnqueueAsync(
            () =>
        {
            // Attach the session and reset session-specific activity and input state.
            Agents.Attach(sessionId);
            _toolActivities = [];
            _inputEpoch++;
            RefreshDiscovery();
        },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task PresentAgentAsync(AgentPresentationSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        return EnqueueAsync(
            () =>
        {
            // Refresh input ownership when the agent update changes the selection.
            if (Agents.Update(snapshot))
            {
                AgentSelectionChanged();
            }
        },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task BeginUserTurnAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        return EnqueueAsync(
            () =>
        {
            // Synchronize workspace input after the user-turn transition.
            if (Agents.BeginUserTurn(sessionId))
            {
                AgentSelectionChanged();
            }
        },
            cancellationToken);
    }

    /// <summary>Renders an isolated output-pane snapshot on the workspace owner.</summary>
    internal async Task<CellBuffer> CaptureOutputAsync(Size size, CancellationToken cancellationToken)
    {
        // Capture the pane on the UI owner into an isolated buffer.
        var cells = new CellBuffer(size.Width, size.Height);
        await EnqueueAsync(() => _outputPane.Render(new BufferSurface(cells)), cancellationToken);
        return cells;
    }

    // Translate pane-local content bounds into screen coordinates.
    private static Rect ComposerScreenRect(Rect region)
    {
        var content = WorkspaceLayout.ComposerContent(new Size(region.Width, region.Height));
        return new Rect(region.Left + content.Left, region.Top + content.Top, content.Width, content.Height);
    }

    private static Rect OutputScreenRect(Rect region)
    {
        var content = WorkspaceLayout.OutputContent(new Size(region.Width, region.Height));
        return new Rect(region.Left + content.Left, region.Top + content.Top, content.Width, content.Height);
    }

    private void SelectAgent(AgentView view)
    {
        // Keep agent selection unchanged while startup or a modal owns input.
        if (_app.Modals.IsActive || _startupBlocked)
        {
            return;
        }

        // Apply the selection and refresh dependent workspace state.
        if (Agents.Select(view))
        {
            AgentSelectionChanged();
        }
    }

    private void CloseAgent(AgentView view)
    {
        // Defer closing tabs while startup or a modal owns input.
        if (_app.Modals.IsActive || _startupBlocked)
        {
            return;
        }

        // Refresh workspace state only when closing the tab changes selection.
        var previous = Agents.Selected;
        if (Agents.Close(view) && !ReferenceEquals(previous, Agents.Selected))
        {
            AgentSelectionChanged();
        }
    }

    private void AgentSelectionChanged()
    {
        // Invalidate pending input and return focus to the selected transcript.
        _inputEpoch++;
        _mouseOwner = null;
        ClosePalette();
        Composer.OnFocusChanged(false);
        _app.Focus("transcript");
        RefreshDiscovery();
    }

    // Resolve semantic text styles against their containing pane.
    private CellStyle ResolveOutputStyle(PresentationTextRole role)
    {
        return ResolvePaneStyle(role, PresentationTextRole.OutputStreamPaneRole);
    }

    private CellStyle ResolvePaneStyle(PresentationTextRole role, PresentationTextRole pane)
    {
        return _styles.ResolveInPane(role, pane);
    }

    private void ApplyWorkspaceLayout()
    {
        // Measure the terminal and collapse the composer when expansion no longer fits.
        _layoutSize = _backend.Size;
        _composerExpanded &= WorkspaceLayout.CanExpandComposer(_layoutSize);

        // A resize must not retarget a held gesture into another pane.
        _app.Layout = WorkspaceLayout.Create(_layoutSize, _composerExpanded);
    }

    private void RouteMouse(MouseEvent mouse)
    {
        // Refresh measured bounds before hit-testing a resized terminal.
        if (_layoutSize != _backend.Size)
        {
            ApplyWorkspaceLayout();
        }

        // The border moves on press; do not send its drag/release to the editor or output.
        if (_mouseOwner == "composer-toggle" && mouse.Kind is MouseEventKind.Move or MouseEventKind.Release)
        {
            if (mouse.Kind == MouseEventKind.Release)
            {
                _mouseOwner = null;
            }

            return;
        }

        // Discard gesture ownership when workspace mouse input is unavailable.
        if (_app.Modals.IsActive || _startupBlocked || !_app.MouseCaptureEnabled || !ModalFrame.Fits(_backend.Size))
        {
            _mouseOwner = null;
            return;
        }

        // Start each new press without a previous pane's gesture ownership.
        if (mouse.Kind == MouseEventKind.Press)
        {
            _mouseOwner = null;
        }

        // Hit-test the measured panes while keeping drag and release events with their original owner.
        foreach (var id in new[] { "tabs", "composer", "transcript" })
        {
            if (_mouseOwner is { } owner && owner != id && mouse.Kind is MouseEventKind.Move or MouseEventKind.Release)
            {
                continue;
            }

            var region = _app.Layout?.FindById(id)?.ContentRect(_backend.Size);
            if (region is not { } rect || mouse.X < rect.Left || mouse.X >= rect.Right || mouse.Y < rect.Top || mouse.Y >= rect.Bottom)
            {
                continue;
            }

            // Update keyboard focus and retain the pane owning this gesture.
            if (mouse.Kind == MouseEventKind.Press && id != "tabs")
            {
                _app.Focus(id == "composer" && !CanEdit ? "transcript" : id);
            }

            if (mouse.Kind == MouseEventKind.Press)
            {
                _mouseOwner = id;
            }
            else if (mouse.Kind == MouseEventKind.Release)
            {
                _mouseOwner = null;
            }

            // Dispatch pane-local coordinates to the matching widget.
            var local = WorkspaceLayout.Translate(mouse, rect);
            switch (id)
            {
                case "tabs":
                    _agentTabs.Value.HandleMouse(local);
                    break;
                case "composer":
                    _composerPane.HandleMouse(local);
                    break;
                default:
                    _outputPane.HandleMouse(local);
                    break;
            }

            return;
        }
    }

    private AgentHeaderState GetAgentHeaderState()
    {
        // Project the selected agent's header, falling back to main-session status.
        var child = Agents.Selected.Snapshot;
        var usage = (child is null ? _status?.AgentUsage : child.Usage) ?? new SessionUsageSnapshot(0, 0, false, HasObservation: false);
        var model = (child is null ? _status?.Model : child.Model) ?? "Model unknown";
        var provider = child is null ? _status?.ProviderName : child.ProviderName;
        var reasoning = child?.Reasoning ?? _status?.Reasoning ?? default;
        var context = child is not null ? child.ContextTokens : _status?.ContextTokens;
        var limit = child is not null ? child.ContextLimit : _status?.ContextLimit;
        return new AgentHeaderState(Agents.Selected.Label, model, provider, reasoning, context, limit, usage, _status?.IsPostResume == true);
    }

    // Compose the output frame, agent header, transcript, and activity notice.
    private sealed class OutputPane : IWidget, IFocusable, IMouseAware
    {
        // Retain the workspace owner and reusable header and notice renderers.
        private readonly TuiKitSurface _owner;
        private readonly AgentHeader _header = new();
        private readonly CachedTextRun _activity = new();

        internal OutputPane(TuiKitSurface owner)
        {
            _owner = owner;
        }

        // Fill the assigned pane and delegate keyboard navigation to its transcript.
        public Size Measure(Size available)
        {
            return available;
        }

        public bool HandleKey(KeyEvent key)
        {
            return _owner.SelectedTranscript.HandleKey(key);
        }

        public bool HandleMouse(MouseEvent mouse)
        {
            // Open main-session context details on a context-header double-click.
            var region = _owner._app.Layout?.FindById("transcript")?.ContentRect(_owner._backend.Size) ?? default;
            var header = WorkspaceLayout.OutputHeader(new Size(region.Width, region.Height));
            if (ReferenceEquals(_owner.Agents.Selected, _owner.Agents.Main)
                && mouse.Kind == MouseEventKind.Press && mouse.Button == MouseButton.Left && mouse.ClickCount == 2
                && AgentHeader.HitContext(header.Width, _owner.GetAgentHeaderState(), mouse.X - header.Left, mouse.Y - header.Top))
            {
                if (_owner._read is not null && ReferenceEquals(_owner.Composer, _owner.OrdinaryComposer))
                {
                    _owner._read.TrySetResult(new InteractionInput(true, string.Empty, _owner._stop.Token, InteractionInputKind.ContextMap));
                }
                else if (_owner._read is null)
                {
                    _owner._activeInput?.InspectContext();
                }

                return true;
            }

            // Treat a click on the visible unseen-output label as the End key.
            var notice = WorkspaceLayout.OutputNotice(new Size(region.Width, region.Height));
            var unseen = _owner.PrependUnseenOutput(string.Empty);
            if (mouse.Kind == MouseEventKind.Press && mouse.Button == MouseButton.Left && mouse.Modifiers == KeyModifiers.None
                && unseen.Length > 0 && _owner.ActivityText().StartsWith(unseen, StringComparison.Ordinal)
                && mouse.Y == notice.Top && mouse.X >= notice.Left && mouse.X < notice.Left + Math.Min(notice.Width, unseen.Length))
            {
                return HandleKey(new KeyEvent(KeyCode.End, 0, KeyModifiers.None));
            }

            // Keep remaining header and border events out of transcript input.
            var content = WorkspaceLayout.OutputContent(new Size(region.Width, region.Height));
            if (mouse.Y < content.Top || mouse.Y >= content.Bottom || mouse.X < content.Left || mouse.X >= content.Right)
            {
                return true;
            }

            // Forward content events in transcript-local coordinates.
            return _owner.SelectedTranscript.HandleMouse(WorkspaceLayout.Translate(mouse, content));
        }

        public void Render(ISurface surface)
        {
            // Wait until workspace components are ready before drawing the pane.
            if (!_owner._workspaceInitialized)
            {
                return;
            }

            // Draw the frame, then require enough buffered space for its contents.
            WorkspaceLayout.DrawFrame(surface, _owner.ResolveStyle(PresentationTextRole.OutputStreamPaneRole));
            if (surface is not BufferSurface buffer || surface.Size.Height < 5 || !ModalFrame.Fits(_owner._backend.Size))
            {
                return;
            }

            // Fill and render the selected agent's status header.
            var header = buffer.CreateView(WorkspaceLayout.OutputHeader(surface.Size));
            var headerStyle = _owner.ResolvePaneStyle(PresentationTextRole.AgentStatusPaneRole, PresentationTextRole.OutputStreamPaneRole);
            header.Fill(new Rect(0, 0, header.Size.Width, header.Size.Height), Cell.Blank(headerStyle));
            _header.Render(header, _owner.GetAgentHeaderState(), headerStyle);

            // Render the selected transcript and its overlays inside the remaining output content area.
            var content = buffer.CreateView(WorkspaceLayout.OutputContent(surface.Size));
            _owner.SelectedTranscript.ToolActivities = _owner.Agents.Selected.Snapshot?.ToolActivities
                ?? _owner._toolActivities;
            _owner.SelectedTranscript.GoalActivityFrame = _owner.Agents.Selected.Snapshot is null && _owner._activity is { GoalAssessmentId: not null } assessment
                ? _owner.FormatActivityFrame(assessment)
                : null;
            _owner.SelectedTranscript.Render(content);
            NotificationOverlay.Render(content, _owner._app.Notifications, _owner._app.NowMilliseconds, _owner.ResolveOutputStyle);

            // Draw activity and unseen-output status on the pane's notice row.
            _activity.Draw(buffer.CreateView(WorkspaceLayout.OutputNotice(surface.Size)), 0, 0, _owner.ActivityText(), _owner.ResolveOutputStyle(PresentationTextRole.Status));
        }
    }
}
