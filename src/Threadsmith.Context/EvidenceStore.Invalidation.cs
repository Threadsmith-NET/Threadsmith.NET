namespace Threadsmith.Context;

using Threadsmith.Core;

/// <content>Finite invalidation history keeps a conservative cutoff when exact keys no longer fit.</content>
public sealed partial class EvidenceStore
{
    // Count strings for each index owner, even when shared, plus fixed collection/record allowance.
    private static long EstimateInvalidationBytes(string indexKey, Invalidation change) =>
        256L + (2L * (indexKey.Length + (long)change.Key.Length + change.Reason.Length));

    // Caller holds _gate. Never forget an observation needed by a producer still in flight.
    // Overflow loses selectivity, not freshness protection. The single cutoff survives session release.
    private void FoldInvalidations()
    {
        _overflowInvalidation = new(
            string.Empty,
            "Evidence invalidation history exceeded retention limits; source freshness requires a new read.",
            _latestInvalidationAt,
            _invalidationSequence);
        _invalidations.Clear();
        _invalidationWatermarks.Clear();
        _invalidationEntries = 0;
        _invalidationBytes = 0;
        foreach (var item in _items.Values.ToArray())
        {
            Store(item);
        }

        TrimResident();
    }

    // Caller holds _gate. Non-source evidence and observations after the cutoff remain eligible.
    private Evidence ApplyOverflowInvalidation(Evidence evidence)
    {
        if (!evidence.IsStale && _overflowInvalidation is { } change
            && (evidence.InvalidationKeys.Any(key => ObserveKeyAt(evidence, key) <= change.ChangedAt)
                || SourceEvidence.Dependencies(evidence).Any(dependency =>
                    (dependency.ObservedAt ?? evidence.CollectedAt) <= change.ChangedAt)))
        {
            return evidence with { IsStale = true, StaleReason = change.Reason };
        }

        return evidence;
    }
}
