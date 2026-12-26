namespace Threadsmith.Tools;

using System.Globalization;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;

/// <summary>Decorates code_explore with configurable model-visible output formatting.</summary>
public sealed class CodeExploreOutputFormattingTool : ITool, IPostSanitizationToolOutputBoundary
{
    private readonly ITool _inner;
    private readonly CodeExploreOutputOptions _options;
    private readonly IPromptLoader _prompts;
    private readonly CodeExploreMarkdownRenderer _renderer;
    private readonly CodeExploreOptions _operationalOptions;

    /// <summary>Initializes a new instance of the <see cref="CodeExploreOutputFormattingTool" /> class.</summary>
    public CodeExploreOutputFormattingTool(
        ITool inner,
        CodeExploreOutputOptions options,
        IPromptLoader prompts,
        CodeExploreOptions? operationalOptions = null)
    {
        // Validate the wrapped tool and its rendering dependencies.
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(prompts);

        // Bind the wrapped tool and resolve shared rendering limits.
        _inner = inner;
        _options = options;
        _prompts = prompts;
        _operationalOptions = (operationalOptions ?? new CodeExploreOptions()).Resolve();
        _renderer = new CodeExploreMarkdownRenderer(prompts, _operationalOptions);
    }

    /// <inheritdoc />
    public ToolDefinition Definition => _inner.Definition with
    {
        MaximumOutputBytes = Math.Max(_operationalOptions.MaximumResultBytes, _operationalOptions.MaximumMarkdownBytes),
    };

    /// <inheritdoc />
    public object DeserializeInput(string argumentsJson)
    {
        return _inner.DeserializeInput(argumentsJson);
    }

    /// <inheritdoc />
    public string? GetActivityDetail(object input)
    {
        return _inner.GetActivityDetail(input);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetResourcePaths(object input, ToolInvocationContext context)
    {
        return _inner.GetResourcePaths(input, context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSecretReferences(object input)
    {
        return _inner.GetSecretReferences(input);
    }

    /// <inheritdoc />
    public string? GetExecutable(object input)
    {
        return _inner.GetExecutable(input);
    }

    /// <inheritdoc />
    public string? GetExecutable(object input, ToolInvocationContext context)
    {
        return _inner.GetExecutable(input, context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetNetworkHosts(object input)
    {
        return _inner.GetNetworkHosts(input);
    }

    /// <inheritdoc />
    public IReadOnlyList<ToolResourceClaim> GetSchedulingClaims(
        object input,
        ToolInvocationContext context)
    {
        return _inner.GetSchedulingClaims(input, context);
    }

    /// <inheritdoc />
    public async Task<ToolExecutionEnvelope> ExecuteAsync(
        object input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        // Execute through the wrapped tool before selecting a model projection.
        var outputFormat = _options.GetOutputFormat(context.SessionId);
        var execution = await _inner.ExecuteAsync(input, context, cancellationToken);

        // Keep the structured format when Markdown is not selected.
        if (outputFormat != CodeExploreOutputFormat.Markdown)
        {
            return execution;
        }

        // Render Markdown only for a typed exploration result.
        var query = input is CodeExploreInput codeExploreInput
            ? codeExploreInput.Query
            : null;

        // Leave other result types unchanged.
        if (execution.Value is not CodeExploreResult result)
        {
            return execution;
        }

        // Apply the model display budget without replacing structured evidence.
        var markdown = _renderer.Render(
            result,
            query,
            CodeExploreModelBudget.GetMaximumResultBytes(context.Invocation, _operationalOptions.MaximumMarkdownBytes),
            out var markdownTruncated);
        return execution with
        {
            IsTruncated = execution.IsTruncated || markdownTruncated,
            ModelResultContent = markdown,
        };
    }

    /// <inheritdoc />
    PostSanitizationToolOutput IPostSanitizationToolOutputBoundary.BoundSanitizedOutput(
        string resultJson,
        string? modelResultContent,
        ToolInvocationContext context,
        int maximumOutputBytes,
        IOutputSanitizer sanitizer)
    {
        // Measure the sanitized projections against their independent limits.
        var configuredMaximumBytes = CodeExploreModelBudget.GetMaximumResultBytes(context, _operationalOptions.MaximumResultBytes) ?? int.MaxValue;
        var maximumBytes = Math.Min(configuredMaximumBytes, maximumOutputBytes);
        var sanitizedResult = JsonSerializer.Deserialize<CodeExploreResult>(resultJson)
            ?? throw new InvalidOperationException("The sanitized code exploration result could not be deserialized.");
        var markdownMaximumBytes = _renderer.ResolveRenderedMarkdownMaximumBytes(
            sanitizedResult,
            CodeExploreModelBudget.GetMaximumResultBytes(context));
        markdownMaximumBytes = Math.Min(markdownMaximumBytes, maximumOutputBytes);
        var resultWasTruncated = Encoding.UTF8.GetByteCount(resultJson) > maximumBytes;
        var markdownWasTruncated = modelResultContent is not null
            && Encoding.UTF8.GetByteCount(modelResultContent) > markdownMaximumBytes;

        // Both continuation reasons and Markdown may introduce new prompt text during fitting.
        if (resultWasTruncated || markdownWasTruncated)
        {
            var prompts = new SanitizedCodeExplorePrompts(_prompts, sanitizer);

            // Fit structured evidence to its byte limit.
            if (resultWasTruncated)
            {
                sanitizedResult = CodeExploreTool.BoundResultToMaximumBytes(sanitizedResult, maximumBytes, prompts, _operationalOptions);
                resultJson = JsonSerializer.Serialize(sanitizedResult);
            }

            // Fit the existing Markdown projection after sanitization.
            if (modelResultContent is not null)
            {
                var renderer = new CodeExploreMarkdownRenderer(prompts, _operationalOptions);
                modelResultContent = renderer.RenderAfterSanitization(
                    sanitizedResult,
                    modelResultContent,
                    markdownMaximumBytes);
            }
        }

        return new PostSanitizationToolOutput(
            resultJson,
            modelResultContent,
            resultWasTruncated || markdownWasTruncated);
    }
}

/// <summary>Sanitizes newly introduced prompt text before fitting already-sanitized evidence.</summary>
internal sealed class SanitizedCodeExplorePrompts : IPromptLoader
{
    private readonly IPromptLoader _prompts;
    private readonly IOutputSanitizer _sanitizer;

    /// <summary>Initializes a new instance of the <see cref="SanitizedCodeExplorePrompts"/> class.</summary>
    internal SanitizedCodeExplorePrompts(IPromptLoader prompts, IOutputSanitizer sanitizer)
    {
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _sanitizer = sanitizer ?? throw new ArgumentNullException(nameof(sanitizer));
    }

    /// <inheritdoc />
    public string Get(string promptFileName) => _sanitizer.Sanitize(_prompts.Get(promptFileName));

    /// <inheritdoc />
    public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens)
    {
        // Expand tokens before redaction so adjacent literal and token text are checked together.
        return _sanitizer.Sanitize(_prompts.Render(promptFileName, tokens));
    }

    /// <summary>Checks the assembled projection for matches that span prompt boundaries.</summary>
    internal string SanitizeMarkdown(string markdown) => _sanitizer.Sanitize(markdown);
}

/// <summary>Renders a compact source-first model projection from authoritative code-explore DTOs.</summary>
internal sealed class CodeExploreMarkdownRenderer
{
    private readonly CodeExploreOptions _operationalOptions;
    private readonly string _explorationPrefix;
    private readonly string _explorationSuffix;
    private readonly IPromptLoader _prompts;

    /// <summary>Initializes a new instance of the <see cref="CodeExploreMarkdownRenderer"/> class.</summary>
    internal CodeExploreMarkdownRenderer(IPromptLoader prompts, CodeExploreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        _prompts = prompts;
        _operationalOptions = (options ?? new CodeExploreOptions()).Resolve();
        (_explorationPrefix, _explorationSuffix) = GetExplorationFrame(prompts);
    }

    /// <summary>Renders one concise source-first exploration result.</summary>
    internal string Render(
        CodeExploreResult result,
        string? query = null,
        int? maximumUtf8Bytes = null)
    {
        return Render(result, query, maximumUtf8Bytes, out _);
    }

    /// <summary>Re-renders sanitized output while preserving its sanitized exploration query.</summary>
    internal string RenderAfterSanitization(
        CodeExploreResult result,
        string sanitizedMarkdown,
        int maximumUtf8Bytes)
    {
        // Require a typed result and the sanitized Markdown projection.
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(sanitizedMarkdown);

        // Render the sanitized query through the existing projection path.
        var rendered = Render(result, ExtractExplorationQuery(sanitizedMarkdown), maximumUtf8Bytes);

        // Skip the second sanitization when no sanitizer is present.
        if (_prompts is not SanitizedCodeExplorePrompts sanitizedPrompts)
        {
            return rendered;
        }

        // The initial sanitization covered the full message, not just the individual prompt blocks.
        var checkedMarkdown = sanitizedPrompts.SanitizeMarkdown(rendered);
        return BoundMarkdownContentToUtf8Bytes(checkedMarkdown, ResolveRenderedMarkdownMaximumBytes(result, maximumUtf8Bytes));
    }

    /// <summary>Renders one concise exploration result and reports model-budget truncation.</summary>
    internal string Render(
        CodeExploreResult result,
        string? query,
        int? maximumUtf8Bytes,
        out bool wasTruncated)
    {
        // Require a result before applying the display budget.
        ArgumentNullException.ThrowIfNull(result);

        // Return the full projection when it fits the effective display ceiling.
        var maximumBytes = ResolveRenderedMarkdownMaximumBytes(result, maximumUtf8Bytes);
        var projected = result;
        var markdown = RenderUnbounded(projected, query);
        wasTruncated = Encoding.UTF8.GetByteCount(markdown) > maximumBytes;

        // Return complete content when no reduction is needed.
        if (!wasTruncated)
        {
            return markdown;
        }

        // Reserve the omission notice before reducing evidence.
        var contentMaximumBytes = GetModelBudgetContentMaximumBytes(maximumBytes);

        // Return only the notice when no content space remains.
        if (contentMaximumBytes <= 0)
        {
            return AppendModelBudgetOmission(string.Empty, maximumBytes);
        }

        // Keep requested evidence while reducing optional artifacts and secondary metadata.
        if (!RequestsArtifacts(projected) && projected.AssociatedArtifacts is { Count: > 0 })
        {
            projected = RemoveArtifactsWithContinuations(projected);
            markdown = RenderUnbounded(projected, query);
        }

        // Reduce secondary evidence when the projection is still too large.
        if (Encoding.UTF8.GetByteCount(markdown) > contentMaximumBytes)
        {
            projected = CompactSecondaryEvidenceForMarkdown(projected, contentMaximumBytes);
            markdown = RenderUnbounded(projected, query);
        }

        // Reduce source sections only after secondary evidence.
        if (Encoding.UTF8.GetByteCount(markdown) > contentMaximumBytes
            && projected.FileSections.Count > 0)
        {
            (projected, markdown) = FitSourceSections(projected, query, contentMaximumBytes);
        }

        // Keep recovery information in the final bounded projection.
        var boundedContent = Encoding.UTF8.GetByteCount(markdown) > contentMaximumBytes
            ? BoundMarkdownPreservingContinuations(projected, query, contentMaximumBytes)
            : markdown;
        return AppendModelBudgetOmission(boundedContent, maximumBytes);
    }

    /// <summary>Bounds Markdown by complete UTF-8 lines while preserving fence balance.</summary>
    internal string BoundMarkdownToUtf8Bytes(string markdown, int maximumBytes)
    {
        return BoundMarkdownToUtf8BytesCore(markdown, maximumBytes);
    }

    /// <summary>Combines configured, adaptive, and actual model display allowances.</summary>
    internal int ResolveRenderedMarkdownMaximumBytes(
        CodeExploreResult result,
        int? modelMaximumBytes)
    {
        // Combine the configured display ceiling with the adaptive tier.
        var maximumBytes = Math.Min(_operationalOptions.MaximumMarkdownBytes, result.EffectiveMaximumMarkdownBytes ?? int.MaxValue);
        var tier = _operationalOptions.AdaptiveSizingEnabled
            && result.AdaptiveBudget?.AdaptiveDefaultsApplied == true
            ? _operationalOptions.GetTier(result.AdaptiveBudget.RepositoryScale.Tier)
            : null;

        // Apply the repository tier when the display limit is bounded.
        if (tier is not null && maximumBytes != int.MaxValue)
        {
            maximumBytes = Math.Min(maximumBytes, tier.MaximumMarkdownBytes);
        }

        // Apply the model limit after configured and adaptive limits.
        return modelMaximumBytes is > 0 ? Math.Min(maximumBytes, modelMaximumBytes.Value) : maximumBytes;
    }

    private (CodeExploreResult Result, string Markdown) FitSourceSections(
        CodeExploreResult result,
        string? query,
        int maximumBytes)
    {
        // Drop empty location metadata before reducing the ranked source prefix.
        var sections = result.FileSections.OrderByDescending(section => section.Source.NumberedLines.Count > 0).ToArray();
        var separator = Environment.NewLine + Environment.NewLine;
        var separatorBytes = Encoding.UTF8.GetByteCount(separator);

        // Try progressively smaller source prefixes with recovery details.
        for (var retainedCount = sections.Length; retainedCount >= 1; retainedCount--)
        {
            // Measure this source prefix without its continuation footer.
            var candidate = retainedCount == sections.Length
                ? result
                : ProjectSourceSectionPrefix(result, sections, retainedCount);
            var body = RenderUnbounded(RemoveContinuationTargets(candidate), query).TrimEnd();
            var remaining = maximumBytes - Encoding.UTF8.GetByteCount(body);

            // Reject prefixes that leave no space for recovery.
            if (remaining < 0)
            {
                continue;
            }

            // Shorten the follow-up list before dropping useful source. Keep a detailed retry if one is needed.
            var footer = CreateBoundedContinuationMarkdown(candidate, query, remaining - separatorBytes, requireDetails: true);

            // Keep the first prefix that fits with its recovery footer.
            if (footer is not null)
            {
                return (candidate, CombineMarkdownBodyAndContinuations(body, footer, separator));
            }
        }

        // No complete section fits with recovery. Leave the final requested-evidence fallback intact.
        var withoutSource = ProjectSourceSectionPrefix(result, sections, 0);
        return (withoutSource, RenderUnbounded(withoutSource, query));
    }

    private CodeExploreResult ProjectSourceSectionPrefix(
        CodeExploreResult result,
        IReadOnlyList<CodeExploreFileSection> sections,
        int retainedCount)
    {
        // Keep the selected prefix in its existing order.
        var retained = sections.Take(retainedCount).ToArray();

        // Reuse structured final-fit recovery; visible source and existing exact replay remain disjoint.
        var continuations = CodeExploreTool.AddTrimmedSectionContinuations(
            result,
            retained,
            sections.Skip(retainedCount).ToArray(),
            RenderPrompt(PromptFileNames.ToolCodeExploreMarkdownSourceOmissionReason));

        // Update visible sections and coverage with their replay targets.
        return result with
        {
            FileSections = retained,
            ContinuationTargets = continuations,
            Coverage = result.Coverage with
            {
                SourceComplete = result.Coverage.SourceComplete && retained.Length == sections.Count,
                OutputComplete = result.Coverage.OutputComplete && retained.Length == sections.Count,
            },
        };
    }

    private CodeExploreResult CompactSecondaryEvidenceForMarkdown(CodeExploreResult result, int maximumBytes)
    {
        // Record ambiguity evidence removed from the compact projection.
        var omittedAlternatives = result.ResolvedAnchors.Sum(resolution => resolution.Alternatives.Count);
        var omissions = result.Omissions.ToList();

        // Record the count only when alternatives were removed.
        if (omittedAlternatives > 0)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact($"{omittedAlternatives} ambiguity alternatives omitted to fit the result."));
        }

        // Keep replay targets for removed relationships through the existing cursor path.
        var blastRadius = result.BlastRadius;

        // Replace removed impact items with distinct recovery targets.
        if (blastRadius is not null)
        {
            var targets = blastRadius.Items.Select(item => new CodeExploreContinuationTarget(
                CodeExploreAnchorKind.SymbolId,
                item.AnchorSymbolId,
                null,
                null,
                null,
                false,
                null,
                null,
                result.WorkspaceGeneration,
                RenderPrompt(PromptFileNames.ToolCodeExploreMarkdownSourceOmissionReason)));
            blastRadius = blastRadius with
            {
                Items = result.RequestedMode == CodeExploreMode.Impact
                    ? SelectRepresentativeImpactItems(blastRadius.Items)
                        .OrderBy(item => Encoding.UTF8.GetByteCount(FormatImpactItem(item))).Take(1).ToArray()
                    : [],
                ContinuationTargets = blastRadius.ContinuationTargets.Concat(targets)
                    .DistinctBy(ContinuationIdentity).ToArray(),
            };
        }

        // Retain one artifact relationship and its first content line, plus exact recovery targets.
        var artifacts = result.AssociatedArtifacts;

        // Preserve one requested artifact and recovery for the rest.
        if (RequestsArtifacts(result) && artifacts is { Count: > 0 })
        {
            result = RemoveArtifactsWithContinuations(result);
            var first = artifacts.OrderBy(artifact =>
                Encoding.UTF8.GetByteCount(artifact.FilePath ?? artifact.LogicalName ?? string.Empty)
                + (artifact.Content is { NumberedLines.Count: > 0 } artifactContent
                    ? Encoding.UTF8.GetByteCount(artifactContent.NumberedLines[0])
                    : 0)).First();
            var content = first.Content;

            // Limit the retained artifact to its first content line.
            if (content is { NumberedLines.Count: > 1 })
            {
                content = content with
                {
                    NumberedLines = content.NumberedLines.Take(1).ToArray(),
                    Range = content.Range with { EndLine = content.Range.StartLine },
                    RangeSha256 = null,
                    Completeness = CodeExploreSourceCompleteness.Partial,
                };
            }

            artifacts = [first with { Content = content }];
        }

        // Select small rendered flow items before removing any alternative evidence.
        var flow = result.Flow;

        // Keep a small sample of requested flow evidence.
        if (flow is not null)
        {
            var edges = flow.Edges
                .OrderBy(edge => GetFlowMarkdownByteCount(flow with { Edges = [edge], Boundaries = [] }))
                .Take(result.RequestedMode == CodeExploreMode.Flow ? 1 : 0).ToArray();
            var boundaries = flow.Boundaries
                .OrderBy(boundary => GetFlowMarkdownByteCount(flow with { Edges = [], Boundaries = [boundary] }))
                .Take(result.RequestedMode == CodeExploreMode.Flow ? 1 : 0).ToArray();
            flow = flow with { Paths = [], Nodes = [], Edges = edges, DispatchBranches = [], Boundaries = boundaries };

            // A boundary must not displace a proven edge, including the section separator.
            var separatorBytes = Encoding.UTF8.GetByteCount(Environment.NewLine + Environment.NewLine);

            // Remove boundaries when they would displace the retained edge.
            if (edges.Length > 0 && GetFlowMarkdownByteCount(flow) + separatorBytes > maximumBytes)
            {
                flow = flow with { Boundaries = [] };
            }
        }

        // Keep requested relationships when source sections must be removed to fit.
        return result with
        {
            AssociatedArtifacts = artifacts,
            ResolvedAnchors = result.ResolvedAnchors.Select(resolution => resolution with { Alternatives = [] }).ToArray(),
            Omissions = omissions,
            BlastRadius = blastRadius,
            Flow = flow,
            BackReferences = [],
        };
    }

    private CodeExploreResult RemoveArtifactsWithContinuations(CodeExploreResult result)
    {
        // Replace omitted artifacts with distinct replay targets and incomplete coverage.
        var artifacts = result.AssociatedArtifacts ?? [];
        var addedTargets = CreateArtifactContinuationTargets(
            artifacts,
            result.WorkspaceGeneration);
        var existingCoverage = result.ArtifactCoverage;
        var targets = (existingCoverage?.ContinuationTargets ?? [])
            .Concat(addedTargets)
            .DistinctBy(ArtifactContinuationIdentity, StringComparer.Ordinal)
            .ToArray();

        // Preserve recovery targets while marking artifact content incomplete.
        var coverage = existingCoverage is null
            ? new CodeExploreArtifactCoverage(
                0,
                0,
                0,
                artifacts.Count,
                0,
                artifacts.Count,
                0,
                false,
                false,
                artifacts.Count > 0,
                false,
                false,
                [RenderPrompt(PromptFileNames.ToolCodeExploreMarkdownAssociatedArtifactOmission)],
                targets)
            : existingCoverage with
            {
                ReturnedCount = 0,
                OmittedCount = existingCoverage.OmittedCount + artifacts.Count,
                SpentCharacters = 0,
                Complete = false,
                FileLimitReached = existingCoverage.FileLimitReached || artifacts.Count > 0,
                ContinuationTargets = targets,
            };

        // Remove visible artifacts without losing their coverage record.
        return result with
        {
            AssociatedArtifacts = [],
            ArtifactCoverage = coverage,
        };
    }

    private IEnumerable<CodeExploreArtifactContinuationTarget> CreateArtifactContinuationTargets(
        IReadOnlyList<CodeExploreAssociatedArtifact> artifacts,
        long workspaceGeneration)
    {
        // Create exact recovery targets only for file-backed artifacts.
        foreach (var artifact in artifacts)
        {
            // Skip logical artifacts that have no file replay target.
            if (artifact.FilePath is not { } filePath)
            {
                continue;
            }

            // Carry file and origin metadata into the recovery target.
            yield return new CodeExploreArtifactContinuationTarget(
                filePath,
                artifact.Content?.Range.StartLine,
                artifact.Content?.Range.EndLine,
                artifact.Content?.FileSha256,
                workspaceGeneration,
                RenderPrompt(PromptFileNames.ToolCodeExploreMarkdownArtifactContinuationReason))
            {
                OriginSymbolId = artifact.OriginSymbolId,
                OriginFilePath = artifact.OriginFilePath,
                OriginRange = artifact.OriginRange,
            };
        }
    }

    private string BoundMarkdownPreservingContinuations(
        CodeExploreResult result,
        string? query,
        int maximumBytes)
    {
        // Reserve one complete requested item before fitting recovery cursors or optional source.
        var requested = new StringBuilder();

        // Preserve requested impact evidence as a complete section.
        if (result.RequestedMode == CodeExploreMode.Impact && result.BlastRadius is { Items.Count: > 0 })
        {
            AppendBlastRadius(requested, result.BlastRadius);
        }

        // Preserve requested flow evidence instead of impact evidence.
        else if (result.RequestedMode == CodeExploreMode.Flow)
        {
            AppendFlow(requested, result.Flow);
        }

        // Preserve artifact evidence when artifacts are the requested output.
        else if (RequestsArtifacts(result))
        {
            AppendAssociatedArtifacts(requested, result.AssociatedArtifacts);
        }

        // Measure the requested section before assigning the remaining budget.
        var separator = Environment.NewLine + Environment.NewLine;
        var separatorBytes = Encoding.UTF8.GetByteCount(separator);
        var requestedMarkdown = requested.ToString().TrimEnd();
        var requestedBytes = Encoding.UTF8.GetByteCount(requestedMarkdown);

        // Drop a requested section that cannot fit as a complete unit.
        if (requestedBytes + separatorBytes > maximumBytes)
        {
            requestedMarkdown = string.Empty;
            requestedBytes = 0;
        }

        // Do not clip an impact section after its shown-row summary has been calculated.
        var bodyResult = result with
        {
            BlastRadius = null,
            Flow = result.RequestedMode == CodeExploreMode.Flow ? null : result.Flow,
            AssociatedArtifacts = RequestsArtifacts(result) ? [] : result.AssociatedArtifacts,
        };

        // Fit recovery and optional content in the remaining space.
        var remainingBytes = maximumBytes - requestedBytes - (requestedBytes > 0 ? separatorBytes : 0);
        var continuationMarkdown = CreateBoundedContinuationMarkdown(result, query, remainingBytes, requireDetails: false) ?? string.Empty;
        var continuationBytes = Encoding.UTF8.GetByteCount(continuationMarkdown);
        var bodyBudget = remainingBytes - continuationBytes - (continuationBytes > 0 ? separatorBytes : 0);
        var body = bodyBudget <= 0
            ? string.Empty
            : BoundMarkdownContentToUtf8Bytes(RenderUnbounded(RemoveContinuationTargets(bodyResult), query), bodyBudget);
        var content = CombineMarkdownBodyAndContinuations(body, continuationMarkdown, separator);
        return CombineMarkdownBodyAndContinuations(requestedMarkdown, content, separator);
    }

    private static string CombineMarkdownBodyAndContinuations(
        string body,
        string continuationMarkdown,
        string separator)
    {
        // Return the body alone when no recovery footer is present.
        if (string.IsNullOrWhiteSpace(continuationMarkdown))
        {
            return body.TrimEnd();
        }

        // Add a separator only when both body and footer contain text.
        return string.IsNullOrWhiteSpace(body)
            ? continuationMarkdown
            : body.TrimEnd() + separator + continuationMarkdown;
    }

    private static CodeExploreResult RemoveContinuationTargets(CodeExploreResult result)
    {
        // Remove all retry sections when measuring body content alone.
        return result with
        {
            ContinuationTargets = [],
            OmittedSourceContinuationCount = 0,
            BlastRadius = result.BlastRadius is null
                ? null
                : result.BlastRadius with { ContinuationTargets = [] },
            ArtifactCoverage = result.ArtifactCoverage is null
                ? null
                : result.ArtifactCoverage with { ContinuationTargets = [] },
        };
    }

    private string? CreateBoundedContinuationMarkdown(
        CodeExploreResult result,
        string? query,
        int maximumBytes,
        bool requireDetails)
    {
        // Skip the footer when no omitted evidence requires recovery.
        var continuations = CreateMarkdownContinuations(result, query);

        // Return an empty footer when no recovery count or target remains.
        if (continuations.Count == 0 && result.OmittedSourceContinuationCount == 0)
        {
            return string.Empty;
        }

        // Fit complete retry details before falling back to compact pointers.
        var selected = SelectVisibleContinuations(continuations, result);

        // Try smaller target lists while retaining full cursor details.
        for (var retainedCount = selected.Count; retainedCount >= 1; retainedCount--)
        {
            var builder = new StringBuilder();
            AppendContinuationSection(
                builder,
                continuations,
                selected.Take(retainedCount).ToArray(),
                result.OmittedSourceContinuationCount,
                includeCursorDetails: true);
            var markdown = builder.ToString();

            // Keep the first complete footer that fits.
            if (Encoding.UTF8.GetByteCount(markdown) <= maximumBytes)
            {
                return markdown;
            }
        }

        // Only the last-resort projection may replace available retry details with pointers.
        if (requireDetails && selected.Count > 0)
        {
            return null;
        }

        // Try compact pointers when full retry details are not required.
        for (var retainedCount = selected.Count; retainedCount >= 0; retainedCount--)
        {
            var builder = new StringBuilder();
            AppendContinuationSection(
                builder,
                continuations,
                selected.Take(retainedCount).ToArray(),
                result.OmittedSourceContinuationCount,
                includeCursorDetails: false);
            var markdown = builder.ToString();

            // Keep the first compact footer that fits.
            if (Encoding.UTF8.GetByteCount(markdown) <= maximumBytes)
            {
                return markdown;
            }
        }

        return null;
    }

    private static CodeExploreContinuationTarget ContinuationIdentity(CodeExploreContinuationTarget target)
    {
        // Replay identity includes the selection mode, start behavior, and generation fence.
        return target with { Reason = string.Empty };
    }

    private static string ArtifactContinuationIdentity(CodeExploreArtifactContinuationTarget target)
    {
        return $"{target.FilePath}:{target.StartLine}:{target.EndLine}:{target.ExpectedFileSha256}";
    }

    private string BoundMarkdownToUtf8BytesCore(string markdown, int maximumBytes)
    {
        return BoundMarkdownToUtf8BytesCore(markdown, maximumBytes, GetModelBudgetOmission());
    }

    private static string BoundMarkdownContentToUtf8Bytes(string markdown, int maximumBytes)
    {
        return BoundMarkdownToUtf8BytesCore(markdown, maximumBytes, modelBudgetOmission: null);
    }

    private static string BoundMarkdownToUtf8BytesCore(
        string markdown,
        int maximumBytes,
        string? modelBudgetOmission)
    {
        // Keep complete Markdown when it already fits.
        if (Encoding.UTF8.GetByteCount(markdown) <= maximumBytes)
        {
            return markdown;
        }

        // Reserve the optional omission footer before admitting complete lines.
        var newline = Environment.NewLine;
        var omission = modelBudgetOmission is null
            ? string.Empty
            : modelBudgetOmission + newline;

        // Clip the notice itself when it exceeds the full budget.
        if (modelBudgetOmission is not null
            && Encoding.UTF8.GetByteCount(omission) > maximumBytes)
        {
            return BoundTextToUtf8Bytes(modelBudgetOmission, maximumBytes);
        }

        // Track the admitted bytes and any open code fence.
        var builder = new StringBuilder();
        var usedBytes = 0;
        string? openFence = null;

        // Admit complete lines while reserving any closing fence and omission footer.
        foreach (var line in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var segment = line + newline;
            var nextOpenFence = GetOpenFenceAfterLine(line, openFence);
            var reservedSuffix = omission;

            // Reserve the closing delimiter before admitting this line.
            if (nextOpenFence is not null)
            {
                reservedSuffix = nextOpenFence + newline + reservedSuffix;
            }

            var segmentBytes = Encoding.UTF8.GetByteCount(segment);

            // Stop before the next complete line would exceed the budget.
            if (usedBytes + segmentBytes + Encoding.UTF8.GetByteCount(reservedSuffix) > maximumBytes)
            {
                break;
            }

            builder.Append(segment);
            usedBytes += segmentBytes;
            openFence = nextOpenFence;
        }

        // Close any admitted fence before the omission notice.
        if (openFence is not null)
        {
            builder.Append(openFence);
            builder.Append(newline);
        }

        // Append the reserved notice after all admitted content and fences.
        builder.Append(omission);
        return builder.ToString();
    }

    private string RenderUnbounded(CodeExploreResult result, string? query)
    {
        // Preserve section order in the complete model projection.
        var builder = new StringBuilder();
        AppendHeader(builder, result, query);
        AppendAvailability(builder, result);
        AppendSourceCode(builder, result.FileSections);
        AppendBlastRadius(builder, result.BlastRadius);
        AppendFlow(builder, result.Flow);
        AppendAssociatedArtifacts(builder, result.AssociatedArtifacts);
        AppendBackReferences(builder, result.BackReferences);
        AppendContinuations(builder, result, query);
        AppendNextActions(builder, result.Presentation?.NextActions ?? result.Availability?.RecommendedActions);
        AppendOmissions(builder, result);
        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    private string AppendModelBudgetOmission(string markdown, int maximumBytes)
    {
        // Keep a complete omission notice even when no content fits.
        var newline = Environment.NewLine;
        var omission = GetModelBudgetOmission();
        var omissionLine = omission + newline;

        // Bound the notice when it is larger than the entire budget.
        if (Encoding.UTF8.GetByteCount(omissionLine) > maximumBytes)
        {
            return BoundTextToUtf8Bytes(omission, maximumBytes);
        }

        // Return the notice alone when no body content remains.
        var trimmedMarkdown = markdown.TrimEnd();

        // Skip the separator for an empty body.
        if (trimmedMarkdown.Length == 0)
        {
            return omissionLine;
        }

        // Fit content in the space left after the notice and separator.
        var separator = newline + newline;
        var contentMaximumBytes = maximumBytes
            - Encoding.UTF8.GetByteCount(separator)
            - Encoding.UTF8.GetByteCount(omissionLine);
        var boundedMarkdown = Encoding.UTF8.GetByteCount(trimmedMarkdown) <= contentMaximumBytes
            ? trimmedMarkdown
            : BoundMarkdownContentToUtf8Bytes(trimmedMarkdown, contentMaximumBytes).TrimEnd();
        return boundedMarkdown.Length == 0
            ? omissionLine
            : boundedMarkdown + separator + omissionLine;
    }

    private int GetModelBudgetContentMaximumBytes(int maximumBytes)
    {
        var newline = Environment.NewLine;
        return maximumBytes
            - Encoding.UTF8.GetByteCount(newline + newline)
            - Encoding.UTF8.GetByteCount(GetModelBudgetOmission() + newline);
    }

    private static string? GetOpenFenceAfterLine(string line, string? openFence)
    {
        // Recognize opening backtick runs before matching an existing closing fence.
        var fenceLength = 0;

        // Count the leading backticks that can form a fence.
        while (fenceLength < line.Length && line[fenceLength] == '`')
        {
            fenceLength++;
        }

        // Ignore backtick runs that are too short for a code fence.
        if (fenceLength < 3)
        {
            return openFence;
        }

        // Close only the exact delimiter that opened the current fence.
        var fence = line[..fenceLength];

        // Open a new fence when no delimiter is active.
        if (openFence is null)
        {
            return fence;
        }

        return string.Equals(line, openFence, StringComparison.Ordinal)
            ? null
            : openFence;
    }

    private static string BoundTextToUtf8Bytes(string text, int maximumBytes)
    {
        // Track output bytes without splitting Unicode characters.
        var builder = new StringBuilder();
        var usedBytes = 0;

        // Admit complete Unicode runes within the UTF-8 ceiling.
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;

            // Stop before a complete rune would exceed the byte limit.
            if (usedBytes + runeBytes > maximumBytes)
            {
                break;
            }

            builder.Append(rune);
            usedBytes += runeBytes;
        }

        return builder.ToString();
    }

    private void AppendHeader(StringBuilder builder, CodeExploreResult result, string? query)
    {
        // Use the source location as the query for continuation results.
        if (result.IsSourceContinuation)
        {
            query = result.FileSections.Count > 0
                ? result.FileSections[0].FilePath
                : result.ResolvedAnchors.Count > 0 ? result.ResolvedAnchors[0].Input : null;
        }

        // Count distinct semantic identities across anchors and source sections.
        var symbols = new HashSet<string>(StringComparer.Ordinal);

        // Collect selected anchor symbols without duplicates.
        foreach (var resolution in result.ResolvedAnchors)
        {
            // Count only anchors with a selected symbol.
            if (resolution.SelectedSymbol is { } symbol)
            {
                _ = symbols.Add(symbol.Id);
            }
        }

        // Include semantic identities from all returned sections.
        foreach (var section in result.FileSections)
        {
            // Add each section identity to the shared distinct set.
            foreach (var symbol in section.SemanticIdentities)
            {
                _ = symbols.Add(symbol.Id);
            }
        }

        // Render bounded query text with distinct symbol and file counts.
        var fileCount = result.FileSections
            .Select(section => section.FilePath)
            .Distinct(PathComparer)
            .Count();
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreResultHeader,
            Tokens(
                ("DisplayQuery", FormatCodeSpan(string.IsNullOrWhiteSpace(query)
                    ? "C# code"
                    : BoundInline(query, _operationalOptions.MarkdownMaximumQueryCharacters))),
                ("SymbolCount", symbols.Count.ToString(CultureInfo.InvariantCulture)),
                ("SymbolPluralSuffix", PluralSuffix(symbols.Count)),
                ("FileCount", fileCount.ToString(CultureInfo.InvariantCulture)),
                ("FilePluralSuffix", PluralSuffix(fileCount))));
    }

    private void AppendAvailability(StringBuilder builder, CodeExploreResult result)
    {
        // Show availability details only when exploration is limited.
        if (result.Availability is not { } availability
            || availability.Status == CodeExploreAvailabilityStatus.Available)
        {
            return;
        }

        // Render the limited availability status and its reason.
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreAvailabilitySection,
            Tokens(
                ("Status", availability.Status.ToString()),
                ("Reason", BoundInline(availability.Reason, _operationalOptions.MarkdownMaximumAvailabilityReasonCharacters))));
    }

    private void AppendBlastRadius(StringBuilder builder, CodeExploreBlastRadius? blastRadius)
    {
        // Skip impact output when no blast-radius result is present.
        if (blastRadius is null)
        {
            return;
        }

        // Choose representative relationships before computing shown-row totals.
        var impactItems = new StringBuilder();
        var visibleItems = SelectRepresentativeImpactItems(blastRadius.Items);

        // Render each selected impact relationship.
        foreach (var item in visibleItems)
        {
            impactItems.AppendLine(FormatImpactItem(item));
        }

        // Keep hidden-row counts separate from distinct search totals.
        AppendHiddenCount(
            impactItems,
            blastRadius.Items.Count,
            visibleItems.Count,
            PromptFileNames.ToolCodeExploreHiddenImpactItems);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreBlastRadiusSection,
            Tokens(
                ("ReturnedCallers", visibleItems.Count(item => item.Kind == ImpactKind.Caller).ToString(CultureInfo.InvariantCulture)),
                ("TotalCallers", (blastRadius.UniqueCallers ?? blastRadius.TotalCallers).ToString(CultureInfo.InvariantCulture)),
                ("CallerCountKind", RenderPrompt(blastRadius.UniqueCallers.HasValue
                    ? PromptFileNames.ToolCodeExploreBlastRadiusDistinctCountKind
                    : PromptFileNames.ToolCodeExploreBlastRadiusLegacyCountKind)),
                ("SearchIncomplete", blastRadius.SearchIncomplete.ToString(CultureInfo.InvariantCulture)),
                ("CallerPluralSuffix", PluralSuffix(blastRadius.UniqueCallers ?? blastRadius.TotalCallers)),
                ("ReturnedImplementations", visibleItems.Count(item => item.Kind == ImpactKind.Implementation).ToString(CultureInfo.InvariantCulture)),
                ("TotalImplementations", (blastRadius.UniqueImplementations ?? blastRadius.TotalImplementations).ToString(CultureInfo.InvariantCulture)),
                ("ImplementationCountKind", RenderPrompt(blastRadius.UniqueImplementations.HasValue
                    ? PromptFileNames.ToolCodeExploreBlastRadiusDistinctCountKind
                    : PromptFileNames.ToolCodeExploreBlastRadiusLegacyCountKind)),
                ("ImplementationPluralSuffix", PluralSuffix(blastRadius.UniqueImplementations ?? blastRadius.TotalImplementations)),
                ("ReturnedProjects", visibleItems.Count(item => item.Kind == ImpactKind.Project).ToString(CultureInfo.InvariantCulture)),
                ("TotalProjects", blastRadius.TotalProjects.ToString(CultureInfo.InvariantCulture)),
                ("ProjectPluralSuffix", PluralSuffix(blastRadius.TotalProjects)),
                ("ReturnedTests", visibleItems.Count(item => item.Kind == ImpactKind.Test).ToString(CultureInfo.InvariantCulture)),
                ("TotalTests", blastRadius.TotalTests.ToString(CultureInfo.InvariantCulture)),
                ("TestPluralSuffix", PluralSuffix(blastRadius.TotalTests)),
                ("ImpactItems", impactItems.ToString().TrimEnd())));
    }

    private string FormatImpactItem(CodeExploreBlastRadiusItem item)
    {
        var identity = item.Symbol?.DisplayName ?? item.ProjectName ?? item.AnchorSymbolId;
        var location = item.Location is null
            ? string.Empty
            : $" — {FormatCodeSpan(item.Location.FilePath)}:{FormatRange(item.Location.Range)}";
        return $"- **{item.Kind}:** {FormatCodeSpan(identity)}{location} — {BoundInline(item.Reason, _operationalOptions.MarkdownMaximumDetailCharacters)}";
    }

    private IReadOnlyList<CodeExploreBlastRadiusItem> SelectRepresentativeImpactItems(
        IReadOnlyList<CodeExploreBlastRadiusItem> items)
    {
        // Preserve input rank within each prioritized impact kind.
        return items
            .Select((item, index) => new { Item = item, Index = index })
            .GroupBy(entry => entry.Item.Kind)
            .OrderBy(group => GetImpactKindPriority(group.Key))
            .SelectMany(group => group
                .OrderBy(entry => entry.Index)
                .Take(_operationalOptions.MarkdownMaximumImpactItemsPerKind))
            .Take(_operationalOptions.MarkdownMaximumImpactItems)
            .Select(entry => entry.Item)
            .ToArray();
    }

    private static int GetImpactKindPriority(ImpactKind kind)
    {
        // Rank direct semantic evidence before project and test summaries.
        return kind switch
        {
            ImpactKind.Caller => 0,
            ImpactKind.Implementation => 1,
            ImpactKind.Reference => 2,
            ImpactKind.Diagnostic => 3,
            ImpactKind.GeneratedDocument => 4,
            ImpactKind.Project => 5,
            ImpactKind.Test => 6,
            _ => 7,
        };
    }

    private void AppendSourceCode(
        StringBuilder builder,
        IReadOnlyList<CodeExploreFileSection> sections)
    {
        // Only source-bearing sections belong under the source heading.
        var sourceSections = sections.Where(section => section.Source.NumberedLines.Count > 0).ToArray();

        // Omit the source heading when no section contains source lines.
        if (sourceSections.Length == 0)
        {
            return;
        }

        // The numbered source contains the declaration; do not repeat its signature or selection reason.
        var items = new StringBuilder();

        // Render each source section with its location and balanced fence.
        foreach (var section in sourceSections)
        {
            items.AppendLine($"**{FormatCodeSpan(section.FilePath)}:{FormatRange(section.Source.Range)}**");
            var fence = CreateFence(section.Source.NumberedLines);
            items.AppendLine(fence + "csharp");

            // Preserve each numbered source line unchanged.
            foreach (var line in section.Source.NumberedLines)
            {
                items.AppendLine(line);
            }

            items.AppendLine(fence);

            // Show the completeness state for partial source.
            if (section.Source.Completeness != CodeExploreSourceCompleteness.Complete)
            {
                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreSourcePartial,
                    Tokens(
                        ("Completeness", section.Source.Completeness.ToString()),
                        ("SourceRange", FormatRange(section.Source.Range)))));
            }

            // Identify generated or linked source separately from its content.
            if (section.IsGenerated || section.IsLinked)
            {
                var classifications = new List<string>();

                // Label source created by a generator.
                if (section.IsGenerated)
                {
                    classifications.Add("generated");
                }

                // Label source linked from another project.
                if (section.IsLinked)
                {
                    classifications.Add("linked");
                }

                // Publish the combined generated and linked labels.
                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreSourceClassification,
                    Tokens(("Classifications", string.Join(", ", classifications)))));
            }

            items.AppendLine();
        }

        // Publish the assembled source sections.
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreSourceSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private int GetFlowMarkdownByteCount(CodeExploreFlow flow)
    {
        var builder = new StringBuilder();
        AppendFlow(builder, flow);
        return Encoding.UTF8.GetByteCount(builder.ToString().TrimEnd());
    }

    private void AppendFlow(StringBuilder builder, CodeExploreFlow? flow)
    {
        // Skip flow output when no edges or boundaries are present.
        if (flow is null or { Edges.Count: 0, Boundaries.Count: 0 })
        {
            return;
        }

        // Render proven edges with their available call-site evidence.
        var items = new StringBuilder();

        // Render the bounded list of proven call edges.
        foreach (var edge in flow.Edges.Take(_operationalOptions.MarkdownMaximumFlowEdges))
        {
            var promptFileName = edge.CallSite is null
                ? PromptFileNames.ToolCodeExploreFlowEdge
                : PromptFileNames.ToolCodeExploreFlowEdgeWithCallSite;
            var tokens = new List<(string Name, string Value)>
            {
                ("Caller", FormatCodeSpan(edge.CallerSymbolId)),
                ("Callee", FormatCodeSpan(edge.CalleeSymbolId)),
                ("DispatchKind", edge.DispatchKind.ToString()),
                ("Proof", BoundInline(edge.Proof, _operationalOptions.MarkdownMaximumDetailCharacters)),
            };

            // Add source coordinates when a call site is available.
            if (edge.CallSite is { } callSite)
            {
                tokens.Add(("CallSiteFile", FormatCodeSpan(callSite.FilePath)));
                tokens.Add(("CallSiteRange", FormatRange(callSite.Range)));
            }

            items.AppendLine(RenderPrompt(promptFileName, Tokens([.. tokens])));
        }

        // Follow edge evidence with traversal boundaries and omission counts.
        AppendHiddenCount(
            items,
            flow.Edges.Count,
            _operationalOptions.MarkdownMaximumFlowEdges,
            PromptFileNames.ToolCodeExploreHiddenFlowEdges);

        // Explain where proven flow traversal stopped.
        foreach (var boundary in flow.Boundaries.Take(_operationalOptions.MarkdownMaximumFlowBoundaries))
        {
            items.AppendLine(RenderPrompt(
                PromptFileNames.ToolCodeExploreFlowBoundary,
                Tokens(
                    ("BoundaryKind", boundary.Kind.ToString()),
                    ("Symbol", FormatCodeSpan(boundary.SymbolId)),
                    ("Reason", BoundInline(boundary.Reason, _operationalOptions.MarkdownMaximumDetailCharacters)))));
        }

        // Publish the flow section with hidden-boundary counts.
        AppendHiddenCount(
            items,
            flow.Boundaries.Count,
            _operationalOptions.MarkdownMaximumFlowBoundaries,
            PromptFileNames.ToolCodeExploreHiddenFlowBoundaries);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreFlowEvidenceSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private void AppendAssociatedArtifacts(
        StringBuilder builder,
        IReadOnlyList<CodeExploreAssociatedArtifact>? artifacts)
    {
        // Skip the artifact section when no artifacts were returned.
        if (artifacts is not { Count: > 0 })
        {
            return;
        }

        // Prefer the most complete entry for each physical or logical artifact.
        var distinctArtifacts = artifacts
            .GroupBy(
                artifact => artifact.FilePath ?? "logical:" + artifact.LogicalName,
                PathComparer)
            .Select(group => group
                .OrderByDescending(artifact => artifact.Content?.NumberedLines.Count ?? 0)
                .ThenBy(artifact => artifact.Relationship)
                .First())
            .ToArray();
        var items = new StringBuilder();

        // Render each selected artifact with its origin and available content.
        foreach (var artifact in distinctArtifacts.Take(_operationalOptions.MarkdownMaximumAssociatedArtifacts))
        {
            var identity = artifact.FilePath
                ?? artifact.LogicalName
                ?? "artifact";
            items.AppendLine(RenderPrompt(
                PromptFileNames.ToolCodeExploreAssociatedArtifactItem,
                Tokens(
                    ("Identity", FormatCodeSpan(identity)),
                    ("Relationship", artifact.Relationship.ToString()),
                    ("OriginFile", FormatCodeSpan(artifact.OriginFilePath)))));

            // Include a fenced content block only when lines are available.
            if (artifact.Content is { } content && content.NumberedLines.Count > 0)
            {
                var fence = CreateFence(content.NumberedLines);
                items.AppendLine(fence + "text");

                // Preserve each numbered artifact line unchanged.
                foreach (var line in content.NumberedLines)
                {
                    items.AppendLine(line);
                }

                items.AppendLine(fence);
            }

            AppendArtifactCompleteness(items, artifact);
            items.AppendLine();
        }

        // Report hidden artifacts before publishing the section.
        AppendHiddenCount(
            items,
            distinctArtifacts.Length,
            _operationalOptions.MarkdownMaximumAssociatedArtifacts,
            PromptFileNames.ToolCodeExploreHiddenAssociatedArtifacts);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreAssociatedArtifactsSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private void AppendArtifactCompleteness(
        StringBuilder builder,
        CodeExploreAssociatedArtifact artifact)
    {
        // Collect content and artifact completeness notes.
        var details = CreateArtifactCompletenessDetails(artifact);

        // Skip the note list when there is nothing to explain.
        if (details.Count == 0)
        {
            return;
        }

        // Bound visible completeness notes independently of artifact content.
        foreach (var detail in details.Take(_operationalOptions.MarkdownMaximumArtifactOmissions))
        {
            builder.AppendLine(RenderPrompt(
                PromptFileNames.ToolCodeExploreArtifactNote,
                Tokens(("Detail", BoundInline(detail, _operationalOptions.MarkdownMaximumDetailCharacters)))));
        }

        // Report any notes omitted by the display limit.
        AppendHiddenCount(
            builder,
            details.Count,
            _operationalOptions.MarkdownMaximumArtifactOmissions,
            PromptFileNames.ToolCodeExploreHiddenArtifactNotes);
    }

    private IReadOnlyList<string> CreateArtifactCompletenessDetails(
        CodeExploreAssociatedArtifact artifact)
    {
        // Explain missing or partial content before adding artifact-level omissions.
        var details = new List<string>();
        var content = artifact.Content;

        // Explain absent content unless an artifact omission already does so.
        if (content is null)
        {
            // Add the default notice only when no omission reason exists.
            if (artifact.Omissions.Count == 0)
            {
                details.Add(RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentOmitted));
            }
        }

        // Describe empty or partial content when a source record exists.
        else
        {
            // Select an explanation for a content record with no lines.
            if (content.NumberedLines.Count == 0)
            {
                // Map the source state to the empty-content notice.
                details.Add(content.Completeness switch
                {
                    CodeExploreSourceCompleteness.Complete => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentEmpty),
                    CodeExploreSourceCompleteness.Omitted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentOmitted),
                    CodeExploreSourceCompleteness.Drifted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentDrifted),
                    _ => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentPartial),
                });
            }

            // Explain content that has lines but is not complete.
            else if (content.Completeness != CodeExploreSourceCompleteness.Complete)
            {
                // Map the source state to the remaining-content notice.
                details.Add(content.Completeness switch
                {
                    CodeExploreSourceCompleteness.Omitted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactAdditionalContentOmitted),
                    CodeExploreSourceCompleteness.Drifted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactAdditionalContentDrifted),
                    _ => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactAdditionalContentBounded),
                });
            }

            // Include exact omitted-range explanations.
            details.AddRange(content.OmittedRanges.Select(omission => RenderPrompt(
                PromptFileNames.ToolCodeExploreArtifactOmittedRange,
                Tokens(("Omission", omission)))));

            // Identify content that has an available continuation.
            if (!string.IsNullOrWhiteSpace(content.ContinuationAnchor))
            {
                details.Add(RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContinuationAvailable));
            }
        }

        // Remove duplicate explanations from the final note list.
        var contentOmissions = content?.OmittedRanges ?? [];
        details.AddRange(artifact.Omissions.Where(omission =>
            !IsDuplicateArtifactContentOmission(omission, contentOmissions)));
        return details
            .Where(static detail => !string.IsNullOrWhiteSpace(detail))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private bool IsDuplicateArtifactContentOmission(
        string omission,
        IReadOnlyList<string> contentOmissions)
    {
        // Compare both raw and rendered content-omission forms.
        var normalized = omission.Trim();
        return contentOmissions.Any(contentOmission =>
            string.Equals(normalized, contentOmission.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                normalized,
                RenderPrompt(
                    PromptFileNames.ToolCodeExploreArtifactOmittedRange,
                    Tokens(("Omission", contentOmission.Trim()))),
                StringComparison.OrdinalIgnoreCase));
    }

    private void AppendBackReferences(
        StringBuilder builder,
        IReadOnlyList<CodeExploreBackReference>? backReferences)
    {
        // Skip back-reference output when no prior evidence is referenced.
        if (backReferences is not { Count: > 0 })
        {
            return;
        }

        // Point to source evidence already present in the model context.
        var items = new StringBuilder();

        // Render the bounded set of prior source references.
        foreach (var reference in backReferences.Take(_operationalOptions.MarkdownMaximumBackReferences))
        {
            items.AppendLine(RenderPrompt(
                PromptFileNames.ToolCodeExploreBackReference,
                Tokens(
                    ("FilePath", FormatCodeSpan(reference.FilePath)),
                    ("SourceRange", FormatRange(reference.Range)),
                    ("ToolCallId", FormatCodeSpan(reference.ToolCallId)),
                    ("Reason", BoundInline(reference.Reason, _operationalOptions.MarkdownMaximumDetailCharacters)))));
        }

        // Publish the references with the hidden-reference count.
        AppendHiddenCount(
            items,
            backReferences.Count,
            _operationalOptions.MarkdownMaximumBackReferences,
            PromptFileNames.ToolCodeExploreHiddenBackReferences);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreBackReferencesSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private void AppendContinuations(
        StringBuilder builder,
        CodeExploreResult result,
        string? query)
    {
        // Collect recovery targets for this projection.
        var continuations = CreateMarkdownContinuations(result, query);

        // Omit the section when no recovery targets were removed or retained.
        if (continuations.Count == 0 && result.OmittedSourceContinuationCount == 0)
        {
            return;
        }

        // Choose recoverable targets before rendering their retry details.
        var visibleContinuations = SelectVisibleContinuations(continuations, result);
        AppendContinuationSection(
            builder,
            continuations,
            visibleContinuations,
            result.OmittedSourceContinuationCount,
            includeCursorDetails: true);
    }

    private void AppendContinuationSection(
        StringBuilder builder,
        IReadOnlyList<MarkdownContinuationTarget> continuations,
        IReadOnlyList<MarkdownContinuationTarget> visibleContinuations,
        int omittedSourceContinuationCount,
        bool includeCursorDetails)
    {
        // Allocate limited retry-detail slots across visible targets.
        var cursorSlots = includeCursorDetails
            ? SelectContinuationCursorSlots(visibleContinuations)
            : [];
        var omittedCursorCount = 0;
        var items = new StringBuilder();

        // Render each pointer with its admitted retry details.
        for (var index = 0; index < visibleContinuations.Count; index++)
        {
            var continuation = visibleContinuations[index];
            AppendContinuationPointer(items, continuation);

            // Keep only the pointer in the compact projection.
            if (!includeCursorDetails)
            {
                continue;
            }

            // Show retry text when this cursor has a display slot.
            if (continuation.Cursor is { } cursor && cursorSlots.Contains(index))
            {
                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreContinuationRetryQuery,
                    Tokens(("Cursor", FormatCodeSpan(cursor)))));
            }

            // Explain targets that have no replay cursor.
            else if (continuation.Cursor is null)
            {
                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreContinuationCursorUnavailable));
            }

            // Count available cursors hidden by the detail limit.
            else
            {
                omittedCursorCount++;
            }
        }

        // Report cursor and target omissions without hiding their distinct counts.
        if (omittedCursorCount > 0)
        {
            items.AppendLine(RenderPrompt(
                PromptFileNames.ToolCodeExploreContinuationCursorOmission,
                Tokens(
                    ("Count", omittedCursorCount.ToString(CultureInfo.InvariantCulture)),
                    ("PluralSuffix", PluralSuffix(omittedCursorCount)))));
        }

        AppendHiddenCount(
            items,
            continuations.Count + omittedSourceContinuationCount,
            visibleContinuations.Count,
            PromptFileNames.ToolCodeExploreHiddenFollowUpTargets);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreContinuationsSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private void AppendContinuationPointer(
        StringBuilder builder,
        MarkdownContinuationTarget continuation)
    {
        // Render source recovery as a path and optional line range.
        if (IsSourceContinuation(continuation))
        {
            var sourcePath = string.IsNullOrWhiteSpace(continuation.FilePath)
                ? continuation.Anchor
                : continuation.FilePath;
            builder.Append("- **");
            builder.Append(continuation.Kind);
            builder.Append(":** ");
            builder.Append(FormatCodeSpan(sourcePath));
            builder.Append(FormatOptionalRange(continuation.StartLine, continuation.EndLine));

            // Show the required reason when no source replay cursor exists.
            if (continuation.Cursor is null && !string.IsNullOrWhiteSpace(continuation.Reason))
            {
                builder.Append(" — ");
                builder.Append(BoundInline(continuation.Reason, _operationalOptions.MarkdownMaximumRequiredContinuationReasonCharacters));
            }

            builder.AppendLine();
            return;
        }

        // Show semantic or artifact identity with its optional source location.
        var location = string.IsNullOrWhiteSpace(continuation.FilePath)
            ? string.Empty
            : $" — {FormatCodeSpan(continuation.FilePath)}{FormatOptionalRange(continuation.StartLine, continuation.EndLine)}";
        builder.Append("- **");
        builder.Append(continuation.Kind);
        builder.Append(":** ");
        builder.Append(FormatCodeSpan(continuation.Anchor));
        builder.Append(location);

        // Show the recovery reason when no semantic or artifact cursor exists.
        if (continuation.Cursor is null && !string.IsNullOrWhiteSpace(continuation.Reason))
        {
            builder.Append(" — ");
            builder.Append(BoundInline(continuation.Reason, _operationalOptions.MarkdownMaximumDetailCharacters));
        }

        builder.AppendLine();
    }

    private static bool RequestsArtifacts(CodeExploreResult result)
    {
        return result.ArtifactsRequested && result.RequestedMode is not CodeExploreMode.Impact and not CodeExploreMode.Flow;
    }

    private static int GetContinuationPriority(MarkdownContinuationTarget target, CodeExploreResult result)
    {
        return (result.RequestedMode == CodeExploreMode.Impact && target.Kind == MarkdownContinuationKind.Impact)
            || (RequestsArtifacts(result) && target.Kind == MarkdownContinuationKind.Artifact)
            ? 0
            : 1;
    }

    private IReadOnlyList<MarkdownContinuationTarget> SelectVisibleContinuations(
        IReadOnlyList<MarkdownContinuationTarget> continuations,
        CodeExploreResult result)
    {
        // Retain source recovery before selecting optional continuation kinds.
        var sourceContinuations = continuations
            .Where(IsSourceContinuation)
            .ToArray();
        var optionalContinuations = new List<MarkdownContinuationTarget>();

        // Select replayable targets for each optional evidence kind.
        foreach (var group in continuations
            .Where(continuation => !IsSourceContinuation(continuation))
            .GroupBy(continuation => continuation.Kind))
        {
            var replayable = group
                .Where(continuation => continuation.Cursor is not null)
                .Take(_operationalOptions.MarkdownMaximumOptionalContinuationsPerKind)
                .ToArray();

            // Prefer targets that have complete retry cursors.
            if (replayable.Length > 0)
            {
                optionalContinuations.AddRange(replayable);
            }

            // Keep one pointer when the kind has no replayable target.
            else
            {
                optionalContinuations.Add(group.First());
            }
        }

        // Give explicitly requested evidence priority in the visible list.
        return sourceContinuations
            .Concat(optionalContinuations.OrderBy(target => GetContinuationPriority(target, result))
                .Take(_operationalOptions.MarkdownMaximumOptionalContinuations))
            .OrderBy(target => GetContinuationPriority(target, result))
            .ToArray();
    }

    private HashSet<int> SelectContinuationCursorSlots(
        IReadOnlyList<MarkdownContinuationTarget> continuations)
    {
        // Give each continuation kind a retry slot before filling spare slots.
        var slots = new HashSet<int>();
        var cursorCandidates = continuations
            .Select((continuation, index) => new { Continuation = continuation, Index = index })
            .Where(item => item.Continuation.Cursor is not null)
            .ToArray();

        // Reserve one cursor slot for each available evidence kind.
        foreach (var group in cursorCandidates.GroupBy(item => item.Continuation.Kind))
        {
            // Stop reserving slots at the configured cursor limit.
            if (slots.Count >= _operationalOptions.MarkdownMaximumContinuationCursors)
            {
                return slots;
            }

            _ = slots.Add(group.First().Index);
        }

        // Use remaining cursor capacity in the original candidate order.
        foreach (var item in cursorCandidates)
        {
            // Stop filling slots when cursor capacity is exhausted.
            if (slots.Count >= _operationalOptions.MarkdownMaximumContinuationCursors)
            {
                break;
            }

            _ = slots.Add(item.Index);
        }

        return slots;
    }

    private static bool IsSourceContinuation(MarkdownContinuationTarget continuation)
    {
        return continuation.Kind == MarkdownContinuationKind.Source;
    }

    private IReadOnlyList<MarkdownContinuationTarget> CreateMarkdownContinuations(
        CodeExploreResult result,
        string? query)
    {
        // Convert source targets into replayable Markdown pointers.
        var continuations = new List<MarkdownContinuationTarget>();

        // Create source replay pointers from the structured targets.
        foreach (var continuation in result.ContinuationTargets)
        {
            continuations.Add(new MarkdownContinuationTarget(
                MarkdownContinuationKind.Source,
                continuation.Anchor,
                continuation.FilePath,
                continuation.StartLine,
                continuation.EndLine,
                continuation.Reason,
                CodeExploreContinuationCursor.CreateSource(continuation, _operationalOptions)));
        }

        // Add relationship recovery without treating it as source recovery.
        foreach (var continuation in result.BlastRadius?.ContinuationTargets ?? [])
        {
            continuations.Add(new MarkdownContinuationTarget(
                MarkdownContinuationKind.Impact,
                continuation.Anchor,
                continuation.FilePath,
                continuation.StartLine,
                continuation.EndLine,
                continuation.Reason,
                CodeExploreContinuationCursor.CreateImpact(continuation, _operationalOptions)));
        }

        // Retain artifact origin information in each retry cursor.
        foreach (var continuation in result.ArtifactCoverage?.ContinuationTargets ?? [])
        {
            var artifact = FindArtifactForContinuation(result.AssociatedArtifacts, continuation);
            continuations.Add(new MarkdownContinuationTarget(
                MarkdownContinuationKind.Artifact,
                continuation.FilePath,
                continuation.FilePath,
                continuation.StartLine,
                continuation.EndLine,
                continuation.Reason,
                CodeExploreContinuationCursor.CreateArtifact(continuation, artifact, query, _operationalOptions)));
        }

        // Remove repeated pointers while preserving distinct replay cursors.
        return continuations
            .DistinctBy(static continuation => $"{continuation.Kind}:{continuation.Anchor}:{continuation.FilePath}:{continuation.StartLine}:{continuation.EndLine}:{continuation.Cursor}")
            .ToArray();
    }

    private static CodeExploreAssociatedArtifact? FindArtifactForContinuation(
        IReadOnlyList<CodeExploreAssociatedArtifact>? artifacts,
        CodeExploreArtifactContinuationTarget continuation)
    {
        return artifacts?.FirstOrDefault(artifact => artifact.FilePath is not null
            && PathComparer.Equals(artifact.FilePath, continuation.FilePath));
    }

    private void AppendNextActions(
        StringBuilder builder,
        IReadOnlyList<CodeExploreNextActionHint>? actions)
    {
        // Skip recommendations when no actions are available.
        if (actions is not { Count: > 0 })
        {
            return;
        }

        // Bound action messages before reporting the hidden remainder.
        var items = new StringBuilder();

        // Render the bounded recommendation list.
        foreach (var action in actions.Take(_operationalOptions.MarkdownMaximumNextActions))
        {
            items.AppendLine($"- {BoundInline(action.Message, _operationalOptions.MarkdownMaximumDetailCharacters)}");
        }

        // Publish recommendations with the hidden-action count.
        AppendHiddenCount(
            items,
            actions.Count,
            _operationalOptions.MarkdownMaximumNextActions,
            PromptFileNames.ToolCodeExploreHiddenNextActions);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreRecommendedActionsSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private void AppendOmissions(StringBuilder builder, CodeExploreResult result)
    {
        // Collect unresolved file anchors for separate omission rows.
        var unresolvedFiles = result.ResolvedAnchors
            .Where(resolution => resolution.Outcome != CodeExploreResolutionOutcome.Resolved
                && (resolution.Kind == CodeExploreAnchorKind.Path
                    || resolution.Input.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        // Empty declarations are locations, not source sections or shown ranges.
        var omittedSections = result.FileSections
            .Where(section => section.Source.NumberedLines.Count == 0)
            .DistinctBy(section => (section.FilePath, section.Source.Range, section.Source.Completeness))
            .ToArray();
        var sectionsByReason = omittedSections
            .SelectMany(section => section.Source.OmittedRanges
                .Where(reason => !string.IsNullOrWhiteSpace(reason))
                .Select(reason => new { Reason = reason, Section = section }))
            .GroupBy(item => item.Reason, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Section, StringComparer.Ordinal);

        // Merge distinct omission reasons without repeating unresolved-file reasons.
        var omissions = result.Omissions
            .Concat(result.Coverage.Omissions)
            .Concat(result.FileSections.SelectMany(section => section.Source.OmittedRanges))
            .Concat(result.BlastRadius?.Omissions ?? [])
            .Concat(result.Flow?.Traversal.Omissions ?? [])
            .Concat(result.ArtifactCoverage?.Omissions ?? [])
            .Where(omission => !string.IsNullOrWhiteSpace(omission)
                && !unresolvedFiles.Any(resolution => resolution.Reason == omission))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Omit the section when all evidence is complete.
        if (omissions.Length == 0 && unresolvedFiles.Length == 0 && omittedSections.Length == 0)
        {
            return;
        }

        // Keep existing coverage and recovery notes ahead of compact declaration locations.
        var items = new StringBuilder();

        // Render unresolved files with their available alternative locations.
        foreach (var resolution in unresolvedFiles)
        {
            items.AppendLine($"- {FormatCodeSpan(resolution.Input)}: {resolution.Outcome}. {BoundInline(resolution.Reason, _operationalOptions.MarkdownMaximumDetailCharacters)}");

            // List source locations that can help resolve the file anchor.
            foreach (var alternative in resolution.Alternatives)
            {
                // Show only alternatives with a known location.
                if (alternative.Location is { } location)
                {
                    items.AppendLine($"  - {FormatCodeSpan(location.FilePath)}");
                }
            }
        }

        // Put a located row at its first coverage reason, not after all other notes.
        List<(string? Reason, CodeExploreFileSection? Section)> rows = [];
        var locatedSections = new HashSet<CodeExploreFileSection>();

        // Associate each reason with its first omitted source section.
        foreach (var omission in omissions)
        {
            // Use a located row when a section explains this reason.
            if (sectionsByReason.TryGetValue(omission, out var section))
            {
                // Add each source section only once.
                if (locatedSections.Add(section))
                {
                    rows.Add((null, section));
                }
            }

            // Keep reasons that have no source location as plain rows.
            else
            {
                rows.Add((omission, null));
            }
        }

        // Add source locations that have no matched omission reason.
        foreach (var section in omittedSections.Where(locatedSections.Add))
        {
            rows.Add((null, section));
        }

        // Apply one display cap after grouping reasons with their locations.
        var shownReasons = new HashSet<string>(StringComparer.Ordinal);

        // Render the bounded rows and avoid repeated source reasons.
        foreach (var row in rows.Take(_operationalOptions.MarkdownMaximumOmissions))
        {
            // Render plain reasons without source metadata.
            if (row.Section is not { } section)
            {
                items.AppendLine("- " + BoundInline(row.Reason ?? string.Empty, _operationalOptions.MarkdownMaximumDetailCharacters));
                continue;
            }

            // Combine source identity, completeness, and distinct reasons.
            var symbols = string.Join(", ", section.SemanticIdentities
                .Take(_operationalOptions.MarkdownMaximumSemanticIdentities)
                .Select(symbol => symbol.DisplayName));
            var label = string.IsNullOrWhiteSpace(symbols)
                ? string.Empty
                : " — " + FormatCodeSpan(BoundInline(symbols, _operationalOptions.MarkdownMaximumDetailCharacters));
            var reasons = string.Join(" ", section.Source.OmittedRanges
                .Where(reason => !string.IsNullOrWhiteSpace(reason) && shownReasons.Add(reason)));
            var detail = string.IsNullOrWhiteSpace(reasons)
                ? string.Empty
                : " " + BoundInline(reasons, _operationalOptions.MarkdownMaximumDetailCharacters);
            items.AppendLine($"- {FormatCodeSpan(section.FilePath)}:{FormatRange(section.Source.Range)} — {section.Source.Completeness}.{label}{detail}");
        }

        // Publish omissions with the count of rows hidden by the limit.
        AppendHiddenCount(
            items,
            rows.Count,
            _operationalOptions.MarkdownMaximumOmissions,
            PromptFileNames.ToolCodeExploreHiddenOmissions);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreOmissionsSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private static string FormatOptionalRange(int? startLine, int? endLine)
    {
        // Leave the location suffix empty when no start line is known.
        if (startLine is null)
        {
            return string.Empty;
        }

        // Choose a single-line suffix or an inclusive line range.
        return endLine is null || endLine == startLine
            ? $":L{startLine.Value.ToString(CultureInfo.InvariantCulture)}"
            : $":L{startLine.Value.ToString(CultureInfo.InvariantCulture)}-L{endLine.Value.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string FormatRange(SourceRange range)
    {
        return range.StartLine == range.EndLine
            ? $"L{range.StartLine.ToString(CultureInfo.InvariantCulture)}"
            : $"L{range.StartLine.ToString(CultureInfo.InvariantCulture)}-L{range.EndLine.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string PluralSuffix(int count)
    {
        return count == 1
            ? string.Empty
            : "s";
    }

    private static string FormatCodeSpan(string value)
    {
        // Choose a delimiter longer than any backtick run in the display text.
        var clean = CleanInline(value);
        var maximumRun = 0;
        var currentRun = 0;

        // Measure the longest backtick run in the display text.
        foreach (var character in clean)
        {
            // Extend the current delimiter run for a backtick.
            if (character == '`')
            {
                currentRun++;
                maximumRun = Math.Max(maximumRun, currentRun);
            }

            // Start a new delimiter run after other characters.
            else
            {
                currentRun = 0;
            }
        }

        // Pad edge backticks so they cannot join the delimiter.
        var delimiter = new string('`', Math.Max(1, maximumRun + 1));
        return clean.StartsWith('`') || clean.EndsWith('`')
            ? $"{delimiter} {clean} {delimiter}"
            : $"{delimiter}{clean}{delimiter}";
    }

    private string? ExtractExplorationQuery(string markdown)
    {
        // Locate the literal exploration header prefix.
        var prefixIndex = markdown.IndexOf(_explorationPrefix, StringComparison.Ordinal);

        // Stop when the projection does not contain the expected header.
        if (prefixIndex < 0)
        {
            return null;
        }

        // Determine the exact code-span delimiter used for the query.
        var codeSpanStart = prefixIndex + _explorationPrefix.Length;
        var delimiterLength = 0;

        // Count the query code-span delimiter without reading past the text.
        while (codeSpanStart + delimiterLength < markdown.Length
            && markdown[codeSpanStart + delimiterLength] == '`')
        {
            delimiterLength++;
        }

        // Reject a header with no code-span delimiter.
        if (delimiterLength == 0)
        {
            return null;
        }

        // Accept a closing delimiter only when the literal header suffix follows it.
        var delimiter = new string('`', delimiterLength);
        var closingIndex = markdown.IndexOf(delimiter, codeSpanStart + delimiterLength, StringComparison.Ordinal);

        // Check delimiter candidates until the header suffix matches.
        while (closingIndex >= 0)
        {
            var suffixIndex = closingIndex + delimiterLength;

            // Extract the query only at the verified header boundary.
            if (markdown.AsSpan(suffixIndex).StartsWith(_explorationSuffix, StringComparison.Ordinal))
            {
                var query = markdown[(codeSpanStart + delimiterLength)..closingIndex];
                return query.Length >= 2 && query[0] == ' ' && query[^1] == ' '
                    ? query[1..^1]
                    : query;
            }

            closingIndex = markdown.IndexOf(delimiter, closingIndex + 1, StringComparison.Ordinal);
        }

        return null;
    }

    private void AppendHiddenCount(
        StringBuilder builder,
        int count,
        int maximum,
        string promptFileName)
    {
        var hidden = count - maximum;

        // Show a hidden-item count only when the display limit removed items.
        if (hidden > 0)
        {
            builder.AppendLine(RenderPrompt(
                promptFileName,
                Tokens(
                    ("Count", hidden.ToString(CultureInfo.InvariantCulture)),
                    ("PluralSuffix", PluralSuffix(hidden)))));
        }
    }

    private string GetModelBudgetOmission()
    {
        return RenderPrompt(PromptFileNames.ToolCodeExploreModelBudgetOmission);
    }

    private static (string Prefix, string Suffix) GetExplorationFrame(IPromptLoader prompts)
    {
        // Locate the display-query token in the header template.
        const string displayQueryToken = "{{DisplayQuery}}";
        var template = prompts.Get(PromptFileNames.ToolCodeExploreResultHeader)
            .ReplaceLineEndings(Environment.NewLine);
        var tokenIndex = template.IndexOf(displayQueryToken, StringComparison.Ordinal);

        // Reject templates that cannot frame a display query.
        if (tokenIndex < 0)
        {
            throw new InvalidOperationException("The code exploration result header is missing its display-query token.");
        }

        // Match only the literal frame; later header token values are not template text.
        var suffix = template[(tokenIndex + displayQueryToken.Length)..];
        var nextToken = suffix.IndexOf("{{", StringComparison.Ordinal);
        return (
            template[..tokenIndex],
            nextToken < 0 ? suffix : suffix[..nextToken]);
    }

    private void AppendPromptBlock(
        StringBuilder builder,
        string fileName,
        IReadOnlyDictionary<string, string> tokens)
    {
        builder.AppendLine(RenderPrompt(fileName, tokens));
        builder.AppendLine();
    }

    private string RenderPrompt(
        string fileName,
        IReadOnlyDictionary<string, string>? tokens = null)
    {
        var rendered = tokens is null
            ? _prompts.Get(fileName)
            : _prompts.Render(fileName, tokens);
        return rendered.TrimEnd('\r', '\n').ReplaceLineEndings(Environment.NewLine);
    }

    private static IReadOnlyDictionary<string, string> Tokens(params (string Name, string Value)[] values)
    {
        return values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
    }

    private static string CreateFence(IReadOnlyList<string> lines)
    {
        // Choose a fence that cannot occur in the source content.
        var maximumRun = 0;

        // Measure backtick runs across all source lines.
        foreach (var line in lines)
        {
            var currentRun = 0;

            // Find the longest delimiter run within this line.
            foreach (var character in line)
            {
                // Extend the current run when a backtick is found.
                if (character == '`')
                {
                    currentRun++;
                    maximumRun = Math.Max(maximumRun, currentRun);
                }

                // Reset the run when the next character is not a backtick.
                else
                {
                    currentRun = 0;
                }
            }
        }

        // Use a delimiter longer than every run in the content.
        return new string('`', Math.Max(3, maximumRun + 1));
    }

    private static string BoundInline(string? value, int maximumCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCharacters);
        var clean = CleanInline(value);
        return clean.Length <= maximumCharacters
            ? clean
            : clean[..Math.Max(0, maximumCharacters - 1)] + "…";
    }

    private static string CleanInline(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private sealed record MarkdownContinuationTarget(
        MarkdownContinuationKind Kind,
        string Anchor,
        string? FilePath,
        int? StartLine,
        int? EndLine,
        string Reason,
        string? Cursor);

    private enum MarkdownContinuationKind
    {
        Source,
        Impact,
        Artifact,
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}
