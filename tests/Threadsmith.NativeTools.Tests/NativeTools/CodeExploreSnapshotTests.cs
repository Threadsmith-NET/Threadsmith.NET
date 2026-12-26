namespace Threadsmith.NativeTools.Tests.NativeTools;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Threadsmith.Tools;
using Xunit;

public sealed class CodeExploreSnapshotTests
{
    private readonly ITestOutputHelper _output;

    public CodeExploreSnapshotTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData("How does code_explore handle a query from the tool entry point to C# exploration and result assembly?", "CodeExplore")]
    [InlineData("How does code explore handle a query from the tool entry point to C# exploration and result assembly?", "CodeExplore")]
    [InlineData("How does invoice lookup process a query from the service entry point to result assembly?", "InvoiceLookup")]
    public async Task BehavioralFlowReservesSameFileExecutableSource(string query, string subject)
    {
        // Arrange: either operation alone can exhaust the file allowance. Helpers share the vocabulary.
        var padding = string.Join('\n', Enumerable.Repeat("        // " + new string('x', 90), 24));
        var text = $$"""
            namespace Example;
            public static class {{subject}}Tool
            {
                public static void ExecuteAsync() => ExecuteAsync(1);
                public static void ExecuteAsync(int query) => Service.Query{{subject}}Async();
            }
            public static class Service
            {
                public const string ToolGeneratedCodeQueryResultHeader = "not an operation";
                private static void RenderEntry() { }
                private static void Create{{subject}}CatalogEntry() { }
                public static void Query{{subject}}Async()
                {
                    Query{{subject}}SnapshotAsync();
            {{padding}}
                }
                private static void Query{{subject}}SnapshotAsync()
                {
                    AssembleResult();
            {{padding}}
                }
                private static void AssembleResult() { }
            }
            """;
        await using var fixture = new SnapshotFixture(text);
        var request = new CodeExploreRequest
        {
            Query = query,
            AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Disabled,
            Limits = new CodeExploreLimits { MaximumFiles = 3, MaximumPerFileSourceCharacters = 1_600 },
        };

        // Act: no supplied anchors or precomputed candidates.
        var result = await fixture.QueryAsync(request);
        var source = string.Join('\n', result.FileSections.SelectMany(section => section.Source.NumberedLines));

        // Assert: the actual methods, not merely a call site or a candidate summary, must be visible.
        Assert.Equal(CodeExploreMode.Flow, result.RequestedMode);
        Assert.NotNull(result.Flow);
        Assert.Contains(result.Flow.Edges, edge => edge.CallerSymbolId.Contains($"Query{subject}Async", StringComparison.Ordinal)
            && edge.CalleeSymbolId.Contains($"Query{subject}SnapshotAsync", StringComparison.Ordinal));
        Assert.Contains("public static void ExecuteAsync", source, StringComparison.Ordinal);
        Assert.Contains($"public static void Query{subject}Async", source, StringComparison.Ordinal);
        Assert.Contains($"private static void Query{subject}SnapshotAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ToolGeneratedCodeQueryResultHeader", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RenderEntry", source, StringComparison.Ordinal);
        Assert.NotNull(result.Allocation);
        Assert.InRange(result.Allocation.SpentSourceCharacters, 1, request.Limits.MaximumPerFileSourceCharacters);
        Assert.True(result.ContinuationTargets.Count >= 2);
        Assert.Equal(1, fixture.Reader.Reads);
    }

    [Theory]
    [InlineData("How does code_explore handle a query from the tool entry point to C# exploration and result assembly?")]
    [InlineData("How does code_explore process a query?")]
    [InlineData("How does code explore process a query?")]
    public async Task BehavioralQuestionShowsOperationsAcrossInterfaceBoundary(string query)
    {
        // Arrange: dispatch through an interface alongside related wrappers and unrelated vocabulary.
        const string tool = """
            namespace Example;
            public interface IQueryService { void QueryCodeExploreAsync(); }
            public sealed class CodeExploreTool
            {
                public void ExecuteAsync(IQueryService service) => ExecuteAsync(service, 1);
                public void ExecuteAsync(IQueryService service, int count) => service.QueryCodeExploreAsync();
            }
            """;
        var padding = string.Join('\n', Enumerable.Repeat("        // " + new string('x', 90), 80));
        var service = $$"""
            namespace Example;
            public sealed class QueryService : IQueryService
            {
                private static void CreateCodeExploreCatalogEntry() { }
                public void QueryCodeExploreAsync()
                {
                    QueryCodeExploreSnapshotAsync();
            {{padding}}
                }
                internal void QueryCodeExploreSnapshotAsync()
                {
                    var found = DiscoverNaturalLanguageCodeExploreAsync();
                    if (!found) { CreateUnanchoredCodeExploreResult(); }
            {{padding}}
                }
                private void CreateUnanchoredCodeExploreResult()
                {
                    var reason = "no matches";
            {{padding}}
                }
                private bool DiscoverNaturalLanguageCodeExploreAsync()
                {
                    var candidates = new[] { "executable evidence" };
                    return candidates.Length != 0;
            {{padding}}
                }
            }
            """;
        const string formatting = """
            namespace Example;
            public sealed class CodeExploreOutputFormattingTool
            {
                public void ExecuteAsync(CodeExploreTool tool, IQueryService service) => tool.ExecuteAsync(service);
            }
            public sealed class CodeExploreOutputOptions
            {
                public void HandleQueryResult() { }
            }
            """;
        const string noise = """
            namespace Example;
            public static class QueryResultAssembly
            {
                public const string ToolGeneratedCodeQueryResultHeader = "unrelated";
                public static void RenderEntry() { }
                public static void AddStandingPreference() { }
            }
            """;
        await using var fixture = new SnapshotFixture(tool, new Dictionary<string, string>
        {
            ["QueryService.cs"] = service,
            ["CodeExploreOutputFormattingTool.cs"] = formatting,
            ["PromptNames.cs"] = noise,
        });
        var input = new CodeExploreInput { Query = query, MaxFiles = 3, Concepts = ["roslyn", "retrieval"] };
        var adapter = new CodeExploreOutputFormattingTool(
            new CodeExploreTool(fixture, TestPromptLoader.Instance),
            new CodeExploreOutputOptions(),
            TestPromptLoader.Instance);

        // Act: use public request derivation, adaptive limits, confinement and the actual output decorator.
        var execution = await adapter.ExecuteAsync(input, fixture.CreateContext(), TestContext.Current.CancellationToken);
        var result = Assert.IsType<CodeExploreResult>(execution.Value);
        var markdown = Assert.IsType<string>(execution.ModelResultContent);

        // Assert: actual dispatch, orchestration and the downstream implementation survive the display budget.
        Assert.Contains("=> service.QueryCodeExploreAsync();", markdown, StringComparison.Ordinal);
        Assert.Contains("public void QueryCodeExploreAsync()", markdown, StringComparison.Ordinal);
        Assert.Contains("internal void QueryCodeExploreSnapshotAsync()", markdown, StringComparison.Ordinal);
        Assert.Contains("var found = DiscoverNaturalLanguageCodeExploreAsync();", markdown, StringComparison.Ordinal);
        Assert.Contains("var candidates = new[] { \"executable evidence\" };", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("ToolGeneratedCodeQueryResultHeader", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("RenderEntry", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("AddStandingPreference", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Omitted; shown range", markdown, StringComparison.Ordinal);
        Assert.NotNull(result.EffectiveMaximumMarkdownBytes);
        Assert.InRange(Encoding.UTF8.GetByteCount(markdown), 1, Math.Min(25_000, result.EffectiveMaximumMarkdownBytes.Value));
    }

    [Fact]
    public async Task SmallSourceBudgetPreservesExecutableLinesBeforeMetadata()
    {
        // Arrange: the ordinary metadata estimate alone exceeds this entire source budget.
        const string text = """
            namespace Example;
            public static class InvoiceLookupTool
            {
                public static int ExecuteAsync() => QueryInvoiceLookupAsync();
                private static int QueryInvoiceLookupAsync() => 42;
            }
            """;
        await using var fixture = new SnapshotFixture(text);
        var request = new CodeExploreRequest
        {
            Query = "How does invoice lookup process a query from the service entry point to result assembly?",
            AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Disabled,
            Limits = new CodeExploreLimits { MaximumSourceCharacters = 400 },
        };

        // Act
        var result = await fixture.QueryAsync(request);

        // Assert: both operations fit without increasing the effective envelope.
        var source = string.Join('\n', result.FileSections.SelectMany(section => section.Source.NumberedLines));
        Assert.Contains("public static int ExecuteAsync()", source, StringComparison.Ordinal);
        Assert.Contains("private static int QueryInvoiceLookupAsync()", source, StringComparison.Ordinal);
        Assert.NotNull(result.Allocation);
        Assert.InRange(result.Allocation.SpentSourceCharacters, 1, request.Limits.MaximumSourceCharacters - result.Allocation.ReservedCharacters);
    }

    [Theory]
    [InlineData("code_explore", "CodeExplore", "result assembly", false)]
    [InlineData("invoice lookup", "InvoiceLookup", "result assembly", true)]
    [InlineData("invoice lookup", "InvoiceLookup", "ResultAssembly", false)]
    public async Task PartialProjectSelectionProtectsAllowedEntryPoint(string querySubject, string typeName, string destination, bool disableSummaryCap)
    {
        // Arrange: the already prepared project matches more incidental words than the entry point.
        using var workspace = new AdhocWorkspace();
        await using var events = new DomainEventStream();
        await using var registry = new SemanticEngineRegistry(events, NullLoggerFactory.Instance, TestPromptLoader.Instance);
        var options = disableSummaryCap ? new CodeExploreOptions { MaximumNaturalLanguageCandidateSummaries = 0 } : null;
        var service = new AdvancedSemanticQueryService(registry, TestPromptLoader.Instance, options);
        var repository = Path.Combine(Path.GetTempPath(), "threadsmith-code-explore-projects");
        var solution = workspace.CurrentSolution;
        var noise = AddProject("Noise", $"class {typeName}ToolEntryPointQueryResultAssembly {{ public void HandleQuery() {{ }} }}");

        // A disabled cap must not overflow the scan calculation and hide projects after document 64.
        if (disableSummaryCap)
        {
            // Add enough empty documents to cross the scan boundary.
            for (var index = 0; index < 64; index++)
            {
                var name = $"Noise{index}.cs";
                solution = solution.AddDocument(DocumentId.CreateNewId(noise), name, SourceText.From(string.Empty), filePath: Path.Combine(repository, name));
            }
        }

        // Both targets match the subject but only one is authorized.
        _ = AddProject("Denied", $"class {typeName}Tool {{ public void ExecuteAsync() {{ }} }}");
        var entry = AddProject("Entry", $"class {typeName}Tool {{ public void ExecuteAsync() {{ }} }}");
        var readiness = new CodeExploreReadinessSnapshot(
            solution,
            new HashSet<ProjectId> { noise },
            SemanticConfidenceLevel.PartialCompilation,
            repository,
            Path.Combine(repository, "Example.sln"),
            1,
            1);
        var reader = new CountingReader(string.Empty) { PathDecision = path => Path.GetFileName(path) != "Denied.cs" };
        var request = new CodeExploreRequest
        {
            Query = $"How does {querySubject} handle a query from the tool entry point to {destination}?",
            Limits = new CodeExploreLimits { MaximumAnchors = 1 },
        };

        // Act: exercise the same syntax-only admission that precedes catalog construction.
        var projects = await service.DiscoverCodeExploreCandidatesAsync(readiness, request, reader, TestContext.Current.CancellationToken);

        // Assert: no extra preparations or source captures are needed.
        Assert.Equal(entry, Assert.Single(projects));
        Assert.Equal(0, reader.Reads);

        ProjectId AddProject(string name, string text)
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(id, name, name, LanguageNames.CSharp)
                .AddDocument(DocumentId.CreateNewId(id), name + ".cs", SourceText.From(text), filePath: Path.Combine(repository, name + ".cs"));
            return id;
        }
    }

    [Fact]
    public async Task TwoRangesShareOneCurrentReadButNotAcrossInvocations()
    {
        // Arrange: separated ranges require current bytes from the same loaded document.
        await using var fixture = new SnapshotFixture(CreateLongSource());
        var request = CreatePathRequest(
            new CodeExplorePathAnchor { Path = "Source.cs", Line = 3, EndLine = 12, SelectionMode = CodeExplorePathSelectionMode.ExactLineRange },
            new CodeExplorePathAnchor { Path = "Source.cs", Line = 35, EndLine = 44, SelectionMode = CodeExplorePathSelectionMode.ExactLineRange });

        // Act: use the same service and immutable solution for cold and warm calls.
        var cold = await ObserveQueryAsync(fixture, request, "cold", TestContext.Current.CancellationToken);
        var warm = await ObserveQueryAsync(fixture, request, "warm", TestContext.Current.CancellationToken);

        // Assert: each call gets its own capture, and both requested ranges remain present.
        Assert.Equal(1, cold.Reads);
        Assert.Equal(cold.Reads, warm.Reads);
        Assert.Equal(Encoding.UTF8.GetByteCount(fixture.Text), cold.ReadBytes);
        Assert.Equal(cold.ReadBytes, warm.ReadBytes);
        Assert.True(cold.PolicyCalls > 0);
        Assert.Equal(cold.PolicyCalls, warm.PolicyCalls);
        Assert.Equal(cold.SerializedBytes, warm.SerializedBytes);
        Assert.Equal(cold.Result.FileSections.Select(section => section.Source.Range), warm.Result.FileSections.Select(section => section.Source.Range));
        Assert.Contains(cold.Result.FileSections, section => section.Source.Range.StartLine == 3 && section.Source.Range.EndLine == 12);
        Assert.Contains(cold.Result.FileSections, section => section.Source.Range.StartLine == 35 && section.Source.Range.EndLine == 44);
        Assert.All(cold.Result.FileSections, section => Assert.Equal(CodeExploreSourceCompleteness.Complete, section.Source.Completeness));
    }

    [Theory]
    [InlineData("miss")]
    [InlineData("match")]
    [InlineData("digest-mismatch")]
    public async Task FrontierUsesTheSameVerifiedCaptureAsProjection(string scenario)
    {
        // Arrange: the long range makes a compact back-reference smaller than the source.
        await using var fixture = new SnapshotFixture(CreateLongSource());
        var entry = fixture.CreateVisibleEntry();

        // Select the visible-source mismatch used by this scenario.
        entry = scenario switch
        {
            "miss" => entry with { Range = new SourceRange(100, 1, 110, 1) },
            "digest-mismatch" => entry with { FileSha256 = new string('0', 64) },
            _ => entry,
        };
        var frontier = fixture.CreateFrontier(entry);

        // Act.
        var result = await fixture.QueryAsync(CreatePathRequest(new CodeExplorePathAnchor { Path = "Source.cs" }), frontier);

        // Assert: a failed frontier check must not add another current-file read.
        Assert.Equal(1, fixture.Reader.Reads);

        // Require a back-reference when the visible range matches.
        if (scenario == "match")
        {
            Assert.Empty(result.FileSections);
            var backReference = Assert.Single(result.BackReferences!);
            Assert.Equal(entry.HolderId, backReference.HolderId);
            Assert.Equal(entry.FileSha256, backReference.FileSha256);
            Assert.Equal(1, result.Deduplication!.SuppressedRanges);
        }

        // Require current source when the visible range does not match.
        else
        {
            Assert.Empty(result.BackReferences!);
            var section = Assert.Single(result.FileSections);
            Assert.Equal(CodeExploreSourceCompleteness.Complete, section.Source.Completeness);
            Assert.Equal(fixture.Reader.Digest, section.Source.FileSha256);
            Assert.NotEmpty(section.Source.NumberedLines);
        }
    }

    [Fact]
    public async Task DeniedPathDoesNotReadOrSuppressSource()
    {
        // Arrange.
        await using var fixture = new SnapshotFixture(CreateLongSource());
        fixture.Reader.Allowed = false;
        var frontier = fixture.CreateFrontier(fixture.CreateVisibleEntry());

        // Act.
        var result = await fixture.QueryAsync(CreatePathRequest(new CodeExplorePathAnchor { Path = "Source.cs" }), frontier);

        // Assert.
        Assert.Equal(0, fixture.Reader.Reads);
        Assert.Empty(result.FileSections);
        Assert.Empty(result.BackReferences!);
        Assert.Equal(CodeExploreResolutionOutcome.Omitted, Assert.Single(result.ResolvedAnchors).Outcome);
    }

    [Fact]
    public async Task ContinuationDigestIsCheckedForEachRangeOfASharedCapture()
    {
        // Arrange: only the second range has a stale continuation digest.
        await using var fixture = new SnapshotFixture(CreateLongSource());
        var request = CreatePathRequest(
            new CodeExplorePathAnchor
            {
                Path = "Source.cs", Line = 3, EndLine = 12,
                SelectionMode = CodeExplorePathSelectionMode.ExactLineRange,
                ExpectedFileSha256 = fixture.Reader.Digest, ExpectedWorkspaceGeneration = 1,
            },
            new CodeExplorePathAnchor
            {
                Path = "Source.cs", Line = 35, EndLine = 44,
                SelectionMode = CodeExplorePathSelectionMode.ExactLineRange,
                ExpectedFileSha256 = new string('0', 64), ExpectedWorkspaceGeneration = 1,
            });

        // Act.
        var result = await fixture.QueryAsync(request);

        // Assert: capture reuse must not bypass the second candidate's digest check.
        Assert.Equal(1, fixture.Reader.Reads);
        Assert.Contains(result.FileSections, section => section.Source.Range.StartLine == 3
            && section.Source.Completeness == CodeExploreSourceCompleteness.Complete);
        var drifted = Assert.Single(result.FileSections, section => section.Source.Completeness == CodeExploreSourceCompleteness.Drifted);
        Assert.Empty(drifted.Source.NumberedLines);
        Assert.Contains(drifted.Source.OmittedRanges, omission => omission.Contains("digest", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurrentBytesMustMatchTheCapturedSemanticText()
    {
        // Arrange: the fake disk changes after the semantic document was captured.
        await using var fixture = new SnapshotFixture(CreateLongSource());
        fixture.Reader.Text += "\n// Changed current bytes.";

        // Act.
        var result = await fixture.QueryAsync(CreatePathRequest(new CodeExplorePathAnchor { Path = "Source.cs" }));

        // Assert.
        Assert.Equal(1, fixture.Reader.Reads);
        var section = Assert.Single(result.FileSections);
        Assert.Equal(CodeExploreSourceCompleteness.Drifted, section.Source.Completeness);
        Assert.Empty(section.Source.NumberedLines);
        Assert.Empty(result.BackReferences!);
    }

    [Fact]
    public void CaseOnlyPathsWithEqualBytesDoNotProveIdentityUnderOrdinalComparison()
    {
        // Arrange: identical digests do not make distinct paths equal.
        var workspaceId = Threadsmith.Core.WorkspaceId.New();
        var repository = Path.Combine(Path.GetTempPath(), "snapshot-repository");
        var entry = new ModelVisibleSourceEntry(
            "holder",
            "call",
            repository,
            workspaceId,
            1,
            "Source.cs",
            new SourceRange(1, 1, 50, 1),
            new string('a', 64),
            null,
            5000);
        var otherRepository = Path.Combine(Path.GetTempPath(), "SNAPSHOT-REPOSITORY");

        // Act and assert: use the service's actual matching helper with explicit path rules.
        Assert.False(AdvancedSemanticQueryService.MatchesVisibleSource(entry, workspaceId, repository, 1, "source.cs", StringComparer.Ordinal));
        Assert.False(AdvancedSemanticQueryService.MatchesVisibleSource(entry, workspaceId, otherRepository, 1, "Source.cs", StringComparer.Ordinal));
        Assert.True(AdvancedSemanticQueryService.MatchesVisibleSource(entry, workspaceId, otherRepository, 1, "source.cs", StringComparer.OrdinalIgnoreCase));
        Assert.False(AdvancedSemanticQueryService.MatchesVisibleSource(entry, workspaceId, repository, 2, "Source.cs", StringComparer.OrdinalIgnoreCase));
        Assert.False(AdvancedSemanticQueryService.MatchesVisibleSource(entry, Threadsmith.Core.WorkspaceId.New(), repository, 1, "Source.cs", StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SharedCallerKeepsBothAnchorRelationshipsAndOneDistinctCaller()
    {
        // Arrange: dependent project counts must not grow once per anchor.
        await using var fixture = new SnapshotFixture(CreateImpactSource(), "Consumer", "Example.Tests");
        var request = CreateImpactRequest();

        // Act.
        var cold = await ObserveQueryAsync(fixture, request, "impact cold", TestContext.Current.CancellationToken);
        var warm = await ObserveQueryAsync(fixture, request, "impact warm", TestContext.Current.CancellationToken);
        var result = warm.Result;

        // Assert: relationship totals keep their old unit; distinct totals use symbol identity.
        Assert.Equal(1, cold.Reads);
        Assert.Equal(cold.Reads, warm.Reads);
        Assert.Equal(cold.ReadBytes, warm.ReadBytes);
        Assert.Equal(cold.SerializedBytes, warm.SerializedBytes);
        var impact = Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius);
        var callers = impact.Items.Where(item => item.Kind == ImpactKind.Caller).ToArray();
        Assert.Equal(2, callers.Length);
        Assert.Equal(2, impact.TotalCallers);
        Assert.Equal(2, impact.ReturnedCallers);
        Assert.Equal(1, impact.UniqueCallers);
        Assert.Single(callers.Select(item => item.Symbol!.Id).Distinct(StringComparer.Ordinal));
        Assert.Equal(request.ExactSymbolAnchors.Order(StringComparer.Ordinal), callers.Select(item => item.AnchorSymbolId).Order(StringComparer.Ordinal));
        Assert.Equal(1, impact.TotalProjects);
        Assert.Equal(1, impact.TotalTests);
        Assert.Equal(1, impact.ReturnedProjects);
        Assert.Equal(1, impact.ReturnedTests);
        Assert.Equal("Consumer", Assert.Single(impact.Items, item => item.Kind == ImpactKind.Project).ProjectName);
        Assert.Equal("Example.Tests", Assert.Single(impact.Items, item => item.Kind == ImpactKind.Test).ProjectName);
        Assert.False(impact.SearchIncomplete);
    }

    [Fact]
    public async Task SharedImplementationKeepsBothAnchorRelationshipsAndOneDistinctImplementation()
    {
        // Arrange: one class implements both requested interfaces.
        await using var fixture = new SnapshotFixture("""
            namespace Example;
            public interface IFirst { }
            public interface ISecond { }
            public class Both : IFirst, ISecond { }
            """);
        var request = CreateImpactRequest() with { ExactSymbolAnchors = ["T:Example.IFirst", "T:Example.ISecond"] };

        // Act.
        var result = await fixture.QueryAsync(request);

        // Assert: keep both edges, but count the implementing class only once.
        var impact = Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius);
        var implementations = impact.Items.Where(item => item.Kind == ImpactKind.Implementation).ToArray();
        Assert.Equal(2, implementations.Length);
        Assert.Equal(2, impact.TotalImplementations);
        Assert.Equal(2, impact.ReturnedImplementations);
        Assert.Equal(1, impact.UniqueImplementations);
        Assert.Single(implementations.Select(item => item.Symbol!.Id).Distinct(StringComparer.Ordinal));
        Assert.Equal(request.ExactSymbolAnchors.Order(StringComparer.Ordinal), implementations.Select(item => item.AnchorSymbolId).Order(StringComparer.Ordinal));
        Assert.False(impact.SearchIncomplete);
    }

    [Fact]
    public async Task ImpactRowCapDoesNotChangeEvaluatedCounts()
    {
        // Arrange: the same shared caller has two relationships, but only one row can fit.
        await using var fixture = new SnapshotFixture(CreateImpactSource());
        var request = CreateImpactRequest() with { Limits = new CodeExploreLimits { MaximumBlastRadiusItems = 1 } };

        // Act.
        var result = await fixture.QueryAsync(request);

        // Assert.
        var impact = Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius);
        Assert.Single(impact.Items);
        Assert.Equal(1, impact.ReturnedCallers);
        Assert.Equal(2, impact.TotalCallers);
        Assert.Equal(1, impact.UniqueCallers);
        Assert.NotEmpty(impact.ContinuationTargets);
        Assert.False(impact.SearchIncomplete);
    }

    [Fact]
    public async Task RelationshipDeadlineRetainsVerifiedPrimarySourceAndIncompleteStatus()
    {
        // Arrange: cancel on the first policy call after the primary read, not inside that read.
        await using var fixture = new SnapshotFixture(CreateImpactSource());
        using var deadline = new CancellationTokenSource();
        fixture.Reader.AfterFirstReadPolicyCheck = deadline.Cancel;

        // Act.
        var result = await fixture.QueryAsync(CreateImpactRequest(), deadline: deadline.Token);

        // Assert: optional work expired, but the current primary source remains useful.
        Assert.True(fixture.Reader.CancellationTriggered);
        Assert.Equal(1, fixture.Reader.Reads);
        Assert.Contains(result.ResolvedAnchors, anchor => anchor.Outcome == CodeExploreResolutionOutcome.Resolved);
        var primary = Assert.Single(result.FileSections);
        Assert.NotEmpty(primary.Source.NumberedLines);
        Assert.Equal(fixture.Reader.Digest, primary.Source.FileSha256);
        Assert.False(result.Coverage.SourceComplete);
        Assert.False(result.Coverage.OutputComplete);
        Assert.True(Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius).SearchIncomplete);
        Assert.Contains(result.Omissions, omission => omission.Contains("time limit", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedRelationshipWorkCannotChangePublishedEvidence(bool cancelCaller)
    {
        // Arrange: stop the synchronous policy check in relationship analysis after primary publication.
        var token = TestContext.Current.CancellationToken;
        var clock = new BackstopClock();
        await using var fixture = new SnapshotFixture(CreateImpactSource(), new MemoryPrompts(), []);
        await using var engine = fixture.CreateEngine(clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var deadline = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reader.AfterFirstReadPolicyCheck = () =>
        {
            entered.SetResult();
            release.Wait(token);
        };

        // Act: advance only an armed backstop, never release the worker to cause foreground completion.
        var query = fixture.QueryAsync(CreateImpactRequest(), engine: engine, deadline: deadline.Token, cancellationToken: caller.Token);
        CodeExploreResult? partial = null;
        string? published = null;
        try
        {
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, query).WaitAsync(token));
            await deadline.CancelAsync();
            Assert.Same(clock.Armed.Task, await Task.WhenAny(clock.Armed.Task, query).WaitAsync(token));

            // Cancel the caller after the backstop is armed when requested.
            if (cancelCaller)
            {
                await caller.CancelAsync();
            }

            clock.Advance(BackstopClock.Delay);

            // Assert: caller cancellation wins even with a previously triggered query deadline.
            if (cancelCaller)
            {
                await Assert.ThrowsAsync<SemanticOperationAbandonedException>(() => query.WaitAsync(token));
            }

            // Check the partial source result when the caller remains active.
            else
            {
                partial = await query.WaitAsync(token);
                var section = Assert.Single(partial.FileSections);
                Assert.Equal(fixture.Reader.Digest, section.Source.FileSha256);
                Assert.NotEmpty(section.Source.NumberedLines);
                Assert.True(partial.BlastRadius!.SearchIncomplete);
                Assert.False(partial.Coverage.OutputComplete);
                published = JsonSerializer.Serialize(partial);
            }

            Assert.NotNull(fixture.AbandonedCompletion);
            Assert.False(fixture.AbandonedCompletion.IsCompleted);
        }
        finally
        {
            // Join physical completion before disposing the engine, reader or workspace.
            release.Set();

            // Join abandoned work before fixture disposal.
            if (fixture.AbandonedCompletion is { } completion)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(token));
                Assert.True(completion.IsCanceled);
            }
        }

        // Confirm that late worker completion does not change the published result.
        if (partial is not null)
        {
            Assert.Equal(published, JsonSerializer.Serialize(partial));
        }
    }

    [Fact]
    public async Task RelationshipDeadlineDoesNotPublishChangedPrimarySource()
    {
        // Arrange: edit the file without refreshing the semantic snapshot.
        await using var fixture = new SnapshotFixture(CreateImpactSource());
        using var deadline = new CancellationTokenSource();
        fixture.Reader.AfterFirstReadPolicyCheck = () =>
        {
            fixture.Reader.Text += "\n// Changed during analysis.";
            deadline.Cancel();
        };

        // Act.
        var result = await fixture.QueryAsync(CreateImpactRequest(), deadline: deadline.Token);

        // Assert: neither content nor delivery records survive a failed freshness check.
        Assert.True(fixture.Reader.CancellationTriggered);
        Assert.Equal(1, fixture.Reader.Reads);
        Assert.Empty(result.FileSections);
        Assert.Empty(result.Emissions!);
        Assert.True(Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius).SearchIncomplete);
    }

    [Fact]
    public async Task SuccessfulRelationshipSearchDoesNotPublishChangedPrimarySource()
    {
        // Arrange: change current bytes after capture without cancelling relationship work.
        await using var fixture = new SnapshotFixture(CreateImpactSource());
        fixture.Reader.AfterFirstReadPolicyCheck = () =>
            fixture.Reader.Text += "\n// Changed during analysis.";

        // Act.
        var result = await fixture.QueryAsync(CreateImpactRequest());

        // Assert: the search completes, but stale source and delivery records are omitted.
        Assert.True(fixture.Reader.CancellationTriggered);
        Assert.Equal(1, fixture.Reader.Reads);
        var impact = Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius);
        Assert.False(impact.SearchIncomplete);
        Assert.Equal(2, impact.TotalCallers);
        Assert.All(result.FileSections, section => Assert.Empty(section.Source.NumberedLines));
        Assert.Contains(result.FileSections, section => section.Source.Completeness == CodeExploreSourceCompleteness.Drifted);
        Assert.Empty(result.Emissions!);
    }

    [Fact]
    public async Task CallerCancellationAfterPrimaryReadDoesNotReturnPartialSuccess()
    {
        // Arrange: use the same controlled relationship boundary as the deadline test.
        await using var fixture = new SnapshotFixture(CreateImpactSource());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        fixture.Reader.AfterFirstReadPolicyCheck = caller.Cancel;

        // Act and assert.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.QueryAsync(CreateImpactRequest(), cancellationToken: caller.Token));
        Assert.True(fixture.Reader.CancellationTriggered);
        Assert.Equal(1, fixture.Reader.Reads);
    }

    [Fact]
    public void CatalogFilteringChecksEachPathOnceAndDoesNotRetainDecisions()
    {
        // Arrange: interleave several declarations from allowed and denied paths.
        var reader = new CountingReader("unused");
        var allowed = Path.Combine(Path.GetTempPath(), "Allowed.cs");
        var denied = Path.Combine(Path.GetTempPath(), "Denied.cs");
        reader.PathDecision = path => path == allowed;
        var entries = new[]
        {
            CreateCatalogEntry("First", allowed), CreateCatalogEntry("HiddenFirst", denied),
            CreateCatalogEntry("Second", allowed), CreateCatalogEntry("HiddenSecond", denied),
            CreateCatalogEntry("Third", allowed),
        };

        // Act.
        var first = AdvancedSemanticQueryService.GetAllowedCodeExploreCatalogEntries(entries, reader, TestContext.Current.CancellationToken);
        reader.PathDecision = path => path == denied;
        var second = AdvancedSemanticQueryService.GetAllowedCodeExploreCatalogEntries(entries, reader, TestContext.Current.CancellationToken);

        // Assert: each pass preserves catalog order and rechecks both admissions and denials.
        Assert.Equal(new[] { entries[0], entries[2], entries[4] }, first);
        Assert.Equal(new[] { entries[1], entries[3] }, second);
        Assert.Equal(2, reader.PolicyCallsByPath[allowed]);
        Assert.Equal(2, reader.PolicyCallsByPath[denied]);
        Assert.Equal(4, reader.PolicyCalls);
        Assert.Equal(0, reader.Reads);
    }

    private async Task<QueryObservation> ObserveQueryAsync(SnapshotFixture fixture, CodeExploreRequest request, string label, CancellationToken cancellationToken)
    {
        // Keep the query phase separate so a temporary development harness can measure it.
        var reads = fixture.Reader.Reads;
        var bytes = fixture.Reader.ReadBytes;
        var policyCalls = fixture.Reader.PolicyCalls;
        var result = await fixture.QueryAsync(request, cancellationToken: cancellationToken);
        var observation = new QueryObservation(
            result,
            fixture.Reader.Reads - reads,
            fixture.Reader.ReadBytes - bytes,
            fixture.Reader.PolicyCalls - policyCalls,
            JsonSerializer.SerializeToUtf8Bytes(result).Length);

        // Observe bytes and counters only. Test outcomes do not depend on elapsed time.
        _output.WriteLine($"{label}: fake disk reads={observation.Reads}; read bytes={observation.ReadBytes}; policy calls={observation.PolicyCalls}; serialized bytes={observation.SerializedBytes}");
        return observation;
    }

    private static CodeExploreRequest CreatePathRequest(params CodeExplorePathAnchor[] anchors)
    {
        return new CodeExploreRequest
        {
            Query = "Source.cs", PathAnchors = anchors, IsSourceContinuation = true,
            AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Disabled,
            Limits = new CodeExploreLimits(),
        };
    }

    private static CodeExploreRequest CreateImpactRequest()
    {
        return new CodeExploreRequest
        {
            Query = "impact", Mode = CodeExploreMode.Impact,
            ExactSymbolAnchors = ["M:Example.Target.First", "M:Example.Target.Second"],
            AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Disabled,
            Limits = new CodeExploreLimits(),
        };
    }

    private static string CreateLongSource()
    {
        return "namespace Example;\npublic class Source\n{\n"
            + string.Join('\n', Enumerable.Range(1, 50).Select(index => $"    // Source line {index:D2}: {new string('x', 100)}"))
            + "\n}\n";
    }

    private static string CreateImpactSource()
    {
        // Supply two target methods and their shared caller without disk access.
        return """
            namespace Example;
            public static class Target
            {
                public static void First() { }
                public static void Second() { }
            }
            public static class SharedCaller
            {
                public static void Run()
                {
                    Target.First();
                    Target.Second();
                }
            }
            """;
    }

    private static CodeExploreDeclarationCatalogEntry CreateCatalogEntry(string name, string path)
    {
        // Create a public method entry with a stable source location.
        return new CodeExploreDeclarationCatalogEntry(
            new SemanticSymbolIdentity($"M:Example.{name}", name, "Method"),
            name,
            name,
            name,
            $"Example.{name}",
            "Example",
            "Example",
            "Method",
            Accessibility.Public,
            "Example",
            "net11.0",
            path,
            Path.GetFileName(path),
            new SourceRange(1, 1, 1, 10),
            false,
            false,
            false,
            [],
            [],
            [],
            [],
            [],
            []);
    }

    private sealed record QueryObservation(CodeExploreResult Result, int Reads, long ReadBytes, int PolicyCalls, int SerializedBytes);

    private sealed class BackstopClock : Microsoft.Extensions.Time.Testing.FakeTimeProvider
    {
        public static readonly TimeSpan Delay = TimeSpan.FromSeconds(1);

        public TaskCompletionSource Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Expose when the engine arms its cancellation backstop.
            var timer = base.CreateTimer(callback, state, dueTime, period);

            // Signal only the cancellation backstop timer.
            if (dueTime == Delay)
            {
                Armed.TrySetResult();
            }

            return timer;
        }
    }

    private sealed class MemoryPrompts : IPromptLoader
    {
        public string Get(string promptFileName) => promptFileName;

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => string.Join(' ', tokens.Values);
    }

    private sealed class SnapshotFixture : IAsyncDisposable, ICodeExploreService
    {
        private readonly AdhocWorkspace _workspace = new();
        private readonly DomainEventStream _events = new();
        private readonly SemanticEngineRegistry _registry;
        private readonly AdvancedSemanticQueryService _service;
        private readonly Solution _solution;
        private readonly HashSet<ProjectId> _compiledProjects;
        private readonly string _repository = Path.Combine(Path.GetTempPath(), "threadsmith-code-explore-snapshot");
        private readonly Threadsmith.Core.WorkspaceId _workspaceId = Threadsmith.Core.WorkspaceId.New();

        private readonly IPromptLoader _prompts;

        public SnapshotFixture(string text, params string[] dependentProjectNames)
            : this(text, TestPromptLoader.Instance, [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], null, dependentProjectNames)
        {
        }

        public SnapshotFixture(string text, IReadOnlyDictionary<string, string> additionalSources)
            : this(text, TestPromptLoader.Instance, [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], additionalSources)
        {
        }

        public SnapshotFixture(
            string text,
            IPromptLoader prompts,
            MetadataReference[] references,
            IReadOnlyDictionary<string, string>? additionalSources = null,
            params string[] dependentProjectNames)
        {
            _prompts = prompts;

            // Use an immutable in-memory compiler solution. No repository files are created.
            Text = text;
            Reader = new CountingReader(text);
            var projectId = ProjectId.CreateNewId();
            var solution = _workspace.CurrentSolution.AddProject(ProjectInfo.Create(
                projectId,
                VersionStamp.Create(),
                "Example",
                "Example",
                LanguageNames.CSharp,
                filePath: Path.Combine(_repository, "Example.csproj"),
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                parseOptions: new CSharpParseOptions(LanguageVersion.Preview),
                metadataReferences: references));
            solution = solution.AddDocument(
                DocumentId.CreateNewId(projectId),
                "Source.cs",
                SourceText.From(text),
                filePath: Path.Combine(_repository, "Source.cs"));
            _compiledProjects = [projectId];

            // Supply the same additional documents to Roslyn and the current-source reader.
            if (additionalSources is not null)
            {
                // Register each additional source in both fixture views.
                foreach (var (name, content) in additionalSources)
                {
                    solution = solution.AddDocument(DocumentId.CreateNewId(projectId), name, SourceText.From(content), filePath: Path.Combine(_repository, name));
                    Reader.AdditionalSources.Add(name, content);
                }
            }

            // Add only project-reference metadata; dependent projects need no source fixture.
            foreach (var name in dependentProjectNames)
            {
                var dependentId = ProjectId.CreateNewId();
                solution = solution.AddProject(ProjectInfo.Create(
                    dependentId,
                    VersionStamp.Create(),
                    name,
                    name,
                    LanguageNames.CSharp,
                    filePath: Path.Combine(_repository, name + ".csproj"),
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    projectReferences: [new ProjectReference(projectId)]));
                _compiledProjects.Add(dependentId);
            }

            _solution = solution;

            // A frozen clock prevents nested service defaults from becoming runner-speed limits.
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            _registry = new SemanticEngineRegistry(_events, NullLoggerFactory.Instance, prompts, _workspaceId, _solution, clock);
            _service = new AdvancedSemanticQueryService(_registry, prompts, timeProvider: clock);
        }

        public string Text { get; }

        public CountingReader Reader { get; }

        public Task? AbandonedCompletion { get; private set; }

        public ToolExecutionContext CreateContext()
        {
            // Bind tool execution to the prepared in-memory workspace.
            return new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), new ToolInvocationContext
            {
                RepositoryPath = _repository,
                WorkspaceId = _workspaceId,
                TrustLevel = RepositoryTrustLevel.TrustedBuild,
                ApprovedRoots = ["."],
                RequestedBy = nameof(CodeExploreSnapshotTests),
            });
        }

        public Task<CodeExploreResult> QueryCodeExploreAsync(
            Threadsmith.Core.WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            // Substitute only the prepared in-memory workspace and its matching current-source reader.
            Assert.Equal(_workspaceId, workspaceId);
            Assert.Equal(3, request.Limits.MaximumFiles);
            Assert.True(request.UseAdaptiveDefaults);
            return QueryAsync(request, visibleSourceFrontier, cancellationToken: cancellationToken);
        }

        public SemanticEngine CreateEngine(BackstopClock clock)
        {
            // Use the controlled clock and the same immutable compiler solution.
            return new SemanticEngine(
                _events,
                NullLogger<SemanticEngine>.Instance,
                _prompts,
                new SemanticPreparationLimits(),
                cancellationBackstop: BackstopClock.Delay,
                timeProvider: clock,
                initialSolution: _solution);
        }

        public ModelVisibleSourceEntry CreateVisibleEntry()
        {
            // Describe source already visible to the model at generation one.
            return new ModelVisibleSourceEntry(
                "holder",
                "call",
                _repository,
                _workspaceId,
                1,
                "Source.cs",
                new SourceRange(1, 1, 100, 1),
                Reader.Digest,
                null,
                Text.Length);
        }

        public ModelVisibleSourceFrontier CreateFrontier(ModelVisibleSourceEntry entry)
        {
            return new ModelVisibleSourceFrontier(_repository, _workspaceId, 1, [entry], 1, 1, entry.EmittedCharacters);
        }

        public Task<CodeExploreResult> QueryAsync(
            CodeExploreRequest request,
            ModelVisibleSourceFrontier? frontier = null,
            SemanticEngine? engine = null,
            CancellationToken deadline = default,
            CancellationToken cancellationToken = default)
        {
            // Bypass only engine admission; execute the production snapshot query unchanged.
            var owner = cancellationToken == default ? TestContext.Current.CancellationToken : cancellationToken;
            var projectPath = Path.Combine(_repository, "Example.csproj");

            // Catalog discovery runs on the in-memory engine's initial generation; frontier fixtures model generation one.
            var generation = request.PathAnchors.Count + request.ExactSymbolAnchors.Count + request.SymbolIds.Count == 0 ? 0L : 1L;
            var readiness = new CodeExploreReadinessSnapshot(
                _solution,
                _compiledProjects,
                SemanticConfidenceLevel.FullSemantic,
                _repository,
                projectPath,
                generation,
                generation);
            var snapshot = new AdvancedSemanticSnapshot(
                _solution,
                _compiledProjects,
                SemanticConfidenceLevel.FullSemantic,
                _repository,
                projectPath,
                generation);

            // Run the production query with the prepared snapshots and owner token.
            return _service.QueryCodeExploreSnapshotAsync(
                _workspaceId,
                request,
                Reader,
                frontier,
                readiness,
                snapshot,
                engine is null ? RunQueryAsync : RunEngineQueryAsync,
                actual => Assert.Equal(generation, actual),
                deadline,
                owner);

            // Observe the same physical completion the engine retains after a bounded wait.
            async Task<CodeExploreResult> RunEngineQueryAsync(
                Solution solution,
                Func<CancellationToken, Task<CodeExploreResult>> operation,
                CancellationToken queryDeadline,
                CancellationToken cancellationToken)
            {
                // Retain physical completion when the engine abandons its bounded wait.
                try
                {
                    return await engine.RunSnapshotQueryAsync(solution, operation, queryDeadline, cancellationToken);
                }
                catch (SemanticOperationAbandonedException exception)
                {
                    AbandonedCompletion = exception.Completion;
                    throw;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _registry.DisposeAsync();
            await _events.DisposeAsync();
            _workspace.Dispose();
        }

        private static async Task<CodeExploreResult> RunQueryAsync(
            Solution solution,
            Func<CancellationToken, Task<CodeExploreResult>> operation,
            CancellationToken deadline,
            CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline, cancellationToken);
            var result = await operation(linked.Token);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    private sealed class CountingReader : ICodeExploreSourceReader
    {
        public CountingReader(string text)
        {
            Text = text;
        }

        public string Text { get; set; }

        public bool Allowed { get; set; } = true;

        public Func<string, bool>? PathDecision { get; set; }

        public Action? AfterFirstReadPolicyCheck { get; set; }

        public bool CancellationTriggered { get; private set; }

        public int Reads { get; private set; }

        public long ReadBytes { get; private set; }

        public int PolicyCalls { get; private set; }

        public Dictionary<string, int> PolicyCallsByPath { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> AdditionalSources { get; } = new(StringComparer.Ordinal);

        public string Digest => GetDigest(Text);

        public bool IsCaptureCurrent(CodeExploreSourceText capture) => capture.Text == AdditionalSources.GetValueOrDefault(Path.GetFileName(capture.Path), Text);

        public bool IsPathAllowed(string path)
        {
            // Count policy separately from fake disk access, including repeated delivery checks.
            PolicyCalls++;
            PolicyCallsByPath[path] = PolicyCallsByPath.GetValueOrDefault(path) + 1;

            // Trigger cancellation once after the first source read.
            if (Reads > 0 && !CancellationTriggered && AfterFirstReadPolicyCheck is { } cancel)
            {
                CancellationTriggered = true;
                cancel();
            }

            return PathDecision?.Invoke(path) ?? Allowed;
        }

        public Task<CodeExploreSourceText> ReadTextAsync(string path, int maximumBytes, CancellationToken cancellationToken = default)
        {
            // Model read-time policy without canceling a successfully completed primary capture.
            cancellationToken.ThrowIfCancellationRequested();

            // Reject source reads that fail the current path policy.
            if (!IsPathAllowed(path))
            {
                throw new UnauthorizedAccessException();
            }

            // Capture admitted source and update the fake read counters.
            var text = AdditionalSources.GetValueOrDefault(Path.GetFileName(path), Text);
            var bytes = Encoding.UTF8.GetByteCount(text);
            Assert.True(bytes <= maximumBytes);
            Reads++;
            ReadBytes += bytes;
            return Task.FromResult(new CodeExploreSourceText(path, text, GetDigest(text)));
        }

        private static string GetDigest(string text)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }
    }
}
