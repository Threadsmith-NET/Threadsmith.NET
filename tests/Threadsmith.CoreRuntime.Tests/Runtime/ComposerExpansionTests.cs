namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Reflection;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Hosting;
using TUIKit.Input;
using TUIKit.Widgets;
using Xunit;

/// <summary>Checks composer expansion geometry and input ownership without physical terminal I/O.</summary>
[Collection("TUIKit terminal")]
public static class ComposerExpansionTests
{
    /// <summary>Half-height includes borders, leaves usable output, and preserves the footer.</summary>
    [Fact]
    public static void ExpansionPreservesOutputAndRoundsHalfHeightDown()
    {
        foreach (var size in new[] { new Size(40, 18), new Size(80, 24), new Size(80, 25) })
        {
            var layout = WorkspaceLayout.Create(size, composerExpanded: true);
            var composer = layout.FindById("composer")!.ContentRect(size);
            var output = layout.FindById("transcript")!.ContentRect(size);
            Assert.Equal(size.Height / 2, composer.Height);
            Assert.True(WorkspaceLayout.OutputContent(new Size(output.Width, output.Height)).Height >= 2);
            Assert.Equal(new Rect(size.Width - 3, 0, 1, 1), WorkspaceLayout.ComposerToggle(size));
            Assert.Equal(size.Height - 1, layout.FindById("status")!.ContentRect(size).Top);
            Assert.Equal(8, WorkspaceLayout.Create(size).FindById("composer")!.ContentRect(size).Height);
        }
    }

    /// <summary>Small or unsupported terminals cannot expose an ineffective expansion control.</summary>
    [Fact]
    public static void UnavailableExpansionHidesControlAndKeepsDefaultLayout()
    {
        // Minimum workspace, no size increase, and unsupported width are separate guard branches.
        foreach (var size in new[] { new Size(40, 12), new Size(80, 17), new Size(39, 24) })
        {
            Assert.False(WorkspaceLayout.CanExpandComposer(size));
            Assert.Equal(default, WorkspaceLayout.ComposerToggle(size));
            Assert.Equal(
                WorkspaceLayout.Create(size).FindById("composer")?.ContentRect(size),
                WorkspaceLayout.Create(size, composerExpanded: true).FindById("composer")?.ContentRect(size));
        }
    }

    /// <summary>Moving borders and terminal resizes retain draft and mouse ownership.</summary>
    [Fact]
    public static async Task ToggleAndResizePreserveDraftAndRespectInputOwners()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var backend = new ObservedBackend(80, 24);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], static () => { }, backend);
        await surface.RunAsync(
            async token =>
        {
            var read = surface.ReadComposerAsync(new ComposerRequest("MAIN > "), token);
            await backend.WaitForOutputAsync("MAIN >", token);
            backend.FeedInput("\u001b[200~first line\nsecond line\u001b[201~");
            await backend.WaitForOutputAsync("second line", token);

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var application = (TuiApplication)typeof(TuiKitSurface).GetField("_app", flags)!.GetValue(surface)!;
            var pane = (IWidget)typeof(TuiKitSurface).GetField("_composerPane", flags)!.GetValue(surface)!;
            var route = typeof(TuiKitSurface).GetMethod("RouteMouse", flags)!.CreateDelegate<Action<MouseEvent>>(surface);
            var composer = (TuiKitComposer)typeof(TuiKitSurface).GetProperty("Composer", flags)!.GetValue(surface)!;

            await OnOwnerAsync(() =>
            {
                composer.Buffer.MoveTo(6, extend: true);
                var initial = CheckPane(8, "↑");
                route(new(MouseEventKind.Press, MouseButton.Right, 77, initial.Top, KeyModifiers.None, 1));
                CheckPane(8, "↑");

                // Resizing moves this transcript coordinate into the composer. The held
                // gesture must retain its transcript owner rather than selecting the draft.
                route(new(MouseEventKind.Press, MouseButton.Left, 5, 10, KeyModifiers.None, 1));
                backend.Resize(80, 18);
                route(new(MouseEventKind.Move, MouseButton.Left, 5, 10, KeyModifiers.None, 1));
                var resized = CheckPane(8, "↑");
                Assert.Equal(9, resized.Top);
                CheckDraft();
                route(new(MouseEventKind.Release, MouseButton.Left, 5, 10, KeyModifiers.None, 1));
                CheckDraft();
                backend.Resize(80, 24);

                // A fresh press starts a new gesture after the transcript release.
                route(new(MouseEventKind.Press, MouseButton.Left, 77, initial.Top, KeyModifiers.None, 1));
                var expanded = CheckPane(12, "↓");
                route(new(MouseEventKind.Move, MouseButton.Left, 3, expanded.Top + 1, KeyModifiers.None, 1));
                route(new(MouseEventKind.Release, MouseButton.Left, 77, initial.Top, KeyModifiers.None, 1));
                CheckDraft();

                route(new(MouseEventKind.Press, MouseButton.Left, 77, expanded.Top, KeyModifiers.None, 1));
                route(new(MouseEventKind.Release, MouseButton.Left, 77, expanded.Top, KeyModifiers.None, 1));
                CheckPane(8, "↑");
                CheckDraft();

                application.ToggleMouseCapture();
                route(new(MouseEventKind.Press, MouseButton.Left, 77, initial.Top, KeyModifiers.None, 1));
                CheckPane(8, "↑");
                application.ToggleMouseCapture();

                // Hold the toggle across a resize, then drag over draft text before releasing.
                route(new(MouseEventKind.Press, MouseButton.Left, 77, initial.Top, KeyModifiers.None, 1));
                backend.Resize(100, 30);
                route(new(MouseEventKind.Move, MouseButton.Left, 3, 17, KeyModifiers.None, 1));
                CheckPane(15, "↓");
                route(new(MouseEventKind.Release, MouseButton.Left, 3, 17, KeyModifiers.None, 1));
                CheckDraft();
            });

            // Finish the preceding frame so its title cannot acknowledge the next resize.
            await backend.WaitForOutputAsync("↓", token);

            // Observe a completed resize frame, not a queued mutation acknowledgement.
            var shrunk = backend.ExpectOutputAsync("Threadsmith.NET");
            backend.Resize(80, 17);
            await shrunk.WaitAsync(token);
            await OnOwnerAsync(() =>
            {
                CheckPane(8, null);
                CheckDraft();
            });
            var grown = backend.ExpectOutputAsync("↑");
            backend.Resize(80, 24);
            await grown.WaitAsync(token);
            await OnOwnerAsync(() => CheckPane(8, "↑"));

            // Transfer input ownership to a modal while leaving the composer draft intact.
            var selection = surface.SelectAsync(new InteractionSelectionRequest("Select test", [new("one", "One")]), token);
            await backend.WaitForOutputAsync("Select test", token);
            await OnOwnerAsync(() =>
            {
                var bounds = application.Layout!.FindById("composer")!.ContentRect(backend.Size);
                route(new(MouseEventKind.Press, MouseButton.Left, 77, bounds.Top, KeyModifiers.None, 1));
                route(new(MouseEventKind.Release, MouseButton.Left, 77, bounds.Top, KeyModifiers.None, 1));
                CheckPane(8, "↑");
            });
            backend.FeedInput("\u001b[27u");
            Assert.True((await selection).IsCancelled);
            await OnOwnerAsync(() =>
            {
                CheckDraft();
                composer.Buffer.MoveTo(composer.Text.Length);
            });
            backend.FeedInput("!\r");
            Assert.Equal("first line\nsecond line!", (await read).Text);

            Rect CheckPane(int height, string? arrow)
            {
                var bounds = application.Layout!.FindById("composer")!.ContentRect(backend.Size);
                Assert.Equal(height, bounds.Height);
                var cells = new CellBuffer(bounds.Width, bounds.Height);
                pane.Render(new BufferSurface(cells));
                if (arrow is not null)
                {
                    Assert.Equal(arrow, cells.Get(bounds.Width - 3, 0).Grapheme);
                }
                else
                {
                    Assert.DoesNotContain("↑", TUIKit.Testing.Snapshot.ToText(cells), StringComparison.Ordinal);
                    Assert.DoesNotContain("↓", TUIKit.Testing.Snapshot.ToText(cells), StringComparison.Ordinal);
                }

                return bounds;
            }

            void CheckDraft()
            {
                Assert.Equal("first line\nsecond line", composer.Text);
                Assert.Equal(6, composer.Buffer.Caret);
                Assert.Equal(composer.Text[6..], composer.Buffer.Selection);
            }

            async Task OnOwnerAsync(Action action)
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                application.Post(() =>
                {
                    try
                    {
                        action();
                        completion.SetResult();
                    }
                    catch (Exception exception)
                    {
                        completion.SetException(exception);
                    }
                });
                await completion.Task.WaitAsync(token);
            }
        },
            cancellationToken);
    }
}
