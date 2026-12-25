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
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(prompts);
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
        var outputFormat = _options.GetOutputFormat(context.SessionId);
        var execution = await _inner.ExecuteAsync(input, context, cancellationToken);
        if (outputFormat != CodeExploreOutputFormat.Markdown)
        {
            return execution;
        }

        var query = input is CodeExploreInput codeExploreInput
            ? codeExploreInput.Query
            : null;
        if (execution.Value is not CodeExploreResult result)
        {
            return execution;
        }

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
            if (resultWasTruncated)
            {
                sanitizedResult = CodeExploreTool.BoundResultToMaximumBytes(sanitizedResult, maximumBytes, prompts, _operationalOptions);
                resultJson = JsonSerializer.Serialize(sanitizedResult);
            }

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
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(sanitizedMarkdown);
        var rendered = Render(result, ExtractExplorationQuery(sanitizedMarkdown), maximumUtf8Bytes);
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
        ArgumentNullException.ThrowIfNull(result);
        var maximumBytes = ResolveRenderedMarkdownMaximumBytes(result, maximumUtf8Bytes);
        var projected = result;
        var markdown = RenderUnbounded(projected, query);
        wasTruncated = Encoding.UTF8.GetByteCount(markdown) > maximumBytes;
        if (!wasTruncated)
        {
            return markdown;
        }

        var contentMaximumBytes = GetModelBudgetContentMaximumBytes(maximumBytes);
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

        if (Encoding.UTF8.GetByteCount(markdown) > contentMaximumBytes)
        {
            projected = CompactSecondaryEvidenceForMarkdown(projected, contentMaximumBytes);
            markdown = RenderUnbounded(projected, query);
        }

        if (Encoding.UTF8.GetByteCount(markdown) > contentMaximumBytes
            && projected.FileSections.Count > 0)
        {
            projected = FitSourceSections(projected, query, contentMaximumBytes);
            markdown = RenderWithCompactContinuationFooter(projected, query);
        }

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
        var maximumBytes = Math.Min(_operationalOptions.MaximumMarkdownBytes, result.EffectiveMaximumMarkdownBytes ?? int.MaxValue);
        var tier = _operationalOptions.AdaptiveSizingEnabled
            && result.AdaptiveBudget?.AdaptiveDefaultsApplied == true
            ? _operationalOptions.GetTier(result.AdaptiveBudget.RepositoryScale.Tier)
            : null;
        if (tier is not null && maximumBytes != int.MaxValue)
        {
            maximumBytes = Math.Min(maximumBytes, tier.MaximumMarkdownBytes);
        }

        return modelMaximumBytes is > 0 ? Math.Min(maximumBytes, modelMaximumBytes.Value) : maximumBytes;
    }

    private CodeExploreResult FitSourceSections(
        CodeExploreResult result,
        string? query,
        int maximumBytes)
    {
        var sections = result.FileSections.ToArray();
        for (var retainedCount = sections.Length; retainedCount >= 1; retainedCount--)
        {
            var candidate = retainedCount == sections.Length
                ? result
                : ProjectSourceSectionPrefix(result, sections, retainedCount);
            if (FitsWithCompactContinuationFooter(candidate, query, maximumBytes))
            {
                return candidate;
            }
        }

        return ProjectSourceSectionPrefix(result, sections, 0);
    }

    private bool FitsWithCompactContinuationFooter(
        CodeExploreResult result,
        string? query,
        int maximumBytes)
    {
        return Encoding.UTF8.GetByteCount(RenderWithCompactContinuationFooter(result, query)) <= maximumBytes;
    }

    private CodeExploreResult ProjectSourceSectionPrefix(
        CodeExploreResult result,
        IReadOnlyList<CodeExploreFileSection> sections,
        int retainedCount)
    {
        var retained = sections.Take(retainedCount).ToArray();
        var removedSectionContinuations = sections.Skip(retainedCount).Select(section => new CodeExploreContinuationTarget(
                CodeExploreAnchorKind.Path,
                section.FilePath,
                section.FilePath,
                section.Source.Range.StartLine,
                section.Source.Range.EndLine,
                false,
                CodeExplorePathSelectionMode.ExactLineRange,
                section.Source.FileSha256,
                result.WorkspaceGeneration,
                RenderPrompt(PromptFileNames.ToolCodeExploreMarkdownSourceOmissionReason)));
        var continuations = removedSectionContinuations
            .Concat(result.ContinuationTargets)
            .DistinctBy(ContinuationIdentity, StringComparer.Ordinal)
            .ToArray();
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
        var omittedAlternatives = result.ResolvedAnchors.Sum(resolution => resolution.Alternatives.Count);
        var omissions = result.Omissions.ToList();
        if (omittedAlternatives > 0)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact($"{omittedAlternatives} ambiguity alternatives omitted to fit the result."));
        }

        // Keep replay targets for removed relationships through the existing cursor path.
        var blastRadius = result.BlastRadius;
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
                    .DistinctBy(ContinuationIdentity, StringComparer.Ordinal).ToArray(),
            };
        }

        // Retain one artifact relationship and its first content line, plus exact recovery targets.
        var artifacts = result.AssociatedArtifacts;
        if (RequestsArtifacts(result) && artifacts is { Count: > 0 })
        {
            result = RemoveArtifactsWithContinuations(result);
            var first = artifacts.OrderBy(artifact =>
                Encoding.UTF8.GetByteCount(artifact.FilePath ?? artifact.LogicalName ?? string.Empty)
                + (artifact.Content is { NumberedLines.Count: > 0 } artifactContent
                    ? Encoding.UTF8.GetByteCount(artifactContent.NumberedLines[0])
                    : 0)).First();
            var content = first.Content;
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
        var artifacts = result.AssociatedArtifacts ?? [];
        var addedTargets = CreateArtifactContinuationTargets(
            artifacts,
            result.WorkspaceGeneration);
        var existingCoverage = result.ArtifactCoverage;
        var targets = (existingCoverage?.ContinuationTargets ?? [])
            .Concat(addedTargets)
            .DistinctBy(ArtifactContinuationIdentity, StringComparer.Ordinal)
            .ToArray();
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
        foreach (var artifact in artifacts)
        {
            if (artifact.FilePath is not { } filePath)
            {
                continue;
            }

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
        if (result.RequestedMode == CodeExploreMode.Impact && result.BlastRadius is { Items.Count: > 0 })
        {
            AppendBlastRadius(requested, result.BlastRadius);
        }
        else if (result.RequestedMode == CodeExploreMode.Flow)
        {
            AppendFlow(requested, result.Flow);
        }
        else if (RequestsArtifacts(result))
        {
            AppendAssociatedArtifacts(requested, result.AssociatedArtifacts);
        }

        var separator = Environment.NewLine + Environment.NewLine;
        var separatorBytes = Encoding.UTF8.GetByteCount(separator);
        var requestedMarkdown = requested.ToString().TrimEnd();
        var requestedBytes = Encoding.UTF8.GetByteCount(requestedMarkdown);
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
        var remainingBytes = maximumBytes - requestedBytes - (requestedBytes > 0 ? separatorBytes : 0);
        var continuationMarkdown = CreateBoundedContinuationMarkdown(result, query, remainingBytes);
        var continuationBytes = Encoding.UTF8.GetByteCount(continuationMarkdown);
        var bodyBudget = remainingBytes - continuationBytes - (continuationBytes > 0 ? separatorBytes : 0);
        var body = bodyBudget <= 0
            ? string.Empty
            : BoundMarkdownContentToUtf8Bytes(RenderUnbounded(RemoveContinuationTargets(bodyResult), query), bodyBudget);
        var content = CombineMarkdownBodyAndContinuations(body, continuationMarkdown, separator);
        return CombineMarkdownBodyAndContinuations(requestedMarkdown, content, separator);
    }

    private string RenderWithCompactContinuationFooter(
        CodeExploreResult result,
        string? query)
    {
        var continuationMarkdown = CreateBoundedContinuationMarkdown(result, query, int.MaxValue);
        if (continuationMarkdown.Length == 0)
        {
            return RenderUnbounded(result, query);
        }

        var body = RenderUnbounded(RemoveContinuationTargets(result), query);
        var separator = Environment.NewLine + Environment.NewLine;
        return CombineMarkdownBodyAndContinuations(body, continuationMarkdown, separator);
    }

    private static string CombineMarkdownBodyAndContinuations(
        string body,
        string continuationMarkdown,
        string separator)
    {
        if (string.IsNullOrWhiteSpace(continuationMarkdown))
        {
            return body.TrimEnd();
        }

        return string.IsNullOrWhiteSpace(body)
            ? continuationMarkdown
            : body.TrimEnd() + separator + continuationMarkdown;
    }

    private static CodeExploreResult RemoveContinuationTargets(CodeExploreResult result)
    {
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

    private string CreateBoundedContinuationMarkdown(
        CodeExploreResult result,
        string? query,
        int maximumBytes)
    {
        var continuations = CreateMarkdownContinuations(result, query);
        if (continuations.Count == 0 && result.OmittedSourceContinuationCount == 0)
        {
            return string.Empty;
        }

        var selected = SelectVisibleContinuations(continuations, result);
        for (var retainedCount = selected.Count; retainedCount >= 1; retainedCount--)
        {
            var builder = new StringBuilder();
            AppendContinuationSection(
                builder,
                continuations,
                selected.Take(retainedCount).ToArray(),
                result.OmittedSourceContinuationCount,
                includeCursorDetails: true,
                compact: true);
            var markdown = builder.ToString();
            if (Encoding.UTF8.GetByteCount(markdown) <= maximumBytes)
            {
                return markdown;
            }
        }

        // Drop cursor detail only after no detailed continuation prefix fits.
        for (var retainedCount = selected.Count; retainedCount >= 0; retainedCount--)
        {
            var builder = new StringBuilder();
            AppendContinuationSection(
                builder,
                continuations,
                selected.Take(retainedCount).ToArray(),
                result.OmittedSourceContinuationCount,
                includeCursorDetails: false,
                compact: true);
            var markdown = builder.ToString();
            if (Encoding.UTF8.GetByteCount(markdown) <= maximumBytes)
            {
                return markdown;
            }
        }

        return string.Empty;
    }

    private static string ContinuationIdentity(CodeExploreContinuationTarget target)
    {
        return $"{target.Kind}:{target.Anchor}:{target.FilePath}:{target.StartLine}:{target.EndLine}:{target.ExpectedFileSha256}";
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
        if (Encoding.UTF8.GetByteCount(markdown) <= maximumBytes)
        {
            return markdown;
        }

        var newline = Environment.NewLine;
        var omission = modelBudgetOmission is null
            ? string.Empty
            : modelBudgetOmission + newline;
        if (modelBudgetOmission is not null
            && Encoding.UTF8.GetByteCount(omission) > maximumBytes)
        {
            return BoundTextToUtf8Bytes(modelBudgetOmission, maximumBytes);
        }

        var builder = new StringBuilder();
        var usedBytes = 0;
        string? openFence = null;

        // Admit complete lines while reserving any closing fence and omission footer.
        foreach (var line in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var segment = line + newline;
            var nextOpenFence = GetOpenFenceAfterLine(line, openFence);
            var reservedSuffix = omission;
            if (nextOpenFence is not null)
            {
                reservedSuffix = nextOpenFence + newline + reservedSuffix;
            }

            var segmentBytes = Encoding.UTF8.GetByteCount(segment);
            if (usedBytes + segmentBytes + Encoding.UTF8.GetByteCount(reservedSuffix) > maximumBytes)
            {
                break;
            }

            builder.Append(segment);
            usedBytes += segmentBytes;
            openFence = nextOpenFence;
        }

        if (openFence is not null)
        {
            builder.Append(openFence);
            builder.Append(newline);
        }

        builder.Append(omission);
        return builder.ToString();
    }

    private string RenderUnbounded(CodeExploreResult result, string? query)
    {
        var builder = new StringBuilder();
        AppendHeader(builder, result, query);
        AppendAvailability(builder, result);
        if (!result.IsSourceContinuation)
        {
            AppendSelectedEvidence(builder, result);
        }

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
        var newline = Environment.NewLine;
        var omission = GetModelBudgetOmission();
        var omissionLine = omission + newline;
        if (Encoding.UTF8.GetByteCount(omissionLine) > maximumBytes)
        {
            return BoundTextToUtf8Bytes(omission, maximumBytes);
        }

        var trimmedMarkdown = markdown.TrimEnd();
        if (trimmedMarkdown.Length == 0)
        {
            return omissionLine;
        }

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
        var fenceLength = 0;
        while (fenceLength < line.Length && line[fenceLength] == '`')
        {
            fenceLength++;
        }

        if (fenceLength < 3)
        {
            return openFence;
        }

        var fence = line[..fenceLength];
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
        var builder = new StringBuilder();
        var usedBytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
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
        if (result.IsSourceContinuation)
        {
            query = result.FileSections.Count > 0
                ? result.FileSections[0].FilePath
                : result.ResolvedAnchors.Count > 0 ? result.ResolvedAnchors[0].Input : null;
        }

        var symbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resolution in result.ResolvedAnchors)
        {
            if (resolution.SelectedSymbol is { } symbol)
            {
                _ = symbols.Add(symbol.Id);
            }
        }

        foreach (var section in result.FileSections)
        {
            foreach (var symbol in section.SemanticIdentities)
            {
                _ = symbols.Add(symbol.Id);
            }
        }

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
        if (result.Availability is not { } availability
            || availability.Status == CodeExploreAvailabilityStatus.Available)
        {
            return;
        }

        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreAvailabilitySection,
            Tokens(
                ("Status", availability.Status.ToString()),
                ("Reason", BoundInline(availability.Reason, _operationalOptions.MarkdownMaximumAvailabilityReasonCharacters))));
    }

    private void AppendBlastRadius(StringBuilder builder, CodeExploreBlastRadius? blastRadius)
    {
        if (blastRadius is null)
        {
            return;
        }

        var impactItems = new StringBuilder();
        var visibleItems = SelectRepresentativeImpactItems(blastRadius.Items);
        foreach (var item in visibleItems)
        {
            impactItems.AppendLine(FormatImpactItem(item));
        }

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
        if (sections.Count == 0)
        {
            return;
        }

        var items = new StringBuilder();
        foreach (var section in sections)
        {
            var symbols = section.SemanticIdentities
                .Take(_operationalOptions.MarkdownMaximumSemanticIdentities)
                .Select(symbol => FormatCodeSpan(symbol.DisplayName))
                .ToArray();
            var symbolSummary = symbols.Length == 0
                ? string.Empty
                : " — " + string.Join(", ", symbols);
            items.AppendLine($"**{FormatCodeSpan(section.FilePath)}**{symbolSummary}");

            if (section.Source.NumberedLines.Count > 0)
            {
                var fence = CreateFence(section.Source.NumberedLines);
                items.AppendLine(fence + "csharp");
                foreach (var line in section.Source.NumberedLines)
                {
                    items.AppendLine(line);
                }

                items.AppendLine(fence);
            }
            else
            {
                items.AppendLine(RenderPrompt(PromptFileNames.ToolCodeExploreSourceEmpty));
            }

            if (section.Source.Completeness != CodeExploreSourceCompleteness.Complete)
            {
                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreSourcePartial,
                    Tokens(
                        ("Completeness", section.Source.Completeness.ToString()),
                        ("SourceRange", FormatRange(section.Source.Range)))));
            }

            if (section.IsGenerated || section.IsLinked)
            {
                var classifications = new List<string>();
                if (section.IsGenerated)
                {
                    classifications.Add("generated");
                }

                if (section.IsLinked)
                {
                    classifications.Add("linked");
                }

                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreSourceClassification,
                    Tokens(("Classifications", string.Join(", ", classifications)))));
            }

            items.AppendLine();
        }

        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreSourceSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private void AppendSelectedEvidence(StringBuilder builder, CodeExploreResult result)
    {
        var items = CreateSelectedEvidenceItems(result);
        if (items.Count == 0)
        {
            return;
        }

        var renderedItems = new StringBuilder();
        foreach (var item in items.Take(_operationalOptions.MarkdownMaximumSelectedEvidenceItems))
        {
            var location = string.IsNullOrWhiteSpace(item.FilePath)
                ? string.Empty
                : $" — {FormatCodeSpan(item.FilePath)}{FormatNullableRange(item.Range)}";
            renderedItems.AppendLine(
                $"- {FormatCodeSpan(item.Label)}{location} — {BoundInline(item.Reason, _operationalOptions.MarkdownMaximumDetailCharacters)}");
        }

        AppendHiddenCount(
            renderedItems,
            items.Count,
            _operationalOptions.MarkdownMaximumSelectedEvidenceItems,
            PromptFileNames.ToolCodeExploreHiddenSelectedEvidenceItems);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreFileRelevanceSection,
            Tokens(("Items", renderedItems.ToString().TrimEnd())));
    }

    private static IReadOnlyList<MarkdownEvidenceItem> CreateSelectedEvidenceItems(CodeExploreResult result)
    {
        var items = new List<MarkdownEvidenceItem>();
        var selectedCandidates = (result.CandidateSummaries ?? [])
            .Where(candidate => candidate.Selected)
            .ToArray();
        var candidatesBySymbolId = selectedCandidates
            .Where(candidate => candidate.Symbol is not null)
            .GroupBy(candidate => candidate.Symbol?.Id ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in result.FileSections)
        {
            var matchedSectionCandidate = false;
            foreach (var symbol in section.SemanticIdentities)
            {
                if (!candidatesBySymbolId.TryGetValue(symbol.Id, out var candidate)
                    || !seenKeys.Add("symbol:" + symbol.Id))
                {
                    continue;
                }

                matchedSectionCandidate = true;
                items.Add(new MarkdownEvidenceItem(
                    candidate.Symbol?.DisplayName ?? section.FilePath,
                    section.FilePath,
                    section.Source.Range,
                    candidate.Reason));
            }

            if (!matchedSectionCandidate && seenKeys.Add($"section:{section.FilePath}:{section.Source.Range}"))
            {
                var label = section.SemanticIdentities.Count > 0
                    ? section.SemanticIdentities[0].DisplayName
                    : section.FilePath;
                items.Add(new MarkdownEvidenceItem(
                    label,
                    section.FilePath,
                    section.Source.Range,
                    section.SelectionReason));
            }
        }

        return items
            .Where(static item => !string.IsNullOrWhiteSpace(item.Reason))
            .ToArray();
    }

    private int GetFlowMarkdownByteCount(CodeExploreFlow flow)
    {
        var builder = new StringBuilder();
        AppendFlow(builder, flow);
        return Encoding.UTF8.GetByteCount(builder.ToString().TrimEnd());
    }

    private void AppendFlow(StringBuilder builder, CodeExploreFlow? flow)
    {
        if (flow is null or { Edges.Count: 0, Boundaries.Count: 0 })
        {
            return;
        }

        var items = new StringBuilder();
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
            if (edge.CallSite is { } callSite)
            {
                tokens.Add(("CallSiteFile", FormatCodeSpan(callSite.FilePath)));
                tokens.Add(("CallSiteRange", FormatRange(callSite.Range)));
            }

            items.AppendLine(RenderPrompt(promptFileName, Tokens([.. tokens])));
        }

        AppendHiddenCount(
            items,
            flow.Edges.Count,
            _operationalOptions.MarkdownMaximumFlowEdges,
            PromptFileNames.ToolCodeExploreHiddenFlowEdges);
        foreach (var boundary in flow.Boundaries.Take(_operationalOptions.MarkdownMaximumFlowBoundaries))
        {
            items.AppendLine(RenderPrompt(
                PromptFileNames.ToolCodeExploreFlowBoundary,
                Tokens(
                    ("BoundaryKind", boundary.Kind.ToString()),
                    ("Symbol", FormatCodeSpan(boundary.SymbolId)),
                    ("Reason", BoundInline(boundary.Reason, _operationalOptions.MarkdownMaximumDetailCharacters)))));
        }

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
        if (artifacts is not { Count: > 0 })
        {
            return;
        }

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
            if (artifact.Content is { } content && content.NumberedLines.Count > 0)
            {
                var fence = CreateFence(content.NumberedLines);
                items.AppendLine(fence + "text");
                foreach (var line in content.NumberedLines)
                {
                    items.AppendLine(line);
                }

                items.AppendLine(fence);
            }

            AppendArtifactCompleteness(items, artifact);
            items.AppendLine();
        }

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
        var details = CreateArtifactCompletenessDetails(artifact);
        if (details.Count == 0)
        {
            return;
        }

        foreach (var detail in details.Take(_operationalOptions.MarkdownMaximumArtifactOmissions))
        {
            builder.AppendLine(RenderPrompt(
                PromptFileNames.ToolCodeExploreArtifactNote,
                Tokens(("Detail", BoundInline(detail, _operationalOptions.MarkdownMaximumDetailCharacters)))));
        }

        AppendHiddenCount(
            builder,
            details.Count,
            _operationalOptions.MarkdownMaximumArtifactOmissions,
            PromptFileNames.ToolCodeExploreHiddenArtifactNotes);
    }

    private IReadOnlyList<string> CreateArtifactCompletenessDetails(
        CodeExploreAssociatedArtifact artifact)
    {
        var details = new List<string>();
        var content = artifact.Content;
        if (content is null)
        {
            if (artifact.Omissions.Count == 0)
            {
                details.Add(RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentOmitted));
            }
        }
        else
        {
            if (content.NumberedLines.Count == 0)
            {
                details.Add(content.Completeness switch
                {
                    CodeExploreSourceCompleteness.Complete => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentEmpty),
                    CodeExploreSourceCompleteness.Omitted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentOmitted),
                    CodeExploreSourceCompleteness.Drifted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentDrifted),
                    _ => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContentPartial),
                });
            }
            else if (content.Completeness != CodeExploreSourceCompleteness.Complete)
            {
                details.Add(content.Completeness switch
                {
                    CodeExploreSourceCompleteness.Omitted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactAdditionalContentOmitted),
                    CodeExploreSourceCompleteness.Drifted => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactAdditionalContentDrifted),
                    _ => RenderPrompt(PromptFileNames.ToolCodeExploreArtifactAdditionalContentBounded),
                });
            }

            details.AddRange(content.OmittedRanges.Select(omission => RenderPrompt(
                PromptFileNames.ToolCodeExploreArtifactOmittedRange,
                Tokens(("Omission", omission)))));
            if (!string.IsNullOrWhiteSpace(content.ContinuationAnchor))
            {
                details.Add(RenderPrompt(PromptFileNames.ToolCodeExploreArtifactContinuationAvailable));
            }
        }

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
        if (backReferences is not { Count: > 0 })
        {
            return;
        }

        var items = new StringBuilder();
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
        var continuations = CreateMarkdownContinuations(result, query);
        if (continuations.Count == 0 && result.OmittedSourceContinuationCount == 0)
        {
            return;
        }

        var visibleContinuations = SelectVisibleContinuations(continuations, result);
        AppendContinuationSection(
            builder,
            continuations,
            visibleContinuations,
            result.OmittedSourceContinuationCount,
            includeCursorDetails: true,
            compact: false);
    }

    private void AppendContinuationSection(
        StringBuilder builder,
        IReadOnlyList<MarkdownContinuationTarget> continuations,
        IReadOnlyList<MarkdownContinuationTarget> visibleContinuations,
        int omittedSourceContinuationCount,
        bool includeCursorDetails,
        bool compact)
    {
        var cursorSlots = includeCursorDetails
            ? SelectContinuationCursorSlots(visibleContinuations)
            : [];
        var omittedCursorCount = 0;
        var items = new StringBuilder();
        for (var index = 0; index < visibleContinuations.Count; index++)
        {
            var continuation = visibleContinuations[index];
            AppendContinuationPointer(items, continuation, compact);
            if (!includeCursorDetails)
            {
                continue;
            }

            if (continuation.Cursor is { } cursor && cursorSlots.Contains(index))
            {
                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreContinuationRetryQuery,
                    Tokens(("Cursor", FormatCodeSpan(cursor)))));
            }
            else if (continuation.Cursor is null)
            {
                items.AppendLine(RenderPrompt(
                    PromptFileNames.ToolCodeExploreContinuationCursorUnavailable));
            }
            else
            {
                omittedCursorCount++;
            }
        }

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
        MarkdownContinuationTarget continuation,
        bool compact)
    {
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
            if (!compact && !string.IsNullOrWhiteSpace(continuation.Reason))
            {
                builder.Append(" — ");
                builder.Append(BoundInline(continuation.Reason, _operationalOptions.MarkdownMaximumRequiredContinuationReasonCharacters));
            }

            builder.AppendLine();
            return;
        }

        var location = string.IsNullOrWhiteSpace(continuation.FilePath)
            ? string.Empty
            : $" — {FormatCodeSpan(continuation.FilePath)}{FormatOptionalRange(continuation.StartLine, continuation.EndLine)}";
        builder.Append("- **");
        builder.Append(continuation.Kind);
        builder.Append(":** ");
        builder.Append(FormatCodeSpan(continuation.Anchor));
        builder.Append(location);
        if (!compact && !string.IsNullOrWhiteSpace(continuation.Reason))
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
        var sourceContinuations = continuations
            .Where(IsSourceContinuation)
            .ToArray();
        var optionalContinuations = new List<MarkdownContinuationTarget>();
        foreach (var group in continuations
            .Where(continuation => !IsSourceContinuation(continuation))
            .GroupBy(continuation => continuation.Kind))
        {
            var replayable = group
                .Where(continuation => continuation.Cursor is not null)
                .Take(_operationalOptions.MarkdownMaximumOptionalContinuationsPerKind)
                .ToArray();
            if (replayable.Length > 0)
            {
                optionalContinuations.AddRange(replayable);
            }
            else
            {
                optionalContinuations.Add(group.First());
            }
        }

        return sourceContinuations
            .Concat(optionalContinuations.OrderBy(target => GetContinuationPriority(target, result))
                .Take(_operationalOptions.MarkdownMaximumOptionalContinuations))
            .OrderBy(target => GetContinuationPriority(target, result))
            .ToArray();
    }

    private HashSet<int> SelectContinuationCursorSlots(
        IReadOnlyList<MarkdownContinuationTarget> continuations)
    {
        var slots = new HashSet<int>();
        var cursorCandidates = continuations
            .Select((continuation, index) => new { Continuation = continuation, Index = index })
            .Where(item => item.Continuation.Cursor is not null)
            .ToArray();
        foreach (var group in cursorCandidates.GroupBy(item => item.Continuation.Kind))
        {
            if (slots.Count >= _operationalOptions.MarkdownMaximumContinuationCursors)
            {
                return slots;
            }

            _ = slots.Add(group.First().Index);
        }

        foreach (var item in cursorCandidates)
        {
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
        var continuations = new List<MarkdownContinuationTarget>();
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
        if (actions is not { Count: > 0 })
        {
            return;
        }

        var items = new StringBuilder();
        foreach (var action in actions.Take(_operationalOptions.MarkdownMaximumNextActions))
        {
            items.AppendLine($"- {BoundInline(action.Message, _operationalOptions.MarkdownMaximumDetailCharacters)}");
        }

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
        var unresolvedFiles = result.ResolvedAnchors
            .Where(resolution => resolution.Outcome != CodeExploreResolutionOutcome.Resolved
                && (resolution.Kind == CodeExploreAnchorKind.Path
                    || resolution.Input.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var omissions = result.Omissions
            .Concat(result.Coverage.Omissions)
            .Concat(result.BlastRadius?.Omissions ?? [])
            .Concat(result.Flow?.Traversal.Omissions ?? [])
            .Concat(result.ArtifactCoverage?.Omissions ?? [])
            .Where(omission => !string.IsNullOrWhiteSpace(omission))
            .Where(omission => !unresolvedFiles.Any(resolution => resolution.Reason == omission))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (omissions.Length == 0 && unresolvedFiles.Length == 0)
        {
            return;
        }

        var items = new StringBuilder();
        foreach (var resolution in unresolvedFiles)
        {
            items.AppendLine($"- {FormatCodeSpan(resolution.Input)}: {resolution.Outcome}. {BoundInline(resolution.Reason, _operationalOptions.MarkdownMaximumDetailCharacters)}");
            foreach (var alternative in resolution.Alternatives)
            {
                if (alternative.Location is { } location)
                {
                    items.AppendLine($"  - {FormatCodeSpan(location.FilePath)}");
                }
            }
        }

        foreach (var omission in omissions.Take(_operationalOptions.MarkdownMaximumOmissions))
        {
            items.AppendLine("- " + BoundInline(omission, _operationalOptions.MarkdownMaximumDetailCharacters));
        }

        AppendHiddenCount(
            items,
            omissions.Length,
            _operationalOptions.MarkdownMaximumOmissions,
            PromptFileNames.ToolCodeExploreHiddenOmissions);
        AppendPromptBlock(
            builder,
            PromptFileNames.ToolCodeExploreOmissionsSection,
            Tokens(("Items", items.ToString().TrimEnd())));
    }

    private static string FormatOptionalRange(int? startLine, int? endLine)
    {
        if (startLine is null)
        {
            return string.Empty;
        }

        return endLine is null || endLine == startLine
            ? $":L{startLine.Value.ToString(CultureInfo.InvariantCulture)}"
            : $":L{startLine.Value.ToString(CultureInfo.InvariantCulture)}-L{endLine.Value.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string FormatNullableRange(SourceRange? range)
    {
        return range is { } sourceRange
            ? ":" + FormatRange(sourceRange)
            : string.Empty;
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
        var clean = CleanInline(value);
        var maximumRun = 0;
        var currentRun = 0;
        foreach (var character in clean)
        {
            if (character == '`')
            {
                currentRun++;
                maximumRun = Math.Max(maximumRun, currentRun);
            }
            else
            {
                currentRun = 0;
            }
        }

        var delimiter = new string('`', Math.Max(1, maximumRun + 1));
        return clean.StartsWith('`') || clean.EndsWith('`')
            ? $"{delimiter} {clean} {delimiter}"
            : $"{delimiter}{clean}{delimiter}";
    }

    private string? ExtractExplorationQuery(string markdown)
    {
        var prefixIndex = markdown.IndexOf(_explorationPrefix, StringComparison.Ordinal);
        if (prefixIndex < 0)
        {
            return null;
        }

        var codeSpanStart = prefixIndex + _explorationPrefix.Length;
        var delimiterLength = 0;
        while (codeSpanStart + delimiterLength < markdown.Length
            && markdown[codeSpanStart + delimiterLength] == '`')
        {
            delimiterLength++;
        }

        if (delimiterLength == 0)
        {
            return null;
        }

        var delimiter = new string('`', delimiterLength);
        var closingIndex = markdown.IndexOf(delimiter, codeSpanStart + delimiterLength, StringComparison.Ordinal);
        while (closingIndex >= 0)
        {
            var suffixIndex = closingIndex + delimiterLength;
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
        const string displayQueryToken = "{{DisplayQuery}}";
        var template = prompts.Get(PromptFileNames.ToolCodeExploreResultHeader)
            .ReplaceLineEndings(Environment.NewLine);
        var tokenIndex = template.IndexOf(displayQueryToken, StringComparison.Ordinal);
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
        var maximumRun = 0;
        foreach (var line in lines)
        {
            var currentRun = 0;
            foreach (var character in line)
            {
                if (character == '`')
                {
                    currentRun++;
                    maximumRun = Math.Max(maximumRun, currentRun);
                }
                else
                {
                    currentRun = 0;
                }
            }
        }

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

    private sealed record MarkdownEvidenceItem(
        string Label,
        string? FilePath,
        SourceRange? Range,
        string Reason);

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}
