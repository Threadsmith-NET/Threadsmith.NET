namespace Threadsmith.Core;

/// <summary>Repository-scoped extraction and historical recall bounds.</summary>
public sealed record AutomaticMemoryOptions
{
    /// <summary>Enables extraction and recall, never required for cleanup.</summary>
    public bool Enabled { get; init; }

    /// <summary>Rolling history length in whole UTC days.</summary>
    public int RetentionDays { get; init; } = 14;

    /// <summary>Maximum complete encoder input length.</summary>
    public int MaximumSummaryTokens { get; init; } = 192;

    /// <summary>Per-turn background processing deadline.</summary>
    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>Allows an idle frontend to show a successful append.</summary>
    public bool DisplayWhenIdle { get; init; } = true;

    /// <summary>Independent qualification and result limits.</summary>
    public RepositoryMemorySearchOptions Recall { get; init; } = new()
    {
        MaximumResults = 5,
        SemanticMinimum = RepositoryMemoryOptions.DefaultSemanticMinimum,
        RerankerCandidateLimit = 32,
        ConceptRecallEnabled = true,
        ConceptCandidateLimit = 16,
    };

    /// <summary>Returns the earliest included completion instant.</summary>
    public DateTimeOffset Cutoff(DateTimeOffset now) => now.UtcTicks / TimeSpan.TicksPerDay < RetentionDays
        ? DateTimeOffset.MinValue
        : now.ToUniversalTime().AddDays(-RetentionDays);

    /// <summary>Validates trusted background request and retention limits.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RetentionDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumSummaryTokens);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumSummaryTokens, 256);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TimeoutSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(TimeoutSeconds, 3600);
        ArgumentNullException.ThrowIfNull(Recall);
        Recall.Validate();
    }
}

/// <summary>Transient background status. A stopped evaluation has no recorded kind until a new append succeeds.</summary>
public sealed record AutomaticMemoryActivity(SessionId SessionId, string RepositoryIdentity, bool Evaluating, ManagedRepositoryMemoryKind? RecordedKind = null);

/// <summary>Validated extraction and original turn provenance, independent of session retention.</summary>
public sealed record AutomaticTurnSummary(
    string RepositoryIdentity,
    string SessionId,
    string TurnId,
    DateTimeOffset CompletedUtc,
    string ModelProfileId,
    string PromptVersion,
    ManagedRepositoryMemoryKind Kind,
    string Summary,
    IReadOnlyList<string> Concepts)
{
    /// <summary>Maximum retained summary length after sanitization.</summary>
    public const int MaximumTextCharacters = 2000;

    /// <summary>Stored identity, available on history reads rather than extraction results.</summary>
    public RepositoryMemoryId Id { get; init; }

    /// <summary>Observed content revision for user-initiated changes.</summary>
    public long Revision { get; init; }
}

/// <summary>Exclusive history boundary. Without an ID, start at the newest or (when reading newer) oldest end.</summary>
public sealed record AutomaticHistoryCursor(bool Newer, DateTimeOffset CompletedUtc = default, string? MemoryId = null);

/// <summary>Newest-first summaries and the available adjacent page boundaries.</summary>
public sealed record AutomaticHistoryPage(IReadOnlyList<AutomaticTurnSummary> Entries, AutomaticHistoryCursor? Newer, AutomaticHistoryCursor? Older);

/// <summary>Repository history without ordinary memory mutation or reconciliation.</summary>
public interface IAutomaticMemoryStore
{
    /// <summary>Appends at most once per originating turn. Returns false for a duplicate.</summary>
    Task<bool> AppendAsync(AutomaticTurnSummary summary, TextEmbeddingResult embedding, CancellationToken cancellationToken = default);

    /// <summary>Appends with the embedding space for subsequent semantic recall.</summary>
    Task<bool> AppendAsync(AutomaticTurnSummary summary, TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding, CancellationToken cancellationToken = default);

    /// <summary>Replaces a retained summary and its embedding if the observed revision still matches.</summary>
    Task<bool> UpdateSummaryAsync(string repositoryIdentity, RepositoryMemoryId id, long expectedRevision, string text, TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding, CancellationToken cancellationToken = default);

    /// <summary>Forgets only the selected summary if the observed revision still matches.</summary>
    Task<bool> ForgetSummaryAsync(string repositoryIdentity, RepositoryMemoryId id, long expectedRevision, CancellationToken cancellationToken = default);

    /// <summary>Deletes only summaries completed strictly before the cutoff, or all when null.</summary>
    Task DeleteBeforeAsync(string repositoryIdentity, DateTimeOffset? cutoff, CancellationToken cancellationToken = default);

    /// <summary>Returns retained history in descending completion order.</summary>
    Task<IReadOnlyList<AutomaticTurnSummary>> ListAsync(string repositoryIdentity, DateTimeOffset cutoff, CancellationToken cancellationToken = default);

    /// <summary>Provides a filtered hybrid search view with entry creation time equal to turn completion.</summary>
    IManagedRepositoryMemoryStore ForRecall(DateTimeOffset cutoff);
}
