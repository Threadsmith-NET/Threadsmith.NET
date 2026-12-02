namespace Threadsmith.Context;

/// <summary>Host-owned resident limits. These bound policy accounting, not measured managed-heap size.</summary>
public sealed record EvidenceRetentionOptions
{
    /// <summary>Maximum resident records across all sessions and runs.</summary>
    public int MaximumItems { get; init; } = 1024;

    /// <summary>Maximum estimated retained bytes, including text, metadata, and collection overhead.</summary>
    public long MaximumBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Maximum identities in one admission before copies or event arrays are allocated.</summary>
    public int MaximumAdmissionItems { get; init; } = 256;

    /// <summary>Maximum policy-accounted bytes in one caller or sanitized admission batch.</summary>
    public long MaximumAdmissionBytes { get; init; } = 32 * 1024 * 1024;

    /// <summary>Maximum queued changes plus key/path watermark entries across all sessions.</summary>
    public int MaximumInvalidationEntries { get; init; } = 4096;

    /// <summary>Maximum policy-accounted invalidation strings and index overhead.</summary>
    public long MaximumInvalidationBytes { get; init; } = 4 * 1024 * 1024;
}
