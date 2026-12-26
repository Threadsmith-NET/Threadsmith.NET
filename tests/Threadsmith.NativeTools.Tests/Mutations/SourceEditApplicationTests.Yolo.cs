namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Text;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Threadsmith.Workspaces;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YoloSourceEditBypassesPermissionsButRetainsCompilerAdmission(bool compilerError)
    {
        // Reuse the real writer, effect journal, and controlled candidate analyzer.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var binding = new SessionPolicyBinding();
        binding.Publish(new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = fixture.Repository,
            Fingerprint = "yolo-source-test",
            MaximumTrust = RepositoryTrustLevel.UntrustedInspection,
            MutationRoots = [],
            ProhibitedPaths = ["Example.cs"],
        });
        var policy = new MutationApprovalPolicyService(policyBinding: binding);
        await fixture.ReopenAsync(ct, trust: RepositoryTrustLevel.UntrustedInspection, mutationPolicy: policy, prohibited: ["Example.cs"]);
        var analyzer = new ControlledCandidateAnalyzer();
        var edits = fixture.CreateApplication(analyzer: analyzer, policyBinding: binding);
        var command = fixture.Replace("Example", "Changed", requireReview: true);

        // Normal mode rejects trust; YOLO takes the existing automatic approval route.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => edits.HandleAsync(command, ct));
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        analyzer.Result.SetResult(new SourceEditAnalysis
        {
            EffectId = command.EffectId,
            CandidateInputsComplete = true,
            CompilerCompletedSuccessfully = true,
            ProjectsAnalyzed = 1,
            ProjectsInScope = 1,
            CurrentErrors = compilerError ? 1 : 0,
        });
        var receipt = await edits.HandleAsync(command, ct);

        // Compiler findings still prevent disk effects, and disabling leaves no trust grant.
        Assert.Equal(compilerError ? SourceEditStatus.NotApplied : SourceEditStatus.Applied, receipt.Status);
        Assert.Equal(compilerError ? 0 : 1, fixture.Commits.Count);
        Assert.Equal(compilerError ? "class Example { }" : "class Changed { }", await File.ReadAllTextAsync(fixture.SourcePath, ct));
        Assert.Equal(MutationApprovalPolicy.ReviewAll, policy.CurrentPolicy);
        Assert.True(binding.YoloMode.TrySetEnabled(false));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => edits.HandleAsync(fixture.Replace("Changed", "Again", false), ct));
    }

    [Fact]
    public async Task YoloChildSourceEditRejectsLinkedEndpointsWhileParentRemainsUnboundedAsync()
    {
        // Use the existing transactional writer with a sibling target outside the child's frozen root.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var binding = new SessionPolicyBinding();
        binding.Publish(new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = fixture.Repository,
            Fingerprint = "yolo-child-link-test",
            MaximumTrust = RepositoryTrustLevel.TrustedMutation,
        });
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        await fixture.ReopenAsync(ct, mutationPolicy: new MutationApprovalPolicyService(policyBinding: binding));
        var target = Directory.CreateDirectory(Path.Combine(fixture.Repository, "unassigned")).FullName;
        var source = Path.Combine(target, "Target.cs");
        await File.WriteAllTextAsync(source, "class Original { }", ct);
        var allowed = Directory.CreateDirectory(Path.Combine(fixture.Repository, "allowed")).FullName;
        var link = Path.Combine(allowed, "linked");
        try
        {
            await CreateDirectoryLinkAsync(link, target, ct);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"Symbolic-link creation is unavailable: {exception.GetType().Name}.");
        }

        // Reject before materialization or disk effects; an identical parent request has no assignment ceiling.
        try
        {
            var edits = fixture.CreateApplication(policyBinding: binding);
            var command = fixture.Replace("Original", "Changed", false) with
            {
                Instructions = new MutationProposalSet
                {
                    Rationale = "Exercise the child assignment boundary.",
                    Mutations = [new ReplaceTextMutationProposal { RelativePath = "allowed/linked/Target.cs", ExpectedText = "Original", ReplacementText = "Changed" }],
                },
                MutationScope = new MutationPathScope(fixture.Repository, ["allowed"]),
            };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => edits.HandleAsync(command, ct));
            Assert.Equal(0, fixture.Commits.Count);
            Assert.Equal("class Original { }", await File.ReadAllTextAsync(source, ct));
            var receipt = await edits.HandleAsync(command with { EffectId = Guid.NewGuid(), MutationScope = null }, ct);
            Assert.Equal(SourceEditStatus.Applied, receipt.Status);
            Assert.Equal("class Changed { }", await File.ReadAllTextAsync(source, ct));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public void YoloMutationPolicyBypassesExclusionsWithoutChangingEndpointOrGenerationContracts()
    {
        // Bind restrictive authority without touching the filesystem or saving consent.
        var root = Path.GetFullPath(".");
        var binding = new SessionPolicyBinding();
        var authority = new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = root,
            Fingerprint = "yolo-policy-test",
            MutationRoots = [],
            ProhibitedPaths = ["blocked"],
        };
        binding.Publish(authority);
        var policy = new MutationApprovalPolicyService(policyBinding: binding);
        var captured = policy.SecurityPolicy;
        string[] paths = ["AGENTS.md", ".threadsmith/config.json", ".git/config", ".env", "blocked/value.cs"];

        // Permission exclusions and consent return immediately when the session switch is off.
        Assert.True(policy.RequiresApproval(new MutationRiskAssessment()));
        Assert.Throws<MutationPolicyException>(() => policy.ValidatePaths(paths, root));
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        policy.ValidatePaths(paths, root);
        Assert.False(policy.RequiresApproval(new MutationRiskAssessment { HasDeletions = true }));
        policy.ValidatePaths(["../outside.cs", Path.Combine(root, "absolute.cs")], root);
        binding.Publish(authority with { Generation = 2 });
        Assert.Throws<UnauthorizedAccessException>(() => policy.ValidatePolicyGeneration(captured));
        Assert.True(binding.YoloMode.TrySetEnabled(false));
        Assert.True(policy.RequiresApproval(new MutationRiskAssessment()));
        Assert.Throws<MutationPolicyException>(() => policy.ValidatePaths(paths, root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YoloExternalEditRetainsStaleReadProtectionAndRestoresConfinement(bool absolutePath)
    {
        // Arrange an external user-like configuration, with no external grants and exact UTF-16 recovery bytes.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var binding = CreateExternalEditPolicy(fixture.Repository);
        await fixture.ReopenAsync(ct, mutationPolicy: new MutationApprovalPolicyService(policyBinding: binding));
        var application = fixture.CreateApplication(policyBinding: binding);
        var external = Path.GetFullPath("../providers.json", fixture.Repository);
        var target = absolutePath ? external : "../providers.json";
        await File.WriteAllTextAsync(external, "{ \"value\": \"Original\" }\r\n", Encoding.Unicode, ct);
        var original = await File.ReadAllBytesAsync(external, ct);
        var input = new SourceEditInput
        {
            Rationale = "Update the external user configuration.",
            Mutations = [new ReplaceTextMutationProposal { RelativePath = target, ExpectedText = "Original", ReplacementText = "Changed" }],
        };
        var edit = new SourceEditTool(application, TestPromptLoader.Instance);
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        await using var scope = new ToolOperationScope(ct);

        // Keep external reads and edits in the same operation and session policy.
        ToolExecutionContext Context() => new(ToolInvocationId.New(), fixture.SessionId, fixture.RunId, new ToolInvocationContext
        {
            RepositoryPath = fixture.Repository,
            WorkspaceId = fixture.WorkspaceId,
            TrustLevel = RepositoryTrustLevel.TrustedMutation,
            RequestedBy = "model",
            OperationScope = scope,
            PolicyBinding = binding,
        });

        // Normal-mode path confinement returns both before and after the session-only bypass.
        await Assert.ThrowsAsync<MutationPolicyException>(() => edit.ExecuteAsync(input, Context(), ct));
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        await read.ExecuteAsync(new ReadFileInput { Path = external }, Context(), ct);
        var childCommand = fixture.Replace("Original", "Changed", false) with
        {
            Instructions = new MutationProposalSet { Rationale = input.Rationale, Mutations = input.Mutations },
            MutationScope = new(fixture.Repository, ["."]),
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => application.HandleAsync(childCommand, ct));
        var applied = await edit.ExecuteAsync(input, Context(), ct);
        Assert.Equal(SourceEditStatus.Applied, applied.Value.Status);
        Assert.Equal("{ \"value\": \"Changed\" }\r\n", await File.ReadAllTextAsync(external, ct));
        Assert.Equal(original[..2], (await File.ReadAllBytesAsync(external, ct))[..2]);

        // The successful write refreshes this agent's observation, so an external change rejects its next plan.
        await File.WriteAllTextAsync(external, "{ \"value\": \"Original\", \"external\": true }", ct);
        var stale = await edit.ExecuteAsync(input, Context(), ct);
        Assert.Equal(SourceEditStatus.Conflict, stale.Value.Status);
        Assert.Contains("changed or was removed before the edit could be completed", stale.Value.Detail, StringComparison.Ordinal);
        await read.ExecuteAsync(new ReadFileInput { Path = external }, Context(), ct);
        var fresh = await edit.ExecuteAsync(input, Context(), ct);
        Assert.Equal(SourceEditStatus.Applied, fresh.Value.Status);
        Assert.Contains("Changed", await File.ReadAllTextAsync(external, ct), StringComparison.Ordinal);
        Assert.True(binding.YoloMode.TrySetEnabled(false));
        await Assert.ThrowsAsync<MutationPolicyException>(() => edit.ExecuteAsync(input, Context(), ct));
        Assert.Equal(2, fixture.Commits.Count);
    }

    [Fact]
    public async Task YoloExternalLifecycleUsesExistingJournalAndExactRollback()
    {
        // Arrange external endpoints under the fixture's disposable parent, never a real user configuration.
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var binding = CreateExternalEditPolicy(fixture.Repository);
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        await fixture.ReopenAsync(ct, mutationPolicy: new MutationApprovalPolicyService(policyBinding: binding));
        var edits = fixture.CreateApplication(policyBinding: binding);
        var external = Path.GetFullPath("../created.json", fixture.Repository);
        var moved = Path.GetFullPath("../moved.json", fixture.Repository);
        var command = fixture.Replace(string.Empty, string.Empty, false) with
        {
            Instructions = new MutationProposalSet
            {
                Rationale = "Create and relocate an external artifact transactionally.",
                Mutations =
                [
                    new CreateFileMutationProposal { RelativePath = external, Content = new() { Text = "original\r\n", Encoding = FileTextEncoding.Utf8Bom, Newline = FileNewline.CrLf } },
                    new MoveFileMutationProposal { RelativePath = external, DestinationRelativePath = moved },
                ],
            },
        };

        // Creation and relocation share ordinary durable replay rather than a direct external writer.
        var receipt = await edits.HandleAsync(command, ct);
        Assert.Equal(SourceEditStatus.Applied, receipt.Status);
        Assert.False(File.Exists(external));
        Assert.Equal("original\r\n", await File.ReadAllTextAsync(moved, ct));
        var bytes = await File.ReadAllBytesAsync(moved, ct);
        Assert.Equal(SourceEditStatus.Applied, (await edits.HandleAsync(command, ct)).Status);
        Assert.Equal(1, fixture.Commits.Count);

        // Delete the moved artifact through the same durable edit path.
        var deleted = await edits.HandleAsync(
            command with
            {
                EffectId = Guid.NewGuid(),
                Instructions = new MutationProposalSet { Rationale = "Delete the external artifact.", Mutations = [new DeleteFileMutationProposal { RelativePath = moved }] },
            },
            ct);
        Assert.Equal(SourceEditStatus.Applied, deleted.Status);
        Assert.False(File.Exists(moved));

        // The existing rollback restores exact bytes outside the repository too.
        var rollback = await edits.HandleAsync(new RollbackMutationSetCommand(fixture.SessionId, deleted.MutationSetId), ct);
        Assert.False(rollback.Conflicts.HasConflicts);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(moved, ct));
        Assert.Empty(await fixture.Store.GetUnresolvedEffectsAsync(RepositoryIdentity.Create(fixture.Repository), ct));
    }

    private static SessionPolicyBinding CreateExternalEditPolicy(string repository)
    {
        // Create a repository-bound policy for external edit tests.
        var binding = new SessionPolicyBinding();
        binding.Publish(new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = repository,
            Fingerprint = "external-yolo-edit-test",
            MaximumTrust = RepositoryTrustLevel.TrustedMutation,
            MutationRoots = ["."],
        });
        return binding;
    }

    private static async Task CreateDirectoryLinkAsync(string link, string target, CancellationToken cancellationToken)
    {
        // Unix supports unprivileged symbolic links; Windows junctions need no developer-mode grant.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // Reuse the repository's explicit mklink pattern with drained pipes and caller cancellation.
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };

        // Set the junction command arguments in order.
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", Path.GetFullPath(link), Path.GetFullPath(target) })
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        // Start the link command and drain both output streams.
        Assert.True(process.Start());
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Stop the command if cancellation occurs before exit.
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(output, error);
            throw;
        }

        // Check the command result after all process work has completed.
        Assert.True(process.ExitCode == 0, await output + await error);
    }
}
