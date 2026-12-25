namespace Threadsmith.NativeTools.Tests.NativeTools;

using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

public sealed class CodeExploreMarkdownEvidenceTests
{
    [Fact]
    public void ShownRowsUseFinalSelectionAndDistinctEvaluatedCounts()
    {
        // Arrange: one caller has two anchor relationships, but only one row can be shown.
        var result = CreateResult(CodeExploreMode.Impact);
        var caller = result.BlastRadius!.Items[0];
        result = result with
        {
            BlastRadius = result.BlastRadius with
            {
                Items = [caller, caller with { AnchorSymbolId = "M:Example.Second" }],
                ReturnedCallers = 99,
                TotalCallers = 2,
                UniqueCallers = 1,
                UniqueImplementations = 0,
            },
        };
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts(), new CodeExploreOptions
        {
            MarkdownMaximumImpactItems = 1,
        });

        // Act.
        var markdown = renderer.Render(result);

        // Assert.
        Assert.Contains("scope 1 (distinct symbols)", markdown, StringComparison.Ordinal);
        Assert.Contains("shown 1/0/0/0", markdown, StringComparison.Ordinal);
        Assert.Single(markdown.Split('\n'), line => line.StartsWith("- **Caller:**", StringComparison.Ordinal));
    }

    [Fact]
    public void LegacyCountsAndIncompleteSearchKeepTheirUnits()
    {
        // Arrange.
        var result = CreateResult(CodeExploreMode.Survey);
        result = result with
        {
            BlastRadius = result.BlastRadius! with
            {
                TotalCallers = 7,
                TotalImplementations = 3,
                TotalProjects = 2,
                TotalTests = 4,
                SearchIncomplete = true,
            },
        };

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result);

        // Assert.
        Assert.Contains("scope 7 (relationships; legacy count)", markdown, StringComparison.Ordinal);
        Assert.Contains("projects 2; test projects 4; incomplete True", markdown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CodeExploreMode.Impact, true, "- **Caller:**")]
    [InlineData(CodeExploreMode.Auto, true, "artifact.json")]
    [InlineData(CodeExploreMode.Flow, true, "flow proof")]
    public void SmallBudgetKeepsHostSelectedEvidence(CodeExploreMode mode, bool artifactsRequested, string expected)
    {
        // Arrange.
        var result = CreateResult(mode, artifactsRequested, includeLargeSource: true);
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts());

        // Act.
        var markdown = renderer.Render(result, "host intent", 1000, out var truncated);

        // Assert.
        Assert.True(truncated);
        Assert.Contains(expected, markdown, StringComparison.Ordinal);
        Assert.Contains("OMITTED", markdown, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 1000);
        AssertBalancedFences(markdown);
        if (mode == CodeExploreMode.Impact)
        {
            Assert.Contains("shown 1/0/0/0", markdown, StringComparison.Ordinal);
        }

        if (mode == CodeExploreMode.Auto)
        {
            Assert.Contains("1: artifact evidence", markdown, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("1: artifact evidence", markdown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SmallFlowBudgetKeepsLaterEdgeWithoutOversizedBoundary()
    {
        // Arrange: use shipped prompts. The first edge and the boundary cannot fit.
        var result = CreateResult(CodeExploreMode.Flow);
        var edge = result.Flow!.Edges[0];
        result = result with
        {
            BlastRadius = null,
            AssociatedArtifacts = [],
            Flow = result.Flow with
            {
                Edges = [edge with { CallerSymbolId = new string('x', 3000) }, edge],
                Boundaries = [new CodeExploreFlowBoundary(default, new string('y', 3000), null, "large boundary", [])],
            },
        };
        var prompts = TestPromptLoader.Instance;

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(prompts).Render(result, null, 1000, out var truncated);

        // Assert: the whole proven edge fits with its heading and omission note.
        Assert.True(truncated);
        Assert.Contains("**Call flow**", markdown, StringComparison.Ordinal);
        Assert.Contains("`M:Example.From` → `M:Example.To`", markdown, StringComparison.Ordinal);
        Assert.Contains("flow proof", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 3000), markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('y', 3000), markdown, StringComparison.Ordinal);
        Assert.Contains(prompts.Get(PromptFileNames.ToolCodeExploreModelBudgetOmission).Trim(), markdown, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 1000);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void OversizedFlowWithoutRecoveryShowsOmission()
    {
        // Arrange: no complete requested edge or recovery cursor can fit.
        var result = CreateResult(CodeExploreMode.Flow);
        result = result with
        {
            BlastRadius = null,
            AssociatedArtifacts = [],
            Flow = result.Flow! with
            {
                Edges = [result.Flow.Edges[0] with { CallerSymbolId = new string('x', 3000) }],
            },
        };
        var prompts = TestPromptLoader.Instance;

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(prompts).Render(result, null, 1000, out var truncated);

        // Assert.
        Assert.True(truncated);
        Assert.DoesNotContain("**Call flow**", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(CodeExploreContinuationCursor.Prefix, markdown, StringComparison.Ordinal);
        Assert.Contains(prompts.Get(PromptFileNames.ToolCodeExploreModelBudgetOmission).Trim(), markdown, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 1000);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void RequestedReplayableCursorHasPriorityOverSourceAndInvalidTargets()
    {
        // Arrange: only one cursor slot is available. The requested row cannot fit.
        var result = CreateResult(CodeExploreMode.Impact);
        var item = result.BlastRadius!.Items[0];
        result = result with
        {
            AssociatedArtifacts = [],
            ContinuationTargets = [new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, "Example.cs", "Example.cs", 1, 2, false, CodeExplorePathSelectionMode.ExactLineRange, new string('a', 64), 1, "source retry")],
            BlastRadius = result.BlastRadius with
            {
                Items = [item with { Symbol = item.Symbol! with { DisplayName = new string('x', 3000) } }],
                ContinuationTargets = [new CodeExploreContinuationTarget(CodeExploreAnchorKind.SymbolId, new string('z', 3000), null, null, null, false, null, null, 1, "invalid retry")],
            },
        };
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts(), new CodeExploreOptions
        {
            MarkdownMaximumContinuationCursors = 1,
        });

        // Act.
        var markdown = renderer.Render(result, null, 900, out var truncated);
        var cursor = ExtractCursor(markdown);

        // Assert: decode the cursor to confirm its requested mode and identity.
        Assert.True(truncated);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out var request));
        Assert.Equal(CodeExploreMode.Impact, request!.Mode);
        Assert.Equal(item.AnchorSymbolId, Assert.Single(request.SymbolIds));
        Assert.Contains("OMITTED", markdown, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 900);
        AssertBalancedFences(markdown);
    }

    [Theory]
    [InlineData(CodeExploreMode.Impact, false)]
    [InlineData(CodeExploreMode.Auto, true)]
    public void OversizedRequestedItemKeepsReplayableRecovery(CodeExploreMode mode, bool artifactsRequested)
    {
        // Arrange: the requested item cannot fit, but its compact cursor can fit.
        var result = CreateResult(mode, artifactsRequested);
        if (artifactsRequested)
        {
            var artifact = result.AssociatedArtifacts![0];
            result = result with
            {
                AssociatedArtifacts = [artifact with
                {
                    Content = artifact.Content! with { NumberedLines = ["1: " + new string('x', 3000)] },
                }],
            };
        }
        else
        {
            var item = result.BlastRadius!.Items[0];
            result = result with
            {
                BlastRadius = result.BlastRadius with
                {
                    Items = [item with { Symbol = item.Symbol! with { DisplayName = new string('x', 3000) } }],
                },
            };
        }

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result, "recover", 900, out var truncated);
        var cursor = ExtractCursor(markdown);

        // Assert: use the real decoder, not only a string-prefix check.
        Assert.True(truncated);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out var request));
        Assert.NotNull(request);
        Assert.Equal(artifactsRequested ? CodeExploreMode.Auto : CodeExploreMode.Impact, request.Mode);
        if (artifactsRequested)
        {
            var anchor = Assert.Single(request.AssociatedArtifactPathAnchors);
            Assert.Equal("artifact.json", anchor.Path);
            Assert.Equal(new string('a', 64), anchor.ExpectedFileSha256);
            Assert.Equal(1, anchor.ExpectedWorkspaceGeneration);
        }

        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 900);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void BudgetTooSmallForItemAndCursorShowsOmission()
    {
        // Arrange.
        var result = CreateResult(CodeExploreMode.Impact);

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result, null, 24, out var truncated);

        // Assert.
        Assert.True(truncated);
        Assert.Contains("OMITTED", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("- **Caller:**", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(CodeExploreContinuationCursor.Prefix, markdown, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 24);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void SanitizationGrowthUsesFinalCapAndSanitizedEvidence()
    {
        // Arrange: only Markdown exceeds its smaller effective cap after sanitization.
        var prompts = new MemoryPrompts();
        var original = CreateResult(CodeExploreMode.Auto, artifactsRequested: true) with
        {
            EffectiveMaximumMarkdownBytes = 1000,
        };
        var markdown = new CodeExploreMarkdownRenderer(prompts).Render(original, "requested artifact");
        var artifact = original.AssociatedArtifacts![0];
        var grown = "1: " + string.Concat(Enumerable.Repeat("\U0001F512", 600));
        var sanitized = original with
        {
            AssociatedArtifacts = [artifact with { Content = artifact.Content! with { NumberedLines = [grown] } }],
        };
        var boundary = (IPostSanitizationToolOutputBoundary)new CodeExploreOutputFormattingTool(
            new CodeExploreTool(new UnusedService(), prompts),
            new CodeExploreOutputOptions(),
            prompts);
        var resultJson = JsonSerializer.Serialize(sanitized);
        Assert.True(Encoding.UTF8.GetByteCount(resultJson) < 20_000);

        // Act.
        var bounded = boundary.BoundSanitizedOutput(
            resultJson,
            markdown.Replace("1: artifact evidence", grown, StringComparison.Ordinal),
            CreateInvocation(),
            20_000,
            new MarkerSanitizer());

        // Assert.
        Assert.Equal(resultJson, bounded.ResultJson);
        Assert.True(bounded.WasTruncated);
        Assert.NotNull(bounded.ModelResultContent);
        Assert.Contains("requested artifact", bounded.ModelResultContent, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(bounded.ModelResultContent) <= 1000);
        Assert.DoesNotContain("1: artifact evidence", bounded.ModelResultContent, StringComparison.Ordinal);
        Assert.Contains("OMITTED", bounded.ModelResultContent, StringComparison.Ordinal);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(
            ExtractCursor(bounded.ModelResultContent),
            new CodeExploreLimits(),
            1,
            out var request));
        Assert.Equal("artifact.json", Assert.Single(request!.AssociatedArtifactPathAnchors).Path);
        AssertBalancedFences(bounded.ModelResultContent);
    }

    [Fact]
    public void JsonOnlyOverflowRedactsOverridesAndShowsOnlyRetainedImpactRows()
    {
        // Arrange: the second caller's reason is compact in Markdown but large in JSON.
        const int maximumBytes = 4_000;
        var prompts = new MemoryPrompts { HeaderPrefix = "SYNTHETIC_MARKER " };
        var sanitizer = new MarkerSanitizer();
        var result = CreateResult(CodeExploreMode.Impact);
        var impact = result.BlastRadius!;
        var removed = impact.Items[1] with
        {
            Symbol = new SemanticSymbolIdentity("M:Example.Removed", "Example.Removed", "Method"),
            Reason = new string('界', 1500),
        };
        result = result with
        {
            BlastRadius = impact with { Items = [impact.Items[0], removed], UniqueCallers = 2 },
            AssociatedArtifacts = [],
        };

        // Establish that only the structured projection needs fitting after initial redaction.
        var json = JsonSerializer.Serialize(result);
        var original = new CodeExploreMarkdownRenderer(prompts).Render(result, "impact query");
        var markdown = sanitizer.Sanitize(original);
        Assert.Contains("SYNTHETIC_MARKER", original, StringComparison.Ordinal);
        Assert.Contains("Example.Removed", markdown, StringComparison.Ordinal);
        Assert.Contains("shown 2/0/0/0", markdown, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(json) > maximumBytes);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= maximumBytes);
        var boundary = (IPostSanitizationToolOutputBoundary)new CodeExploreOutputFormattingTool(
            new CodeExploreTool(new UnusedService(), prompts),
            new CodeExploreOutputOptions(),
            prompts);

        // Act.
        var bounded = boundary.BoundSanitizedOutput(json, markdown, CreateInvocation(), maximumBytes, sanitizer);

        // Assert: the bounded DTO and model output agree, including a retry for the removed row.
        Assert.True(bounded.WasTruncated);
        var fitted = JsonSerializer.Deserialize<CodeExploreResult>(bounded.ResultJson)!;
        var retained = Assert.Single(fitted.BlastRadius!.Items);
        Assert.Equal(impact.Items[0], retained);
        var content = Assert.IsType<string>(bounded.ModelResultContent);
        Assert.Contains("[masked] Explore `impact query`", content, StringComparison.Ordinal);
        Assert.DoesNotContain("SYNTHETIC_MARKER", content, StringComparison.Ordinal);
        Assert.Contains("[section] scope 2 (distinct symbols)", content, StringComparison.Ordinal);
        Assert.Contains("shown 1/0/0/0", content, StringComparison.Ordinal);
        Assert.Contains(retained.Symbol!.DisplayName, content, StringComparison.Ordinal);
        Assert.DoesNotContain("Example.Removed", content, StringComparison.Ordinal);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(ExtractCursor(content), new CodeExploreLimits(), 1, out var request));
        Assert.Equal(CodeExploreMode.Impact, request!.Mode);
        Assert.Equal(removed.AnchorSymbolId, Assert.Single(request.SymbolIds));
        Assert.True(Encoding.UTF8.GetByteCount(content) <= maximumBytes);
        Assert.True(Encoding.UTF8.GetByteCount(bounded.ResultJson) <= maximumBytes);
    }

    [Fact]
    public void FittingSanitizedPayloadStaysUnchanged()
    {
        // Arrange.
        var prompts = new MemoryPrompts();
        var result = CreateResult(CodeExploreMode.Impact);
        var json = JsonSerializer.Serialize(result);
        var markdown = new CodeExploreMarkdownRenderer(prompts).Render(result, "unchanged");
        var boundary = (IPostSanitizationToolOutputBoundary)new CodeExploreOutputFormattingTool(
            new CodeExploreTool(new UnusedService(), prompts),
            new CodeExploreOutputOptions(),
            prompts);

        // Act.
        var bounded = boundary.BoundSanitizedOutput(json, markdown, CreateInvocation(), 20_000, new MarkerSanitizer());

        // Assert.
        Assert.Equal(json, bounded.ResultJson);
        Assert.Equal(markdown, bounded.ModelResultContent);
    }

    private static CodeExploreResult CreateResult(CodeExploreMode mode, bool artifactsRequested = false, bool includeLargeSource = false)
    {
        // Build small DTOs only. No workspace, clock, files, or database are used.
        var range = new SourceRange(1, 1, 1, 10);
        var identity = new SemanticSymbolIdentity("M:Example.Caller", "Example.Caller", "Method");
        var impact = new CodeExploreBlastRadiusItem("M:Example.Anchor", ImpactKind.Caller, identity, null, "Example", "direct call");
        var artifact = new CodeExploreAssociatedArtifact(
            "artifact.json",
            CodeExploreArtifactMediaKind.Json,
            "Example",
            "M:Example.Anchor",
            "Example.cs",
            range,
            CodeExploreArtifactRelationshipKind.ExplicitPath,
            CodeExploreArtifactEvidenceLevel.ExplicitRequest,
            [],
            new CodeExploreArtifactContent(
                range,
                ["1: artifact evidence"],
                new string('a', 64),
                null,
                CodeExploreSourceCompleteness.Complete,
                [],
                null,
                20),
            []);
        CodeExploreFileSection[] sections = includeLargeSource
            ? [new CodeExploreFileSection(
                "Example.cs",
                "Example",
                "net11.0",
                [],
                new CodeExploreSourceRange(
                    range,
                    ["1: " + new string('z', 4000)],
                    new string('b', 64),
                    null,
                    CodeExploreSourceCompleteness.Complete,
                    [],
                    null),
                false,
                false,
                "primary source")]
            : [];
        var flow = mode == CodeExploreMode.Flow
            ? new CodeExploreFlow(
                [],
                [],
                [new CodeExploreFlowEdge(0, "M:Example.From", "M:Example.To", default, null, false, false, default, "flow proof")],
                [],
                [],
                new SemanticTraversalSummary(2, 1, true, false, false, false, false, []))
            : null;

        return new CodeExploreResult(
            1,
            SemanticConfidenceLevel.None,
            [],
            sections,
            new CodeExploreCoverage(true, true, true, true, []),
            [],
            [],
            Flow: flow,
            BlastRadius: new CodeExploreBlastRadius([impact, impact with { AnchorSymbolId = "M:Example.Second" }], 2, 2, 0, 0, 0, 0, 0, 0, [], []),
            AssociatedArtifacts: [artifact])
        {
            RequestedMode = mode,
            ArtifactsRequested = artifactsRequested,
        };
    }

    private static ToolInvocationContext CreateInvocation()
    {
        return new ToolInvocationContext
        {
            RepositoryPath = "C:/in-memory-only",
            RequestedBy = "markdown-unit-tests",
        };
    }

    private static string ExtractCursor(string markdown)
    {
        var start = markdown.IndexOf(CodeExploreContinuationCursor.Prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, markdown);
        var end = start;
        while (end < markdown.Length && !char.IsWhiteSpace(markdown[end]) && markdown[end] != '`')
        {
            end++;
        }

        return markdown[start..end];
    }

    private static void AssertBalancedFences(string markdown)
    {
        string? open = null;
        foreach (var line in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var count = line.TakeWhile(character => character == '`').Count();
            if (count >= 3)
            {
                var fence = new string('`', count);
                open = open is null ? fence : line == open ? null : open;
            }
        }

        Assert.Null(open);
    }

    private sealed class MarkerSanitizer : IOutputSanitizer
    {
        public string Sanitize(string value)
        {
            var masked = value.Replace("SYNTHETIC_MARKER", "[masked]", StringComparison.Ordinal);
            return masked.Contains("[masked] Explore", StringComparison.Ordinal)
                ? masked.Replace("scope 2", "[section] scope 2", StringComparison.Ordinal)
                : masked;
        }
    }

    private sealed class MemoryPrompts : IPromptLoader
    {
        public string HeaderPrefix { get; init; } = string.Empty;

        public string Get(string promptFileName)
        {
            return promptFileName switch
            {
                PromptFileNames.ToolCodeExploreResultHeader => HeaderPrefix + "Explore {{DisplayQuery}}\n\nFound {{SymbolCount}} symbol{{SymbolPluralSuffix}} across {{FileCount}} file{{FilePluralSuffix}}.",
                PromptFileNames.ToolCodeExploreModelBudgetOmission => "OMITTED",
                PromptFileNames.ToolCodeExploreBlastRadiusDistinctCountKind => "distinct symbols",
                PromptFileNames.ToolCodeExploreBlastRadiusLegacyCountKind => "relationships; legacy count",
                PromptFileNames.ToolCodeExploreBlastRadiusSection =>
                    "scope {{TotalCallers}} ({{CallerCountKind}}); {{TotalImplementations}} ({{ImplementationCountKind}}); projects {{TotalProjects}}; test projects {{TotalTests}}; incomplete {{SearchIncomplete}}\nshown {{ReturnedCallers}}/{{ReturnedImplementations}}/{{ReturnedProjects}}/{{ReturnedTests}}\n{{ImpactItems}}",
                _ => "note " + string.Join(" ", PromptAssetCatalog.Get(promptFileName).RequiredTokens
                    .Order(StringComparer.Ordinal).Select(token => "{{" + token + "}}")),
            };
        }

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens)
        {
            return PromptAssetRenderer.RenderWithPlatformLineEndings(this, promptFileName, tokens);
        }
    }

    private sealed class UnusedService : ICodeExploreService
    {
        public Task<CodeExploreResult> QueryCodeExploreAsync(
            WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("This pure output test must not run semantic queries.");
        }
    }
}
