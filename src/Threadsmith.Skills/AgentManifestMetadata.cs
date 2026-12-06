namespace Threadsmith.Skills;

using Threadsmith.Core;

/// <summary>Separate agent package format; never admitted to the skill workflow catalog.</summary>
public sealed record AgentManifestMetadata
{
    /// <summary>Supported manifest schema.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Exact case-sensitive delegation selector.</summary>
    public required AgentId AgentId { get; init; }

    /// <summary>Distribution package identity.</summary>
    public required string PackageId { get; init; }

    /// <summary>Semantic package version.</summary>
    public required string Version { get; init; }

    /// <summary>Human-readable name.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Bounded catalog description.</summary>
    public required string Description { get; init; }

    /// <summary>Searchable metadata tags.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Publisher identity, not a trust grant.</summary>
    public required string Publisher { get; init; }

    /// <summary>License identifier.</summary>
    public required string License { get; init; }

    /// <summary>Integrity declarations for inert package assets.</summary>
    public required IReadOnlyList<SkillAssetMetadata> Assets { get; init; }

    /// <summary>Native tool and compatibility requirements, subject to child policy.</summary>
    public required SkillRequirementSet Requirements { get; init; }

    /// <summary>Exactly one instruction-bearing procedure, not an executable skill workflow.</summary>
    public required SkillWorkflowDefinition Workflow { get; init; }

    /// <summary>Optional detached signature; excluded from the canonical digest.</summary>
    public SkillSignatureEnvelope? Signature { get; init; }
}
