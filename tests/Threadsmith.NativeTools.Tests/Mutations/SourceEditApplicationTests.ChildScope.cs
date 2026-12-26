namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>Child editing retains exact review, real receipts and invocation-local scope.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChildScope_PipelineHonorsExactApproval(bool approve)
    {
        // Arrange: connect the scoped child request to exact review.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using var scope = new ToolOperationScope(ct);
        var tool = new SourceEditTool(fixture.Application, TestPromptLoader.Instance);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var registry = new ToolRegistry([tool, read]);
        var pipeline = new ToolInvocationPipeline(
            registry,
            new DefaultPolicyEngine(),
            new UnexpectedApproval(),
            fixture.Events,
            new SecretOutputSanitizer(),
            NullLogger<ToolInvocationPipeline>.Instance,
            timeProvider: new FakeTimeProvider());
        var review = new TaskCompletionSource<MutationSetProposed>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = fixture.Events.Subscribe((item, _) =>
        {
            // Capture the exact review request.
            if (item is MutationSetProposed proposed)
            {
                review.TrySetResult(proposed);
            }

            return Task.CompletedTask;
        });

        // Bind the request to the assigned file and declared tools.
        var request = new ToolInvocationRequest
        {
            SessionId = fixture.SessionId,
            RunId = fixture.RunId,
            ToolId = "edit_source",
            InvocationKey = "child-edit",
            ExpectedRegistration = registry.GetRegistration("edit_source"),
            ArgumentsJson = """{"rationale":"Change the type name","mutations":[{"relativePath":"Example.cs","type":"ReplaceText","expectedText":"Example","replacementText":"Changed"}]}""",
            Context = new()
            {
                RepositoryPath = fixture.Repository,
                WorkspaceId = fixture.WorkspaceId,
                TrustLevel = RepositoryTrustLevel.TrustedMutation,
                RequestedBy = "agent:fixture",
                IsChildAgent = true,
                ChildAssignmentMode = AgentRunMode.SharedWorkspace,
                ChildDeclaredToolIds = ["edit_source", "read_file"],
                ChildMutationRoots = ["Example.cs"],
                AllowedToolIds = ["edit_source", "read_file"],
                RequireApprovalToolIds = ["edit_source"],
                OperationScope = scope,
            },
        };

        // Reading outside a later restricted mutation scope establishes freshness, not edit authority.
        var readResult = await pipeline.InvokeAsync(
            new ToolInvocationRequest
            {
                SessionId = fixture.SessionId,
                RunId = fixture.RunId,
                ToolId = "read_file",
                InvocationKey = "child-read",
                ExpectedRegistration = registry.GetRegistration("read_file"),
                ArgumentsJson = """{"path":"Example.cs"}""",
                Context = request.Context,
            },
            ct);
        Assert.True(readResult.Succeeded, readResult.Error);

        // Policy denials must terminate before review or mutation, even with the exact caller registration.
        foreach (var restricted in new[]
        {
            request.Context with { ChildAssignmentMode = AgentRunMode.ReadOnlyBaseline },
            request.Context with { ChildDeclaredToolIds = [] },
            request.Context with { ChildMutationRoots = ["Elsewhere.cs"] },
        })
        {
            var denied = await pipeline.InvokeAsync(request with { InvocationKey = Guid.NewGuid().ToString(), Context = restricted }, ct);
            Assert.False(denied.Succeeded);
        }

        Assert.False(review.Task.IsCompleted);
        Assert.Equal(0, fixture.Commits.Count);

        // Act: submit the permitted request and resolve its exact review.
        var invocation = pipeline.InvokeAsync(request, ct);
        var reviewResolved = false;
        try
        {
            await Task.WhenAny(review.Task, invocation).WaitAsync(ct);
            Assert.True(review.Task.IsCompletedSuccessfully, "The invocation terminated without requesting exact review.");
            var proposed = await review.Task.WaitAsync(ct);
            Assert.False(invocation.IsCompleted);

            // Approve the exact mutation set when consent is given.
            if (approve)
            {
                var consent = new AuthorizeSourceEditCommand(fixture.SessionId, proposed.MutationSetId, new() { Level = MutationApprovalLevel.EntireSet, ApprovalId = proposed.ApprovalId });
                await fixture.Application.HandleAsync(consent, ct);
            }

            // Reject the mutation set when consent is not given.
            else
            {
                Assert.True(await fixture.Application.HandleAsync(new RejectSourceEditCommand(fixture.SessionId, proposed.MutationSetId), ct));
            }

            // Assert: the receipt and disk effects match the review decision.
            reviewResolved = true;
            var result = await invocation.WaitAsync(ct);
            Assert.True(result.Succeeded, result.Error);
            var receipt = JsonSerializer.Deserialize<SourceEditReceipt>(result.ResultJson!);
            Assert.NotNull(receipt);
            Assert.Equal(approve ? SourceEditStatus.Applied : SourceEditStatus.Denied, receipt.Status);
            Assert.Equal(approve ? 1 : 0, fixture.Commits.Count);
            Assert.Equal(approve ? "class Changed { }" : "class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        }
        finally
        {
            // Resolve any outstanding review before joining the invocation and disposing its workspace.
            if (!reviewResolved && !invocation.IsCompleted && review.Task.IsCompletedSuccessfully)
            {
                var proposed = await review.Task.WaitAsync(ct);
                await fixture.Application.HandleAsync(new RejectSourceEditCommand(fixture.SessionId, proposed.MutationSetId), ct);
            }

            await invocation.WaitAsync(ct);
        }
    }

    /// <summary>Moves require both endpoints and retries cannot substitute a broader or narrower scope.</summary>
    [Fact]
    public async Task ChildScope_MoveChecksBothEndpointsAndBindsReplay()
    {
        // Arrange: grant only the move source.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("unused", "unused", false);
        command = command with
        {
            MutationScope = new(fixture.Repository, ["Example.cs"]),
            Instructions = command.Instructions with
            {
                Mutations = [new MoveFileMutationProposal { RelativePath = "Example.cs", DestinationRelativePath = "Moved.cs" }],
            },
        };

        // Act and assert: either missing endpoint prevents the move.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Application.HandleAsync(command, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Application.HandleAsync(
            command with { MutationScope = new(fixture.Repository, ["Moved.cs"]) }, ct));
        Assert.Equal("class Example { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Moved.cs")));
        Assert.Equal(0, fixture.Commits.Count);

        // Grant both endpoints and verify that replay retains the original scope.
        var permitted = command with { MutationScope = new(fixture.Repository, ["Example.cs", "Moved.cs"]) };
        Assert.Equal(SourceEditStatus.Applied, (await fixture.Application.HandleAsync(permitted, ct)).Status);
        Assert.Equal("class Example { }", await File.ReadAllTextAsync(Path.Combine(fixture.Repository, "Moved.cs"), ct));
        Assert.False(File.Exists(fixture.SourcePath));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Application.HandleAsync(command, ct));
        Assert.Equal(SourceEditStatus.Applied, (await fixture.Application.HandleAsync(permitted, ct)).Status);
        Assert.Equal(1, fixture.Commits.Count);
    }
}
