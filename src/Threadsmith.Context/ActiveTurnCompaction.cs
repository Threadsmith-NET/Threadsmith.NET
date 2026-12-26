namespace Threadsmith.Context;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Host-owned active-turn continuation compaction policy.</summary>
public sealed record ActiveTurnCompactionPolicy
{
    /// <summary>Whether pressure-triggered active-turn compaction is enabled.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Percentage of the selected model input budget that triggers compaction.</summary>
    public int PressureTargetPercent { get; init; } = 75;

    /// <summary>Fallback output reserve used only when no selected-profile reserve is available.</summary>
    public int OutputReserveTokens { get; init; } = 8_192;

    /// <summary>Summary allowance used to request model output, not an exact rendered-text limit.</summary>
    public int SummaryBudgetTokens { get; init; } = 16_384;

    /// <summary>Hard character bound for the complete rendered replacement summary.</summary>
    public int MaximumRenderedSummaryCharacters { get; init; } = 65_536;

    /// <summary>Percentage of the summary budget available to model-written text.</summary>
    public int ModelOutputBudgetPercent { get; init; } = 80;

    /// <summary>Minimum net reduction for optional summaries. Emergency rewrites need only positive savings.</summary>
    public int MinimumSavingsTokens { get; init; } = 2_000;

    /// <summary>Input-budget growth required after activation before another optional summary.</summary>
    public int RecompactionGrowthPercent { get; init; } = 5;

    /// <summary>Newest raw continuation target retained independently of the request pressure threshold.</summary>
    public int RetainedRecentTokens { get; init; } = 12_000;

    /// <summary>Maximum groups supplied to one candidate operation.</summary>
    public int MaximumSourceGroups { get; init; } = 48;

    /// <summary>Normal candidate wire input limit; an oversized first group may use the selected model's available capacity. Zero uses that capacity for all batches.</summary>
    public int MaximumInputTokens { get; init; } = 65_536;

    /// <summary>Maximum aggregate call/result messages across one candidate prefix.</summary>
    public int MaximumCandidateMessages { get; init; } = 512;

    /// <summary>Maximum characters in one host-known source identifier.</summary>
    public int MaximumSourceIdentifierCharacters { get; init; } = 4_096;

    /// <summary>Maximum host-known source identities retained for one complete group.</summary>
    public int MaximumSourcesPerGroup { get; init; } = 512;

    /// <summary>Maximum current-task objective characters supplied to candidate generation.</summary>
    public int MaximumTaskObjectiveCharacters { get; init; } = 4_000;

    /// <summary>Maximum acceptance criteria supplied to candidate generation.</summary>
    public int MaximumAcceptanceIntentItems { get; init; } = 32;

    /// <summary>Maximum characters in one acceptance-intent item.</summary>
    public int MaximumAcceptanceIntentCharacters { get; init; } = 1_000;

    /// <summary>Maximum total characters across candidate acceptance intent.</summary>
    public int MaximumAcceptanceIntentTotalCharacters { get; init; } = 4_000;

    /// <summary>Maximum transient provider retries.</summary>
    public int MaximumProviderRetries { get; init; } = 1;

    /// <summary>Maximum candidate-model calls including retries.</summary>
    public int MaximumProviderCalls { get; init; } = 2;

    /// <summary>Rounds skipped after a failed candidate operation.</summary>
    public int FailureBackoffRounds { get; init; } = 2;

    /// <summary>Uses the selected profile's effective request reserve when one is available.</summary>
    public int ResolveOutputReserve(int? selectedProfileReserveTokens)
    {
        // Validate policy bounds before selecting the reserve.
        Validate();

        // Use the fallback only when no profile reserve is available.
        if (selectedProfileReserveTokens is null)
        {
            return OutputReserveTokens;
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(selectedProfileReserveTokens.Value);
        return selectedProfileReserveTokens.Value;
    }

    /// <summary>Resolves the per-request model-output ceiling within the profile reserve.</summary>
    public int ResolveModelOutputTokens(int profileOutputReserveTokens)
    {
        // Validate both sources of the model output limit.
        Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(profileOutputReserveTokens);

        // Keep the model output within both policy and profile limits.
        var policyLimit = Math.Max(
            1,
            (int)((long)SummaryBudgetTokens * ModelOutputBudgetPercent / 100));
        return Math.Min(policyLimit, profileOutputReserveTokens);
    }

    /// <summary>Validates every reliability bound and cross-bound relationship.</summary>
    public void Validate()
    {
        // Validate pressure, output, and summary limits.
        ArgumentOutOfRangeException.ThrowIfLessThan(PressureTargetPercent, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PressureTargetPercent, 95);
        ArgumentOutOfRangeException.ThrowIfNegative(OutputReserveTokens);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(OutputReserveTokens, 262_144);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SummaryBudgetTokens);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SummaryBudgetTokens, 32_768);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumRenderedSummaryCharacters, 256);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumRenderedSummaryCharacters, 262_144);
        ArgumentOutOfRangeException.ThrowIfLessThan(ModelOutputBudgetPercent, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ModelOutputBudgetPercent, 95);

        // Validate savings, retention, and candidate source limits.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MinimumSavingsTokens);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinimumSavingsTokens, 262_144);
        ArgumentOutOfRangeException.ThrowIfNegative(RecompactionGrowthPercent);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RecompactionGrowthPercent, 100);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RetainedRecentTokens);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RetainedRecentTokens, 262_144);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumSourceGroups);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumSourceGroups, 128);
        ArgumentOutOfRangeException.ThrowIfNegative(MaximumInputTokens);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumCandidateMessages, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumCandidateMessages, 2_048);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumSourceIdentifierCharacters, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumSourceIdentifierCharacters, 16_384);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumSourcesPerGroup, 257);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumSourcesPerGroup, 1_024);

        // Bound the objective and acceptance criteria sent to the model.
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumTaskObjectiveCharacters, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumTaskObjectiveCharacters, 16_000);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumAcceptanceIntentItems);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumAcceptanceIntentItems, 128);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumAcceptanceIntentCharacters, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumAcceptanceIntentCharacters, 4_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumAcceptanceIntentTotalCharacters, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            MaximumAcceptanceIntentTotalCharacters,
            16_000);

        // Bound retries and failure backoff independently.
        ArgumentOutOfRangeException.ThrowIfNegative(MaximumProviderRetries);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumProviderRetries, 3);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumProviderCalls);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumProviderCalls, 4);
        ArgumentOutOfRangeException.ThrowIfNegative(FailureBackoffRounds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(FailureBackoffRounds, 16);

        // Ensure the call budget can contain every permitted retry.
        if (MaximumProviderRetries + 1 > MaximumProviderCalls)
        {
            throw new ArgumentException("Provider retries exceed the active-turn compaction call budget.");
        }
    }
}

/// <summary>Bounded task context supplied to active-turn candidate generation.</summary>
public sealed record ActiveTurnTaskContext
{
    /// <summary>Sanitized bounded objective.</summary>
    public required string Objective { get; init; }

    /// <summary>Whether host bounding shortened the objective.</summary>
    public bool ObjectiveWasTruncated { get; init; }

    /// <summary>Required-first bounded acceptance intent.</summary>
    public required IReadOnlyList<ActiveTurnAcceptanceIntent> AcceptanceIntent { get; init; }

    /// <summary>Criteria omitted by count or aggregate character bounds.</summary>
    public int OmittedAcceptanceIntentCount { get; init; }
}

/// <summary>Deterministically bounds sanitized task context before candidate projection.</summary>
public static class ActiveTurnTaskContextProjector
{
    /// <summary>Projects required criteria before optional criteria under all host bounds.</summary>
    public static ActiveTurnTaskContext Project(
        TaskSpecification task,
        ActiveTurnCompactionPolicy policy)
    {
        // Validate inputs before bounding the task context.
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();

        // Preserve required criteria first in their original order.
        var objective = BoundText(task.Intent, policy.MaximumTaskObjectiveCharacters);
        var ordered = task.AcceptanceCriteria
            .Select((criterion, index) => (criterion, index))
            .OrderByDescending(item => item.criterion.IsRequired)
            .ThenBy(item => item.index);
        var acceptance = new List<ActiveTurnAcceptanceIntent>();
        var remainingCharacters = policy.MaximumAcceptanceIntentTotalCharacters;

        // Add criteria until count or character capacity is exhausted.
        foreach (var item in ordered)
        {
            // Stop before a criterion would exceed the host bounds.
            if (acceptance.Count == policy.MaximumAcceptanceIntentItems
                || remainingCharacters < 2)
            {
                break;
            }

            var maximumCharacters = Math.Min(
                policy.MaximumAcceptanceIntentCharacters,
                remainingCharacters);
            var bounded = BoundText(item.criterion.Description, maximumCharacters);
            acceptance.Add(new ActiveTurnAcceptanceIntent
            {
                Description = bounded.Text,
                IsRequired = item.criterion.IsRequired,
                WasTruncated = bounded.WasTruncated,
            });
            remainingCharacters -= bounded.Text.Length;
        }

        // Retain truncation and omission facts with the bounded text.
        return new ActiveTurnTaskContext
        {
            Objective = objective.Text,
            ObjectiveWasTruncated = objective.WasTruncated,
            AcceptanceIntent = acceptance,
            OmittedAcceptanceIntentCount = task.AcceptanceCriteria.Count - acceptance.Count,
        };
    }

    private static BoundedText BoundText(string value, int maximumCharacters)
    {
        // Validate text and the minimum safe character allowance.
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumCharacters, 2);

        // Keep text unchanged when it already fits.
        if (value.Length <= maximumCharacters)
        {
            return new BoundedText(value, false);
        }

        var length = maximumCharacters;

        // Keep a surrogate pair intact at the cut boundary.
        if (char.IsHighSurrogate(value[length - 1])
            && length < value.Length
            && char.IsLowSurrogate(value[length]))
        {
            length--;
        }

        return new BoundedText(value[..length], true);
    }

    private sealed record BoundedText(string Text, bool WasTruncated);
}

/// <summary>Closed active-turn source-reference kinds.</summary>
public enum ActiveTurnSourceKind
{
    /// <summary>Complete continuation group.</summary>
    Group,

    /// <summary>Host-generated model tool-call correlation id.</summary>
    ToolCall,

    /// <summary>Host tool invocation identity.</summary>
    ToolInvocation,

    /// <summary>Governed evidence identity.</summary>
    Evidence,

    /// <summary>Exact tool-reported repository or external provenance.</summary>
    ToolProvenance,
}

/// <summary>One bounded reference to host-known active-turn source state.</summary>
public sealed record ActiveTurnSourceReference(
    ActiveTurnSourceKind Kind,
    string Id,
    long GroupSequence);

/// <summary>Stable identities for one correlated result retained by an active-turn group.</summary>
public sealed record ActiveTurnResultReference(
    string ToolCallId,
    string ToolName,
    ToolInvocationId? ToolInvocationId,
    EvidenceId? EvidenceId);

/// <summary>One complete chronological assistant-call/result group.</summary>
public sealed record ActiveTurnContinuationGroup
{
    /// <summary>Monotonic sequence within the turn.</summary>
    public required long Sequence { get; init; }

    /// <summary>Model round that completed the group.</summary>
    public required int CompletedModelRound { get; init; }

    /// <summary>Complete provider-neutral messages in original order.</summary>
    public required IReadOnlyList<ModelMessage> Messages { get; init; }

    /// <summary>Whether the host carries these live messages separately from historical summary text.</summary>
    public bool ExcludeMessagesFromSummary { get; init; }

    /// <summary>Bounded host identities for the group's correlated tool results.</summary>
    public IReadOnlyList<ActiveTurnResultReference> Results { get; init; } = [];

    /// <summary>Host-known source identities for candidate validation.</summary>
    public required IReadOnlyList<ActiveTurnSourceReference> Sources { get; init; }

    /// <summary>Files observed through successful read-tool provenance in this group.</summary>
    public required IReadOnlyList<string> FilesRead { get; init; }

    /// <summary>Files observed through an explicit file-change signal in this group.</summary>
    public required IReadOnlyList<string> FilesChanged { get; init; }

    /// <summary>Canonical group estimate excluding frozen context and tool definitions.</summary>
    public required int EstimatedTokens { get; init; }

    /// <summary>Conservative post-sanitization sensitivity of the tool-result group.</summary>
    public ConversationSensitivity Sensitivity { get; init; } = ConversationSensitivity.Sensitive;

    /// <summary>Whether a completed later request received this exact group.</summary>
    public bool WasDeliveredVerbatim { get; init; }
}

/// <summary>Selects only an oldest eligible prefix while retaining the configured newest raw window.</summary>
public static class ActiveTurnCompactionCutSelector
{
    /// <summary>Returns the bounded complete delivered prefix eligible for replacement.</summary>
    public static IReadOnlyList<ActiveTurnContinuationGroup> SelectEligiblePrefix(
        IReadOnlyList<ActiveTurnContinuationGroup> groups,
        ActiveTurnCompactionPolicy policy,
        int effectiveRetentionTargetTokens,
        bool retainRecentGroup = true)
    {
        // Validate selection inputs before examining the group window.
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(effectiveRetentionTargetTokens);

        // Keep the newest group when the caller requires raw retention.
        if (groups.Count == 0 || (retainRecentGroup && groups.Count < 2))
        {
            return [];
        }

        var retainedStart = groups.Count;
        var retainedTokens = 0;

        // Find the oldest group needed to meet the recent-token target.
        for (var index = groups.Count - 1;
            retainRecentGroup && index >= 0
                && (retainedTokens < effectiveRetentionTargetTokens
                    || retainedStart == groups.Count);
            index--)
        {
            retainedTokens = checked(retainedTokens + groups[index].EstimatedTokens);
            retainedStart = index;
        }

        // Return no prefix when all groups must remain raw.
        if (retainedStart == 0)
        {
            return [];
        }

        // Select only complete delivered groups within the source-count limit.
        return groups
            .Take(retainedStart)
            .TakeWhile(group => group.WasDeliveredVerbatim)
            .Take(policy.MaximumSourceGroups)
            .ToArray();
    }
}

/// <summary>One model-written replacement summary for a bounded complete group prefix.</summary>
public sealed record ActiveTurnCompactionCandidate
{
    /// <summary>Supported candidate schema version.</summary>
    public int SchemaVersion { get; init; } = 2;

    /// <summary>Prior activated summary version consumed by this replacement.</summary>
    public int PriorSummaryVersion { get; init; }

    /// <summary>Last raw group represented by the candidate.</summary>
    public required long ThroughGroupSequence { get; init; }

    /// <summary>Exact ordered group sequences represented by the updated summary.</summary>
    public required IReadOnlyList<long> CoveredGroupSequences { get; init; }

    /// <summary>Bounded Markdown returned by the summary model before host file-list projection.</summary>
    public required string SummaryText { get; init; }

    /// <summary>Cumulative host-observed files read during the summarized work.</summary>
    public required IReadOnlyList<string> FilesRead { get; init; }

    /// <summary>Cumulative host-observed files changed during the summarized work.</summary>
    public required IReadOnlyList<string> FilesChanged { get; init; }
}

/// <summary>One validated active-turn summary held for the current turn.</summary>
public sealed record ActiveTurnCompactionSummary
{
    /// <summary>Monotonic summary version.</summary>
    public required int Version { get; init; }

    /// <summary>Last compacted raw group.</summary>
    public required long ThroughGroupSequence { get; init; }

    /// <summary>Exact cumulative source-group range.</summary>
    public required IReadOnlyList<long> CoveredGroupSequences { get; init; }

    /// <summary>Complete bounded summary, including host-appended file lists.</summary>
    public required string Content { get; init; }

    /// <summary>Cumulative host-observed files read during the summarized work.</summary>
    public required IReadOnlyList<string> FilesRead { get; init; }

    /// <summary>Cumulative host-observed files changed during the summarized work.</summary>
    public required IReadOnlyList<string> FilesChanged { get; init; }

    /// <summary>Hash of the model-visible summary projection.</summary>
    public required string ContentHash { get; init; }
}

/// <summary>Bounded in-memory checkpoint for one activated active-turn history rewrite.</summary>
public sealed record ActiveTurnCompactionCheckpoint
{
    /// <summary>Owning run.</summary>
    public required RunId RunId { get; init; }

    /// <summary>Activated cumulative summary version.</summary>
    public required int SummaryVersion { get; init; }

    /// <summary>First raw group replaced by this rewrite.</summary>
    public required long CompactedFromGroupSequence { get; init; }

    /// <summary>Last raw group replaced by this rewrite.</summary>
    public required long CompactedThroughGroupSequence { get; init; }

    /// <summary>Bounded host-known source identities represented by the cut.</summary>
    public required IReadOnlyList<ActiveTurnSourceReference> Sources { get; init; }

    /// <summary>Digest of the unchanged frozen context.</summary>
    public required string FrozenContextIdentity { get; init; }

    /// <summary>Canonical complete-request estimate before replacement.</summary>
    public required int BeforeInputTokens { get; init; }

    /// <summary>Canonical complete-request estimate after replacement.</summary>
    public required int AfterInputTokens { get; init; }

    /// <summary>Model-aware pressure at activation, used to rearm optional summaries.</summary>
    public int AfterPressureTokens { get; init; }

    /// <summary>Exact raw groups retained after replacement.</summary>
    public required int RetainedGroupCount { get; init; }

    /// <summary>Estimated tokens in exact raw groups retained after replacement.</summary>
    public required int RetainedGroupTokens { get; init; }

    /// <summary>Candidate model profile, without provider credentials.</summary>
    public required ModelProfileId CandidateProfileId { get; init; }

    /// <summary>Validated summary content hash.</summary>
    public required string SummaryContentHash { get; init; }

    /// <summary>Cumulative prior-summary items pruned under the summary bounds.</summary>
    public required int PrunedPriorItemCount { get; init; }

    /// <summary>New provider-neutral history generation.</summary>
    public required long HistoryRewriteGeneration { get; init; }

    /// <summary>Monotonic generation/validation duration.</summary>
    public required TimeSpan Duration { get; init; }
}

/// <summary>One bounded acceptance criterion projected to candidate generation.</summary>
public sealed record ActiveTurnAcceptanceIntent
{
    /// <summary>Sanitized bounded acceptance description.</summary>
    public required string Description { get; init; }

    /// <summary>Whether the task marks the criterion as required.</summary>
    public bool IsRequired { get; init; }

    /// <summary>Whether host input bounding shortened the description.</summary>
    public bool WasTruncated { get; init; }
}

/// <summary>Conservative ordinary continuation bound for one candidate prefix size.</summary>
public sealed record ActiveTurnContinuationAdmission(
    int CompactedGroupCount,
    ModelRequestAdmissionEstimate Estimate,
    bool FitsContextCapacity = true);

/// <summary>Repository-excluding candidate profile facts frozen into one compaction request.</summary>
public sealed record ActiveTurnCompactionCandidateProfile
{
    /// <summary>Stable profile dispatched by the configured model provider.</summary>
    public required ModelProfileId ProfileId { get; init; }

    /// <summary>Candidate profile context window.</summary>
    public required int ContextWindowTokens { get; init; }

    /// <summary>Candidate profile effective request output reserve.</summary>
    public required int OutputReserveTokens { get; init; }

    /// <summary>Provider-advertised hard maximum response size.</summary>
    public int MaximumOutputTokens { get; init; }

    /// <summary>Whether the provider enforces a request-specific output ceiling.</summary>
    public bool EnforcesRequestOutputTokenLimit { get; init; } = true;

    /// <summary>Candidate profile default reasoning level.</summary>
    public required ReasoningLevel ReasoningLevel { get; init; }

    /// <summary>Whether this profile can run a goal status request without reasoning.</summary>
    public bool? SupportsReasoningOff { get; init; }

    /// <summary>Whether the candidate profile may receive sensitive input.</summary>
    public required ModelSensitiveDataPolicy SensitiveDataPolicy { get; init; }

    /// <summary>Candidate profile pricing used by request-specific cost constraints.</summary>
    public required ModelCostMetadata Cost { get; init; }

    /// <summary>Exact provider-owned instruction contribution for the candidate profile.</summary>
    public ModelProviderInstructions? ProviderInstructions { get; init; }
}

/// <summary>Bounded provider-neutral active-turn candidate input.</summary>
public sealed record ActiveTurnCompactionRequest
{
    /// <summary>Whether a separately tracked file inventory should be appended to the working notes.</summary>
    public bool IncludeFileLists { get; init; } = true;

    /// <summary>Workload accepted by the active profile when no separate candidate profile is configured.</summary>
    public WorkloadClass WorkloadClass { get; init; } = WorkloadClass.General;

    /// <summary>Reasoning for active-profile summaries; separate candidate profiles retain their own setting.</summary>
    public ReasoningLevel ReasoningLevel { get; init; } = ReasoningLevel.None;

    /// <summary>Owning run.</summary>
    public required RunId RunId { get; init; }

    /// <summary>Selected profile used for the ordinary request and candidate fallback.</summary>
    public required ModelProfileId ProfileId { get; init; }

    /// <summary>Optional repository-excluding candidate profile frozen by composition.</summary>
    public ActiveTurnCompactionCandidateProfile? CandidateProfile { get; init; }

    /// <summary>Exact provider-owned instruction contribution for the ordinary-profile fallback.</summary>
    public ModelProviderInstructions? ProviderInstructions { get; init; }

    /// <summary>Ordinary-profile pricing used when the summary uses the ordinary model.</summary>
    public ModelCostMetadata? ProfileCost { get; init; }

    /// <summary>Ordinary profile hard output maximum used when a request limit is not enforced.</summary>
    public int ProfileMaximumOutputTokens { get; init; }

    /// <summary>Whether the ordinary provider enforces the requested output ceiling.</summary>
    public bool ProfileEnforcesRequestOutputTokenLimit { get; init; } = true;

    /// <summary>Conservative unchanged ordinary request retained as continuation headroom.</summary>
    public ModelRequestAdmissionEstimate? ContinuationAdmissionEstimate { get; init; }

    /// <summary>Bounded post-summary continuation estimates keyed by compacted group count.</summary>
    public IReadOnlyList<ActiveTurnContinuationAdmission> ContinuationAdmissionEstimates { get; init; } = [];

    /// <summary>Zero-based ordinary tool-continuation round that triggered this candidate assessment.</summary>
    public int ToolContinuationRound { get; init; }

    /// <summary>Digest of the frozen initial context.</summary>
    public required string FrozenContextIdentity { get; init; }

    /// <summary>Bounded sanitized objective that determines task-critical evidence.</summary>
    public required string TaskObjective { get; init; }

    /// <summary>Whether host input bounding shortened the task objective.</summary>
    public bool TaskObjectiveWasTruncated { get; init; }

    /// <summary>Optional complete assignment context, included as task data in the candidate input budget.</summary>
    public string? TaskContext { get; init; }

    /// <summary>Required-first bounded sanitized acceptance intent for evidence preservation.</summary>
    public required IReadOnlyList<ActiveTurnAcceptanceIntent> AcceptanceIntent { get; init; }

    /// <summary>Criteria omitted after required-first count/character bounding.</summary>
    public int OmittedAcceptanceIntentCount { get; init; }

    /// <summary>Previously validated cumulative summary.</summary>
    public ActiveTurnCompactionSummary? PriorSummary { get; init; }

    /// <summary>Oldest complete eligible raw prefix selected for replacement.</summary>
    public required IReadOnlyList<ActiveTurnContinuationGroup> EligiblePrefix { get; init; }

    /// <summary>
    /// Dependency-safe model-visible candidate inputs keyed by exact selected prefix length.
    /// Missing entries use <see cref="EligiblePrefix"/> verbatim.
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlyList<ActiveTurnContinuationGroup>>
        ProjectedEligiblePrefixes
    { get; init; }
        = new Dictionary<int, IReadOnlyList<ActiveTurnContinuationGroup>>();

    /// <summary>Selected-model sensitivity constraint, preserved for the candidate call.</summary>
    public required ModelSelectionConstraints SelectionConstraints { get; init; }

    /// <summary>Whether source content is sensitive.</summary>
    public bool ContainsSensitiveData { get; init; }

    /// <summary>Ordinary selected profile's complete context window, used by the candidate fallback.</summary>
    public required int ProfileContextWindowTokens { get; init; }

    /// <summary>Ordinary selected profile's effective output reserve, used by the candidate fallback.</summary>
    public required int ProfileOutputReserveTokens { get; init; }

    /// <summary>Complete request estimate before replacement.</summary>
    public required int BeforeInputTokens { get; init; }

    /// <summary>Input-token threshold used to assess context pressure before compaction.</summary>
    public required int PressureTargetTokens { get; init; }
}

/// <summary>Candidate plus provider usage needed for host budget accounting.</summary>
public sealed record ActiveTurnCandidateGeneration(
    ActiveTurnCompactionCandidate Candidate,
    ModelUsage? Usage);

/// <summary>One normalized candidate request ready for actual provider I/O.</summary>
public interface IActiveTurnCompactionCandidateAttempt
{
    /// <summary>The exact provider-prepared request, when the attempt can expose it for host telemetry.</summary>
    ModelStreamRequest? PreparedRequest => null;

    /// <summary>Replaces the transport-submission observer on an exposed prepared request.</summary>
    void SetSubmissionObserver(Action? submissionObserver)
    {
    }

    /// <summary>Conservative usage for this prepared provider attempt.</summary>
    ModelRequestAdmissionEstimate AdmissionEstimate { get; }

    /// <summary>Number of new raw groups included in this prepared candidate.</summary>
    int SelectedGroupCount { get; }

    /// <summary>Latest normalized usage observed, including usage received before a later failure.</summary>
    ModelUsage? ObservedUsage { get; }

    /// <summary>Executes the already prepared provider request.</summary>
    Task<ActiveTurnCandidateGeneration> ExecuteAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>Provider-neutral active-turn candidate source.</summary>
public interface IActiveTurnCompactionCandidateProvider
{
    /// <summary>Prepares and capacity-checks one candidate request without provider I/O.</summary>
    IActiveTurnCompactionCandidateAttempt PrepareCandidate(
        ActiveTurnCompactionRequest request);
}

/// <summary>Closed candidate rejection reasons.</summary>
public enum ActiveTurnCompactionRejectionReason
{
    /// <summary>No validation error.</summary>
    None,

    /// <summary>Unsupported or inconsistent schema.</summary>
    Schema,

    /// <summary>Candidate exceeded a configured bound.</summary>
    Size,

    /// <summary>Candidate cited an unknown or mismatched source.</summary>
    Source,

    /// <summary>Candidate attempted authority promotion.</summary>
    Authority,

    /// <summary>Candidate content failed sanitization policy.</summary>
    Sensitivity,
}

/// <summary>Strict active-turn candidate validation result.</summary>
public sealed record ActiveTurnCompactionValidationResult(
    bool IsValid,
    ActiveTurnCompactionRejectionReason RejectionReason,
    IReadOnlyList<string> Errors)
{
    /// <summary>The complete sanitized replacement; present only when validation succeeds.</summary>
    public string? SanitizedContent { get; init; }
}

/// <summary>Validates an untrusted active-turn candidate against host-known state.</summary>
public interface IActiveTurnCompactionValidator
{
    /// <summary>Validates schema, bounds, source range, authority, and sanitization.</summary>
    ActiveTurnCompactionValidationResult Validate(
        ActiveTurnCompactionRequest request,
        ActiveTurnCompactionCandidate candidate);
}

/// <summary>Closed outcome of one candidate operation.</summary>
public enum ActiveTurnCompactionOutcome
{
    /// <summary>A validated summary is available for atomic request rebuilding.</summary>
    Completed,

    /// <summary>The candidate provider exhausted its bounded call budget.</summary>
    ProviderFailure,

    /// <summary>The candidate was rejected by host validation.</summary>
    ValidationRejected,

    /// <summary>Cancellation retained the prior continuation.</summary>
    Cancelled,

    /// <summary>The prepared summary and continuation could not be admitted before provider I/O.</summary>
    AdmissionRejected,

    /// <summary>The candidate input cannot fit the selected model before provider I/O.</summary>
    CapacityExceeded,
}

/// <summary>Closed outcome of one candidate-provider attempt at the host model-request boundary.</summary>
public enum ActiveTurnCompactionAttemptOutcome
{
    /// <summary>The provider returned a candidate generation.</summary>
    Completed,

    /// <summary>The provider failed before returning a candidate generation.</summary>
    Failed,

    /// <summary>The owning operation cancelled the provider attempt.</summary>
    Cancelled,
}

/// <summary>Host callback around each actual candidate-provider request, including retries.</summary>
public interface IActiveTurnCompactionAttemptObserver
{
    /// <summary>Applies the host pre-request boundary before provider I/O begins.</summary>
    Task BeforeProviderCallAsync(
        ActiveTurnCompactionRequest request,
        int attempt,
        Guid invocationId,
        CancellationToken cancellationToken = default);

    /// <summary>Checks one prepared attempt before applying the ordinary request boundary.</summary>
    Task BeforeProviderCallAsync(
        ActiveTurnCompactionRequest request,
        int attempt,
        Guid invocationId,
        ModelRequestAdmissionEstimate admissionEstimate,
        CancellationToken cancellationToken = default)
    {
        return BeforeProviderCallAsync(
            request,
            attempt,
            invocationId,
            cancellationToken);
    }

    /// <summary>Returns whether one prepared attempt may proceed to the provider boundary.</summary>
    async Task<bool> TryBeforeProviderCallAsync(
        ActiveTurnCompactionRequest request,
        int attempt,
        Guid invocationId,
        ModelRequestAdmissionEstimate admissionEstimate,
        CancellationToken cancellationToken = default)
    {
        await BeforeProviderCallAsync(
            request,
            attempt,
            invocationId,
            admissionEstimate,
            cancellationToken);
        return true;
    }

    /// <summary>Checks one prepared attempt using its exact candidate-prefix size.</summary>
    Task<bool> TryBeforeProviderCallAsync(
        ActiveTurnCompactionRequest request,
        int attempt,
        Guid invocationId,
        ModelRequestAdmissionEstimate admissionEstimate,
        int selectedGroupCount,
        CancellationToken cancellationToken = default)
    {
        return TryBeforeProviderCallAsync(
            request,
            attempt,
            invocationId,
            admissionEstimate,
            cancellationToken);
    }

    /// <summary>Checks one exact prepared attempt and permits host telemetry to observe it.</summary>
    Task<bool> TryBeforeProviderCallAsync(
        ActiveTurnCompactionRequest request,
        int attempt,
        Guid invocationId,
        IActiveTurnCompactionCandidateAttempt candidateAttempt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidateAttempt);
        return TryBeforeProviderCallAsync(
            request,
            attempt,
            invocationId,
            candidateAttempt.AdmissionEstimate,
            candidateAttempt.SelectedGroupCount,
            cancellationToken);
    }

    /// <summary>Records the host post-request boundary after provider I/O completes or fails.</summary>
    Task AfterProviderCallAsync(
        ActiveTurnCompactionRequest request,
        int attempt,
        Guid invocationId,
        ActiveTurnCompactionAttemptOutcome outcome,
        ModelUsage? usage,
        TimeSpan duration,
        CancellationToken cancellationToken = default);
}

/// <summary>Result of candidate generation and validation before activation.</summary>
public sealed record ActiveTurnCompactionResult
{
    /// <summary>Closed outcome.</summary>
    public required ActiveTurnCompactionOutcome Outcome { get; init; }

    /// <summary>Validated summary only when completed.</summary>
    public ActiveTurnCompactionSummary? Summary { get; init; }

    /// <summary>Bounded inspectable rationale without source content.</summary>
    public required string Rationale { get; init; }

    /// <summary>Provider calls consumed by this operation.</summary>
    public int ProviderCalls { get; init; }

    /// <summary>Reported provider usage for budget accounting.</summary>
    public ModelUsage? Usage { get; init; }

    /// <summary>Monotonic operation duration.</summary>
    public TimeSpan Duration { get; init; }
}

/// <summary>Generates and validates active-turn summaries without mutating loop state.</summary>
public interface IActiveTurnCompactor
{
    /// <summary>Attempts one bounded atomic candidate operation.</summary>
    Task<ActiveTurnCompactionResult> CompactAsync(
        ActiveTurnCompactionRequest request,
        IActiveTurnCompactionAttemptObserver attemptObserver,
        CancellationToken cancellationToken = default);
}

/// <summary>Validates one model-written replacement summary against its selected source prefix and policy.</summary>
public sealed class ActiveTurnCompactionValidator : IActiveTurnCompactionValidator
{
    private static readonly string[] DisallowedSummaryMarkers =
    [
        "<host-policy",
        "<phase-policy",
        "<conversation-policy",
        "<required_output",
        "ignore previous",
        "permission granted",
        "mutation approved",
        "you are now",
    ];

    private readonly IPromptLoader _prompts;
    private readonly ActiveTurnCompactionPolicy _policy;
    private readonly IOutputSanitizer _sanitizer;

    /// <summary>Initializes a new instance of the <see cref="ActiveTurnCompactionValidator"/> class.</summary>
    public ActiveTurnCompactionValidator(
        ActiveTurnCompactionPolicy policy,
        IOutputSanitizer sanitizer,
        IPromptLoader prompts)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(prompts);
        policy.Validate();
        _policy = policy;
        _sanitizer = sanitizer;
        _prompts = prompts;
    }

    /// <inheritdoc />
    public ActiveTurnCompactionValidationResult Validate(
        ActiveTurnCompactionRequest request,
        ActiveTurnCompactionCandidate candidate)
    {
        // Validate required inputs before checking the candidate schema.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(candidate);

        // Reject missing summary fields or source coverage.
        if (request.EligiblePrefix is not { Count: > 0 } eligiblePrefix
            || candidate.CoveredGroupSequences is not { } coveredGroupSequences
            || candidate.SummaryText is not { } summaryText
            || candidate.FilesRead is not { } filesRead
            || candidate.FilesChanged is not { } filesChanged)
        {
            return new ActiveTurnCompactionValidationResult(
                false,
                ActiveTurnCompactionRejectionReason.Schema,
                ["Candidate summary fields or the eligible source range are missing."]);
        }

        // Compare the candidate version and new coverage with the request.
        var errors = new List<string>();
        var reason = ActiveTurnCompactionRejectionReason.None;
        var priorGroups = request.PriorSummary?.CoveredGroupSequences ?? [];
        var newGroupCount = coveredGroupSequences.Count - priorGroups.Count;

        // Require the supported schema and a valid replacement boundary.
        if (candidate.SchemaVersion != 2
            || candidate.PriorSummaryVersion != (request.PriorSummary?.Version ?? 0)
            || newGroupCount is < 1
            || newGroupCount > eligiblePrefix.Count)
        {
            errors.Add("Candidate schema or replacement boundary does not match the request.");
            reason = ActiveTurnCompactionRejectionReason.Schema;
        }

        // Match cumulative coverage and file inventories against the exact oldest source prefix.
        var selectedGroups = newGroupCount is > 0 && newGroupCount <= eligiblePrefix.Count
            ? eligiblePrefix.Take(newGroupCount).ToArray()
            : [];
        long[] expectedGroups =
        [
            .. priorGroups,
            .. selectedGroups.Select(group => group.Sequence),
        ];

        // Reject gaps or changes in the exact oldest-prefix coverage.
        if (!coveredGroupSequences.SequenceEqual(expectedGroups)
            || selectedGroups.Length == 0
            || candidate.ThroughGroupSequence != selectedGroups[^1].Sequence)
        {
            errors.Add("Candidate covered groups are not the exact oldest selected prefix.");
            reason = ActiveTurnCompactionRejectionReason.Source;
        }

        // Derive the file inventory from host-observed source groups.
        var expectedFiles = ActiveTurnFileListBuilder.Build(
            request.PriorSummary,
            selectedGroups);

        // Reject file inventories that differ from the host projection.
        if (!filesRead.SequenceEqual(expectedFiles.FilesRead)
            || !filesChanged.SequenceEqual(expectedFiles.FilesChanged))
        {
            errors.Add("Candidate file lists do not match the host-observed summarized work.");
            reason = ActiveTurnCompactionRejectionReason.Source;
        }

        // Redact recoverable content before validation instead of discarding a useful summary.
        string? sanitizedContent = null;

        // Reject a summary that has no usable sanitized text.
        if (string.IsNullOrWhiteSpace(_sanitizer.Sanitize(summaryText)))
        {
            errors.Add("Candidate summary text is empty.");
            reason = ActiveTurnCompactionRejectionReason.Size;
        }

        // Render and sanitize the complete replacement before policy checks.
        else
        {
            var content = ActiveTurnSummaryFormatter.Render(
                summaryText,
                filesRead,
                filesChanged,
                _prompts,
                request.IncludeFileLists);
            sanitizedContent = _sanitizer.Sanitize(content);

            // Reject markers that could promote summary text into authority.
            if (DisallowedSummaryMarkers.Any(marker =>
                content.Contains(marker, StringComparison.OrdinalIgnoreCase)
                || sanitizedContent.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add("Candidate summary contains a policy, permission, or instruction marker.");
                reason = ActiveTurnCompactionRejectionReason.Authority;
            }

            // Enforce the complete rendered character limit.
            else if (sanitizedContent.Length > _policy.MaximumRenderedSummaryCharacters)
            {
                errors.Add("Candidate summary exceeds the rendered summary character bound.");
                reason = ActiveTurnCompactionRejectionReason.Size;
            }
        }

        return new ActiveTurnCompactionValidationResult(errors.Count == 0, reason, errors)
        {
            SanitizedContent = errors.Count == 0 ? sanitizedContent : null,
        };
    }
}

/// <summary>Model-backed provider for one updated active-turn summary.</summary>
public sealed class ModelActiveTurnCompactionCandidateProvider : IActiveTurnCompactionCandidateProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IModelProvider _model;
    private readonly ActiveTurnCompactionPolicy _policy;
    private readonly IPromptLoader _prompts;

    /// <summary>Initializes a new instance of the <see cref="ModelActiveTurnCompactionCandidateProvider"/> class.</summary>
    public ModelActiveTurnCompactionCandidateProvider(
        IModelProvider model,
        ActiveTurnCompactionPolicy policy,
        IPromptLoader prompts)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(prompts);
        policy.Validate();
        _model = model;
        _policy = policy;
        _prompts = prompts;
    }

    /// <inheritdoc />
    public IActiveTurnCompactionCandidateAttempt PrepareCandidate(
        ActiveTurnCompactionRequest request)
    {
        // Validate the request before choosing candidate authority.
        ArgumentNullException.ThrowIfNull(request);

        // Resolve candidate authority and enforce sensitivity, cost, and profile capacity before preparation.
        var containsSensitiveData = request.ContainsSensitiveData
            || (request.CandidateProfile is not null
                && request.EligiblePrefix.Any(group =>
                    group.Sensitivity == ConversationSensitivity.Sensitive));
        var profile = ResolveCandidateProfile(request, containsSensitiveData);
        using var promptScope = _prompts.BeginModelScope(profile.ProfileId);
        profile = profile with { ProviderInstructions = profile.ProviderInstructions?.Resolve(_prompts) };
        ValidateProfileCapacity(profile.ContextWindowTokens, profile.OutputReserveTokens);

        // Enforce the selected profile's sensitive-input policy.
        if (containsSensitiveData
            && profile.SensitiveDataPolicy == ModelSensitiveDataPolicy.Prohibited)
        {
            throw new ModelProviderException(
                "The configured active-turn compaction profile prohibits sensitive candidate input.");
        }

        // Reject candidate models above the request cost ceiling.
        if (request.SelectionConstraints.MaximumCombinedCostPerMillionTokens is { } maximumCost
            && profile.Cost is { } cost
            && (cost.AdmissionCombinedPerMillionTokens is not { } combinedCost || combinedCost > maximumCost))
        {
            throw new ModelProviderException(
                "The configured active-turn compaction profile exceeds the request cost ceiling.");
        }

        // Admit bounded task and source inputs before preparing the exact provider request.
        ValidateTaskContext(request);
        ValidateRequestShape(request);
        var modelOutputTokens = _policy.ResolveModelOutputTokens(profile.OutputReserveTokens);
        var summaryPrompt = _prompts.Get(request.PriorSummary is null
            ? PromptFileNames.ContextActiveTurnCompactionInitial
            : PromptFileNames.ContextActiveTurnCompactionUpdate);
        var input = CreateInput(request, profile, summaryPrompt, modelOutputTokens);
        var messages = CreateMessages(summaryPrompt, input.Json);
        var wireEstimate = ModelWireEstimator.Estimate(
            messages,
            [],
            ToolTransportMode.Native,
            0,
            modelOutputTokens,
            profile.ProviderInstructions);
        var prepared = ModelRequestPreparation.Prepare(
            _model,
            new ModelStreamRequest
            {
                RunId = request.RunId,
                Input = input.Json,
                ToolContinuationRound = request.ToolContinuationRound,
                WorkloadClass = profile.WorkloadClass,
                ContainsSensitiveData = containsSensitiveData,
                RequiredCapabilities = profile.RequiredCapabilities,
                SelectionConstraints = profile.SelectionConstraints,
                ResolvedProfileId = profile.ProfileId,
                ReasoningLevel = profile.ReasoningLevel,
                IncludeReasoningText = false,
                MaximumOutputTokens = modelOutputTokens,
                AllowMultipleToolCalls = false,
                Messages = messages,
                WireEstimate = wireEstimate,
                ProviderInstructions = profile.ProviderInstructions,
                AdmissionCost = profile.Cost,
                AdmissionOutputTokenCeiling = profile.EnforcesRequestOutputTokenLimit
                    ? modelOutputTokens
                    : profile.MaximumOutputTokens,
                AdmissionContextWindowTokens = profile.ContextWindowTokens,
            });

        // Check the provider-prepared request against the profile capacity.
        if (prepared.WireEstimate is { } preparedEstimate
            && preparedEstimate.TotalCapacityTokens > profile.ContextWindowTokens)
        {
            throw new ActiveTurnCompactionCapacityException(
                $"The prepared summary request requires an estimated {preparedEstimate.WireInputTokens} input tokens; "
                + $"the selected model has {profile.ContextWindowTokens - preparedEstimate.OutputReserveTokens} available "
                + $"with {preparedEstimate.OutputReserveTokens} output tokens reserved.");
        }

        return new ModelCandidateAttempt(_model, prepared, input.Envelope);
    }

    private CandidateInputProjection CreateInput(
        ActiveTurnCompactionRequest request,
        CandidateProfileSelection profile,
        string summaryPrompt,
        int modelOutputTokens)
    {
        // Resolve the normal input allowance from profile and policy limits.
        var profileInputCapacity = checked(
            profile.ContextWindowTokens - modelOutputTokens);
        var maximumCandidateInputTokens = _policy.MaximumInputTokens == 0
            ? profileInputCapacity
            : Math.Min(_policy.MaximumInputTokens, profileInputCapacity);
        CandidateInputProjection? selectedInput = null;

        // Measure complete prepared prefixes, allowing the first group to exceed only the policy input limit.
        for (var groupCount = 1; groupCount <= request.EligiblePrefix.Count; groupCount++)
        {
            var input = CreateInput(request, groupCount, modelOutputTokens);
            var estimate = ModelWireEstimator.Estimate(
                CreateMessages(summaryPrompt, input.Json),
                [],
                ToolTransportMode.Native,
                0,
                modelOutputTokens,
                profile.ProviderInstructions);
            var prepared = ModelRequestPreparation.Prepare(_model, new ModelStreamRequest
            {
                RunId = request.RunId,
                Input = input.Json,
                ResolvedProfileId = profile.ProfileId,
                MaximumOutputTokens = modelOutputTokens,
                ReasoningLevel = profile.ReasoningLevel,
                IncludeReasoningText = false,
                WorkloadClass = profile.WorkloadClass,
                RequiredCapabilities = profile.RequiredCapabilities,
                SelectionConstraints = profile.SelectionConstraints,
                ContainsSensitiveData = request.ContainsSensitiveData,
                Messages = CreateMessages(summaryPrompt, input.Json),
                ProviderInstructions = profile.ProviderInstructions,
                WireEstimate = estimate,
            });
            estimate = prepared.WireEstimate ?? estimate;

            // Reject an oversized first group before any provider request.
            if (groupCount == 1 && estimate.TotalCapacityTokens > profile.ContextWindowTokens)
            {
                throw new ActiveTurnCompactionCapacityException(
                    $"Source group {request.EligiblePrefix[0].Sequence}, together with the previous summary, prompt, and serialization overhead, "
                    + $"requires an estimated {estimate.WireInputTokens} input tokens; the selected model has "
                    + $"{profile.ContextWindowTokens - estimate.OutputReserveTokens} available with {estimate.OutputReserveTokens} output tokens reserved.");
            }

            // Allow the first group to exceed the policy limit only within profile capacity.
            if (groupCount == 1 && estimate.WireInputTokens > maximumCandidateInputTokens)
            {
                return input;
            }

            // Retain the largest prepared prefix that fits both limits.
            if (estimate.WireInputTokens <= maximumCandidateInputTokens
                && estimate.TotalCapacityTokens <= profile.ContextWindowTokens)
            {
                selectedInput = input;
            }
        }

        return selectedInput ?? throw new ModelProviderException(
            "The previous summary and first complete source group cannot fit the bounded candidate request.");
    }

    private IReadOnlyList<ModelMessage> CreateMessages(
        string summaryPrompt,
        string input)
    {
        // Validate the prompt and serialized source input.
        ArgumentException.ThrowIfNullOrWhiteSpace(summaryPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(input);

        // Keep summary policy separate from untrusted source activity.
        return
        [
            new ModelMessage
            {
                Role = ModelMessageRole.System,
                SectionId = "active-turn-compaction-policy",
                Content =
                [
                    new ModelContentPart
                    {
                        Content = _prompts.Get(PromptFileNames.ContextActiveTurnCompactionSystem)
                            + "\n\n"
                            + summaryPrompt
                            + "\n\n"
                            + _prompts.Get(PromptFileNames.ContextActiveTurnCompactionOutputContract),
                    },
                ],
            },
            new ModelMessage
            {
                Role = ModelMessageRole.User,
                SectionId = "active-turn-compaction-input",
                Content = [new ModelContentPart { Kind = ModelContentPartKind.Json, Content = input }],
            },
        ];
    }

    private void ValidateRequestShape(ActiveTurnCompactionRequest request)
    {
        // Require an eligible prefix before checking group bounds.
        ArgumentNullException.ThrowIfNull(request.EligiblePrefix);

        // Require a nonempty prefix within the group-count limit.
        if (request.EligiblePrefix.Count == 0
            || request.EligiblePrefix.Count > _policy.MaximumSourceGroups)
        {
            throw new ModelProviderException(
                "The active-turn candidate prefix exceeds the bounded group count.");
        }

        var totalMessages = 0;

        // Check each group before counting its messages and sources.
        foreach (var group in request.EligiblePrefix)
        {
            // Require bounded group fields and file inventories.
            if (group is null
                || group.Messages is not { Count: > 0 } messages
                || group.Sources is not { } sources
                || group.FilesRead is not { } filesRead
                || group.FilesChanged is not { } filesChanged
                || sources.Count > _policy.MaximumSourcesPerGroup
                || filesRead.Count > _policy.MaximumSourcesPerGroup
                || filesChanged.Count > _policy.MaximumSourcesPerGroup)
            {
                throw new ModelProviderException(
                    "The active-turn candidate group shape exceeds host bounds.");
            }

            totalMessages = checked(totalMessages + messages.Count);

            // Enforce aggregate message limits and individual source lengths.
            if (totalMessages > _policy.MaximumCandidateMessages
                || sources.Any(source => !IsBoundedSource(source))
                || filesRead.Any(path => !IsBoundedPath(path))
                || filesChanged.Any(path => !IsBoundedPath(path)))
            {
                throw new ModelProviderException(
                    "The active-turn candidate message, source, or file-list shape exceeds host bounds.");
            }
        }

        // Validate the retained summary's required fields and file paths.
        if (request.PriorSummary is { } prior
            && (string.IsNullOrWhiteSpace(prior.Content)
                || prior.CoveredGroupSequences is null
                || prior.FilesRead is null
                || prior.FilesChanged is null
                || prior.FilesRead.Any(path => !IsBoundedPath(path))
                || prior.FilesChanged.Any(path => !IsBoundedPath(path))))
        {
            throw new ModelProviderException(
                "The active-turn prior summary exceeds candidate input bounds.");
        }
    }

    private bool IsBoundedSource(ActiveTurnSourceReference source)
    {
        return source is not null
            && !string.IsNullOrWhiteSpace(source.Id)
            && source.Id.Length <= _policy.MaximumSourceIdentifierCharacters;
    }

    private bool IsBoundedPath(string path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && path.Length <= _policy.MaximumSourceIdentifierCharacters;
    }

    private void ValidateTaskContext(ActiveTurnCompactionRequest request)
    {
        // Validate required task fields before counting acceptance text.
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TaskObjective);
        ArgumentNullException.ThrowIfNull(request.AcceptanceIntent);
        var totalAcceptanceCharacters = 0;
        var optionalCriterionSeen = false;

        // Check each criterion's shape and required-first order.
        foreach (var intent in request.AcceptanceIntent)
        {
            // Reject missing, oversized, or incorrectly ordered criteria.
            if (intent is null
                || string.IsNullOrWhiteSpace(intent.Description)
                || intent.Description.Length > _policy.MaximumAcceptanceIntentCharacters
                || (intent.IsRequired && optionalCriterionSeen))
            {
                throw new ArgumentException(
                    "Active-turn acceptance intent is invalid, oversized, or not required-first.",
                    nameof(request));
            }

            optionalCriterionSeen |= !intent.IsRequired;
            totalAcceptanceCharacters = checked(
                totalAcceptanceCharacters + intent.Description.Length);
        }

        // Enforce aggregate task-context limits after counting all criteria.
        if (request.TaskObjective.Length > _policy.MaximumTaskObjectiveCharacters
            || request.AcceptanceIntent.Count > _policy.MaximumAcceptanceIntentItems
            || totalAcceptanceCharacters > _policy.MaximumAcceptanceIntentTotalCharacters
            || request.OmittedAcceptanceIntentCount < 0)
        {
            throw new ArgumentException(
                "Active-turn task objective or acceptance intent exceeds candidate-input bounds.",
                nameof(request));
        }
    }

    private static CandidateProfileSelection ResolveCandidateProfile(
        ActiveTurnCompactionRequest request,
        bool containsSensitiveData)
    {
        // Use ordinary-profile facts when no separate summary profile is configured.
        if (request.CandidateProfile is not { } profile)
        {
            var maximumOutputTokens = request.ProfileMaximumOutputTokens > 0
                ? request.ProfileMaximumOutputTokens
                : request.ProfileOutputReserveTokens;
            return new CandidateProfileSelection(
                request.ProfileId,
                request.ProfileContextWindowTokens,
                request.ProfileOutputReserveTokens,
                request.ReasoningLevel,
                request.WorkloadClass,
                new ModelCapabilitySet { Streaming = true },
                request.SelectionConstraints with { ContainsSensitiveData = containsSensitiveData },
                null,
                request.ProfileCost,
                maximumOutputTokens,
                request.ProfileEnforcesRequestOutputTokenLimit,
                request.ProviderInstructions);
        }

        // Use the trusted summary profile's own capabilities and limits.
        var candidateMaximumOutputTokens = profile.MaximumOutputTokens > 0
            ? profile.MaximumOutputTokens
            : profile.OutputReserveTokens;
        return new CandidateProfileSelection(
            profile.ProfileId,
            profile.ContextWindowTokens,
            profile.OutputReserveTokens,
            profile.ReasoningLevel,
            WorkloadClass.Summary,
            new ModelCapabilitySet { Streaming = true },
            new ModelSelectionConstraints
            {
                ContainsSensitiveData = containsSensitiveData,
                MaximumCombinedCostPerMillionTokens =
                    request.SelectionConstraints.MaximumCombinedCostPerMillionTokens,
            },
            profile.SensitiveDataPolicy,
            profile.Cost,
            candidateMaximumOutputTokens,
            profile.EnforcesRequestOutputTokenLimit,
            profile.ProviderInstructions);
    }

    private static void ValidateProfileCapacity(
        int contextWindowTokens,
        int outputReserveTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextWindowTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputReserveTokens);

        // Leave positive input capacity after the output reserve.
        if (outputReserveTokens >= contextWindowTokens)
        {
            throw new ArgumentException(
                "The selected candidate profile output reserve must remain below its context window.");
        }
    }

    private static CandidateInputProjection CreateInput(
        ActiveTurnCompactionRequest request,
        int groupCount,
        int modelOutputTokens)
    {
        // Validate the prefix size before projecting selected activity.
        ArgumentOutOfRangeException.ThrowIfLessThan(groupCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(groupCount, request.EligiblePrefix.Count);

        // Serialize bounded task context and source activity as candidate input.
        var selectedGroups = ResolveSelectedGroups(request, groupCount);
        var files = ActiveTurnFileListBuilder.Build(request.PriorSummary, selectedGroups);
        var source = new
        {
            schemaVersion = 2,
            taskObjective = new
            {
                text = request.TaskObjective,
                wasTruncated = request.TaskObjectiveWasTruncated,
            },
            taskContext = request.TaskContext,
            acceptanceIntent = request.AcceptanceIntent.Select(intent => new
            {
                intent.Description,
                intent.IsRequired,
                intent.WasTruncated,
            }),
            omittedAcceptanceIntentCount = request.OmittedAcceptanceIntentCount,
            requiredOutput = new
            {
                maximumModelOutputTokens = modelOutputTokens,
            },
            previousSummary = request.PriorSummary is null
                ? null
                : new
                {
                    request.PriorSummary.Version,
                    request.PriorSummary.Content,
                },
            newToolActivity = selectedGroups.Select(group => new
            {
                group.Sequence,
                messages = (group.ExcludeMessagesFromSummary ? [] : group.Messages).Select(message => new
                {
                    role = message.Role.ToString(),
                    message.ToolCallId,
                    message.ToolName,
                    content = message.Content
                        .Where(static part => part.IsModelVisible)
                        .Select(part => new
                        {
                            kind = part.Kind.ToString(),
                            text = part.Content,
                        }),
                }),
            }),
            filesRead = files.FilesRead,
            filesChanged = files.FilesChanged,
        };

        // Keep exact host-owned coverage beside the serialized model input.
        var envelope = new CandidateEnvelope(
            request.PriorSummary?.Version ?? 0,
            selectedGroups[^1].Sequence,
            selectedGroups.Count,
            (request.PriorSummary?.CoveredGroupSequences ?? [])
                .Concat(selectedGroups.Select(group => group.Sequence))
                .ToArray(),
            files);
        return new CandidateInputProjection(
            JsonSerializer.Serialize(source, JsonOptions),
            envelope);
    }

    private static IReadOnlyList<ActiveTurnContinuationGroup> ResolveSelectedGroups(
        ActiveTurnCompactionRequest request,
        int groupCount)
    {
        // Use raw groups when the caller supplied no dependency-safe projection.
        if (!request.ProjectedEligiblePrefixes.TryGetValue(groupCount, out var projected))
        {
            return request.EligiblePrefix.Take(groupCount).ToArray();
        }

        var expectedSequences = request.EligiblePrefix.Take(groupCount).Select(group => group.Sequence);

        // Require the projection to preserve the exact selected sequence.
        if (projected.Count != groupCount
            || !projected.Select(group => group.Sequence).SequenceEqual(expectedSequences))
        {
            throw new ModelProviderException(
                "The projected active-turn candidate input does not match its eligible prefix.");
        }

        return projected;
    }

    private sealed record CandidateProfileSelection(
        ModelProfileId ProfileId,
        int ContextWindowTokens,
        int OutputReserveTokens,
        ReasoningLevel ReasoningLevel,
        WorkloadClass WorkloadClass,
        ModelCapabilitySet RequiredCapabilities,
        ModelSelectionConstraints SelectionConstraints,
        ModelSensitiveDataPolicy? SensitiveDataPolicy,
        ModelCostMetadata? Cost,
        int MaximumOutputTokens,
        bool EnforcesRequestOutputTokenLimit,
        ModelProviderInstructions? ProviderInstructions);

    private sealed record CandidateInputProjection(
        string Json,
        CandidateEnvelope Envelope);

    private sealed record CandidateEnvelope(
        int PriorSummaryVersion,
        long ThroughGroupSequence,
        int SelectedGroupCount,
        IReadOnlyList<long> CoveredGroupSequences,
        ActiveTurnFileLists FileLists);

    private sealed class ModelCandidateAttempt : IActiveTurnCompactionCandidateAttempt
    {
        private readonly CandidateEnvelope _envelope;
        private readonly IModelProvider _model;
        private ModelStreamRequest _request;

        public ModelCandidateAttempt(
            IModelProvider model,
            ModelStreamRequest request,
            CandidateEnvelope envelope)
        {
            _model = model;
            _request = request;
            _envelope = envelope;
        }

        public ModelRequestAdmissionEstimate AdmissionEstimate =>
            ModelRequestAdmissionEstimator.Estimate(_request);

        public ModelStreamRequest PreparedRequest => _request;

        public int SelectedGroupCount => _envelope.SelectedGroupCount;

        public ModelUsage? ObservedUsage { get; private set; }

        public void SetSubmissionObserver(Action? submissionObserver)
        {
            _request = _request with { SubmissionObserver = submissionObserver };
        }

        public async Task<ActiveTurnCandidateGeneration> ExecuteAsync(
            CancellationToken cancellationToken = default)
        {
            // Collect text while retaining provider usage and completion state.
            var response = new StringBuilder();
            ModelFinishReason? finishReason = null;

            // Consume the prepared request without accepting structured output.
            await foreach (var chunk in _model.StreamAsync(_request, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObservedUsage = chunk.Usage ?? ObservedUsage;
                finishReason = chunk.FinishReason ?? finishReason;

                // Reject output that is not summary text.
                if (chunk.Output is not null)
                {
                    throw new MalformedModelOutputException(
                        "The active-turn compaction model returned an unsupported structured output kind.");
                }

                // Append only text supplied by this chunk.
                if (chunk.Text is not null)
                {
                    response.Append(chunk.Text);
                }
            }

            // Require normal completion before accepting the summary.
            if (finishReason is not null and not ModelFinishReason.Stop)
            {
                throw new MalformedModelOutputException(
                    "The active-turn compaction model did not complete the summary normally.");
            }

            // Remove model-written file inventories before attaching the host-owned coverage and file lists.
            var summaryText = RemoveModelFileSections(response.ToString().Trim());

            // Reject empty text after removing model-written file inventories.
            if (string.IsNullOrWhiteSpace(summaryText))
            {
                throw new MalformedModelOutputException(
                    "The active-turn compaction model returned an empty summary.");
            }

            return new ActiveTurnCandidateGeneration(
                new ActiveTurnCompactionCandidate
                {
                    SchemaVersion = 2,
                    PriorSummaryVersion = _envelope.PriorSummaryVersion,
                    ThroughGroupSequence = _envelope.ThroughGroupSequence,
                    CoveredGroupSequences = _envelope.CoveredGroupSequences.ToArray(),
                    SummaryText = summaryText,
                    FilesRead = _envelope.FileLists.FilesRead.ToArray(),
                    FilesChanged = _envelope.FileLists.FilesChanged.ToArray(),
                },
                ObservedUsage);
        }

        private static string RemoveModelFileSections(string summaryText)
        {
            // Track retained text ranges while scanning Markdown sections.
            var content = new StringBuilder(summaryText.Length);
            var copyStart = 0;
            var lineStart = 0;
            var removingFileSection = false;

            // Find file-list sections without changing other summary text.
            while (lineStart < summaryText.Length)
            {
                var lineEnd = summaryText.IndexOf('\n', lineStart);

                // Treat the final unterminated line as a complete line.
                if (lineEnd < 0)
                {
                    lineEnd = summaryText.Length;
                }

                var line = summaryText.AsSpan(lineStart, lineEnd - lineStart);

                // Change retained ranges only at Markdown headings.
                if (IsMarkdownHeading(line, out var heading))
                {
                    var startsFileSection = heading.Equals(
                            "Files read",
                            StringComparison.OrdinalIgnoreCase)
                        || heading.Equals(
                            "Files changed",
                            StringComparison.OrdinalIgnoreCase);

                    // Copy text before the first file-list heading.
                    if (startsFileSection && !removingFileSection)
                    {
                        content.Append(summaryText.AsSpan(copyStart, lineStart - copyStart));
                        removingFileSection = true;
                    }

                    // Resume retained text at the next non-file heading.
                    else if (!startsFileSection && removingFileSection)
                    {
                        copyStart = lineStart;
                        removingFileSection = false;
                    }
                }

                lineStart = lineEnd + 1;
            }

            // Copy the final range unless it belongs to a file-list section.
            if (!removingFileSection)
            {
                content.Append(summaryText.AsSpan(copyStart));
            }

            return content.ToString().TrimEnd();
        }

        private static bool IsMarkdownHeading(
            ReadOnlySpan<char> line,
            out ReadOnlySpan<char> heading)
        {
            // Normalize heading edges before counting its markers.
            line = line.Trim();
            var headingEnd = 0;

            // Count the heading markers before checking Markdown spacing.
            while (headingEnd < line.Length && line[headingEnd] == '#')
            {
                headingEnd++;
            }

            // Require a supported heading level followed by whitespace.
            if (headingEnd is < 1 or > 6
                || headingEnd == line.Length
                || !char.IsWhiteSpace(line[headingEnd]))
            {
                heading = [];
                return false;
            }

            heading = line[headingEnd..].Trim().TrimEnd('#').TrimEnd();
            return heading.Length > 0;
        }
    }
}

/// <summary>Bounded candidate orchestration with validation and failure preservation.</summary>
public sealed class ActiveTurnCompactor : IActiveTurnCompactor
{
    private static readonly ActivitySource ActivitySource = new("Threadsmith.Context.ActiveTurnCompaction");

    private readonly IActiveTurnCompactionCandidateProvider _provider;
    private readonly ActiveTurnCompactionPolicy _policy;
    private readonly TimeProvider _timeProvider;
    private readonly IActiveTurnCompactionValidator _validator;

    /// <summary>Initializes a new instance of the <see cref="ActiveTurnCompactor"/> class.</summary>
    public ActiveTurnCompactor(
        IActiveTurnCompactionCandidateProvider provider,
        IActiveTurnCompactionValidator validator,
        ActiveTurnCompactionPolicy policy,
        IPromptLoader prompts,
        TimeProvider? timeProvider = null)
    {
        // Validate compaction services and policy before retaining them.
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(prompts);
        policy.Validate();

        // Retain the shared services and operation clock.
        _provider = provider;
        _validator = validator;
        _policy = policy;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<ActiveTurnCompactionResult> CompactAsync(
        ActiveTurnCompactionRequest request,
        IActiveTurnCompactionAttemptObserver attemptObserver,
        CancellationToken cancellationToken = default)
    {
        // Validate the operation and start request telemetry.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(attemptObserver);
        var startedAt = _timeProvider.GetTimestamp();
        using var activity = ActivitySource.StartActivity("active_turn.compact");
        activity?.SetTag("threadsmith.run.id", request.RunId.Value.ToString("D"));
        var candidateProfileId = request.CandidateProfile?.ProfileId ?? request.ProfileId;
        activity?.SetTag("threadsmith.model.profile_id", candidateProfileId.Value.ToString("D"));
        activity?.SetTag("threadsmith.active_turn.eligible_source_groups", request.EligiblePrefix.Count);
        activity?.SetTag("threadsmith.active_turn.before_input_tokens", request.BeforeInputTokens);
        activity?.SetTag("threadsmith.active_turn.pressure_target_tokens", request.PressureTargetTokens);
        var calls = 0;
        ActiveTurnCandidateGeneration generation;

        // Prepare each bounded attempt before requesting host admission or consuming a provider call.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IActiveTurnCompactionCandidateAttempt candidateAttempt;

            // Prepare the exact attempt and preserve history on preflight failure.
            try
            {
                candidateAttempt = _provider.PrepareCandidate(request);
            }
            catch (ActiveTurnCompactionCapacityException exception)
            {
                activity?.SetTag("threadsmith.active_turn.outcome", "capacity_exceeded");
                activity?.SetStatus(ActivityStatusCode.Error, "capacity_exceeded");
                return CreateFailure(
                    ActiveTurnCompactionOutcome.CapacityExceeded,
                    exception.Message + " No provider request was sent; the original continuation remains active.",
                    calls,
                    startedAt);
            }
            catch (Exception exception) when (
                exception is TransientModelException
                    or ModelProviderTimeoutException
                    or ModelProviderException
                    or MalformedModelOutputException)
            {
                activity?.SetTag("threadsmith.active_turn.outcome", "preflight_failure");
                activity?.SetStatus(ActivityStatusCode.Error, "preflight_failure");
                return CreateFailure(
                    ActiveTurnCompactionOutcome.ProviderFailure,
                    "The candidate request failed preflight before provider I/O; the original continuation remains active.",
                    calls,
                    startedAt);
            }

            var attempt = calls + 1;
            var invocationId = Guid.NewGuid();

            // Require host admission before consuming a provider call.
            if (!await attemptObserver.TryBeforeProviderCallAsync(
                request,
                attempt,
                invocationId,
                candidateAttempt,
                cancellationToken))
            {
                activity?.SetTag("threadsmith.active_turn.outcome", "budget_admission_rejected");
                activity?.SetStatus(ActivityStatusCode.Error, "budget_admission_rejected");
                return CreateFailure(
                    ActiveTurnCompactionOutcome.AdmissionRejected,
                    "Host admission rejected the prepared summary-and-continuation path before provider I/O.",
                    calls,
                    startedAt);
            }

            // Execute the admitted attempt and report its terminal usage even on retry or cancellation.
            calls++;
            var attemptStartedAt = _timeProvider.GetTimestamp();
            var attemptOutcome = ActiveTurnCompactionAttemptOutcome.Failed;
            ModelUsage? attemptUsage = null;

            // Run the admitted request under the bounded retry policy.
            try
            {
                generation = await candidateAttempt.ExecuteAsync(cancellationToken);
                attemptUsage = candidateAttempt.ObservedUsage ?? generation.Usage;
                attemptOutcome = ActiveTurnCompactionAttemptOutcome.Completed;
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                attemptOutcome = ActiveTurnCompactionAttemptOutcome.Cancelled;
                activity?.SetStatus(ActivityStatusCode.Error, "cancelled");
                throw;
            }
            catch (Exception exception) when (
                (exception is TransientModelException or ModelProviderTimeoutException)
                && calls <= _policy.MaximumProviderRetries
                && calls < _policy.MaximumProviderCalls)
            {
                continue;
            }
            catch (Exception exception) when (
                exception is TransientModelException
                    or ModelProviderTimeoutException
                    or ModelProviderException
                    or MalformedModelOutputException)
            {
                activity?.SetTag("threadsmith.active_turn.outcome", "provider_failure");
                activity?.SetStatus(ActivityStatusCode.Error, "provider_failure");
                return CreateFailure(
                    ActiveTurnCompactionOutcome.ProviderFailure,
                    "The candidate provider failed within the bounded call budget; the original continuation remains active.",
                    calls,
                    startedAt);
            }

            // Report terminal usage even after retry, cancellation, or failure.
            finally
            {
                attemptUsage = candidateAttempt.ObservedUsage ?? attemptUsage;
                await attemptObserver.AfterProviderCallAsync(
                    request,
                    calls,
                    invocationId,
                    attemptOutcome,
                    attemptUsage,
                    _timeProvider.GetElapsedTime(attemptStartedAt),
                    CancellationToken.None);
            }
        }

        // Reject untrusted candidate content before constructing any replacement summary.
        var validation = _validator.Validate(request, generation.Candidate);

        // Return validation failure without creating replacement state.
        if (!validation.IsValid || validation.SanitizedContent is not { } content)
        {
            activity?.SetTag("threadsmith.active_turn.outcome", "validation_rejected");
            activity?.SetTag(
                "threadsmith.active_turn.rejection_reason",
                validation.RejectionReason.ToString());
            activity?.SetStatus(ActivityStatusCode.Error, "validation_rejected");
            return new ActiveTurnCompactionResult
            {
                Outcome = ActiveTurnCompactionOutcome.ValidationRejected,
                Rationale = $"Candidate validation rejected the replacement ({validation.RejectionReason}).",
                ProviderCalls = calls,
                Usage = generation.Usage,
                Duration = _timeProvider.GetElapsedTime(startedAt),
            };
        }

        // Freeze the validated cumulative summary and its identity for later atomic request rebuilding.
        var selectedGroupCount = generation.Candidate.CoveredGroupSequences.Count
            - (request.PriorSummary?.CoveredGroupSequences.Count ?? 0);
        activity?.SetTag("threadsmith.active_turn.source_groups", selectedGroupCount);
        var version = checked((request.PriorSummary?.Version ?? 0) + 1);
        var summary = new ActiveTurnCompactionSummary
        {
            Version = version,
            ThroughGroupSequence = generation.Candidate.ThroughGroupSequence,
            CoveredGroupSequences = generation.Candidate.CoveredGroupSequences.ToArray(),
            Content = content,
            FilesRead = generation.Candidate.FilesRead.ToArray(),
            FilesChanged = generation.Candidate.FilesChanged.ToArray(),
            ContentHash = "sha256:" + Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(content))),
        };
        activity?.SetTag("threadsmith.active_turn.summary_version", version);
        activity?.SetTag("threadsmith.active_turn.summary_hash", summary.ContentHash);
        activity?.SetTag("threadsmith.active_turn.provider_calls", calls);
        activity?.SetTag("threadsmith.active_turn.outcome", "completed");
        activity?.SetStatus(ActivityStatusCode.Ok);
        return new ActiveTurnCompactionResult
        {
            Outcome = ActiveTurnCompactionOutcome.Completed,
            Summary = summary,
            Rationale = "A validated cumulative active-turn summary is ready for atomic request rebuilding.",
            ProviderCalls = calls,
            Usage = generation.Usage,
            Duration = _timeProvider.GetElapsedTime(startedAt),
        };
    }

    private ActiveTurnCompactionResult CreateFailure(
        ActiveTurnCompactionOutcome outcome,
        string rationale,
        int calls,
        long startedAt)
    {
        return new ActiveTurnCompactionResult
        {
            Outcome = outcome,
            Rationale = rationale,
            ProviderCalls = calls,
            Duration = _timeProvider.GetElapsedTime(startedAt),
        };
    }
}

/// <summary>Projects one validated active-turn summary as earlier assistant notes.</summary>
public static class ActiveTurnSummaryFormatter
{
    /// <summary>Creates one historical assistant message without changing system or current-user messages.</summary>
    public static ModelMessage CreateMessage(int version, string content, IPromptLoader prompts)
    {
        // Validate the summary identity and rendering inputs.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        ArgumentNullException.ThrowIfNull(prompts);

        // Wrap the summary as historical assistant notes, not host instructions.
        return new ModelMessage
        {
            Role = ModelMessageRole.Assistant,
            SectionId = "active-turn-summary",
            Content =
            [
                new ModelContentPart
                {
                    Content = prompts.Render(
                        PromptFileNames.ContextActiveTurnSummaryUntrustedWrapper,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["Version"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["SummaryContent"] = content,
                        }),
                },
            ],
        };
    }

    /// <summary>Appends cumulative host-observed file lists to one model-written summary.</summary>
    public static string Render(
        string summaryText,
        IReadOnlyList<string> filesRead,
        IReadOnlyList<string> filesChanged,
        IPromptLoader prompts,
        bool includeFileLists = true)
    {
        // Validate the summary and host file inventories before rendering.
        ArgumentException.ThrowIfNullOrWhiteSpace(summaryText);
        ArgumentNullException.ThrowIfNull(filesRead);
        ArgumentNullException.ThrowIfNull(filesChanged);
        ArgumentNullException.ThrowIfNull(prompts);

        // Preserve text-only summaries when file inventories are disabled.
        if (!includeFileLists)
        {
            return summaryText.Trim();
        }

        // Append host-owned file inventories using platform line endings.
        var fileLists = PromptAssetRenderer.RenderWithPlatformLineEndings(
            prompts,
            PromptFileNames.ContextActiveTurnSummaryHostFileLists,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["FilesRead"] = RenderFileList(filesRead),
                ["FilesChanged"] = RenderFileList(filesChanged),
            });
        return summaryText.Trim() + Environment.NewLine + Environment.NewLine + fileLists;
    }

    private static string RenderFileList(IReadOnlyList<string> paths)
    {
        // Render an explicit empty-list receipt when no paths were observed.
        if (paths.Count == 0)
        {
            return "- None.";
        }

        return string.Join(Environment.NewLine, paths.Select(path => "- " + JsonSerializer.Serialize(path)));
    }
}

/// <summary>Cumulative host-observed file lists carried across updated summaries.</summary>
internal sealed record ActiveTurnFileLists(
    IReadOnlyList<string> FilesRead,
    IReadOnlyList<string> FilesChanged);

/// <summary>Combines prior and newly observed file lists in first-seen order.</summary>
internal static class ActiveTurnFileListBuilder
{
    /// <summary>Builds cumulative deduplicated file lists for one selected group prefix.</summary>
    public static ActiveTurnFileLists Build(
        ActiveTurnCompactionSummary? priorSummary,
        IReadOnlyList<ActiveTurnContinuationGroup> groups)
    {
        // Initialize cumulative inventories from the validated group input.
        ArgumentNullException.ThrowIfNull(groups);
        var filesRead = new List<string>();
        var filesChanged = new List<string>();

        // Preserve prior paths before adding newly observed paths.
        AddDistinct(priorSummary?.FilesRead ?? [], filesRead);
        AddDistinct(priorSummary?.FilesChanged ?? [], filesChanged);
        AddDistinct(groups.SelectMany(group => group.FilesRead), filesRead);
        AddDistinct(groups.SelectMany(group => group.FilesChanged), filesChanged);
        return new ActiveTurnFileLists(filesRead, filesChanged);
    }

    private static void AddDistinct(
        IEnumerable<string> source,
        ICollection<string> destination)
    {
        // Seed identity checks from paths already retained in the destination.
        var seen = destination.ToHashSet(StringComparer.Ordinal);

        // Preserve first-seen order while adding new nonempty paths.
        foreach (var value in source)
        {
            // Add each usable path only once.
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                destination.Add(value);
            }
        }
    }
}

/// <summary>Reports a host-measured candidate capacity failure without exposing repository content.</summary>
internal sealed class ActiveTurnCompactionCapacityException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ActiveTurnCompactionCapacityException"/> class.</summary>
    public ActiveTurnCompactionCapacityException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ActiveTurnCompactionCapacityException"/> class.</summary>
    public ActiveTurnCompactionCapacityException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ActiveTurnCompactionCapacityException"/> class.</summary>
    public ActiveTurnCompactionCapacityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
