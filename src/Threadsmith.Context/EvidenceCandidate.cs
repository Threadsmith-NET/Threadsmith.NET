namespace Threadsmith.Context;

using System.Security.Cryptography;
using System.Text;
using Threadsmith.Core;

/// <summary>Payload-free context candidate. Neither its identity nor its content hash grants recovery access.</summary>
public sealed record EvidenceCandidate(Evidence Metadata, string ContentHash);

/// <summary>Shares context ordering and payload-free projection across resident and archive selection.</summary>
internal static class EvidenceSelection
{
    /// <summary>Preserves the content token estimate before removing the payload.</summary>
    internal static Evidence Metadata(Evidence item) => item with
    {
        Content = string.Empty,
        EstimatedTokens = item.EstimatedTokens > 0 ? item.EstimatedTokens : TokenEstimator.Estimate(item.Content),
    };

    /// <summary>Captures resident metadata and its duplicate-reduction key.</summary>
    internal static EvidenceCandidate Candidate(Evidence item) => new(
        Metadata(item),
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.Content))));

    /// <summary>Rejects changed payloads or context eligibility before archive recovery.</summary>
    internal static bool Matches(EvidenceCandidate expected, Evidence current, string contentHash) =>
        !current.IsStale
        && current.SessionId == expected.Metadata.SessionId
        && current.RunId == expected.Metadata.RunId
        && current.EvidenceId == expected.Metadata.EvidenceId
        && current.Kind == expected.Metadata.Kind
        && current.Sensitivity == expected.Metadata.Sensitivity
        && current.EstimatedTokens == expected.Metadata.EstimatedTokens
        && contentHash == expected.ContentHash;

    /// <summary>Orders bounded resident candidates by the same keys as archive queries.</summary>
    internal static IOrderedEnumerable<EvidenceCandidate> Order(IEnumerable<EvidenceCandidate> items, EvidenceArchiveOrder order) =>
        items.OrderBy(item => item.Metadata, Comparer<Evidence>.Create((left, right) => Compare(left, right, order)));

    /// <summary>Compares context sort keys without payload access.</summary>
    internal static int Compare(Evidence left, Evidence right, EvidenceArchiveOrder order)
    {
        if (order == EvidenceArchiveOrder.ParentContext)
        {
            var decision = (right.Kind == EvidenceKind.Decision).CompareTo(left.Kind == EvidenceKind.Decision);
            if (decision != 0)
            {
                return decision;
            }
        }

        if (order != EvidenceArchiveOrder.Identity)
        {
            var relevance = right.Relevance.CompareTo(left.Relevance);
            if (relevance != 0)
            {
                return relevance;
            }
        }

        if (order == EvidenceArchiveOrder.ParentContext)
        {
            var collected = left.CollectedAt.CompareTo(right.CollectedAt);
            if (collected != 0)
            {
                return collected;
            }
        }

        return left.EvidenceId.Value.CompareTo(right.EvidenceId.Value);
    }
}
