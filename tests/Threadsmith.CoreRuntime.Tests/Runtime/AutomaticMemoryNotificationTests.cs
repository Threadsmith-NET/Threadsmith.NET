namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Themes;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Testing;
using Xunit;

/// <summary>Tests when the terminal can present an automatic memory notification.</summary>
[Collection("TUIKit terminal")]
public static class AutomaticMemoryNotificationTests
{
    /// <summary>Checks that notifications appear only during idle input and are discarded when stale or blocked by a draft.</summary>
    [Fact]
    public static async Task Idle_output_is_local_and_stale_or_draft_notifications_are_discarded()
    {
        // Use the existing UI owner and observable terminal flushes, without a time deadline.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var backend = new ObservedBackend();
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], lifetime.Cancel, backend);
        var session = SessionId.New();
        var summary = new AutomaticTurnSummary("repository", session.Value.ToString("D"), "turn", DateTimeOffset.UnixEpoch, "model", "v1", ManagedRepositoryMemoryKind.Decision, "Retained conclusion", ["automatic-memory"]);
        await surface.RunAsync(InspectAsync, lifetime.Token);

        async Task InspectAsync(CancellationToken token)
        {
            // No composer read means the frontend must not display the summary.
            await surface.AttachAgentSessionAsync(session, token);
            Assert.False(await surface.TryPresentAutomaticMemoryAsync(summary, _ => true, token));
            var read = surface.ReadComposerAsync(new ComposerRequest("You") { SessionId = session }, token);
            Assert.True(await surface.TryPresentAutomaticMemoryAsync(summary, _ => true, token));
            Assert.False(read.IsCompleted);
            var shown = Snapshot.ToText(await surface.CaptureOutputAsync(new Size(90, 20), token));
            Assert.Contains("Automatic memory", shown, StringComparison.Ordinal);
            Assert.Contains(summary.Summary, shown, StringComparison.Ordinal);

            // The host identity predicate is checked at presentation, not at worker completion.
            var stale = summary with { Summary = "Stale conclusion" };
            Assert.False(await surface.TryPresentAutomaticMemoryAsync(stale, _ => false, token));
            Assert.DoesNotContain(stale.Summary, Snapshot.ToText(await surface.CaptureOutputAsync(new Size(90, 20), token)), StringComparison.Ordinal);

            // A draft prevents output; the attempt is not retried when input is submitted.
            backend.FeedInput("draft");
            await backend.WaitForOutputAsync("draft", token);
            var drafted = summary with { Summary = "Dropped while drafting" };
            Assert.False(await surface.TryPresentAutomaticMemoryAsync(drafted, _ => true, token));
            backend.FeedInput("\r");
            var input = await read;
            Assert.Equal("draft", input.Text);
            Assert.True(input.IsSubmitted);
            Assert.DoesNotContain(drafted.Summary, Snapshot.ToText(await surface.CaptureOutputAsync(new Size(90, 20), token)), StringComparison.Ordinal);
        }
    }
}
