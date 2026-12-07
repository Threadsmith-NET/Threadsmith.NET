namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using Xunit;

public static partial class AgentWorkspaceTests
{
    /// <summary>Closing a terminal child clears its transcript and removes its view membership.</summary>
    [Theory]
    [InlineData(AgentRunStatus.Completed)]
    [InlineData(AgentRunStatus.Failed)]
    [InlineData(AgentRunStatus.Cancelled)]
    public static void ClosedChildReleasesTranscriptAndSelection(AgentRunStatus terminalStatus)
    {
        // Arrange: retaining the old view lets us inspect its cleanup without relying on GC.
        var session = SessionId.New();
        var views = new AgentViews(_ => CellStyle.Default);
        views.Attach(session);
        var snapshot = Snapshot(Target(session), "Avery");
        views.Update(snapshot);
        var child = Assert.Single(views.Ordered, view => view.Snapshot is not null);
        views.Present(Text("retained child output") with { Target = snapshot.Target });
        Assert.NotEmpty(child.Transcript.Lines);
        Assert.True(child.Transcript.RetainedBytes > 0);
        views.Select(child);
        var terminal = snapshot with { State = terminalStatus, Revision = snapshot.Revision + 1 };
        views.Update(terminal);

        // Act
        Assert.True(views.Close(child));

        // Assert: late terminal metadata and output cannot restore the closed view.
        Assert.Same(views.Main, views.Selected);
        Assert.Same(views.Main, Assert.Single(views.Ordered));
        Assert.Empty(child.Transcript.Lines);
        Assert.Equal(0, child.Transcript.RetainedBytes);
        views.Update(terminal with { Revision = terminal.Revision + 1 });
        views.Present(Text("late child output") with { Target = snapshot.Target });
        Assert.Single(views.Ordered);
        Assert.Empty(child.Transcript.Lines);
        Assert.Empty(views.Main.Transcript.Lines);
    }
}
