namespace Threadsmith.NativeTools.Tests.Validation;

using System.Text.RegularExpressions;
using Threadsmith.Core;
using Threadsmith.Validation;
using Xunit;

public sealed class DiagnosticNormalizerTests
{
    [Fact]
    public void MatchTimeout_PreservesProductionBoundAndAllowsInstanceOverride()
    {
        var production = new DiagnosticNormalizer();
        var functional = new DiagnosticNormalizer(Regex.InfiniteMatchTimeout);

        Assert.Equal(TimeSpan.FromMilliseconds(100), production.MatchTimeout);
        Assert.Equal(Regex.InfiniteMatchTimeout, functional.MatchTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(100), new DiagnosticNormalizer().MatchTimeout);
    }

    [Fact]
    public void Normalize_ParsesAndDeduplicatesDiagnosticsWithoutWallClockDeadline()
    {
        // Arrange a real parser with no dependency on runner speed or installed build tools.
        var normalizer = new DiagnosticNormalizer(Regex.InfiniteMatchTimeout);
        var root = Path.Combine(Path.GetTempPath(), "diagnostic-normalizer-tests");
        var source = Path.Combine(root, "Program.cs");
        var project = Path.Combine(root, "App.csproj");
        var line = $"{source}(2,3,4,5): warning CS0168: unused [{project}]";

        // Act on duplicate compiler lines plus an unrelated build message.
        var diagnostics = normalizer.Normalize(
            $"Build started\n{line}\n{line}", root, "fallback", "net11.0", SemanticConfidenceLevel.None);

        // Assert compiler metadata and duplicate identity survive the scoped timeout override.
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("CS0168", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("unused", diagnostic.Message);
        Assert.Equal("App", diagnostic.Project);
        Assert.Equal("net11.0", diagnostic.TargetFramework);
        Assert.Equal("Program.cs", diagnostic.File);
        Assert.Equal(new SourceRange(2, 3, 4, 5), diagnostic.Range);
    }
}
