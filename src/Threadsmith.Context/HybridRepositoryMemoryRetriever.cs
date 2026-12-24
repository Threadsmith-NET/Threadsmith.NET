namespace Threadsmith.Context;

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Threadsmith.Core;

/// <summary>Small exact hybrid search with snapshot-consistent candidates and bounded turn-query caches.</summary>
public sealed partial class HybridRepositoryMemoryRetriever : IHybridRepositoryMemoryRetriever, IRepositoryMemorySearch, IDisposable
{
    private const double FusionConstant = 60;
    private static readonly HashSet<string> StopWords = new(
        ["a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "how", "i", "in", "is", "it", "of", "on", "or", "please", "that", "the", "this", "to", "was", "we", "what", "when", "where", "which", "with", "you"],
        StringComparer.Ordinal);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ITextEmbeddingGenerator _generator;
    private readonly ITextCrossEncoder? _crossEncoder;
    private readonly Dictionary<string, TextEmbeddingResult> _queryCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RepositoryMemoryRetrievalResult> _rankingCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _conceptCache = new(StringComparer.Ordinal);
    private readonly IManagedRepositoryMemoryStore _store;
    private readonly TimeProvider _timeProvider;
    private (string RepositoryIdentity, string SpaceId, DateTimeOffset CompletedAt, Guid Id)? _automaticRepairCursor;

    /// <summary>Initializes a new instance of the <see cref="HybridRepositoryMemoryRetriever"/> class.</summary>
    public HybridRepositoryMemoryRetriever(
        IManagedRepositoryMemoryStore store,
        ITextEmbeddingGenerator generator,
        ITextCrossEncoder? crossEncoder = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(generator);
        _store = store;
        _generator = generator;
        _crossEncoder = crossEncoder;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<RepositoryMemoryRetrievalResult> RetrieveAsync(
        RepositoryMemoryRetrievalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Options.Validate();
        var query = BuildQuery(request, out var bounded, out var recallQuery);
        var search = new RepositoryMemorySearchRequest
        {
            RepositoryIdentity = request.RepositoryIdentity,
            Query = query,
            RecallQuery = recallQuery,
            QueryBounded = bounded,
            Options = RepositoryMemorySearchOptions.ForRecall(request.Options),
            Ownership = RepositoryMemoryOwnership.Ordinary,
            RequireSemanticMatch = true,
            UserTurnId = request.UserTurnId,
            Concepts = request.Concepts,
            IntentConcepts = request.IntentConcepts,
            IntentEpoch = request.IntentEpoch,
            SituationalConceptFilterMode = request.Options.SituationalConceptFilterMode,
        };
        var ordinary = await SearchAsync(search, cancellationToken);
        ordinary = ordinary with { Diagnostics = [.. request.Options.ConfigurationDiagnostics, .. ordinary.Diagnostics] };

        // Automatic history has its own result slots and a fresh age-filtered search view.
        var options = request.Options.AutomaticMemory;
        if (!options.Enabled)
        {
            return ordinary;
        }

        if (_store is not IAutomaticMemoryStore automaticStore)
        {
            return ordinary with
            {
                Diagnostics = [.. ordinary.Diagnostics, "Automatic memory: recall store unavailable; history omitted."],
                IsComplete = false,
            };
        }

        var cutoff = options.Cutoff(_timeProvider.GetUtcNow());
        var automatic = await SearchCoreAsync(
            search with
            {
                Ownership = RepositoryMemoryOwnership.Ordinary,
                IncludeStandingPreferences = false,
                AllowEmbeddingRebuild = true,
                SituationalConceptFilterMode = SituationalConceptFilterMode.Off,
                IntentConcepts = null,
                Options = options.Recall,
            },
            automaticStore.ForRecall(cutoff),
            cutoff,
            cancellationToken);
        return ordinary with
        {
            Selected = [.. ordinary.Selected, .. automatic.Selected.Select(candidate => candidate with
            {
                Entry = candidate.Entry with
                {
                    AutomaticTurnId = candidate.Entry.AutomaticTurnId ?? candidate.Entry.SourceRunId ?? candidate.Entry.Id.Value.ToString("D"),
                },
            })],
            Diagnostics = [.. ordinary.Diagnostics,
                $"Automatic memory: cutoff={cutoff:O}; selected={automatic.Selected.Count}; newest completion first; ranking cache hit={automatic.RankingCacheHit}.",
                .. automatic.Diagnostics.Select(message => "Automatic memory: " + message)],
            IsComplete = ordinary.IsComplete && automatic.IsComplete,
            ConceptResolutionPending = ordinary.ConceptResolutionPending || automatic.ConceptResolutionPending,
            QueryEmbeddingCacheHit = ordinary.QueryEmbeddingCacheHit && automatic.QueryEmbeddingCacheHit,
            RankingCacheHit = ordinary.RankingCacheHit && automatic.RankingCacheHit,
        };
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryRetrievalResult> SearchAsync(
        RepositoryMemorySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        return SearchCoreAsync(request, null, null, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
    }

    private async Task<RepositoryMemoryRetrievalResult> SearchCoreAsync(
        RepositoryMemorySearchRequest request,
        IManagedRepositoryMemoryStore? recallStore,
        DateTimeOffset? automaticCutoff,
        CancellationToken cancellationToken)
    {
        var chronological = automaticCutoff is not null;
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RepositoryIdentity);
        request.Options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var store = recallStore ?? _store;
        var concepts = request.Options.ConceptRecallEnabled ? request.Concepts.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MemoryConcepts.MaximumPerTurn).ToArray() : [];
        var semanticMinimum = request.Options.SemanticMinimum;
        var lexicalOptions = request.Options.Lexical;
        var query = request.Query;
        var bounded = request.QueryBounded;
        IReadOnlyList<RepositoryMemoryEntry> standingPreferences = [];
        long? memorySetRevision = null;
        var timer = Stopwatch.StartNew();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var model = _generator.Model;
            if (chronological && _automaticRepairCursor is { } cursor
                && (cursor.RepositoryIdentity != request.RepositoryIdentity || cursor.SpaceId != model.SpaceId))
            {
                _automaticRepairCursor = null;
            }

            var queryKey = model.SpaceId + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query)));
            var diagnostics = new List<string>();
            var crossEncoderModel = request.Options.RerankerEnabled ? GetCrossEncoderModel(diagnostics) : null;
            var minimumKey = string.Join(':', semanticMinimum.ToString("R", CultureInfo.InvariantCulture), request.Options.MaximumQueryTerms, request.Options.MaximumDiagnostics);
            var rerankerKey = request.Options.RerankerEnabled
                ? string.Join(':', crossEncoderModel?.ModelId ?? "unavailable", crossEncoderModel?.MaxInputTokens, crossEncoderModel?.MaxBatchSize, request.Options.RerankerCandidateLimit)
                : "disabled";
            var recallKey = request.RecallQuery is { } recall
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{recall.Instruction.Length}:{recall.Instruction}{recall.TaskIntent}")))
                : "strict";
            var policyKey = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? "off"
                : string.Join(':', MemoryIntentSnapshot.PolicyVersion, request.SituationalConceptFilterMode, request.UserTurnId, request.IntentEpoch, request.IntentConcepts?.CacheKey);
            string RankingKey(long revision) => string.Join(':', request.RepositoryIdentity, revision, request.Ownership, request.IncludeStandingPreferences, request.AllowEmbeddingRebuild, request.RequireSemanticMatch, policyKey, recallKey, request.QueryBounded, request.Options.ConceptRecallEnabled, string.Join(',', concepts), request.Options.ConceptCandidateLimit, request.Options.ConceptFuzzyEnabled, request.Options.ConceptFuzzyMaximumDistance, queryKey, request.Options, minimumKey, rerankerKey);
            string? DegradedKey(string key) => request.UserTurnId is { } turn ? key + ":degraded:" + turn.Value.ToString("D") : null;
            RepositoryMemoryRetrievalResult? CachedRanking(string key)
            {
                if (chronological)
                {
                    return null;
                }

                var degraded = DegradedKey(key);
                return _rankingCache.TryGetValue(key, out var cached)
                    || (degraded is not null && _rankingCache.TryGetValue(degraded, out cached))
                    ? cached with
                    {
                        QueryEmbeddingCacheHit = _queryCache.ContainsKey(queryKey),
                        RankingCacheHit = true,
                        SearchDetails = cached.SearchDetails is { } details ? details with
                        {
                            IntentConceptCount = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? 0 : request.IntentConcepts?.Concepts.Count ?? 0,
                            MixedIntentOrigins = request.SituationalConceptFilterMode != SituationalConceptFilterMode.Off && request.IntentConcepts?.MixedOrigins == true,
                        } : null,
                    }
                    : null;
            }

            // A hit represents the immutable snapshot at this revision read. A miss must use
            // the subsequent snapshot's own revision, since a writer may commit between reads.
            if ((chronological ? _automaticRankingCache.Count : _rankingCache.Count) > 0
                && await store.GetRevisionAsync(request.RepositoryIdentity, cancellationToken) is { } revision)
            {
                var earlyCached = automaticCutoff is { } cutoff
                    ? CachedAutomaticRanking(RankingKey(revision), store, cutoff, queryKey)
                    : CachedRanking(RankingKey(revision));
                if (earlyCached is not null)
                {
                    return earlyCached;
                }
            }

            // Capture candidates and standing preferences together before applying situational search limits.
            var terms = Tokenize(query).Where(term => !StopWords.Contains(term))
                .OrderByDescending(RepositoryMemoryLexicalTerms.IsCodeIdentifier)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(request.Options.MaximumQueryTerms).ToArray();
            var snapshot = await store.GetSnapshotAsync(request.RepositoryIdentity, terms, lexicalOptions, request.Ownership, cancellationToken);
            memorySetRevision = snapshot.Revision;
            standingPreferences = SelectStandingPreferences(snapshot);
            snapshot = request.IncludeStandingPreferences ? snapshot : SelectSituationalSnapshot(snapshot);
            if (request.Options.MaximumResults == 0 || string.IsNullOrWhiteSpace(query) || snapshot.Entries.Count == 0)
            {
                var earlyDiagnostics = request.Options.MaximumResults == 0
                    ? [.. snapshot.Warnings, "Memory selection is disabled by the search result limit."]
                    : string.IsNullOrWhiteSpace(query)
                        ? [.. snapshot.Warnings, "The current situational-memory query is empty."]
                        : snapshot.Warnings;
                return new RepositoryMemoryRetrievalResult([], earlyDiagnostics, snapshot.Revision)
                {
                    StandingPreferences = standingPreferences,
                    SearchDetails = new RepositoryMemorySearchDetails
                    {
                        ConceptFilterMode = request.SituationalConceptFilterMode,
                        IntentEpoch = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? 0 : request.IntentEpoch,
                        IntentConceptCount = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? 0 : request.IntentConcepts?.Concepts.Count ?? 0,
                        MixedIntentOrigins = request.SituationalConceptFilterMode != SituationalConceptFilterMode.Off && request.IntentConcepts?.MixedOrigins == true,
                        Lexical = RepositoryMemorySearchBranchStatus.Completed,
                        FuzzyLexical = snapshot.FuzzyLexicalStatus,
                        LexicalExpansions = snapshot.LexicalExpansions,
                        Semantic = RepositoryMemorySearchBranchStatus.NotRequired,
                        Reranker = request.Options.RerankerEnabled ? RepositoryMemorySearchBranchStatus.NotRequired : RepositoryMemorySearchBranchStatus.Disabled,
                        Concepts = request.Options.ConceptRecallEnabled ? RepositoryMemorySearchBranchStatus.NotRequired : RepositoryMemorySearchBranchStatus.Disabled,
                    },
                };
            }

            diagnostics.InsertRange(0, snapshot.Warnings.Take(request.Options.MaximumDiagnostics));
            var rankKey = RankingKey(snapshot.Revision);

            // Recheck the snapshot revision for stores without a lightweight revision lookup.
            var cached = automaticCutoff is { } snapshotCutoff
                ? CachedAutomaticRanking(rankKey, store, snapshotCutoff, queryKey)
                : CachedRanking(rankKey);
            if (cached is not null)
            {
                return cached;
            }

            // Reuse a compatible prepared query vector before attempting local inference.
            var queryCacheHit = _queryCache.TryGetValue(queryKey, out var embedding);
            if (!queryCacheHit && request.PreparedEmbedding is { } prepared
                && request.PreparedEmbeddingSpaceId == model.SpaceId)
            {
                if (prepared.WasTruncated || prepared.InputTokenCount > model.MaxInputTokens
                    || !EmbeddingValidation.IsValid(model, prepared))
                {
                    throw new ArgumentException("Prepared memory query embedding must represent the complete query.", nameof(request));
                }

                embedding = prepared;
                AddBounded(_queryCache, queryKey, embedding, request.Options.MaximumCacheEntries);
            }

            if (embedding is null)
            {
                try
                {
                    embedding = await _generator.GenerateAsync(query, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!EmbeddingValidation.IsValid(model, embedding))
                    {
                        throw new InvalidOperationException("The query embedding is invalid.");
                    }

                    AddBounded(_queryCache, queryKey, embedding, request.Options.MaximumCacheEntries);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    embedding = null;
                    diagnostics.Add(request.RequireSemanticMatch
                        ? $"Semantic retrieval is unavailable ({exception.GetType().Name}); automatic situational memories were omitted."
                        : $"Semantic retrieval is unavailable ({exception.GetType().Name}); using qualified lexical matches only.");
                }
            }

            if (embedding is not null && request.AllowEmbeddingRebuild)
            {
                var rebuilt = await RebuildEmbeddingsAsync(
                    snapshot,
                    model,
                    diagnostics,
                    store,
                    chronological,
                    chronological ? request.Options.MaximumResults : null,
                    cancellationToken);
                if (rebuilt)
                {
                    // Both rankings must observe precisely the same content and vector generation after rebuild.
                    snapshot = await store.GetSnapshotAsync(request.RepositoryIdentity, terms, lexicalOptions, request.Ownership, cancellationToken);
                    memorySetRevision = snapshot.Revision;
                    standingPreferences = SelectStandingPreferences(snapshot);
                    snapshot = request.IncludeStandingPreferences ? snapshot : SelectSituationalSnapshot(snapshot);
                    rankKey = RankingKey(snapshot.Revision);
                }
            }

            // Rank lexical and semantic matches independently against the same admitted snapshot.
            var entryIds = snapshot.Entries.Select(entry => entry.Id).ToHashSet();
            var lexicalMatches = snapshot.LexicalMatches.Where(match => entryIds.Contains(match.Id))
                .GroupBy(match => match.Id)
                .Select(group => group.OrderBy(match => match.IsFuzzy).ThenBy(match => match.Bm25).First())
                .ToArray();
            var lexicalPool = lexicalMatches.OrderBy(match => match.IsFuzzy).ThenBy(match => match.Bm25).ThenBy(match => match.Id.Value)
                .ToArray();
            var lexical = lexicalPool.Select((match, index) => (match.Id, Rank: index + 1)).ToDictionary(match => match.Id, match => match.Rank);
            var lexicalById = lexicalPool.ToDictionary(match => match.Id);
            var semantic = embedding is null
                ? []
                : snapshot.Entries.Where(entry => IsCompatible(entry, model))
                    .Select(entry => (entry.Id, Similarity: Cosine(embedding.Vector.Span, entry.Embedding.Span)))
                    .Where(match => match.Similarity > semanticMinimum)
                    .OrderByDescending(match => match.Similarity).ThenBy(match => match.Id.Value)
                    .Select((match, index) => (match.Id, match.Similarity, Rank: index + 1))
                    .ToDictionary(match => match.Id, match => (match.Similarity, match.Rank));

            // Resolve concepts within this snapshot's vocabulary, retaining exact and fuzzy results separately.
            var resolvedConcepts = new HashSet<string>(StringComparer.Ordinal);
            var vocabulary = snapshot.Entries.SelectMany(entry => entry.Concepts).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var pending = new List<string>();
            string ConceptKey(string concept) => string.Join(':', request.RepositoryIdentity, snapshot.Revision, request.Ownership, request.IncludeStandingPreferences, request.Options.ConceptFuzzyEnabled, request.Options.ConceptFuzzyMaximumDistance, concept);
            foreach (var concept in concepts)
            {
                if (!chronological && _conceptCache.TryGetValue(ConceptKey(concept), out var resolved))
                {
                    resolvedConcepts.UnionWith(resolved);
                }
                else if (vocabulary.Contains(concept, StringComparer.Ordinal))
                {
                    resolvedConcepts.Add(concept);
                    if (!chronological)
                    {
                        AddBounded(_conceptCache, ConceptKey(concept), (IReadOnlyList<string>)[concept], request.Options.MaximumCacheEntries);
                    }
                }
                else
                {
                    pending.Add(concept);
                }
            }

            MemoryTermResolution resolution = new([]);
            if (pending.Count > 0 && request.Options.ConceptFuzzyEnabled && store is IRepositoryMemoryTermResolver resolver)
            {
                resolution = await resolver.ResolveTermsAsync(new RepositoryMemoryVocabularySnapshot(request.RepositoryIdentity, snapshot.Revision, vocabulary) { Ownership = request.Ownership, IncludeStandingPreferences = request.IncludeStandingPreferences }, pending, request.Options.ConceptFuzzyMaximumDistance, cancellationToken);
            }
            else if (pending.Count > 0 && request.Options.ConceptFuzzyEnabled)
            {
                resolution = new MemoryTermResolution([], "Concept fuzzy resolver unavailable; using exact concept matches only.");
            }

            if (resolution.DegradedReason is { } reason)
            {
                diagnostics.Add(reason);
            }

            foreach (var concept in pending)
            {
                var resolved = resolution.Matches.Where(match => match.Query == concept).Select(match => match.Term).ToArray();
                resolvedConcepts.UnionWith(resolved);
                if (!chronological && resolution.DegradedReason is null)
                {
                    AddBounded(_conceptCache, ConceptKey(concept), (IReadOnlyList<string>)resolved, request.Options.MaximumCacheEntries);
                }
            }

            foreach (var match in resolution.Matches)
            {
                diagnostics.Add($"Concept {match.Query} -> {match.Term}: spellfix distance={match.Distance}.");
            }

            var conceptMatches = snapshot.Entries
                .Select(entry => (entry.Id, Matches: entry.Concepts.Intersect(resolvedConcepts, StringComparer.Ordinal).ToArray()))
                .Where(item => item.Matches.Length > 0)
                .OrderBy(item => item.Id.Value)
                .ToDictionary(item => item.Id, item => item.Matches);

            // Reuse semantic qualification before any candidate window or fallback is constructed.
            // Lexical evidence still contributes its existing RRF rank for admitted memories.
            var ranked = snapshot.Entries.Where(entry => request.RequireSemanticMatch
                    ? semantic.ContainsKey(entry.Id)
                    : lexical.ContainsKey(entry.Id) || semantic.ContainsKey(entry.Id) || conceptMatches.ContainsKey(entry.Id))
                .Select(entry =>
                {
                    int? lexicalRank = lexical.TryGetValue(entry.Id, out var rank) ? rank : null;
                    var hasSemantic = semantic.TryGetValue(entry.Id, out var vectorMatch);
                    int? semanticRank = hasSemantic ? vectorMatch.Rank : null;
                    var score = (lexicalRank is { } left ? 1d / (FusionConstant + left) : 0)
                        + (semanticRank is { } right ? 1d / (FusionConstant + right) : 0);
                    return new RepositoryMemoryRetrievalCandidate(entry, score, lexicalRank, semanticRank, hasSemantic ? vectorMatch.Similarity : null)
                    {
                        ConceptMatches = conceptMatches.GetValueOrDefault(entry.Id) ?? [],
                        LexicalScore = lexicalById.GetValueOrDefault(entry.Id)?.Bm25,
                        MatchedTerms = lexicalById.GetValueOrDefault(entry.Id)?.MatchedTerms ?? [],
                    };
                })
                .OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Entry.Id.Value).ToArray();

            // Retain discovery evidence before concept policy removes candidates from the comparison pool.
            var discovered = ranked;
            var policyDecisions = ranked.ToDictionary(candidate => candidate.Entry.Id, candidate =>
                MemoryIntentPolicy.Decide(request, candidate.Entry));
            if (request.SituationalConceptFilterMode != SituationalConceptFilterMode.Off)
            {
                foreach (var group in policyDecisions.Values.GroupBy(reason => reason))
                {
                    diagnostics.Add($"Situational concept policy v1 {request.SituationalConceptFilterMode}: {group.Key}={group.Count()}.");
                }
            }

            if (request.SituationalConceptFilterMode == SituationalConceptFilterMode.Enforce)
            {
                ranked = [.. ranked.Where(candidate => policyDecisions[candidate.Entry.Id] != "concept_nonmatch_policy")];
            }

            // Use the newest qualified candidates for bounded automatic reranking, not an older relevance window.
            if (chronological)
            {
                ranked = [.. ranked.OrderByDescending(candidate => candidate.Entry.CreatedAt)
                    .ThenByDescending(candidate => candidate.Entry.Id.Value)];
            }

            var hybridCandidates = ranked.Count(candidate => candidate.LexicalRank is not null || candidate.SemanticRank is not null);
            var conceptOnlyCandidates = ranked.Length - hybridCandidates;
            var comparedCandidates = request.Options.RerankerEnabled
                ? Math.Min(hybridCandidates, request.Options.RerankerCandidateLimit)
                    + Math.Min(conceptOnlyCandidates, request.Options.ConceptRecallEnabled ? request.Options.ConceptCandidateLimit : 0)
                : 0;
            var (selected, rerankerStatus, pairTruncated, inputFailure) = await RerankAsync(
                ranked, query, request.RecallQuery, request.Options, crossEncoderModel, diagnostics, cancellationToken);

            // Preserve pre-limit scores so candidate evidence can distinguish filtering, comparison, and delivery omissions.
            var qualifiedById = discovered.ToDictionary(candidate => candidate.Entry.Id);
            var scoredById = selected.ToDictionary(candidate => candidate.Entry.Id);
            var scoredQueryTokens = selected.FirstOrDefault()?.RerankerQueryTokens;
            var scoredUsedQueryTokens = selected.FirstOrDefault()?.RerankerUsedQueryTokens;
            var resultLimitOmissions = Math.Max(0, selected.Length - request.Options.MaximumResults);

            // Automatic history gives the newest qualified candidates the available slots, even after reranking.
            var ordered = chronological
                ? selected.OrderByDescending(candidate => candidate.Entry.CreatedAt)
                    .ThenByDescending(candidate => candidate.Entry.Id.Value)
                : (IEnumerable<RepositoryMemoryRetrievalCandidate>)selected;
            selected = [.. ordered.Take(request.Options.MaximumResults)];
            var selectedIds = selected.Select(candidate => candidate.Entry.Id).ToHashSet();
            var candidateEvidence = snapshot.Entries.Take(request.Options.MaximumDiagnostics).Select(entry =>
            {
                qualifiedById.TryGetValue(entry.Id, out var qualified);
                scoredById.TryGetValue(entry.Id, out var scored);
                var outcome = selectedIds.Contains(entry.Id) ? "selected"
                    : request.RequireSemanticMatch && !semantic.ContainsKey(entry.Id)
                        ? embedding is null || !IsCompatible(entry, model) ? "semantic scoring unavailable" : "semantic threshold"
                    : request.SituationalConceptFilterMode == SituationalConceptFilterMode.Enforce && policyDecisions.GetValueOrDefault(entry.Id) == "concept_nonmatch_policy" ? "concept_nonmatch_policy"
                    : qualified is null ? "no branch match"
                    : scored is not null ? "result limit"
                    : rerankerStatus == RepositoryMemorySearchBranchStatus.Completed ? "comparison window"
                    : "concept-only deferred without complete reranking";
                return new RepositoryMemoryCandidateSearchEvidence(
                    entry.Id,
                    outcome,
                    qualified?.LexicalRank,
                    qualified?.SemanticRank,
                    qualified?.ConceptMatches.Count > 0,
                    scored?.CrossEncoderScore,
                    scored?.RerankerQueryTokens,
                    scored?.RerankerDocumentTokens)
                {
                    ExactConceptDiscovery = qualified?.ConceptMatches.Intersect(concepts, StringComparer.Ordinal).Any() == true,
                    SpellingAssistedConceptDiscovery = qualified?.ConceptMatches.Except(concepts, StringComparer.Ordinal).Any() == true,
                    ConceptPolicyDecision = policyDecisions.GetValueOrDefault(entry.Id),
                    Ownership = entry.Ownership,
                    MatchedTerms = qualified?.MatchedTerms ?? [],
                };
            }).ToArray();

            foreach (var expansion in snapshot.LexicalExpansions)
            {
                diagnostics.Add($"Lexical {expansion.Query} -> {expansion.Term}: spellfix distance={expansion.Distance}.");
            }

            if (concepts.Length > 0)
            {
                diagnostics.Add($"Active memory concepts: {string.Join(", ", concepts)}; concept-qualified candidates={conceptMatches.Count}.");
            }

            var truncated = bounded || embedding?.WasTruncated == true || embedding?.InputTokenCount > model.MaxInputTokens;
            if (truncated)
            {
                diagnostics.Add("The query was bounded or truncated; current instructions precede task context.");
            }

            diagnostics.Add($"Memory search used embedding space {model.SpaceId}; semanticMinimum={minimumKey}, lexical={lexical.Count}, semantic={semantic.Count}, selected={selected.Length}, elapsed={timer.Elapsed.TotalMilliseconds:F1}ms.");
            foreach (var evidence in candidateEvidence.Where(item => item.Outcome != "selected"))
            {
                diagnostics.Add($"Memory {evidence.Id.Value:D}: {evidence.Outcome}.");
            }

            IReadOnlyList<string> boundedDiagnostics = diagnostics.Count <= request.Options.MaximumDiagnostics
                ? diagnostics : [.. diagnostics.Take(request.Options.MaximumDiagnostics - 1), $"Omitted {diagnostics.Count - request.Options.MaximumDiagnostics + 1} additional memory diagnostics."];
            var degraded = snapshot.FuzzyLexicalStatus == RepositoryMemorySearchBranchStatus.Unavailable || embedding is null || rerankerStatus is RepositoryMemorySearchBranchStatus.Unavailable or RepositoryMemorySearchBranchStatus.Incomplete || resolution.DegradedReason is not null || snapshot.Entries.Any(entry => !IsCompatible(entry, model));
            var result = new RepositoryMemoryRetrievalResult(selected, boundedDiagnostics, snapshot.Revision, truncated, queryCacheHit, false)
            {
                StandingPreferences = standingPreferences,
                IsComplete = !degraded && !truncated,
                SearchDetails = new RepositoryMemorySearchDetails
                {
                    ConceptFilterMode = request.SituationalConceptFilterMode,
                    IntentEpoch = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? 0 : request.IntentEpoch,
                    IntentConceptCount = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? 0 : request.IntentConcepts?.Concepts.Count ?? 0,
                    MixedIntentOrigins = request.SituationalConceptFilterMode != SituationalConceptFilterMode.Off && request.IntentConcepts?.MixedOrigins == true,
                    RerankerModelId = crossEncoderModel?.ModelId,
                    RerankerQueryTokens = scoredQueryTokens,
                    RerankerUsedQueryTokens = scoredUsedQueryTokens,
                    ElapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
                    Candidates = candidateEvidence,
                    CandidateEvidenceOmissions = snapshot.Entries.Count - candidateEvidence.Length,
                    Lexical = RepositoryMemorySearchBranchStatus.Completed,
                    FuzzyLexical = snapshot.FuzzyLexicalStatus,
                    LexicalExpansions = snapshot.LexicalExpansions,
                    Semantic = embedding is null ? RepositoryMemorySearchBranchStatus.Unavailable
                        : truncated || snapshot.Entries.Any(entry => !IsCompatible(entry, model)) ? RepositoryMemorySearchBranchStatus.Incomplete
                        : RepositoryMemorySearchBranchStatus.Completed,
                    Reranker = rerankerStatus,
                    Concepts = !request.Options.ConceptRecallEnabled ? RepositoryMemorySearchBranchStatus.Disabled
                        : resolution.DegradedReason is not null ? RepositoryMemorySearchBranchStatus.Unavailable : RepositoryMemorySearchBranchStatus.Completed,
                    HybridCandidates = hybridCandidates,
                    ConceptOnlyCandidates = conceptOnlyCandidates,
                    ComparedCandidates = comparedCandidates,
                    CandidateWindowOmissions = request.Options.RerankerEnabled ? hybridCandidates + conceptOnlyCandidates - comparedCandidates : 0,
                    ResultLimitOmissions = resultLimitOmissions,
                    PairTruncated = pairTruncated,
                    RerankerInputFailure = inputFailure,
                },
                ConceptResolutionPending = resolution.DegradedReason is not null || snapshot.FuzzyLexicalStatus == RepositoryMemorySearchBranchStatus.Unavailable,
            };

            // Incomplete history must keep repairing and must not become a reusable ranking.
            if (automaticCutoff is { } cacheCutoff && snapshot.Entries.Count > 0 && result.IsComplete)
            {
                var ranking = new AutomaticRanking(store.RevisionScope, cacheCutoff, snapshot.Entries.Min(entry => entry.CreatedAt), result);
                AddBounded(_automaticRankingCache, rankKey, ranking, request.Options.MaximumCacheEntries);
            }
            else if (!chronological && !degraded)
            {
                AddBounded(_rankingCache, rankKey, result, request.Options.MaximumCacheEntries);
            }
            else if (!chronological && resolution.DegradedReason is null && snapshot.FuzzyLexicalStatus != RepositoryMemorySearchBranchStatus.Unavailable && DegradedKey(rankKey) is { } degradedKey)
            {
                AddBounded(_rankingCache, degradedKey, result, request.Options.MaximumCacheEntries);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (!chronological && memorySetRevision is null)
            {
                try
                {
                    // A failed lexical index must not suppress readable standing preferences.
                    var snapshot = await store.GetSnapshotAsync(request.RepositoryIdentity, [], cancellationToken);
                    standingPreferences = SelectStandingPreferences(snapshot);
                    memorySetRevision = snapshot.Revision;
                }
                catch (Exception readException) when (readException is not OperationCanceledException)
                {
                    throw new InvalidOperationException(
                        "Repository memories could not be read, so standing preferences cannot be assembled. Check the repository memory database and retry.",
                        readException);
                }
            }

            return new RepositoryMemoryRetrievalResult([], [$"Repository memory search failed ({exception.GetType().Name}); matches were omitted."], memorySetRevision)
            {
                IsComplete = false,
                SearchDetails = new RepositoryMemorySearchDetails
                {
                    ConceptFilterMode = request.SituationalConceptFilterMode,
                    IntentEpoch = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? 0 : request.IntentEpoch,
                    IntentConceptCount = request.SituationalConceptFilterMode == SituationalConceptFilterMode.Off ? 0 : request.IntentConcepts?.Concepts.Count ?? 0,
                    MixedIntentOrigins = request.SituationalConceptFilterMode != SituationalConceptFilterMode.Off && request.IntentConcepts?.MixedOrigins == true,
                    Lexical = RepositoryMemorySearchBranchStatus.Unavailable,
                    FuzzyLexical = request.Options.Lexical.FuzzyEnabled ? RepositoryMemorySearchBranchStatus.Unavailable : RepositoryMemorySearchBranchStatus.Disabled,
                    Semantic = RepositoryMemorySearchBranchStatus.Unavailable,
                    Reranker = request.Options.RerankerEnabled ? RepositoryMemorySearchBranchStatus.Unavailable : RepositoryMemorySearchBranchStatus.Disabled,
                    Concepts = request.Options.ConceptRecallEnabled ? RepositoryMemorySearchBranchStatus.Unavailable : RepositoryMemorySearchBranchStatus.Disabled,
                },
                StandingPreferences = standingPreferences,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlyList<RepositoryMemoryEntry> SelectStandingPreferences(RepositoryMemoryReadSnapshot snapshot)
    {
        return [.. snapshot.Entries.Where(entry => entry.MemoryType == RepositoryMemoryType.StandingPreference).OrderBy(entry => entry.Id.Value)];
    }

    private static RepositoryMemoryReadSnapshot SelectSituationalSnapshot(RepositoryMemoryReadSnapshot snapshot)
    {
        var entries = snapshot.Entries.Where(entry => entry.MemoryType == RepositoryMemoryType.Situational).ToArray();
        var ids = entries.Select(entry => entry.Id).ToHashSet();
        return snapshot with { Entries = entries, LexicalMatches = [.. snapshot.LexicalMatches.Where(match => ids.Contains(match.Id))] };
    }

    private static void AddBounded<T>(Dictionary<string, T> cache, string key, T value, int maximumCacheEntries)
    {
        while (cache.Count >= maximumCacheEntries)
        {
            cache.Remove(cache.Keys.First());
        }

        cache[key] = value;
    }

    private static string BoundRecallPart(string text, int maximumCharacters)
    {
        if (text.Length <= maximumCharacters)
        {
            return text;
        }

        var head = maximumCharacters / 2;
        var tail = text.Length - (maximumCharacters - head);
        if (head > 0 && char.IsHighSurrogate(text[head - 1]))
        {
            head--;
        }

        if (tail < text.Length && char.IsLowSurrogate(text[tail]))
        {
            tail++;
        }

        return text[..head] + text[tail..];
    }

    private static string BuildQuery(RepositoryMemoryRetrievalRequest request, out bool bounded, out TextCrossEncoderRecallQuery recallQuery)
    {
        var current = request.CurrentInstruction.Trim();
        var task = request.TaskIntent?.Trim();
        var includeTask = !string.IsNullOrWhiteSpace(task) && !string.Equals(current, task, StringComparison.Ordinal);
        bounded = current.Length + (includeTask ? 1L + task?.Length : 0) > request.Options.MaximumQueryCharacters;
        var recallInstruction = BoundRecallPart(current, request.Options.MaximumQueryCharacters);
        var remaining = request.Options.MaximumQueryCharacters - recallInstruction.Length;
        recallQuery = new(recallInstruction, includeTask && task is not null && remaining > 0 ? BoundRecallPart(task, remaining) : null);

        // Build the prefix-bounded search query separately from the head-and-tail recall projection.
        var builder = new StringBuilder(Math.Min(current.Length, request.Options.MaximumQueryCharacters));
        builder.Append(current.AsSpan(0, Math.Min(current.Length, request.Options.MaximumQueryCharacters)));
        if (includeTask && task is not null && builder.Length < request.Options.MaximumQueryCharacters)
        {
            builder.Append('\n');
            builder.Append(task.AsSpan(0, Math.Min(task.Length, request.Options.MaximumQueryCharacters - builder.Length)));
        }

        var text = builder.ToString();
        var length = Math.Min(text.Length, request.Options.MaximumQueryCharacters);
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }

    private static IReadOnlyList<string> Tokenize(string text)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        var token = new StringBuilder();
        foreach (var rune in text.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (Rune.IsLetterOrDigit(rune))
            {
                token.Append(rune.ToString());
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return ordered;

        void Flush()
        {
            if (token.Length > 0)
            {
                var term = token.ToString();
                if (!RepositoryMemoryLexicalTerms.IsCodeIdentifier(term))
                {
                    term = term.ToLowerInvariant();
                }

                if (terms.Add(term))
                {
                    ordered.Add(term);
                }

                token.Clear();
            }
        }
    }

    private static bool IsCompatible(RepositoryMemoryEntry entry, TextEmbeddingModelDescriptor model)
    {
        return string.Equals(entry.EmbeddingSpaceId, model.SpaceId, StringComparison.Ordinal)
            && entry.EmbeddingDimensions == model.Dimensions
            && entry.EmbeddingContentHash == entry.ContentHash && entry.EmbeddingRevision == entry.Revision
            && EmbeddingValidation.IsValid(model, new TextEmbeddingResult(entry.Embedding, 0, false));
    }

    private static double Cosine(ReadOnlySpan<float> query, ReadOnlySpan<float> memory)
    {
        var dot = 0d;
        var queryNorm = 0d;
        var memoryNorm = 0d;
        for (var index = 0; index < query.Length; index++)
        {
            dot += (double)query[index] * memory[index];
            queryNorm += (double)query[index] * query[index];
            memoryNorm += (double)memory[index] * memory[index];
        }

        // Roundoff must not admit a semantic match above the configured maximum of 1.
        return Math.Clamp(dot / Math.Sqrt(queryNorm * memoryNorm), -1, 1);
    }

    private static void AddRebuildDiagnostic(List<string> diagnostics, string message)
    {
        if (diagnostics.Count < 48)
        {
            diagnostics.Add(message);
        }
    }

    private async Task<bool> RebuildEmbeddingsAsync(
        RepositoryMemoryReadSnapshot snapshot,
        TextEmbeddingModelDescriptor model,
        List<string> diagnostics,
        IManagedRepositoryMemoryStore store,
        bool useRecallStore,
        int? maximumRebuilds,
        CancellationToken cancellationToken)
    {
        // Bound automatic repair attempts, including failures, before inference or attachment.
        // Ordinary memory keeps its existing complete repair pass.
        var candidates = snapshot.Entries.Where(entry => !IsCompatible(entry, model));
        if (maximumRebuilds is { } limit)
        {
            var ordered = candidates.OrderByDescending(entry => entry.CreatedAt)
                .ThenByDescending(entry => entry.Id.Value).ToArray();
            var start = 0;
            if (_automaticRepairCursor is { } cursor)
            {
                // Continue below the last attempt even if its vector was repaired or its row expired.
                var next = Array.FindIndex(ordered, entry => entry.CreatedAt < cursor.CompletedAt
                    || (entry.CreatedAt == cursor.CompletedAt && entry.Id.Value.CompareTo(cursor.Id) < 0));
                start = next < 0 ? 0 : next;
            }

            candidates = ordered.Skip(start).Concat(ordered.Take(start)).Take(limit);
            AddRebuildDiagnostic(diagnostics, $"Foreground embedding repair is limited to {limit} automatic memories per recall; remaining incompatible vectors are deferred.");
        }

        // Reuse the content and revision fences for each admitted repair.
        var rebuilt = false;
        foreach (var entry in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (maximumRebuilds is not null)
            {
                // Advance before inference so failed and invalid vectors cannot hold the budget.
                _automaticRepairCursor = (snapshot.RepositoryIdentity, model.SpaceId, entry.CreatedAt, entry.Id.Value);
            }

            try
            {
                var embedding = await _generator.GenerateAsync(entry.Text, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (embedding.WasTruncated || embedding.InputTokenCount > model.MaxInputTokens
                    || !EmbeddingValidation.IsValid(model, embedding))
                {
                    AddRebuildDiagnostic(diagnostics, $"Memory {entry.Id.Value:D}: embedding cannot represent complete content; automatic semantic admission is unavailable. Explicit lexical search remains available. Inspect and shorten this imported memory.");
                    continue;
                }

                var embeddingStore = !useRecallStore && entry.Ownership == RepositoryMemoryOwnership.Ordinary ? _store : store;
                var attached = await embeddingStore.AttachEmbeddingAsync(snapshot.RepositoryIdentity, entry.Id, entry.Revision, entry.ContentHash, model, embedding, cancellationToken);
                rebuilt |= attached;
                AddRebuildDiagnostic(diagnostics, $"Memory {entry.Id.Value:D}: embedding rebuild {(attached ? "completed" : "discarded because content changed")}.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                AddRebuildDiagnostic(diagnostics, $"Memory {entry.Id.Value:D}: embedding rebuild failed ({exception.GetType().Name}); automatic semantic admission is unavailable. Explicit lexical search remains available.");
            }
        }

        return rebuilt;
    }
}
