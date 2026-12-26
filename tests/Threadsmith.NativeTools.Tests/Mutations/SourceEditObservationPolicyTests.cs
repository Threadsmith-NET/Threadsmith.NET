namespace Threadsmith.NativeTools.Tests.Mutations;

using Threadsmith.Core;
using Threadsmith.Execution;
using Xunit;

public static class SourceEditObservationPolicyTests
{
    [Fact]
    public static void MissingObservation_ExistingReplaceDeleteAndMoveSourcesRequireObservation()
    {
        // Arrange
        var baseline = CreateBaseline("Example.cs", "Deleted.cs", "Moved.cs");
        MutationProposalChange[] instructions =
        [
            new ReplaceTextMutationProposal { RelativePath = "Example.cs", ExpectedText = "old", ReplacementText = "new" },
            new DeleteFileMutationProposal { RelativePath = "Deleted.cs" },
            new MoveFileMutationProposal { RelativePath = "Moved.cs", DestinationRelativePath = "Destination.cs" },
        ];

        // Act and assert each explicit source independently.
        foreach (var instruction in instructions)
        {
            var create = new CreateFileMutationProposal { RelativePath = "New.cs", Content = new() { Text = "new" } };
            var rejected = Check(baseline, [create, instruction], null);
            Assert.NotNull(rejected);
            Assert.Equal(SourceEditStatus.NotApplied, rejected.Status);
            Assert.Empty(rejected.ChangedFiles);
            Assert.Equal(instruction.RelativePath, rejected.RecoveryPath);
            Assert.Contains(instruction.RelativePath, rejected.Detail, StringComparison.Ordinal);
            Assert.Contains("Read that file", rejected.Detail, StringComparison.Ordinal);
        }

        // Verify that an observation or a parent request removes the child-only restriction.
        var observed = instructions.ToDictionary(instruction => instruction.RelativePath, _ => "current");
        Assert.Null(Check(baseline, instructions, observed));
        Assert.Null(Check(baseline, instructions, null, sharedChild: false));
    }

    [Fact]
    public static void MissingObservation_YoloAbsoluteSourceUsesCanonicalObservationPath()
    {
        // Arrange: YOLO accepts an absolute source outside the repository.
        var baseline = CreateBaseline("../External.cs");
        var absolutePath = Path.GetFullPath("../External.cs", baseline.RepositoryPath);
        MutationProposalChange[] instructions =
        [
            new ReplaceTextMutationProposal { RelativePath = absolutePath, ExpectedText = "old", ReplacementText = "new" },
        ];
        var observed = new Dictionary<string, string> { ["../External.cs"] = "current" };

        // Act
        var missing = Check(baseline, instructions, null, external: true);
        var admitted = Check(baseline, instructions, observed, external: true);

        // Assert: an absolute spelling cannot bypass the read requirement.
        Assert.Equal("../External.cs", missing?.RecoveryPath);
        Assert.Null(admitted);
    }

    [Fact]
    public static void MissingObservation_NewFileAndMoveDestinationDoNotRequireRead()
    {
        // Arrange: the move source was observed, while its existing destination and a new creation were not.
        var baseline = CreateBaseline("Example.cs", "Destination.cs");
        var observed = new Dictionary<string, string> { ["Example.cs"] = "current" };
        MutationProposalChange[] instructions =
        [
            new MoveFileMutationProposal { RelativePath = "Example.cs", DestinationRelativePath = "Destination.cs" },
            new CreateFileMutationProposal { RelativePath = "New.cs", Content = new() { Text = "class New { }" } },
        ];

        // Act
        var missing = Check(baseline, instructions, observed);

        // Assert
        Assert.Null(missing);
        observed["Destination.cs"] = "previous";
        Assert.Equal(SourceEditStatus.Conflict, Check(baseline, instructions, observed)?.Status);
    }

    [Fact]
    public static void StaleObservation_ChangedOrRemovedFileReturnsNamedEndpoint()
    {
        // Arrange
        var observed = new Dictionary<string, string> { ["Example.cs"] = "previous" };
        var changed = CreateBaseline("Example.cs");
        var removed = new WorkspaceBaseline(
            WorkspaceId.New(), Environment.CurrentDirectory, DateTimeOffset.UnixEpoch, [], TrustLevel: RepositoryTrustLevel.TrustedMutation);

        // Act
        var delete = new DeleteFileMutationProposal { RelativePath = "Example.cs" };
        var changedResult = Check(changed, [delete], observed);
        var removedResult = Check(removed, [delete], observed);

        // Assert
        Assert.Equal(SourceEditStatus.Conflict, changedResult?.Status);
        Assert.Equal(SourceEditStatus.Conflict, removedResult?.Status);
        Assert.Equal("Example.cs", changedResult?.RecoveryPath);
        Assert.Equal("Example.cs", removedResult?.RecoveryPath);
        Assert.Equal("previous", observed["Example.cs"]);
    }

    [Fact]
    public static void ConflictDetail_UsesSafePathAndFallsBackForUnsafeReport()
    {
        // Arrange
        var repository = Environment.CurrentDirectory;
        var safe = new ConflictReport(MutationSetId.New(), [new(null, "Example.cs", "changed")]);
        var unsafeReport = new ConflictReport(MutationSetId.New(), [new(null, "../outside.cs", "changed")]);

        // Act
        var named = SourceEditObservationPolicy.CreateConflict(TestPromptLoader.Instance, repository, Guid.NewGuid(), safe.MutationSetId, safe).Detail;
        var fallback = SourceEditObservationPolicy.CreateConflict(TestPromptLoader.Instance, repository, Guid.NewGuid(), unsafeReport.MutationSetId, unsafeReport).Detail;

        // Assert
        Assert.Contains("'Example.cs'", named, StringComparison.Ordinal);
        Assert.Contains("Read the current contents", named, StringComparison.Ordinal);
        Assert.Contains("submit a new edit", named, StringComparison.Ordinal);
        Assert.Contains("affected edit targets", fallback, StringComparison.Ordinal);
        Assert.DoesNotContain("../outside.cs", fallback, StringComparison.Ordinal);
    }

    private static SourceEditReceipt? Check(
        WorkspaceBaseline baseline,
        MutationProposalChange[] operations,
        IReadOnlyDictionary<string, string>? observed,
        bool sharedChild = true,
        bool external = false)
    {
        // Bind the batch to the requested observation policy.
        var command = new ApplySourceEditCommand(SessionId.New(), RunId.New(), baseline.WorkspaceId, Guid.NewGuid(), new()
        {
            Rationale = "Check the complete batch",
            Mutations = operations,
        })
        {
            RequireCurrentFileObservation = sharedChild,
            ObservedFileHashes = observed,
        };

        // Normalize both move endpoints before the pre-staging check.
        var paths = operations
            .SelectMany(operation => operation is MoveFileMutationProposal move
                ? new[] { move.RelativePath, move.DestinationRelativePath }
                : [operation.RelativePath])
            .Select(path => MutationMaterializer.NormalizeEndpoint(baseline.RepositoryPath, path, external))
            .ToArray();
        return SourceEditObservationPolicy.CheckBeforeStaging(command, baseline, paths, TestPromptLoader.Instance, external);
    }

    private static WorkspaceBaseline CreateBaseline(params string[] paths)
    {
        return new(
            WorkspaceId.New(),
            Environment.CurrentDirectory,
            DateTimeOffset.UnixEpoch,
            [.. paths.Select(path => new WorkspaceFileHash(path, "current", 1))],
            TrustLevel: RepositoryTrustLevel.TrustedMutation);
    }
}
