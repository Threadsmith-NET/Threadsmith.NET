namespace Threadsmith.Architecture.Tests.Architecture;

using Threadsmith.App;
using Xunit;

/// <summary>Checks default and explicit frontend selection without starting a terminal.</summary>
public static class FrontendSelectionTests
{
    /// <summary>Bare and explicit TUI selection use TUIKit.</summary>
    [Theory]
    [InlineData("--tui")]
    [InlineData("--tui=tuikit")]
    [InlineData("--TUI=TUIKit")]
    public static void SelectsFrontend(string argument)
    {
        var parsed = CommandLineParser.Parse([argument, "request"]);
        Assert.Null(parsed.Error);
        var options = Assert.IsType<CommandLineOptions>(parsed.Options);
        Assert.True(options.UseInteractiveTerminal);
        Assert.Equal(
            InteractiveFrontendKind.TuiKit,
            options.InteractiveFrontend);
        Assert.Equal(["request"], options.RequestArguments);
    }

    /// <summary>Invalid and conflicting selections fail before startup side effects.</summary>
    [Theory]
    [InlineData("--tui=")]
    [InlineData("--tui=pretty")]
    [InlineData("--tui=original")]
    [InlineData("--tui=unknown")]
    public static void RejectsUnknownFrontend(string argument)
    {
        Assert.NotNull(CommandLineParser.Parse([argument]).Error);
    }

    /// <summary>Duplicate TUI switches fail and MCP retains precedence over either frontend.</summary>
    [Fact]
    public static void RejectsConflictingModes()
    {
        Assert.NotNull(CommandLineParser.Parse(["--tui", "--tui=tuikit"]).Error);
        var mcp = Assert.IsType<CommandLineOptions>(CommandLineParser.Parse(["--tui=tuikit", "--mcp", "list"]).Options);
        Assert.Equal("list", mcp.McpAction);
        Assert.False(IntegrationComposition.ShouldComposeExtensionHost(mcp));
        Assert.False(Assert.IsType<CommandLineOptions>(CommandLineParser.Parse([]).Options).UseInteractiveTerminal);
    }
}
