namespace Threadsmith.NativeTools.Tests.NativeTools;

using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

public sealed class CodeExploreMarkdownEvidenceTests
{
    [Fact]
    public void NormalMarkdownUsesSourceInsteadOfSelectionMetadata()
    {
        // Arrange: selection metadata must not displace a small source block.
        var identity = new SemanticSymbolIdentity("M:Example.Run", "Example.Run(" + new string('x', 3000) + ")", "Method");
        var section = CreateSourceSection("Example.cs", 10, 11, ["10: public void Run()", "11: { }"]) with
        {
            SemanticIdentities = [identity],
            SelectionReason = "section selection explanation",
        };
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [section],
            BlastRadius = null,
            AssociatedArtifacts = [],
            CandidateSummaries = [new CodeExploreCandidateSummary(identity, null, section.FilePath, default, default, 1, true, "candidate selection explanation", null)],
            BackReferences = [new CodeExploreBackReference("holder", "prior-call", "Known.cs", new SourceRange(2, 1, 4, 1), new string('a', 64), null, [], "unchanged source already visible")],
        };

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result, "entry point", 1200, out var truncated);

        // Assert: the normal path keeps the source and the prior-source reference.
        Assert.False(truncated);
        Assert.Contains("**Source Code**", markdown, StringComparison.Ordinal);
        Assert.Contains("**`Example.cs`:L10-L11**", markdown, StringComparison.Ordinal);
        Assert.Single(markdown.ReplaceLineEndings("\n").Split('\n'), line => line == "10: public void Run()");
        Assert.DoesNotContain(identity.DisplayName, markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("selection explanation", markdown, StringComparison.Ordinal);
        Assert.Contains("`Known.cs`", markdown, StringComparison.Ordinal);
        Assert.Contains("`prior-call`", markdown, StringComparison.Ordinal);
        Assert.True(markdown.IndexOf("10: public void Run()", StringComparison.Ordinal) < markdown.IndexOf("`Known.cs`", StringComparison.Ordinal));
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 1200);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void EmptyDeclarationsUseCompactLocationsAndKeepExactRecovery()
    {
        // Arrange: no source was emitted, but location, coverage, and recovery evidence remain.
        var omitted = CreateSourceSection("Omitted.cs", 10, 80, [], CodeExploreSourceCompleteness.Omitted);
        var drifted = CreateSourceSection("Drifted.cs", 90, 92, [], CodeExploreSourceCompleteness.Drifted);
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [omitted, drifted],
            BlastRadius = null,
            AssociatedArtifacts = [],
            Coverage = new CodeExploreCoverage(true, false, false, false, ["Partial project coverage."]),
            ContinuationTargets = [new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, omitted.FilePath, omitted.FilePath, 10, 80, false, CodeExplorePathSelectionMode.ExactLineRange, omitted.Source.FileSha256, 1, "long selection and retry explanation")],
        };

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result);

        // Assert: an omitted location must never be reported as a shown source range.
        Assert.Contains("**Not shown**", markdown, StringComparison.Ordinal);
        Assert.Contains("- `Omitted.cs`:L10-L80 — Omitted.", markdown, StringComparison.Ordinal);
        Assert.Contains("- `Drifted.cs`:L90-L92 — Drifted.", markdown, StringComparison.Ordinal);
        Assert.Contains("Partial project coverage.", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**Source Code**", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("```", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("shown range", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("No source text was emitted", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("long selection and retry explanation", markdown, StringComparison.Ordinal);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(ExtractCursor(markdown), new CodeExploreLimits(), 1, out var request));
        var anchor = Assert.Single(request!.PathAnchors);
        Assert.Equal(omitted.FilePath, anchor.Path);
        Assert.Equal(10, anchor.Line);
        Assert.Equal(80, anchor.EndLine);
        Assert.Equal(CodeExplorePathSelectionMode.ExactLineRange, anchor.SelectionMode);
        Assert.Equal(omitted.Source.FileSha256, anchor.ExpectedFileSha256);
        Assert.Equal(1, anchor.ExpectedWorkspaceGeneration);
    }

    [Fact]
    public void OmittedLocationLimitKeepsCoverageAndCountsHiddenDeclarations()
    {
        // Arrange: existing coverage notes keep priority within the shared display limit.
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [
                CreateSourceSection("First.cs", 1, 3, [], CodeExploreSourceCompleteness.Omitted),
                CreateSourceSection("Second.cs", 4, 6, [], CodeExploreSourceCompleteness.Omitted),
            ],
            BlastRadius = null,
            AssociatedArtifacts = [],
            Coverage = new CodeExploreCoverage(true, false, false, false, ["Partial project coverage."]),
        };
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts(), new CodeExploreOptions { MarkdownMaximumOmissions = 2 });

        // Act.
        var markdown = renderer.Render(result);

        // Assert.
        Assert.Contains("Partial project coverage.", markdown, StringComparison.Ordinal);
        Assert.Contains("- `First.cs`:L1-L3 — Omitted.", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("`Second.cs`", markdown, StringComparison.Ordinal);
        Assert.Contains("1 omission not shown.", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**Source Code**", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void LocatedDriftReasonKeepsCoveragePriorityWithinDisplayCap()
    {
        // Arrange: the first coverage warning belongs to a later empty source section.
        const string reason = "Source changed during projection; no stale source was returned.";
        var drifted = CreateSourceSection("Drifted.cs", 10, 20, [], CodeExploreSourceCompleteness.Drifted);
        drifted = drifted with { Source = drifted.Source with { OmittedRanges = [reason] } };
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [CreateSourceSection("Other.cs", 1, 3, [], CodeExploreSourceCompleteness.Omitted), drifted],
            BlastRadius = null,
            AssociatedArtifacts = [],
            Coverage = new CodeExploreCoverage(true, false, false, false, [reason, "Partial project coverage."]),
        };
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts(), new CodeExploreOptions { MarkdownMaximumOmissions = 1 });

        // Act.
        var markdown = renderer.Render(result);

        // Assert: moving a warning into a located row must not lower its priority.
        Assert.Contains("`Drifted.cs`:L10-L20 — Drifted.", markdown, StringComparison.Ordinal);
        Assert.Contains(reason, markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("`Other.cs`", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Partial project coverage.", markdown, StringComparison.Ordinal);
        Assert.Contains("2 omissions not shown.", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void OmittedDeclarationsKeepLocatedReasonsOnceWithinLimit()
    {
        // Arrange: shared reasons occur in both source metadata and coverage metadata.
        const string reason = "Source omitted because the source-character budget was exhausted.";
        var first = CreateSourceSection("First.cs", 10, 12, [], CodeExploreSourceCompleteness.Omitted) with
        {
            SemanticIdentities = [new SemanticSymbolIdentity("M:Example.First", "Example.First()", "Method")],
        };
        first = first with { Source = first.Source with { OmittedRanges = [reason] } };
        var second = first with { FilePath = "Second.cs", SemanticIdentities = [] };
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [first, second],
            BlastRadius = null,
            AssociatedArtifacts = [],
            Omissions = [reason],
            Coverage = new CodeExploreCoverage(true, false, false, false, ["Partial project coverage.", reason]),
        };
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts(), new CodeExploreOptions { MarkdownMaximumOmissions = 3 });

        // Act.
        var markdown = renderer.Render(result);

        // Assert: the location and label share one row with the reason, not another omission slot.
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var located = Assert.Single(lines, line => line.Contains(reason, StringComparison.Ordinal));
        Assert.Contains("`First.cs`:L10-L12", located, StringComparison.Ordinal);
        Assert.Contains("`Example.First()`", located, StringComparison.Ordinal);
        Assert.Contains("`Second.cs`:L10-L12", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("omission not shown", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**Source Code**", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void CompactContinuationsKeepDisjointRangesInProducerPriorityOrder()
    {
        // Arrange: evidence priority differs from source line order in the same file.
        var target = new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, "Example.cs", "Example.cs", 80, 90, false, CodeExplorePathSelectionMode.ExactLineRange, new string('b', 64), 1, "retry explanation");
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            BlastRadius = null,
            AssociatedArtifacts = [],
            ContinuationTargets = [target, target with { StartLine = 10, EndLine = 20 }],
        };
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts(), new CodeExploreOptions { MarkdownMaximumContinuationCursors = 2 });

        // Act.
        var markdown = renderer.Render(result);
        var cursors = markdown.Split('\n')
            .Where(line => line.Contains(CodeExploreContinuationCursor.Prefix, StringComparison.Ordinal))
            .Select(ExtractCursor).ToArray();

        // Assert: each compact cursor replays only its original missing interval.
        Assert.Equal(2, cursors.Length);

        // Check each cursor against its original missing range.
        for (var index = 0; index < cursors.Length; index++)
        {
            Assert.True(CodeExploreContinuationCursor.TryCreateRequest(cursors[index], new CodeExploreLimits(), 1, out var request));
            var anchor = Assert.Single(request!.PathAnchors);
            Assert.Equal("Example.cs", anchor.Path);
            Assert.Equal(index == 0 ? 80 : 10, anchor.Line);
            Assert.Equal(index == 0 ? 90 : 20, anchor.EndLine);
            Assert.Equal(CodeExplorePathSelectionMode.ExactLineRange, anchor.SelectionMode);
            Assert.Equal(target.ExpectedFileSha256, anchor.ExpectedFileSha256);
            Assert.Equal(1, anchor.ExpectedWorkspaceGeneration);
        }

        Assert.DoesNotContain("retry explanation", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownFitKeepsDistinctReplayModesAndGenerations()
    {
        // Arrange: display recovery and producer recovery use the same path, range, and digest.
        var section = CreateSourceSection("Example.cs", 20, 20, ["20: " + new string('z', 4000)]);
        var target = new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, section.FilePath, section.FilePath, 20, 20, false, CodeExplorePathSelectionMode.ExactLineRange, section.Source.FileSha256, 2, "producer retry");
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [section],
            BlastRadius = null,
            AssociatedArtifacts = [],
            ContinuationTargets = [target, target with { WorkspaceGeneration = 1, SelectionMode = CodeExplorePathSelectionMode.TailWindow, StartAtLine = true }],
        };

        // Act: removing the source adds a third target for the current generation.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result, null, 2400, out var truncated);
        var requests = markdown.Split('\n')
            .Where(line => line.Contains(CodeExploreContinuationCursor.Prefix, StringComparison.Ordinal))
            .Select(line =>
            {
                Assert.True(CodeExploreContinuationCursor.TryCreateRequest(ExtractCursor(line), new CodeExploreLimits(), 1, out var request));
                return Assert.Single(request!.PathAnchors);
            }).ToArray();

        // Assert: no replay mode or generation is silently replaced by display recovery.
        Assert.True(truncated);
        Assert.Equal(3, requests.Length);
        Assert.Contains(requests, anchor => anchor.ExpectedWorkspaceGeneration == 1 && anchor.SelectionMode == CodeExplorePathSelectionMode.ExactLineRange && !anchor.StartAtLine);
        Assert.Contains(requests, anchor => anchor.ExpectedWorkspaceGeneration == 2 && anchor.SelectionMode == CodeExplorePathSelectionMode.ExactLineRange);
        Assert.Contains(requests, anchor => anchor.ExpectedWorkspaceGeneration == 1 && anchor.SelectionMode == CodeExplorePathSelectionMode.TailWindow && anchor.StartAtLine);
        Assert.All(requests, anchor =>
        {
            Assert.Equal(20, anchor.Line);
            Assert.Equal(20, anchor.EndLine);
            Assert.Equal(section.Source.FileSha256, anchor.ExpectedFileSha256);
        });
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 2400);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void CompactUnreplayableSourceKeepsBoundedRecoveryReason()
    {
        // Arrange: the configured cursor cap cannot admit a replay cursor.
        const string reason = "Reload source after drift.";
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            BlastRadius = null,
            AssociatedArtifacts = [],
            ContinuationTargets = [new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, "Example.cs", "Example.cs", 10, 20, false, CodeExplorePathSelectionMode.ExactLineRange, new string('b', 64), 1, reason + new string('x', 100))],
        };
        var renderer = new CodeExploreMarkdownRenderer(new MemoryPrompts(), new CodeExploreOptions
        {
            MaximumCursorCharacters = 1,
            MarkdownMaximumRequiredContinuationReasonCharacters = 40,
        });

        // Act.
        var markdown = renderer.Render(result);

        // Assert: compact output must not hide the only usable recovery guidance.
        Assert.Contains(reason, markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 100), markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(CodeExploreContinuationCursor.Prefix, markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PartialSourceKeepsItsShownRangeAndClassificationOnlyForEmittedLines()
    {
        // Arrange: one partial generated section has lines; the other section has none.
        var partial = CreateSourceSection("Generated.cs", 4, 5, ["4: void Run()", "5: { }"], CodeExploreSourceCompleteness.Partial);
        partial = partial with
        {
            IsGenerated = true,
            IsLinked = true,
            Source = partial.Source with { OmittedRanges = ["L6-L12 omitted by source bound."] },
        };
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [CreateSourceSection("Empty.cs", 20, 40, [], CodeExploreSourceCompleteness.Omitted), partial],
            BlastRadius = null,
            AssociatedArtifacts = [],
        };

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result);

        // Assert.
        Assert.Contains("shown range L4-L5", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("shown range L20-L40", markdown, StringComparison.Ordinal);
        Assert.Contains("generated, linked", markdown, StringComparison.Ordinal);
        Assert.Contains("L6-L12 omitted by source bound.", markdown, StringComparison.Ordinal);
        Assert.Single(markdown.Split('\n'), line => line.StartsWith("```csharp", StringComparison.Ordinal));
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void DisjointRecoveryListCannotDisplaceUsefulSource()
    {
        // Arrange: all pointers together are too large, but the first replay and source fit.
        var target = new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, "Example.cs", "Example.cs", 10, 11, true, CodeExplorePathSelectionMode.ExactLineRange, new string('a', 64), 1, "retry");
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [CreateSourceSection("Worker.cs", 1, 1, ["1: void Run() => Execute();"])],
            BlastRadius = null,
            AssociatedArtifacts = [],
            ContinuationTargets = Enumerable.Range(1, 30)
                .Select(index => target with { StartLine = index * 10, EndLine = (index * 10) + 1 })
                .ToArray(),
        };

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result, null, 950, out var truncated);

        // Assert: replay stays exact, ranked and bounded even when further targets are hidden.
        Assert.True(truncated);
        Assert.Contains("1: void Run() => Execute();", markdown, StringComparison.Ordinal);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(ExtractCursor(markdown), new CodeExploreLimits(), 1, out var request));
        var anchor = Assert.Single(request!.PathAnchors);
        Assert.Equal(10, anchor.Line);
        Assert.Equal(11, anchor.EndLine);
        Assert.Contains("OMITTED", markdown, StringComparison.Ordinal);
        Assert.InRange(Encoding.UTF8.GetByteCount(markdown), 1, 950);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void MarkdownFitRecoveryExcludesRetainedSourceInTheSameFile()
    {
        // Arrange: an oversized source section overlaps the small retained section.
        var retained = CreateSourceSection("Example.cs", 20, 24, ["20: void Run()", "21: {", "22: Work();", "23: Done();", "24: }"]);
        var removed = CreateSourceSection("Example.cs", 10, 40, ["10: " + new string('z', 6000)]);
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [retained, removed],
            BlastRadius = null,
            AssociatedArtifacts = [],
        };

        // Act: source fitting must reuse the structured final-fit policy.
        const int maximumBytes = 1800;
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result, null, maximumBytes, out var truncated);
        var anchors = markdown.Split('\n')
            .Where(line => line.Contains(CodeExploreContinuationCursor.Prefix, StringComparison.Ordinal))
            .Select(line =>
            {
                Assert.True(CodeExploreContinuationCursor.TryCreateRequest(ExtractCursor(line), new CodeExploreLimits(), 1, out var request));
                return Assert.Single(request!.PathAnchors);
            }).ToArray();

        // Assert: neither exact replay interval includes the retained L20-L24 source.
        Assert.True(truncated);
        Assert.Contains("22: Work();", markdown, StringComparison.Ordinal);
        Assert.Equal(new (int?, int?)[] { (10, 19), (25, 40) }, anchors.Select(anchor => (anchor.Line, anchor.EndLine)));
        Assert.All(anchors, anchor =>
        {
            Assert.Equal("Example.cs", anchor.Path);
            Assert.Equal(CodeExplorePathSelectionMode.ExactLineRange, anchor.SelectionMode);
            Assert.Equal(removed.Source.FileSha256, anchor.ExpectedFileSha256);
            Assert.Equal(1, anchor.ExpectedWorkspaceGeneration);
        });
        Assert.InRange(Encoding.UTF8.GetByteCount(markdown), 1, maximumBytes);
        AssertBalancedFences(markdown);
    }

    [Fact]
    public void MarkdownBoundKeepsSourcePrefixAndExactReplayForRemovedSource()
    {
        // Arrange: the second source section cannot fit, but its exact recovery cursor can fit.
        var removed = CreateSourceSection("Second.cs", 20, 20, ["20: " + new string('z', 4000)]);
        var result = CreateResult(CodeExploreMode.Auto) with
        {
            FileSections = [
                CreateSourceSection("First.cs", 1, 1, ["1: void First() { }"]),
                removed,
                CreateSourceSection("Drifted.cs", 30, 40, [], CodeExploreSourceCompleteness.Drifted),
            ],
            BlastRadius = null,
            AssociatedArtifacts = [],
        };

        // Act.
        var markdown = new CodeExploreMarkdownRenderer(new MemoryPrompts()).Render(result, "bounded source", 1000, out var truncated);

        // Assert: the display fit must not replace exact recovery with a broad query.
        Assert.True(truncated);
        Assert.Contains("1: void First() { }", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(removed.Source.NumberedLines[0], markdown, StringComparison.Ordinal);
        Assert.Contains("OMITTED", markdown, StringComparison.Ordinal);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(ExtractCursor(markdown), new CodeExploreLimits(), 1, out var request));
        var anchor = Assert.Single(request!.PathAnchors);
        Assert.Equal("Second.cs", anchor.Path);
        Assert.Equal(20, anchor.Line);
        Assert.Equal(20, anchor.EndLine);
        Assert.Equal(CodeExplorePathSelectionMode.ExactLineRange, anchor.SelectionMode);
        Assert.Equal(removed.Source.FileSha256, anchor.ExpectedFileSha256);
        Assert.Equal(1, anchor.ExpectedWorkspaceGeneration);
        Assert.Single(markdown.Split('\n'), line => line.Contains(CodeExploreContinuationCursor.Prefix, StringComparison.Ordinal));
        Assert.DoesNotContain("`Drifted.cs`", markdown, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 1000);
        AssertBalancedFences(markdown);
    }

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

        // Check the retained relationship count for impact mode.
        if (mode == CodeExploreMode.Impact)
        {
            Assert.Contains("shown 1/0/0/0", markdown, StringComparison.Ordinal);
        }

        // Require artifact source text in automatic mode.
        if (mode == CodeExploreMode.Auto)
        {
            Assert.Contains("1: artifact evidence", markdown, StringComparison.Ordinal);
        }

        // Exclude artifact source text in other modes.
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

        // Make the requested artifact exceed the output limit.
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

        // Make the requested relationship exceed the output limit.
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

        // Check the artifact identity retained by the recovery cursor.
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

    private static CodeExploreFileSection CreateSourceSection(
        string path,
        int startLine,
        int endLine,
        IReadOnlyList<string> lines,
        CodeExploreSourceCompleteness completeness = CodeExploreSourceCompleteness.Complete)
    {
        // Preserve the supplied line range and completeness in one source section.
        return new CodeExploreFileSection(
            path,
            "Example",
            "net11.0",
            [],
            new CodeExploreSourceRange(new SourceRange(startLine, 1, endLine, 1), lines, new string('b', 64), null, completeness, [], null),
            false,
            false,
            "primary source");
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

        // Add oversized primary source only when the test needs output fitting.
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

        // Include proven flow evidence only for flow requests.
        var flow = mode == CodeExploreMode.Flow
            ? new CodeExploreFlow(
                [],
                [],
                [new CodeExploreFlowEdge(0, "M:Example.From", "M:Example.To", default, null, false, false, default, "flow proof")],
                [],
                [],
                new SemanticTraversalSummary(2, 1, true, false, false, false, false, []))
            : null;

        // Combine source and optional evidence with host-selected intent.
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
        // Locate the first cursor and require its presence.
        var start = markdown.IndexOf(CodeExploreContinuationCursor.Prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, markdown);

        // Read the complete cursor without Markdown delimiters.
        var end = start;

        // Stop at the first space or Markdown delimiter.
        while (end < markdown.Length && !char.IsWhiteSpace(markdown[end]) && markdown[end] != '`')
        {
            end++;
        }

        return markdown[start..end];
    }

    private static void AssertBalancedFences(string markdown)
    {
        // Track opening and closing fences across the rendered lines.
        string? open = null;

        // Inspect each rendered line for a fence boundary.
        foreach (var line in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var count = line.TakeWhile(character => character == '`').Count();

            // Update fence state only for a valid fence marker.
            if (count >= 3)
            {
                var fence = new string('`', count);
                open = open is null ? fence : line == open ? null : open;
            }
        }

        // Require the final source block to be closed.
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
            // Supply the compact prompt text used by these renderer tests.
            return promptFileName switch
            {
                PromptFileNames.ToolCodeExploreResultHeader => HeaderPrefix + "Explore {{DisplayQuery}}\n\nFound {{SymbolCount}} symbol{{SymbolPluralSuffix}} across {{FileCount}} file{{FilePluralSuffix}}.",
                PromptFileNames.ToolCodeExploreModelBudgetOmission => "OMITTED",
                PromptFileNames.ToolCodeExploreSourceSection => "**Source Code**\n\n{{Items}}",
                PromptFileNames.ToolCodeExploreSourcePartial => "Partial source: {{Completeness}}; shown range {{SourceRange}}.",
                PromptFileNames.ToolCodeExploreSourceEmpty => "No source text was emitted for this section.",
                PromptFileNames.ToolCodeExploreOmissionsSection => "**Not shown**\n\n{{Items}}",
                PromptFileNames.ToolCodeExploreHiddenOmissions => "{{Count}} omission{{PluralSuffix}} not shown.",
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
