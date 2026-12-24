namespace Threadsmith.Interaction.Contracts;

using Threadsmith.Core;

/// <summary>Repository-scoped automatic history and explicit user changes supplied by the host.</summary>
public interface IAutomaticMemoryHistoryOperations
{
    /// <summary>Reads retained summaries and the current enabled state for this repository.</summary>
    Task<AutomaticMemoryHistorySnapshot> LoadAsync(string repositoryIdentity, AutomaticHistoryCursor? cursor, CancellationToken cancellationToken = default);

    /// <summary>Corrects the selected summary or forgets it when the replacement is null.</summary>
    Task ChangeAsync(string repositoryIdentity, AutomaticTurnSummary entry, string? replacement, CancellationToken cancellationToken = default);

    /// <summary>Deletes automatic history only when the user has confirmed. Preserves ordinary memories.</summary>
    Task ClearAsync(string repositoryIdentity, bool confirmed, CancellationToken cancellationToken = default);
}

/// <summary>Optional informational output. Never queues a summary for a later idle period.</summary>
public interface IAutomaticMemoryNotificationSurface
{
    /// <summary>Posts content-free evaluation and append status for the active session only.</summary>
    void PostAutomaticMemoryActivity(AutomaticMemoryActivity activity, Func<bool> isActive);

    /// <summary>Shows a persisted summary only if the composer is idle and the host still accepts its source identity.</summary>
    /// <param name="summary">Successfully persisted historical evidence.</param>
    /// <param name="isCurrent">Fast, thread-safe host predicate. At presentation time, verifies repository, session, latest completed turn, and display configuration. Returns false once a later turn starts.</param>
    /// <param name="cancellationToken">Cancels the presentation attempt.</param>
    /// <returns>True only when the summary was presented. False means discard, not retry.</returns>
    Task<bool> TryPresentAutomaticMemoryAsync(AutomaticTurnSummary summary, Func<AutomaticTurnSummary, bool> isCurrent, CancellationToken cancellationToken = default);
}

/// <summary>Stored historical evidence, independent of ordinary memory management.</summary>
public sealed record AutomaticMemoryHistorySnapshot(bool Enabled, IReadOnlyList<AutomaticTurnSummary> Entries)
{
    /// <summary>Boundary used to read this page, or null for the newest page.</summary>
    public AutomaticHistoryCursor? Cursor { get; init; }

    /// <summary>Exclusive boundary for the next newer page, if available.</summary>
    public AutomaticHistoryCursor? Newer { get; init; }

    /// <summary>Exclusive boundary for the next older page, if available.</summary>
    public AutomaticHistoryCursor? Older { get; init; }

    /// <summary>Distinguishes a page count from a complete history count.</summary>
    public string CountLabel => Newer is null && Older is null ? $"Stored summaries: {Entries.Count}" : $"Summaries on this page: {Entries.Count}";

    /// <summary>Storage or configuration limits shown with the history.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
