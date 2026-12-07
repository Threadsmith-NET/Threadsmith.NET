namespace Threadsmith.CoreRuntime.Tests.Skills;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Threadsmith.Core;
using Threadsmith.Skills;
using Xunit;

/// <summary>Checks bounded discovery and durable, exact agent authorization using isolated packages.</summary>
public sealed class AgentCatalogTests
{
    /// <summary>Metadata listing neither opens persona files nor imports agents as skills.</summary>
    [Fact]
    public async Task DiscoveryIsMetadataOnlyAndRejectsReservedClaimsAndCollisions()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.AddAsync(SkillScope.Maintained, "explorer", token);
        await fixture.AddAsync(SkillScope.User, "explorer", token);
        await fixture.AddAsync(SkillScope.User, "custom", token);
        await fixture.AddAsync(SkillScope.Repository, "custom", token);
        await fixture.AddAsync(SkillScope.Repository, "unique", token);
        File.Delete(Path.Combine(fixture.Package(SkillScope.Repository, "unique"), "persona.md"));
        using var catalog = fixture.Create();

        var candidates = await catalog.RefreshAsync(token);

        Assert.Equal(5, candidates.Count);
        Assert.True(Assert.Single(candidates, item => item.Provenance.Scope == SkillScope.Maintained).Selectable);
        Assert.False(Assert.Single(candidates, item => item.AgentId.Value == "explorer" && item.Provenance.Scope == SkillScope.User).Selectable);
        Assert.All(candidates.Where(item => item.AgentId.Value == "custom"), item => Assert.False(item.Selectable));
        Assert.True(Assert.Single(candidates, item => item.AgentId.Value == "unique").Selectable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ResolveAsync(new("custom"), token));
        Assert.Equal(SkillVerificationState.Invalid, (await catalog.HandleAsync(new VerifyAgentCommand(new("unique")), token)).Verification);
        var skills = await new SkillCatalog(fixture.Sources).RefreshAsync(token);
        Assert.Empty(skills.Candidates);
    }

    /// <summary>Targeted package actions and their UI refresh preserve the full review roster.</summary>
    [Fact]
    public async Task TargetedActionsPreserveUnchangedReviewers()
    {
        // Start with the same verified five-role roster advertised by the review skill.
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        string[] roles = ["architectureReviewer", "bugReviewer", "performanceReviewer", "securityReviewer", "testReviewer"];
        foreach (var role in roles)
        {
            await fixture.AddAsync(SkillScope.Maintained, role, token);
        }

        using var catalog = fixture.Create();
        await catalog.HandleAsync(new ListAgentsCommand(), token);
        var architecture = new AgentId(roles[0]);

        // A package-manager toggle is followed by a lookup of just the affected row.
        await catalog.HandleAsync(new SetAgentEnabledCommand(architecture, false), token);
        await catalog.HandleAsync(new ListAgentsCommand(architecture), token);
        Assert.Equal(roles.Skip(1), catalog.Snapshot.Where(agent => agent.Enabled).Select(agent => agent.AgentId.Value));

        // A child selection followed by another filtered lookup keeps all five enabled peers visible.
        await catalog.HandleAsync(new SetAgentEnabledCommand(architecture, true), token);
        await catalog.ResolveAsync(architecture, token);
        await catalog.HandleAsync(new ListAgentsCommand(architecture), token);
        Assert.Equal(roles, catalog.Snapshot.Where(agent => agent.Enabled).Select(agent => agent.AgentId.Value));
    }

    /// <summary>Exact approval and disablement survive restart without sharing skill decisions.</summary>
    [Fact]
    public async Task ExactDecisionsPersistSeparatelyAndDisableSurvivesRestart()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.AddAsync(SkillScope.User, "manage", token);
        using (var catalog = fixture.Create())
        {
            var verified = await catalog.HandleAsync(new VerifyAgentCommand(new("manage")), token);
            Assert.False(verified.Enabled);
            Assert.False(File.Exists(fixture.PolicyPath));
            Assert.True((await catalog.HandleAsync(new SetAgentEnabledCommand(new("manage"), true, verified), token)).Enabled);
        }

        using (var restarted = fixture.Create())
        {
            Assert.True(Assert.Single(await restarted.HandleAsync(new ListAgentsCommand(), token)).Enabled);
            Assert.False((await restarted.HandleAsync(new SetAgentEnabledCommand(new("manage"), false), token)).Enabled);
        }

        using (var restarted = fixture.Create())
        {
            Assert.False(Assert.Single(await restarted.HandleAsync(new ListAgentsCommand(), token)).Enabled);
            await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ResolveAsync(new("manage"), token));
        }

        var skills = new FileSkillTrustPolicyProvider(Path.Combine(fixture.Root, "skill-policy.json"), new());
        Assert.Empty(skills.Snapshot.EnabledSelectors);
        Assert.Empty(skills.Snapshot.AllowlistedDigests);
        File.Copy(fixture.PolicyPath, Path.Combine(fixture.Root, "skill-policy.json"));
        File.Delete(fixture.PolicyPath);
        using var withoutAgentPolicy = fixture.Create();
        Assert.False(Assert.Single(await withoutAgentPolicy.HandleAsync(new ListAgentsCommand(), token)).Enabled);
    }

    /// <summary>Changed bytes and redeclared digests cannot inherit the old approval.</summary>
    [Fact]
    public async Task TamperRedeclarationAndStaleRowsCannotReuseApproval()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.AddAsync(SkillScope.User, "custom", token);
        using var catalog = fixture.Create();
        var approved = await catalog.HandleAsync(new SetAgentEnabledCommand(new("custom"), true), token);
        var frozen = await catalog.ResolveAsync(new("custom"), token);

        await File.WriteAllTextAsync(Path.Combine(fixture.Package(SkillScope.User, "custom"), "persona.md"), "tampered", token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ResolveAsync(new("custom"), token));
        await fixture.AddAsync(SkillScope.User, "custom", token, "Changed and redeclared persona.\n");
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.HandleAsync(new SetAgentEnabledCommand(new("custom"), true, approved), token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RevalidateAsync(frozen, token));
        using var restarted = fixture.Create();
        Assert.False(Assert.Single(await restarted.HandleAsync(new ListAgentsCommand(), token)).Enabled);
    }

    /// <summary>Deny wins over maintained trust and enumeration budgets count non-package directories.</summary>
    [Fact]
    public async Task DenyPrecedesMaintainedTrustAndDirectoryEnumerationIsBounded()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.AddAsync(SkillScope.Maintained, "explorer", token);
        using var catalog = fixture.Create(new() { DeniedSkillIds = new HashSet<string>(StringComparer.Ordinal) { "explorer" } });

        var refused = await catalog.HandleAsync(new VerifyAgentCommand(new("explorer")), token);
        Assert.Equal(SkillVerificationState.Revoked, refused.Verification);
        Assert.False(refused.Enabled);
        Assert.False((await catalog.HandleAsync(new SetAgentEnabledCommand(new("explorer"), true), token)).Enabled);
        Assert.False(File.Exists(fixture.PolicyPath));
        Directory.CreateDirectory(Path.Combine(fixture.Source(SkillScope.Maintained), "not-a-package"));
        using var bounded = fixture.Create(options: new() { MaximumPackages = 1 });
        await Assert.ThrowsAsync<InvalidDataException>(() => bounded.RefreshAsync(token));
    }

    /// <summary>Management verbs are legal IDs and narrow lookup does not conceal conflicts.</summary>
    [Fact]
    public async Task VerbNamedSelectorsRemainSelectableAndFilteredLookupKeepsCollisions()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        foreach (var id in new[] { "verify", "enable", "disable", "manage" })
        {
            await fixture.AddAsync(SkillScope.User, id, token);
        }

        using var catalog = fixture.Create();
        foreach (var id in new[] { "verify", "enable", "disable", "manage" })
        {
            Assert.False((await catalog.HandleAsync(new VerifyAgentCommand(new(id)), token)).Enabled);
            Assert.True((await catalog.HandleAsync(new SetAgentEnabledCommand(new(id), true), token)).Enabled);
            Assert.False((await catalog.HandleAsync(new SetAgentEnabledCommand(new(id), false), token)).Enabled);
        }

        Assert.Single(await catalog.HandleAsync(new ListAgentsCommand(new("manage")), token));
        await fixture.AddAsync(SkillScope.Repository, "manage", token);
        var conflicts = await catalog.HandleAsync(new ListAgentsCommand(new("manage")), token);
        Assert.Equal(2, conflicts.Count);
        Assert.All(conflicts, candidate => Assert.False(candidate.Selectable));
    }

    /// <summary>A trusted signature never enables a changed package under its predecessor's approval.</summary>
    [Fact]
    public async Task TrustedSignerStillRequiresFreshExactApprovalAfterRestart()
    {
        using var fixture = new Fixture();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var token = TestContext.Current.CancellationToken;
        var policy = new SkillTrustPolicySnapshot
        {
            TrustedSignerPublicKeys = new Dictionary<string, string> { ["test-signer"] = key.ExportSubjectPublicKeyInfoPem() },
        };
        await fixture.AddAsync(SkillScope.User, "signed", token);
        await fixture.SignAsync("signed", key, token);
        using (var catalog = fixture.Create(policy))
        {
            var verified = await catalog.HandleAsync(new VerifyAgentCommand(new("signed")), token);
            Assert.Equal(SkillVerificationState.SignedTrusted, verified.Verification);
            Assert.False(verified.Enabled);
            Assert.True((await catalog.HandleAsync(new SetAgentEnabledCommand(new("signed"), true), token)).Enabled);
        }

        // Replace both the persona declaration and signature; signer trust must not widen exact approval.
        await fixture.AddAsync(SkillScope.User, "signed", token, "Changed signed persona.\n");
        await fixture.SignAsync("signed", key, token);
        using var restarted = fixture.Create(policy);
        var changed = await restarted.HandleAsync(new VerifyAgentCommand(new("signed")), token);
        Assert.Equal(SkillVerificationState.SignedTrusted, changed.Verification);
        Assert.False(changed.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ResolveAsync(new("signed"), token));
        Assert.True((await restarted.HandleAsync(new SetAgentEnabledCommand(new("signed"), true), token)).Enabled);
        Assert.Equal("Changed signed persona.\n", (await restarted.ResolveAsync(new("signed"), token)).Persona);
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly JsonSerializerOptions _json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "threadsmith-agent-catalog-tests", Guid.NewGuid().ToString("N"));

        public string PolicyPath => Path.Combine(Root, "agent-policy.json");

        public SkillCatalogSource[] Sources =>
        [
            new(SkillScope.Maintained, Source(SkillScope.Maintained), "application:agents", IsMaintained: true),
            new(SkillScope.User, Source(SkillScope.User), "user:agents"),
            new(SkillScope.Repository, Source(SkillScope.Repository), "repository:agents", IsRepositoryControlled: true),
        ];

        public string Source(SkillScope scope) => Path.Combine(Root, scope.ToString());

        public string Package(SkillScope scope, string id) => Path.Combine(Source(scope), id);

        public AgentCatalog Create(SkillTrustPolicySnapshot? policy = null, SkillCatalogOptions? options = null)
            => new(Sources, PolicyPath, policy, options);

        public async Task AddAsync(SkillScope scope, string id, CancellationToken cancellationToken, string persona = "Read the assignment.\n")
        {
            var root = Package(scope, id);
            Directory.CreateDirectory(root);
            var bytes = Encoding.UTF8.GetBytes(persona);
            await File.WriteAllBytesAsync(Path.Combine(root, "persona.md"), bytes, cancellationToken);
            var manifest = new AgentManifestMetadata
            {
                AgentId = new(id), PackageId = "test." + id, Version = "1.0.0", DisplayName = id,
                Description = "Review one assignment.", Publisher = "test", License = "Apache-2.0",
                Assets = [new() { Path = "persona.md", Bytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), Kind = "instructions" }],
                Requirements = new() { MinimumHostVersion = "1.0.0", MaximumHostVersion = "1.999.999" },
                Workflow = new()
                {
                    WorkflowId = "assignment",
                    Steps = [new() { StepId = "assignment", Kind = SkillWorkflowStepKind.InvokeProcedure, InstructionAsset = "persona.md" }],
                },
            };
            await File.WriteAllTextAsync(Path.Combine(root, "agent.json"), JsonSerializer.Serialize(manifest, _json), cancellationToken);
        }

        public async Task SignAsync(string id, ECDsa key, CancellationToken cancellationToken)
        {
            var root = Package(SkillScope.User, id);
            var manifest = await new AgentPackageReader().ReadAsync(root, cancellationToken);
            var signature = key.SignHash(Convert.FromHexString(AgentPackageReader.ComputeDigest(manifest)), DSASignatureFormat.Rfc3279DerSequence);
            manifest = manifest with
            {
                Signature = new() { SignerId = "test-signer", Algorithm = "ecdsa-p256-sha256", Signature = Convert.ToBase64String(signature) },
            };
            await File.WriteAllTextAsync(Path.Combine(root, "agent.json"), JsonSerializer.Serialize(manifest, _json), cancellationToken);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
