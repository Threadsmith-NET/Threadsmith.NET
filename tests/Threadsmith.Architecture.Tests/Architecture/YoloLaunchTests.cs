namespace Threadsmith.Architecture.Tests.Architecture;

using Threadsmith.App;
using Xunit;

/// <summary>Checks the nonpersistent launch switch stays separate from request text.</summary>
public static class YoloLaunchTests
{
    /// <summary>The switch is opt-in and consumed by the host.</summary>
    [Fact]
    public static void LaunchSwitchIsHostOnlyAndAbsentByDefault()
    {
        var enabled = Assert.IsType<CommandLineOptions>(CommandLineParser.Parse(["--yolo", "inspect", "repository"]).Options);
        Assert.True(enabled.Yolo);
        Assert.Equal(["inspect", "repository"], enabled.RequestArguments);
        Assert.False(Assert.IsType<CommandLineOptions>(CommandLineParser.Parse([]).Options).Yolo);
    }

    /// <summary>Resume can explicitly opt in without persisting the choice.</summary>
    [Fact]
    public static void ExplicitLaunchChoiceCanAccompanyResumeWithoutBecomingRequestText()
    {
        var sessionId = Guid.NewGuid();
        var result = CommandLineParser.Parse(["--tui", "--resume", sessionId.ToString(), "--yolo"]);
        Assert.Null(result.Error);
        var options = Assert.IsType<CommandLineOptions>(result.Options);
        Assert.True(options.Yolo);
        Assert.Empty(options.RequestArguments);
        Assert.Equal(sessionId, options.RequestedSession?.Value);
    }
}
