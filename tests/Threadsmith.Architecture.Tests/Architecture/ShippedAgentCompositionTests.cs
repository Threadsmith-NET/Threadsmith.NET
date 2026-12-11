namespace Threadsmith.Architecture.Tests.Architecture;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Threadsmith.App;
using Threadsmith.Core;
using Xunit;

/// <summary>Checks deployed agents through the same catalog composition phase as application startup.</summary>
[Collection("Security policy environment")]
public sealed class ShippedAgentCompositionTests
{
    /// <summary>Installation discovery is independent of cwd and uses isolated user policy.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplicationCatalogVerifiesPayloadFromAnotherWorkingDirectory()
    {
        // The explicit payload override is used by the clean-publish acceptance invocation.
        var payload = Path.GetFullPath(Environment.GetEnvironmentVariable("THREADSMITH_TEST_APP_PAYLOAD") ?? AppContext.BaseDirectory);
        var root = Path.Combine(Path.GetTempPath(), "threadsmith-agent-composition", Guid.NewGuid().ToString("N"));
        var previousDirectory = Environment.CurrentDirectory;
        var previousState = Environment.GetEnvironmentVariable("THREADSMITH_STATE_ROOT");
        Directory.CreateDirectory(root);
        try
        {
            var repository = Directory.CreateDirectory(Path.Combine(root, "repository")).FullName;
            Environment.CurrentDirectory = repository;
            Environment.SetEnvironmentVariable("THREADSMITH_STATE_ROOT", Path.Combine(root, "state"));
            var paths = ConfigurationBootstrap.ResolvePaths(null);
            using var configuration = new ConfigurationManager();
            using var catalog = ApplicationComposition.CreateAgentCatalog(configuration, paths.RepositoryRoot, payload, new(), new());
            var cancellationToken = TestContext.Current.CancellationToken;

            // Exercise real management verification and delegation selection, not metadata alone.
            await catalog.RefreshAsync(cancellationToken);
            var candidates = await catalog.HandleAsync(new ListAgentsCommand(), cancellationToken);
            string[] ids = ["explorer", "implementer", "securityReviewer", "testReviewer", "performanceReviewer", "architectureReviewer", "bugReviewer"];
            Assert.Equal(ids.Order(StringComparer.Ordinal), candidates.Select(candidate => candidate.AgentId.Value).Order(StringComparer.Ordinal));
            foreach (var candidate in candidates)
            {
                Assert.Equal(Path.Combine(payload, "agents", candidate.AgentId.Value), candidate.Provenance.PackageRoot);
                var verified = await catalog.HandleAsync(new VerifyAgentCommand(candidate.AgentId), cancellationToken);
                Assert.True(verified.Enabled, verified.Reason);
                Assert.Equal(SkillVerificationState.Maintained, verified.Verification);
                var snapshot = await catalog.ResolveAsync(candidate.AgentId, cancellationToken);
                var bytes = await File.ReadAllBytesAsync(Path.Combine(candidate.Provenance.PackageRoot, "persona.md"), cancellationToken);
                Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(Encoding.UTF8.GetBytes(snapshot.Persona)));

                // Explorer cannot write; only Implementer can request source edits.
                string[] expectedTools = candidate.AgentId.Value switch
                {
                    "explorer" => ["run_process"],
                    "implementer" => ["write_file", "edit_source", "run_process"],
                    _ => ["write_file", "run_process"],
                };
                Assert.Equal(expectedTools, snapshot.Requirements.OptionalTools);
                Assert.Empty(snapshot.Requirements.RequiredTools);
                await catalog.RevalidateAsync(snapshot, cancellationToken);
            }

            // A root-composition error must not allow a user package to replace a reserved ID.
            var userPackage = Path.Combine(root, "state", "profile", ".threadsmith", "agents", "explorer");
            Directory.CreateDirectory(userPackage);
            File.Copy(Path.Combine(payload, "agents", "explorer", "agent.json"), Path.Combine(userPackage, "agent.json"));
            File.Copy(Path.Combine(payload, "agents", "explorer", "persona.md"), Path.Combine(userPackage, "persona.md"));
            var refreshed = await catalog.RefreshAsync(cancellationToken);
            Assert.False(Assert.Single(refreshed, candidate => candidate.Provenance.Scope == SkillScope.User).Selectable);

            // Install the published documentation example unchanged, so stale lengths/hashes fail verification.
            var authoring = (await File.ReadAllTextAsync(Path.Combine(payload, "ThreadsmithDocs", "docs", "agent-authoring.md"), cancellationToken))
                .Replace("\r\n", "\n", StringComparison.Ordinal);
            var persona = authoring.Split("```text\n", 2, StringSplitOptions.None)[1].Split("```", 2, StringSplitOptions.None)[0];
            var manifestJson = authoring.Split("```json\n", 2, StringSplitOptions.None)[1].Split("```", 2, StringSplitOptions.None)[0];
            var userRoot = Path.GetDirectoryName(userPackage)!;
            foreach (var (scope, source, id) in new[]
            {
                (SkillScope.User, userRoot, "clarityReviewer"),
                (SkillScope.Repository, Path.Combine(repository, ".threadsmith", "agents"), "repositoryClarity"),
            })
            {
                var package = Directory.CreateDirectory(Path.Combine(source, id)).FullName;
                var manifest = JsonNode.Parse(manifestJson)!;
                manifest["agentId"]!["value"] = id;
                await File.WriteAllTextAsync(Path.Combine(package, "agent.json"), manifest.ToJsonString(), cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(package, "persona.md"), persona, new UTF8Encoding(false), cancellationToken);
                var discovered = Assert.Single(await catalog.RefreshAsync(cancellationToken), item => item.AgentId.Value == id);
                Assert.Equal(scope, discovered.Provenance.Scope);
                var verified = await catalog.HandleAsync(new VerifyAgentCommand(new(id), discovered), cancellationToken);
                Assert.False(verified.Enabled);
                Assert.NotEqual(SkillVerificationState.Invalid, verified.Verification);
                Assert.True((await catalog.HandleAsync(new SetAgentEnabledCommand(new(id), true, verified), cancellationToken)).Enabled);
                Assert.Equal(persona, (await catalog.ResolveAsync(new(id), cancellationToken)).Persona);

                // Valid replacement bytes are still a new approval identity, including after catalog restart.
                var changedPersona = persona + "Report uncertainty.\n";
                var bytes = Encoding.UTF8.GetBytes(changedPersona);
                manifest["assets"]![0]!["bytes"] = bytes.Length;
                manifest["assets"]![0]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                await File.WriteAllTextAsync(Path.Combine(package, "agent.json"), manifest.ToJsonString(), cancellationToken);
                await File.WriteAllBytesAsync(Path.Combine(package, "persona.md"), bytes, cancellationToken);
                using var restarted = ApplicationComposition.CreateAgentCatalog(configuration, paths.RepositoryRoot, payload, new(), new());
                await restarted.RefreshAsync(cancellationToken);
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ResolveAsync(new(id), cancellationToken));
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.HandleAsync(new SetAgentEnabledCommand(new(id), true, verified), cancellationToken));
                var changed = await restarted.HandleAsync(new VerifyAgentCommand(new(id)), cancellationToken);
                Assert.False(changed.Enabled);
                Assert.NotEqual(verified.Identity?.Digest, changed.Identity?.Digest);
                Assert.True((await restarted.HandleAsync(new SetAgentEnabledCommand(new(id), true, changed), cancellationToken)).Enabled);
                Assert.Equal(changedPersona, (await restarted.ResolveAsync(new(id), cancellationToken)).Persona);
            }

            Assert.True(File.Exists(Path.Combine(root, "state", "profile", ".threadsmith", "agent-policy.json")));
            Assert.False(File.Exists(Path.Combine(repository, ".threadsmith", "agent-policy.json")));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
            Environment.SetEnvironmentVariable("THREADSMITH_STATE_ROOT", previousState);
            Directory.Delete(root, recursive: true);
        }
    }
}
