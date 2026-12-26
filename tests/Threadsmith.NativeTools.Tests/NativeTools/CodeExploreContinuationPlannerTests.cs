namespace Threadsmith.NativeTools.Tests.NativeTools;

using Threadsmith.Core;
using Threadsmith.DotNet;
using Xunit;

public sealed class CodeExploreContinuationPlannerTests
{
    private const string _digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string _otherDigest = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string _path = "src/Threadsmith.DotNet/AdvancedSemanticQueryService.cs";
    private const long _generation = 7;

    [Fact]
    public void DisjointLoggedServiceRangesKeepEvidencePriorityAndExactBounds()
    {
        // Arrange: the service ranges are far apart, and evidence priority is not source order.
        CodeExploreContinuationTarget[] targets =
        [
            Exact(13771, 13866, "Source projection."),
            Exact(845, 938, "Tool entry."),
            Exact(10, 20, "Other file.") with { Anchor = "Other.cs", FilePath = "Other.cs" },
            Exact(7585, 7849, "Discovery."),
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [], [], _generation, 8, StringComparer.Ordinal);

        // Assert: no whole-file or tail request replaces the disjoint exact requests.
        Assert.Equal(targets, result);
    }

    [Fact]
    public void OverlapAndLateBridgeUseTheFirstEvidenceTarget()
    {
        // Arrange: the last broad interval bridges two targets that arrived first.
        var preferred = Exact(70, 90, "First evidence.");
        CodeExploreContinuationTarget[] targets =
        [
            preferred,
            Exact(10, 30, "Second evidence."),
            Exact(12, 20, "Nested evidence."),
            Exact(25, 75, "Late bridge."),
            preferred with { Reason = "Duplicate range." },
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [], [], _generation, 0, StringComparer.Ordinal);

        // Assert: source sorting does not replace the reason or identity of the first evidence.
        Assert.Equal(preferred with { StartLine = 10 }, Assert.Single(result));
    }

    [Fact]
    public void NearGapsMergeOnlyWithinTheGapAndSpanLimits()
    {
        // Arrange: eight missing lines can join; nine cannot. A merged span can contain 1,000 lines.
        var near = Exact(2000, 2010, "Near gap.");
        var span = Exact(1, 500, "Span boundary.");
        CodeExploreContinuationTarget[] targets =
        [
            near,
            Exact(2019, 2030),
            Exact(2040, 2050),
            span,
            Exact(509, 1000),
            Exact(1001, 1010),
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [], [], _generation, 8, StringComparer.Ordinal);

        // Assert: the cap does not widen when a nearby third interval arrives.
        Assert.Equal(
            new[] { near with { EndLine = 2030 }, targets[2], span with { EndLine = 1000 }, targets[5] },
            result);
    }

    [Fact]
    public void LargeOverlapsRemainDisjointWithoutWideningTheRequest()
    {
        // Arrange: the union exceeds the cap, and a later nested range must not duplicate source.
        var first = Exact(1, 1000, "First interval.");
        var second = Exact(500, 1500, "Second interval.");
        CodeExploreContinuationTarget[] targets =
        [
            first,
            second,
            Exact(600, 700, "Nested interval."),
            Exact(950, 1100, "Bridge interval."),
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [], [], _generation, 8, StringComparer.Ordinal);

        // Assert: each missing line has one retry, and neither retry exceeds the merge cap.
        Assert.Equal(new[] { first, second with { StartLine = 1001 } }, result);
    }

    [Fact]
    public void SingleHugeOmissionStaysOneRecoverableTarget()
    {
        // Arrange: a weaker nested target must not split a large exact omission into line-sized retries.
        var original = Exact(1, int.MaxValue, "Original exact omission.");
        CodeExploreContinuationTarget[] targets = [original, Exact(400, 600)];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [], [], _generation, 8, StringComparer.Ordinal);

        // Assert: the exception preserves an original range; it does not widen that range.
        Assert.Equal(original, Assert.Single(result));
    }

    [Fact]
    public void LargeBridgeWithHigherPriorityKeepsCompleteDisjointCoverage()
    {
        // Arrange: the first target starts later but overlaps a lower-priority prefix.
        CodeExploreContinuationTarget[] targets =
        [
            Exact(500, 1400, "First evidence."),
            Exact(1, 600),
            Exact(550, 700),
            Exact(100, 200),
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [], [], _generation, 8, StringComparer.Ordinal);
        var ordered = result.OrderBy(target => target.StartLine).ToArray();

        // Assert: the source union is exact even when the preferred target changes inside an overlap.
        Assert.Equal(1, ordered[0].StartLine);
        Assert.Equal(1400, ordered[^1].EndLine);
        Assert.Equal(1400, ordered.Sum(target =>
            target.EndLine.GetValueOrDefault() - target.StartLine.GetValueOrDefault() + 1));
        Assert.All(ordered, target => Assert.InRange(
            target.EndLine.GetValueOrDefault() - target.StartLine.GetValueOrDefault() + 1,
            1,
            1000));
        Assert.All(ordered.Zip(ordered.Skip(1)), pair =>
            Assert.Equal(pair.First.EndLine + 1, pair.Second.StartLine));
        Assert.Equal("First evidence.", result[0].Reason);
    }

    [Fact]
    public void EmissionsAndBackReferencesSplitMissingRangesAndBlockGapMerging()
    {
        // Arrange: shown ranges overlap, arrive out of order, and include a barrier in a near gap.
        var original = Exact(1, 100) with { ExpectedFileSha256 = null, WorkspaceGeneration = null };
        CodeExploreContinuationTarget[] targets = [original, Exact(110, 120), Exact(25, 30)];
        CodeExploreEmissionRecord[] emissions =
        [
            Emission(90, 100),
            Emission(30, 45),
            Emission(25, 35),
            Emission(105, 105),
            Emission(60, 70) with { EmittedCharacters = 0 },
        ];
        CodeExploreBackReference[] references = [Reference(45, 55), Reference(1, 5)];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, emissions, references, _generation, 20, StringComparer.Ordinal);

        // Assert: only unseen lines remain. The zero-character record does not hide lines 60-70.
        Assert.Equal(
            new[] { Exact(6, 24), Exact(56, 89), targets[1] },
            result);
        Assert.All(result, target => Assert.Equal(_digest, target.ExpectedFileSha256));
        Assert.All(result, target => Assert.Equal(_generation, target.WorkspaceGeneration));
    }

    [Fact]
    public void VisibleSourceAppliesOnlyToTheMatchingDigestAndCurrentGeneration()
    {
        // Arrange: each incompatible or incomplete identity must keep its own recovery request.
        var current = Exact(1, 20);
        CodeExploreContinuationTarget[] targets =
        [
            current,
            current with { ExpectedFileSha256 = _otherDigest },
            current with { WorkspaceGeneration = _generation - 1 },
            current with { WorkspaceGeneration = null },
            current with { ExpectedFileSha256 = null, WorkspaceGeneration = _generation - 1 },
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [Emission(5, 10)], [], _generation, 8, StringComparer.Ordinal);

        // Assert: unknown and stale identities do not borrow current visibility or lose their guards.
        Assert.Equal(
            new[] { current with { EndLine = 4 }, current with { StartLine = 11 }, targets[1], targets[2], targets[3], targets[4] },
            result);
    }

    [Fact]
    public void ConflictingVisibleDigestsDoNotPinAnUnknownIdentity()
    {
        // Arrange: ambiguous visible evidence cannot establish the digest of an unverified target.
        var unknown = Exact(1, 20) with { ExpectedFileSha256 = null, WorkspaceGeneration = null };
        var known = Exact(1, 20);
        CodeExploreEmissionRecord[] emissions =
        [
            Emission(5, 10),
            Emission(12, 16) with { FileSha256 = _otherDigest },
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create([unknown, known], emissions, [], _generation, 8, StringComparer.Ordinal);

        // Assert: explicit identity still permits matching visibility, but the unknown request is unchanged.
        Assert.Equal(new[] { unknown, known with { EndLine = 4 }, known with { StartLine = 11 } }, result);
    }

    [Fact]
    public void DigestCasingAndTheSuppliedPathComparerControlCompatibility()
    {
        // Arrange: digest hex casing is equivalent; path casing follows the supplied comparer.
        var first = Exact(1, 10) with { Anchor = "Source.cs", FilePath = "Source.cs" };
        var second = Exact(8, 20) with
        {
            Anchor = "source.cs",
            FilePath = "source.cs",
            ExpectedFileSha256 = _digest.ToUpperInvariant(),
        };
        var shown = Emission(5, 15) with { FilePath = "SOURCE.CS" };

        // Act.
        var insensitive = CodeExploreContinuationPlanner.Create([first, second], [shown], [], _generation, 8, StringComparer.OrdinalIgnoreCase);
        var sensitive = CodeExploreContinuationPlanner.Create([first, second], [shown], [], _generation, 8, StringComparer.Ordinal);

        // Assert: matching paths share visibility, while distinct paths stay separate.
        Assert.Equal(new[] { first with { EndLine = 4 }, second with { StartLine = 16 } }, insensitive);
        Assert.Equal(new[] { first, second }, sensitive);
    }

    [Fact]
    public void SelectionModesAndNonPathAnchorsRemainIndependent()
    {
        // Arrange: only exact path ranges can be combined. Other modes keep their cursor semantics.
        var exact = Exact(10, 20);
        CodeExploreContinuationTarget[] targets =
        [
            exact,
            exact with { StartAtLine = true },
            exact with { StartLine = null, EndLine = null, SelectionMode = CodeExplorePathSelectionMode.WholeFile },
            exact with { EndLine = null, StartAtLine = true, SelectionMode = CodeExplorePathSelectionMode.TailWindow },
            exact with { EndLine = null, SelectionMode = CodeExplorePathSelectionMode.SingleLine },
            exact with { EndLine = null, SelectionMode = CodeExplorePathSelectionMode.ContainingDeclaration },
            exact with { EndLine = null, SelectionMode = CodeExplorePathSelectionMode.Auto },
            exact with { SelectionMode = null },
            exact with { Kind = CodeExploreAnchorKind.SymbolId, Anchor = "M:Example.Execute" },
        ];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets.Concat([exact]), [], [], _generation, 8, StringComparer.Ordinal);

        // Assert: broad modes neither absorb exact omissions nor become widened source requests.
        Assert.Equal(targets, result);
    }

    [Fact]
    public void VisibleEndAtMaximumLineDoesNotOverflowOrCreateAnotherRetry()
    {
        // Arrange: the inclusive upper line needs a long end sentinel during interval subtraction.
        var target = Exact(int.MaxValue - 3, int.MaxValue);
        CodeExploreEmissionRecord[] emissions = [Emission(int.MaxValue - 1, int.MaxValue)];

        // Act.
        var result = CodeExploreContinuationPlanner.Create([target], emissions, [], _generation, 8, StringComparer.Ordinal);

        // Assert.
        Assert.Equal(target with { EndLine = int.MaxValue - 2 }, Assert.Single(result));
    }

    [Fact]
    public void DisjointExactOmissionsStayRecoverableBeyondTheDisplayLimit()
    {
        // Arrange: the planner must not discard exact recovery targets to enforce a display-only limit.
        var targets = Enumerable.Range(0, 32)
            .Select(index => Exact((index * 10000) + 1, (index * 10000) + 2))
            .ToArray();

        // Act.
        var result = CodeExploreContinuationPlanner.Create(targets, [], [], _generation, 8, StringComparer.Ordinal);

        // Assert: result growth follows input intervals, not the number of missing source lines.
        Assert.Equal(targets, result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NegativeMergeGapIsRejectedAtOptionResolution(bool enforceOperationalLimits)
    {
        // Arrange: option validation must run before the service uses the planner.
        var options = new CodeExploreOptions
        {
            EnforceOperationalLimits = enforceOperationalLimits,
            ContinuationMergeGapLines = -1,
        };

        // Act and assert: disabling caps must not bypass validation of this policy value.
        var error = Assert.Throws<ArgumentOutOfRangeException>(options.Resolve);
        Assert.Equal(nameof(CodeExploreOptions.ContinuationMergeGapLines), error.ParamName);
    }

    [Fact]
    public void ZeroMergeGapStaysAdjacentOnlyWhenOperationalLimitsAreDisabled()
    {
        // Arrange: zero is a gap policy, not the unbounded sentinel used for operational caps.
        var options = new CodeExploreOptions
        {
            EnforceOperationalLimits = false,
            ContinuationMergeGapLines = 0,
        }.Resolve();
        var preferred = Exact(10, 20, "First evidence.");
        CodeExploreContinuationTarget[] targets = [preferred, Exact(21, 30), Exact(32, 40)];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(
            targets, [], [], _generation, options.ContinuationMergeGapLines, StringComparer.Ordinal);

        // Assert: adjacent omissions join, but one unseen gap line keeps requests separate.
        Assert.Equal(new[] { preferred with { EndLine = 30 }, targets[2] }, result);
    }

    [Fact]
    public void ResolvedDefaultGapJoinsNearbyRangesButNotVisibleSource()
    {
        // Arrange: use the same resolved option as production, not a copied test-only policy.
        var options = new CodeExploreOptions().Resolve();
        var first = Exact(1, 10, "First evidence.");
        var nextStart = first.EndLine.GetValueOrDefault() + options.ContinuationMergeGapLines + 1;
        var second = Exact(nextStart, nextStart + 10);
        CodeExploreContinuationTarget[] targets = [first, second];

        // Act: a shown line in the same gap must block the otherwise valid nearby union.
        var unseen = CodeExploreContinuationPlanner.Create(
            targets, [], [], _generation, options.ContinuationMergeGapLines, StringComparer.Ordinal);
        var visible = CodeExploreContinuationPlanner.Create(
            targets, [Emission(11, 11)], [], _generation, options.ContinuationMergeGapLines, StringComparer.Ordinal);

        // Assert: a nearby union can add unseen gap lines, but never shown lines.
        Assert.Equal(first with { EndLine = second.EndLine }, Assert.Single(unseen));
        Assert.Equal(targets, visible);
    }

    [Fact]
    public void LargeConfiguredGapCannotTurnDistantOmissionsIntoABroadRetry()
    {
        // Arrange: an administrative gap setting must not remove the fixed union span bound.
        var options = new CodeExploreOptions { ContinuationMergeGapLines = int.MaxValue }.Resolve();
        CodeExploreContinuationTarget[] targets = [Exact(1, 10), Exact(10000, 10010)];

        // Act.
        var result = CodeExploreContinuationPlanner.Create(
            targets, [], [], _generation, options.ContinuationMergeGapLines, StringComparer.Ordinal);

        // Assert: both exact recovery requests keep their original bounds and evidence order.
        Assert.Equal(targets, result);
    }

    private static CodeExploreContinuationTarget Exact(int startLine, int endLine, string reason = "Omitted source.")
    {
        // Create an exact retry with the shared path and snapshot identity.
        return new CodeExploreContinuationTarget(
            CodeExploreAnchorKind.Path,
            _path,
            _path,
            startLine,
            endLine,
            false,
            CodeExplorePathSelectionMode.ExactLineRange,
            _digest,
            _generation,
            reason);
    }

    private static CodeExploreEmissionRecord Emission(int startLine, int endLine)
    {
        return new CodeExploreEmissionRecord(_path, new SourceRange(startLine, 1, endLine, 1), _digest, null, 100);
    }

    private static CodeExploreBackReference Reference(int startLine, int endLine)
    {
        return new CodeExploreBackReference("holder", "call", _path, new SourceRange(startLine, 1, endLine, 1), _digest, null, [], "Visible source.");
    }
}
