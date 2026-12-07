namespace Threadsmith.Tui.TuiKit;

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading.Channels;
using Threadsmith.Core;
using Threadsmith.Interaction.Agents;
using Threadsmith.Interaction.Commands;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Runs;
using Threadsmith.Interaction.Sessions;
using TUIKit;
using TUIKit.Content;
using TUIKit.Hosting;
using TUIKit.Input;
using TUIKit.Modals;
using TUIKit.Terminal;
using TUIKit.Widgets;

/// <summary>Projects shared interactions through one retained UI loop and one input owner.</summary>
internal sealed partial class TuiKitSurface : IInteractionSurface, IAgentWorkspaceSurface, IInteractionToolActivitySurface, IAsyncDisposable
{
    /// <summary>
    /// Default prompt shown before the coordinator supplies repository context.
    /// </summary>
    internal const string DefaultPrompt = "Threadsmith > ";

    private static readonly Encoding _clipboardEncoding = new UTF8Encoding(false, true);

    private static readonly string[] _keyHelpEntries =
    [
        "F3 - command palette (empty draft or partial slash command)",
        "Slash prefix - suggestions; arrows choose; Tab/Enter insert only",
        "Completion - Enter again submits; Esc dismisses suggestions",
        "F7 — switch MAIN editor/output; child views keep output focus",
        "Ctrl+Left/Right — previous/next agent while output has focus",
        "Stopped tabs — click x to close their retained output",
        "F2 — selected agent details while output has focus",
        "Output keys — arrows scroll; Shift+arrows select text",
        "F8 — show output links; Enter copies the selected address",
        "Ctrl+V / Shift+Insert — paste text; Ctrl+Alt+V — paste image",
        "F9 — paste image; inspect/remove image attachments",
        "Ctrl+C — copy selected text; exit Threadsmith when none is selected",
        "F6 — copy the current selection without using Ctrl+C",
        "Output: click semantic/script controls or [Copy]; Ctrl+Up/Down selects, Enter/Space activates",
        "C# script: View full script opens details; F4 copies full source, F6 selection",
        "Ctrl+Shift+C — copy the complete message draft",
        "F12 — let the terminal select text; press again to return mouse control",
        "Ctrl+Enter — insert a line break without sending",
        "Ctrl+T — toggle thinking when the conversation composer is empty",
        "Esc — close this help",
    ];

    private readonly ITerminalBackend _backend;
    private readonly Func<CancellationToken, Task<string?>> _readClipboard;
    private readonly TuiApplication _app;
    private readonly Channel<Update> _updates = Channel.CreateBounded<Update>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly OutputPane _outputPane;
    private readonly ComposerPane _composerPane;
    private readonly CachedTextRun _terminalTooSmall = new();
    private readonly ToolStatisticsHealthIndicator _statisticsIndicator = new();
    private readonly Action _interrupt;
    private readonly bool _suppressStyles;
    private readonly Lazy<TuiKitComposer> _ordinaryWorkspace;
    private readonly Lazy<TuiKitComposer> _secondaryWorkspace;
    private readonly Lazy<TuiKitComposer> _steeringWorkspace;
    private readonly Lazy<AgentViews> _agentWorkspace;
    private readonly Lazy<TuiKitCommandDiscovery> _commandDiscovery;
    private readonly Lazy<ComposerCommandCompletion> _commandCompletion;
    private readonly Lazy<ComposerAutocomplete> _commandAutocomplete;
    private readonly Lazy<AgentTabStrip> _agentTabs;
    private Size _layoutSize;
    private bool _composerExpanded;
    private IToolStatisticsHealthSource? _toolStatisticsHealth;
    private TuiResourceLimits _limits;
    private bool _workspaceInitialized;
    private CommandPaletteModal? _paletteModal;
    private ComposerCompletionTarget? _paletteTarget;

    /// <inheritdoc />
    public InteractionSurfaceCapabilities Capabilities { get; } = new(
        SupportsActiveRunInput: true,
        SupportsRetainedStatus: true,
        SupportsRetainedActivity: true,
        SupportsRetainedRunHints: true);

    /// <summary>Reports when the active terminal cannot reproduce configured theme colors.</summary>
    internal IReadOnlyList<string> ThemeDiagnostics
    {
        get
        {
            if (_suppressStyles || _backend.Capabilities.ColorDepth == TerminalColorDepth.None)
            {
                return ["Theme styling is disabled by NO_COLOR or the terminal's reported color capability."];
            }

            if (_backend.Capabilities.ColorDepth == TerminalColorDepth.TrueColor)
            {
                return [];
            }

            var rgbRoles = _theme.Theme.Styles
                .Where(pair => pair.Value.Foreground?.Value.StartsWith('#') == true
                    || pair.Value.Background?.Value.StartsWith('#') == true)
                .Select(pair => pair.Key.ToString())
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (rgbRoles.Length == 0)
            {
                return [];
            }

            var examples = string.Join(", ", rgbRoles.Take(3));
            return [$"Theme '{_theme.Name}' configures RGB colors for {rgbRoles.Length} roles ({examples}), but the terminal reports {_backend.Capabilities.ColorDepth}; those colors will be approximated. Use a true-color terminal; if yours supports RGB, set COLORTERM=truecolor before launching Threadsmith."];
        }
    }

    private TranscriptView SelectedTranscript => Agents.Selected.Transcript;

    private TuiKitComposer OrdinaryComposer => _ordinaryWorkspace.Value;

    private TuiKitComposer SecondaryComposer => _secondaryWorkspace.Value;

    private TuiKitComposer SteeringComposer => _steeringWorkspace.Value;

    private AgentViews Agents => _agentWorkspace.Value;

    private TuiKitCommandDiscovery Discovery => _commandDiscovery.Value;

    private ComposerCommandCompletion Completion => _commandCompletion.Value;

    private ComposerAutocomplete Autocomplete => _commandAutocomplete.Value;

    private TuiKitComposer Composer
    {
        get => field ??= OrdinaryComposer;
        set;
    }

    private TuiKitStyles _styles;
    private ConfiguredTheme _theme;
    private Task? _loop;
    private Task _clipboardRead = Task.CompletedTask;
    private Task _utilityModal = Task.CompletedTask;
    private TaskCompletionSource<InteractionInput>? _read;
    private bool _pendingIdleYield;
    private bool _clipboardHintShown;
    private SessionStatusSnapshot? _status;
    private SessionStatusSnapshot? _formattedStatus;
    private InteractionActivity? _activity;
    private IReadOnlyList<InteractionActivity> _toolActivities = [];
    private ActiveInputLease? _activeInput;
    private string _prompt = DefaultPrompt;
    private string? _submittedSteering;
    private string _notice = string.Empty;
    private string _statusText = string.Empty;
    private string? _statusSeparator;
    private string _activityText = string.Empty;
    private int _statusWidth = -1;
    private int _activityFrame = -1;
    private long _inputEpoch;
    private int _interrupted;
    private int _disposed;
    private InteractionActivity? _formattedActivity;

    /// <summary>Initializes a new instance of the <see cref="TuiKitSurface"/> class.</summary>
    internal TuiKitSurface(ConfiguredTheme theme, Action interrupt, ITerminalBackend? backend = null, Func<CancellationToken, Task<string?>>? readClipboard = null, TuiResourceLimits? limits = null, IImageArtifactStore? images = null, Func<CancellationToken, Task<ClipboardCapture>>? captureClipboard = null, bool deferWorkspace = false)
    {
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(interrupt);
        limits ??= new();
        limits.Validate();
        _limits = limits;
        _theme = theme;
        _backend = backend ?? new TuiKitConsoleBackend();

        // Defer workspace construction so startup configuration can supply the effective limits.
        _ordinaryWorkspace = new(CreateComposer);
        _secondaryWorkspace = new(CreateComposer);
        _steeringWorkspace = new(CreateComposer);
        _agentWorkspace = new(() => new AgentViews(ResolveOutputStyle, _limits, ShowScriptSource, () => _backend.IsInteractive && _backend.Capabilities.ClipboardOsc52, Copy, () => _theme.Ui.FencedCodeAscii));
        _agentTabs = new(() => new AgentTabStrip(Agents, SelectAgent, ResolveStyle, CloseAgent));
        _commandDiscovery = new(() => new TuiKitCommandDiscovery(InteractiveCommandCatalog.All, CompleteCommand, _limits));
        _commandCompletion = new(() => new ComposerCommandCompletion(Discovery));
        _commandAutocomplete = new(() => new ComposerAutocomplete(Discovery, Completion, CompleteCommand));
        _readClipboard = readClipboard ?? (token => ClipboardReader.ReadAsync(_limits, token));
        _imageArtifacts = images;
        _captureClipboard = captureClipboard ?? (readClipboard is null
            ? token => ClipboardReader.CaptureAsync(_limits, token)
            : async token => new ClipboardCapture(await _readClipboard(token), null));
        if (backend is null && (!_backend.IsInteractive
            || string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase)))
        {
            _backend.Dispose();
            throw new UnsupportedTerminalException("--tui=tuikit requires an interactive terminal with cursor support.");
        }

        // Configure the retained terminal runtime after admitting the backend's interactive capabilities.
        _interrupt = interrupt;
        _suppressStyles = TuiThemeResolver.ShouldSuppressStyles(false, Environment.GetEnvironmentVariable("NO_COLOR"), Environment.GetEnvironmentVariable("TERM"));
        _styles = new TuiKitStyles(theme, _suppressStyles);
        _outputPane = new OutputPane(this);
        _composerPane = new ComposerPane(this);
        _layoutSize = _backend.Size;
        _app = new TuiApplication(_backend)
        {
            CtrlCPolicy = CtrlCPolicy.Custom,
            TargetFps = 30,
            Layout = WorkspaceLayout.Create(_layoutSize),
            EnableMouseRouting = false,
            AutoRenderNotifications = false,
            Hyperlinks = HyperlinkMode.Auto,
        };
        _app.Bind("title", new TextRow(() => "Threadsmith.NET", () => ResolveStyle(PresentationTextRole.TitleBarRole)));
        _app.Bind("transcript", _outputPane);
        _app.Bind("composer", _composerPane);
        _app.MouseReceived += RouteMouse;
        _app.Bind("status", new TextRow(
            StatusText,
            () => _status is null ? CellStyle.Default : _styles.Resolve(PresentationTextRole.SessionStatus)));
        if (!deferWorkspace)
        {
            InitializeWorkspace();
        }

        _app.Focus("composer");
        _app.FocusChanged += _ => RefreshDiscovery();
        _app.KeyFilter = HandleKey;
        _app.PasteReceived += Paste;
        _app.RenderOverlay = surface =>
        {
            RefreshDiscovery();
            if (!ModalFrame.Fits(surface.Size))
            {
                surface.Fill(new Rect(0, 0, surface.Size.Width, surface.Size.Height), Cell.Blank(CellStyle.Default));
                if (surface.Size.Width > 0 && surface.Size.Height > 0)
                {
                    _terminalTooSmall.Draw(surface, 0, 0, "Terminal too small: need 40 x 12", CellStyle.Default);
                }
            }
            else if (_workspaceInitialized && surface is BufferSurface root
                && _app.Layout?.FindById("composer") is { } composerRegion
                && _app.Layout?.FindById("transcript") is { } outputRegion)
            {
                Autocomplete.Render(
                    root,
                    ComposerScreenRect(composerRegion.ContentRect(surface.Size)),
                    OutputScreenRect(outputRegion.ContentRect(surface.Size)),
                    Composer.VisibleCaret,
                    ResolveStyle(PresentationTextRole.Default),
                    ResolveStyle(PresentationTextRole.SelectionHighlight));
            }

            if (_toolStatisticsHealth?.PersistenceDisabled == true)
            {
                _statisticsIndicator.Render(surface, _suppressStyles);
            }

            // TUIKit streams a complete first frame through the bottom-right cell and relies on
            // terminal autowrap between rows. Some terminals scroll as that final cell is written,
            // moving the status bar up and exposing a blank last row. An orphan continuation is
            // retained in the buffer but omitted by the renderer, preventing that terminal scroll.
            if (surface.Size.Width > 0 && surface.Size.Height > 0)
            {
                surface.Set(
                    surface.Size.Width - 1,
                    surface.Size.Height - 1,
                    Cell.Continuation(CellStyle.Default));
            }
        };
        _app.Interrupted += _interrupt;
    }

    private ComposerPurpose CurrentPurpose => ReferenceEquals(Composer, OrdinaryComposer)
        ? ComposerPurpose.Conversation : ReferenceEquals(Composer, SecondaryComposer) ? ComposerPurpose.Secondary : ComposerPurpose.Steering;

    private bool CanEdit => _workspaceInitialized && _questionDraft is null && ReferenceEquals(Agents.Selected, Agents.Main) && (!_startupBlocked || _activeInput is not null);

    private bool DiscoveryEnabled => CanEdit && _app.FocusedRegion == "composer" && !_app.Modals.IsActive
        && ModalFrame.Fits(_backend.Size) && !_stop.IsCancellationRequested;

    /// <inheritdoc />
    public async Task<InteractionInput> ReadComposerAsync(ComposerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var completion = new TaskCompletionSource<InteractionInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        ImageArtifact[] abandoned = [];
        var previousSession = _attachmentSession;
        if (request.Purpose == ComposerPurpose.Conversation && request.SessionId != previousSession)
        {
            var nextLease = _imageArtifacts is not null && request.SessionId is { } nextSession
                ? await _imageArtifacts.PinSessionImagesAsync(nextSession, cancellationToken) : null;
            _imageSessionLease?.Dispose();
            _imageSessionLease = nextLease;
        }

        await EnqueueAsync(
            () =>
        {
            if (_read is not null)
            {
                throw new InvalidOperationException("Only one composer read may own input.");
            }

            if (request.Purpose == ComposerPurpose.Conversation && request.SessionId != _attachmentSession)
            {
                abandoned = [.. _draftImages, .. _failedImageSubmission?.Images ?? []];
                _failedImageSubmission = null;
                _draftImages.Clear();
                _attachmentSession = request.SessionId;
            }

            // Hand input from startup to the requested composer, preserving any submitted steering draft.
            _read = completion;
            DismissStartupModal();
            _startupBlocked = false;
            _startupDetails = [];
            _startupProgress = null;
            _processStartupProgress = null;
            _startupPhases.Clear();
            ClosePalette();
            _prompt = request.Prompt;
            Composer.OnFocusChanged(false);
            Composer = request.Purpose switch { ComposerPurpose.Secondary => SecondaryComposer, ComposerPurpose.Steering => SteeringComposer, _ => OrdinaryComposer };
            if (request.Purpose != ComposerPurpose.Conversation)
            {
                Composer.Text = string.Empty;
            }

            if (_submittedSteering is { } submitted)
            {
                if (request.Purpose == ComposerPurpose.Steering)
                {
                    _submittedSteering = null;
                    completion.TrySetResult(new InteractionInput(true, submitted, cancellationToken));
                }
                else if (request.Purpose == ComposerPurpose.Conversation)
                {
                    // A run that finished before pausing must not lose the submitted draft.
                    Composer.Text = submitted + Composer.Text;
                    _submittedSteering = null;
                }
            }

            Composer.OnFocusChanged(true);
            _inputEpoch++;
            if (request.Purpose != ComposerPurpose.Conversation)
            {
                SelectAgent(Agents.Main);
            }

            if (CanEdit)
            {
                _app.Focus("composer");
            }

            _notice = string.Empty;
        },
            cancellationToken);
        try
        {
            if (_imageArtifacts is not null && previousSession is { } oldSession)
            {
                foreach (var image in abandoned)
                {
                    await _imageArtifacts.ReleaseImageAsync(image.Id, oldSession, cancellationToken);
                }
            }

            return await completion.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            if (!_stop.IsCancellationRequested)
            {
                await EnqueueAsync(
                    () =>
                {
                    if (ReferenceEquals(_read, completion))
                    {
                        _read = null;
                    }

                    Composer.OnFocusChanged(false);
                    ClosePalette();
                    Composer = OrdinaryComposer;
                    _prompt = DefaultPrompt;
                    Composer.OnFocusChanged(true);
                    _inputEpoch++;
                },
                    _stop.Token);
            }
        }
    }

    /// <inheritdoc />
    public async Task<InteractionSelectionResult> SelectAsync(InteractionSelectionRequest request, CancellationToken cancellationToken = default)
    {
        await _interactionModalGate.WaitAsync(cancellationToken);
        try
        {
            return await SelectCoreAsync(request, cancellationToken);
        }
        finally
        {
            _interactionModalGate.Release();
        }
    }

    /// <inheritdoc />
    public Task PresentAsync(PresentationBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return EnqueueAsync(
            () =>
        {
            Agents.Present(batch);
            _pendingIdleYield |= batch.Target is null && batch.Items.OfType<PresentationTextItem>().Any(item => item.WakeIdleInput);
            if (batch.Target is null)
            {
                foreach (var item in batch.Items.OfType<PresentationTextItem>())
                {
                    if (item.Notification is { } notification)
                    {
                        var severity = notification.Role switch
                        {
                            PresentationTextRole.Success => NotificationSeverity.Success,
                            PresentationTextRole.Warning => NotificationSeverity.Warning,
                            PresentationTextRole.Error => NotificationSeverity.Error,
                            _ => NotificationSeverity.Info,
                        };
                        _app.Notify(TranscriptView.Safe(notification.Text).ReplaceLineEndings(" "), severity);
                    }
                }
            }
        },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task PresentSessionStatusAsync(SessionStatusSnapshot status, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        return EnqueueAsync(() => _status = status, cancellationToken);
    }

    /// <inheritdoc />
    public Task PresentToolActivitiesAsync(IReadOnlyList<InteractionActivity> activities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activities);
        var snapshot = activities.ToArray();
        return EnqueueAsync(() => _toolActivities = snapshot, cancellationToken);
    }

    /// <inheritdoc />
    public async Task PresentActivityUntilAsync(InteractionActivity activity, Task operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(operation);
        await EnqueueAsync(() => _activity = activity, cancellationToken);
        try
        {
            await operation.WaitAsync(cancellationToken);
        }
        finally
        {
            if (!_stop.IsCancellationRequested)
            {
                await EnqueueAsync(
                    () =>
                    {
                        if (ReferenceEquals(_activity, activity))
                        {
                            _activity = null;
                        }
                    },
                    _stop.Token);
            }
        }
    }

    /// <inheritdoc />
    public IActiveRunInputLease? BeginActiveRunInput(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var lease = new ActiveInputLease(this, timeProvider);
        if (Interlocked.CompareExchange(ref _activeInput, lease, null) is not null)
        {
            throw new InvalidOperationException("An active-run input lease is already held.");
        }

        return lease;
    }

    /// <inheritdoc />
    [SuppressMessage("Usage", "VSTHRD003", Justification = "Both owned tasks run without a synchronization context; disposal joins them after cancellation.")]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync();
        try
        {
            if (_loop is not null)
            {
                try
                {
                    await _loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
            }
            else
            {
                _app.Dispose();
            }
        }
        finally
        {
            if (_commandAutocomplete.IsValueCreated)
            {
                Autocomplete.Dispose();
            }

            try
            {
                await Task.WhenAll(_clipboardRead, _utilityModal).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            finally
            {
                if (_imageArtifacts is not null && _attachmentSession is { } owner)
                {
                    foreach (var image in _draftImages.Concat(_failedImageSubmission?.Images ?? []).DistinctBy(image => image.Id))
                    {
                        await _imageArtifacts.ReleaseImageAsync(image.Id, owner, CancellationToken.None);
                    }
                }

                _imageSessionLease?.Dispose();
                _stop.Dispose();
            }
        }
    }

    /// <summary>Runs one UI owner alongside the shared coordinator and restores the terminal.</summary>
    internal async Task RunAsync(Func<CancellationToken, Task> coordinate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(coordinate);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        _loop = Task.Run(() => RunLoopAsync(lifetime.Token), CancellationToken.None);
        try
        {
            await _started.Task.WaitAsync(lifetime.Token);
            var coordination = coordinate(lifetime.Token);
            if (await Task.WhenAny(coordination, _loop) == _loop)
            {
                await lifetime.CancelAsync();
                try
                {
                    await coordination;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                }

                await _loop.ConfigureAwait(false);
            }
            else
            {
                await coordination;
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            await DisposeAsync();
        }
    }

    /// <summary>Applies a theme on the UI owner, including retained transcript content.</summary>
    internal Task SetThemeAsync(ConfiguredTheme theme, CancellationToken cancellationToken)
    {
        return EnqueueAsync(
        () =>
    {
        _theme = theme;
        _styles = new TuiKitStyles(theme, _suppressStyles);
        foreach (var warning in ThemeDiagnostics)
        {
            Agents.Main.Transcript.Present(new PresentationBatch([new PresentationTextItem([new(warning + "\n", PresentationTextRole.Warning)])]));
        }
    },
        cancellationToken);
    }

    /// <summary>Releases the active-run input owner when its lease is disposed.</summary>
    internal void ReleaseActiveInput(ActiveInputLease lease)
    {
        Interlocked.CompareExchange(ref _activeInput, null, lease);
    }

    private TuiKitComposer CreateComposer()
    {
        return new TuiKitComposer(_limits)
        {
            CopyRequested = Copy,
            PasteRequested = () => RequestPaste(null),
            ImagePasteRequested = () => RequestPaste(null, image: true),
        };
    }

    private void InitializeWorkspace()
    {
        if (_workspaceInitialized)
        {
            throw new InvalidOperationException("The workspace is already initialized.");
        }

        Composer = OrdinaryComposer;
        _ = SecondaryComposer;
        _ = SteeringComposer;
        _ = Autocomplete;
        _app.Bind("tabs", _agentTabs.Value);
        _workspaceInitialized = true;
    }

    private async Task<InteractionSelectionResult> SelectCoreAsync(InteractionSelectionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Options.Count == 0 || request.Options.Select(option => option.Id).Distinct(StringComparer.Ordinal).Count() != request.Options.Count)
        {
            throw new ArgumentException("Selections require distinct, stable options.", nameof(request));
        }

        var options = request.Options
            .Select(option => new Choice(option.Id, option.Label) { Group = option.Group, Details = option.Details })
            .ToArray();
        var modal = new ChoiceModal(request.Title, options, _limits, request.Details, spaceBetweenOptions: request.SpaceBetweenOptions, maximumPromptRows: request.MaximumPromptRows)
        {
            ResolveStyle = ResolveStyle,
            SelectionMarker = _theme.Ui.SelectionMarker,
            ToggleMouse = () => _app.ToggleMouseCapture(),
            CopyRequested = Copy,
        };
        if (request.OpenReview)
        {
            modal.OpenReview();
        }

        modal.PasteRequested = () => RequestPaste(modal, () => modal.FilterText);
        Task<string?>? result = null;
        await EnqueueAsync(
            () =>
        {
            ClosePalette();
            result = _app.ShowAsync<string>(modal);
        },
            cancellationToken);
        try
        {
            var selected = await (result ?? throw new InvalidOperationException("Selection did not open.")).WaitAsync(cancellationToken);
            return new InteractionSelectionResult(selected, selected is null);
        }
        finally
        {
            if (!_stop.IsCancellationRequested)
            {
                await EnqueueAsync(() => modal.RequestClose(null), _stop.Token);
            }
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _app.Start();
            _started.TrySetResult();
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_pendingIdleYield && _read is not null && ReferenceEquals(Composer, OrdinaryComposer)
                    && Composer.Text.Length == 0 && !_app.Modals.IsActive)
                {
                    if (_read.TrySetResult(new InteractionInput(false, string.Empty, _stop.Token, InteractionInputKind.IdleOutputYield)))
                    {
                        _pendingIdleYield = false;
                    }
                }

                if (_layoutSize != _backend.Size)
                {
                    ApplyWorkspaceLayout();
                    RefreshDiscovery();
                    _app.RenderOnce();
                }

                _app.PumpInputOnce();
                Drain();
                if (_app.Modals.IsActive)
                {
                    _mouseOwner = null;
                }

                _app.RenderOnce();
                await Task.Delay(TimeSpan.FromMilliseconds(1000d / 30), cancellationToken);
            }
        }
        catch (Exception exception)
        {
            _started.TrySetException(exception);
            throw;
        }
        finally
        {
            // Reject further updates and settle queued callers before restoring the terminal.
            _updates.Writer.TryComplete();
            while (_updates.Reader.TryRead(out var update))
            {
                update.Completion.TrySetCanceled(cancellationToken);
            }

            _read?.TrySetCanceled(cancellationToken);
            ClosePalette();
            _app.Modals.Top?.RequestClose(null);
            _app.Stop();
            _app.Dispose();
            await _stop.CancelAsync();
        }
    }

    [SuppressMessage("Usage", "VSTHRD003", Justification = "The acknowledgement is completed asynchronously by the dedicated terminal loop, never by a caller context.")]
    private async Task EnqueueAsync(Action mutation, CancellationToken cancellationToken)
    {
        var update = new Update(mutation, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            await _updates.Writer.WriteAsync(update, cancellationToken);
        }
        catch (ChannelClosedException exception)
        {
            throw new OperationCanceledException("The TUIKit presentation loop has stopped.", exception, _stop.Token);
        }

        // Cancellation affects admission; an accepted operation completes in FIFO order.
        await update.Completion.Task.ConfigureAwait(false);
    }

    private void Drain()
    {
        for (var count = 0; count < 32 && _updates.Reader.TryRead(out var update); count++)
        {
            try
            {
                update.Mutation();
                RefreshDiscovery();
                update.Completion.TrySetResult();
            }
            catch (Exception exception)
            {
                update.Completion.TrySetException(exception);
                throw;
            }
        }
    }

    private bool HandleKey(KeyEvent key)
    {
        key = TuiKitInput.Normalize(key);
        RefreshDiscovery();
        var lease = Volatile.Read(ref _activeInput);
        if (key.Code != KeyCode.Escape)
        {
            lease?.DisarmEscape();
        }

        if (key.Code == KeyCode.Character && key.Rune == 'c' && key.Modifiers == KeyModifiers.Ctrl)
        {
            if (_questionDraft is not null && lease is not null)
            {
                lease.Cancel();
                return true;
            }

            HandleControlC();
            return true;
        }

        if (HandleQuestionKey(key))
        {
            return true;
        }

        if (key.Code == KeyCode.F9 && CanEdit && CurrentPurpose == ComposerPurpose.Conversation && !_app.Modals.IsActive)
        {
            if (_clipboardRead?.IsCompleted != false)
            {
                _clipboardRead = InspectAttachmentsAsync(_stop.Token);
            }

            return true;
        }

        if (key.Code == KeyCode.F12)
        {
            _app.ToggleMouseCapture();
            _notice = _app.MouseCaptureEnabled ? "Mouse: application selection; F12 for terminal selection" : "Mouse: terminal selection; F12 to return";
            return true;
        }

        if (!ModalFrame.Fits(_backend.Size))
        {
            return true;
        }

        if (_startupBlocked && _activeInput is null)
        {
            return true;
        }

        if (_app.Modals.IsActive && key.Code == KeyCode.Character && key.Rune == 'v'
            && key.Modifiers == (KeyModifiers.Ctrl | KeyModifiers.Alt))
        {
            _notice = "Image paste is available only in the ordinary conversation composer";
            return true;
        }

        if (key.Modifiers == KeyModifiers.Ctrl && key.Code is KeyCode.Left or KeyCode.Right
            && _app.FocusedRegion == "transcript")
        {
            if (Agents.Cycle(key.Code == KeyCode.Left ? -1 : 1))
            {
                AgentSelectionChanged();
            }

            return true;
        }

        if (key.Code == KeyCode.F2)
        {
            if (_utilityModal.IsCompleted)
            {
                var modal = new ChoiceModal("Agent details — F2 full text; Esc closes", [new Choice("details", AgentHeader.FormatDetails(GetAgentHeaderState()))], _limits)
                {
                    ResolveStyle = ResolveStyle,
                    ToggleMouse = () => _app.ToggleMouseCapture(),
                    CopyRequested = Copy,
                };
                _utilityModal = ShowUtilityModalAsync(modal, _stop.Token);
            }

            return true;
        }

        if (key.Code == KeyCode.F1)
        {
            if (_utilityModal.IsCompleted)
            {
                _utilityModal = ShowKeyHelpAsync(_stop.Token);
            }

            return true;
        }

        if (key.Code == KeyCode.F3 && key.Modifiers == KeyModifiers.None)
        {
            if (_utilityModal.IsCompleted && DiscoveryEnabled
                && Completion.Capture(Composer.Buffer, CurrentPurpose, _inputEpoch, allowEmpty: true) is { } target)
            {
                _paletteTarget = target;
                var modal = new CommandPaletteModal(
                    Discovery,
                    string.Empty,
                    () => _backend.Size,
                    ResolveStyle,
                    HandleControlC,
                    () => _app.ToggleMouseCapture(),
                    () => Volatile.Read(ref _activeInput)?.DisarmEscape())
                {
                    CopyRequested = Copy,
                };
                modal.PasteRequested = () => RequestPaste(modal, () => modal.FilterText);
                _paletteModal = modal;
                _utilityModal = ShowUtilityModalAsync(modal, _stop.Token);
            }
            else if (_utilityModal.IsCompleted && DiscoveryEnabled)
            {
                _notice = "F3 requires an empty ordinary draft or partial slash command";
            }

            return true;
        }

        if (key.Code == KeyCode.F8)
        {
            if (_utilityModal.IsCompleted)
            {
                _utilityModal = SelectLinkAsync(_stop.Token);
            }

            return true;
        }

        if (key.Code == KeyCode.F7)
        {
            _app.Focus(_app.FocusedRegion == "composer" || !CanEdit ? "transcript" : "composer");
            return true;
        }

        if (key.Code == KeyCode.F6 || (key.Code == KeyCode.Character && key.Rune == 'c' && key.Modifiers == (KeyModifiers.Ctrl | KeyModifiers.Shift)))
        {
            Copy(_app.FocusedRegion == "transcript" ? SelectedTranscript.SelectedText() : key.Code == KeyCode.F6 ? Composer.Buffer.Selection : Composer.Text);
            return true;
        }

        if (Autocomplete.HandleKey(key))
        {
            lease?.DisarmEscape();
            return true;
        }

        if (key.Code == KeyCode.Escape && key.Modifiers == KeyModifiers.None)
        {
            if (_read is not null)
            {
                _read.TrySetResult(new InteractionInput(false, string.Empty, _stop.Token));
            }
            else
            {
                lease?.Escape();
            }

            return true;
        }

        if (!CanEdit)
        {
            return _app.FocusedRegion != "transcript";
        }

        if (_app.FocusedRegion != "composer")
        {
            return false;
        }

        if (key.Code == KeyCode.Character && key.Modifiers == KeyModifiers.Ctrl)
        {
            if (key.Rune == 'l')
            {
                SelectedTranscript.ClearView();
                return true;
            }

            if (key.Rune == 't')
            {
                if (_read is not null && ReferenceEquals(Composer, OrdinaryComposer) && Composer.Text.Length == 0)
                {
                    _read.TrySetResult(new InteractionInput(true, string.Empty, _stop.Token, InteractionInputKind.ToggleThinking));
                }

                return true;
            }
        }

        switch (TuiKitInput.ResolveSubmit(key))
        {
            case SubmitDecision.InsertNewline:
                Composer.InsertText("\n");
                RefreshDiscovery();
                return true;
            case SubmitDecision.Submit:
                if (_read is null)
                {
                    if (lease?.Steer() == true && !string.IsNullOrWhiteSpace(Composer.Text))
                    {
                        _submittedSteering = Composer.Text;
                        CommitComposerInput(_submittedSteering);
                    }

                    return true;
                }

                var quitting = string.Equals(Composer.Text.Trim(), "/quit", StringComparison.OrdinalIgnoreCase);
                if (_failedImageSubmission is not null && CurrentPurpose == ComposerPurpose.Conversation && !quitting)
                {
                    _notice = "F9: recover or discard the preserved failed submission first";
                    return true;
                }

                var input = new InteractionInput(true, Composer.Text, _stop.Token)
                {
                    Images = CurrentPurpose == ComposerPurpose.Conversation ? _draftImages.ToArray() : [],
                };
                if (_read.TrySetResult(input))
                {
                    CommitComposerInput(input.Text);

                    // Quitting transfers no attachments to a conversation; keep ownership for disposal.
                    if (input.Images.Count > 0 && !quitting)
                    {
                        _draftImages.Clear();
                    }
                }

                return true;
            default:
                return false;
        }
    }

    private void CommitComposerInput(string text)
    {
        if (ReferenceEquals(Composer, OrdinaryComposer) && text.Length > 0)
        {
            Agents.Main.Transcript.EchoInput(_prompt, text);
        }

        Composer.History.Add(text);
        Composer.Text = string.Empty;
        _inputEpoch++;
        RefreshDiscovery();
    }

    private void RefreshDiscovery()
    {
        if (!_workspaceInitialized)
        {
            return;
        }

        if (!_clipboardHintShown && CanEdit && !_app.Modals.IsActive && ModalFrame.Fits(_backend.Size))
        {
            _clipboardHintShown = true;
            Agents.Main.Transcript.Present(new PresentationBatch([new PresentationTextItem([
                new("Use Control-V to paste text; Control-Alt-V to paste an image or PDF; F9 to manage attachments\n", PresentationTextRole.Status),
            ])]));
        }

        if (_paletteModal?.IsClosed == true)
        {
            _paletteModal = null;
            _paletteTarget = null;
        }

        Autocomplete.Refresh(Composer.Buffer, CurrentPurpose, _inputEpoch, DiscoveryEnabled);
    }

    private void CompleteCommand(string name)
    {
        var target = _paletteTarget ?? Autocomplete.Target;
        if (!CanEdit || target is null || _app.FocusedRegion != "composer" || !ModalFrame.Fits(_backend.Size))
        {
            return;
        }

        try
        {
            Completion.TryApply(target, Composer.Buffer, CurrentPurpose, _inputEpoch, name);
        }
        catch (Exception exception) when (exception is InvalidOperationException or EncoderFallbackException or DecoderFallbackException)
        {
            _notice = "Completion exceeds the draft limit or contains invalid Unicode; draft preserved";
        }

        RefreshDiscovery();
    }

    private void ClosePalette()
    {
        _paletteModal?.RequestClose(null);
        _app.Modals.RemoveClosed();
        _paletteModal = null;
        _paletteTarget = null;
    }

    private void ShowScriptSource(ToolSourceDetail detail)
    {
        if (!_utilityModal.IsCompleted)
        {
            return;
        }

        var modal = new ChoiceModal("C# script", [], _limits, sourceDetail: detail)
        {
            ResolveStyle = ResolveStyle,
            ToggleMouse = () => _app.ToggleMouseCapture(),
            CopyRequested = Copy,
        };
        _utilityModal = ShowUtilityModalAsync(modal, _stop.Token);
    }

    private Task ShowKeyHelpAsync(CancellationToken cancellationToken)
    {
        var modal = new KeyHelpModal("Key help - PgUp/PgDn scroll; Esc closes", _keyHelpEntries)
        {
            ResolveStyle = ResolveStyle,
            ToggleMouse = () => _app.ToggleMouseCapture(),
        };
        return ShowUtilityModalAsync(modal, cancellationToken);
    }

    private async Task ShowUtilityModalAsync(Modal modal, CancellationToken cancellationToken)
    {
        try
        {
            var result = _app.ShowAsync<string>(modal);
            RefreshDiscovery();
            _ = await result.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown closes presentation-only discovery and help.
        }
        catch (ChannelClosedException) when (_stop.IsCancellationRequested)
        {
            // The UI owner has already shut down.
        }
    }

    private async Task SelectLinkAsync(CancellationToken cancellationToken)
    {
        var links = SelectedTranscript.Links;
        if (links.Count == 0)
        {
            _notice = "No links in retained output";
            return;
        }

        var modal = new ChoiceModal("Links: Enter copies the target; F2 shows full details", links.Select(uri => new Choice(uri.AbsoluteUri, uri.AbsoluteUri)).ToArray(), _limits)
        {
            ResolveStyle = ResolveStyle,
            SelectionMarker = _theme.Ui.SelectionMarker,
            ToggleMouse = () => _app.ToggleMouseCapture(),
            CopyRequested = Copy,
        };
        modal.PasteRequested = () => RequestPaste(modal, () => modal.FilterText);
        try
        {
            var result = _app.ShowAsync<string>(modal);
            RefreshDiscovery();
            var selected = await result.WaitAsync(cancellationToken);
            if (selected is not null)
            {
                await EnqueueAsync(() => Copy(selected), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown closes the presentation-only link picker.
        }
        catch (ChannelClosedException) when (_stop.IsCancellationRequested)
        {
            // The UI owner has already shut down.
        }
    }

    private string ActivityText()
    {
        if (_questionDraft is not null)
        {
            return "Waiting for your answer | Esc cancel | F10 mute bell";
        }

        if (_toolActivities.FirstOrDefault(activity => activity.SemanticWorkspaceId is not null) is { } refresh)
        {
            const string refreshFrames = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";
            var refreshFrame = (int)((Environment.TickCount64 / 250) % refreshFrames.Length);
            return $"{refreshFrames[refreshFrame]} {refresh.Format()}";
        }

        if (Agents.Selected.Snapshot is { } child)
        {
            return PrependUnseenOutput(child.Activity ?? child.State.ToString());
        }

        if (_activity?.GoalAssessmentId is not null)
        {
            return ActiveRunNotice(_notice);
        }

        if (_activity is null || _toolActivities.Count > 0)
        {
            _formattedActivity = null;
            _activityFrame = -1;
            return ActiveRunNotice(_notice);
        }

        return ActiveRunNotice(FormatActivityFrame(_activity));
    }

    private string FormatActivityFrame(InteractionActivity activity)
    {
        const string frames = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";
        var frame = (int)((Environment.TickCount64 / 250) % frames.Length);
        if (!ReferenceEquals(_formattedActivity, activity) || frame != _activityFrame)
        {
            _formattedActivity = activity;
            _activityFrame = frame;
            _activityText = $"{frames[frame]} {activity.Format()}";
        }

        return _activityText;
    }

    private string ActiveRunNotice(string text)
    {
        if (Volatile.Read(ref _activeInput) is not null)
        {
            const string hints = "ENTER to steer; ESC-ESC to cancel";
            text = string.IsNullOrEmpty(text) ? hints : $"{text} | {hints}";
        }

        return PrependUnseenOutput(text);
    }

    private string PrependUnseenOutput(string text)
    {
        if (SelectedTranscript.NewCount == 0)
        {
            return text;
        }

        return $"{SelectedTranscript.NewCount} new output{(text.Length == 0 ? string.Empty : " | " + text)}";
    }

    private string StatusText()
    {
        if (_status?.FooterEnabled != true)
        {
            return string.Empty;
        }

        var width = WorkspaceLayout.RowContent(_backend.Size).Width;
        if (_toolStatisticsHealth?.PersistenceDisabled == true)
        {
            width = Math.Max(0, width - ToolStatisticsHealthIndicator.Message.Length - 1);
        }

        var separator = _theme.Ui.FooterSeparator;
        if (!ReferenceEquals(_status, _formattedStatus) || width != _statusWidth || separator != _statusSeparator)
        {
            _formattedStatus = _status;
            _statusWidth = width;
            _statusSeparator = separator;
            _statusText = RepositoryFooter.Format(_status.Folder, _status.Branch, _status.GitStatus, width, separator);
        }

        return _statusText;
    }

    private CellStyle ResolveStyle(PresentationTextRole role)
    {
        return _styles.Resolve(role);
    }

    private void HandleControlC()
    {
        if (!_workspaceInitialized)
        {
            _interrupt();
            return;
        }

        var transcriptSelection = SelectedTranscript.SelectedText();
        var composerSelection = Composer.Buffer.Selection;
        var focusedSelection = _app.FocusedRegion == "transcript" ? transcriptSelection : composerSelection;
        var remainingSelection = _app.FocusedRegion == "transcript" ? composerSelection : transcriptSelection;
        var selection = focusedSelection.Length > 0 ? focusedSelection : remainingSelection;
        if (selection.Length > 0)
        {
            _ = Copy(selection);
            return;
        }

        if (Interlocked.Exchange(ref _interrupted, 1) == 0)
        {
            _interrupt();
        }
    }

    private bool Copy(string text)
    {
        if (text.Length == 0)
        {
            _notice = "Nothing to copy: content is empty";
            return false;
        }

        if (!_backend.IsInteractive || !_backend.Capabilities.ClipboardOsc52)
        {
            _notice = "Terminal clipboard transport is unavailable";
            return false;
        }

        try
        {
            if (_clipboardEncoding.GetByteCount(text) > _limits.MaximumClipboardCopyBytes)
            {
                _notice = $"Copy exceeds the configured {_limits.MaximumClipboardCopyBytes:N0}-byte limit; select a smaller range";
                return false;
            }
        }
        catch (EncoderFallbackException)
        {
            _notice = "Copy blocked: content contains invalid Unicode";
            return false;
        }

        var sequence = ClipboardWriter.BuildSequence(text);
        try
        {
            _backend.Write(sequence);
            _backend.Flush();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or NotSupportedException)
        {
            _notice = "Terminal clipboard write failed";
            return false;
        }

        _notice = "Sent to terminal clipboard";
        return true;
    }

    private void Paste(string text)
    {
        Volatile.Read(ref _activeInput)?.DisarmEscape();
        if (!ModalFrame.Fits(_backend.Size))
        {
            return;
        }

        if (!CanEdit)
        {
            return;
        }

        try
        {
            Composer.InsertText(text);
            RefreshDiscovery();
        }
        catch (Exception exception) when (exception is InvalidOperationException or EncoderFallbackException or DecoderFallbackException)
        {
            _notice = "Paste exceeds the 1 MiB limit or contains invalid Unicode; draft preserved";
        }
    }

    private void RequestPaste(Modal? modal, Func<string>? filterText = null, bool image = false)
    {
        if ((modal is not null || CanEdit) && _clipboardRead.IsCompleted)
        {
            _clipboardRead = PasteClipboardAsync(modal, filterText, Composer, _inputEpoch, image, _stop.Token);
        }
    }

    private async Task PasteClipboardAsync(Modal? modal, Func<string>? filterText, TuiKitComposer composer, long epoch, bool image, CancellationToken cancellationToken)
    {
        var filter = filterText?.Invoke();
        var session = _attachmentSession;
        try
        {
            if (image)
            {
                await EnqueueAsync(
                    () =>
                {
                    _notice = "\nAttaching image ...";
                    Agents.Main.Transcript.Present(new PresentationBatch([new PresentationTextItem([
                        new("\nAttaching image ...\n", PresentationTextRole.Status),
                    ])]));
                },
                    cancellationToken);
            }

            var capture = image
                ? await _captureClipboard(cancellationToken)
                : new ClipboardCapture(await _readClipboard(cancellationToken), null);
            if (capture.Image is { } bytes)
            {
                await AdmitClipboardImageAsync(bytes, modal, composer, epoch, session, cancellationToken);
                return;
            }

            if (image)
            {
                await EnqueueAsync(() => _notice = "No image in clipboard; draft preserved", cancellationToken);
                return;
            }

            // Deliver captured text only if the original modal filter or composer epoch still matches.
            var text = capture.Text;
            await EnqueueAsync(
                () =>
            {
                if (text is null)
                {
                    _notice = "Clipboard unavailable; use your terminal's paste shortcut";
                }
                else if (modal?.IsClosed == false && ReferenceEquals(_app.Modals.Top, modal) && filterText?.Invoke() == filter)
                {
                    modal.HandlePaste(text);
                }
                else if (CanEdit && modal is null && !_app.Modals.IsActive && ReferenceEquals(Composer, composer) && epoch == _inputEpoch)
                {
                    Paste(text);
                }
                else
                {
                    _notice = "Paste cancelled: input destination changed";
                }
            },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ChannelClosedException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or OperationCanceledException or DecoderFallbackException or InvalidOperationException or Win32Exception)
        {
            if (!_stop.IsCancellationRequested)
            {
                _app.Post(() => _notice = "Clipboard unavailable; draft preserved");
            }
        }
    }

    private readonly record struct Update(Action Mutation, TaskCompletionSource Completion);

    private sealed class ComposerPane : IWidget, IFocusable, IFocusAware, IMouseAware
    {
        private readonly TuiKitSurface _owner;
        private readonly CachedTextRun _prompt = new();

        internal ComposerPane(TuiKitSurface owner)
        {
            _owner = owner;
        }

        public Size Measure(Size available)
        {
            return new(available.Width, Math.Min(4, available.Height));
        }

        public bool HandleKey(KeyEvent key)
        {
            if (!_owner.CanEdit || _owner._app.Modals.IsActive)
            {
                return true;
            }

            var handled = _owner.Composer.HandleKey(key);
            _owner.RefreshDiscovery();
            return handled;
        }

        public void OnFocusChanged(bool focused)
        {
            if (_owner._workspaceInitialized)
            {
                _owner.Composer.OnFocusChanged(focused && _owner.CanEdit);
            }
        }

        public bool HandleMouse(MouseEvent mouse)
        {
            if (_owner._app.Modals.IsActive || !ModalFrame.Fits(_owner._backend.Size))
            {
                return true;
            }

            var toggle = WorkspaceLayout.ComposerToggle(_owner._backend.Size);
            if (mouse.X >= toggle.Left && mouse.X < toggle.Right && mouse.Y >= toggle.Top && mouse.Y < toggle.Bottom)
            {
                if (mouse.Kind == MouseEventKind.Press && mouse.Button == MouseButton.Left)
                {
                    _owner._composerExpanded = !_owner._composerExpanded;
                    _owner.ApplyWorkspaceLayout();
                    _owner._mouseOwner = "composer-toggle";
                    _owner.RefreshDiscovery();
                }

                return true;
            }

            if (!_owner.CanEdit)
            {
                return true;
            }

            var region = _owner._app.Layout?.FindById("composer")?.ContentRect(_owner._backend.Size) ?? default;
            var rect = WorkspaceLayout.ComposerContent(new Size(region.Width, region.Height));
            var handled = _owner.Composer.HandleMouse(WorkspaceLayout.Translate(mouse, rect));
            _owner.RefreshDiscovery();
            return handled;
        }

        public void Render(ISurface surface)
        {
            if (!_owner._workspaceInitialized || surface.Size.Height < 1)
            {
                return;
            }

            var background = _owner.ResolveStyle(PresentationTextRole.ComposerBackgroundPaneRole);
            WorkspaceLayout.DrawFrame(surface, background);
            if (surface is not BufferSurface buffer)
            {
                return;
            }

            var view = buffer.CreateView(WorkspaceLayout.ComposerContent(surface.Size));
            var promptWidth = PromptWidth(view.Size.Width);
            _owner.Composer.FirstRowOffset = promptWidth;
            _owner.Composer.Style = _owner.ResolvePaneStyle(PresentationTextRole.Default, PresentationTextRole.ComposerBackgroundPaneRole);
            _owner.Composer.Render(view);
            _prompt.Draw(view, 0, 0, _owner._prompt, _owner.ResolvePaneStyle(PresentationTextRole.ComposerPrompt, PresentationTextRole.ComposerBackgroundPaneRole));
            if (_owner.CanEdit && _owner.CurrentPurpose == ComposerPurpose.Conversation
                && ReferenceEquals(_owner.Composer, _owner.OrdinaryComposer) && _owner._draftImages.Count > 0)
            {
                var attachments = $" {_owner._draftImages.Count} image(s) — F9 paste/remove ";
                _prompt.Draw(surface, 2, 0, attachments, background);
            }

            if (!_owner.CanEdit)
            {
                _prompt.Draw(surface, 2, 0, " Read-Only ", background);
            }

            var toggle = WorkspaceLayout.ComposerToggle(_owner._backend.Size);
            if (toggle.Width > 0)
            {
                surface.Set(toggle.Left, toggle.Top, Cell.Glyph(_owner._composerExpanded ? "↓" : "↑", background, 1));
            }
        }

        private int PromptWidth(int availableWidth)
        {
            return Math.Min(UnicodeWidth.GetWidth(_owner._prompt), Math.Max(0, availableWidth - 1));
        }
    }
}
