namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Threadsmith.Workspaces;
using Xunit;

public sealed partial class SourceEditToolTests
{
    /// <summary>Oversized evidence is omitted without losing the bounded disk outcome.</summary>
    [Fact]
    public async Task OversizedOriginalEvidenceFallsBackToTruncatedOutcome()
    {
        // Arrange: exceed the retained evidence limit with repeated diagnostics.
        var diagnostic = new SourceEditDiagnostic("CS0246", new string('x', 1024), "Example.cs", 1, "Example", "net10.0", "introduced");
        var receipt = new SourceEditReceipt(Guid.NewGuid(), MutationSetId.New(), SourceEditStatus.Applied, ["Example.cs"], "Applied")
        {
            Analysis = new() { EffectId = Guid.NewGuid(), Diagnostics = Enumerable.Repeat(diagnostic, 20000).ToArray() },
        };
        var handler = new ReceiptHandler(receipt);
        var tool = new SourceEditTool(handler, TestPromptLoader.Instance);

        // Act: project the receipt through the model-facing tool.
        var result = await tool.ExecuteAsync(
            new() { Rationale = "Rename", Mutations = [] },
            new(ToolInvocationId.New(), SessionId.New(), RunId.New(), new() { RepositoryPath = Path.GetTempPath(), RequestedBy = "model", WorkspaceId = WorkspaceId.New() }),
            TestContext.Current.CancellationToken);

        // Assert: retain the disk outcome without oversized evidence.
        Assert.Equal(1, handler.Calls);
        Assert.Null(result.RetainedEvidenceContent);
        Assert.True(result.Value.OutputTruncated);
        Assert.Equal(receipt.EffectId, result.Value.EffectId);
        Assert.Equal(receipt.Status, result.Value.Status);
        Assert.True(result.Value.DurableOutcomeRecorded);
        Assert.True(Encoding.UTF8.GetByteCount(result.ModelResultContent!) <= tool.Definition.MaximumOutputBytes);
    }

    [Theory]
    [InlineData(false, AgentRunMode.SharedWorkspace, false)]
    [InlineData(true, AgentRunMode.SharedWorkspace, true)]
    [InlineData(true, AgentRunMode.ReadOnlyBaseline, false)]
    public async Task ObservationRequirementIsLimitedToSharedWorkspaceChildren(
        bool isChild,
        AgentRunMode mode,
        bool expected)
    {
        // Arrange
        var handler = new ReceiptHandler(new(Guid.NewGuid(), MutationSetId.New(), SourceEditStatus.Applied, [], "Applied"));
        var tool = new SourceEditTool(handler, TestPromptLoader.Instance);
        await using var scope = new ToolOperationScope(TestContext.Current.CancellationToken);
        var context = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), new()
        {
            RepositoryPath = Environment.CurrentDirectory,
            RequestedBy = "model",
            WorkspaceId = WorkspaceId.New(),
            OperationScope = scope,
            IsChildAgent = isChild,
            ChildAssignmentMode = mode,
        });

        // Act
        await tool.ExecuteAsync(
            new() { Rationale = "Check observation authority", Mutations = [] },
            context,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(handler.Command);
        Assert.Equal(expected, handler.Command.RequireCurrentFileObservation);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TruncatedObservationRejectionRetainsNamedFileAndRecoveryInstruction(bool missingObservation, bool oversizedName)
    {
        // Arrange: optional evidence or a JSON-escaped filename consumes the output budget.
        var path = oversizedName ? "Source" + new string('界', 180) + "Example.cs" : "Example.cs";
        var rejection = SourceEditObservationPolicy.CreateRejection(
            TestPromptLoader.Instance, Guid.NewGuid(), MutationSetId.New(), path, missingObservation);
        var diagnostic = new SourceEditDiagnostic("CS0246", new string('x', 1024), "Example.cs", 1, "Example", "net11.0", "introduced");
        var status = missingObservation ? SourceEditStatus.NotApplied : SourceEditStatus.Conflict;
        var receipt = rejection with
        {
            Analysis = new() { EffectId = Guid.NewGuid(), Diagnostics = Enumerable.Repeat(diagnostic, 100).ToArray() },
        };
        var handler = new ReceiptHandler(receipt);
        var tool = new SourceEditTool(handler, TestPromptLoader.Instance);
        var context = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), new()
        {
            RepositoryPath = Environment.CurrentDirectory,
            RequestedBy = "model",
            WorkspaceId = WorkspaceId.New(),
        }) { MaximumOutputBytes = 1024 };

        // Act
        var result = await tool.ExecuteAsync(
            new() { Rationale = "Report conflict", Mutations = [] },
            context,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.Value.OutputTruncated);
        Assert.Equal(status, result.Value.Status);
        Assert.Contains("Example.cs", result.Value.Detail, StringComparison.Ordinal);

        // Check the shortened recovery instruction for a long name.
        if (oversizedName)
        {
            Assert.Contains("Read 'Source", result.Value.Detail, StringComparison.Ordinal);
            Assert.Contains("already present", result.Value.Detail, StringComparison.Ordinal);
        }

        // Check the normal recovery instruction for the rejection type.
        else
        {
            var readInstruction = missingObservation ? "Read that file" : "Read the current contents";
            Assert.Contains(readInstruction, result.Value.Detail, StringComparison.Ordinal);
        }

        Assert.Contains("submit a new edit", result.Value.Detail, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(result.ModelResultContent!) <= 1024);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalIdentityConflictRetainsNamedRecoveryWithinMinimumOutputLimit(bool omitDirectories)
    {
        // Arrange: an external change after staging must stop the first removal, not a partial-write reconciliation.
        var directory = "src/" + new string('a', 225) + "/" + new string('b', 229) + "/";
        var path = (omitDirectories ? directory + directory : directory) + "Example.cs";
        var expectedName = omitDirectories ? ".../Example.cs" : path;
        var id = MutationSetId.New();
        var staged = new MutationEffectSnapshot(id, [MutationId.New()], [new(path, "staged", "edited")]);
        var current = "external";
        Task<SourceEditReceipt> CommitAsync(MutationSetId? untouched) => MutationEffectJournal.InvokeWriterAsync(
            TestPromptLoader.Instance,
            Environment.CurrentDirectory,
            Guid.NewGuid(),
            staged,
            token =>
            {
                // Check identity before any simulated publication.
                token.ThrowIfCancellationRequested();
                var endpoint = Assert.Single(staged.Endpoints);
                TransactionalWorkspace.VerifyTargetIdentity(endpoint.RelativePath, endpoint.BeforeSha256, current, untouched);
                current = "edited";
                throw new InvalidOperationException("A mismatched target must not be published.");
            },
            TestContext.Current.CancellationToken);

        // An uncertain partial write must escape to reconciliation, not generate a non-write receipt.
        await Assert.ThrowsAsync<IOException>(() => CommitAsync(null));
        var receipt = await CommitAsync(id);
        Assert.Equal("external", current);
        var handler = new ReceiptHandler(receipt);
        var tool = new SourceEditTool(handler, TestPromptLoader.Instance);
        var context = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), new()
        {
            RepositoryPath = Environment.CurrentDirectory,
            RequestedBy = "model",
            WorkspaceId = WorkspaceId.New(),
        }) { MaximumOutputBytes = 1024 };

        // Act
        var result = await tool.ExecuteAsync(
            new() { Rationale = "Report conflict", Mutations = [] },
            context,
            TestContext.Current.CancellationToken);

        // Assert: check the actual model JSON, not only the receipt DTO.
        Assert.True(result.Value.OutputTruncated);
        Assert.Equal(SourceEditStatus.Conflict, result.Value.Status);
        Assert.NotNull(result.ModelResultContent);
        Assert.InRange(Encoding.UTF8.GetByteCount(result.ModelResultContent), 1, 1024);
        using var model = JsonDocument.Parse(result.ModelResultContent);
        Assert.Equal("Conflict", model.RootElement.GetProperty("Status").GetString());
        var modelDetail = model.RootElement.GetProperty("Detail").GetString();
        Assert.Equal(result.Value.Detail, modelDetail);
        Assert.Contains("No edit was applied", modelDetail, StringComparison.Ordinal);
        Assert.Contains("Read '" + expectedName + "'", modelDetail, StringComparison.Ordinal);
        Assert.Contains("check whether the requested change is already present", modelDetail, StringComparison.Ordinal);
        Assert.Contains("submit a new edit only if still necessary", modelDetail, StringComparison.Ordinal);
    }

    /// <summary>An unusable output limit cannot cause an unreportable mutation.</summary>
    [Fact]
    public async Task TooSmallLimitRejectsBeforeCallingWriter()
    {
        // Arrange: prepare a handler that must not receive the edit.
        var handler = new ReceiptHandler(new(Guid.NewGuid(), MutationSetId.New(), SourceEditStatus.Applied, [], "Applied"));
        var tool = new SourceEditTool(handler, TestPromptLoader.Instance);

        // Act and assert: reject an output limit below the minimum before writing.
        await Assert.ThrowsAsync<ToolArgumentValidationException>(() => tool.ExecuteAsync(
            new() { Rationale = "Rename", Mutations = [] },
            new(ToolInvocationId.New(), SessionId.New(), RunId.New(), new() { RepositoryPath = Path.GetTempPath(), RequestedBy = "model", WorkspaceId = WorkspaceId.New() }) { MaximumOutputBytes = 1023 },
            TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.Calls);
    }
}
