namespace Threadsmith.CoreRuntime.Tests.Skills;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Threadsmith.Core;
using Threadsmith.Skills;
using Xunit;

/// <summary>Exercises separate agent package integrity and single-assignment contracts.</summary>
public sealed class AgentPackageReaderTests
{
    /// <summary>Verification captures instructions and declarations without creating a skill.</summary>
    [Fact]
    public async Task VerifiedPersonaAndToolsAreCapturedWithoutEnteringSkillCatalog()
    {
        // Arrange
        using var package = new AgentFixture();
        var token = TestContext.Current.CancellationToken;
        var reader = new AgentPackageReader();
        await package.SaveAsync(package.Manifest, token);

        // Act
        var manifest = await reader.ReadAsync(package.Root, token);
        var snapshot = await reader.VerifyAsync(manifest, package.Provenance, token);
        var skills = await new SkillCatalog([new(SkillScope.User, package.Parent, "test")]).RefreshAsync(token);

        // Assert
        Assert.Equal("securityReviewer", snapshot.Identity.AgentId.Value);
        Assert.Equal("Read the assignment.\n", snapshot.Persona);
        Assert.Equal(["read_file"], snapshot.Requirements.RequiredTools);
        Assert.Equal(["write_file", "edit_source", "run_process"], snapshot.Requirements.OptionalTools);
        Assert.Empty(skills.Candidates);
    }

    /// <summary>Persona, identity, and authority declarations participate in exact package identity.</summary>
    [Fact]
    public async Task DigestCoversPersonaIdentityAndToolDeclarations()
    {
        using var package = new AgentFixture();
        var token = TestContext.Current.CancellationToken;
        var reader = new AgentPackageReader();
        await package.SaveAsync(package.Manifest, token);
        var original = await reader.ReadAsync(package.Root, token);
        var first = AgentPackageReader.ComputeDigest(original);

        // A correctly redeclared persona still invalidates the discovered package identity.
        var bytes = Encoding.UTF8.GetBytes("Changed persona.\n");
        await File.WriteAllBytesAsync(Path.Combine(package.Root, "persona.md"), bytes, token);
        var changed = original with { Assets = [original.Assets[0] with { Bytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) }] };
        await package.SaveAsync(changed, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.VerifyAsync(original, package.Provenance, token));
        var verified = await reader.VerifyAsync(changed, package.Provenance, token);
        Assert.NotEqual(first, verified.Identity.Digest.Value);

        var tools = changed with { Requirements = changed.Requirements with { RequiredTools = ["search"] } };
        Assert.NotEqual(verified.Identity.Digest.Value, AgentPackageReader.ComputeDigest(tools));
        Assert.NotEqual(first, AgentPackageReader.ComputeDigest(original with { AgentId = new("SecurityReviewer") }));
    }

    /// <summary>Both size changes and same-size content changes fail integrity verification.</summary>
    [Theory]
    [InlineData("wrong length")]
    [InlineData("same size bad hash")]
    public async Task IntegrityRejectsChangedPersona(string tamper)
    {
        using var package = new AgentFixture();
        var token = TestContext.Current.CancellationToken;
        var reader = new AgentPackageReader();
        await package.SaveAsync(package.Manifest, token);
        var manifest = await reader.ReadAsync(package.Root, token);
        var text = tamper == "wrong length" ? "short" : new string('x', checked((int)manifest.Assets[0].Bytes));
        await File.WriteAllTextAsync(Path.Combine(package.Root, "persona.md"), text, token);

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.VerifyAsync(manifest, package.Provenance, token));
    }

    /// <summary>Metadata discovery cannot substitute for complete asset verification.</summary>
    [Fact]
    public async Task MissingPersonaAndUndeclaredFilesAreRejected()
    {
        using var package = new AgentFixture();
        var token = TestContext.Current.CancellationToken;
        var reader = new AgentPackageReader();
        await package.SaveAsync(package.Manifest, token);
        File.Delete(Path.Combine(package.Root, "persona.md"));

        // Discovery remains metadata-only, but verification cannot succeed without the persona.
        var manifest = await reader.ReadAsync(package.Root, token);
        await Assert.ThrowsAnyAsync<IOException>(() => reader.VerifyAsync(manifest, package.Provenance, token));
        await File.WriteAllTextAsync(Path.Combine(package.Root, "persona.md"), "Read the assignment.\n", token);
        await File.WriteAllTextAsync(Path.Combine(package.Root, "undeclared.md"), "not declared", token);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.VerifyAsync(manifest, package.Provenance, token));
    }

    /// <summary>Agents reject behavior that requires a workflow runner or skill result envelope.</summary>
    [Theory]
    [InlineData("second procedure")]
    [InlineData("dependency")]
    [InlineData("repetition")]
    [InlineData("result envelope")]
    public async Task WorkflowBehaviorIsRejected(string behavior)
    {
        using var package = new AgentFixture();
        var token = TestContext.Current.CancellationToken;
        var step = package.Manifest.Workflow.Steps[0];
        var steps = behavior switch
        {
            "second procedure" => new[] { step, step with { StepId = "second" } },
            "dependency" => [step with { DependsOn = ["other"] }],
            "repetition" => [step with { MaximumIterations = 2 }],
            _ => [step with { ResponseProperty = "response" }],
        };
        await package.SaveAsync(package.Manifest with { Workflow = package.Manifest.Workflow with { Steps = steps } }, token);

        await Assert.ThrowsAsync<InvalidDataException>(() => new AgentPackageReader().ReadAsync(package.Root, token));
    }

    /// <summary>Missing, unbounded, and invalid selectors or persona declarations fail closed.</summary>
    [Fact]
    public async Task IdentityAndPersonaDeclarationsFailClosed()
    {
        using var package = new AgentFixture();
        var token = TestContext.Current.CancellationToken;
        var reader = new AgentPackageReader();

        // Missing and invalid identities are separate from missing instruction declarations.
        await package.SaveAsync(package.Manifest, token);
        var path = Path.Combine(package.Root, "agent.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!.AsObject();
        json.Remove("agentId");
        await File.WriteAllTextAsync(path, json.ToJsonString(), token);
        await Assert.ThrowsAsync<JsonException>(() => reader.ReadAsync(package.Root, token));
        await package.SaveAsync(package.Manifest with { AgentId = new("../escape") }, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(package.Root, token));
        await package.SaveAsync(package.Manifest with { AgentId = new(new string('a', 129)) }, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(package.Root, token));
        var step = package.Manifest.Workflow.Steps[0] with { InstructionAsset = null };
        await package.SaveAsync(package.Manifest with { Workflow = package.Manifest.Workflow with { Steps = [step] } }, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(package.Root, token));
    }

    /// <summary>Package assets cannot traverse outside their declared root.</summary>
    [Fact]
    public async Task ConfinedAssetsCannotTraverseOutsideThePackage()
    {
        using var package = new AgentFixture();
        var token = TestContext.Current.CancellationToken;
        var outside = package.Manifest.Assets[0] with { Path = "../persona.md" };
        await package.SaveAsync(package.Manifest with { Assets = [outside] }, token);

        await Assert.ThrowsAsync<InvalidDataException>(() => new AgentPackageReader().ReadAsync(package.Root, token));
    }

    private sealed class AgentFixture : IDisposable
    {
        private static readonly JsonSerializerOptions _options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        public AgentFixture()
        {
            Parent = Path.Combine(Path.GetTempPath(), "threadsmith-agent-tests", Guid.NewGuid().ToString("N"));
            Root = Path.Combine(Parent, "package");
            Directory.CreateDirectory(Root);
            var persona = Encoding.UTF8.GetBytes("Read the assignment.\n");
            File.WriteAllBytes(Path.Combine(Root, "persona.md"), persona);
            Manifest = new()
            {
                AgentId = new("securityReviewer"),
                PackageId = "example.agent",
                Version = "1.0.0",
                DisplayName = "Example",
                Description = "Read one assignment.",
                Publisher = "Example",
                License = "Apache-2.0",
                Assets = [new() { Path = "persona.md", Bytes = persona.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(persona)), Kind = "instructions" }],
                Requirements = new()
                {
                    MinimumHostVersion = "1.0.0",
                    MaximumHostVersion = "1.999.999",
                    RequiredTools = ["read_file"],
                    OptionalTools = ["write_file", "edit_source", "run_process"],
                    InheritAvailableTools = true,
                },
                Workflow = new()
                {
                    WorkflowId = "assignment",
                    Steps = [new() { StepId = "assignment", Kind = SkillWorkflowStepKind.InvokeProcedure, InstructionAsset = "persona.md" }],
                },
            };
        }

        public string Parent { get; }

        public string Root { get; }

        public AgentManifestMetadata Manifest { get; }

        public SkillPackageProvenance Provenance => new()
        {
            Scope = SkillScope.User,
            Source = "test",
            PackageRoot = Root,
            DiscoveredAt = DateTimeOffset.UnixEpoch,
        };

        public Task SaveAsync(AgentManifestMetadata manifest, CancellationToken cancellationToken)
        {
            return File.WriteAllTextAsync(Path.Combine(Root, "agent.json"), JsonSerializer.Serialize(manifest, _options), cancellationToken);
        }

        public void Dispose()
        {
            Directory.Delete(Parent, recursive: true);
        }
    }
}
