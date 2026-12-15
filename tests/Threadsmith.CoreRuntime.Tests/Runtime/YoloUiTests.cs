namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Reflection;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Runs;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Hosting;
using TUIKit.Input;
using TUIKit.Terminal;
using TUIKit.Testing;
using Xunit;

/// <summary>Verifies real keyboard dispatch and deterministic YOLO rendering.</summary>
[Collection("TUIKit terminal")]
public static class YoloUiTests
{
    private const string Toggle = "\u001b[121;7u";

    /// <summary>An idle toggle changes the shared state without changing the draft.</summary>
    [Theory]
    [InlineData(Toggle)]
    [InlineData("\u001b\u0019")]
    public static async Task IdleShortcutPreservesDraftAndUsesSharedState(string toggle)
    {
        // Attach the execution authority to the real terminal owner.
        var mode = new SessionYoloMode();
        using var backend = new HeadlessBackend(80, 24);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], static () => { }, backend);
        await surface.RunAsync(
            async token =>
        {
            await surface.AttachStartupServicesAsync(null, null, mode, token);
            var input = surface.ReadComposerAsync(new ComposerRequest("ordinary"), token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.FeedInput("draft" + toggle + " remains\r");
            Assert.Equal("draft remains", (await input).Text);
            Assert.True(mode.IsEnabled);

            // A second idle shortcut switches off without changing input ownership.
            var next = surface.ReadComposerAsync(new ComposerRequest("ordinary"), token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.FeedInput(toggle + "next\r");
            Assert.Equal("next", (await next).Text);
            Assert.False(mode.IsEnabled);
        },
            TestContext.Current.CancellationToken);
    }

    /// <summary>An active-turn shortcut cannot be replayed after completion.</summary>
    [Theory]
    [InlineData(Toggle)]
    [InlineData("\u001b\u0019")]
    public static async Task ActiveShortcutIsConsumedAndNeverDeferred(string toggle)
    {
        // Wait for an active-input signal after the rejected shortcut, not a sleep.
        var mode = new SessionYoloMode();
        using var backend = new HeadlessBackend(80, 24);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], static () => { }, backend);
        await surface.RunAsync(
            async token =>
        {
            await surface.AttachStartupServicesAsync(null, null, mode, token);
            using (mode.EnterTurn())
            {
                await using var active = Assert.IsAssignableFrom<IActiveRunInputLease>(surface.BeginActiveRunInput(TimeProvider.System));
                backend.FeedInput(toggle + "guide\r");
                Assert.Equal(ActiveRunInputSignal.SteeringRequested, await active.ReadAsync(token));
                Assert.False(mode.IsEnabled);
            }

            // Returning to idle cannot replay the shortcut or corrupt the retained draft.
            var idle = surface.ReadComposerAsync(new ComposerRequest("ordinary"), token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.FeedInput("\r");
            Assert.Equal("guide", (await idle).Text);
            Assert.False(mode.IsEnabled);
        },
            TestContext.Current.CancellationToken);
    }

    /// <summary>Native toasts carry toggle feedback without replacing the output-border notice.</summary>
    [Fact]
    public static async Task ToggleFeedbackUsesNativeToastsAndPreservesBorderNotice()
    {
        // Attach the host authority and establish an ordinary idle read.
        var mode = new SessionYoloMode();
        using var backend = new HeadlessBackend(80, 24);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], static () => { }, backend);
        await surface.RunAsync(
            async token =>
        {
            await surface.AttachStartupServicesAsync(null, null, mode, token);
            var input = surface.ReadComposerAsync(new ComposerRequest("ordinary"), token);
            await surface.PresentAsync(new PresentationBatch([]), token);

            // Exercise feedback on the UI owner, as in the output-notice integration tests.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var app = (TuiApplication)typeof(TuiKitSurface).GetField("_app", flags)!.GetValue(surface)!;
            var notice = typeof(TuiKitSurface).GetField("_notice", flags)!;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Post(() =>
            {
                try
                {
                    notice.SetValue(surface, "Existing notice");
                    var key = KeyEvent.Char('y', KeyModifiers.Ctrl | KeyModifiers.Alt);
                    Assert.True(app.KeyFilter!(key));
                    AssertToast("YOLO enabled");
                    Assert.True(app.KeyFilter(key));
                    AssertToast("YOLO disabled");
                    using (mode.EnterTurn())
                    {
                        Assert.True(app.KeyFilter(key));
                        AssertToast("YOLO can only change while idle");
                        Assert.False(mode.IsEnabled);
                    }

                    completion.SetResult();
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            });
            await completion.Task.WaitAsync(token);
            backend.FeedInput("\r");
            await input;

            void AssertToast(string expected)
            {
                // Sample queued toasts at logical time zero, independent of real expiration time.
                var cells = new CellBuffer(80, 16);
                NotificationOverlay.Render(new BufferSurface(cells), app.Notifications, 0, static _ => CellStyle.Default);
                Assert.Contains(expected, Snapshot.ToText(cells), StringComparison.Ordinal);
                Assert.Equal("Existing notice", notice.GetValue(surface));
            }
        },
            TestContext.Current.CancellationToken);
    }

    /// <summary>Toggle feedback stays visible in the complete workspace frame.</summary>
    [Theory]
    [InlineData(80, 24, "draft")]
    [InlineData(40, 12, "/")]
    public static async Task ToggleFeedbackReachesWorkspaceFrame(int width, int height, string draft)
    {
        // Drive the real input and render passes on one thread, without a timed run loop.
        var mode = new SessionYoloMode();
        using var backend = new HeadlessBackend(width, height);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], static () => { }, backend);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var app = (TuiApplication)typeof(TuiKitSurface).GetField("_app", flags)!.GetValue(surface)!;
        typeof(TuiKitSurface).GetField("_yoloMode", flags)!.SetValue(surface, mode);
        typeof(TuiKitSurface).GetField("_startupBlocked", flags)!.SetValue(surface, false);
        typeof(TuiKitSurface).GetField("_read", flags)!.SetValue(surface, new TaskCompletionSource<InteractionInput>());
        app.Notifications.DefaultTimeoutMilliseconds = 0;
        app.Start();

        // A populated draft can open command suggestions above the composer.
        backend.FeedInput(draft);
        app.PumpInputOnce();
        app.RenderOnce();
        foreach (var expected in new[] { "YOLO enabled", "YOLO disabled", "YOLO enabled" })
        {
            backend.FeedInput(Toggle);
            app.PumpInputOnce();
            Assert.Equal(expected == "YOLO enabled", mode.IsEnabled);
            app.RenderOnce();
            var frame = Snapshot.ToText(Assert.IsType<CellBuffer>(app.CaptureFrame()));
            var output = app.Layout!.FindById("transcript")!.ContentRect(backend.Size);
            var content = WorkspaceLayout.OutputContent(new Size(output.Width, output.Height));
            Assert.Contains(expected, frame.Split('\n')[output.Top + content.Top], StringComparison.Ordinal);
        }

        // The next complete frame restores content when the native toast lifecycle removes feedback.
        app.Notifications.DismissAll();
        app.RenderOnce();
        var cleared = Snapshot.ToText(Assert.IsType<CellBuffer>(app.CaptureFrame()));
        Assert.DoesNotContain("YOLO enabled", cleared, StringComparison.Ordinal);
        Assert.DoesNotContain("YOLO disabled", cleared, StringComparison.Ordinal);
    }

    /// <summary>The indicator blinks at half-second boundaries without overwriting the corner.</summary>
    [Fact]
    public static void IndicatorBlinksAtHalfSecondBoundariesAndKeepsCornerClear()
    {
        // Sample the production renderer over a fresh composer frame at controlled times.
        var indicator = new YoloModeIndicator();
        var cells = new CellBuffer(40, 5);
        var surface = new BufferSurface(cells);
        var start = DateTimeOffset.UnixEpoch;
        foreach (var milliseconds in new[] { 0, 499, 500, 999, 1000 })
        {
            WorkspaceLayout.DrawFrame(surface, CellStyle.Default);
            var corner = cells.Get(39, 4);
            indicator.Render(surface, true, start.AddMilliseconds(milliseconds), CellStyle.Default);
            var text = TUIKit.Testing.Snapshot.ToText(cells);
            Assert.Equal(milliseconds is < 500 or 1000, text.Contains("YOLO", StringComparison.Ordinal));
            Assert.Equal(corner, cells.Get(39, 4));
            if (milliseconds is < 500 or 1000)
            {
                Assert.Equal("YOLO", text.Split('\n')[4][35..39]);
            }
        }

        // Disabled and too-small views never paint a label; resize bounds follow the pane.
        WorkspaceLayout.DrawFrame(surface, CellStyle.Default);
        indicator.Render(surface, false, start, CellStyle.Default);
        Assert.DoesNotContain("YOLO", TUIKit.Testing.Snapshot.ToText(cells), StringComparison.Ordinal);
        Assert.Equal(default, WorkspaceLayout.YoloIndicator(new Size(4, 1)));
        Assert.Equal(new Rect(75, 7, 4, 1), WorkspaceLayout.YoloIndicator(new Size(80, 8)));
    }
}
