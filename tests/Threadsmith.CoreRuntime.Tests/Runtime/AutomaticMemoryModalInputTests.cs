namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using Xunit;

/// <summary>Exercises the real TUIKit input route with an in-process terminal fake.</summary>
[Collection("TUIKit terminal")]
public static class AutomaticMemoryModalInputTests
{
    /// <summary>F8 opens confirmation separately from the shared editor and individual forget callback.</summary>
    [Fact]
    public static async Task Automatic_history_routes_edit_forget_and_clear_keys_to_the_modal()
    {
        // Arrange a retained browser with only the selected-summary change allowed to write.
        var ct = TestContext.Current.CancellationToken;
        using var backend = new ObservedBackend(120, 35);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], () => { }, backend);
        var original = new AutomaticTurnSummary("repo", "session", "turn", DateTimeOffset.UnixEpoch, "model", "v1", ManagedRepositoryMemoryKind.Decision, "Original conclusion", [])
        {
            Id = RepositoryMemoryId.New(),
            Revision = 1,
        };
        var corrected = original with { Summary = "Corrected conclusion", Revision = 2 };
        await surface.RunAsync(
            async lifetime =>
        {
            // Wait for each rendered state before typing the next gesture.
            var browserShown = backend.ExpectOutputAsync("Repository memories");
            var browser = surface.ManageRepositoryMemoriesAsync(
                new RepositoryMemoryListSnapshot([], []) { AutomaticHistory = new(false, [original]) },
                (_, _, _) => throw new InvalidOperationException("Not an ordinary edit."),
                (_, _, _, _) => throw new InvalidOperationException("Not a manual append."),
                _ => throw new InvalidOperationException("Clear all must remain unconfirmed."),
                null,
                (entry, text, _, _) =>
                {
                    if (text is null)
                    {
                        Assert.Equal(corrected, entry);
                        return Task.FromResult(new AutomaticMemoryHistorySnapshot(false, []));
                    }

                    Assert.Equal(original, entry);
                    Assert.Equal(corrected.Summary, text);
                    return Task.FromResult(new AutomaticMemoryHistorySnapshot(false, [corrected]));
                },
                lifetime);
            await browserShown.WaitAsync(lifetime);
            await PressAndObserveAsync(backend, "\u001b[C\u001b[C", "Original conclusion", lifetime);

            // F8 opens the clear dialog instead of the workspace link picker; No leaves history intact.
            await PressAndObserveAsync(backend, "\u001b[19~", "[No]", lifetime);
            await PressAndObserveAsync(backend, "\u001b[27u", "Del: forget", lifetime);

            // Open the shared editor, replace the draft, and forget the newly observed revision.
            await PressAndObserveAsync(backend, "\u001b[13u", "Edit automatic memory", lifetime);
            await PressAndObserveAsync(backend, "\u001b[97;5uCorrected conclusion\u001b[115;5u", "Del: forget", lifetime);
            await PressAndObserveAsync(backend, "\u001b[3~", "No automatic summaries.", lifetime);
            backend.FeedInput("\u001b[27u");
            await browser;
        },
            ct);
    }

    private static Task PressAndObserveAsync(ObservedBackend backend, string keys, string output, CancellationToken cancellationToken)
    {
        var rendered = backend.ExpectOutputAsync(output);
        backend.FeedInput(keys);
        return rendered.WaitAsync(cancellationToken);
    }
}
