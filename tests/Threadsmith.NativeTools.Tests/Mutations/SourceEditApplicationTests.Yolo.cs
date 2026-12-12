namespace Threadsmith.NativeTools.Tests.Mutations;

using Threadsmith.Core;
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
        Assert.Throws<MutationPolicyException>(() => policy.ValidatePaths(["../outside.cs"], root));
        Assert.Throws<MutationPolicyException>(() => policy.ValidatePaths([Path.Combine(root, "absolute.cs")], root));
        binding.Publish(authority with { Generation = 2 });
        Assert.Throws<UnauthorizedAccessException>(() => policy.ValidatePolicyGeneration(captured));
        Assert.True(binding.YoloMode.TrySetEnabled(false));
        Assert.True(policy.RequiresApproval(new MutationRiskAssessment()));
        Assert.Throws<MutationPolicyException>(() => policy.ValidatePaths(paths, root));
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
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", Path.GetFullPath(link), Path.GetFullPath(target) })
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        Assert.True(process.Start());
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(output, error);
            throw;
        }

        Assert.True(process.ExitCode == 0, await output + await error);
    }
}
