namespace Threadsmith.Tools;

using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;

/// <summary>Minimal model-facing arguments for C# code exploration.</summary>
public sealed record CodeExploreInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Natural-language question, symbol, file, or code term to explore.</summary>
    public required string Query { get; init; }

    /// <summary>Optional source-bearing file-count hint; omission uses the host's adaptive default.</summary>
    public int MaxFiles { get; init; }
}

/// <summary>Resolves C# queries and returns bounded current source from one semantic generation.</summary>
public sealed class CodeExploreTool : Tool<CodeExploreInput, CodeExploreResult>
{
    private const string MaxFilesArgumentDescription = "Optional source-bearing file count hint. Omit or use a nonpositive value for the configured host default. A positive value requests a narrower source-bearing file count subject to host limits; it does not set the source-length budget.";
    private const string QueryArgumentDescription = "A C# question, symbol, file, or code term. Name related targets together; for a flow, include both endpoints. Natural-language questions are supported without a preliminary symbol search.";
    private const string ResultBoundOmission = "Code exploration metadata was bounded to fit the effective output budget.";
    private const string RequestedEvidenceBoundOmission = "Requested evidence was omitted to fit the effective output budget.";
    private readonly CodeExploreOptions _options;
    private readonly IPromptLoader _prompts;
    private readonly ICodeExploreService _service;
    private readonly IProcessManager? _processManager;

    /// <summary>Initializes a new instance of the <see cref="CodeExploreTool"/> class.</summary>
    public CodeExploreTool(
        ICodeExploreService service,
        IPromptLoader promptLoader,
        IProcessManager? processManager = null,
        CodeExploreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(promptLoader);

        // Resolve host limits before declaring the tool contract.
        _options = (options ?? new CodeExploreOptions()).Resolve();
        var definition = ToolDefinitionFactory.Create<CodeExploreInput, CodeExploreResult>(
            "code_explore",
            () => promptLoader.Get(PromptFileNames.ToolCodeExploreDescription),
            ToolCategory.SemanticSearch,
            RepositoryTrustLevel.TrustedBuild,
            ApprovalLevel.None,
            ToolSideEffect.ReadOnly,
            _options.OuterTimeoutMilliseconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(_options.OuterTimeoutMilliseconds),
            _options.MaximumResultBytes)
        with
        {
            RequiresWorkspace = false,
            PreferStrictArguments = true,
        };

        // Add argument guidance and retain execution services.
        Definition = ToolDefinitionFactory.WithPropertyDescriptions(
            definition,
            ("query", QueryArgumentDescription),
            ("maxFiles", MaxFilesArgumentDescription));
        _prompts = promptLoader;
        _service = service;
        _processManager = processManager;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition { get; }

    /// <inheritdoc />
    public override Task<ToolExecution<CodeExploreResult>> ExecuteAsync(
        CodeExploreInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(CreateRequest(input), context, cancellationToken);
    }

    /// <summary>Executes an internal host-authored request with explicit semantic anchors and limits.</summary>
    public async Task<ToolExecution<CodeExploreResult>> ExecuteAsync(
        CodeExploreRequest request,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = _options.ResolveRequest(request);
        ValidateRequest(request);
        _ = ToolPathRules.NormalizeAndValidate(".", context.Invocation);
        var effectiveInput = ApplyModelBudget(request, context.Invocation, out var budgetSource);

        // Return availability guidance when no workspace is open.
        if (context.Invocation.WorkspaceId is not { } workspaceId)
        {
            var unavailable = RetainRequestedIntent(CreateNoWorkspaceResult(effectiveInput), effectiveInput);
            unavailable = ApplyBudgetSource(unavailable, budgetSource);
            unavailable = BoundResultForModelBudget(unavailable, context.Invocation);
            return new(unavailable, [new ToolProvenanceSource("repository", context.Invocation.RepositoryPath)], IsTruncated(unavailable));
        }

        // Read semantic evidence through the invocation-scoped source policy.
        var sourceReader = new PolicyCodeExploreSourceReader(context, _processManager, _options);
        var result = await _service.QueryCodeExploreAsync(
            workspaceId,
            effectiveInput,
            sourceReader,
            context.Invocation.VisibleSourceFrontier,
            cancellationToken);

        // Apply invocation confinement and exact output bounds before deriving delivered provenance.
        result = RetainRequestedIntent(result, effectiveInput);
        result = ApplyBudgetSource(result, budgetSource);
        result = Confine(result, context.Invocation);
        result = BoundResultForModelBudget(result, context.Invocation);
        ToolProvenanceSource[] sources = [
            .. result.FileSections.Select(section => new ToolProvenanceSource(
                "file",
                section.FilePath,
                $"L{section.Source.Range.StartLine}-L{section.Source.Range.EndLine}")),
            .. CreateAssociatedArtifactProvenanceSources(result.AssociatedArtifacts),
            new("semantic-workspace", workspaceId.Value.ToString("D")),
        ];
        return new(result, sources, IsTruncated(result));
    }

    /// <summary>Progressively reduces one code exploration result to an exact serialized UTF-8 ceiling.</summary>
    internal static CodeExploreResult BoundResultToMaximumBytes(
        CodeExploreResult result,
        int maximumSerializedBytes,
        IPromptLoader prompts,
        CodeExploreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        return BoundResultToMaximumBytesCore(result, maximumSerializedBytes, prompts, (options ?? new CodeExploreOptions()).Resolve());
    }

    /// <summary>Retains explicit request intent when a service result does not carry it.</summary>
    internal static CodeExploreResult RetainRequestedIntent(CodeExploreResult result, CodeExploreRequest request)
    {
        // Carry explicit mode and artifact intent into the service result.
        return result with
        {
            RequestedMode = (request.Mode is CodeExploreMode.Impact or CodeExploreMode.Flow
                || result.RequestedMode == CodeExploreMode.Auto)
                ? request.Mode
                : result.RequestedMode,
            ArtifactsRequested = result.ArtifactsRequested
                || request.AssociatedArtifacts == CodeExploreAssociatedArtifactsMode.Enabled
                || request.AssociatedArtifactPathAnchors.Count > 0,
        };
    }

    /// <summary>Recovers only removed emitted source that is not visible or already covered by exact replay.</summary>
    internal static IReadOnlyList<CodeExploreContinuationTarget> AddTrimmedSectionContinuations(
        CodeExploreResult result,
        IReadOnlyList<CodeExploreFileSection> retainedSections,
        IReadOnlyList<CodeExploreFileSection> removedSections,
        string reason)
    {
        // Keep producer recovery intact. New recovery keeps removed-section priority without widening ranges.
        var existingTargets = result.ContinuationTargets;
        var targets = new List<CodeExploreContinuationTarget>();

        // Recover removed source without duplicate coverage.
        foreach (var section in removedSections.Where(HasRecoverableSource))
        {
            var target = CreateTrimmedSectionContinuation(section, result.WorkspaceGeneration, reason);
            var covered = existingTargets.Concat(targets)
                .Where(existing => HasSameContinuationReplayIdentity(existing, target)
                    && existing.StartLine is > 0 && existing.EndLine >= existing.StartLine)
                .Select(existing => (Start: existing.StartLine.GetValueOrDefault(), End: existing.EndLine.GetValueOrDefault()));

            // Only matching verified bytes can suppress recovery. Old emission records include removed source.
            if (target.ExpectedFileSha256 is not null)
            {
                covered = covered.Concat(retainedSections.Where(visible => HasRecoverableSource(visible)
                        && SourcePathComparer.Equals(visible.FilePath, target.FilePath)
                        && StringComparer.OrdinalIgnoreCase.Equals(visible.Source.FileSha256, target.ExpectedFileSha256))
                    .Select(visible => (visible.Source.Range.StartLine, visible.Source.Range.EndLine)))
                    .Concat((result.BackReferences ?? []).Where(visible =>
                            SourcePathComparer.Equals(visible.FilePath, target.FilePath)
                            && StringComparer.OrdinalIgnoreCase.Equals(visible.FileSha256, target.ExpectedFileSha256))
                        .Select(visible => (visible.Range.StartLine, visible.Range.EndLine)));
            }

            // Visit interval boundaries, not source lines. Long arithmetic protects the final-line sentinel.
            var nextLine = (long)section.Source.Range.StartLine;
            var endLine = section.Source.Range.EndLine;

            // Merge ordered coverage intervals to recover only the omitted gaps.
            foreach (var interval in covered.Where(interval => interval.Start > 0 && interval.End >= interval.Start)
                .OrderBy(interval => interval.Start).ThenBy(interval => interval.End).ToArray())
            {
                // Skip intervals before the remaining source.
                if (interval.End < nextLine)
                {
                    continue;
                }

                // Stop at coverage beyond this section.
                if (interval.Start > endLine)
                {
                    break;
                }

                // Recover the gap before this interval.
                if (interval.Start > nextLine)
                {
                    targets.Add(target with { StartLine = (int)nextLine, EndLine = interval.Start - 1 });
                }

                nextLine = Math.Max(nextLine, (long)interval.End + 1);

                // Stop when the section is fully covered.
                if (nextLine > endLine)
                {
                    break;
                }
            }

            // Recover source after the last covered interval.
            if (nextLine <= endLine)
            {
                targets.Add(target with { StartLine = (int)nextLine });
            }
        }

        // Reason text is not replay identity. Modes, start behavior, digests, and generations remain distinct.
        targets.AddRange(existingTargets.Where(target => !targets.Any(existing => IsSameContinuationTarget(existing, target))));

        return targets;
    }

    /// <inheritdoc />
    protected override string DescribeActivity(CodeExploreInput input)
    {
        return BoundActivity(input.Query);
    }

    /// <inheritdoc />
    protected override void ValidateInput(CodeExploreInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Query);

        // Reject queries above the host character limit.
        if (input.Query.Length > _options.MaximumQueryCharacters)
        {
            throw new ToolArgumentValidationException("query exceeds the configured character limit.");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        CodeExploreInput input,
        ToolInvocationContext context)
    {
        return QueryLooksLikePath(input.Query)
            ? [context.RepositoryPath, input.Query]
            : [context.RepositoryPath];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(CodeExploreInput input)
    {
        return _processManager is null ? null : "git";
    }

    /// <inheritdoc />
    protected override string? GetExecutable(CodeExploreInput input, ToolInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.WorkspaceId is null ? null : GetExecutable(input);
    }

    private CodeExploreRequest CreateRequest(CodeExploreInput input)
    {
        // Resolve the file hint before recognizing continuation queries.
        var limits = _options.Limits;
        var maximumFiles = input.MaxFiles <= 0
            ? limits.MaximumFiles
            : Math.Min(input.MaxFiles, limits.MaximumFiles);

        // Restore a valid continuation request.
        if (CodeExploreContinuationCursor.TryCreateRequest(input.Query, limits, maximumFiles, out var continuationRequest, _options)
            && continuationRequest is not null)
        {
            return continuationRequest with { UseAdaptiveDefaults = !continuationRequest.IsSourceContinuation };
        }

        // Derive ordinary request intent without adding semantic anchors.
        return new CodeExploreRequest
        {
            Query = input.Query,
            Mode = DeriveMode(input.Query),
            UseAdaptiveDefaults = true,
            Limits = limits with { MaximumFiles = maximumFiles },
        };
    }

    private static CodeExploreMode DeriveMode(string query)
    {
        // Map relationship intent to the exploration mode.
        return CodeExploreQueryIntentPolicy.Analyze(query).Intent switch
        {
            CodeExploreRelationshipIntent.Impact => CodeExploreMode.Impact,
            CodeExploreRelationshipIntent.Flow => CodeExploreMode.Flow,
            _ => CodeExploreMode.Auto,
        };
    }

    private void ValidateRequest(CodeExploreRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query);
        ArgumentNullException.ThrowIfNull(request.Limits);

        // Reject queries above the host character limit.
        if (request.Query.Length > _options.MaximumQueryCharacters)
        {
            throw new ToolArgumentValidationException("query exceeds the configured character limit.");
        }

        // Reject unknown exploration modes.
        if (!Enum.IsDefined(request.Mode))
        {
            throw new ToolArgumentValidationException("code exploration mode is not supported.");
        }

        // Reject unknown artifact modes.
        if (!Enum.IsDefined(request.AssociatedArtifacts))
        {
            throw new ToolArgumentValidationException("associated artifact mode is not supported.");
        }

        // Check aggregate limits before validating individual anchors.
        ValidateLimits(request.Limits);
        var anchorCount = request.ExactSymbolAnchors.Count + request.SymbolIds.Count + request.PathAnchors.Count;

        // Enforce the combined anchor limit.
        if (anchorCount > request.Limits.MaximumAnchors)
        {
            throw new ToolArgumentValidationException("the request contains more exact anchors than maximumAnchors.");
        }

        // Bound exact semantic anchors independently of paths.
        foreach (var anchor in request.ExactSymbolAnchors.Concat(request.SymbolIds))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor);

            // Keep symbol anchors within the host character limit.
            if (anchor.Length > _options.MaximumAnchorCharacters)
            {
                throw new ToolArgumentValidationException("symbol anchors exceed the configured character limit.");
            }
        }

        // Validate source ranges and replay identity fences.
        foreach (var anchor in request.PathAnchors)
        {
            ArgumentNullException.ThrowIfNull(anchor);
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor.Path);
            var invalidSelectionMode = !Enum.IsDefined(anchor.SelectionMode);
            var missingRequiredLine = RequiresLine(anchor.SelectionMode) && anchor.Line is null;
            var missingRequiredEndLine = anchor.SelectionMode == CodeExplorePathSelectionMode.ExactLineRange && anchor.EndLine is null;

            // Reject invalid paths and ranges for this mode.
            if (anchor.Path.Length > _options.MaximumPathCharacters
                || anchor.Line is <= 0
                || anchor.EndLine is <= 0
                || anchor.EndLine < anchor.Line
                || invalidSelectionMode
                || missingRequiredLine
                || missingRequiredEndLine)
            {
                throw new ToolArgumentValidationException("path anchors must be bounded and use valid positive one-based line ranges for their selection mode.");
            }

            // Require a valid source replay generation.
            if (anchor.ExpectedWorkspaceGeneration is < 0)
            {
                throw new ToolArgumentValidationException("expectedWorkspaceGeneration must be non-negative.");
            }

            // Require a valid source replay digest.
            if (anchor.ExpectedFileSha256 is { } expectedFileSha256 && !IsSha256Hex(expectedFileSha256))
            {
                throw new ToolArgumentValidationException("expectedFileSha256 must be a 64-character lowercase or uppercase SHA-256 hex digest.");
            }
        }

        // Apply artifact-specific count and range constraints.
        if (request.AssociatedArtifactPathAnchors.Count > request.Limits.MaximumAssociatedArtifactCandidates)
        {
            throw new ToolArgumentValidationException("associated artifact path anchor count must not exceed maximumAssociatedArtifactCandidates.");
        }

        // Validate each artifact path and replay limit.
        foreach (var anchor in request.AssociatedArtifactPathAnchors)
        {
            ArgumentNullException.ThrowIfNull(anchor);
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor.Path);

            // Reject invalid artifact paths and line ranges.
            if (anchor.Path.Length > _options.MaximumPathCharacters
                || anchor.Line is <= 0
                || anchor.EndLine is <= 0
                || anchor.EndLine < anchor.Line
                || (anchor.EndLine is not null && anchor.Line is null))
            {
                throw new ToolArgumentValidationException("associated artifact path anchors must be bounded and use valid positive one-based line ranges.");
            }

            // Require a valid artifact replay generation.
            if (anchor.ExpectedWorkspaceGeneration is < 0)
            {
                throw new ToolArgumentValidationException("associated artifact expectedWorkspaceGeneration must be non-negative.");
            }

            // Require a valid artifact replay digest.
            if (anchor.ExpectedFileSha256 is { } expectedFileSha256 && !IsSha256Hex(expectedFileSha256))
            {
                throw new ToolArgumentValidationException("associated artifact expectedFileSha256 must be a 64-character lowercase or uppercase SHA-256 hex digest.");
            }
        }
    }

    private CodeExploreResult CreateNoWorkspaceResult(CodeExploreRequest input)
    {
        // Explain unavailable semantics without claiming complete coverage.
        var reason = _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityNoWorkspace);
        var action = new CodeExploreNextActionHint(
            CodeExploreNextActionKind.OpenWorkspace,
            _prompts.Get(PromptFileNames.ToolCodeExploreActionOpenWorkspaceNoWorkspace));
        var availability = new CodeExploreAvailability(
            CodeExploreAvailabilityStatus.NoWorkspaceOpen,
            reason,
            true,
            null,
            SemanticConfidenceLevel.PartialCompilation,
            true,
            [action]);
        var coverage = new CodeExploreCoverage(
            false,
            false,
            false,
            true,
            [reason]);

        // Retain requested limits in the unknown-repository budget.
        var scale = new CodeExploreRepositoryScale(
            CodeExploreRepositoryScaleTier.Unknown,
            0,
            0,
            0,
            0,
            0,
            null,
            null,
            null,
            input.AssociatedArtifactPathAnchors.Count);
        var adaptiveBudget = new CodeExploreAdaptiveBudget(
            scale,
            input.Limits.MaximumFiles,
            input.Limits.MaximumSourceCharacters,
            input.Limits.MaximumPerFileSourceCharacters,
            Math.Clamp(input.Limits.MaximumSourceCharacters / 512, 1, _options.MaximumNaturalLanguageCandidateSummaries),
            1,
            CodeExplorePresentationVerbosity.Compact,
            "no workspace; request source limits retained");

        // Provide a next action with the unavailable result.
        var presentation = new CodeExplorePresentation(
            _prompts.Render(
                PromptFileNames.ToolCodeExploreGuidanceSummaryAvailability,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Status"] = availability.Status.ToString(),
                    ["Reason"] = reason,
                }).TrimEnd('\r', '\n'),
            [],
            [new CodeExploreNotShownTarget(CodeExploreNotShownTargetKind.General, null, null, reason)],
            [action]);
        return new CodeExploreResult(
            0,
            SemanticConfidenceLevel.None,
            [],
            [],
            coverage,
            coverage.Omissions,
            [],
            Allocation: new CodeExploreAllocationSummary(
                input.Limits.MaximumSourceCharacters,
                0,
                0,
                adaptiveBudget.BudgetSource,
                []),
            Availability: availability,
            Presentation: presentation,
            AdaptiveBudget: adaptiveBudget,
            FileRelevance: []);
    }

    private static void ValidateLimits(CodeExploreLimits limits)
    {
        // Reject negative caps before semantic work starts.
        if (limits.MaximumAnchors < 0
            || limits.MaximumAlternatives < 0
            || limits.MaximumFiles < 0
            || limits.MaximumSourceCharacters < 0
            || limits.MaximumPerFileSourceCharacters < 0
            || limits.MaximumFlowPaths < 0
            || limits.MaximumFlowBridgeSymbols < 0
            || limits.MaximumFlowDepth < 0
            || limits.MaximumFlowNodes < 0
            || limits.MaximumFlowEdges < 0
            || limits.MaximumDispatchBranches < 0
            || limits.MaximumBlastRadiusItems < 0
            || limits.MaximumAssociatedArtifacts < 0
            || limits.MaximumAssociatedArtifactCandidates < 0
            || limits.MaximumAssociatedArtifactCharacters < 0
            || limits.MaximumPerAssociatedArtifactCharacters < 0
            || limits.MaximumAssociatedArtifactBytes < 0
            || limits.MaximumAssociatedArtifactNameMatches < 0
            || limits.TimeoutMilliseconds < 0)
        {
            throw new ToolArgumentValidationException("code exploration caps must be non-negative.");
        }
    }

    private static CodeExploreRequest ApplyModelBudget(
        CodeExploreRequest input,
        ToolInvocationContext context,
        out string? budgetSource)
    {
        budgetSource = null;

        // Keep request limits when no model input budget is available.
        if (context.ModelEffectiveInputBudgetTokens is not { } effectiveInputTokens || effectiveInputTokens <= 0)
        {
            return input;
        }

        // Clamp source allowances to the selected model input budget.
        var modelSourceCharacters = (int)Math.Clamp(
            (long)effectiveInputTokens * 3,
            1,
            int.MaxValue);
        var maximumSourceCharacters = Math.Min(
            input.Limits.MaximumSourceCharacters,
            modelSourceCharacters);
        var maximumPerFileSourceCharacters = Math.Min(
            input.Limits.MaximumPerFileSourceCharacters,
            maximumSourceCharacters);

        // Keep the request when its source limits fit.
        if (maximumSourceCharacters == input.Limits.MaximumSourceCharacters
            && maximumPerFileSourceCharacters == input.Limits.MaximumPerFileSourceCharacters)
        {
            return input;
        }

        // Record the model clamp and return reduced limits.
        budgetSource = "request source limits clamped by the selected model effective input budget "
            + $"({effectiveInputTokens} tokens after output reserve "
            + $"{context.ModelRequestOutputReserveTokens ?? 0} tokens; 3 source characters per token ceiling).";
        return input with
        {
            UseAdaptiveDefaults = input.UseAdaptiveDefaults,
            Limits = input.Limits with
            {
                MaximumSourceCharacters = maximumSourceCharacters,
                MaximumPerFileSourceCharacters = maximumPerFileSourceCharacters,
            },
        };
    }

    private static CodeExploreResult ApplyBudgetSource(
        CodeExploreResult result,
        string? budgetSource)
    {
        // Keep metadata when no model clamp was needed.
        if (budgetSource is null)
        {
            return result;
        }

        // Add the model limit to both budget descriptions.
        return result with
        {
            Allocation = result.Allocation is null
                ? null
                : result.Allocation with { BudgetSource = result.Allocation.BudgetSource + "; " + budgetSource },
            AdaptiveBudget = result.AdaptiveBudget is null
                ? null
                : result.AdaptiveBudget with { BudgetSource = result.AdaptiveBudget.BudgetSource + "; " + budgetSource },
        };
    }

    private CodeExploreResult BoundResultForModelBudget(
        CodeExploreResult result,
        ToolInvocationContext context)
    {
        // Apply adaptive display limits before serialized fitting.
        var markdownMaximumBytes = _options.MaximumMarkdownBytes;

        // Apply the repository tier display limit.
        if (_options.AdaptiveSizingEnabled && markdownMaximumBytes != int.MaxValue
            && result.AdaptiveBudget?.AdaptiveDefaultsApplied == true
            && _options.GetTier(result.AdaptiveBudget.RepositoryScale.Tier) is { } tier)
        {
            markdownMaximumBytes = Math.Min(markdownMaximumBytes, tier.MaximumMarkdownBytes);
        }

        // Store display limits and bound the summary.
        result = result with
        {
            EffectiveMaximumMarkdownBytes = markdownMaximumBytes,
            Presentation = result.Presentation is not { } presentation ? null : presentation with
            {
                ModelSummary = presentation.ModelSummary[..Math.Min(presentation.ModelSummary.Length, _options.MaximumPresentationSummaryCharacters)],
            },
        };

        // Keep the result when no serialized byte limit applies.
        if (CodeExploreModelBudget.GetMaximumResultBytes(context, _options.MaximumResultBytes) is not { } maximumSerializedBytes)
        {
            return result;
        }

        return BoundResultToMaximumBytes(result, maximumSerializedBytes, _prompts, _options);
    }

    private static CodeExploreResult BoundResultToMaximumBytesCore(
        CodeExploreResult result,
        int maximumSerializedBytes,
        IPromptLoader prompts,
        CodeExploreOptions options)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSerializedBytes);

        var measuredBytes = GetSerializedByteCount(result);

        // Keep the complete result when it fits.
        if (measuredBytes <= maximumSerializedBytes)
        {
            return result;
        }

        // Each trim creates a new result rather than mutating the measured instance.
        var measuredResult = result;
        bool FitsBudget(CodeExploreResult candidate)
        {
            // Measure only a changed result instance.
            if (!ReferenceEquals(candidate, measuredResult))
            {
                measuredBytes = GetSerializedByteCount(candidate);
                measuredResult = candidate;
            }

            return measuredBytes <= maximumSerializedBytes;
        }

        // Reduce optional metadata first, preserving prioritized source until those reductions are exhausted.
        Predicate<CodeExploreResult> fits = FitsBudget;
        var prioritizedSections = PrioritizeFileSectionsForModelBudget(result);
        var bounded = result;
        bounded = TrimPresentation(bounded, fits);
        bounded = TrimFileRelevance(bounded, fits);
        bounded = TrimCandidateSummaries(bounded, fits);
        bounded = TrimBlastRadius(bounded, fits, options);
        bounded = TrimFlow(bounded, fits);
        bounded = TrimAssociatedArtifacts(bounded, fits, prompts, options);
        bounded = TrimBackReferences(bounded, fits);
        bounded = TrimEmissions(bounded, fits);
        bounded = TrimAnchorAlternatives(bounded, fits);
        bounded = TrimNonSourceMetadataForSourceRetention(bounded, fits);
        var sourceRetentionCandidate = bounded;
        bounded = TrimFileSections(bounded, prioritizedSections, fits, prompts);
        bounded = TrimContinuationTargets(bounded, fits);

        // Return when optional reductions meet the byte limit.
        if (fits(bounded))
        {
            return bounded;
        }

        // Release the last requested item only after optional metadata and source have been reduced.
        bounded = TrimBlastRadius(bounded, fits, options, preserveRequestedEvidence: false);
        bounded = TrimFlow(bounded, fits, preserveRequestedEvidence: false);
        bounded = TrimAssociatedArtifacts(bounded, fits, prompts, options, preserveRequestedEvidence: false);

        // Reuse the source fit after an oversized requested item has been replaced by recovery.
        if (HasRequestedIntent(bounded) && sourceRetentionCandidate.FileSections.Count > bounded.FileSections.Count)
        {
            var withSource = sourceRetentionCandidate with
            {
                BlastRadius = bounded.BlastRadius,
                Flow = bounded.Flow,
                AssociatedArtifacts = bounded.AssociatedArtifacts,
                ArtifactCoverage = bounded.ArtifactCoverage,
                Omissions = bounded.Omissions,
            };
            bounded = TrimFileSections(withSource, prioritizedSections, fits, prompts);
            bounded = TrimContinuationTargets(bounded, fits);
        }

        // Report requested evidence that the byte limit removed.
        if (HasRequestedIntent(bounded))
        {
            bounded = MarkResultBound(bounded with
            {
                Omissions = [.. bounded.Omissions.Where(omission => omission != RequestedEvidenceBoundOmission), RequestedEvidenceBoundOmission],
            });
        }

        // Return when requested evidence reductions are sufficient.
        if (fits(bounded))
        {
            return bounded;
        }

        // Fall back to a minimal incomplete envelope, retaining requested recovery when it fits.
        var minimalContinuationTargets = bounded.ContinuationTargets
            .Where(IsSourceContinuationTarget)
            .Take(1)
            .ToArray();
        var minimal = bounded with
        {
            FileSections = [],
            ContinuationTargets = minimalContinuationTargets,
            OmittedSourceContinuationCount = bounded.OmittedSourceContinuationCount
                + CountSourceContinuationTargets(bounded.ContinuationTargets)
                - minimalContinuationTargets.Length,
            Flow = null,
            BlastRadius = null,
            CandidateSummaries = [],
            BackReferences = [],
            Emissions = [],
            AssociatedArtifacts = [],
            Presentation = null,
            FileRelevance = [],
            ArtifactCoverage = bounded.ArtifactCoverage is null
                ? null
                : bounded.ArtifactCoverage with
                {
                    ReturnedCount = 0,
                    OmittedCount = Math.Max(
                        bounded.ArtifactCoverage.OmittedCount,
                        bounded.ArtifactCoverage.CandidateCount),
                    SpentCharacters = 0,
                    Complete = false,
                    FileLimitReached = true,
                    CharacterLimitReached = true,
                    Omissions = AddResultBoundOmission(bounded.ArtifactCoverage.Omissions),
                    ContinuationTargets = [],
                },
            Allocation = bounded.Allocation is null
                ? null
                : bounded.Allocation with
                {
                    SpentSourceCharacters = 0,
                    Files = [],
                },
            ResolvedAnchors = bounded.ResolvedAnchors
                .Select(anchor => anchor with { Alternatives = [] })
                .ToArray(),
            Omissions = AddResultBoundOmission(bounded.Omissions),
            Coverage = bounded.Coverage with
            {
                SourceComplete = false,
                SymbolResolutionComplete = false,
                OutputComplete = false,
                Omissions = AddResultBoundOmission(bounded.Coverage.Omissions),
            },
        };
        minimal = RetainRequestedRecovery(minimal, bounded, options);

        // Keep minimal evidence with recovery when it fits.
        if (GetSerializedByteCount(minimal) <= maximumSerializedBytes)
        {
            return minimal;
        }

        // Release the final source retry before the terminal fallback.
        var minimalWithoutContinuation = minimal with
        {
            ContinuationTargets = [],
            OmittedSourceContinuationCount = minimal.OmittedSourceContinuationCount
                + CountSourceContinuationTargets(minimal.ContinuationTargets),
        };

        // Keep the minimal result when the final retry was too large.
        if (GetSerializedByteCount(minimalWithoutContinuation) <= maximumSerializedBytes)
        {
            return minimalWithoutContinuation;
        }

        return CreateTerminalModelBudgetResult(minimalWithoutContinuation, maximumSerializedBytes, options);
    }

    private static IReadOnlyList<CodeExploreFileSection> PrioritizeFileSectionsForModelBudget(
        CodeExploreResult result)
    {
        // Index candidate and file ranks using host path semantics.
        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var selectedRanksBySymbolId = (result.CandidateSummaries ?? [])
            .Where(candidate => candidate is { Selected: true, Symbol: not null })
            .GroupBy(candidate => candidate.Symbol?.Id ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Min(candidate => candidate.Rank),
                StringComparer.Ordinal);
        var fileRanks = (result.FileRelevance ?? [])
            .GroupBy(summary => summary.FilePath, pathComparer)
            .ToDictionary(
                group => group.Key,
                group => group.Min(summary => summary.Rank),
                pathComparer);

        // Retain source first, then preserve semantic rank and input order.
        return result.FileSections
            .Select((section, index) => new
            {
                Section = section,
                Index = index,
                SelectedRank = section.SemanticIdentities
                    .Select(identity => selectedRanksBySymbolId.GetValueOrDefault(identity.Id, int.MaxValue))
                    .DefaultIfEmpty(int.MaxValue)
                    .Min(),
                FileRank = fileRanks.GetValueOrDefault(section.FilePath, int.MaxValue),
            })
            .OrderByDescending(item => item.Section.Source.NumberedLines.Count > 0)
            .ThenBy(item => item.SelectedRank)
            .ThenBy(item => item.FileRank)
            .ThenBy(item => item.Index)
            .Select(item => item.Section)
            .ToArray();
    }

    private static CodeExploreResult TrimNonSourceMetadataForSourceRetention(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Skip reductions when no evidence needs protection or output fits.
        if ((result.FileSections.Count == 0 && !HasRequestedIntent(result)) || fits(result))
        {
            return result;
        }

        // Remove optional envelope metadata before dropping source.
        result = MarkResultBound(result with
        {
            QueryInterpretation = null,
            Discovery = null,
            Allocation = null,
            Deduplication = null,
            ArtifactCoverage = IsArtifactEvidenceRequested(result) ? result.ArtifactCoverage : null,
            AdaptiveBudget = null,
            Availability = result.Availability?.Status == CodeExploreAvailabilityStatus.Available
                ? null
                : result.Availability,
        });

        // Keep remaining metadata when this reduction is sufficient.
        if (fits(result))
        {
            return result;
        }

        // Remove remaining optional relationship and anchor metadata.
        return MarkResultBound(
            result with
            {
                ResolvedAnchors = [],
                Flow = result.RequestedMode == CodeExploreMode.Flow ? result.Flow : null,
                BlastRadius = result.RequestedMode == CodeExploreMode.Impact ? result.BlastRadius : null,
            },
            symbolResolutionComplete: false);
    }

    private static CodeExploreResult MarkResultBound(
        CodeExploreResult result,
        bool symbolResolutionComplete = true)
    {
        // Mark output and coverage incomplete while preserving prior omissions.
        return result with
        {
            Omissions = AddResultBoundOmission(result.Omissions),
            Coverage = result.Coverage with
            {
                SymbolResolutionComplete = result.Coverage.SymbolResolutionComplete
                    && symbolResolutionComplete,
                OutputComplete = false,
                Omissions = AddResultBoundOmission(result.Coverage.Omissions),
            },
        };
    }

    private static CodeExploreResult CreateTerminalModelBudgetResult(
        CodeExploreResult result,
        int maximumSerializedBytes,
        CodeExploreOptions options)
    {
        // Build a minimal incomplete envelope with the original intent.
        var terminal = new CodeExploreResult(
            result.WorkspaceGeneration,
            result.Confidence,
            [],
            [],
            new CodeExploreCoverage(
                SymbolResolutionComplete: false,
                CompiledProjectCoverageComplete: false,
                SourceComplete: false,
                OutputComplete: false,
                Omissions: []),
            [HasRequestedIntent(result) ? RequestedEvidenceBoundOmission : ResultBoundOmission],
            [])
        {
            RequestedMode = result.RequestedMode,
            ArtifactsRequested = result.ArtifactsRequested,
            EffectiveMaximumMarkdownBytes = result.EffectiveMaximumMarkdownBytes,
            OmittedSourceContinuationCount = result.OmittedSourceContinuationCount
                + CountSourceContinuationTargets(result.ContinuationTargets),
        };

        // Keep one requested retry when it fits the terminal envelope.
        var withRecovery = RetainRequestedRecovery(terminal, result, options);

        // Return requested recovery only when its serialized envelope fits.
        if (GetSerializedByteCount(withRecovery) <= maximumSerializedBytes)
        {
            return withRecovery;
        }

        // Keep the terminal envelope without recovery when it fits.
        if (GetSerializedByteCount(terminal) <= maximumSerializedBytes)
        {
            return terminal;
        }

        // Remove optional omission text as the last reduction.
        terminal = terminal with
        {
            Omissions = HasRequestedIntent(result) ? [RequestedEvidenceBoundOmission] : [],
        };

        // Return the final envelope only when it fits.
        if (GetSerializedByteCount(terminal) <= maximumSerializedBytes)
        {
            return terminal;
        }

        throw new InvalidOperationException(
            "The minimum code exploration result exceeds the effective output budget.");
    }

    private static CodeExploreResult TrimPresentation(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Reduce optional presentation fields until the result fits.
        var presentation = result.Presentation;

        // Remove optional presentation fields in priority order.
        while (presentation is not null && !fits(result))
        {
            // Remove summary text before structured guidance.
            if (!string.IsNullOrWhiteSpace(presentation.ModelSummary))
            {
                presentation = presentation with { ModelSummary = string.Empty };
            }

            // Reduce omitted-target details next.
            else if (presentation.NotShownTargets.Count > 0)
            {
                presentation = presentation with { NotShownTargets = TakeHalf(presentation.NotShownTargets) };
            }

            // Reduce source guarantees after target details.
            else if (presentation.SourceGuarantees.Count > 0)
            {
                presentation = presentation with { SourceGuarantees = TakeHalf(presentation.SourceGuarantees) };
            }

            // Reduce next-action guidance after source guarantees.
            else if (presentation.NextActions.Count > 0)
            {
                presentation = presentation with { NextActions = TakeHalf(presentation.NextActions) };
            }

            // Remove the empty presentation envelope last.
            else
            {
                presentation = null;
            }

            // Store the reduced presentation and report incomplete output.
            result = result with
            {
                Presentation = presentation,
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        return result;
    }

    private static CodeExploreResult TrimFileRelevance(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Reduce relevance summaries and record incomplete output.
        var fileRelevance = result.FileRelevance;

        // Reduce file relevance rows until the result fits.
        while (fileRelevance is { Count: > 0 } && !fits(result))
        {
            fileRelevance = TakeHalf(fileRelevance);
            result = result with
            {
                FileRelevance = fileRelevance,
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        return result;
    }

    private static CodeExploreResult TrimCandidateSummaries(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Reduce summaries without claiming complete discovery.
        var summaries = result.CandidateSummaries;

        // Reduce candidate summaries until the result fits.
        while (summaries is { Count: > 0 } && !fits(result))
        {
            summaries = summaries.Take(summaries.Count / 2).ToArray();
            result = result with
            {
                CandidateSummaries = summaries,
                Discovery = result.Discovery is null
                    ? null
                    : result.Discovery with { CandidateLimitReached = true },
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        return result;
    }

    private static CodeExploreResult TrimBlastRadius(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits,
        CodeExploreOptions options,
        bool preserveRequestedEvidence = true)
    {
        var blastRadius = result.BlastRadius;
        var minimumItems = preserveRequestedEvidence && result.RequestedMode == CodeExploreMode.Impact ? 1 : 0;

        // Reduce impact rows while protecting requested evidence.
        while (blastRadius is not null && blastRadius.Items.Count > minimumItems && !fits(result))
        {
            // Retain a small requested relationship instead of an oversized first row.
            CodeExploreBlastRadiusItem[] orderedItems = result.RequestedMode == CodeExploreMode.Impact
                ? [.. blastRadius.Items.OrderBy(item => JsonSerializer.SerializeToUtf8Bytes(item).Length)]
                : [.. blastRadius.Items];
            var retainedCount = Math.Max(minimumItems, orderedItems.Length / 2);
            var items = orderedItems.Take(retainedCount).ToArray();
            var targets = result.RequestedMode == CodeExploreMode.Impact
                ? blastRadius.ContinuationTargets.Concat(orderedItems.Skip(retainedCount)
                    .Select(item => CreateTrimmedImpactContinuation(item, result.WorkspaceGeneration)))
                : blastRadius.ContinuationTargets;
            blastRadius = blastRadius with
            {
                Items = items,
                ContinuationTargets = targets.DistinctBy(target => (target.Kind, target.Anchor, target.WorkspaceGeneration)).ToArray(),
                Omissions = AddResultBoundOmission(blastRadius.Omissions),
            };
            result = result with
            {
                BlastRadius = blastRadius,
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        // Large recovery lists must not displace the retained requested row or primary source.
        if (result.RequestedMode == CodeExploreMode.Impact
            && blastRadius is { ContinuationTargets.Count: > 0 } && !fits(result))
        {
            var recovery = RetainRequestedRecovery(result, result, options);
            result = MarkResultBound(result with
            {
                BlastRadius = blastRadius with { ContinuationTargets = recovery.BlastRadius?.ContinuationTargets ?? [] },
            });
        }

        return result;
    }

    private static CodeExploreResult TrimFlow(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits,
        bool preserveRequestedEvidence = true)
    {
        var flow = result.Flow;

        // Keep a compact proven flow when the request requires it.
        if (preserveRequestedEvidence && result.RequestedMode == CodeExploreMode.Flow && flow is not null)
        {
            return fits(result) ? result : MarkResultBound(result with { Flow = CompactRequestedFlow(flow) });
        }

        // Optional flow evidence can be reduced to an empty traversal summary.
        while (flow is not null && HasFlowMetadata(flow) && !fits(result))
        {
            flow = flow with
            {
                Paths = TakeHalf(flow.Paths),
                Nodes = TakeHalf(flow.Nodes),
                Edges = TakeHalf(flow.Edges),
                DispatchBranches = TakeHalf(flow.DispatchBranches),
                Boundaries = TakeHalf(flow.Boundaries),
                Traversal = flow.Traversal with
                {
                    IsComplete = false,
                    Omissions = AddResultBoundOmission(flow.Traversal.Omissions),
                },
            };
            result = result with
            {
                Flow = flow,
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        return result;
    }

    private static CodeExploreContinuationTarget CreateTrimmedImpactContinuation(
        CodeExploreBlastRadiusItem item,
        long workspaceGeneration)
    {
        return new(CodeExploreAnchorKind.SymbolId, item.AnchorSymbolId, null, null, null, false, null, null, workspaceGeneration, ResultBoundOmission);
    }

    private static CodeExploreResult RetainRequestedRecovery(
        CodeExploreResult result,
        CodeExploreResult recovery,
        CodeExploreOptions options)
    {
        // Keep only replayable requested targets, without optional row or explanation text.
        if (recovery.RequestedMode == CodeExploreMode.Impact && recovery.BlastRadius is { } blastRadius)
        {
            var targets = blastRadius.ContinuationTargets
                .Select(target => target with { Reason = ResultBoundOmission })
                .Where(target => IsReplayableContinuation(CodeExploreContinuationCursor.CreateImpact(target, options), options))
                .OrderBy(target => JsonSerializer.SerializeToUtf8Bytes(target).Length)
                .Take(1).ToArray();

            // Retain one replayable impact target when available.
            if (targets.Length > 0)
            {
                return result with
                {
                    BlastRadius = blastRadius with { Items = [], Omissions = [ResultBoundOmission], ContinuationTargets = targets },
                };
            }

            return result with
            {
                BlastRadius = result.BlastRadius is null ? null : result.BlastRadius with { ContinuationTargets = [] },
            };
        }

        // Artifact targets retain the digest, generation, range, and semantic origin.
        if (IsArtifactEvidenceRequested(recovery) && recovery.ArtifactCoverage is { } coverage)
        {
            var targets = SelectArtifactRecoveryTargets(coverage, options);

            // Retain one replayable artifact target when available.
            if (targets.Length > 0)
            {
                return result with
                {
                    ArtifactCoverage = coverage with
                    {
                        ReturnedCount = 0,
                        OmittedCount = Math.Max(coverage.OmittedCount, coverage.CandidateCount),
                        SpentCharacters = 0,
                        Complete = false,
                        Omissions = [ResultBoundOmission],
                        ContinuationTargets = targets,
                    },
                };
            }
        }

        return result;
    }

    private static CodeExploreArtifactContinuationTarget[] SelectArtifactRecoveryTargets(
        CodeExploreArtifactCoverage coverage,
        CodeExploreOptions options)
    {
        return
        [
            .. coverage.ContinuationTargets
                .Select(target => target with { Reason = ResultBoundOmission })
                .Where(target => IsReplayableContinuation(CodeExploreContinuationCursor.CreateArtifact(target, null, null, options), options))
                .OrderBy(target => JsonSerializer.SerializeToUtf8Bytes(target).Length)
                .Take(1),
        ];
    }

    private static bool IsReplayableContinuation(string? cursor, CodeExploreOptions options)
    {
        return cursor is not null
            && CodeExploreContinuationCursor.TryCreateRequest(cursor, new CodeExploreLimits(), 1, out _, options);
    }

    private static CodeExploreFlow CompactRequestedFlow(CodeExploreFlow flow)
    {
        // Compare each proven edge with its nodes before removing other evidence.
        var selected = flow.Edges.Select(edge => new
        {
            Edge = edge,
            Nodes = flow.Nodes.Where(node => node.Symbol.Id == edge.CallerSymbolId || node.Symbol.Id == edge.CalleeSymbolId).ToArray(),
        }).MinBy(candidate => JsonSerializer.SerializeToUtf8Bytes(candidate).Length);
        var edge = selected?.Edge;
        var nodes = selected?.Nodes ?? [.. flow.Nodes.Take(1)];

        // Remove paths that refer to omitted edges and mark the traversal incomplete.
        return flow with
        {
            Paths = [],
            Nodes = nodes,
            Edges = edge is null ? [] : [edge],
            DispatchBranches = edge is null ? [.. flow.DispatchBranches.Take(1)] : [],
            Boundaries = edge is null ? [.. flow.Boundaries.Take(1)] : [],
            Traversal = flow.Traversal with
            {
                IsComplete = false,
                Omissions = AddResultBoundOmission(flow.Traversal.Omissions),
            },
        };
    }

    private static bool HasRequestedIntent(CodeExploreResult result)
    {
        return result.RequestedMode is CodeExploreMode.Impact or CodeExploreMode.Flow || result.ArtifactsRequested;
    }

    private static bool IsArtifactEvidenceRequested(CodeExploreResult result)
    {
        return result.ArtifactsRequested && result.RequestedMode is not CodeExploreMode.Impact and not CodeExploreMode.Flow;
    }

    private static CodeExploreResult TrimContinuationTargets(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Place source retries first before reducing recovery metadata.
        if (result.ContinuationTargets.Count > 1 && !fits(result))
        {
            result = result with
            {
                ContinuationTargets = result.ContinuationTargets
                    .OrderByDescending(IsSourceContinuationTarget)
                    .ToArray(),
            };
        }

        // Preserve a source retry unless requested evidence needs the space.
        var minimumTargets = HasRequestedIntent(result) ? 0 : 1;

        // Reduce retries while preserving the required minimum.
        while (result.ContinuationTargets.Count > minimumTargets && !fits(result))
        {
            var retainedTargets = result.ContinuationTargets
                .Take(result.ContinuationTargets.Count / 2)
                .ToArray();
            result = result with
            {
                ContinuationTargets = retainedTargets,
                OmittedSourceContinuationCount = result.OmittedSourceContinuationCount
                    + CountSourceContinuationTargets(
                        result.ContinuationTargets.Skip(retainedTargets.Length)),
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        return result;
    }

    private static IEnumerable<ToolProvenanceSource> CreateAssociatedArtifactProvenanceSources(
        IReadOnlyList<CodeExploreAssociatedArtifact>? artifacts)
    {
        // Stop when no artifact collection is available.
        if (artifacts is null)
        {
            yield break;
        }

        // Attribute only returned file-backed artifact content.
        foreach (var artifact in artifacts)
        {
            // Skip artifacts without returned file-backed content.
            if (artifact is not { Content: { } content, FilePath: { } filePath })
            {
                continue;
            }

            yield return new ToolProvenanceSource(
                "artifact",
                filePath,
                $"L{content.Range.StartLine}-L{content.Range.EndLine}");
        }
    }

    private static CodeExploreResult TrimAssociatedArtifacts(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits,
        IPromptLoader prompts,
        CodeExploreOptions options,
        bool preserveRequestedEvidence = true)
    {
        var artifacts = result.AssociatedArtifacts;
        var minimumItems = preserveRequestedEvidence && IsArtifactEvidenceRequested(result) ? 1 : 0;
        var artifactContinuations = result.ArtifactCoverage?.ContinuationTargets.ToList() ?? [];

        // A service can return artifacts without a coverage summary; keep their recovery targets.
        if (artifacts is { Count: > 0 } && result.ArtifactCoverage is null && !fits(result))
        {
            result = result with
            {
                ArtifactCoverage = new CodeExploreArtifactCoverage(
                    0,
                    0,
                    0,
                    artifacts.Count,
                    artifacts.Count,
                    0,
                    artifacts.Sum(artifact => artifact.Content?.ReturnedCharacters ?? 0),
                    false,
                    false,
                    false,
                    false,
                    false,
                    [],
                    []),
            };
        }

        // Try a smaller complete requested artifact before removing all artifact content.
        if (minimumItems > 0)
        {
            result = TrimAssociatedArtifactEntries(result, fits, prompts, artifactContinuations, minimumItems);
            artifacts = result.AssociatedArtifacts;
        }

        // Reduce artifact content before removing whole entries.
        while (artifacts is { Count: > 0 }
            && artifacts.Any(artifact => artifact.Content is not null)
            && !fits(result))
        {
            artifacts = artifacts
                .Select(artifact => TrimAssociatedArtifactContent(
                    artifact,
                    artifactContinuations,
                    result.WorkspaceGeneration,
                    prompts))
                .ToArray();
            result = MarkResultBound(result with
            {
                AssociatedArtifacts = artifacts,
                ArtifactCoverage = UpdateArtifactCoverageAfterTrim(
                    result.ArtifactCoverage,
                    artifacts,
                    artifactContinuations,
                    fileLimitReached: false,
                    characterLimitReached: true),
            });
        }

        // Remove optional entries after content removal through the same reduction phase.
        result = TrimAssociatedArtifactEntries(result, fits, prompts, artifactContinuations, minimumItems);

        // Keep one valid recovery target when artifact metadata must compete with the output cap.
        if (!fits(result) && result.ArtifactCoverage is { ContinuationTargets.Count: > 0 } coverage)
        {
            result = MarkResultBound(result with
            {
                ArtifactCoverage = coverage with
                {
                    ContinuationTargets = SelectArtifactRecoveryTargets(coverage, options),
                    Complete = false,
                    Omissions = AddResultBoundOmission(coverage.Omissions),
                },
            });
        }

        return result;
    }

    private static CodeExploreResult TrimAssociatedArtifactEntries(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits,
        IPromptLoader prompts,
        List<CodeExploreArtifactContinuationTarget> artifactContinuations,
        int minimumItems)
    {
        // Retain a smaller requested item and recovery for each removed entry.
        var artifacts = result.AssociatedArtifacts;

        // Reduce artifact entries while protecting the required minimum.
        while (artifacts is not null && artifacts.Count > minimumItems && !fits(result))
        {
            var retainedCount = Math.Max(minimumItems, artifacts.Count / 2);
            CodeExploreAssociatedArtifact[] orderedArtifacts = IsArtifactEvidenceRequested(result)
                ? [.. artifacts.OrderBy(artifact => JsonSerializer.SerializeToUtf8Bytes(artifact).Length)]
                : [.. artifacts];

            // Keep a replay target for each removed artifact.
            foreach (var artifact in orderedArtifacts.Skip(retainedCount))
            {
                AddTrimmedArtifactContentContinuation(
                    artifactContinuations,
                    artifact,
                    result.WorkspaceGeneration,
                    prompts);
            }

            // Update artifact counts and limits without changing the evaluated candidate count.
            artifacts = orderedArtifacts.Take(retainedCount).ToArray();
            result = MarkResultBound(result with
            {
                AssociatedArtifacts = artifacts,
                ArtifactCoverage = UpdateArtifactCoverageAfterTrim(
                    result.ArtifactCoverage,
                    artifacts,
                    artifactContinuations,
                    fileLimitReached: true,
                    characterLimitReached: false),
            });
        }

        return result;
    }

    private static CodeExploreAssociatedArtifact TrimAssociatedArtifactContent(
        CodeExploreAssociatedArtifact artifact,
        List<CodeExploreArtifactContinuationTarget> continuationTargets,
        long workspaceGeneration,
        IPromptLoader prompts)
    {
        // Keep metadata-only artifacts unchanged.
        if (artifact.Content is null)
        {
            return artifact;
        }

        // Keep recovery before removing returned artifact content.
        AddTrimmedArtifactContentContinuation(
            continuationTargets,
            artifact,
            workspaceGeneration,
            prompts);
        return artifact with
        {
            Content = null,
            Omissions = AddResultBoundOmission(artifact.Omissions),
        };
    }

    private static void AddTrimmedArtifactContentContinuation(
        List<CodeExploreArtifactContinuationTarget> continuationTargets,
        CodeExploreAssociatedArtifact artifact,
        long workspaceGeneration,
        IPromptLoader prompts)
    {
        // Skip artifacts that have no file path for replay.
        if (artifact.FilePath is not { } filePath)
        {
            return;
        }

        // Reuse an exact content target before falling back to a path-only replay.
        if (artifact.Content is null && continuationTargets.Any(target =>
            string.Equals(target.FilePath, filePath, StringComparison.Ordinal)))
        {
            return;
        }

        // Preserve source identity and origin in the recovery target.
        var content = artifact.Content;
        var target = new CodeExploreArtifactContinuationTarget(
            filePath,
            content?.Range.StartLine,
            content?.Range.EndLine,
            content?.FileSha256,
            workspaceGeneration,
            prompts.Get(PromptFileNames.ToolCodeExploreArtifactBudgetContinuationReason))
        {
            OriginSymbolId = artifact.OriginSymbolId,
            OriginFilePath = artifact.OriginFilePath,
            OriginRange = artifact.OriginRange,
        };

        // Add only recovery targets not already retained.
        if (!continuationTargets.Any(existing => IsSameArtifactContinuation(existing, target)))
        {
            continuationTargets.Add(target);
        }
    }

    private static CodeExploreArtifactCoverage? UpdateArtifactCoverageAfterTrim(
        CodeExploreArtifactCoverage? coverage,
        IReadOnlyList<CodeExploreAssociatedArtifact> artifacts,
        IReadOnlyList<CodeExploreArtifactContinuationTarget> continuationTargets,
        bool fileLimitReached,
        bool characterLimitReached)
    {
        // Keep absent artifact coverage absent.
        if (coverage is null)
        {
            return null;
        }

        // Recompute visible counts while preserving candidate coverage.
        var incompleteReturned = artifacts.Count(IsIncompleteAssociatedArtifact);
        return coverage with
        {
            ReturnedCount = artifacts.Count,
            OmittedCount = Math.Max(
                coverage.OmittedCount,
                Math.Max(0, coverage.CandidateCount - artifacts.Count) + incompleteReturned),
            SpentCharacters = artifacts.Sum(static artifact => artifact.Content?.ReturnedCharacters ?? 0),
            Complete = false,
            FileLimitReached = coverage.FileLimitReached || fileLimitReached,
            CharacterLimitReached = coverage.CharacterLimitReached || characterLimitReached,
            Omissions = AddResultBoundOmission(coverage.Omissions),
            ContinuationTargets = continuationTargets
                .DistinctBy(static target => $"{target.FilePath}:{target.StartLine}:{target.EndLine}:{target.ExpectedFileSha256}:{target.WorkspaceGeneration}:{target.Reason}")
                .ToArray(),
        };
    }

    private static bool IsIncompleteAssociatedArtifact(CodeExploreAssociatedArtifact artifact)
    {
        // Judge logical artifacts by their reported omissions only.
        if (artifact.FilePath is null && artifact.LogicalName is not null)
        {
            return artifact.Omissions.Count > 0;
        }

        return artifact.Content is null
            || artifact.Content.Completeness != CodeExploreSourceCompleteness.Complete
            || artifact.Omissions.Count > 0;
    }

    private static bool IsSameArtifactContinuation(
        CodeExploreArtifactContinuationTarget left,
        CodeExploreArtifactContinuationTarget right)
    {
        return string.Equals(left.FilePath, right.FilePath, StringComparison.OrdinalIgnoreCase)
            && left.StartLine == right.StartLine
            && left.EndLine == right.EndLine
            && string.Equals(left.ExpectedFileSha256, right.ExpectedFileSha256, StringComparison.OrdinalIgnoreCase)
            && left.WorkspaceGeneration == right.WorkspaceGeneration;
    }

    private static CodeExploreResult TrimBackReferences(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Reduce back-references and align deduplication counts.
        var backReferences = result.BackReferences;

        // Reduce back-reference rows until the result fits.
        while (backReferences is { Count: > 0 } && !fits(result))
        {
            backReferences = backReferences.Take(backReferences.Count / 2).ToArray();
            result = result with
            {
                BackReferences = backReferences,
                Deduplication = result.Deduplication is null
                    ? null
                    : result.Deduplication with { SuppressedRanges = backReferences.Count },
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        return result;
    }

    private static CodeExploreResult TrimEmissions(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Reduce emission bookkeeping and record incomplete output.
        var emissions = result.Emissions;

        // Reduce emission records until the result fits.
        while (emissions is { Count: > 0 } && !fits(result))
        {
            emissions = emissions.Take(emissions.Count / 2).ToArray();
            result = result with
            {
                Emissions = emissions,
                Omissions = AddResultBoundOmission(result.Omissions),
                Coverage = result.Coverage with
                {
                    OutputComplete = false,
                    Omissions = AddResultBoundOmission(result.Coverage.Omissions),
                },
            };
        }

        return result;
    }

    private static CodeExploreResult TrimAnchorAlternatives(
        CodeExploreResult result,
        Predicate<CodeExploreResult> fits)
    {
        // Keep alternatives when no reduction is needed or possible.
        if (fits(result)
            || !result.ResolvedAnchors.Any(anchor => anchor.Alternatives.Count > 0))
        {
            return result;
        }

        // Remove alternatives and mark symbol resolution incomplete.
        return result with
        {
            ResolvedAnchors = result.ResolvedAnchors
                .Select(anchor => anchor with { Alternatives = [] })
                .ToArray(),
            Omissions = AddResultBoundOmission(result.Omissions),
            Coverage = result.Coverage with
            {
                SymbolResolutionComplete = false,
                OutputComplete = false,
                Omissions = AddResultBoundOmission(result.Coverage.Omissions),
            },
        };
    }

    private static CodeExploreResult TrimFileSections(
        CodeExploreResult result,
        IReadOnlyList<CodeExploreFileSection> prioritizedSections,
        Predicate<CodeExploreResult> fits,
        IPromptLoader prompts)
    {
        // Keep source when it is absent or already fits.
        if (result.FileSections.Count == 0 || fits(result))
        {
            return result;
        }

        // Test smaller ranked source prefixes with recovery targets.
        var sections = prioritizedSections
            .Where(section => result.FileSections.Contains(section))
            .ToArray();

        // Test shorter source prefixes in rank order.
        for (var retainedCount = sections.Length - 1; retainedCount >= 1; retainedCount--)
        {
            var projected = ProjectFileSectionPrefix(result, sections, retainedCount, prompts);
            projected = TrimContinuationTargets(projected, fits);

            // Keep the first source prefix that fits with recovery.
            if (fits(projected))
            {
                return projected;
            }
        }

        return TrimContinuationTargets(
            ProjectFileSectionPrefix(result, sections, retainedCount: 0, prompts),
            fits);
    }

    private static CodeExploreResult ProjectFileSectionPrefix(
        CodeExploreResult result,
        IReadOnlyList<CodeExploreFileSection> sections,
        int retainedCount,
        IPromptLoader prompts)
    {
        // Rebuild source indexes and recovery for the retained prefix.
        var fileSections = sections.Take(retainedCount).ToArray();
        var removedSections = sections.Skip(retainedCount).ToArray();
        var sectionIndexMap = CreateProjectedSectionIndexMap(result.FileSections, fileSections);
        var continuationTargets = AddTrimmedSectionContinuations(
            result,
            fileSections,
            removedSections,
            prompts.Get(PromptFileNames.ToolCodeExploreSourceBudgetContinuationReason));
        return result with
        {
            FileSections = fileSections,
            ContinuationTargets = continuationTargets,
            Flow = RemapProjectedSourceSectionIndexes(result.Flow, sectionIndexMap),
            Allocation = TrimAllocationToFileSections(result.Allocation, fileSections),
            Presentation = TrimPresentationToFileSections(
                result.Presentation,
                fileSections,
                removedSections,
                result.WorkspaceGeneration,
                prompts),
            FileRelevance = MarkFileRelevanceAfterFileSectionTrim(result.FileRelevance, removedSections, prompts),
            Omissions = AddResultBoundOmission(result.Omissions),
            Coverage = result.Coverage with
            {
                SourceComplete = false,
                OutputComplete = false,
                Omissions = AddResultBoundOmission(result.Coverage.Omissions),
            },
        };
    }

    private static IReadOnlyDictionary<int, int> CreateProjectedSectionIndexMap(
        IReadOnlyList<CodeExploreFileSection> originalSections,
        IReadOnlyList<CodeExploreFileSection> projectedSections)
    {
        // Preserve section identity when translating original indexes.
        var originalIndexes = new Dictionary<CodeExploreFileSection, int>(ReferenceEqualityComparer.Instance);

        // Record each original source section index.
        for (var index = 0; index < originalSections.Count; index++)
        {
            originalIndexes[originalSections[index]] = index;
        }

        // Map each retained section to its visible index.
        var map = new Dictionary<int, int>();

        // Translate retained sections to their visible indexes.
        for (var index = 0; index < projectedSections.Count; index++)
        {
            // Map only sections that belong to the original result.
            if (originalIndexes.TryGetValue(projectedSections[index], out var originalIndex))
            {
                map[originalIndex] = index;
            }
        }

        return map;
    }

    private static CodeExploreFlow? RemapProjectedSourceSectionIndexes(
        CodeExploreFlow? flow,
        IReadOnlyDictionary<int, int> sectionIndexMap)
    {
        // Keep absent flow evidence absent.
        if (flow is null)
        {
            return null;
        }

        // Align flow references with the retained source sections.
        return flow with
        {
            Nodes = flow.Nodes.Select(node => node with
            {
                SourceSectionIndex = RemapSectionIndex(node.SourceSectionIndex, sectionIndexMap),
            }).ToArray(),
            DispatchBranches = flow.DispatchBranches.Select(branch => branch with
            {
                Implementations = branch.Implementations.Select(target => target with
                {
                    SourceSectionIndex = RemapSectionIndex(target.SourceSectionIndex, sectionIndexMap),
                }).ToArray(),
            }).ToArray(),
        };
    }

    private static StringComparer SourcePathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static bool HasRecoverableSource(CodeExploreFileSection section)
    {
        return section.Source.NumberedLines.Count > 0
            && section.Source.Completeness is CodeExploreSourceCompleteness.Complete or CodeExploreSourceCompleteness.Partial
            && section.Source.Range.StartLine > 0
            && section.Source.Range.EndLine >= section.Source.Range.StartLine;
    }

    private static CodeExploreContinuationTarget CreateTrimmedSectionContinuation(
        CodeExploreFileSection section,
        long workspaceGeneration,
        string reason)
    {
        // Describe exact source recovery using the trimmed section's original identity.
        return new CodeExploreContinuationTarget(
            CodeExploreAnchorKind.Path,
            section.FilePath,
            section.FilePath,
            section.Source.Range.StartLine,
            section.Source.Range.EndLine,
            false,
            CodeExplorePathSelectionMode.ExactLineRange,
            section.Source.FileSha256,
            workspaceGeneration,
            reason);
    }

    private static bool IsSameContinuationTarget(
        CodeExploreContinuationTarget left,
        CodeExploreContinuationTarget right)
    {
        return left.StartLine == right.StartLine
            && left.EndLine == right.EndLine
            && HasSameContinuationReplayIdentity(left, right);
    }

    private static bool HasSameContinuationReplayIdentity(
        CodeExploreContinuationTarget left,
        CodeExploreContinuationTarget right)
    {
        return left.Kind == right.Kind
            && string.Equals(left.Anchor, right.Anchor, StringComparison.Ordinal)
            && SourcePathComparer.Equals(left.FilePath, right.FilePath)
            && left.StartAtLine == right.StartAtLine
            && left.SelectionMode == right.SelectionMode
            && string.Equals(left.ExpectedFileSha256, right.ExpectedFileSha256, StringComparison.OrdinalIgnoreCase)
            && left.WorkspaceGeneration == right.WorkspaceGeneration;
    }

    private static CodeExploreAllocationSummary? TrimAllocationToFileSections(
        CodeExploreAllocationSummary? allocation,
        IReadOnlyList<CodeExploreFileSection> fileSections)
    {
        // Keep absent source allocation absent.
        if (allocation is null)
        {
            return null;
        }

        // Recompute allocation from retained source paths only.
        var retainedPaths = fileSections
            .Select(section => section.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = allocation.Files
            .Where(file => retainedPaths.Contains(file.FilePath))
            .ToArray();
        return allocation with
        {
            SpentSourceCharacters = files.Sum(file => file.SpentCharacters),
            Files = files,
        };
    }

    private static CodeExplorePresentation? TrimPresentationToFileSections(
        CodeExplorePresentation? presentation,
        IReadOnlyList<CodeExploreFileSection> fileSections,
        IReadOnlyList<CodeExploreFileSection> removedSections,
        long workspaceGeneration,
        IPromptLoader prompts)
    {
        // Keep absent presentation metadata absent.
        if (presentation is null)
        {
            return null;
        }

        // Track visible paths and existing omitted-source details.
        var retainedPaths = fileSections
            .Select(section => section.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notShownTargets = presentation.NotShownTargets.ToList();

        // Empty or stale locations must not become new budget-recovery anchors.
        foreach (var section in removedSections.Where(HasRecoverableSource))
        {
            var target = new CodeExploreNotShownTarget(
                CodeExploreNotShownTargetKind.Source,
                section.FilePath,
                section.Source.Range,
                prompts.Get(PromptFileNames.ToolCodeExploreSourceBudgetNotShownReason),
                section.FilePath,
                section.Source.FileSha256,
                workspaceGeneration);

            // Add each omitted source range once.
            if (!notShownTargets.Any(existing => IsSameNotShownTarget(existing, target)))
            {
                notShownTargets.Add(target);
            }
        }

        // Keep source guarantees and actions valid for retained files.
        return presentation with
        {
            SourceGuarantees = presentation.SourceGuarantees
                .Where(guarantee => guarantee.Kind == CodeExploreSourceGuaranteeKind.BackReference
                    || retainedPaths.Contains(guarantee.FilePath))
                .ToArray(),
            NotShownTargets = notShownTargets.ToArray(),
            NextActions = presentation.NextActions
                .Where(action => action.FilePath is null
                    || retainedPaths.Contains(action.FilePath)
                    || action.Kind == CodeExploreNextActionKind.FollowContinuation)
                .ToArray(),
        };
    }

    private static bool IsSameNotShownTarget(
        CodeExploreNotShownTarget left,
        CodeExploreNotShownTarget right)
    {
        return left.Kind == right.Kind
            && string.Equals(left.FilePath, right.FilePath, StringComparison.OrdinalIgnoreCase)
            && Equals(left.Range, right.Range)
            && string.Equals(left.ContinuationAnchor, right.ContinuationAnchor, StringComparison.Ordinal)
            && string.Equals(left.ExpectedFileSha256, right.ExpectedFileSha256, StringComparison.OrdinalIgnoreCase)
            && left.WorkspaceGeneration == right.WorkspaceGeneration;
    }

    private static IReadOnlyList<CodeExploreFileRelevanceSummary>? MarkFileRelevanceAfterFileSectionTrim(
        IReadOnlyList<CodeExploreFileRelevanceSummary>? fileRelevance,
        IReadOnlyList<CodeExploreFileSection> removedSections,
        IPromptLoader prompts)
    {
        // Keep relevance metadata when no source sections were removed.
        if (fileRelevance is null || removedSections.Count == 0)
        {
            return fileRelevance;
        }

        // Mark removed files without discarding their relevance rank.
        var removedPaths = removedSections
            .Select(section => section.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fileRelevance
            .Select(summary => removedPaths.Contains(summary.FilePath)
                ? summary with
                {
                    SpentCharacters = 0,
                    OutputStatus = CodeExploreFileOutputStatus.RemovedByModelBudget,
                    Reason = summary.Reason
                        + prompts.Get(PromptFileNames.ToolCodeExploreSourceBudgetRelevanceSuffix),
                }
                : summary)
            .ToArray();
    }

    private static T[] TakeHalf<T>(IReadOnlyList<T> items)
    {
        return [.. items.Take(items.Count / 2)];
    }

    private static bool HasFlowMetadata(CodeExploreFlow flow)
    {
        return flow.Paths.Count > 0
            || flow.Nodes.Count > 0
            || flow.Edges.Count > 0
            || flow.DispatchBranches.Count > 0
            || flow.Boundaries.Count > 0;
    }

    private static int GetSerializedByteCount(CodeExploreResult result)
    {
        return JsonSerializer.SerializeToUtf8Bytes(result).Length;
    }

    private static int CountSourceContinuationTargets(
        IEnumerable<CodeExploreContinuationTarget> continuationTargets)
    {
        return continuationTargets.Count(IsSourceContinuationTarget);
    }

    private static bool IsSourceContinuationTarget(CodeExploreContinuationTarget target)
    {
        return !string.IsNullOrWhiteSpace(target.FilePath);
    }

    private static IReadOnlyList<string> AddResultBoundOmission(IReadOnlyList<string> omissions)
    {
        return omissions.Contains(ResultBoundOmission, StringComparer.Ordinal)
            ? omissions
            : [.. omissions, ResultBoundOmission];
    }

    private CodeExploreResult Confine(CodeExploreResult result, ToolInvocationContext context)
    {
        // Admit source and retain its original-to-visible index mapping.
        var sectionIndexMap = new Dictionary<int, int>();
        var confinedSections = new List<CodeExploreFileSection>();

        // Keep only source sections allowed by the invocation policy.
        for (var index = 0; index < result.FileSections.Count; index++)
        {
            var section = result.FileSections[index];

            // Exclude source paths outside the invocation scope.
            if (!IsAllowed(section.FilePath, context))
            {
                continue;
            }

            sectionIndexMap[index] = confinedSections.Count;
            confinedSections.Add(section);
        }

        // Apply the same path policy to all secondary evidence.
        CodeExploreFileSection[] sections = [.. confinedSections];
        CodeExploreAnchorResolution[] resolutions = [.. result.ResolvedAnchors.Select(resolution => Confine(resolution, context))];
        CodeExploreContinuationTarget[] continuations = [.. result.ContinuationTargets.Where(target => target.FilePath is null || IsAllowed(target.FilePath, context))];
        var confinedContinuationCount = result.ContinuationTargets.Count - continuations.Length;
        var flow = Confine(result.Flow, context, sectionIndexMap, out var flowOmitted);
        var blastRadius = Confine(result.BlastRadius, context, out var blastRadiusOmitted);
        var candidateSummaries = Confine(result.CandidateSummaries, context, out var candidateSummaryOmitted);
        var allocation = Confine(result.Allocation, context, out var allocationOmitted);
        var associatedArtifacts = ConfineAssociatedArtifacts(result.AssociatedArtifacts, context, out var associatedArtifactOmitted);
        var artifactCoverage = ConfineArtifactCoverage(result.ArtifactCoverage, associatedArtifacts, context, associatedArtifactOmitted);
        var backReferences = ConfineBackReferences(result.BackReferences, context, out var backReferenceOmitted);
        var emissions = ConfineEmissions(result.Emissions, context, out var emissionOmitted);
        var availability = ConfineAvailability(result.Availability, context, out var availabilityOmitted);
        var presentation = ConfinePresentation(result.Presentation, context, out var presentationOmitted);
        var fileRelevance = ConfineFileRelevance(result.FileRelevance, context, out var fileRelevanceOmitted);
        var alternativesOmitted = result.ResolvedAnchors
            .Zip(resolutions)
            .Any(item => item.First.Alternatives.Count != item.Second.Alternatives.Count);
        var csharpOmitted = sections.Length != result.FileSections.Count
            || alternativesOmitted
            || resolutions.Any(resolution => resolution.Outcome == CodeExploreResolutionOutcome.Omitted)
            || continuations.Length != result.ContinuationTargets.Count
            || flowOmitted
            || blastRadiusOmitted
            || candidateSummaryOmitted
            || allocationOmitted
            || backReferenceOmitted
            || emissionOmitted
            || availabilityOmitted
            || presentationOmitted
            || fileRelevanceOmitted;
        var omitted = csharpOmitted || associatedArtifactOmitted;

        // Reconcile availability with the source that survives policy filtering before publishing coverage.
        var hadVisibleSourceBeforeConfinement = HasVisibleCodeExploreSource(
            result.FileSections,
            result.BackReferences);
        var hasVisibleSourceAfterConfinement = HasVisibleCodeExploreSource(
            sections,
            backReferences);
        availability = ReclassifyAvailabilityAfterConfinement(
            availability,
            hadVisibleSourceBeforeConfinement,
            hasVisibleSourceAfterConfinement,
            omitted);
        presentation = UpdatePresentationAfterAvailabilityConfinement(presentation, availability);
        var omissions = AddPolicyOmission(result.Omissions, omitted);
        return result with
        {
            ResolvedAnchors = resolutions,
            FileSections = sections,
            ContinuationTargets = continuations,
            OmittedSourceContinuationCount = result.OmittedSourceContinuationCount
                + confinedContinuationCount,
            Flow = flow,
            BlastRadius = blastRadius,
            CandidateSummaries = candidateSummaries,
            Allocation = allocation,
            AssociatedArtifacts = associatedArtifacts,
            ArtifactCoverage = artifactCoverage,
            BackReferences = backReferences,
            Emissions = emissions,
            Availability = availability,
            Presentation = presentation,
            FileRelevance = fileRelevance,
            Omissions = omissions,
            Coverage = result.Coverage with
            {
                SourceComplete = result.Coverage.SourceComplete && !csharpOmitted,
                OutputComplete = result.Coverage.OutputComplete && !csharpOmitted,
                Omissions = AddPolicyOmission(result.Coverage.Omissions, csharpOmitted),
            },
        };
    }

    private static bool HasVisibleCodeExploreSource(
        IReadOnlyList<CodeExploreFileSection> sections,
        IReadOnlyList<CodeExploreBackReference>? backReferences)
    {
        return sections.Any(section => section.Source.NumberedLines.Count > 0)
            || backReferences is { Count: > 0 };
    }

    private CodeExploreAvailability? ReclassifyAvailabilityAfterConfinement(
        CodeExploreAvailability? availability,
        bool hadVisibleSourceBeforeConfinement,
        bool hasVisibleSourceAfterConfinement,
        bool omitted)
    {
        // Keep availability unless policy removed all previously visible source.
        if (availability is null
            || availability.Status != CodeExploreAvailabilityStatus.Available
            || !omitted
            || !hadVisibleSourceBeforeConfinement
            || hasVisibleSourceAfterConfinement)
        {
            return availability;
        }

        // Explain that path policy removed the available source.
        return availability with
        {
            Status = CodeExploreAvailabilityStatus.NoSourceAfterPolicy,
            Reason = _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityPolicyConfined),
            IsRetryable = false,
            GranularFallbackMayHelp = true,
            RecommendedActions = [new CodeExploreNextActionHint(
                CodeExploreNextActionKind.AskUser,
                _prompts.Get(PromptFileNames.ToolCodeExploreActionAskForPolicyPostConfinement))],
        };
    }

    private CodeExplorePresentation? UpdatePresentationAfterAvailabilityConfinement(
        CodeExplorePresentation? presentation,
        CodeExploreAvailability? availability)
    {
        // Keep presentation when there is no unavailable status to explain.
        if (presentation is null || availability is null || availability.Status == CodeExploreAvailabilityStatus.Available)
        {
            return presentation;
        }

        // Replace the summary and actions with current availability guidance.
        return presentation with
        {
            ModelSummary = _prompts.Render(
                PromptFileNames.ToolCodeExploreGuidanceSummaryAvailability,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Status"] = availability.Status.ToString(),
                    ["Reason"] = availability.Reason,
                }).TrimEnd('\r', '\n'),
            NextActions = availability.RecommendedActions.Count > 0
                ? availability.RecommendedActions
                : presentation.NextActions,
        };
    }

    private static CodeExploreAvailability? ConfineAvailability(
        CodeExploreAvailability? availability,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent availability metadata absent.
        if (availability is null)
        {
            return null;
        }

        // Keep only actions with permitted file paths.
        var actions = availability.RecommendedActions
            .Where(action => action.FilePath is null || IsAllowed(action.FilePath, context))
            .ToArray();
        omitted = actions.Length != availability.RecommendedActions.Count;
        return availability with { RecommendedActions = actions };
    }

    private CodeExplorePresentation? ConfinePresentation(
        CodeExplorePresentation? presentation,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent presentation metadata absent.
        if (presentation is null)
        {
            return null;
        }

        // Filter path-bearing presentation fields before choosing a safe summary.
        var guarantees = presentation.SourceGuarantees
            .Where(guarantee => IsAllowed(guarantee.FilePath, context))
            .ToArray();
        var notShownTargets = presentation.NotShownTargets
            .Where(target => target.FilePath is null || IsAllowed(target.FilePath, context))
            .ToArray();
        var nextActions = presentation.NextActions
            .Where(action => action.FilePath is null || IsAllowed(action.FilePath, context))
            .ToArray();
        omitted = guarantees.Length != presentation.SourceGuarantees.Count
            || notShownTargets.Length != presentation.NotShownTargets.Count
            || nextActions.Length != presentation.NextActions.Count;
        var summary = omitted
            ? _prompts.Get(PromptFileNames.ToolCodeExplorePresentationConfined).TrimEnd('\r', '\n')
            : presentation.ModelSummary;
        return presentation with
        {
            ModelSummary = summary,
            SourceGuarantees = guarantees,
            NotShownTargets = notShownTargets,
            NextActions = nextActions,
        };
    }

    private static IReadOnlyList<CodeExploreFileRelevanceSummary>? ConfineFileRelevance(
        IReadOnlyList<CodeExploreFileRelevanceSummary>? fileRelevance,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent relevance metadata absent.
        if (fileRelevance is null)
        {
            return null;
        }

        // Keep relevance rows only for permitted paths.
        var confined = fileRelevance
            .Where(summary => IsAllowed(summary.FilePath, context))
            .ToArray();
        omitted = confined.Length != fileRelevance.Count;
        return confined;
    }

    private static IReadOnlyList<CodeExploreBackReference>? ConfineBackReferences(
        IReadOnlyList<CodeExploreBackReference>? backReferences,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent back-reference metadata absent.
        if (backReferences is null)
        {
            return null;
        }

        // Keep back-references only for permitted paths.
        var confined = backReferences
            .Where(reference => IsAllowed(reference.FilePath, context))
            .ToArray();
        omitted = confined.Length != backReferences.Count;
        return confined;
    }

    private static IReadOnlyList<CodeExploreEmissionRecord>? ConfineEmissions(
        IReadOnlyList<CodeExploreEmissionRecord>? emissions,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent emission metadata absent.
        if (emissions is null)
        {
            return null;
        }

        // Keep emission records only for permitted paths.
        var confined = emissions
            .Where(emission => IsAllowed(emission.FilePath, context))
            .ToArray();
        omitted = confined.Length != emissions.Count;
        return confined;
    }

    private static CodeExploreAnchorResolution Confine(
        CodeExploreAnchorResolution resolution,
        ToolInvocationContext context)
    {
        // Remove disallowed identities together with their locations.
        var selectedAllowed = resolution.SelectedLocation is null
            ? resolution.SelectedSymbol is null
            : IsAllowed(resolution.SelectedLocation.FilePath, context);
        CodeExploreAlternative[] alternatives = [.. resolution.Alternatives.Where(alternative =>
            alternative.Location is not null && IsAllowed(alternative.Location.FilePath, context))];
        return selectedAllowed
            ? resolution with { Alternatives = alternatives }
            : resolution with
            {
                Outcome = CodeExploreResolutionOutcome.Omitted,
                SelectedLocation = null,
                SelectedSymbol = null,
                Alternatives = alternatives,
                Reason = "Resolved evidence outside the invocation path policy was omitted.",
            };
    }

    private static CodeExploreFlow? Confine(
        CodeExploreFlow? flow,
        ToolInvocationContext context,
        IReadOnlyDictionary<int, int> sectionIndexMap,
        out bool omitted)
    {
        omitted = false;

        // Keep absent flow evidence absent.
        if (flow is null)
        {
            return null;
        }

        // Admit named anchors and nodes with visible locations.
        var confinedNodeCandidates = new List<CodeExploreFlowNode>();

        // Confine each node before admitting its identity.
        foreach (var node in flow.Nodes)
        {
            var confinedNode = Confine(node, context, sectionIndexMap, ref omitted);

            // Remove unnamed nodes with no permitted location.
            if (confinedNode.Locations.Count == 0 && !confinedNode.IsNamedAnchor)
            {
                omitted = true;
                continue;
            }

            confinedNodeCandidates.Add(confinedNode);
        }

        // Rebuild edge ordinals and dependent paths against the admitted node set.
        var keptNodeIds = confinedNodeCandidates
            .Select(node => node.Symbol.Id)
            .ToHashSet(StringComparer.Ordinal);
        var edgeOrdinalMap = new Dictionary<int, int>();
        var edges = new List<CodeExploreFlowEdge>();

        // Keep edges whose endpoints and call sites remain visible.
        foreach (var edge in flow.Edges)
        {
            // Exclude edges outside the permitted node and path set.
            if ((edge.CallSite is not null && !IsAllowed(edge.CallSite.FilePath, context))
                || !keptNodeIds.Contains(edge.CallerSymbolId)
                || !keptNodeIds.Contains(edge.CalleeSymbolId))
            {
                omitted = true;
                continue;
            }

            edgeOrdinalMap[edge.Ordinal] = edges.Count;
            edges.Add(edge with { Ordinal = edges.Count });
        }

        // Rebuild paths and dispatch branches from surviving edges.
        var pathList = new List<CodeExploreFlowPath>();

        // Translate each path to the retained edge and node set.
        foreach (var path in flow.Paths)
        {
            pathList.Add(Confine(path, edgeOrdinalMap, keptNodeIds, ref omitted));
        }

        var paths = pathList.ToArray();
        var branchList = new List<CodeExploreDispatchBranch>();

        // Confine each dispatch branch and its source references.
        foreach (var branch in flow.DispatchBranches)
        {
            branchList.Add(Confine(branch, context, sectionIndexMap, ref omitted));
        }

        // Keep referenced nodes and boundaries with admitted identities.
        var branches = branchList.ToArray();
        var referencedNodeIds = paths
            .SelectMany(path => path.NodeIds)
            .Concat(edges.Select(edge => edge.CallerSymbolId))
            .Concat(edges.Select(edge => edge.CalleeSymbolId))
            .Concat(branches.SelectMany(branch => branch.Implementations.Select(target => target.Symbol.Id)))
            .ToHashSet(StringComparer.Ordinal);
        var nodes = confinedNodeCandidates
            .Where(node => node.IsNamedAnchor || referencedNodeIds.Contains(node.Symbol.Id))
            .ToArray();
        var finalNodeIds = nodes
            .Select(node => node.Symbol.Id)
            .ToHashSet(StringComparer.Ordinal);
        var boundaryList = new List<CodeExploreFlowBoundary>();

        // Keep boundaries only for nodes that remain visible.
        foreach (var boundary in flow.Boundaries)
        {
            // Remove boundaries whose symbol was excluded.
            if (!finalNodeIds.Contains(boundary.SymbolId))
            {
                omitted = true;
                continue;
            }

            var callSiteAllowed = boundary.CallSite is null || IsAllowed(boundary.CallSite.FilePath, context);
            omitted |= !callSiteAllowed;
            boundaryList.Add(boundary with { CallSite = callSiteAllowed ? boundary.CallSite : null });
        }

        var boundaries = boundaryList.ToArray();
        return flow with
        {
            Paths = paths,
            Nodes = nodes,
            Edges = edges,
            DispatchBranches = branches,
            Boundaries = boundaries,
            Traversal = flow.Traversal with
            {
                IsComplete = flow.Traversal.IsComplete && !omitted,
                Omissions = AddPolicyOmission(flow.Traversal.Omissions, omitted),
            },
        };
    }

    private static CodeExploreFlowPath Confine(
        CodeExploreFlowPath path,
        IReadOnlyDictionary<int, int> edgeOrdinalMap,
        IReadOnlySet<string> keptNodeIds,
        ref bool omitted)
    {
        // Remap visible path members and invalidate incomplete paths.
        var nodeIds = path.NodeIds
            .Where(keptNodeIds.Contains)
            .ToArray();
        var ordinals = path.EdgeOrdinals
            .Where(edgeOrdinalMap.ContainsKey)
            .Select(ordinal => edgeOrdinalMap[ordinal])
            .ToArray();

        // Report paths that lost nodes or edges during confinement.
        if (ordinals.Length != path.EdgeOrdinals.Count || nodeIds.Length != path.NodeIds.Count)
        {
            omitted = true;
        }

        return path with
        {
            NodeIds = nodeIds,
            EdgeOrdinals = ordinals,
            IsComplete = path.IsComplete
                && ordinals.Length == path.EdgeOrdinals.Count
                && nodeIds.Length == path.NodeIds.Count,
        };
    }

    private static CodeExploreFlowNode Confine(
        CodeExploreFlowNode node,
        ToolInvocationContext context,
        IReadOnlyDictionary<int, int> sectionIndexMap,
        ref bool omitted)
    {
        // Confine node locations and translate its source pointer.
        var locations = node.Locations
            .Where(location => IsAllowed(location.FilePath, context))
            .ToArray();
        omitted |= locations.Length != node.Locations.Count;
        return node with
        {
            Locations = locations,
            SourceSectionIndex = RemapSectionIndex(node.SourceSectionIndex, sectionIndexMap),
        };
    }

    private static CodeExploreDispatchBranch Confine(
        CodeExploreDispatchBranch branch,
        ToolInvocationContext context,
        IReadOnlyDictionary<int, int> sectionIndexMap,
        ref bool omitted)
    {
        // Confine dispatch evidence and recompute its returned count.
        var callSiteAllowed = branch.CallSite is null || IsAllowed(branch.CallSite.FilePath, context);
        var implementations = branch.Implementations
            .Where(target => target.Location is not null && IsAllowed(target.Location.FilePath, context))
            .Select(target => target with { SourceSectionIndex = RemapSectionIndex(target.SourceSectionIndex, sectionIndexMap) })
            .ToArray();
        omitted |= !callSiteAllowed || implementations.Length != branch.Implementations.Count;
        return branch with
        {
            CallSite = callSiteAllowed ? branch.CallSite : null,
            Implementations = implementations,
            ReturnedCount = implementations.Length,
        };
    }

    private static CodeExploreBlastRadius? Confine(
        CodeExploreBlastRadius? blastRadius,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent impact evidence absent.
        if (blastRadius is null)
        {
            return null;
        }

        // Keep permitted impact items and continuation locations.
        var items = blastRadius.Items
            .Where(item => item.Symbol is null
                ? item.Location is null || IsAllowed(item.Location.FilePath, context)
                : item.Location is not null && IsAllowed(item.Location.FilePath, context))
            .ToArray();
        var continuations = blastRadius.ContinuationTargets
            .Where(target => target.FilePath is null || IsAllowed(target.FilePath, context))
            .ToArray();
        omitted = items.Length != blastRadius.Items.Count
            || continuations.Length != blastRadius.ContinuationTargets.Count;
        return blastRadius with
        {
            Items = items,
            ContinuationTargets = continuations,
            Omissions = AddPolicyOmission(blastRadius.Omissions, omitted),
        };
    }

    private static IReadOnlyList<CodeExploreCandidateSummary>? Confine(
        IReadOnlyList<CodeExploreCandidateSummary>? candidateSummaries,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent candidate summaries absent.
        if (candidateSummaries is null)
        {
            return null;
        }

        // Retain summaries with permitted semantic locations.
        var summaries = candidateSummaries
            .Where(summary => IsCandidateSummaryAllowed(summary, context))
            .ToArray();
        omitted = summaries.Length != candidateSummaries.Count;
        return summaries;
    }

    private static CodeExploreAllocationSummary? Confine(
        CodeExploreAllocationSummary? allocation,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent allocation metadata absent.
        if (allocation is null)
        {
            return null;
        }

        // Hide allocation metadata outside the invocation scope.
        var files = allocation.Files
            .Where(file => IsAllowed(file.FilePath, context))
            .ToArray();
        omitted = files.Length != allocation.Files.Count;
        return allocation with { Files = files };
    }

    private static IReadOnlyList<CodeExploreAssociatedArtifact>? ConfineAssociatedArtifacts(
        IReadOnlyList<CodeExploreAssociatedArtifact>? artifacts,
        ToolInvocationContext context,
        out bool omitted)
    {
        omitted = false;

        // Keep absent artifact collections absent.
        if (artifacts is null)
        {
            return null;
        }

        // Require both artifact and origin to be inspectable.
        var confined = artifacts
            .Where(artifact => IsAllowed(artifact.OriginFilePath, context)
                && (artifact.FilePath is null
                    ? !string.IsNullOrWhiteSpace(artifact.LogicalName)
                    : IsAllowed(artifact.FilePath, context)))
            .ToArray();
        omitted = confined.Length != artifacts.Count;
        return confined;
    }

    private static CodeExploreArtifactCoverage? ConfineArtifactCoverage(
        CodeExploreArtifactCoverage? coverage,
        IReadOnlyList<CodeExploreAssociatedArtifact>? artifacts,
        ToolInvocationContext context,
        bool alreadyOmitted)
    {
        // Keep absent artifact coverage absent.
        if (coverage is null)
        {
            return null;
        }

        // Retain permitted artifact recovery and update coverage.
        var continuations = coverage.ContinuationTargets
            .Where(target => IsAllowed(target.FilePath, context)
                && (target.OriginFilePath is null || IsAllowed(target.OriginFilePath, context)))
            .ToArray();
        var omitted = alreadyOmitted || continuations.Length != coverage.ContinuationTargets.Count;
        return coverage with
        {
            ReturnedCount = artifacts?.Count ?? 0,
            ContinuationTargets = continuations,
            Complete = coverage.Complete && !omitted,
            Omissions = AddPolicyOmission(coverage.Omissions, omitted),
        };
    }

    private static bool IsCandidateSummaryAllowed(
        CodeExploreCandidateSummary summary,
        ToolInvocationContext context)
    {
        // Require both semantic and summary paths to be permitted.
        if (summary.Location is not null)
        {
            return IsAllowed(summary.Location.FilePath, context)
                && (summary.FilePath is null || IsAllowed(summary.FilePath, context));
        }

        // Require a permitted path for symbols without a location.
        if (summary.Symbol is not null)
        {
            return summary.FilePath is not null && IsAllowed(summary.FilePath, context);
        }

        return summary.FilePath is null || IsAllowed(summary.FilePath, context);
    }

    private static int? RemapSectionIndex(
        int? sourceSectionIndex,
        IReadOnlyDictionary<int, int> sectionIndexMap)
    {
        // Keep absent source pointers absent.
        if (sourceSectionIndex is null)
        {
            return null;
        }

        return sectionIndexMap.TryGetValue(sourceSectionIndex.Value, out var remapped)
            ? remapped
            : null;
    }

    private static IReadOnlyList<string> AddPolicyOmission(
        IReadOnlyList<string> omissions,
        bool omitted)
    {
        return omitted
            ? [.. omissions, "Results outside the invocation path policy were omitted."]
            : omissions;
    }

    private static bool IsAllowed(string path, ToolInvocationContext context)
    {
        // Check access through the invocation path policy.
        try
        {
            _ = ToolPathRules.NormalizeAndValidate(path, context);
            return true;
        }

        // Treat policy denial as an excluded path.
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsTruncated(CodeExploreResult result)
    {
        // Combine relationship and artifact limits with overall coverage.
        var blastRadiusTruncated = result.BlastRadius is { } blastRadius
            && (blastRadius.ReturnedCallers < blastRadius.TotalCallers
                || blastRadius.ReturnedImplementations < blastRadius.TotalImplementations
                || blastRadius.ReturnedProjects < blastRadius.TotalProjects
                || blastRadius.ReturnedTests < blastRadius.TotalTests);
        var flowBranchTruncated = result.Flow is { } flow
            && flow.DispatchBranches.Any(branch => branch.ReturnedCount < branch.TotalCount || branch.Omissions.Count > 0);
        var artifactsTruncated = result.ArtifactCoverage is { Complete: false }
            || (result.AssociatedArtifacts is { } artifacts && artifacts.Any(artifact => artifact.Omissions.Count > 0
                || artifact.Content is { Completeness: not CodeExploreSourceCompleteness.Complete }));

        // Any incomplete evidence domain makes the result truncated.
        return artifactsTruncated
            || !result.Coverage.SymbolResolutionComplete
            || !result.Coverage.CompiledProjectCoverageComplete
            || !result.Coverage.SourceComplete
            || !result.Coverage.OutputComplete
            || result.Discovery is { CatalogComplete: false } or { CandidateLimitReached: true }
            || result.Flow is { Traversal.IsComplete: false }
            || flowBranchTruncated
            || result.BlastRadius is { SearchIncomplete: true }
            || blastRadiusTruncated;
    }

    private static bool QueryLooksLikePath(string query)
    {
        var trimmed = query.Trim();
        return !trimmed.Any(char.IsWhiteSpace)
            && (trimmed.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains('/')
                || trimmed.Contains('\\'));
    }

    private static bool IsSha256Hex(string value)
    {
        return value.Length == 64 && value.All(Uri.IsHexDigit);
    }

    private static bool RequiresLine(CodeExplorePathSelectionMode mode)
    {
        return mode is CodeExplorePathSelectionMode.SingleLine
            or CodeExplorePathSelectionMode.TailWindow
            or CodeExplorePathSelectionMode.ExactLineRange;
    }

    private static string BoundActivity(string value)
    {
        return value.Length <= 120 ? value : value[..120];
    }

    private sealed class PolicyCodeExploreSourceReader : ICodeExploreSourceReader, ICodeExploreArtifactReader
    {
        private readonly CodeExploreOptions _options;

        private static readonly HashSet<string> ArtifactExcludedDirectories = new(
            [".codegraph", ".git", ".hg", ".svn", ".vs", ".idea", "bin", "obj", "node_modules", "packages", ".nuget", "TestResults", "artifacts", "dist", "out", "coverage"],
            StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> SensitiveArtifactNames = new(
            [".env", ".env.local", ".env.development", ".env.production", "secrets.json", "appsettings.secrets.json", "credentials.json"],
            StringComparer.OrdinalIgnoreCase);

        private readonly ToolExecutionContext _executionContext;
        private readonly ToolInvocationContext _context;
        private readonly RepositoryPathCaseContext _prohibitedPathCaseContext;
        private readonly IProcessManager? _processManager;
        private readonly Dictionary<string, CodeExploreArtifactDirectoryInventory> _artifactInventories = new(HostPathComparer);

        internal PolicyCodeExploreSourceReader(
            ToolExecutionContext context,
            IProcessManager? processManager,
            CodeExploreOptions options)
        {
            ArgumentNullException.ThrowIfNull(context);
            _options = options;
            _executionContext = context;
            _context = context.Invocation;
            _prohibitedPathCaseContext = new RepositoryPathCaseContext(_context.RepositoryPath);
            _processManager = processManager;
        }

        public bool IsPathAllowed(string path)
        {
            // Check the path through the invocation policy.
            try
            {
                _ = ToolPathRules.NormalizeAndValidate(path, _context);
                return true;
            }

            // Treat invalid or inaccessible paths as denied.
            catch (Exception exception) when (exception is UnauthorizedAccessException
                or IOException
                or ArgumentException
                or NotSupportedException
                or PathTooLongException
                or System.Security.SecurityException)
            {
                return false;
            }
        }

        public bool IsSupportedTextArtifactPath(string path)
        {
            return ProbeArtifactPath(path).IsSupported;
        }

        public CodeExploreArtifactPathProbe ProbeArtifactPath(string path)
        {
            // Validate path policy, media type, and file kind without reading content.
            try
            {
                var normalized = ToolPathRules.NormalizeAndValidate(path, _context);

                // Reject artifact paths excluded by host policy.
                if (GetArtifactPathPolicyRejectionReason(normalized) is { } policyReason)
                {
                    return RejectedArtifactPath(policyReason);
                }

                // Reject unsupported artifact media before file inspection.
                if (!TryClassifyArtifactMedia(normalized, out var mediaKind))
                {
                    return RejectedArtifactPath("media type is not supported for associated artifacts.");
                }

                var info = new FileInfo(normalized);

                // Reject paths that do not name an existing file.
                if (!info.Exists)
                {
                    return RejectedArtifactPath("file does not exist.");
                }

                // Reject special files and reparse points.
                if (!IsExistingRegularFile(info))
                {
                    return RejectedArtifactPath("path is not a regular non-reparse file.");
                }

                return new CodeExploreArtifactPathProbe(true, mediaKind, null);
            }

            // Return a policy rejection when path inspection fails.
            catch (Exception exception) when (exception is ToolArgumentValidationException
                or UnauthorizedAccessException
                or IOException
                or ArgumentException
                or NotSupportedException
                or PathTooLongException
                or System.Security.SecurityException)
            {
                return RejectedArtifactPath("path was denied by repository path policy.");
            }
        }

        public async Task<CodeExploreSourceText> ReadTextAsync(
            string path,
            int maximumBytes,
            CancellationToken cancellationToken = default)
        {
            // Validate the source file and open a bounded read stream.
            var normalized = ToolPathRules.NormalizeAndValidate(path, _context);
            var effectiveMaximumBytes = Math.Min(maximumBytes, _options.MaximumCurrentSourceFileBytes);
            var info = ValidateReadableSourceFile(normalized, effectiveMaximumBytes);
            await using var stream = new FileStream(
                normalized,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            // Reject non-seekable source streams.
            if (!stream.CanSeek)
            {
                throw new UnauthorizedAccessException("Code exploration reads only seekable regular files.");
            }

            // Enforce the source byte limit after opening the stream.
            if (stream.Length > effectiveMaximumBytes)
            {
                throw new InvalidOperationException($"The source file exceeds the {effectiveMaximumBytes}-byte code exploration read limit.");
            }

            // Decode bounded bytes and retain their digest and file stamp.
            var bytes = await ReadBoundedBytesAsync(stream, effectiveMaximumBytes, cancellationToken);
            var text = await DecodeSourceTextAsync(bytes, cancellationToken);
            return new CodeExploreSourceText(normalized, text, ComputeSha256(bytes))
            {
                FileStamp = (info.Length, info.LastWriteTimeUtc),
            };
        }

        public bool IsCaptureCurrent(CodeExploreSourceText capture)
        {
            // Compare current file metadata with the captured stamp.
            try
            {
                var info = new FileInfo(ToolPathRules.NormalizeAndValidate(capture.Path, _context));
                return IsExistingRegularFile(info) && capture.FileStamp == (info.Length, info.LastWriteTimeUtc);
            }

            // Treat inaccessible files as stale captures.
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or System.Security.SecurityException or ToolArgumentValidationException)
            {
                return false;
            }
        }

        public async Task<CodeExploreArtifactText> ReadArtifactTextAsync(
            string path,
            int maximumBytes,
            CancellationToken cancellationToken = default)
        {
            // Validate the artifact and retain its stamp before reading.
            var normalized = ToolPathRules.NormalizeAndValidate(path, _context);
            var effectiveMaximumBytes = Math.Min(maximumBytes, _options.MaximumCurrentSourceFileBytes);
            var mediaKind = ValidateReadableArtifactFile(normalized, effectiveMaximumBytes);
            var before = new FileInfo(normalized);
            var beforeLength = before.Length;
            var beforeLastWriteTimeUtc = before.LastWriteTimeUtc;
            await using var stream = new FileStream(
                normalized,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            // Reject non-seekable artifact streams.
            if (!stream.CanSeek)
            {
                throw new UnauthorizedAccessException("Code exploration reads only seekable regular artifact files.");
            }

            // Enforce the artifact byte limit after opening the stream.
            if (stream.Length > effectiveMaximumBytes)
            {
                throw new InvalidOperationException($"The associated artifact exceeds the {effectiveMaximumBytes}-byte code exploration read limit.");
            }

            // Verify capture stability before decoding and exposing associated artifact content.
            var bytes = await ReadBoundedBytesAsync(stream, effectiveMaximumBytes, cancellationToken);
            var after = new FileInfo(normalized);

            // Reject artifact content that changed during capture.
            if (beforeLength != after.Length || beforeLastWriteTimeUtc != after.LastWriteTimeUtc)
            {
                throw new InvalidOperationException("The associated artifact changed while it was being read; content was omitted as stale.");
            }

            // Decode only stable bytes and reject binary-shaped text.
            var text = await DecodeSourceTextAsync(bytes, cancellationToken);
            ValidateTextualArtifactShape(text);
            return new CodeExploreArtifactText(normalized, text, ComputeSha256(bytes), mediaKind, beforeLength);
        }

        public async Task<CodeExploreArtifactFileSearchResult> FindArtifactFilesByNameAsync(
            string directoryPath,
            string fileName,
            int maximumMatches,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

            // Skip unsafe names and requests with no match allowance.
            if (maximumMatches <= 0 || !IsSafeExactArtifactFileName(fileName))
            {
                return new CodeExploreArtifactFileSearchResult([], 0, maximumMatches <= 0);
            }

            var directory = ToolPathRules.NormalizeAndValidate(directoryPath, _context);

            // Search only existing directories allowed by artifact policy.
            if (!Directory.Exists(directory) || !IsArtifactSearchDirectory(directory))
            {
                return new CodeExploreArtifactFileSearchResult([], 0, false);
            }

            return await FindArtifactFilesByNameFromGitInventoryAsync(
                directory,
                fileName,
                maximumMatches,
                cancellationToken);
        }

        private static FileInfo ValidateReadableSourceFile(string normalized, int effectiveMaximumBytes)
        {
            var info = new FileInfo(normalized);

            // Reject missing source files before opening them.
            if (!info.Exists)
            {
                throw new FileNotFoundException("The requested source file does not exist.", normalized);
            }

            // Reject directories, reparse points, and device files.
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                throw new UnauthorizedAccessException("Code exploration reads only regular non-reparse files.");
            }

            // Reject source files above the read limit.
            if (info.Length > effectiveMaximumBytes)
            {
                throw new InvalidOperationException($"The source file exceeds the {effectiveMaximumBytes}-byte code exploration read limit.");
            }

            return info;
        }

        private CodeExploreArtifactMediaKind ValidateReadableArtifactFile(string normalized, int effectiveMaximumBytes)
        {
            var info = new FileInfo(normalized);

            // Reject missing artifacts before opening them.
            if (!info.Exists)
            {
                throw new FileNotFoundException("The requested associated artifact does not exist.", normalized);
            }

            // Reject special files and reparse points.
            if (!IsExistingRegularFile(info))
            {
                throw new UnauthorizedAccessException("Code exploration reads only regular non-reparse artifact files.");
            }

            // Require a permitted artifact path and supported media type.
            if (!IsArtifactPathInspectable(normalized) || !TryClassifyArtifactMedia(normalized, out var mediaKind))
            {
                throw new UnauthorizedAccessException("The associated artifact path or media type is not supported by code exploration policy.");
            }

            // Reject artifacts above the read limit.
            if (info.Length > effectiveMaximumBytes)
            {
                throw new InvalidOperationException($"The associated artifact exceeds the {effectiveMaximumBytes}-byte code exploration read limit.");
            }

            return mediaKind;
        }

        private static bool IsExistingRegularFile(FileSystemInfo info)
        {
            return info.Exists
                && (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        }

        private bool IsArtifactPathInspectable(string normalized)
        {
            return GetArtifactPathPolicyRejectionReason(normalized) is null;
        }

        private string? GetArtifactPathPolicyRejectionReason(string normalized)
        {
            var relative = Path.GetRelativePath(_context.RepositoryPath, normalized).Replace('\\', '/');

            // Reject paths outside the approved repository scope.
            if (relative.StartsWith("..", StringComparison.Ordinal)
                || ToolPathRules.IsProhibited(relative, _context.ProhibitedPaths, _context.RepositoryPath, _prohibitedPathCaseContext))
            {
                return "path is outside the approved repository scope or is prohibited by invocation policy.";
            }

            var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // Require a repository file path rather than an empty location.
            if (parts.Length == 0)
            {
                return "path does not identify a repository file.";
            }

            // Exclude generated, dependency, and build output directories.
            if (parts.Any(ArtifactExcludedDirectories.Contains))
            {
                return "path is in a Git, generated, dependency, or build-output directory.";
            }

            // Exclude paths that can contain secrets or credentials.
            if (parts.Any(IsSensitiveArtifactNameOrSegment))
            {
                return "path is excluded by secret or credential sensitivity policy.";
            }

            // Reject reserved device names on every host platform.
            if (ToolPathRules.ContainsReservedWindowsDeviceName(relative))
            {
                return "path contains a reserved Windows device name.";
            }

            return null;
        }

        private static CodeExploreArtifactPathProbe RejectedArtifactPath(string reason)
        {
            return new CodeExploreArtifactPathProbe(false, null, reason);
        }

        private bool IsArtifactSearchDirectory(string normalizedDirectory)
        {
            var info = new DirectoryInfo(normalizedDirectory);

            // Exclude missing directories and reparse points from searches.
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            var relative = Path.GetRelativePath(_context.RepositoryPath, normalizedDirectory).Replace('\\', '/');

            // Exclude directories outside the approved repository scope.
            if (relative.StartsWith("..", StringComparison.Ordinal)
                || ToolPathRules.IsProhibited(relative, _context.ProhibitedPaths, _context.RepositoryPath, _prohibitedPathCaseContext))
            {
                return false;
            }

            return relative.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .All(part => !ArtifactExcludedDirectories.Contains(part)
                    && !IsSensitiveArtifactNameOrSegment(part));
        }

        private static bool IsSensitiveArtifactNameOrSegment(string value)
        {
            return SensitiveArtifactNames.Contains(value)
                || value.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || value.Contains("credential", StringComparison.OrdinalIgnoreCase)
                || value.Contains("token", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSafeExactArtifactFileName(string fileName)
        {
            return !string.IsNullOrWhiteSpace(fileName)
                && fileName.Length <= 255
                && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && !fileName.Contains('/')
                && !fileName.Contains('\\')
                && !SensitiveArtifactNames.Contains(fileName)
                && !IsSensitiveArtifactNameOrSegment(fileName)
                && TryClassifyArtifactMedia(fileName, out _);
        }

        private async Task<CodeExploreArtifactFileSearchResult> FindArtifactFilesByNameFromGitInventoryAsync(
            string directory,
            string fileName,
            int maximumMatches,
            CancellationToken cancellationToken)
        {
            // Select exact filename matches from the shared Git inventory.
            var inventory = await GetArtifactDirectoryInventoryFromGitAsync(directory, cancellationToken);
            var sortedMatches = inventory.Files
                .Where(match => string.Equals(Path.GetFileName(match.Path), fileName, HostPathComparison))
                .OrderBy(match => match.Path, HostPathComparer)
                .ToArray();
            var limitedMatches = sortedMatches.Take(maximumMatches).ToArray();
            var truncated = inventory.Truncated || limitedMatches.Length < sortedMatches.Length;
            return new CodeExploreArtifactFileSearchResult(
                limitedMatches,
                inventory.InspectedEntries,
                truncated);
        }

        private async Task<CodeExploreArtifactDirectoryInventory> GetArtifactDirectoryInventoryFromGitAsync(
            string directory,
            CancellationToken cancellationToken)
        {
            var inventoryKey = Path.GetFullPath(directory);

            // Reuse a directory inventory within this invocation.
            if (_artifactInventories.TryGetValue(inventoryKey, out var cachedInventory))
            {
                return cachedInventory;
            }

            // Load and retain the inventory for later name searches.
            var inventory = await LoadArtifactDirectoryInventoryFromGitAsync(
                directory,
                cancellationToken);
            _artifactInventories[inventoryKey] = inventory;
            return inventory;
        }

        private async Task<CodeExploreArtifactDirectoryInventory> LoadArtifactDirectoryInventoryFromGitAsync(
            string directory,
            CancellationToken cancellationToken)
        {
            // Report incomplete search when Git execution is unavailable.
            if (_processManager is null)
            {
                return new CodeExploreArtifactDirectoryInventory([], 0, true);
            }

            var relativeDirectory = Path.GetRelativePath(_context.RepositoryPath, directory).Replace('\\', '/');

            // Use a literal repository-root pathspec for the root directory.
            if (relativeDirectory.Length == 0 || relativeDirectory == ".")
            {
                relativeDirectory = ".";
            }

            ProcessExecutionResult result;

            // Read a bounded Git inventory without prompts or filesystem monitors.
            try
            {
                result = await _processManager.RunAsync(
                    new ProcessExecutionRequest
                    {
                        ToolInvocationId = _executionContext.ToolInvocationId,
                        RunId = _executionContext.RunId,
                        FileName = "git",
                        Arguments =
                        [
                            "--no-pager",
                            "--literal-pathspecs",
                            "-c",
                            "color.ui=false",
                            "-c",
                            "core.pager=cat",
                            "-c",
                            "core.quotepath=false",
                            "-c",
                            "core.fsmonitor=false",
                            "ls-files",
                            "--cached",
                            "--others",
                            "--exclude-standard",
                            "-z",
                            "--",
                            relativeDirectory,
                        ],
                        WorkingDirectory = _context.RepositoryPath,
                        Timeout = _options.GitInventoryTimeoutMilliseconds == 0
                            ? Timeout.InfiniteTimeSpan
                            : TimeSpan.FromMilliseconds(_options.GitInventoryTimeoutMilliseconds),
                        MaximumOutputCharacters = _options.MaximumGitInventoryOutputCharacters,
                        StandardOutputFormat = ProcessStandardOutputFormat.NullDelimitedJsonArray,
                        EnvironmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["GIT_OPTIONAL_LOCKS"] = "0",
                            ["GIT_TERMINAL_PROMPT"] = "0",
                            ["GIT_CONFIG_NOSYSTEM"] = "1",
                        },
                        Origin = ProcessRequestOrigin.Host,
                    },
                    cancellationToken);
            }

            // Report incomplete search when Git is not installed.
            catch (FileNotFoundException)
            {
                return new CodeExploreArtifactDirectoryInventory([], 0, true);
            }

            // Report incomplete search when the Git executable cannot be found.
            catch (Win32Exception exception) when (exception.NativeErrorCode is 2 or 3)
            {
                return new CodeExploreArtifactDirectoryInventory([], 0, true);
            }

            // Do not treat failed or timed-out inventory output as complete.
            if (result.TimedOut || result.ExitCode != 0)
            {
                return new CodeExploreArtifactDirectoryInventory([], 0, true);
            }

            string[] relativePaths;

            // Parse the host-encoded null-delimited Git path list.
            try
            {
                relativePaths = JsonSerializer.Deserialize<string[]>(result.StandardOutput) ?? [];
            }

            // Report incomplete search when inventory output cannot be parsed.
            catch (JsonException)
            {
                return new CodeExploreArtifactDirectoryInventory([], 0, true);
            }

            // Track inspected entries and collect permitted text artifacts.
            var inspected = 0;
            var files = new List<CodeExploreArtifactFileMatch>();

            // Apply policy and enumeration limits to each inventory entry.
            foreach (var relativePath in relativePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Ignore empty inventory entries.
                if (relativePath.Length == 0)
                {
                    continue;
                }

                inspected++;

                // Stop and mark partial coverage at the enumeration limit.
                if (inspected > _options.MaximumArtifactEnumerationEntries)
                {
                    var cappedFiles = files
                        .OrderBy(match => match.Path, HostPathComparer)
                        .ToArray();
                    return new CodeExploreArtifactDirectoryInventory(cappedFiles, inspected, true);
                }

                // Ignore paths with control characters.
                if (relativePath.Any(char.IsControl))
                {
                    continue;
                }

                string normalizedPath;

                // Validate each inventory path through the invocation policy.
                try
                {
                    normalizedPath = ToolPathRules.NormalizeAndValidate(relativePath, _context);
                }

                // Skip paths that cannot pass policy or filesystem checks.
                catch (Exception exception) when (exception is ToolArgumentValidationException
                    or UnauthorizedAccessException
                    or IOException)
                {
                    continue;
                }

                // Keep only inspectable artifacts with supported text media.
                if (!IsSupportedTextArtifactPath(normalizedPath)
                    || !TryClassifyArtifactMedia(normalizedPath, out var mediaKind))
                {
                    continue;
                }

                files.Add(new CodeExploreArtifactFileMatch(normalizedPath, mediaKind));
            }

            // Return stable path order and retain Git output truncation state.
            var sortedFiles = files
                .OrderBy(match => match.Path, HostPathComparer)
                .ToArray();
            return new CodeExploreArtifactDirectoryInventory(
                sortedFiles,
                inspected,
                result.StandardOutputTruncated);
        }

        private sealed record CodeExploreArtifactDirectoryInventory(
            IReadOnlyList<CodeExploreArtifactFileMatch> Files,
            int InspectedEntries,
            bool Truncated);

        private static StringComparison HostPathComparison
            => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static StringComparer HostPathComparer
            => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static bool TryClassifyArtifactMedia(
            string path,
            out CodeExploreArtifactMediaKind mediaKind)
        {
            var fileName = Path.GetFileName(path);
            var extension = Path.GetExtension(path);

            // Recognize supported configuration formats.
            if (fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals(".globalconfig", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".config", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Configuration;
                return true;
            }

            // Distinguish JSON schemas and application settings from ordinary JSON.
            if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".jsonc", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = fileName.Contains("schema", StringComparison.OrdinalIgnoreCase)
                    ? CodeExploreArtifactMediaKind.Schema
                    : fileName.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
                        ? CodeExploreArtifactMediaKind.Configuration
                        : CodeExploreArtifactMediaKind.Json;
                return true;
            }

            // Recognize project and build metadata formats.
            if (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.ProjectMetadata;
                return true;
            }

            // Recognize XML resources and rule files.
            if (extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".resx", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".ruleset", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Xml;
                return true;
            }

            // Distinguish named prompts and templates from ordinary Markdown.
            if (extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = fileName.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                    || fileName.Contains("template", StringComparison.OrdinalIgnoreCase)
                        ? CodeExploreArtifactMediaKind.Prompt
                        : CodeExploreArtifactMediaKind.Markdown;
                return true;
            }

            // Recognize explicit prompt and template formats.
            if (extension.Equals(".prompt", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".prompty", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".tmpl", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".template", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".liquid", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".scriban", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".mustache", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".handlebars", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Prompt;
                return true;
            }

            // Recognize schema and GraphQL formats.
            if (extension.Equals(".schema", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".graphql", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".gql", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Schema;
                return true;
            }

            // Recognize plain text and HTTP request files.
            if (extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".http", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".rest", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Text;
                return true;
            }

            mediaKind = CodeExploreArtifactMediaKind.Text;
            return false;
        }

        private static async Task<byte[]> ReadBoundedBytesAsync(
            Stream stream,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            // Allocate bounded buffers for the sequential read.
            var buffer = new byte[8192];
            await using var output = new MemoryStream(Math.Min(maximumBytes, buffer.Length));

            // Read chunks until the stream ends or exceeds the byte limit.
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);

                // Return captured bytes when the stream ends.
                if (read == 0)
                {
                    return output.ToArray();
                }

                // Reject a chunk that would exceed the read allowance.
                if (output.Length + read > maximumBytes)
                {
                    throw new InvalidOperationException($"The file exceeds the {maximumBytes}-byte code exploration read limit.");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }

        private static Task<string> DecodeSourceTextAsync(
            byte[] bytes,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var encoding = DetectStrictTextEncoding(bytes, out var offset);
            var text = encoding.GetString(bytes, offset, bytes.Length - offset);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(text);
        }

        private static Encoding DetectStrictTextEncoding(byte[] bytes, out int offset)
        {
            offset = 0;

            // Detect little-endian UTF-32 before its UTF-16 prefix.
            if (bytes.Length >= 4
                && bytes[0] == 0xFF
                && bytes[1] == 0xFE
                && bytes[2] == 0x00
                && bytes[3] == 0x00)
            {
                offset = 4;
                return new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
            }

            // Detect the big-endian UTF-32 byte-order mark.
            if (bytes.Length >= 4
                && bytes[0] == 0x00
                && bytes[1] == 0x00
                && bytes[2] == 0xFE
                && bytes[3] == 0xFF)
            {
                offset = 4;
                return new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);
            }

            // Detect the UTF-8 byte-order mark.
            if (bytes.Length >= 3
                && bytes[0] == 0xEF
                && bytes[1] == 0xBB
                && bytes[2] == 0xBF)
            {
                offset = 3;
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
            }

            // Detect the big-endian UTF-16 byte-order mark.
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                offset = 2;
                return new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            }

            // Detect the little-endian UTF-16 byte-order mark.
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                offset = 2;
                return new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            }

            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        }

        private static void ValidateTextualArtifactShape(string text)
        {
            // Reject binary control data in decoded artifact content.
            foreach (var character in text)
            {
                // Permit ordinary text whitespace characters.
                if (character is '\t' or '\n' or '\r' or '\f')
                {
                    continue;
                }

                // Reject other control characters as binary-shaped data.
                if (char.IsControl(character))
                {
                    throw new InvalidOperationException("The associated artifact decoded as UTF-8 but contains binary-shaped control data.");
                }
            }
        }

        private static string ComputeSha256(byte[] bytes)
        {
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}

/// <summary>Derives the shared selected-model ceiling for structured and Markdown code-explore results.</summary>
internal static class CodeExploreModelBudget
{
    /// <summary>Combines actual model capacity with an optional application result cap.</summary>
    internal static int? GetMaximumResultBytes(ToolInvocationContext context, int configuredMaximumBytes = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(context);
        var configured = configuredMaximumBytes > 0 ? configuredMaximumBytes : int.MaxValue;
        return context.ModelEffectiveInputBudgetTokens is { } effectiveInputTokens && effectiveInputTokens > 0
            ? (int)Math.Min(configured, Math.Min(int.MaxValue, (long)effectiveInputTokens * 3))
            : configured == int.MaxValue ? null : configured;
    }
}

/// <summary>Creates and parses host-owned code_explore continuation cursors carried through the minimal query schema.</summary>
internal sealed class CodeExploreContinuationCursor
{
    /// <summary>Prefix that marks a pasteable code_explore continuation query cursor.</summary>
    internal const string Prefix = "code_explore:continue:";

    private const byte FormatVersion = 1;
    private const int ChecksumBytes = 8;
    private static readonly Encoding CursorEncoding = new UTF8Encoding(false, true);

    private readonly CodeExploreOptions _options;

    private CodeExploreContinuationCursor(CodeExploreOptions? options)
    {
        _options = (options ?? new CodeExploreOptions()).Resolve();
    }

    /// <summary>Creates a replay cursor for an omitted or partial C# source continuation.</summary>
    internal static string? CreateSource(CodeExploreContinuationTarget target, CodeExploreOptions? options = null)
    {
        return new CodeExploreContinuationCursor(options).CreateSourceCore(target);
    }

    /// <summary>Creates a replay cursor for a compact blast-radius continuation.</summary>
    internal static string? CreateImpact(CodeExploreContinuationTarget target, CodeExploreOptions? options = null)
    {
        return new CodeExploreContinuationCursor(options).CreateImpactCore(target);
    }

    /// <summary>Creates a replay cursor for an omitted or partial associated-artifact continuation.</summary>
    internal static string? CreateArtifact(
        CodeExploreArtifactContinuationTarget target,
        CodeExploreAssociatedArtifact? artifact,
        string? query,
        CodeExploreOptions? options = null)
    {
        return new CodeExploreContinuationCursor(options).CreateArtifactCore(target, artifact, query);
    }

    /// <summary>Attempts to convert a query-carried continuation cursor back into a host-owned code_explore request.</summary>
    internal static bool TryCreateRequest(
        string query,
        CodeExploreLimits limits,
        int maximumFiles,
        out CodeExploreRequest? request,
        CodeExploreOptions? options = null)
    {
        return new CodeExploreContinuationCursor(options).TryCreateRequestCore(query, limits, maximumFiles, out request);
    }

    private string? CreateSourceCore(CodeExploreContinuationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        // Preserve source replay identity in the cursor payload.
        return Create(new CursorPayload
        {
            Type = CursorType.Source,
            Kind = target.Kind,
            Anchor = string.Equals(target.Anchor, target.FilePath, StringComparison.Ordinal) ? null : target.Anchor,
            Path = target.FilePath,
            StartLine = target.StartLine,
            EndLine = target.EndLine,
            StartAtLine = target.StartAtLine,
            SelectionMode = target.SelectionMode,
            ExpectedFileSha256 = target.ExpectedFileSha256,
            WorkspaceGeneration = target.WorkspaceGeneration,
        });
    }

    private string? CreateImpactCore(CodeExploreContinuationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        // Preserve impact replay identity in the cursor payload.
        return Create(new CursorPayload
        {
            Type = CursorType.Impact,
            Kind = target.Kind,
            Anchor = string.Equals(target.Anchor, target.FilePath, StringComparison.Ordinal) ? null : target.Anchor,
            Path = target.FilePath,
            StartLine = target.StartLine,
            EndLine = target.EndLine,
            StartAtLine = target.StartAtLine,
            SelectionMode = target.SelectionMode,
            ExpectedFileSha256 = target.ExpectedFileSha256,
            WorkspaceGeneration = target.WorkspaceGeneration,
        });
    }

    private string? CreateArtifactCore(CodeExploreArtifactContinuationTarget target, CodeExploreAssociatedArtifact? artifact, string? query)
    {
        ArgumentNullException.ThrowIfNull(target);

        // Retain artifact origin and use an embedded query only when needed.
        var originSymbolId = target.OriginSymbolId ?? artifact?.OriginSymbolId;
        var originPath = target.OriginFilePath ?? artifact?.OriginFilePath;
        var payload = new CursorPayload
        {
            Type = CursorType.Artifact,
            Path = target.FilePath,
            StartLine = target.StartLine,
            EndLine = target.EndLine,
            ExpectedFileSha256 = target.ExpectedFileSha256,
            WorkspaceGeneration = target.WorkspaceGeneration,
            Query = string.IsNullOrWhiteSpace(originSymbolId) && string.IsNullOrWhiteSpace(originPath)
                ? BoundEmbeddedQuery(query)
                : null,
            OriginSymbolId = originSymbolId,
            OriginPath = originPath,
            OriginStartLine = target.OriginRange?.StartLine ?? artifact?.OriginRange.StartLine,
            OriginEndLine = target.OriginRange?.EndLine ?? artifact?.OriginRange.EndLine,
        };
        return Create(payload) ?? Create(payload with { Query = null });
    }

    private bool TryCreateRequestCore(string query, CodeExploreLimits limits, int maximumFiles, out CodeExploreRequest? request)
    {
        ArgumentNullException.ThrowIfNull(limits);
        request = null;

        // Reject queries without a valid bounded cursor payload.
        if (!TryReadPayload(query, out var payload))
        {
            return false;
        }

        var boundedLimits = limits with { MaximumFiles = maximumFiles };

        // Restore artifact replay with its origin and source fences.
        if (payload.Type == CursorType.Artifact)
        {
            return TryCreateArtifactRequest(payload, boundedLimits, out request);
        }

        // Restore impact replay with the requested relationship mode.
        if (payload.Type == CursorType.Impact)
        {
            return TryCreateSourceOrImpactRequest(payload, boundedLimits, CodeExploreMode.Impact, out request);
        }

        // Restore source replay and preserve exact-range behavior.
        if (payload.Type == CursorType.Source)
        {
            // Reject source payloads that cannot form a valid request.
            if (!TryCreateSourceOrImpactRequest(payload, boundedLimits, CodeExploreMode.Auto, out request) || request is null)
            {
                return false;
            }

            // Disable expansion and artifact discovery for exact source replay.
            if (request.PathAnchors is [{ SelectionMode: CodeExplorePathSelectionMode.ExactLineRange }])
            {
                request = request with
                {
                    IsSourceContinuation = true,
                    UseAdaptiveDefaults = false,
                    AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Disabled,
                };
            }

            return true;
        }

        return false;
    }

    private static bool TryCreateArtifactRequest(
        CursorPayload payload,
        CodeExploreLimits limits,
        out CodeExploreRequest? request)
    {
        request = null;

        // Require a file path for artifact replay.
        if (string.IsNullOrWhiteSpace(payload.Path))
        {
            return false;
        }

        // Restore the query, origin anchors, and exact artifact range.
        var query = FirstNonWhiteSpace(
            payload.Query,
            payload.OriginSymbolId,
            payload.OriginPath,
            payload.Path);
        var pathAnchors = CreateArtifactOriginAnchors(payload);
        request = new CodeExploreRequest
        {
            Query = query,
            Mode = CodeExploreMode.Auto,
            AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Enabled,
            SymbolIds = string.IsNullOrWhiteSpace(payload.OriginSymbolId)
                ? []
                : [payload.OriginSymbolId],
            PathAnchors = pathAnchors,
            AssociatedArtifactPathAnchors =
            [
                new CodeExploreArtifactPathAnchor
                {
                    Path = payload.Path,
                    Line = payload.StartLine,
                    EndLine = payload.EndLine,
                    ExpectedFileSha256 = payload.ExpectedFileSha256,
                    ExpectedWorkspaceGeneration = payload.WorkspaceGeneration,
                },
            ],
            Limits = limits,
        };
        return true;
    }

    private static IReadOnlyList<CodeExplorePathAnchor> CreateArtifactOriginAnchors(
        CursorPayload payload)
    {
        // Prefer a symbol origin and skip unavailable origin paths.
        if (!string.IsNullOrWhiteSpace(payload.OriginSymbolId)
            || string.IsNullOrWhiteSpace(payload.OriginPath))
        {
            return [];
        }

        // Select the narrowest source range supported by the origin metadata.
        var selectionMode = payload.OriginStartLine is null
            ? CodeExplorePathSelectionMode.WholeFile
            : payload.OriginEndLine is null
                ? CodeExplorePathSelectionMode.ContainingDeclaration
                : CodeExplorePathSelectionMode.ExactLineRange;
        return
        [
            new CodeExplorePathAnchor
            {
                Path = payload.OriginPath,
                Line = payload.OriginStartLine,
                EndLine = payload.OriginEndLine,
                SelectionMode = selectionMode,
                ExpectedWorkspaceGeneration = payload.WorkspaceGeneration,
            },
        ];
    }

    private static bool TryCreateSourceOrImpactRequest(
        CursorPayload payload,
        CodeExploreLimits limits,
        CodeExploreMode mode,
        out CodeExploreRequest? request)
    {
        request = null;

        // Require an anchor kind before restoring a source or impact request.
        if (payload.Kind is not { } kind)
        {
            return false;
        }

        var anchor = FirstNonWhiteSpace(payload.Anchor, payload.Path);

        // Reject payloads without a usable anchor or path.
        if (string.IsNullOrWhiteSpace(anchor))
        {
            return false;
        }

        // Restore path replay with its range, digest, and generation.
        if (kind == CodeExploreAnchorKind.Path || !string.IsNullOrWhiteSpace(payload.Path))
        {
            var path = FirstNonWhiteSpace(payload.Path, anchor);
            var selectionMode = payload.SelectionMode ?? CodeExplorePathSelectionMode.Auto;
            request = new CodeExploreRequest
            {
                Query = path,
                Mode = mode,
                PathAnchors =
                [
                    new CodeExplorePathAnchor
                    {
                        Path = path,
                        Line = payload.StartLine,
                        EndLine = payload.EndLine,
                        StartAtLine = payload.StartAtLine,
                        SelectionMode = selectionMode,
                        ExpectedFileSha256 = payload.ExpectedFileSha256,
                        ExpectedWorkspaceGeneration = payload.WorkspaceGeneration,
                    },
                ],
                Limits = limits,
            };
            return true;
        }

        // Restore exact semantic identity when the anchor is a symbol ID.
        if (kind == CodeExploreAnchorKind.SymbolId)
        {
            request = new CodeExploreRequest
            {
                Query = anchor,
                Mode = mode,
                SymbolIds = [anchor],
                Limits = limits,
            };
            return true;
        }

        // Use a named symbol anchor for the remaining anchor kinds.
        request = new CodeExploreRequest
        {
            Query = anchor,
            Mode = mode,
            ExactSymbolAnchors = [anchor],
            Limits = limits,
        };
        return true;
    }

    private string? Create(CursorPayload payload)
    {
        var bytes = Serialize(payload);

        // Reject payloads above the configured byte limit.
        if (bytes is null || bytes.Length > _options.MaximumCursorPayloadBytes)
        {
            return null;
        }

        // Encode the cursor within the cursor and query limits.
        var cursor = Prefix + Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return cursor.Length <= Math.Min(_options.MaximumCursorCharacters, _options.MaximumQueryCharacters) ? cursor : null;
    }

    private bool TryReadPayload(string query, out CursorPayload payload)
    {
        payload = new CursorPayload();
        var token = FindCursorToken(query);

        // Reject missing, oversized, or invalid cursor encodings.
        if (token is null
            || (long)token.Length + Prefix.Length > _options.MaximumCursorCharacters
            || query.Length > _options.MaximumQueryCharacters
            || !TryDecodeBase64Url(token, out var bytes))
        {
            return false;
        }

        return TryDeserialize(bytes, out payload);
    }

    private static string? FindCursorToken(string query)
    {
        var start = query.IndexOf(Prefix, StringComparison.Ordinal);

        // Stop when the query has no continuation prefix.
        if (start < 0)
        {
            return null;
        }

        var tokenStart = start + Prefix.Length;
        var tokenEnd = tokenStart;

        // Read only URL-safe base64 characters after the prefix.
        while (tokenEnd < query.Length && IsBase64UrlCharacter(query[tokenEnd]))
        {
            tokenEnd++;
        }

        return tokenEnd == tokenStart ? null : query[tokenStart..tokenEnd];
    }

    private bool TryDecodeBase64Url(string token, out byte[] bytes)
    {
        bytes = [];
        var base64 = token.Replace('-', '+').Replace('_', '/');

        // Restore valid base64 padding for URL-safe cursor text.
        base64 = (base64.Length % 4) switch
        {
            0 => base64,
            2 => base64 + "==",
            3 => base64 + "=",
            _ => string.Empty,
        };

        // Reject invalid base64 lengths.
        if (base64.Length == 0)
        {
            return false;
        }

        // Decode the cursor within the payload byte limit.
        try
        {
            bytes = Convert.FromBase64String(base64);
            return bytes.Length <= _options.MaximumCursorPayloadBytes;
        }

        // Treat malformed base64 as an invalid cursor.
        catch (FormatException)
        {
            return false;
        }
    }

    private static string FirstNonWhiteSpace(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
    }

    private string? BoundEmbeddedQuery(string? query)
    {
        // Omit empty embedded queries.
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        // Preserve embedded queries that fit.
        if (query.Length <= _options.MaximumEmbeddedQueryCharacters)
        {
            return query;
        }

        var length = _options.MaximumEmbeddedQueryCharacters;

        // Avoid splitting a surrogate pair at the query limit.
        if (char.IsHighSurrogate(query[length - 1])
            && length < query.Length
            && char.IsLowSurrogate(query[length]))
        {
            length--;
        }

        return query[..length];
    }

    private static bool IsBase64UrlCharacter(char character)
    {
        return char.IsAsciiLetterOrDigit(character) || character is '-' or '_';
    }

    private static byte[]? Serialize(CursorPayload payload)
    {
        // Write the versioned cursor layout and checksum.
        try
        {
            using var content = new MemoryStream();
            using (var writer = new BinaryWriter(content, CursorEncoding, leaveOpen: true))
            {
                // Write the header and optional source replay fields.
                var fields = GetFields(payload);
                writer.Write(FormatVersion);
                writer.Write((byte)payload.Type);
                writer.Write((ushort)fields);
                WriteOptional(writer, fields, CursorFields.Kind, payload.Kind, static (output, value) => output.Write((byte)value));
                WriteOptional(writer, fields, CursorFields.Anchor, payload.Anchor, WriteString);
                WriteOptional(writer, fields, CursorFields.Path, payload.Path, WriteString);
                WriteOptional(writer, fields, CursorFields.StartLine, payload.StartLine, static (output, value) => output.Write(value));
                WriteOptional(writer, fields, CursorFields.EndLine, payload.EndLine, static (output, value) => output.Write(value));
                WriteOptional(writer, fields, CursorFields.SelectionMode, payload.SelectionMode, static (output, value) => output.Write((byte)value));

                // Store the file digest as fixed-width bytes.
                if (fields.HasFlag(CursorFields.ExpectedFileSha256))
                {
                    var digest = Convert.FromHexString(payload.ExpectedFileSha256 ?? string.Empty);

                    // Reject invalid digest byte lengths.
                    if (digest.Length != SHA256.HashSizeInBytes)
                    {
                        return null;
                    }

                    writer.Write(digest);
                }

                // Write generation, query, and artifact-origin fields.
                WriteOptional(writer, fields, CursorFields.WorkspaceGeneration, payload.WorkspaceGeneration, static (output, value) => output.Write(value));
                WriteOptional(writer, fields, CursorFields.Query, payload.Query, WriteString);
                WriteOptional(writer, fields, CursorFields.OriginSymbolId, payload.OriginSymbolId, WriteString);
                WriteOptional(writer, fields, CursorFields.OriginPath, payload.OriginPath, WriteString);
                WriteOptional(writer, fields, CursorFields.OriginStartLine, payload.OriginStartLine, static (output, value) => output.Write(value));
                WriteOptional(writer, fields, CursorFields.OriginEndLine, payload.OriginEndLine, static (output, value) => output.Write(value));
            }

            // Append the checksum to the complete serialized content.
            var contentBytes = content.ToArray();
            var checksum = SHA256.HashData(contentBytes);
            var result = new byte[contentBytes.Length + ChecksumBytes];
            contentBytes.CopyTo(result, 0);
            checksum.AsSpan(0, ChecksumBytes).CopyTo(result.AsSpan(contentBytes.Length));
            return result;
        }

        // Omit cursors whose fields cannot be encoded.
        catch (Exception exception) when (exception is FormatException
            or InvalidDataException
            or EncoderFallbackException)
        {
            return null;
        }
    }

    private static bool TryDeserialize(byte[] bytes, out CursorPayload payload)
    {
        payload = new CursorPayload();

        // Require content bytes in addition to the checksum.
        if (bytes.Length <= ChecksumBytes)
        {
            return false;
        }

        // Compute the checksum over the cursor content.
        var content = bytes.AsSpan(0, bytes.Length - ChecksumBytes);
        var expectedChecksum = SHA256.HashData(content);

        // Reject corrupted content before parsing its fields.
        if (!CryptographicOperations.FixedTimeEquals(
                expectedChecksum.AsSpan(0, ChecksumBytes),
                bytes.AsSpan(content.Length, ChecksumBytes)))
        {
            return false;
        }

        // Parse the versioned field layout only after the complete cursor checksum matches.
        try
        {
            using var stream = new MemoryStream(bytes, 0, content.Length, writable: false);
            using var reader = new BinaryReader(stream, CursorEncoding, leaveOpen: true);

            // Reject unsupported cursor format versions.
            if (reader.ReadByte() != FormatVersion)
            {
                return false;
            }

            var type = (CursorType)reader.ReadByte();
            var fields = (CursorFields)reader.ReadUInt16();

            // Reject unknown cursor types and field flags.
            if (!Enum.IsDefined(type) || (fields & ~CursorFields.All) != 0)
            {
                return false;
            }

            // Read optional replay fields in wire order.
            var kind = ReadOptional(reader, fields, CursorFields.Kind, static input => (CodeExploreAnchorKind)input.ReadByte());
            var anchor = ReadOptional(reader, fields, CursorFields.Anchor, ReadString);
            var path = ReadOptional(reader, fields, CursorFields.Path, ReadString);
            var startLine = ReadOptional(reader, fields, CursorFields.StartLine, static input => input.ReadInt32());
            var endLine = ReadOptional(reader, fields, CursorFields.EndLine, static input => input.ReadInt32());
            var selectionMode = ReadOptional(reader, fields, CursorFields.SelectionMode, static input => (CodeExplorePathSelectionMode)input.ReadByte());
            var expectedFileSha256 = fields.HasFlag(CursorFields.ExpectedFileSha256)
                ? ReadDigest(reader)
                : null;
            var workspaceGeneration = ReadOptional(reader, fields, CursorFields.WorkspaceGeneration, static input => input.ReadInt64());
            var query = ReadOptional(reader, fields, CursorFields.Query, ReadString);
            var originSymbolId = ReadOptional(reader, fields, CursorFields.OriginSymbolId, ReadString);
            var originPath = ReadOptional(reader, fields, CursorFields.OriginPath, ReadString);
            var originStartLine = ReadOptional(reader, fields, CursorFields.OriginStartLine, static input => input.ReadInt32());
            var originEndLine = ReadOptional(reader, fields, CursorFields.OriginEndLine, static input => input.ReadInt32());

            // Require full consumption and valid anchor and selection modes.
            if (stream.Position != stream.Length
                || (kind is { } parsedKind && !Enum.IsDefined(parsedKind))
                || (selectionMode is { } parsedSelectionMode && !Enum.IsDefined(parsedSelectionMode)))
            {
                return false;
            }

            // Publish the payload after all layout checks pass.
            payload = new CursorPayload
            {
                Type = type,
                Kind = kind,
                Anchor = anchor,
                Path = path,
                StartLine = startLine,
                EndLine = endLine,
                StartAtLine = fields.HasFlag(CursorFields.StartAtLine),
                SelectionMode = selectionMode,
                ExpectedFileSha256 = expectedFileSha256,
                WorkspaceGeneration = workspaceGeneration,
                Query = query,
                OriginSymbolId = originSymbolId,
                OriginPath = originPath,
                OriginStartLine = originStartLine,
                OriginEndLine = originEndLine,
            };
            return true;
        }

        // Treat incomplete or invalid encoded fields as an invalid cursor.
        catch (Exception exception) when (exception is EndOfStreamException
            or IOException
            or DecoderFallbackException
            or ArgumentException)
        {
            return false;
        }
    }

    private static CursorFields GetFields(CursorPayload payload)
    {
        // Mark fields present in the source replay identity.
        var fields = CursorFields.None;
        fields |= payload.Kind is null ? CursorFields.None : CursorFields.Kind;
        fields |= payload.Anchor is null ? CursorFields.None : CursorFields.Anchor;
        fields |= payload.Path is null ? CursorFields.None : CursorFields.Path;
        fields |= payload.StartLine is null ? CursorFields.None : CursorFields.StartLine;
        fields |= payload.EndLine is null ? CursorFields.None : CursorFields.EndLine;
        fields |= payload.StartAtLine ? CursorFields.StartAtLine : CursorFields.None;
        fields |= payload.SelectionMode is null ? CursorFields.None : CursorFields.SelectionMode;
        fields |= payload.ExpectedFileSha256 is null ? CursorFields.None : CursorFields.ExpectedFileSha256;
        fields |= payload.WorkspaceGeneration is null ? CursorFields.None : CursorFields.WorkspaceGeneration;

        // Mark optional query and artifact-origin metadata.
        fields |= payload.Query is null ? CursorFields.None : CursorFields.Query;
        fields |= payload.OriginSymbolId is null ? CursorFields.None : CursorFields.OriginSymbolId;
        fields |= payload.OriginPath is null ? CursorFields.None : CursorFields.OriginPath;
        fields |= payload.OriginStartLine is null ? CursorFields.None : CursorFields.OriginStartLine;
        fields |= payload.OriginEndLine is null ? CursorFields.None : CursorFields.OriginEndLine;
        return fields;
    }

    private static void WriteOptional<T>(
        BinaryWriter writer,
        CursorFields fields,
        CursorFields field,
        T? value,
        Action<BinaryWriter, T> write)
        where T : struct
    {
        // Write values only when their field flag and value are present.
        if (fields.HasFlag(field) && value is { } present)
        {
            write(writer, present);
        }
    }

    private static void WriteOptional(
        BinaryWriter writer,
        CursorFields fields,
        CursorFields field,
        string? value,
        Action<BinaryWriter, string> write)
    {
        // Write text only when its field flag and value are present.
        if (fields.HasFlag(field) && value is not null)
        {
            write(writer, value);
        }
    }

    private static T? ReadOptional<T>(
        BinaryReader reader,
        CursorFields fields,
        CursorFields field,
        Func<BinaryReader, T> read)
        where T : struct
    {
        return fields.HasFlag(field) ? read(reader) : null;
    }

    private static string? ReadOptional(
        BinaryReader reader,
        CursorFields fields,
        CursorFields field,
        Func<BinaryReader, string> read)
    {
        return fields.HasFlag(field) ? read(reader) : null;
    }

    private static string ReadDigest(BinaryReader reader)
    {
        var digest = reader.ReadBytes(SHA256.HashSizeInBytes);

        // Reject a digest that ends before all expected bytes are read.
        if (digest.Length != SHA256.HashSizeInBytes)
        {
            throw new EndOfStreamException();
        }

        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var byteCount = CursorEncoding.GetByteCount(value);

        // Require the text length to fit the cursor wire format.
        if (byteCount > ushort.MaxValue)
        {
            throw new InvalidDataException("Continuation cursor text is too long.");
        }

        writer.Write((ushort)byteCount);
        writer.Write(CursorEncoding.GetBytes(value));
    }

    private static string ReadString(BinaryReader reader)
    {
        var byteCount = reader.ReadUInt16();

        // Reject text lengths beyond the remaining payload bytes.
        if (byteCount > reader.BaseStream.Length - reader.BaseStream.Position)
        {
            throw new EndOfStreamException();
        }

        return CursorEncoding.GetString(reader.ReadBytes(byteCount));
    }

    private sealed record CursorPayload
    {
        public CursorType Type { get; init; }

        public CodeExploreAnchorKind? Kind { get; init; }

        public string? Anchor { get; init; }

        public string? Path { get; init; }

        public int? StartLine { get; init; }

        public int? EndLine { get; init; }

        public bool StartAtLine { get; init; }

        public CodeExplorePathSelectionMode? SelectionMode { get; init; }

        public string? ExpectedFileSha256 { get; init; }

        public long? WorkspaceGeneration { get; init; }

        public string? Query { get; init; }

        public string? OriginSymbolId { get; init; }

        public string? OriginPath { get; init; }

        public int? OriginStartLine { get; init; }

        public int? OriginEndLine { get; init; }
    }

    private enum CursorType : byte
    {
        Source = 1,
        Impact = 2,
        Artifact = 3,
    }

    [Flags]
    private enum CursorFields : ushort
    {
        None = 0,
        Kind = 1 << 0,
        Anchor = 1 << 1,
        Path = 1 << 2,
        StartLine = 1 << 3,
        EndLine = 1 << 4,
        StartAtLine = 1 << 5,
        SelectionMode = 1 << 6,
        ExpectedFileSha256 = 1 << 7,
        WorkspaceGeneration = 1 << 8,
        Query = 1 << 9,
        OriginSymbolId = 1 << 10,
        OriginPath = 1 << 11,
        OriginStartLine = 1 << 12,
        OriginEndLine = 1 << 13,
        All = Kind | Anchor | Path | StartLine | EndLine | StartAtLine | SelectionMode
            | ExpectedFileSha256 | WorkspaceGeneration | Query | OriginSymbolId | OriginPath
            | OriginStartLine | OriginEndLine,
    }
}
