namespace Threadsmith.CoreRuntime.Tests.Skills;

using System.Security.Cryptography;
using System.Text;
using Threadsmith.Core;
using Threadsmith.Skills;
using Xunit;

/// <summary>Integration checks for deployed agent packages and preserved role bytes.</summary>
public sealed class ShippedAgentPackageTests
{
    private static readonly Dictionary<string, string> _personaHashes = new(StringComparer.Ordinal)
    {
        ["explorer"] = "ce0be83a6507fea3f9ccf70b4081b3a068b5018a3eb75a714d653683a36f3003",
        ["implementer"] = "623b925a9f5ec9271fe3353296e6d0917597a5b68bbe0304a9ed0ff4b7553bcf",
        ["securityReviewer"] = "4f2756defca0a81983a9521883f771c8203df60208d46b9d7518fe6107ba5cab",
        ["testReviewer"] = "7a4ec5390d7c69b38d1eaa7a1eba906e5381c2a89cc02e79b4544161567537af",
        ["performanceReviewer"] = "2924d28c96a7a2066c91cc54561d5f5e7bfffeff5842f05ddd2ee1a984b832cf",
        ["architectureReviewer"] = "9634a152423fa8bfe49e3d1823981da2300da2bdcbbaba83a60ee29dc0151da1",
        ["bugReviewer"] = "e5b9835fdf5a67f39cbb8758a5fb85be42cf73e5917a26b9bec60352d17add9a",
    };

    /// <summary>Validates the shipped catalog and existing native skill payload.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ShippedPackagesPreservePersonasAndOptionalTools()
    {
        // An explicit payload path lets the same checks inspect a clean application publish.
        var payload = Environment.GetEnvironmentVariable("THREADSMITH_TEST_APP_PAYLOAD") ?? AppContext.BaseDirectory;
        using var fixture = new Fixture(payload);
        using var catalog = fixture.CreateCatalog();
        var cancellationToken = TestContext.Current.CancellationToken;

        var candidates = await catalog.HandleAsync(new ListAgentsCommand(), cancellationToken);

        Assert.Equal(_personaHashes.Keys.Order(StringComparer.Ordinal), candidates.Select(item => item.AgentId.Value).Order(StringComparer.Ordinal));
        foreach (var candidate in candidates)
        {
            Assert.True(candidate.Enabled, candidate.Reason);
            Assert.Equal(SkillVerificationState.Maintained, candidate.Verification);
            var snapshot = await catalog.ResolveAsync(candidate.AgentId, cancellationToken);
            Assert.Equal(_personaHashes[candidate.AgentId.Value], Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot.Persona))));

            // Explorer cannot write; only Implementer can request source edits.
            string[] expectedTools = candidate.AgentId.Value switch
            {
                "explorer" => ["run_process"],
                "implementer" => ["write_file", "edit_source", "run_process"],
                _ => ["write_file", "run_process"],
            };
            Assert.Equal(expectedTools, snapshot.Requirements.OptionalTools);
            Assert.Empty(snapshot.Requirements.RequiredTools);
            Assert.True(snapshot.Requirements.InheritAvailableTools);
            await catalog.RevalidateAsync(snapshot, cancellationToken);
        }

        // Existing native skills remain part of the payload, separate from agents.
        var skills = await new SkillCatalog([new(SkillScope.Maintained, Path.Combine(payload, "MaintainedSkills"), "application:skills", IsMaintained: true)])
            .RefreshAsync(cancellationToken);
        Assert.Contains(skills.Candidates, candidate => candidate.Metadata.SkillId.Value == "review");
    }

    /// <summary>Refuses missing or changed installed personas despite a valid same-ID user package.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task BrokenShippedPersonaDoesNotFallBackToUserPackage(bool remove)
    {
        var payload = Environment.GetEnvironmentVariable("THREADSMITH_TEST_APP_PAYLOAD") ?? AppContext.BaseDirectory;
        using var fixture = new Fixture(payload);
        var cancellationToken = TestContext.Current.CancellationToken;
        Fixture.CopyPackage(Path.Combine(fixture.MaintainedRoot, "explorer"), Path.Combine(fixture.UserRoot, "explorer"));
        using var catalog = fixture.CreateCatalog();
        var original = await catalog.ResolveAsync(new("explorer"), cancellationToken);

        // Damage only the private disposable copy after a successful selection.
        var personaPath = Path.Combine(fixture.MaintainedRoot, "explorer", "persona.md");
        if (remove)
        {
            File.Delete(personaPath);
        }
        else
        {
            await File.WriteAllTextAsync(personaPath, "changed persona", cancellationToken);
        }

        var verified = await catalog.HandleAsync(new VerifyAgentCommand(new("explorer")), cancellationToken);
        Assert.Equal(SkillVerificationState.Invalid, verified.Verification);
        Assert.False(verified.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ResolveAsync(new("explorer"), cancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RevalidateAsync(original, cancellationToken));
        var candidates = await catalog.RefreshAsync(cancellationToken);
        Assert.False(Assert.Single(candidates, candidate => candidate.Provenance.Scope == SkillScope.User).Selectable);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "threadsmith-shipped-agents", Guid.NewGuid().ToString("N"));

        public Fixture(string payload)
        {
            Directory.CreateDirectory(_root);
            foreach (var package in Directory.EnumerateDirectories(Path.Combine(payload, "agents")))
            {
                CopyPackage(package, Path.Combine(MaintainedRoot, Path.GetFileName(package)));
            }
        }

        public string MaintainedRoot => Path.Combine(_root, "agents");

        public string UserRoot => Path.Combine(_root, "user");

        public static void CopyPackage(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            File.Copy(Path.Combine(source, "agent.json"), Path.Combine(destination, "agent.json"));
            File.Copy(Path.Combine(source, "persona.md"), Path.Combine(destination, "persona.md"));
        }

        public AgentCatalog CreateCatalog() => new(
            [
                new(SkillScope.Maintained, MaintainedRoot, "application:agents", IsMaintained: true),
                new(SkillScope.User, UserRoot, "user:agents"),
            ],
            Path.Combine(_root, "agent-policy.json"));

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
