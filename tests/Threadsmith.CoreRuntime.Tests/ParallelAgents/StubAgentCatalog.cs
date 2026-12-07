namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using Threadsmith.Core;

/// <summary>In-memory external package authority for delegation unit tests.</summary>
internal sealed class StubAgentCatalog : IAgentCatalog
{
    internal StubAgentCatalog()
    {
        foreach (var role in Enum.GetValues<AgentRole>())
        {
            var id = AgentRoleNames.GetName(role);
            Packages.Add(id, CreatePackage(id));
        }
    }

    public IReadOnlyList<AgentCatalogCandidate> Snapshot => Packages.Values.Select(package => new AgentCatalogCandidate
    {
        AgentId = package.Identity.AgentId,
        Identity = package.Identity,
        Provenance = package.Provenance,
        DisplayName = package.Identity.AgentId.Value,
        Description = package.Description,
        Verification = SkillVerificationState.DigestAllowlisted,
        Enabled = !Disabled.Contains(package.Identity.AgentId.Value),
        Selectable = true,
        Reason = "Fixture authority.",
    }).ToArray();

    internal Dictionary<string, AgentVerifiedSnapshot> Packages { get; } = new(StringComparer.Ordinal);

    internal HashSet<string> Disabled { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<AgentCatalogCandidate>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Snapshot);
    }

    public Task<AgentVerifiedSnapshot> ResolveAsync(AgentId agentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Disabled.Contains(agentId.Value) || !Packages.TryGetValue(agentId.Value, out var package))
        {
            throw new InvalidOperationException("Fixture package unavailable: " + agentId.Value);
        }

        return Task.FromResult(package);
    }

    public async Task RevalidateAsync(AgentVerifiedSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        var current = await ResolveAsync(snapshot.Identity.AgentId, cancellationToken);
        if (current != snapshot)
        {
            throw new InvalidOperationException("Fixture package changed.");
        }
    }

    internal static AgentVerifiedSnapshot CreatePackage(string id) => new()
    {
        Identity = new(new(id), "test." + id, "1.0.0", new("sha256", new string('a', 64)), "test"),
        Provenance = new()
        {
            Scope = SkillScope.User,
            Source = "fixture",
            PackageRoot = "fixture/" + id,
            DiscoveredAt = DateTimeOffset.UnixEpoch,
        },
        Description = "Inspect one bounded assignment.",
        Persona = "Persona canary for " + id,
        Requirements = new()
        {
            MinimumHostVersion = "1.0.0",
            MaximumHostVersion = "1.999.999",
            InheritAvailableTools = true,
        },
    };
}
