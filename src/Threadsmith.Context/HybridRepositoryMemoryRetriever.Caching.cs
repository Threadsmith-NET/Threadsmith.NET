namespace Threadsmith.Context;

using Threadsmith.Core;

/// <content>Automatic ranking reuse is bounded by snapshot identity and retention eligibility.</content>
public sealed partial class HybridRepositoryMemoryRetriever
{
    private readonly Dictionary<string, AutomaticRanking> _automaticRankingCache = new(StringComparer.Ordinal);

    private RepositoryMemoryRetrievalResult? CachedAutomaticRanking(
        string rankingKey,
        IManagedRepositoryMemoryStore store,
        DateTimeOffset cutoff,
        string queryKey)
    {
        // Equal revisions from different physical stores are not interchangeable.
        if (!_automaticRankingCache.TryGetValue(rankingKey, out var cached)
            || !ReferenceEquals(cached.Scope, store.RevisionScope)
            || cutoff < cached.Cutoff || cutoff > cached.OldestCompletion)
        {
            return null;
        }

        // Exact-cutoff rows remain eligible. A backward clock or longer retention needs a new read.
        return cached.Result with
        {
            QueryEmbeddingCacheHit = _queryCache.ContainsKey(queryKey),
            RankingCacheHit = true,
        };
    }

    private sealed record AutomaticRanking(
        object Scope,
        DateTimeOffset Cutoff,
        DateTimeOffset OldestCompletion,
        RepositoryMemoryRetrievalResult Result);
}
