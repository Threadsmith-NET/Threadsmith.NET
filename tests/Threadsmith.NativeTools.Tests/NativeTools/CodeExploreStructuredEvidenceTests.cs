namespace Threadsmith.NativeTools.Tests.NativeTools;

using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

public sealed class CodeExploreStructuredEvidenceTests
{
    private static readonly IPromptLoader _prompts = new StubPromptLoader();
    private static readonly string _digest = new('a', 64);
    private static readonly SourceRange _range = new(1, 1, 1, 20);
    private static readonly SemanticSymbolIdentity _symbol = new("M:App.Worker.Run", "App.Worker.Run", "Method");
    private static readonly CodeExploreLocation _location = new("App", "net11.0", "src/Worker.cs", _range, false, false);

    [Fact]
    public void FinalFitRecoversRemovedSourceButNotEmptyOrDriftedSections()
    {
        // Arrange: the large second section and empty metadata cannot fit with the first source section.
        var retained = CreateSmallSourceSection();
        var removed = CreateSourceSection() with { FilePath = "src/Removed.cs" };
        var empty = CreateSmallSourceSection() with
        {
            FilePath = "src/Empty.cs",
            SelectionReason = new string('x', 10_000),
        };
        empty = empty with { Source = empty.Source with { NumberedLines = [], Completeness = CodeExploreSourceCompleteness.Omitted } };
        var drifted = empty with { FilePath = "src/Drifted.cs", Source = empty.Source with { Completeness = CodeExploreSourceCompleteness.Drifted } };
        var requested = CreateResult() with { FileSections = [empty, retained, removed, drifted] };

        // Act: use the production byte fitter, not a synthetic size predicate.
        const int maximumBytes = 3_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert: exact replay keeps the original digest and generation, without new stale retries.
        Assert.Equal(retained, Assert.Single(result.FileSections));
        var target = Assert.Single(result.ContinuationTargets);
        Assert.Equal(removed.FilePath, target.FilePath);
        Assert.Equal(CodeExplorePathSelectionMode.ExactLineRange, target.SelectionMode);
        Assert.Equal(removed.Source.Range.StartLine, target.StartLine);
        Assert.Equal(removed.Source.Range.EndLine, target.EndLine);
        Assert.Equal(_digest, target.ExpectedFileSha256);
        Assert.Equal(7, target.WorkspaceGeneration);
        Assert.False(result.Coverage.SourceComplete);
        Assert.False(result.Coverage.OutputComplete);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Fact]
    public void FinalFitRecoverySubtractsVisibleAndExistingExactRangesWithoutMerging()
    {
        // Arrange: overlapping removals include a retained section, a back-reference, and producer recovery.
        var removed = CreateSmallSourceSection();
        removed = removed with { Source = removed.Source with { Range = new SourceRange(10, 1, 40, 1) } };
        var overlapping = removed with { Source = removed.Source with { Range = new SourceRange(15, 1, 50, 1) } };
        var retained = removed with { Source = removed.Source with { Range = new SourceRange(20, 1, 24, 1) } };
        var existing = new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, removed.FilePath, removed.FilePath, 37, 45, false, CodeExplorePathSelectionMode.ExactLineRange, _digest, 7, "Producer recovery.");
        var result = CreateResult() with
        {
            ContinuationTargets = [existing],
            BackReferences = [new CodeExploreBackReference("holder", "call", removed.FilePath, new SourceRange(30, 1, 34, 1), _digest, null, [], "Visible source.")],
            Emissions = [new CodeExploreEmissionRecord(removed.FilePath, removed.Source.Range, _digest, null, 100)],
        };

        // Act: removed emission records must not be used as proof of delivered source.
        var targets = CodeExploreTool.AddTrimmedSectionContinuations(result, [retained], [removed, overlapping], "Final fit.");

        // Assert: evidence order is stable, no interval crosses visible source, and no range is repeated.
        Assert.Equal(new (int?, int?)[] { (10, 19), (25, 29), (35, 36), (46, 50), (37, 45) }, targets.Select(target => (target.StartLine, target.EndLine)));
        Assert.Equal(existing, targets[^1]);
        Assert.All(targets, target =>
        {
            Assert.Equal(CodeExplorePathSelectionMode.ExactLineRange, target.SelectionMode);
            Assert.False(target.StartAtLine);
            Assert.Equal(_digest, target.ExpectedFileSha256);
            Assert.Equal(7, target.WorkspaceGeneration);
        });
        Assert.Equal(new SourceRange(10, 1, 40, 1), removed.Source.Range);
    }

    [Fact]
    public void FinalFitRecoveryKeepsDifferentReplayIdentitiesAndDoesNotTrustOtherBytes()
    {
        // Arrange: mode, start behavior, digest, generation, and path are independent replay fences.
        var removed = CreateSmallSourceSection();
        removed = removed with { Source = removed.Source with { Range = new SourceRange(10, 1, 20, 1) } };
        var target = new CodeExploreContinuationTarget(CodeExploreAnchorKind.Path, removed.FilePath, removed.FilePath, 10, 20, false, CodeExplorePathSelectionMode.ExactLineRange, _digest, 7, "Producer recovery.");
        CodeExploreContinuationTarget[] distinct =
        [
            target with { SelectionMode = CodeExplorePathSelectionMode.TailWindow, StartAtLine = true },
            target with { StartAtLine = true },
            target with { ExpectedFileSha256 = new string('b', 64) },
            target with { WorkspaceGeneration = 6 },
            target with { Anchor = "src/Other.cs", FilePath = "src/Other.cs" },
        ];
        var otherBytes = removed with { Source = removed.Source with { FileSha256 = new string('b', 64) } };
        var result = CreateResult() with { ContinuationTargets = [.. distinct, distinct[0] with { Reason = "Same replay." }] };

        // Act.
        var targets = CodeExploreTool.AddTrimmedSectionContinuations(result, [otherBytes], [removed], "Final fit.");

        // Assert: only the reason-only duplicate is removed; different snapshots do not suppress new recovery.
        Assert.Equal(distinct.Length + 1, targets.Count);
        Assert.Equal(target with { Reason = "Final fit." }, targets[0]);
        Assert.Equal(distinct, targets.Skip(1));
        Assert.All(targets, replay =>
        {
            var cursor = CodeExploreContinuationCursor.CreateSource(replay);
            Assert.NotNull(cursor);
            Assert.True(CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out var request));
            var anchor = Assert.Single(request!.PathAnchors);
            Assert.Equal(replay.SelectionMode, anchor.SelectionMode);
            Assert.Equal(replay.StartAtLine, anchor.StartAtLine);
            Assert.Equal(replay.ExpectedFileSha256, anchor.ExpectedFileSha256);
            Assert.Equal(replay.WorkspaceGeneration, anchor.ExpectedWorkspaceGeneration);
        });
    }

    [Fact]
    public void FinalFitRecoveryKeepsDistantRangesAndMaximumLineWithoutOverflow()
    {
        // Arrange: one removed range reaches the last representable line; its last line remains visible.
        var first = CreateSmallSourceSection();
        var last = first with { Source = first.Source with { Range = new SourceRange(int.MaxValue - 2, 1, int.MaxValue, 1) } };
        var result = CreateResult() with
        {
            BackReferences = [new CodeExploreBackReference("holder", "call", last.FilePath, new SourceRange(int.MaxValue, 1, int.MaxValue, 1), _digest, null, [], "Visible final line.")],
        };

        // Act.
        var targets = CodeExploreTool.AddTrimmedSectionContinuations(result, [], [first, last], "Final fit.");

        // Assert: distant ranges do not become a whole-file or broad exact retry.
        Assert.Equal(new (int?, int?)[] { (1, 1), (int.MaxValue - 2, int.MaxValue - 1) }, targets.Select(target => (target.StartLine, target.EndLine)));
    }

    [Theory]
    [InlineData(CodeExploreMode.Impact, CodeExploreMode.Flow)]
    [InlineData(CodeExploreMode.Flow, CodeExploreMode.Impact)]
    [InlineData(CodeExploreMode.Survey, CodeExploreMode.Auto)]
    public void ExplicitModeSurvivesMissingOrLowerPriorityServiceIntent(CodeExploreMode requestedMode, CodeExploreMode serviceMode)
    {
        // Arrange: the service can omit intent or supply a different inferred intent.
        var serviceResult = CreateResult() with { RequestedMode = serviceMode, ArtifactsRequested = true };
        var request = new CodeExploreRequest { Query = "Worker", Mode = requestedMode };

        // Act.
        var result = CodeExploreTool.RetainRequestedIntent(serviceResult, request);
        var legacyResult = CodeExploreTool.RetainRequestedIntent(CreateResult(), request);

        // Assert: explicit host intent takes priority without removing the artifact flag.
        Assert.Equal(requestedMode, result.RequestedMode);
        Assert.Equal(requestedMode, legacyResult.RequestedMode);
        Assert.True(result.ArtifactsRequested);
        Assert.Equal(serviceMode, serviceResult.RequestedMode);
    }

    [Fact]
    public void ArtifactControlsSurviveServiceResultWithoutIntent()
    {
        // Arrange.
        var serviceResult = CreateResult();
        var enabledRequest = new CodeExploreRequest
        {
            Query = "Worker",
            AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Enabled,
        };
        var anchoredRequest = new CodeExploreRequest
        {
            Query = "Worker",
            AssociatedArtifactPathAnchors = [new CodeExploreArtifactPathAnchor { Path = "Prompts/Worker.prompt" }],
        };

        // Act.
        var enabled = CodeExploreTool.RetainRequestedIntent(serviceResult, enabledRequest);
        var anchored = CodeExploreTool.RetainRequestedIntent(serviceResult, anchoredRequest);
        var inferred = CodeExploreTool.RetainRequestedIntent(
            serviceResult with { RequestedMode = CodeExploreMode.Flow, ArtifactsRequested = true },
            new CodeExploreRequest { Query = "Worker" });

        // Assert: no second query classifier is needed at this boundary.
        Assert.True(enabled.ArtifactsRequested);
        Assert.True(anchored.ArtifactsRequested);
        Assert.Equal(CodeExploreMode.Flow, inferred.RequestedMode);
        Assert.True(inferred.ArtifactsRequested);
        Assert.False(serviceResult.ArtifactsRequested);
    }

    [Fact]
    public void SmallBudgetKeepsImpactRelationshipBeforeOptionalSourceAndArtifacts()
    {
        // Arrange: two relationships share one distinct caller.
        var item = new CodeExploreBlastRadiusItem("M:App.Entry", ImpactKind.Caller, _symbol, _location, "App", "Direct caller.");
        var blastRadius = new CodeExploreBlastRadius([item, item with { AnchorSymbolId = "M:App.Other" }], 2, 2, 0, 0, 0, 0, 0, 0, [], [])
        {
            UniqueCallers = 1,
            UniqueImplementations = 0,
            SearchIncomplete = true,
        };
        var original = CreateResult() with
        {
            FileSections = [CreateSourceSection()],
            BlastRadius = blastRadius,
            AssociatedArtifacts = [CreateArtifact()],
        };
        var requested = CodeExploreTool.RetainRequestedIntent(original, new CodeExploreRequest
        {
            Query = "Worker",
            Mode = CodeExploreMode.Impact,
            AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Enabled,
        });

        // Act.
        const int maximumBytes = 3_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert: structured returned/total fields keep their service meanings after row trimming.
        var retained = Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius);
        Assert.Single(retained.Items);
        Assert.Equal(2, retained.ReturnedCallers);
        Assert.Equal(2, retained.TotalCallers);
        Assert.Equal(1, retained.UniqueCallers);
        Assert.True(retained.SearchIncomplete);
        Assert.Empty(result.FileSections);
        Assert.False(result.Coverage.OutputComplete);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
        Assert.Equal(2, original.BlastRadius?.Items.Count);
    }

    [Fact]
    public void SmallBudgetKeepsArtifactRecoveryWithDigestGenerationAndOrigin()
    {
        // Arrange: the caller requests artifacts without relying on service intent metadata.
        var artifact = CreateArtifact();
        var requested = CodeExploreTool.RetainRequestedIntent(
            CreateResult() with
            {
                FileSections = [CreateSourceSection()],
                AssociatedArtifacts = [artifact],
                ArtifactCoverage = CreateArtifactCoverage(artifact),
            },
            new CodeExploreRequest
            {
                Query = "Worker",
                AssociatedArtifactPathAnchors = [new CodeExploreArtifactPathAnchor { Path = artifact.FilePath! }],
            });

        // Act.
        const int maximumBytes = 3_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert: content can be omitted, but its exact recovery coordinates remain intact.
        var retained = Assert.Single(result.AssociatedArtifacts ?? []);
        Assert.Null(retained.Content);
        var coverage = Assert.IsType<CodeExploreArtifactCoverage>(result.ArtifactCoverage);
        var target = Assert.Single(coverage.ContinuationTargets);
        Assert.Equal(artifact.FilePath, target.FilePath);
        Assert.Equal(_digest, target.ExpectedFileSha256);
        Assert.Equal(7, target.WorkspaceGeneration);
        Assert.Equal(1, target.StartLine);
        Assert.Equal(1, target.EndLine);
        Assert.Equal(artifact.OriginFilePath, target.OriginFilePath);
        Assert.Equal(artifact.OriginSymbolId, target.OriginSymbolId);
        Assert.Equal(artifact.OriginRange, target.OriginRange);
        Assert.Equal(1, coverage.ReturnedCount);
        Assert.Equal(0, coverage.SpentCharacters);
        Assert.False(coverage.Complete);
        Assert.False(result.Coverage.OutputComplete);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Fact]
    public void SmallBudgetKeepsProvenFlowEdgeAndRepairsSourceIndexes()
    {
        // Arrange: optional source is much larger than the requested flow edge.
        var caller = new SemanticSymbolIdentity("M:App.Entry", "App.Entry", "Method");
        var edge = new CodeExploreFlowEdge(
            4,
            caller.Id,
            _symbol.Id,
            CallDispatchKind.Direct,
            _location,
            false,
            false,
            CodeExploreEdgeProofKind.CompilerProvenCall,
            "Compiler call.");
        var flow = new CodeExploreFlow(
            [new CodeExploreFlowPath(caller.Id, _symbol.Id, [caller.Id, _symbol.Id], [4], true, "Resolved path.")],
            [
                new CodeExploreFlowNode(caller, CodeExploreFlowNodeRole.NamedAnchor, 0, 0, true, false, [_location]),
                new CodeExploreFlowNode(_symbol, CodeExploreFlowNodeRole.NamedAnchor, 1, 0, true, false, [_location]),
            ],
            [edge],
            [],
            [],
            new SemanticTraversalSummary(2, 1, true, false, false, false, false, []));
        var requested = CodeExploreTool.RetainRequestedIntent(
            CreateResult() with
            {
                FileSections = [CreateSourceSection()],
                Flow = flow,
            },
            new CodeExploreRequest { Query = "Worker", Mode = CodeExploreMode.Flow });

        // Act.
        const int maximumBytes = 3_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert: no surviving path refers to removed edges or source sections.
        var retained = Assert.IsType<CodeExploreFlow>(result.Flow);
        Assert.Equal(edge, Assert.Single(retained.Edges));
        Assert.Empty(retained.Paths);
        Assert.Equal(2, retained.Nodes.Count);
        Assert.All(retained.Nodes, node => Assert.Null(node.SourceSectionIndex));
        Assert.False(retained.Traversal.IsComplete);
        Assert.False(result.Coverage.OutputComplete);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Fact]
    public void ArtifactCursorSurvivesWhenRequestedItemCannotFit()
    {
        // Arrange: metadata is oversized, but its recovery target is small.
        var artifact = CreateArtifact() with { SelectionReasons = [new string('x', 10_000)] };
        var requested = CreateResult() with
        {
            ArtifactsRequested = true,
            AssociatedArtifacts = [artifact],
            ArtifactCoverage = CreateArtifactCoverage(artifact),
        };

        // Act.
        const int maximumBytes = 2_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert.
        Assert.Empty(result.AssociatedArtifacts ?? []);
        var coverage = Assert.IsType<CodeExploreArtifactCoverage>(result.ArtifactCoverage);
        Assert.Equal(_digest, Assert.Single(coverage.ContinuationTargets).ExpectedFileSha256);
        Assert.Equal(0, coverage.ReturnedCount);
        Assert.False(result.Coverage.OutputComplete);
        Assert.Contains(result.Omissions, omission => omission.Contains("Requested evidence was omitted", StringComparison.Ordinal));
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Fact]
    public void TinyBudgetReportsRequestedEvidenceOmissionWhenItemAndCursorCannotFit()
    {
        // Arrange: both the requested evidence and its service-issued recovery target exceed the cap.
        var artifact = CreateArtifact() with
        {
            FilePath = new string('\u00e9', 10_000),
            SelectionReasons = [new string('\u00e9', 10_000)],
        };
        var target = new CodeExploreArtifactContinuationTarget(artifact.FilePath, 1, 1, _digest, 7, new string('\u00e9', 10_000));
        var requested = CreateResult() with
        {
            ArtifactsRequested = true,
            AssociatedArtifacts = [artifact],
            ArtifactCoverage = CreateArtifactCoverage(artifact) with { ContinuationTargets = [target] },
        };

        // Act: repeat fitting after serialization, as the post-sanitization boundary does.
        const int maximumBytes = 1_300;
        var sanitized = JsonSerializer.Deserialize<CodeExploreResult>(JsonSerializer.Serialize(requested))!;
        var result = CodeExploreTool.BoundResultToMaximumBytes(sanitized, maximumBytes, _prompts);

        // Assert: UTF-8 growth does not increase the cap or hide the omission state.
        Assert.Empty(result.AssociatedArtifacts ?? []);
        Assert.Empty(result.ArtifactCoverage?.ContinuationTargets ?? []);
        Assert.False(result.Coverage.OutputComplete);
        Assert.True(result.ArtifactsRequested);
        Assert.Contains(result.Omissions, omission => omission.Contains("Requested evidence was omitted", StringComparison.Ordinal));
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SmallerRequestedItemKeepsSourceWhenFirstItemIsOversized(bool artifactsRequested)
    {
        // Arrange: the second requested item and the primary source fit together.
        var source = CreateSmallSourceSection();
        var smallArtifact = CreateArtifact() with
        {
            Content = CreateArtifact().Content! with { NumberedLines = ["1: small artifact"], ReturnedCharacters = 17 },
        };
        var smallImpact = new CodeExploreBlastRadiusItem(_symbol.Id, ImpactKind.Caller, _symbol, _location, "App", "Caller.");
        var requested = CreateResult() with
        {
            RequestedMode = artifactsRequested ? CodeExploreMode.Auto : CodeExploreMode.Impact,
            ArtifactsRequested = artifactsRequested,
            FileSections = [source],
            AssociatedArtifacts = artifactsRequested
                ? [smallArtifact with { FilePath = "Prompts/Large.prompt", SelectionReasons = [new string('x', 10_000)] }, smallArtifact]
                : [],
            BlastRadius = artifactsRequested
                ? null
                : new CodeExploreBlastRadius([smallImpact with { Symbol = _symbol with { DisplayName = new string('x', 10_000) } }, smallImpact], 2, 2, 0, 0, 0, 0, 0, 0, [], []),
        };

        // Act.
        const int maximumBytes = 6_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert: reduction selects a small item, not only the first item in service order.
        Assert.Equal(source, Assert.Single(result.FileSections));

        // Check the retained artifact and its coverage counts.
        if (artifactsRequested)
        {
            Assert.Equal(smallArtifact, Assert.Single(result.AssociatedArtifacts ?? []));
            Assert.Equal(2, result.ArtifactCoverage?.CandidateCount);
            Assert.Equal(1, result.ArtifactCoverage?.ReturnedCount);
            Assert.Equal(1, result.ArtifactCoverage?.OmittedCount);
        }

        // Check the retained relationship and its caller count.
        else
        {
            Assert.Equal(smallImpact, Assert.Single(result.BlastRadius!.Items));
            Assert.Equal(2, result.BlastRadius.ReturnedCallers);
        }

        Assert.False(result.Coverage.OutputComplete);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SoleOversizedRequestedItemKeepsReplayableRecovery(bool artifactsRequested, bool forceTerminal)
    {
        // Arrange: no service cursor exists. The terminal branch also has oversized omission text.
        var artifact = CreateArtifact() with { SelectionReasons = [new string('x', 10_000)] };
        var impact = new CodeExploreBlastRadiusItem(_symbol.Id, ImpactKind.Caller, _symbol, _location, "App", new string('x', 10_000));
        var requested = CreateResult() with
        {
            RequestedMode = artifactsRequested ? CodeExploreMode.Auto : CodeExploreMode.Impact,
            ArtifactsRequested = artifactsRequested,
            FileSections = forceTerminal ? [] : [CreateSmallSourceSection()],
            AssociatedArtifacts = artifactsRequested ? [artifact] : [],
            BlastRadius = artifactsRequested ? null : new CodeExploreBlastRadius([impact], 1, 3, 0, 0, 0, 0, 0, 0, [], []),
            Omissions = forceTerminal ? [new string('\u00e9', 10_000)] : [],
        };
        var projected = JsonSerializer.Deserialize<CodeExploreResult>(JsonSerializer.Serialize(requested))!;

        // Act: fit a serialized projection, as at the post-sanitization boundary.
        var maximumBytes = forceTerminal ? 2_500 : 4_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(projected, maximumBytes, _prompts);

        // Check the retained recovery target for the requested evidence kind.
        string? cursor;

        // Build recovery from the omitted artifact identity.
        if (artifactsRequested)
        {
            Assert.Empty(result.AssociatedArtifacts ?? []);
            var coverage = Assert.IsType<CodeExploreArtifactCoverage>(result.ArtifactCoverage);
            var target = Assert.Single(coverage.ContinuationTargets);
            Assert.Equal(0, coverage.ReturnedCount);
            Assert.Equal(1, coverage.OmittedCount);
            Assert.Equal(0, coverage.SpentCharacters);
            Assert.Equal(artifact.OriginFilePath, target.OriginFilePath);
            Assert.Equal(artifact.OriginRange, target.OriginRange);
            cursor = CodeExploreContinuationCursor.CreateArtifact(target, null, null);
        }

        // Build recovery from the omitted relationship identity.
        else
        {
            var blastRadius = Assert.IsType<CodeExploreBlastRadius>(result.BlastRadius);
            Assert.Empty(blastRadius.Items);
            Assert.Equal(1, blastRadius.ReturnedCallers);
            Assert.Equal(3, blastRadius.TotalCallers);
            cursor = CodeExploreContinuationCursor.CreateImpact(Assert.Single(blastRadius.ContinuationTargets));
        }

        // Assert: decode the actual cursor and verify its replay identity.
        Assert.NotNull(cursor);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out var replay));
        Assert.NotNull(replay);
        Assert.Equal(artifactsRequested ? CodeExploreMode.Auto : CodeExploreMode.Impact, replay.Mode);
        Assert.Equal(_symbol.Id, Assert.Single(replay.SymbolIds));

        // Check the artifact range and snapshot guards in the replay.
        if (artifactsRequested)
        {
            var anchor = Assert.Single(replay.AssociatedArtifactPathAnchors);
            Assert.Equal(artifact.FilePath, anchor.Path);
            Assert.Equal(_digest, anchor.ExpectedFileSha256);
            Assert.Equal(7, anchor.ExpectedWorkspaceGeneration);
            Assert.Equal(1, anchor.Line);
            Assert.Equal(1, anchor.EndLine);
        }

        // Require source retention outside terminal recovery.
        if (!forceTerminal)
        {
            Assert.Equal(projected.FileSections[0], Assert.Single(result.FileSections));
        }

        Assert.False(result.Coverage.OutputComplete);
        Assert.Contains(result.Omissions, omission => omission.Contains("Requested evidence was omitted", StringComparison.Ordinal));
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
        Assert.Same(result, CodeExploreTool.BoundResultToMaximumBytes(result, maximumBytes, _prompts));
    }

    [Fact]
    public void ValidArtifactRecoveryCanFollowAnOversizedServiceTarget()
    {
        // Arrange: an invalid first cursor must not hide a later replayable target.
        var artifact = CreateArtifact();
        var valid = new CodeExploreArtifactContinuationTarget(artifact.FilePath!, 1, 1, _digest, 7, "Recover.")
        {
            OriginSymbolId = _symbol.Id,
            OriginFilePath = artifact.OriginFilePath,
            OriginRange = artifact.OriginRange,
        };
        var requested = CreateResult() with
        {
            ArtifactsRequested = true,
            ArtifactCoverage = CreateArtifactCoverage(artifact) with
            {
                ReturnedCount = 0,
                OmittedCount = 1,
                ContinuationTargets = [valid with { FilePath = string.Empty }, valid with { FilePath = new string('x', 10_000) }, valid],
            },
        };

        // Act.
        const int maximumBytes = 2_500;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert.
        var target = Assert.Single(result.ArtifactCoverage!.ContinuationTargets);
        var cursor = CodeExploreContinuationCursor.CreateArtifact(target, null, null);
        Assert.NotNull(cursor);
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out var replay));
        Assert.Equal(artifact.FilePath, Assert.Single(replay!.AssociatedArtifactPathAnchors).Path);
        Assert.False(result.Coverage.OutputComplete);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RaisedCursorLimitsKeepRequestedRecoveryThroughTerminalFit(bool artifactsRequested)
    {
        // Arrange: the replay identity exceeds the default cursor cap but fits the active cap.
        var options = new CodeExploreOptions { MaximumCursorCharacters = 4_096, MaximumQueryCharacters = 4_096 };
        var longIdentity = "M:App." + new string('x', 1_000);
        var artifact = CreateArtifact() with { FilePath = new string('p', 1_000) + ".prompt" };
        var impact = new CodeExploreBlastRadiusItem(longIdentity, ImpactKind.Caller, _symbol, _location, "App", new string('x', 10_000));
        var requested = CreateResult() with
        {
            RequestedMode = artifactsRequested ? CodeExploreMode.Auto : CodeExploreMode.Impact,
            ArtifactsRequested = artifactsRequested,
            AssociatedArtifacts = artifactsRequested ? [artifact] : [],
            BlastRadius = artifactsRequested ? null : new CodeExploreBlastRadius([impact], 1, 1, 0, 0, 0, 0, 0, 0, [], []),
            Omissions = [new string('x', 10_000)],
        };
        var sanitized = JsonSerializer.Deserialize<CodeExploreResult>(JsonSerializer.Serialize(requested))!;

        // Act: force terminal recovery after a structured serialization round trip.
        const int maximumBytes = 4_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(sanitized, maximumBytes, _prompts, options);
        var defaultResult = CodeExploreTool.BoundResultToMaximumBytes(sanitized, maximumBytes, _prompts);

        // Compare recovery with active limits and default limits.
        string? cursor;

        // Check artifact recovery under the configured cursor limit.
        if (artifactsRequested)
        {
            Assert.Empty(result.AssociatedArtifacts ?? []);
            var target = Assert.Single(result.ArtifactCoverage!.ContinuationTargets);
            Assert.Equal(artifact.FilePath, target.FilePath);
            Assert.Equal(_digest, target.ExpectedFileSha256);
            Assert.Equal(7, target.WorkspaceGeneration);
            Assert.Equal(artifact.OriginFilePath, target.OriginFilePath);
            Assert.Equal(artifact.OriginRange, target.OriginRange);
            Assert.Null(CodeExploreContinuationCursor.CreateArtifact(target, null, null));
            cursor = CodeExploreContinuationCursor.CreateArtifact(target, null, null, options);
            Assert.Empty(defaultResult.ArtifactCoverage?.ContinuationTargets ?? []);
        }

        // Check relationship recovery under the configured cursor limit.
        else
        {
            Assert.Empty(result.BlastRadius!.Items);
            var target = Assert.Single(result.BlastRadius.ContinuationTargets);
            Assert.Equal(longIdentity, target.Anchor);
            Assert.Null(CodeExploreContinuationCursor.CreateImpact(target));
            cursor = CodeExploreContinuationCursor.CreateImpact(target, options);
            Assert.Empty(defaultResult.BlastRadius?.ContinuationTargets ?? []);
        }

        // Assert: the retained target is valid only with the configured limits.
        Assert.NotNull(cursor);
        Assert.True(cursor.Length > new CodeExploreOptions().MaximumCursorCharacters);
        Assert.False(CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out _));
        Assert.True(CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out var replay, options));
        Assert.Equal(artifactsRequested ? _symbol.Id : longIdentity, Assert.Single(replay!.SymbolIds));

        // Check the artifact path retained by the replay.
        if (artifactsRequested)
        {
            Assert.Equal(artifact.FilePath, Assert.Single(replay.AssociatedArtifactPathAnchors).Path);
        }

        Assert.False(result.Coverage.OutputComplete);
        Assert.Contains(result.Omissions, omission => omission.Contains("Requested evidence was omitted", StringComparison.Ordinal));
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Fact]
    public void SmallerFlowEdgeIncludesNodeSizeWhenFirstEdgeIsOversized()
    {
        // Arrange: the first edge is large; the shortest edge has a large node.
        var caller = new SemanticSymbolIdentity("M:App.Entry", "App.Entry", "Method");
        var largeSymbol = new SemanticSymbolIdentity("M:App.Large", new string('x', 10_000), "Method");
        var first = new CodeExploreFlowEdge(1, caller.Id, _symbol.Id, CallDispatchKind.Direct, _location, false, false, CodeExploreEdgeProofKind.CompilerProvenCall, new string('x', 10_000));
        var shortEdge = new CodeExploreFlowEdge(2, largeSymbol.Id, _symbol.Id, CallDispatchKind.Direct, _location, false, false, CodeExploreEdgeProofKind.CompilerProvenCall, "x");
        var small = new CodeExploreFlowEdge(3, caller.Id, _symbol.Id, CallDispatchKind.Direct, _location, false, false, CodeExploreEdgeProofKind.CompilerProvenCall, "Compiler call.");
        var source = CreateSmallSourceSection();
        var requested = CreateResult() with
        {
            RequestedMode = CodeExploreMode.Flow,
            FileSections = [source],
            Flow = new CodeExploreFlow(
                [new CodeExploreFlowPath(caller.Id, _symbol.Id, [caller.Id, _symbol.Id], [1], true, "Resolved path.")],
                [
                    new CodeExploreFlowNode(caller, CodeExploreFlowNodeRole.NamedAnchor, 0, 0, true, false, [_location]),
                    new CodeExploreFlowNode(_symbol, CodeExploreFlowNodeRole.NamedAnchor, 1, 0, true, false, [_location]),
                    new CodeExploreFlowNode(largeSymbol, CodeExploreFlowNodeRole.NamedAnchor, 0, 0, true, false, [_location]),
                ],
                [first, shortEdge, small],
                [],
                [],
                new SemanticTraversalSummary(3, 3, true, false, false, false, false, [])),
        };

        // Act.
        const int maximumBytes = 6_000;
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert: retain the small complete pair, not the first or shortest edge alone.
        var flow = Assert.IsType<CodeExploreFlow>(result.Flow);
        Assert.Equal(small, Assert.Single(flow.Edges));
        Assert.Equal(new[] { caller.Id, _symbol.Id }, flow.Nodes.Select(node => node.Symbol.Id));
        Assert.Empty(flow.Paths);
        Assert.Equal(source, Assert.Single(result.FileSections));
        Assert.All(flow.Nodes, node => Assert.Equal(0, node.SourceSectionIndex));
        Assert.False(flow.Traversal.IsComplete);
        Assert.False(result.Coverage.OutputComplete);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(result).Length, 1, maximumBytes);
    }

    [Fact]
    public void ResultAtExactByteLimitKeepsSourceAndRequestedEvidenceUnchanged()
    {
        // Arrange: no reduction is needed at the inclusive byte limit.
        var requested = CreateResult() with
        {
            ArtifactsRequested = true,
            FileSections = [CreateSmallSourceSection()],
            AssociatedArtifacts = [CreateArtifact()],
        };
        var maximumBytes = JsonSerializer.SerializeToUtf8Bytes(requested).Length;

        // Act.
        var result = CodeExploreTool.BoundResultToMaximumBytes(requested, maximumBytes, _prompts);

        // Assert.
        Assert.Same(requested, result);
        Assert.True(result.Coverage.OutputComplete);
        Assert.Empty(result.Omissions);
    }

    private static CodeExploreFileSection CreateSmallSourceSection()
    {
        var source = CreateSourceSection();
        return source with { Source = source.Source with { NumberedLines = ["1: Run();"] } };
    }

    private static CodeExploreResult CreateResult()
    {
        // Start with complete coverage and no selected evidence.
        return new(
            7,
            SemanticConfidenceLevel.FullSemantic,
            [],
            [],
            new CodeExploreCoverage(true, true, true, true, []),
            [],
            []);
    }

    private static CodeExploreFileSection CreateSourceSection()
    {
        // Create oversized primary source with a stable snapshot identity.
        return new(
            "src/Worker.cs",
            "App",
            "net11.0",
            [_symbol],
            new CodeExploreSourceRange(
                _range,
                ["1: " + new string('x', 10_000)],
                _digest,
                _digest,
                CodeExploreSourceCompleteness.Complete,
                [],
                null),
            false,
            false,
            "Primary source.");
    }

    private static CodeExploreAssociatedArtifact CreateArtifact()
    {
        // Link oversized prompt content to its originating source symbol.
        return new(
            "Prompts/Worker.prompt",
            CodeExploreArtifactMediaKind.Prompt,
            "App",
            _symbol.Id,
            "src/Worker.cs",
            _range,
            CodeExploreArtifactRelationshipKind.PromptReference,
            CodeExploreArtifactEvidenceLevel.SourceLiteral,
            ["Source literal."],
            new CodeExploreArtifactContent(
                _range,
                ["1: " + new string('x', 10_000)],
                _digest,
                _digest,
                CodeExploreSourceCompleteness.Complete,
                [],
                null,
                10_003),
            []);
    }

    private static CodeExploreArtifactCoverage CreateArtifactCoverage(CodeExploreAssociatedArtifact artifact)
    {
        // Account for one fully returned artifact before output fitting.
        return new(
            1,
            1,
            0,
            1,
            1,
            0,
            artifact.Content?.ReturnedCharacters ?? 0,
            true,
            false,
            false,
            false,
            false,
            [],
            []);
    }

    private sealed class StubPromptLoader : IPromptLoader
    {
        public string Get(string promptFileName) => "Output budget.";

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => "Output budget.";
    }
}
