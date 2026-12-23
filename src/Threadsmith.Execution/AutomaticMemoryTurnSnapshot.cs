namespace Threadsmith.Execution;

using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Completed root-turn data only; excludes retrieved memories, prompts, and raw tool results.</summary>
public sealed record AutomaticMemoryTurnSnapshot
{
    /// <summary>Original repository storage identity.</summary>
    public required string RepositoryIdentity { get; init; }

    /// <summary>Original session.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Root user-turn identity, also used for append idempotency.</summary>
    public required RunId RunId { get; init; }

    /// <summary>Original completion instant.</summary>
    public required DateTimeOffset CompletedUtc { get; init; }

    /// <summary>Original user request.</summary>
    public required string UserRequest { get; init; }

    /// <summary>User-authored steering, without host instructions.</summary>
    public IReadOnlyList<string> Clarifications { get; init; } = [];

    /// <summary>Final visible answer, without reasoning.</summary>
    public required string FinalResponse { get; init; }

    /// <summary>Optional selected investigation conclusions, never full raw tool output.</summary>
    public IReadOnlyList<string> Evidence { get; init; } = [];

    /// <summary>Bounded turn concepts.</summary>
    public IReadOnlyList<string> Concepts { get; init; } = [];

    /// <summary>Trusted options captured for the original repository.</summary>
    public required AutomaticMemoryOptions Options { get; init; }

    /// <summary>Trusted compaction selection, or its ordinary-profile fallback.</summary>
    public required ActiveTurnCompactionCandidateProfile Profile { get; init; }

    /// <summary>Original hard request constraints.</summary>
    public ModelSelectionConstraints SelectionConstraints { get; init; } = new();

    /// <summary>Whether any turn input was classified as sensitive.</summary>
    public bool ContainsSensitiveData { get; init; }
}
