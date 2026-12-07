namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Collections;
using System.Text;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

/// <summary>Measures bounded traversal and fresh path authorization with in-memory external boundaries only.</summary>
public static class SourceEditDiagnosticPagerTests
{
    /// <summary>Many-file floods remain page-local, including random access near the snapshot end.</summary>
    [Fact]
    public static void ManyDistinctFilesVisitAndAuthorizeOnlyTheRequestedWindow()
    {
        var diagnostics = new CountingDiagnostics(193, index => Finding(index) with { File = $"{index}.cs" });
        var analysis = new SourceEditAnalysis { EffectId = Guid.NewGuid(), Diagnostics = diagnostics };
        var input = new DiagnosticQueryInput();
        var delivered = new List<int?>();
        var authorized = new List<string>();
        bool CanRead(string path)
        {
            authorized.Add(path);
            return true;
        }

        while (true)
        {
            diagnostics.Visited.Clear();
            authorized.Clear();
            var result = SourceEditDiagnosticPager.CreatePage(analysis, input, CanRead, TestContext.Current.CancellationToken);

            Assert.InRange(diagnostics.Visited.Count, 1, 64);
            Assert.Equal(diagnostics.Visited.Count, authorized.Count);
            Assert.All(diagnostics.Visited, index => Assert.InRange(index, input.DiagnosticOffset, Math.Min(192, input.DiagnosticOffset + 63)));
            Assert.Null(result.Total);
            delivered.AddRange(result.EditAnalysis!.Diagnostics.Select(item => item.Line));
            if (result.NextDiagnosticOffset is not { } next)
            {
                break;
            }

            Assert.True(next > input.DiagnosticOffset);
            input = input with { DiagnosticOffset = next };
        }

        Assert.Equal(Enumerable.Range(0, 193).Select(index => (int?)index), delivered);

        // Random access to a late page must not enumerate or authorize its prefix.
        diagnostics.Visited.Clear();
        authorized.Clear();
        var tail = SourceEditDiagnosticPager.CreatePage(analysis, input with { DiagnosticOffset = 192 }, CanRead, TestContext.Current.CancellationToken);
        Assert.Equal(192, Assert.Single(diagnostics.Visited));
        Assert.Single(authorized);
        Assert.Equal(192, Assert.Single(tail.EditAnalysis!.Diagnostics).Line);
        Assert.Null(tail.NextDiagnosticOffset);

        diagnostics.Visited.Clear();
        authorized.Clear();
        var beyond = SourceEditDiagnosticPager.CreatePage(analysis, input with { DiagnosticOffset = int.MaxValue }, CanRead, TestContext.Current.CancellationToken);
        Assert.Empty(diagnostics.Visited);
        Assert.Empty(authorized);
        Assert.Empty(beyond.EditAnalysis!.Diagnostics);
        Assert.Null(beyond.NextDiagnosticOffset);
    }

    /// <summary>Sparse filters return resumable empty windows without checking unrelated paths.</summary>
    [Fact]
    public static void SparseFiltersAdvanceAcrossEmptyWindowsWithoutAuthorizingNonmatches()
    {
        var diagnostics = new CountingDiagnostics(129, index => Finding(index) with
        {
            Code = index == 128 ? "KEEP" : "OTHER",
            Project = "Example",
            File = "src\\Example.cs",
            Severity = DiagnosticSeverity.Warning,
            Producer = "analyzer",
        });
        var input = new DiagnosticQueryInput { Project = "example", File = "src/Example.cs", Code = "KEEP", Severity = DiagnosticSeverity.Warning, Origin = DiagnosticOrigin.Analyzer };
        var analysis = new SourceEditAnalysis { EffectId = Guid.NewGuid(), Diagnostics = diagnostics };
        var authorized = 0;
        bool CanRead(string path)
        {
            Assert.Equal("src\\Example.cs", path);
            authorized++;
            return true;
        }

        var first = SourceEditDiagnosticPager.CreatePage(analysis, input, CanRead, TestContext.Current.CancellationToken);
        var second = SourceEditDiagnosticPager.CreatePage(analysis, input with { DiagnosticOffset = first.NextDiagnosticOffset!.Value }, CanRead, TestContext.Current.CancellationToken);
        Assert.Empty(first.EditAnalysis!.Diagnostics);
        Assert.Empty(second.EditAnalysis!.Diagnostics);
        Assert.Equal(64, first.NextDiagnosticOffset);
        Assert.Equal(128, second.NextDiagnosticOffset);
        Assert.Equal(0, authorized);
        Assert.Equal(128, diagnostics.Visited.Count);

        var last = SourceEditDiagnosticPager.CreatePage(analysis, input with { DiagnosticOffset = second.NextDiagnosticOffset!.Value }, CanRead, TestContext.Current.CancellationToken);
        Assert.Equal(128, Assert.Single(last.EditAnalysis!.Diagnostics).Line);
        Assert.Equal(1, authorized);
        Assert.Null(last.NextDiagnosticOffset);
    }

    /// <summary>Permission changes are honored while repeated paths share only request-local checks.</summary>
    [Fact]
    public static void DeniedPathsAreCachedOnlyWithinTheCurrentPage()
    {
        var diagnostics = new CountingDiagnostics(128, Finding);
        var analysis = new SourceEditAnalysis { EffectId = Guid.NewGuid(), Diagnostics = diagnostics };
        var allowed = false;
        var authorizations = 0;
        bool CanRead(string path)
        {
            Assert.Equal("Example.cs", path);
            authorizations++;
            return allowed;
        }

        var denied = SourceEditDiagnosticPager.CreatePage(analysis, new(), CanRead, TestContext.Current.CancellationToken);
        Assert.Empty(denied.EditAnalysis!.Diagnostics);
        Assert.Equal(64, denied.NextDiagnosticOffset);
        Assert.Equal(1, authorizations);

        allowed = true;
        var permitted = SourceEditDiagnosticPager.CreatePage(analysis, new() { DiagnosticOffset = denied.NextDiagnosticOffset!.Value }, CanRead, TestContext.Current.CancellationToken);
        Assert.Equal(64, permitted.EditAnalysis!.Diagnostics.Count);
        Assert.Equal(2, authorizations);
        Assert.Null(permitted.NextDiagnosticOffset);

        allowed = false;
        var revoked = SourceEditDiagnosticPager.CreatePage(analysis, new() { DiagnosticOffset = 64 }, CanRead, TestContext.Current.CancellationToken);
        Assert.Empty(revoked.EditAnalysis!.Diagnostics);
        Assert.Equal(3, authorizations);
    }

    /// <summary>Escaped oversized text cannot make continuation skip undelivered matching entries.</summary>
    [Fact]
    public static void PayloadShrinkingResumesAtFirstUndeliveredMatchWithoutSkippingSparseEntries()
    {
        var message = new string('\0', 4000);
        var diagnostics = new CountingDiagnostics(17, index => Finding(index) with { Code = index % 2 == 0 ? "KEEP" : "OTHER", Message = $"{index}:{message}" });
        var analysis = new SourceEditAnalysis { EffectId = Guid.NewGuid(), Diagnostics = diagnostics };
        var input = new DiagnosticQueryInput { Code = "KEEP" };
        var lines = new List<int?>();
        var projection = new NativeValidationModelProjection(null);
        while (true)
        {
            var result = SourceEditDiagnosticPager.CreatePage(analysis, input, _ => true, TestContext.Current.CancellationToken);
            var page = result.EditAnalysis!;
            Assert.InRange(page.Diagnostics.Count, 1, 8);
            Assert.True(result.DiagnosticTextTruncated);
            Assert.True(Encoding.UTF8.GetByteCount(projection.Create(result, true)) <= SourceEditAnalysisProjection.MaximumFeedbackBytes);
            lines.AddRange(page.Diagnostics.Select(item => item.Line));
            if (result.NextDiagnosticOffset is not { } next)
            {
                break;
            }

            Assert.Equal(page.Diagnostics[^1].Line + 2, next);
            input = input with { DiagnosticOffset = next };
        }

        Assert.Equal(Enumerable.Range(0, 9).Select(index => (int?)(index * 2)), lines);
        Assert.Equal("0:" + message, diagnostics[0].Message);
    }

    private static SourceEditDiagnostic Finding(int index) => new("CS0246", string.Empty, "Example.cs", index, string.Empty, string.Empty, "unknown");

    private sealed class CountingDiagnostics : IReadOnlyList<SourceEditDiagnostic>
    {
        private readonly Func<int, SourceEditDiagnostic> _create;

        public CountingDiagnostics(int count, Func<int, SourceEditDiagnostic> create)
        {
            Count = count;
            _create = create;
        }

        public int Count { get; }

        public List<int> Visited { get; } = [];

        public SourceEditDiagnostic this[int index]
        {
            get
            {
                Assert.InRange(index, 0, Count - 1);
                Visited.Add(index);
                return _create(index);
            }
        }

        public IEnumerator<SourceEditDiagnostic> GetEnumerator() => throw new InvalidOperationException("Snapshot paging must index directly, never enumerate a prefix or recount matches.");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
