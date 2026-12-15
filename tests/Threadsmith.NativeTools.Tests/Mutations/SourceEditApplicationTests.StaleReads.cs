namespace Threadsmith.NativeTools.Tests.Mutations;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

// Checks that edit_source rejects plans based on file contents that changed after the agent read them.
public sealed partial class SourceEditApplicationTests
{
    /// <summary>A parallel agent's edit makes another agent's earlier read stale until that agent reads again.</summary>
    [Fact]
    public async Task EditSource_RejectsEditAfterAnotherAgentChangedTheReadFile()
    {
        // Arrange: two agents in one operation read the same file.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var edit = new SourceEditTool(fixture.Application, TestPromptLoader.Instance);
        var first = RunId.New();
        var second = RunId.New();
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, first), ct);
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, second), ct);

        // Act: the second agent edits first; the first agent's anchor text still matches.
        var winner = await edit.ExecuteAsync(CreateStaleReadEdit("Example", "Changed"), CreateStaleReadContext(fixture, scope, second), ct);
        var stale = await edit.ExecuteAsync(CreateStaleReadEdit("{ }", "{ int Value; }"), CreateStaleReadContext(fixture, scope, first), ct);

        // Assert: the stale plan is rejected without writing.
        Assert.Equal(SourceEditStatus.Applied, winner.Value.Status);
        Assert.Equal(SourceEditStatus.Conflict, stale.Value.Status);
        Assert.Contains("'Example.cs' changed or was removed after you last read it", stale.Value.Detail, StringComparison.Ordinal);
        Assert.Equal("class Changed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));

        // A fresh read admits the retry, and the agent's own edit keeps its observation current.
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, first), ct);
        var retry = await edit.ExecuteAsync(CreateStaleReadEdit("{ }", "{ int Value; }"), CreateStaleReadContext(fixture, scope, first), ct);
        var followUp = await edit.ExecuteAsync(CreateStaleReadEdit("Value", "Count"), CreateStaleReadContext(fixture, scope, first), ct);
        Assert.Equal(SourceEditStatus.Applied, retry.Value.Status);
        Assert.Equal(SourceEditStatus.Applied, followUp.Value.Status);
        Assert.Equal("class Changed { int Count; }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
    }

    /// <summary>An external change rejects an agent that read the file, while an agent that never read it may still edit.</summary>
    [Fact]
    public async Task EditSource_RejectsEditAfterExternalChangeButAllowsUnreadFile()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var edit = new SourceEditTool(fixture.Application, TestPromptLoader.Instance);
        var reader = RunId.New();
        var unread = RunId.New();
        await read.ExecuteAsync(new ReadFileInput { Path = "Example.cs" }, CreateStaleReadContext(fixture, scope, reader), ct);
        await File.WriteAllTextAsync(fixture.SourcePath, "class Example { int External; }", ct);

        // Act
        var stale = await edit.ExecuteAsync(CreateStaleReadEdit("Example", "Changed"), CreateStaleReadContext(fixture, scope, reader), ct);
        var blind = await edit.ExecuteAsync(CreateStaleReadEdit("Example", "Changed"), CreateStaleReadContext(fixture, scope, unread), ct);

        // Assert
        Assert.Equal(SourceEditStatus.Conflict, stale.Value.Status);
        Assert.Equal(SourceEditStatus.Applied, blind.Value.Status);
        Assert.Equal("class Changed { int External; }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
    }

    private static ToolExecutionContext CreateStaleReadContext(EditFixture fixture, ToolOperationScope scope, RunId runId)
    {
        return new(ToolInvocationId.New(), fixture.SessionId, runId, new ToolInvocationContext
        {
            RepositoryPath = fixture.Repository,
            WorkspaceId = fixture.WorkspaceId,
            TrustLevel = RepositoryTrustLevel.TrustedMutation,
            RequestedBy = "model",
            OperationScope = scope,
        });
    }

    private static SourceEditInput CreateStaleReadEdit(string expected, string replacement)
    {
        return new()
        {
            Rationale = "Apply the requested source edit.",
            Mutations = [new ReplaceTextMutationProposal { RelativePath = "Example.cs", ExpectedText = expected, ReplacementText = replacement }],
        };
    }
}
