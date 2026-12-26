namespace Threadsmith.DotNet;

using Microsoft.CodeAnalysis;
using Threadsmith.Core;

/// <summary>Retrieves bounded declaration candidates from a generation-owned catalog index.</summary>
internal static class CodeExploreCandidateRetriever
{
    /// <summary>Gets the shortest query term eligible for prefix expansion.</summary>
    internal const int MinimumPrefixTermLength = 3;

    /// <summary>Gets the shortest normalized name eligible for fuzzy retrieval.</summary>
    internal const int MinimumFuzzyNameLength = 5;

    private const int MaximumFuzzyDistance = 2;

    /// <summary>Merges independent index channels into deterministic retrieval candidates.</summary>
    public static CodeExploreRetrievedCandidate[] Retrieve(
        CodeExploreCandidateIndex index,
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> allowedEntries,
        CodeExploreCandidateRetrievalRequest request,
        CodeExploreOptions options,
        CancellationToken cancellationToken)
    {
        // Restrict retrieval to the admitted declaration set.
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(allowedEntries);
        ArgumentNullException.ThrowIfNull(request);
        var allowed = new HashSet<CodeExploreDeclarationCatalogEntry>();

        // Record each declaration that retrieval can return.
        foreach (var entry in allowedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = allowed.Add(entry);
        }

        // Merge independent retrieval channels while retaining the strongest tier, score, and combined reasons.
        var candidates = new Dictionary<CodeExploreDeclarationCatalogEntry, CodeExploreRetrievedCandidate>();
        AddIndexedCandidates(
            candidates,
            allowed,
            index.Identities,
            request.StableSymbolIds,
            1000,
            CodeExploreCandidateTier.Pinned,
            CodeExploreSelectionReason.Pinned | CodeExploreSelectionReason.ExactIdentifier,
            cancellationToken);
        AddIndexedCandidates(
            candidates,
            allowed,
            index.ExactNames,
            request.ExactNames,
            0,
            CodeExploreCandidateTier.Peripheral,
            CodeExploreSelectionReason.None,
            cancellationToken);
        AddIndexedCandidates(
            candidates,
            allowed,
            index.ToolFamilies,
            request.ToolCapabilityFamilies,
            0,
            CodeExploreCandidateTier.Peripheral,
            CodeExploreSelectionReason.None,
            cancellationToken);

        // Include declarations selected by composition evidence.
        foreach (var entry in request.CompositionEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MergeCandidate(
                candidates,
                entry,
                520,
                CodeExploreCandidateTier.MultiTermStructural,
                CodeExploreSelectionReason.MultiTerm | CodeExploreSelectionReason.UserFocus);
        }

        // Expand structural matches with query terms and explicit paths.
        AddIndexedCandidates(
            candidates,
            allowed,
            index.QualifiedNames,
            request.QualifiedNames,
            0,
            CodeExploreCandidateTier.Peripheral,
            CodeExploreSelectionReason.None,
            cancellationToken);
        AddIndexedCandidates(
            candidates,
            allowed,
            index.Terms,
            request.Terms.SelectMany(term => CodeExploreTermNormalizer
                .CreateWeightedVariants(term)
                .Select(variant => variant.Value)),
            0,
            CodeExploreCandidateTier.Peripheral,
            CodeExploreSelectionReason.None,
            cancellationToken);
        AddPrefixCandidates(candidates, allowed, index, request.Terms, options.MaximumPrefixKeysPerTerm, cancellationToken);
        AddIndexedCandidates(
            candidates,
            allowed,
            index.Identities,
            request.NameSegmentIdentities,
            0,
            CodeExploreCandidateTier.Peripheral,
            CodeExploreSelectionReason.None,
            cancellationToken);

        // Include each explicit path and its direct matches.
        foreach (var path in request.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddIndexedCandidates(
                candidates,
                allowed,
                index.Paths,
                [path.NormalizedPath],
                900,
                CodeExploreCandidateTier.ExactQualified,
                CodeExploreSelectionReason.Path,
                cancellationToken);

            // Include declarations matched by the path suffix.
            foreach (var entry in path.MatchedEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MergeCandidate(
                    candidates,
                    entry,
                    900,
                    CodeExploreCandidateTier.ExactQualified,
                    CodeExploreSelectionReason.Path);
            }
        }

        // Add bounded spelling matches and return candidates in stable source order.
        AddFuzzyNameCandidates(
            candidates,
            allowed,
            index,
            request.FuzzyNames,
            options.MaximumFuzzyNames,
            cancellationToken);
        return
        [
            .. candidates.Values
                .OrderBy(candidate => candidate.Entry.RelativeFilePath, PathComparer)
                .ThenBy(candidate => candidate.Entry.Range.StartLine)
                .ThenBy(candidate => candidate.Entry.Identity.Id, StringComparer.Ordinal),
        ];
    }

    private static void AddIndexedCandidates(
        Dictionary<CodeExploreDeclarationCatalogEntry, CodeExploreRetrievedCandidate> candidates,
        IReadOnlySet<CodeExploreDeclarationCatalogEntry> allowed,
        IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> postings,
        IEnumerable<string> keys,
        int score,
        CodeExploreCandidateTier tier,
        CodeExploreSelectionReason reasons,
        CancellationToken cancellationToken)
    {
        // Expand each distinct key only within the admitted declaration set.
        foreach (var key in keys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Skip keys with no declaration postings.
            if (!postings.TryGetValue(key, out var entries))
            {
                continue;
            }

            // Merge only declarations admitted for this request.
            foreach (var entry in entries.Where(allowed.Contains))
            {
                cancellationToken.ThrowIfCancellationRequested();
                MergeCandidate(candidates, entry, score, tier, reasons);
            }
        }
    }

    private static void AddPrefixCandidates(
        Dictionary<CodeExploreDeclarationCatalogEntry, CodeExploreRetrievedCandidate> candidates,
        IReadOnlySet<CodeExploreDeclarationCatalogEntry> allowed,
        CodeExploreCandidateIndex index,
        IEnumerable<string> terms,
        int maximumKeys,
        CancellationToken cancellationToken)
    {
        // Prefer the strongest normalized form of each eligible query term.
        var variants = terms
            .SelectMany(CodeExploreTermNormalizer.CreateWeightedVariants)
            .Where(variant => variant.Value.Length >= MinimumPrefixTermLength)
            .GroupBy(variant => variant.Value, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(variant => variant.Kind).First())
            .OrderBy(variant => variant.Kind)
            .ThenBy(variant => variant.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Limit prefix expansion before reading declaration postings.
        foreach (var variant in variants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matchingKeys = new List<string>();
            var prefixStart = FindPrefixStart(index.NameTermVocabulary, variant.Value);

            // Read the contiguous vocabulary range for this prefix.
            for (var indexPosition = prefixStart;
                indexPosition < index.NameTermVocabulary.Count;
                indexPosition++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = index.NameTermVocabulary[indexPosition];

                // Stop when the ordered vocabulary leaves the prefix range.
                if (!key.StartsWith(variant.Value, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                AddBoundedPrefixKey(matchingKeys, key, maximumKeys);
            }

            AddIndexedCandidates(
                candidates,
                allowed,
                index.NameTerms,
                matchingKeys
                    .OrderBy(key => key.Length)
                    .ThenBy(key => key, StringComparer.OrdinalIgnoreCase),
                CodeExploreRelevancePolicy.CalculatePrefixMatchScore(variant.Kind),
                CodeExploreCandidateTier.Peripheral,
                CodeExploreSelectionReason.UserFocus,
                cancellationToken);
        }
    }

    private static void AddBoundedPrefixKey(List<string> matchingKeys, string key, int maximumKeys)
    {
        // Keep all matches until the prefix capacity is full.
        if (matchingKeys.Count < maximumKeys)
        {
            matchingKeys.Add(key);
            return;
        }

        // Replace the least relevant key only when the new match is better.
        var leastRelevantIndex = 0;

        // Find the weakest retained prefix match.
        for (var index = 1; index < matchingKeys.Count; index++)
        {
            // Retain the index of the weaker key.
            if (ComparePrefixKeys(matchingKeys[index], matchingKeys[leastRelevantIndex]) > 0)
            {
                leastRelevantIndex = index;
            }
        }

        // Replace the weakest key only with a stronger match.
        if (ComparePrefixKeys(key, matchingKeys[leastRelevantIndex]) < 0)
        {
            matchingKeys[leastRelevantIndex] = key;
        }
    }

    private static int ComparePrefixKeys(string left, string right)
    {
        var lengthComparison = left.Length.CompareTo(right.Length);

        // Use name order only when both prefix keys have the same length.
        return lengthComparison != 0
            ? lengthComparison
            : StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }

    private static int FindPrefixStart(IReadOnlyList<string> vocabulary, string prefix)
    {
        // Find the first vocabulary entry that can match the prefix.
        var lower = 0;
        var upper = vocabulary.Count;

        // Narrow the search to the first eligible vocabulary entry.
        while (lower < upper)
        {
            var midpoint = lower + ((upper - lower) / 2);

            // Discard entries that sort before the prefix.
            if (StringComparer.OrdinalIgnoreCase.Compare(vocabulary[midpoint], prefix) < 0)
            {
                lower = midpoint + 1;
            }

            // Keep the midpoint as a possible first match.
            else
            {
                upper = midpoint;
            }
        }

        return lower;
    }

    private static void AddFuzzyNameCandidates(
        Dictionary<CodeExploreDeclarationCatalogEntry, CodeExploreRetrievedCandidate> candidates,
        IReadOnlySet<CodeExploreDeclarationCatalogEntry> allowed,
        CodeExploreCandidateIndex index,
        IReadOnlyList<string> queryNames,
        int maximumNames,
        CancellationToken cancellationToken)
    {
        // Find nearby names without expanding short or duplicate queries.
        foreach (var queryName in queryNames
            .Where(name => name.Length >= MinimumFuzzyNameLength)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matchingNames = new List<(string Name, int Distance)>();

            // Compare each catalog name within the edit-distance bound.
            foreach (var name in index.ExactNameVocabulary)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Skip names whose length already exceeds the distance bound.
                if (Math.Abs(name.Length - queryName.Length) > MaximumFuzzyDistance)
                {
                    continue;
                }

                var distance = CalculateBoundedEditDistance(queryName, name, MaximumFuzzyDistance);

                // Retain only names close enough to the query.
                if (distance <= MaximumFuzzyDistance)
                {
                    matchingNames.Add((name, distance));
                }
            }

            // Bound fuzzy names by distance before expanding their allowed declaration postings.
            foreach (var match in matchingNames
                .OrderBy(item => item.Distance)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Take(maximumNames))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Skip matches whose declaration postings are unavailable.
                if (!index.ExactNames.TryGetValue(match.Name, out var entries))
                {
                    continue;
                }

                var score = Math.Max(40, 100 - (match.Distance * 25));

                // Merge admitted declarations with the distance-based score.
                foreach (var entry in entries.Where(allowed.Contains))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MergeCandidate(
                        candidates,
                        entry,
                        score,
                        CodeExploreCandidateTier.Peripheral,
                        CodeExploreSelectionReason.UserFocus);
                }
            }
        }
    }

    private static void MergeCandidate(
        Dictionary<CodeExploreDeclarationCatalogEntry, CodeExploreRetrievedCandidate> candidates,
        CodeExploreDeclarationCatalogEntry entry,
        int score,
        CodeExploreCandidateTier tier,
        CodeExploreSelectionReason reasons)
    {
        // Preserve a new candidate without losing stronger evidence from other channels.
        if (!candidates.TryGetValue(entry, out var existing))
        {
            candidates.Add(entry, new CodeExploreRetrievedCandidate(entry, tier, reasons, score));
            return;
        }

        // Combine reasons while retaining the strongest tier and score.
        candidates[entry] = existing with
        {
            Tier = (CodeExploreCandidateTier)Math.Min((int)existing.Tier, (int)tier),
            Reasons = existing.Reasons | reasons,
            Score = Math.Max(existing.Score, score),
        };
    }

    private static int CalculateBoundedEditDistance(string left, string right, int maximumDistance)
    {
        // Resolve exact matches and impossible length differences before allocating rows.
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        // Reject length differences that cannot meet the distance bound.
        if (Math.Abs(left.Length - right.Length) > maximumDistance)
        {
            return maximumDistance + 1;
        }

        // Compute edit distance with two rows and stop when the bound cannot be met.
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];

        // Build one distance row for each character in the left name.
        for (var leftIndex = 1; leftIndex <= left.Length; leftIndex++)
        {
            current[0] = leftIndex;
            var rowMinimum = current[0];

            // Compare this character with each character in the right name.
            for (var rightIndex = 1; rightIndex <= right.Length; rightIndex++)
            {
                // Charge a substitution only when the characters differ by more than case.
                var substitutionCost = char.ToUpperInvariant(left[leftIndex - 1])
                    == char.ToUpperInvariant(right[rightIndex - 1])
                    ? 0
                    : 1;
                current[rightIndex] = Math.Min(
                    Math.Min(current[rightIndex - 1] + 1, previous[rightIndex] + 1),
                    previous[rightIndex - 1] + substitutionCost);
                rowMinimum = Math.Min(rowMinimum, current[rightIndex]);
            }

            // Stop when no value in this row can meet the bound.
            if (rowMinimum > maximumDistance)
            {
                return maximumDistance + 1;
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    // Match source paths with the platform's case rules.
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}

/// <summary>Normalized inputs for independent catalog retrieval channels.</summary>
internal sealed record CodeExploreCandidateRetrievalRequest(
    IReadOnlyList<string> StableSymbolIds,
    IReadOnlyList<string> ExactNames,
    IReadOnlyList<string> ToolCapabilityFamilies,
    IReadOnlyList<CodeExploreDeclarationCatalogEntry> CompositionEntries,
    IReadOnlyList<string> QualifiedNames,
    IReadOnlyList<string> Terms,
    IReadOnlyList<string> NameSegmentIdentities,
    IReadOnlyList<CodeExplorePathRetrievalRequest> Paths,
    IReadOnlyList<string> FuzzyNames);

/// <summary>One normalized path posting plus direct suffix matches.</summary>
internal sealed record CodeExplorePathRetrievalRequest(
    string NormalizedPath,
    IReadOnlyList<CodeExploreDeclarationCatalogEntry> MatchedEntries);

/// <summary>Generation-owned compiler declaration catalog and its retrieval index.</summary>
internal sealed record CodeExploreDeclarationCatalog(
    string Key,
    long WorkspaceGeneration,
    IReadOnlyList<CodeExploreDeclarationCatalogEntry> Entries,
    CodeExploreCandidateIndex Index,
    bool IsComplete,
    IReadOnlyList<string> Omissions);

/// <summary>Deterministic postings and statistics for catalog candidate retrieval.</summary>
internal sealed record CodeExploreCandidateIndex(
    IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> Identities,
    IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> ExactNames,
    IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> NameTerms,
    IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> QualifiedNames,
    IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> Terms,
    IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> Paths,
    IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> ToolFamilies,
    IReadOnlyList<string> ExactNameVocabulary,
    IReadOnlyList<string> NameTermVocabulary,
    IReadOnlyList<string> TermVocabulary,
    IReadOnlyDictionary<string, int> TermCounts,
    IReadOnlyDictionary<string, int> NameCounts,
    NaturalLanguageNameSegmentIndex NameSegments);

/// <summary>Compiler-known declaration projected into the code-explore catalog.</summary>
internal sealed record CodeExploreDeclarationCatalogEntry(
    SemanticSymbolIdentity Identity,
    string Name,
    string MetadataName,
    string DisplayName,
    string FullyQualifiedName,
    string? ContainingType,
    string? ContainingNamespace,
    string Kind,
    Accessibility DeclaredAccessibility,
    string ProjectName,
    string TargetFramework,
    string FilePath,
    string RelativeFilePath,
    SourceRange Range,
    bool IsGenerated,
    bool IsLinked,
    bool IsTest,
    IReadOnlyList<string> NameTerms,
    IReadOnlyList<string> SignatureTerms,
    IReadOnlyList<string> Terms,
    IReadOnlyList<string> ContextTerms,
    IReadOnlyList<string> ReferencedTypeNames,
    IReadOnlyList<string> QualifiedNames)
{
    /// <summary>Gets whether the declaration supplies executable method source rather than a signature alone.</summary>
    public bool HasMethodBody { get; init; }

    /// <summary>Gets structural evidence for the agent-facing tool capability this declaration belongs to.</summary>
    public CodeExploreToolCapabilityEvidence ToolCapability { get; init; } =
        CodeExploreToolCapabilityEvidence.None;
}

/// <summary>Catalog declaration admitted by one or more retrieval channels.</summary>
internal sealed record CodeExploreRetrievedCandidate(
    CodeExploreDeclarationCatalogEntry Entry,
    CodeExploreCandidateTier Tier,
    CodeExploreSelectionReason Reasons,
    int Score);
