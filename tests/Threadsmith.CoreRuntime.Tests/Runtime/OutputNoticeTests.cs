namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Reflection;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Hosting;
using TUIKit.Input;
using TUIKit.Testing;
using TUIKit.Widgets;
using Xunit;

/// <summary>Checks jump-to-latest interaction on the output pane's border notice.</summary>
[Collection("TUIKit terminal")]
public static class OutputNoticeTests
{
    /// <summary>Only the new-output label resumes following the transcript's latest content.</summary>
    [Fact]
    public static async Task ClickingNewOutputNoticeFollowsTailWithoutActivatingAdjacentStatus()
    {
        using var backend = new ObservedBackend(80, 24);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], static () => { }, backend);
        await surface.RunAsync(
            async token =>
        {
            // Establish the ordinary workspace, then perform input and render assertions on its owner.
            var read = surface.ReadComposerAsync(new ComposerRequest("MAIN > "), token);
            await backend.WaitForOutputAsync("MAIN >", token);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var application = (TuiApplication)typeof(TuiKitSurface).GetField("_app", flags)!.GetValue(surface)!;
            var pane = (IWidget)typeof(TuiKitSurface).GetField("_outputPane", flags)!.GetValue(surface)!;
            var view = (TranscriptView)typeof(TuiKitSurface).GetProperty("SelectedTranscript", flags)!.GetValue(surface)!;
            var route = typeof(TuiKitSurface).GetMethod("RouteMouse", flags)!.CreateDelegate<Action<MouseEvent>>(surface);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            application.Post(() =>
            {
                try
                {
                    var region = application.Layout!.FindById("transcript")!.ContentRect(backend.Size);
                    var size = new Size(region.Width, region.Height);
                    var notice = WorkspaceLayout.OutputNotice(size);
                    var cells = new CellBuffer(size.Width, size.Height);
                    var output = new BufferSurface(cells);
                    var history = string.Join('\n', Enumerable.Range(0, 30));
                    view.Present(new PresentationBatch([new PresentationSourceItem(history, history, false)]));
                    pane.Render(output);
                    view.HandleKey(new(KeyCode.Home, 0, KeyModifiers.None));
                    view.Present(new PresentationBatch([new PresentationSourceItem("\nlatest output", "\nlatest output", false)]));
                    pane.Render(output);
                    var label = $"{view.NewCount} new output";
                    Assert.True(view.NewCount > 0);
                    Assert.Contains(label, Snapshot.ToText(cells), StringComparison.Ordinal);
                    Assert.DoesNotContain("latest output", Snapshot.ToText(cells), StringComparison.Ordinal);

                    // Border padding, adjacent status, other buttons, and non-press events are not links.
                    Click(notice.Left - 1, notice.Top);
                    Click(notice.Left + label.Length, notice.Top);
                    Click(notice.Left, notice.Top - 1);
                    route(new(MouseEventKind.Press, MouseButton.Right, region.Left + notice.Left, region.Top + notice.Top, KeyModifiers.None, 1));
                    route(new(MouseEventKind.Release, MouseButton.Left, region.Left + notice.Left, region.Top + notice.Top, KeyModifiers.None, 1));
                    Assert.False(view.AtBottom);
                    Assert.True(view.NewCount > 0);

                    application.ToggleMouseCapture();
                    Click(notice.Left, notice.Top);
                    Assert.False(view.AtBottom);
                    application.ToggleMouseCapture();

                    // The last visible label character is clickable even when the composer had focus.
                    application.Focus("composer");
                    Click(notice.Left + label.Length - 1, notice.Top);
                    Assert.Equal("transcript", application.FocusedRegion);
                    Assert.True(view.AtBottom);
                    Assert.Equal(0, view.NewCount);
                    pane.Render(output);
                    Assert.Contains("latest output", Snapshot.ToText(cells), StringComparison.Ordinal);
                    Assert.DoesNotContain("new output", Snapshot.ToText(cells), StringComparison.Ordinal);
                    view.Present(new PresentationBatch([new PresentationSourceItem("\nfollowing output", "\nfollowing output", false)]));
                    pane.Render(output);
                    Assert.Contains("following output", Snapshot.ToText(cells), StringComparison.Ordinal);
                    Assert.Equal(0, view.NewCount);
                    completion.SetResult();

                    void Click(int x, int y)
                        => route(new(MouseEventKind.Press, MouseButton.Left, region.Left + x, region.Top + y, KeyModifiers.None, 1));
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            });
            await completion.Task.WaitAsync(token);
            backend.FeedInput("\u001b[18~\r");
            await read;
        },
            TestContext.Current.CancellationToken);
    }
}
