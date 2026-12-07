namespace Threadsmith.Core;

/// <summary>Case-sensitive package selector, distinct from a delegated run or assignment identity.</summary>
public sealed record AgentId(string Value);

/// <summary>Metadata-only projection for package management; never contains persona bodies.</summary>
public sealed record AgentCatalogCandidate
{
    /// <summary>Case-sensitive selector or directory name for malformed metadata.</summary>
    public required AgentId AgentId { get; init; }

    /// <summary>Exact identity when the manifest is valid.</summary>
    public AgentPackageIdentity? Identity { get; init; }

    /// <summary>Host-composed source and package location.</summary>
    public required SkillPackageProvenance Provenance { get; init; }

    /// <summary>Human-readable package name.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Bounded catalog description.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>Current integrity and trust state.</summary>
    public SkillVerificationState Verification { get; init; }

    /// <summary>Refusal or verification details and the next available action.</summary>
    public required string Reason { get; init; }

    /// <summary>Whether current exact policy permits use.</summary>
    public bool Enabled { get; init; }

    /// <summary>Whether this entry is unambiguous and eligible for management.</summary>
    public bool Selectable { get; init; }
}

/// <summary>Agent selection and point-of-use authorization, separate from skill workflows.</summary>
public interface IAgentCatalog
{
    /// <summary>Immutable metadata-only view of the last completed catalog operation; not authorization.</summary>
    IReadOnlyList<AgentCatalogCandidate> Snapshot { get; }

    /// <summary>Reads bounded metadata without opening persona assets.</summary>
    Task<IReadOnlyList<AgentCatalogCandidate>> RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>Resolves an unambiguous enabled package and captures verified instruction bytes.</summary>
    Task<AgentVerifiedSnapshot> ResolveAsync(AgentId agentId, CancellationToken cancellationToken = default);

    /// <summary>Revalidates the exact frozen package, never substituting changed bytes or sources.</summary>
    Task RevalidateAsync(AgentVerifiedSnapshot snapshot, CancellationToken cancellationToken = default);
}

/// <summary>Lists agent metadata, restoring exact saved availability through current verification.</summary>
public sealed record ListAgentsCommand(AgentId? AgentId = null) : ICommand<IReadOnlyList<AgentCatalogCandidate>>;

/// <summary>Verifies one agent without implicitly enabling an external package.</summary>
public sealed record VerifyAgentCommand(AgentId AgentId, AgentCatalogCandidate? Expected = null)
    : ICommand<AgentCatalogCandidate>;

/// <summary>Sets exact agent policy; optional expected identity protects stale management rows.</summary>
public sealed record SetAgentEnabledCommand(AgentId AgentId, bool Enabled, AgentCatalogCandidate? Expected = null)
    : ICommand<AgentCatalogCandidate>;

/// <summary>Exact agent package identity captured before scheduling.</summary>
public sealed record AgentPackageIdentity(
    AgentId AgentId,
    string PackageId,
    string Version,
    SkillDigest Digest,
    string Publisher);

/// <summary>Integrity-checked agent bytes and requirements; integrity alone grants no execution authority.</summary>
public sealed record AgentVerifiedSnapshot
{
    /// <summary>Exact package whose manifest and instruction bytes were verified.</summary>
    public required AgentPackageIdentity Identity { get; init; }

    /// <summary>Host-owned source identity used for subsequent authorization and revalidation.</summary>
    public required SkillPackageProvenance Provenance { get; init; }

    /// <summary>Short catalog description, not persona instructions.</summary>
    public required string Description { get; init; }

    /// <summary>Verified UTF-8 persona frozen for one assignment.</summary>
    public required string Persona { get; init; }

    /// <summary>Declared capabilities, which narrow but never grant host authority.</summary>
    public required SkillRequirementSet Requirements { get; init; }
}
