namespace Threadsmith.Context;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Conservative provider-neutral token estimator for governed context budgeting.</summary>
public sealed class TokenEstimator
{
    /// <summary>Estimates tokens using a conservative four-characters-per-token heuristic.</summary>
    public static int Estimate(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length == 0 ? 0 : Math.Max(1, (value.Length + 3) / 4);
    }
}

/// <summary>Conversation evidence admission policy.</summary>
public sealed class ContextPolicy
{
    /// <summary>Gets evidence categories permitted for conversation context.</summary>
    public static IReadOnlySet<EvidenceKind> GetAllowedKinds()
    {
        // Keep only evidence categories admitted by conversation policy.
        HashSet<EvidenceKind> allowedKinds =
        [
            EvidenceKind.RepositoryMap,
            EvidenceKind.SourceExcerpt,
            EvidenceKind.SemanticFact,
            EvidenceKind.ToolResult,
            EvidenceKind.UserConstraint,
            EvidenceKind.Decision,
            EvidenceKind.Diagnostic,
            EvidenceKind.Failure,
        ];
        return allowedKinds;
    }
}

/// <summary>Validated conversation context budgets and pressure policy.</summary>
public sealed record ConversationContextPolicy
{
    /// <summary>Configured default mode before a session override.</summary>
    public ConversationContextMode Mode { get; init; } = ConversationContextMode.ConversationAware;

    /// <summary>Maximum tokens used by recent complete turns.</summary>
    public int RecentTurnTokens { get; init; } = 32_768;

    /// <summary>Maximum complete prior user/assistant turns considered.</summary>
    public int RecentTurnCount { get; init; } = 12;

    /// <summary>Maximum age of raw messages eligible for the hot recent-turn window.</summary>
    public TimeSpan RecentTurnMaximumAge { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Context utilization that recommends next-boundary compaction.</summary>
    public int CompactionPressurePercent { get; init; } = 75;

    /// <summary>Validates hard bounds before request assembly.</summary>
    public void Validate()
    {
        // Reject unsupported conversation modes.
        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(Mode));
        }

        // Validate recent-turn capacity before applying age and pressure limits.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RecentTurnTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RecentTurnCount);

        // Require a positive hot-history age window.
        if (RecentTurnMaximumAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RecentTurnMaximumAge));
        }

        // Keep pressure thresholds within the supported percentage range.
        ArgumentOutOfRangeException.ThrowIfLessThan(CompactionPressurePercent, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(CompactionPressurePercent, 100);
    }
}

/// <summary>Configures stable policy, prompt append assets, and context bounds.</summary>
public sealed record ContextAssemblerOptions
{
    /// <summary>Maximum estimated tokens in one assembled request.</summary>
    public int MaximumTokens { get; init; } = 32_000;

    /// <summary>Maximum retained inspection records across completed runs.</summary>
    public int MaximumInspectionRecords { get; init; } = 256;

    /// <summary>Ordered project prompt append paths from repository configuration.</summary>
    public IReadOnlyList<string> PromptAppendFiles { get; init; } = [];

    /// <summary>Conversation mode, selection, retrieval, and pressure budgets.</summary>
    public ConversationContextPolicy Conversation { get; init; } = new();
}

/// <summary>Default governed context assembler with reduction, telemetry, and execution records.</summary>
public sealed class ContextAssembler : IContextAssembler
{
    private static readonly ActivitySource _activitySource = new("Threadsmith.Context");
    private static readonly Meter _meter = new("Threadsmith.Context");
    private static readonly Histogram<long> _estimatedTokens = _meter.CreateHistogram<long>(
        "threadsmith.context.estimated_tokens",
        "tokens");

    private static readonly Histogram<long> _evidenceCount = _meter.CreateHistogram<long>(
        "threadsmith.context.evidence_count",
        "items");

    private static readonly Counter<long> _reductions = _meter.CreateCounter<long>(
        "threadsmith.context.reductions");

    private readonly IConversationStore? _conversationStore;
    private readonly IEvidenceStore _evidence;
    private readonly IDomainEventStream _events;
    private readonly Lock _gate = new();
    private readonly Dictionary<RunId, ContextInspectionProjection> _inspections = [];
    private readonly Dictionary<RunId, HashSet<string>> _displayedMemories = [];
    private readonly Dictionary<RunId, LinkedListNode<RunId>> _inspectionNodes = [];
    private readonly LinkedList<RunId> _inspectionOrder = [];
    private readonly IRepositoryInstructionResolver? _instructionResolver;
    private readonly IHybridRepositoryMemoryRetriever? _repositoryMemoryRetriever;
    private readonly IModelProviderInstructionResolver? _providerInstructionResolver;
    private readonly IModelRequestPreparationResolver? _requestPreparationResolver;
    private readonly IModelResolver? _modelResolver;
    private readonly ContextAssemblerOptions _options;
    private readonly ContextPolicy _policy;
    private readonly IPromptAppendLoader _promptAppendLoader;
    private readonly IPromptLoader _prompts;
    private readonly IOutputSanitizer _sanitizer;
    private readonly IScratchpadSessionCapabilityProvider? _scratchpad;
    private readonly Func<CancellationToken, Task<bool>>? _documentationSkillEnabled;
    private readonly TokenEstimator _tokenEstimator;

    /// <summary>Initializes a new instance of the <see cref="ContextAssembler"/> class.</summary>
    public ContextAssembler(
        IEvidenceStore evidence,
        TokenEstimator tokenEstimator,
        ContextPolicy policy,
        IPromptAppendLoader promptAppendLoader,
        IOutputSanitizer sanitizer,
        IDomainEventStream events,
        IPromptLoader prompts,
        ContextAssemblerOptions? options = null,
        IModelResolver? modelResolver = null,
        IConversationStore? conversationStore = null,
        IRepositoryInstructionResolver? instructionResolver = null,
        IModelProviderInstructionResolver? providerInstructionResolver = null,
        IHybridRepositoryMemoryRetriever? repositoryMemoryRetriever = null,
        IModelRequestPreparationResolver? requestPreparationResolver = null,
        IScratchpadSessionCapabilityProvider? scratchpad = null,
        Func<CancellationToken, Task<bool>>? documentationSkillEnabled = null)
    {
        // Validate required services before retaining assembly state.
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(tokenEstimator);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(promptAppendLoader);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(prompts);

        // Validate the effective context and inspection-retention limits.
        _options = options ?? new ContextAssemblerOptions();
        _options.Conversation.Validate();

        // Require positive context capacity.
        if (_options.MaximumTokens <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        // Require positive inspection retention capacity.
        if (_options.MaximumInspectionRecords <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        // Retain the shared services and optional context resolvers.
        _evidence = evidence;
        _tokenEstimator = tokenEstimator;
        _policy = policy;
        _promptAppendLoader = promptAppendLoader;
        _prompts = prompts;
        _sanitizer = sanitizer;
        _events = events;
        _modelResolver = modelResolver;
        _conversationStore = conversationStore;
        _instructionResolver = instructionResolver;
        _repositoryMemoryRetriever = repositoryMemoryRetriever;
        _providerInstructionResolver = providerInstructionResolver;
        _requestPreparationResolver = requestPreparationResolver;
        _scratchpad = scratchpad;
        _documentationSkillEnabled = documentationSkillEnabled;
    }

    /// <inheritdoc />
    public async Task<ContextAssemblyResult> AssembleAsync(
        ContextAssemblyRequest request,
        CancellationToken cancellationToken = default)
    {
        // Validate the top-level assembly request before selecting prompt scope.
        ArgumentNullException.ThrowIfNull(request);

        // Compose host policy within the selected model's prompt scope before loading request context.
        var promptProfileId = request.PromptProfileId ?? request.DefaultModelProfileId;
        using var promptScope = _prompts.BeginModelScope(promptProfileId);
        var implementationValidation = _prompts.Get(PromptFileNames.SystemImplementationValidationWriteable);
        var stableSystemPolicy = _prompts.Get(PromptFileNames.SystemSystemPrompt)
            + Environment.NewLine + PromptAssetRenderer.RenderRepositoryInspection(_prompts, implementationValidation);
        var scratchpadPrompt = GetScratchpadPrompt();
        var systemPolicy = scratchpadPrompt is null
            ? stableSystemPolicy
            : stableSystemPolicy + Environment.NewLine + scratchpadPrompt;
        var skillGuidance = request.ToolSchemas.Any(tool => tool.Id == "invoke_skill")
            && _documentationSkillEnabled is not null
            && await _documentationSkillEnabled(cancellationToken)
                ? _prompts.Get(PromptFileNames.SystemSkillGuidance)
                : null;

        // Add skill guidance only when the documentation skill is available.
        if (skillGuidance is not null)
        {
            systemPolicy += Environment.NewLine + skillGuidance;
        }

        // Validate the task and start context assembly telemetry.
        ArgumentNullException.ThrowIfNull(request.Task);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Task.Intent);
        using var activity = _activitySource.StartActivity("context.assemble");
        activity?.SetTag("threadsmith.session.id", request.SessionId.Value.ToString("D"));
        activity?.SetTag("threadsmith.run.id", request.RunId.Value.ToString("D"));
        activity?.SetTag("threadsmith.context.phase", request.Phase.ToString());

        // Refresh evidence validity and resolve repository instructions before selecting context.
        var invalidated = await _evidence.ApplyInvalidationsAsync(
            request.SessionId,
            cancellationToken);
        activity?.SetTag("threadsmith.context.evidence.invalidated", invalidated);
        var appendSegments = await _promptAppendLoader.LoadAsync(
            new PromptAppendLoadRequest(
                request.RepositoryPath,
                _options.PromptAppendFiles,
                request.ProhibitedPaths),
            cancellationToken);
        var instructionBundle = _instructionResolver is null
            ? CreatePromptAppendBundle(request.RepositoryPath, request.WorkingScope, appendSegments)
            : await _instructionResolver.ResolveAsync(
                request.RepositoryPath,
                request.WorkingScope,
                appendSegments,
                request.ProhibitedPaths,
                request.TrustGeneration,
                cancellationToken);
        const string conversationPromptFileName = PromptFileNames.SystemConversationGuidance;
        var conversationInstructions = _prompts.Get(conversationPromptFileName);

        // Sanitize current task inputs and load bounded conversation and repository-memory state.
        var sanitizedTask = request.Task with
        {
            Intent = _sanitizer.Sanitize(request.Task.Intent),
            AcceptanceCriteria = request.Task.AcceptanceCriteria
                .Select(criterion => criterion with
                {
                    Description = _sanitizer.Sanitize(criterion.Description),
                })
                .ToArray(),
            UserConstraints = request.Task.UserConstraints?
                .Select(_sanitizer.Sanitize)
                .ToArray(),
        };
        var taskJson = Escape(JsonSerializer.Serialize(sanitizedTask));
        string[] currentTurnHostContext =
        [
            .. request.CurrentTurnHostContext.Select(_sanitizer.Sanitize),
        ];
        var additionalMessages = SanitizeAdditionalMessages(request.AdditionalMessages);
        var additionalMessageContent = RenderAdditionalMessages(additionalMessages);
        var structuredTaskStateJson = Escape(JsonSerializer.Serialize(new
        {
            sanitizedTask.AcceptanceCriteria,
            sanitizedTask.UserConstraints,
        }));
        var conversation = await CreateConversationStateAsync(
            request,
            sanitizedTask,
            cancellationToken);
        var repositoryMemory = await CreateRepositoryMemoryStateAsync(
            request,
            sanitizedTask,
            conversation,
            cancellationToken);
        var governedStateValues = new Dictionary<string, object?>
        {
            ["ConversationHistoryIncluded"] = conversation.Mode == ConversationContextMode.ConversationAware,
            ["ConversationMode"] = conversation.Mode.ToString(),
            ["CurrentTurnHostContext"] = currentTurnHostContext,
        };
        var governedState = JsonSerializer.Serialize(governedStateValues);

        // Derive the canonical tool inventory, adding receipt recovery only for eligible retained receipts.
        var receiptRecoveryTool = request.ReceiptRecoveryTool is { } recovery
            && !request.ToolSchemas.Any(schema => schema.Id == recovery.Id) ? recovery : null;
        var receiptRecoveryIncluded = receiptRecoveryTool is not null
            && ReceiptEvidenceAuthorization.Select(conversation.CreateRecentMessages(), request.SessionId, request.RepositoryPath).Count > 0;
        var toolContracts = receiptRecoveryIncluded && receiptRecoveryTool is { } includedRecovery ? request.ToolSchemas.Append(includedRecovery) : request.ToolSchemas;
        var canonicalTools = ModelToolCanonicalizer.Canonicalize(
            toolContracts.Select(schema => new ModelToolDefinition
            {
                Name = schema.Id,
                Description = schema.DescriptionResolver?.Invoke() ?? schema.Description,
                ArgumentsJsonSchema = schema.JsonSchema,
                PreferStrictArguments = schema.PreferStrictArguments,
            }));
        var requiredCapabilities = request.RequiredCapabilities with { ToolCalls = request.RequiredCapabilities.ToolCalls || receiptRecoveryIncluded };
        var toolInventoryDigest = ModelToolCanonicalizer.ComputeDigest(canonicalTools);
        IReadOnlyList<ModelContextSource> textToolSources = [];
        var toolSchemas = request.ToolTransportMode == ToolTransportMode.Text
            ? ModelToolCanonicalizer.RenderText(canonicalTools, _prompts, out textToolSources)
            : string.Empty;
        var outputSchema = _prompts.Get(PromptFileNames.SystemConversationOutput);
        var appendParts = instructionBundle.Sources.Select(source => source.Kind == RepositoryInstructionSourceKind.PromptAppend
                ? $"<project_context id=\"{Escape(source.Id)}\" version=\"{Escape(source.Version)}\">\n"
                    + Escape(source.Content)
                    + "\n</project_context>"
                : $"<repository_instruction kind=\"{source.Kind}\" id=\"{Escape(source.Id)}\" "
                    + $"path=\"{Escape(source.RelativePath)}\" version=\"{Escape(source.Version)}\" untrusted=\"true\">\n"
                    + Escape(source.Content)
                    + "\n</repository_instruction>").ToArray();
        var appendContent = string.Join('\n', appendParts);

        // Estimate fixed framing and optional context before selecting evidence.
        var tokensByCategory = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["systemPolicy"] = TokenEstimator.Estimate(systemPolicy),
            ["promptAppend"] = TokenEstimator.Estimate(appendContent),
            ["conversationInstructions"] = TokenEstimator.Estimate(conversationInstructions),
            ["task"] = TokenEstimator.Estimate(taskJson),
            ["currentTurn"] = TokenEstimator.Estimate(conversation.CurrentTurnContent),
            ["recentTurns"] = TokenEstimator.Estimate(conversation.RecentTurnsContent),
            ["conversationSummary"] = TokenEstimator.Estimate(string.Empty),
            ["retrievedMemory"] = TokenEstimator.Estimate(string.Empty),
            ["repositoryMemory"] = TokenEstimator.Estimate(repositoryMemory.Content),
            ["governedState"] = TokenEstimator.Estimate(governedState),
            ["additionalMessages"] = TokenEstimator.Estimate(additionalMessageContent),
            ["toolSchemas"] = TokenEstimator.Estimate(toolSchemas),
            ["nativeToolSchemas"] = request.ToolTransportMode == ToolTransportMode.Native
                ? TokenEstimator.Estimate(JsonSerializer.Serialize(canonicalTools))
                : 0,
            ["providerInstructions"] = 0,
            ["wireFraming"] = 0,
            ["outputSchema"] = TokenEstimator.Estimate(outputSchema),
        };
        var optionalRecoveryTokens = receiptRecoveryIncluded
            ? request.ToolTransportMode == ToolTransportMode.Native
                ? tokensByCategory["nativeToolSchemas"] - TokenEstimator.Estimate(JsonSerializer.Serialize(canonicalTools.Where(tool => tool.Name != receiptRecoveryTool?.Id)))
                : tokensByCategory["toolSchemas"] - TokenEstimator.Estimate(ModelToolCanonicalizer.RenderText(canonicalTools.Where(tool => tool.Name != receiptRecoveryTool?.Id).ToArray(), _prompts, out _))
            : 0;
        var fixedTokens = tokensByCategory.Values.Sum();
        var optionalConversationTokens = tokensByCategory["recentTurns"]
            + tokensByCategory["conversationSummary"]
            + tokensByCategory["retrievedMemory"]
            + tokensByCategory["repositoryMemory"] - repositoryMemory.RequiredTokens;
        var allowedKinds = ContextPolicy.GetAllowedKinds();
        var candidates = _evidence.QueryCandidatesAsync(
            request.SessionId, request.RunId, EvidenceArchiveOrder.ParentContext, cancellationToken: cancellationToken);
        const WorkloadClass workloadClass = WorkloadClass.General;
        var tokenBudget = _modelResolver?.MaximumInputTokenBudget ?? _options.MaximumTokens;
        var requiredFixedTokens = fixedTokens - optionalConversationTokens - optionalRecoveryTokens;

        // Stop when required context alone exceeds provisional capacity.
        if (requiredFixedTokens > tokenBudget)
        {
            throw new InvalidOperationException(
                $"Required governed framing and current input need {requiredFixedTokens} tokens but the budget is "
                + $"{tokenBudget}.");
        }

        // Select evidence under policy and budget, rechecking retained payload identity before inclusion.
        var evidenceProjections = new List<ContextEvidenceProjection>();
        var reductions = new List<string>();
        var selected = new List<Evidence>();
        var selectedTokens = 0;
        var contentHashes = new HashSet<string>(StringComparer.Ordinal);
        var instructionEvidence = new InstructionEvidenceMatcher(instructionBundle);
        var activeTurnEvidence = request.ActiveTurnEvidenceIds.ToHashSet();
        var instructionEvidenceIsSensitive = false;
        var candidateCount = 0;

        // Admit each candidate only after policy, budget, and identity checks.
        await foreach (var candidate in candidates.WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidateCount++;
            var item = candidate.Metadata;
            var tokens = item.EstimatedTokens;
            Evidence? recovered = null;
            string? omissionReason = null;

            // Exclude evidence invalidated since collection.
            if (item.IsStale)
            {
                omissionReason = item.StaleReason ?? "Evidence is stale.";
            }

            // Exclude categories outside conversation policy.
            else if (!allowedKinds.Contains(item.Kind))
            {
                omissionReason = $"{item.Kind} is excluded by context policy.";
            }

            // Avoid evidence already represented by active-turn history.
            else if (activeTurnEvidence.Contains(item.EvidenceId))
            {
                omissionReason = "Evidence is already represented by active-turn continuation or its compacted summary.";
            }

            // Check instruction overlap and remaining evidence capacity.
            else
            {
                // Load possible instruction duplicates before admitting them.
                if (instructionEvidence.MayBeIncluded(item))
                {
                    recovered = await _evidence.FindCandidateAsync(candidate, cancellationToken);

                    // Keep instruction content once while retaining its sensitivity.
                    if (recovered is not null && instructionEvidence.IsAlreadyIncluded(recovered))
                    {
                        omissionReason = "Exact file-read content is already present in the current repository instruction bundle.";
                        instructionEvidenceIsSensitive |= recovered.Sensitivity == EvidenceSensitivity.Sensitive;
                    }
                }

                // Apply duplicate and capacity checks only to eligible evidence.
                if (omissionReason is null)
                {
                    // Retain only the strongest candidate for identical content.
                    if (!contentHashes.Add(candidate.ContentHash))
                    {
                        omissionReason = "Duplicate content was reduced to its strongest evidence item.";
                    }

                    // Keep admitted evidence within provisional input capacity.
                    else if ((long)fixedTokens + selectedTokens + tokens > tokenBudget)
                    {
                        omissionReason = "Omitted to fit the selected model input-token budget.";
                    }
                }
            }

            // Recover eligible payloads and recheck their current identity.
            if (omissionReason is null)
            {
                recovered ??= await _evidence.FindCandidateAsync(candidate, cancellationToken);

                // Omit evidence whose payload is no longer available.
                if (recovered is null)
                {
                    contentHashes.Remove(candidate.ContentHash);
                    omissionReason = "Evidence payload is no longer retained.";
                }

                // Reject changes in ownership, policy eligibility, or content.
                else if (recovered.IsStale
                    || recovered.SessionId != request.SessionId
                    || (recovered.RunId is { } runId && runId != request.RunId)
                    || !allowedKinds.Contains(recovered.Kind)
                    || EvidenceSelection.Candidate(recovered).ContentHash != candidate.ContentHash)
                {
                    contentHashes.Remove(candidate.ContentHash);
                    omissionReason = "Evidence changed during context selection.";
                }

                // Use the verified current evidence payload.
                else
                {
                    item = recovered;
                }
            }

            // Record each omission before examining the next candidate.
            if (omissionReason is not null)
            {
                evidenceProjections.Add(new ContextEvidenceProjection(
                    item.EvidenceId,
                    item.Kind.ToString(),
                    Included: false,
                    omissionReason,
                    tokens,
                    item.IsStale));
                reductions.Add($"{item.EvidenceId.Value:D}: {omissionReason}");
                continue;
            }

            // Retain admitted evidence with its token and inspection records.
            selected.Add(item);
            selectedTokens += tokens;
            evidenceProjections.Add(new ContextEvidenceProjection(
                item.EvidenceId,
                item.Kind.ToString(),
                Included: true,
                $"Included by context policy with relevance {item.Relevance:F2}.",
                tokens,
                IsStale: false));
        }

        // Reserve aggregate image capacity for current and selected evidence.
        conversation.ReduceHistoricalImages(
            additionalMessages.SelectMany(message => message.Content)
                .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image && part.Image is not null)
                .Select(part => part.Image!)
                .Concat(selected.SelectMany(item => item.Images))
                .Concat(request.ContinuationImages));
        tokensByCategory["recentTurns"] = TokenEstimator.Estimate(conversation.RecentTurnsContent);

        // Resolve the model from admitted sensitivity and repeat assembly if its prompt assets differ.
        var constraints = request.ModelConstraints with
        {
            ContainsSensitiveData = request.ModelConstraints.ContainsSensitiveData
                || selected.Any(item => item.Sensitivity == EvidenceSensitivity.Sensitive)
                || instructionEvidenceIsSensitive
                || conversation.ContainsSensitiveData
                || repositoryMemory.ContainsSensitiveData,
        };
        var modelResolution = _modelResolver?.Resolve(
            workloadClass,
            requiredCapabilities,
            constraints,
            request.DefaultModelProfileId);

        // Re-render when model selection changes the receiving prompt assets.
        if (modelResolution is { } resolved && resolved.ProfileId != promptProfileId
            && !_prompts.HasSameModelPrompts(promptProfileId, resolved.ProfileId))
        {
            // Stop repeated profile selection rather than recursing indefinitely.
            if (request.AttemptedPromptProfiles.Contains(resolved.ProfileId))
            {
                throw new InvalidOperationException("Model selection repeated while resolving model-specific prompt capacity.");
            }

            return await AssembleAsync(
                request with
                {
                    PromptProfileId = resolved.ProfileId,
                    AttemptedPromptProfiles = request.AttemptedPromptProfiles.Append(resolved.ProfileId).ToHashSet(),
                },
                cancellationToken);
        }

        // Resolve provider framing and the selected model's actual input budget.
        var providerInstructions = modelResolution is null
            ? null
            : _providerInstructionResolver?.Resolve(modelResolution.ProfileId);
        tokensByCategory["providerInstructions"] = providerInstructions is null
            ? 0
            : TokenEstimator.Estimate(providerInstructions.Content);
        tokenBudget = ResolveInputTokenBudget(modelResolution, _options.MaximumTokens);

        // Render the provisional complete request for final capacity reduction.
        var evidenceContent = BuildEvidenceContent(selected, out var evidenceSources);
        var modelInput = BuildModelInput(
            systemPolicy,
            appendContent,
            conversationInstructions,
            taskJson,
            conversation,
            repositoryMemory,
            governedState,
            evidenceContent,
            toolSchemas,
            outputSchema,
            additionalMessageContent);
        var totalTokens = EstimateCompleteInputTokens(modelInput, evidenceContent);

        // Reduce optional history and memory before dropping evidence, remeasuring prepared wire input each time.
        while (totalTokens > tokenBudget
            && (conversation.CanReduce || repositoryMemory.CanReduce || selected.Count > 0))
        {
            // Drop optional history or memory before removing selected evidence.
            if (conversation.TryReduce() || repositoryMemory.TryReduce())
            {
                // Remove receipt recovery when no authorized historical receipts remain.
                if (receiptRecoveryIncluded && ReceiptEvidenceAuthorization.Select(conversation.CreateRecentMessages(), request.SessionId, request.RepositoryPath).Count == 0)
                {
                    receiptRecoveryIncluded = false;
                    canonicalTools = ModelToolCanonicalizer.Canonicalize(canonicalTools.Where(tool => tool.Name != receiptRecoveryTool?.Id));
                    toolInventoryDigest = ModelToolCanonicalizer.ComputeDigest(canonicalTools);
                    toolSchemas = request.ToolTransportMode == ToolTransportMode.Text
                        ? ModelToolCanonicalizer.RenderText(canonicalTools, _prompts, out textToolSources) : string.Empty;
                    tokensByCategory["toolSchemas"] = TokenEstimator.Estimate(toolSchemas);
                    tokensByCategory["nativeToolSchemas"] = request.ToolTransportMode == ToolTransportMode.Native
                        ? TokenEstimator.Estimate(JsonSerializer.Serialize(canonicalTools)) : 0;
                }

                // Rebuild and remeasure the reduced request before continuing.
                modelInput = BuildModelInput(
                    systemPolicy,
                    appendContent,
                    conversationInstructions,
                    taskJson,
                    conversation,
                    repositoryMemory,
                    governedState,
                    evidenceContent,
                    toolSchemas,
                    outputSchema,
                    additionalMessageContent);
                totalTokens = EstimateCompleteInputTokens(modelInput, evidenceContent);
                continue;
            }

            // Remove the last selected evidence item after optional reductions stop.
            var removed = selected[^1];
            selected.RemoveAt(selected.Count - 1);
            var projectionIndex = evidenceProjections.FindIndex(
                item => item.EvidenceId == removed.EvidenceId);
            const string reason = "Omitted during final reduction to include request framing within the token budget.";

            // Keep the inspection record aligned with the removed evidence.
            if (projectionIndex >= 0)
            {
                evidenceProjections[projectionIndex] = evidenceProjections[projectionIndex] with
                {
                    Included = false,
                    Rationale = reason,
                };
            }

            reductions.Add($"{removed.EvidenceId.Value:D}: {reason}");
            evidenceContent = BuildEvidenceContent(selected, out evidenceSources);
            modelInput = BuildModelInput(
                systemPolicy,
                appendContent,
                conversationInstructions,
                taskJson,
                conversation,
                repositoryMemory,
                governedState,
                evidenceContent,
                toolSchemas,
                outputSchema,
                additionalMessageContent);
            totalTokens = EstimateCompleteInputTokens(modelInput, evidenceContent);
        }

        // Measure the exact provider-prepared framing after each reduction.
        int EstimateCompleteInputTokens(string currentModelInput, string currentEvidenceContent)
        {
            // Build structured messages for the current evidence selection.
            var currentMessages = BuildStructuredMessages(
                systemPolicy,
                appendContent,
                conversationInstructions,
                structuredTaskStateJson,
                conversation,
                repositoryMemory,
                governedState,
                currentEvidenceContent,
                toolSchemas,
                outputSchema,
                additionalMessages,
                selected);

            // Include tools, output reserve, and provider instructions in the estimate.
            var stablePrefixCount = Math.Min(3, currentMessages.Count);
            var currentEstimate = ModelWireEstimator.Estimate(
                currentMessages,
                canonicalTools,
                request.ToolTransportMode,
                stablePrefixCount,
                modelResolution?.EffectiveRequestOutputTokenReserve ?? 0,
                providerInstructions,
                _prompts);
            var prepared = PrepareWire(currentModelInput, currentMessages, currentEstimate, null);
            return prepared.WireInputTokens;
        }

        // Use the existing provider preparation boundary for all wire estimates.
        ModelWireEstimate PrepareWire(
            string input,
            IReadOnlyList<ModelMessage> requestMessages,
            ModelWireEstimate estimate,
            ModelRequestLayout? requestLayout)
        {
            // Keep the neutral estimate when no selected preparation path exists.
            if (_requestPreparationResolver is null || modelResolution is null)
            {
                return estimate;
            }

            // Prepare the same selected profile and tool inventory as the request.
            var candidate = _requestPreparationResolver.Prepare(new ModelStreamRequest
            {
                RunId = request.RunId,
                Input = input,
                ResolvedProfileId = modelResolution.ProfileId,
                MaximumOutputTokens = modelResolution.EffectiveRequestOutputTokenReserve,
                ReasoningLevel = modelResolution.DefaultReasoningLevel,
                IncludeReasoningText = false,
                Messages = requestMessages,
                Tools = canonicalTools,
                ToolTransportMode = request.ToolTransportMode,
                ProviderInstructions = providerInstructions,
                Layout = requestLayout,
                WireEstimate = estimate,
            });
            return candidate.WireEstimate ?? estimate;
        }

        // Stop if required framing still cannot fit after reductions.
        if (totalTokens > tokenBudget)
        {
            throw new InvalidOperationException(
                $"Governed request framing requires {totalTokens} tokens but the budget is "
                + $"{tokenBudget}.");
        }

        // Update inspection estimates from the final retained context.
        tokensByCategory["currentTurn"] = TokenEstimator.Estimate(conversation.CurrentTurnContent);
        tokensByCategory["recentTurns"] = TokenEstimator.Estimate(conversation.RecentTurnsContent);
        tokensByCategory["conversationSummary"] = TokenEstimator.Estimate(string.Empty);
        tokensByCategory["retrievedMemory"] = TokenEstimator.Estimate(string.Empty);
        tokensByCategory["repositoryMemory"] = TokenEstimator.Estimate(repositoryMemory.Content);
        tokensByCategory["evidence"] = TokenEstimator.Estimate(evidenceContent);
        tokensByCategory["assemblyOverhead"] = Math.Max(
            0,
            totalTokens - tokensByCategory.Values.Sum());
        string[] modelRationale = modelResolution is null
            ? []
            :
            [
                .. modelResolution.Rationale,
                .. modelResolution.AppliedHints.Select(hint =>
                            $"Applied hint {hint.Source}: {hint.Reason}"),
                .. modelResolution.IgnoredHints.Select(hint =>
                            $"Ignored hint {hint.Source}: {hint.Reason}"),
            ];

        // Record the exact prompt assets used by the assembled request.
        var promptAssets = new List<PromptAssetReference>
        {
            CreateAssetReference("host:stable-policy", PromptFileNames.SystemSystemPrompt, 0, _prompts.Get(PromptFileNames.SystemSystemPrompt)),
            CreateAssetReference("host:repository-inspection", PromptFileNames.SystemRepositoryInspection, 1, _prompts.Get(PromptFileNames.SystemRepositoryInspection)),
            CreateAssetReference("host:implementation-validation", PromptFileNames.SystemImplementationValidationWriteable, 2, implementationValidation),
        };

        // Record scratchpad guidance only when it was included.
        if (scratchpadPrompt is not null)
        {
            promptAssets.Add(CreateAssetReference(
                "host:scratchpad",
                PromptFileNames.SystemScratchpad,
                promptAssets.Count,
                scratchpadPrompt));
        }

        // Record skill guidance only when it was included.
        if (skillGuidance is not null)
        {
            promptAssets.Add(CreateAssetReference(
                "host:skill-guidance",
                PromptFileNames.SystemSkillGuidance,
                promptAssets.Count,
                skillGuidance));
        }

        // Append repository and conversation asset identities in request order.
        var instructionAssetOffset = promptAssets.Count;
        promptAssets.AddRange(instructionBundle.Sources.Select(source => new PromptAssetReference(
            source.Id,
            source.Version,
            source.RelativePath,
            source.Position + instructionAssetOffset,
            source.Content.Length)));
        promptAssets.Add(CreateAssetReference(
            "host:conversation-guidance",
            conversationPromptFileName,
            promptAssets.Count,
            conversationInstructions));

        // Build the final structured messages and source ranges.
        var messages = BuildStructuredMessages(
            systemPolicy,
            appendContent,
            conversationInstructions,
            structuredTaskStateJson,
            conversation,
            repositoryMemory,
            governedState,
            evidenceContent,
            toolSchemas,
            outputSchema,
            additionalMessages,
            selected);
        var stablePrefixMessageCount = Math.Min(3, messages.Count);
        var sourcePosition = 0;
        var instructionSources = instructionBundle.Sources.Select((source, index) =>
        {
            var range = new ModelContextSource(
                source.Kind == RepositoryInstructionSourceKind.PromptAppend ? "Appended prompts" : "Repository instructions",
                source.RelativePath,
                sourcePosition,
                appendParts[index].Length);
            sourcePosition += appendParts[index].Length + 1;
            return range;
        }).ToArray();

        // Attach source ranges according to each governed section.
        messages = messages.Select(message => message.SectionId switch
        {
            // Attach instruction asset ranges to their owning message.
            "repository-instructions" => message with { Sources = Array.AsReadOnly(instructionSources) },

            // Attach the included memory entries to the memory message.
            "repository-memory" => message with { Sources = repositoryMemory.CreateSources(message.GetModelVisibleContent()) },

            // Map task state, evidence, tools, and output requirements separately.
            "governed-request-state" => message with
            {
                Sources = CreateSources(
                    message.GetModelVisibleContent(),
                    [
                        ("Task and governed state", "Task", $"<task_state>{structuredTaskStateJson}</task_state>"),
                        ("Task and governed state", "Governed state", $"<governed_state>{Escape(governedState)}</governed_state>"),
                        ("Evidence", "Included evidence", string.IsNullOrWhiteSpace(evidenceContent) ? string.Empty : $"<evidence_set>{evidenceContent}</evidence_set>"),
                        ("Tools", "Text tool definitions", string.IsNullOrWhiteSpace(toolSchemas) ? string.Empty : $"<available_tools>{toolSchemas}</available_tools>"),
                        ("Output contract", "Required output", $"<required_output>{Escape(outputSchema)}</required_output>"),
                    ]),
            },

            // Preserve source metadata for all other messages.
            _ => message,
        }).ToArray();

        // Expand nested evidence and tool ranges within governed state.
        messages = messages.Select(message => message.SectionId == "governed-request-state" ? message with
        {
            // Map evidence and tool subranges to their owning section offsets.
            Sources = Array.AsReadOnly(message.Sources.SelectMany(source => source.Label switch
            {
                // Offset individual evidence ranges past the section wrapper.
                "Included evidence" => evidenceSources.Select(item => item with { Start = item.Start + source.Start + "<evidence_set>".Length }),

                // Offset tool definition ranges past the tool wrapper.
                "Text tool definitions" => textToolSources.Select(item => item with { Start = item.Start + source.Start + "<available_tools>".Length }),

                // Keep already complete source ranges unchanged.
                _ => [source],
            }).ToArray()),
        } : message).ToArray();

        // Preserve visible image metadata in canonical message identities.
        var canonicalMessages = messages.Select(message =>
        {
            var content = message.Content.Any(part => part.IsModelVisible && part.Image is not null)
                ? JsonSerializer.Serialize(message.Content.Where(part => part.IsModelVisible))
                : message.GetModelVisibleContent();
            return new CanonicalMessage(message.Role, message.SectionId, message.ToolCallId, message.ToolName, content);
        }).ToArray();

        // Bind canonical message and tool identities to the cache layout before final wire admission.
        var stablePrefixDigest = ComputeMessageDigest(
            canonicalMessages.Take(stablePrefixMessageCount),
            providerInstructions);
        var cacheFamily = $"layout-v{ModelRequestLayout.CurrentVersion}:"
            + $"{stablePrefixDigest}:{instructionBundle.Digest}:{toolInventoryDigest}";
        var layout = new ModelRequestLayout
        {
            CacheFamily = cacheFamily,
            StablePrefixDigest = stablePrefixDigest,
            StablePrefixMessageCount = stablePrefixMessageCount,
            Segments = CreateCanonicalSegments(canonicalMessages, providerInstructions),
        };
        var wireEstimate = ModelWireEstimator.Estimate(
            messages,
            canonicalTools,
            request.ToolTransportMode,
            stablePrefixMessageCount,
            modelResolution?.EffectiveRequestOutputTokenReserve ?? 0,
            providerInstructions,
            _prompts);
        wireEstimate = PrepareWire(modelInput, messages, wireEstimate, layout);

        // Check the final structured wire input before returning context.
        if (wireEstimate.WireInputTokens > tokenBudget)
        {
            throw new InvalidOperationException(
                $"Structured provider wire input requires {wireEstimate.WireInputTokens} tokens but the budget is "
                + $"{tokenBudget}.");
        }

        // Calculate advisory pressure and freeze the inspection projection.
        totalTokens = wireEstimate.WireInputTokens;
        var effectiveContextWindow = modelResolution?.ContextWindow ?? _options.MaximumTokens;
        var pressureTokens = ModelWireEstimator.EstimatePressureInputTokens(totalTokens, messages, modelResolution?.ModelId);
        var contextPressurePercent = pressureTokens * 100d / effectiveContextWindow;
        var compactionRecommended = contextPressurePercent
            >= _options.Conversation.CompactionPressurePercent;
        var inspection = new ContextInspectionProjection
        {
            RunId = request.RunId,
            Phase = request.Phase,
            EstimatedTokens = totalTokens,
            TokenBudget = tokenBudget,
            TokensByCategory = new ReadOnlyDictionary<string, int>(
                tokensByCategory.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    StringComparer.Ordinal)),
            Evidence = evidenceProjections,
            PromptAssets = promptAssets,
            ModelProfileId = modelResolution?.ProfileId,
            ModelRationale = modelRationale,
            Reductions = [.. conversation.Reductions, .. repositoryMemory.Reductions, .. reductions],
            ConversationMode = conversation.Mode,
            ConversationModeSource = conversation.ModeSource,
            CurrentMessageId = request.CurrentMessageId,
            ConversationSummaryVersion = null,
            CompactedThroughMessageSequence = null,
            ConversationItems = conversation.CreateProjections(),
            RepositoryMemoryItems = repositoryMemory.CreateProjections(),
            ShowMemoryOutput = request.RepositoryMemoryOptions?.ShowMemoryOutput ?? true,
            RepositoryMemorySearch = repositoryMemory.SearchDetails,
            ContextPressurePercent = contextPressurePercent,
            CompactionRecommended = compactionRecommended,
            CompactionRationale = compactionRecommended
                ? $"Context pressure reached {_options.Conversation.CompactionPressurePercent}% of the selected model window."
                : "No compaction pressure threshold was reached.",
            RequestLayoutVersion = layout.Version,
            CacheFamily = layout.CacheFamily,
            StablePrefixDigest = layout.StablePrefixDigest,
            ToolInventoryDigest = toolInventoryDigest,
            InstructionBundleDigest = instructionBundle.Digest,
            LogicalTokens = wireEstimate.LogicalTokens,
            WireInputTokens = wireEstimate.WireInputTokens,
            StablePrefixTokens = wireEstimate.StablePrefixTokens,
            NativeToolTokens = wireEstimate.NativeToolTokens,
            TextToolTokens = wireEstimate.TextToolTokens,
            FramingTokens = wireEstimate.FramingTokens,
            ProviderInstructionTokens = wireEstimate.ProviderInstructionTokens,
            ToolTransportMode = request.ToolTransportMode.ToString(),
        };

        // Retain a bounded inspection snapshot before publishing assembly telemetry and the result.
        lock (_gate)
        {
            _inspections[request.RunId] = ContextInspectionSnapshots.Copy(inspection);

            // Replace the previous retention position for this run.
            if (_inspectionNodes.Remove(request.RunId, out var existingNode))
            {
                _inspectionOrder.Remove(existingNode);
            }

            _inspectionNodes[request.RunId] = _inspectionOrder.AddLast(request.RunId);

            // Evict oldest inspection and memory-display state together.
            while (_inspections.Count > _options.MaximumInspectionRecords)
            {
                var oldest = _inspectionOrder.First
                    ?? throw new InvalidOperationException("Inspection retention state is inconsistent.");
                _inspectionOrder.RemoveFirst();
                _inspectionNodes.Remove(oldest.Value);
                _inspections.Remove(oldest.Value);
                _displayedMemories.Remove(oldest.Value);
            }
        }

        // Publish bounded token, evidence, and reduction measurements.
        _estimatedTokens.Record(totalTokens, new KeyValuePair<string, object?>(
            "threadsmith.context.phase",
            request.Phase.ToString()));
        _evidenceCount.Record(selected.Count, new KeyValuePair<string, object?>(
            "threadsmith.context.phase",
            request.Phase.ToString()));
        var reductionCount = reductions.Count + conversation.Reductions.Count + repositoryMemory.Reductions.Count;

        // Record reductions only when context items were removed.
        if (reductionCount > 0)
        {
            _reductions.Add(reductionCount, new KeyValuePair<string, object?>(
                "threadsmith.context.phase",
                request.Phase.ToString()));
        }

        // Complete assembly telemetry and publish a detached inspection snapshot.
        activity?.SetTag("threadsmith.context.estimated_tokens", totalTokens);
        activity?.SetTag("threadsmith.context.evidence.included", selected.Count);
        activity?.SetTag("threadsmith.context.evidence.omitted", candidateCount - selected.Count);
        activity?.SetStatus(ActivityStatusCode.Ok);
        await _events.PublishAsync(
            new ContextAssembled(request.SessionId, DateTimeOffset.UtcNow, ContextInspectionSnapshots.Copy(inspection)),
            cancellationToken);
        return new ContextAssemblyResult(
            modelInput,
            workloadClass,
            requiredCapabilities,
            constraints,
            modelResolution,
            inspection,
            messages,
            layout,
            wireEstimate,
            toolInventoryDigest,
            instructionBundle.Digest,
            providerInstructions,
            repositoryMemory.CreateInclusions(),
            repositoryMemory.ConceptResolutionPending);
    }

    /// <inheritdoc />
    public ContextInspectionProjection? GetInspection(RunId runId)
    {
        // Read and refresh the retention position under the inspection gate.
        lock (_gate)
        {
            // Mark the requested inspection as recently used.
            if (_inspectionNodes.TryGetValue(runId, out var node))
            {
                _inspectionOrder.Remove(node);
                _inspectionNodes[runId] = _inspectionOrder.AddLast(runId);
            }

            return _inspections.TryGetValue(runId, out var inspection)
                ? ContextInspectionSnapshots.Copy(inspection)
                : null;
        }
    }

    /// <inheritdoc />
    public Task UpdateActiveTurnInspectionAsync(
        SessionId sessionId,
        RunId runId,
        ActiveTurnCompactionInspectionProjection activeTurn,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activeTurn);
        return UpdateInspectionAsync(
            sessionId,
            runId,
            inspection => inspection with { ActiveTurnCompaction = activeTurn },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task UpdateVisibleSourceFrontierInspectionAsync(
        SessionId sessionId,
        RunId runId,
        VisibleSourceFrontierInspectionProjection visibleSourceFrontier,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(visibleSourceFrontier);
        return UpdateInspectionAsync(
            sessionId,
            runId,
            inspection => inspection with { VisibleSourceFrontier = visibleSourceFrontier },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task UpdateRepositoryMemoryDispatchInspectionAsync(
        SessionId sessionId,
        RunId runId,
        RepositoryMemoryDispatchInspection dispatch,
        CancellationToken cancellationToken = default)
    {
        // Record the detached dispatch receipt before selecting display additions.
        ArgumentNullException.ThrowIfNull(dispatch);
        await UpdateInspectionAsync(
            sessionId,
            runId,
            inspection => inspection with { RepositoryMemoryDispatch = dispatch with { Inclusions = dispatch.Inclusions.ToArray() } },
            cancellationToken);

        // Select newly submitted memory revisions under the inspection gate.
        RepositoryMemoryContextItemProjection[] additions = [];
        lock (_gate)
        {
            // Display memory only when a retained inspection permits it.
            if (_inspections.TryGetValue(runId, out var inspection) && inspection.ShowMemoryOutput)
            {
                // Create display tracking only for a run that needs it.
                if (!_displayedMemories.TryGetValue(runId, out var displayed))
                {
                    displayed = [];
                    _displayedMemories.Add(runId, displayed);
                }

                var submitted = dispatch.Inclusions.ToHashSet();
                additions = [.. inspection.RepositoryMemoryItems.Where(item => item.Included
                    && submitted.Contains(new(item.Id, item.Revision)) && displayed.Add(JsonSerializer.Serialize(new { item.Id, item.Revision, item.Text, item.Ownership })))];
            }
        }

        // Publish only memory additions not already shown for this run.
        if (additions.Length > 0)
        {
            await _events.PublishAsync(new MemoriesIncluded(sessionId, DateTimeOffset.UtcNow, runId, additions), cancellationToken);
        }
    }

    /// <inheritdoc />
    public void InvalidateInspections()
    {
        // Clear inspection and display state as one synchronized operation.
        lock (_gate)
        {
            _inspections.Clear();
            _displayedMemories.Clear();
            _inspectionOrder.Clear();
            _inspectionNodes.Clear();
        }
    }

    private async Task UpdateInspectionAsync(
        SessionId sessionId,
        RunId runId,
        Func<ContextInspectionProjection, ContextInspectionProjection> update,
        CancellationToken cancellationToken)
    {
        // Validate the update and honor cancellation before changing retained state.
        ArgumentNullException.ThrowIfNull(update);
        cancellationToken.ThrowIfCancellationRequested();

        // Replace an existing inspection under its retention gate.
        ContextInspectionProjection? updated = null;
        lock (_gate)
        {
            // Update only runs with a retained inspection.
            if (_inspections.TryGetValue(runId, out var inspection))
            {
                updated = update(inspection);
                _inspections[runId] = updated;

                // Move the updated inspection to the newest retention position.
                if (_inspectionNodes.TryGetValue(runId, out var node))
                {
                    _inspectionOrder.Remove(node);
                    _inspectionNodes[runId] = _inspectionOrder.AddLast(runId);
                }
            }
        }

        // Publish a detached snapshot only after a retained inspection changed.
        if (updated is not null)
        {
            await _events.PublishAsync(
                new ContextAssembled(sessionId, DateTimeOffset.UtcNow, ContextInspectionSnapshots.Copy(updated)),
                cancellationToken);
        }
    }

    private async Task<ConversationAssemblyState> CreateConversationStateAsync(
        ContextAssemblyRequest request,
        TaskSpecification task,
        CancellationToken cancellationToken)
    {
        // Load payload-free selection state and resolve the effective history mode.
        var recentCutoff = DateTimeOffset.UtcNow - _options.Conversation.RecentTurnMaximumAge;
        var state = _conversationStore is null
            ? new ConversationStateSnapshot { SessionId = request.SessionId }
            : await _conversationStore.GetSelectionSnapshotAsync(
                request.SessionId, recentCutoff, request.ConversationModeOverride, request.CurrentMessageId, cancellationToken);
        var mode = request.ConversationModeOverride
            ?? (_conversationStore is null ? _options.Conversation.Mode : state.Mode);
        var modeSource = request.ConversationModeOverride is not null
            ? request.ConversationModeSource ?? "session-override"
            : _conversationStore is null ? "configuration" : "session-state";
        var current = request.CurrentMessageId is { } currentId
            ? state.Messages.FirstOrDefault(message => message.Id == currentId)
            : null;

        // Select complete prior turns without including the active run.
        ConversationMessage[] allPriorMessages =
        [
            .. state.Messages.Where(message =>
                message.RunId != request.RunId
                && (request.CurrentMessageId is null || message.Id != request.CurrentMessageId)),
        ];
        var priorMessages = allPriorMessages.Where(message =>
            message.OccurredAt >= recentCutoff);
        var turns = mode == ConversationContextMode.ConversationAware
            ? CreateCompleteTurns(priorMessages, state.Messages).TakeLast(_options.Conversation.RecentTurnCount).ToArray()
            : [];
        var selectedIds = turns.SelectMany(turn => turn).Select(message => message.Id).ToHashSet();

        // Include the current user message in the hydration set.
        if (current is not null)
        {
            selectedIds.Add(current.Id);
        }

        // Hydrate only selected message identities after determining the complete recent-turn window.
        var selected = _conversationStore is null || selectedIds.Count == 0
            ? []
            : (await _conversationStore.GetMessagesAsync(request.SessionId, selectedIds, cancellationToken))
                .ToDictionary(message => message.Id);

        // Use the hydrated current payload when it remains available.
        if (current is not null && selected.TryGetValue(current.Id, out var loadedCurrent))
        {
            current = loadedCurrent;
        }

        // Build current-turn state independently of optional prior history.
        var currentContent = _sanitizer.Sanitize(current?.Content ?? task.Intent);
        var assembly = new ConversationAssemblyState(
            mode,
            modeSource,
            currentContent,
            current?.Sensitivity == ConversationSensitivity.Sensitive)
        { CurrentImages = current?.Images ?? [] };

        // Add bounded recent history only in conversation-aware mode.
        if (mode == ConversationContextMode.ConversationAware)
        {
            // Record age exclusions without hydrating old message bodies.
            foreach (var message in allPriorMessages.Where(message =>
                message.OccurredAt < recentCutoff))
            {
                assembly.AddExcludedMessage(message, "Message is outside the hot recent-turn age window.");
            }

            // Retain the selected complete turns with available payloads.
            foreach (var turn in turns)
            {
                assembly.AddRecentTurn(turn.Select(message => selected.GetValueOrDefault(message.Id) ?? message).ToArray());
            }

            // Remove oldest complete turns until the recent-history budget fits.
            while (TokenEstimator.Estimate(assembly.RecentTurnsContent)
                > _options.Conversation.RecentTurnTokens
                && assembly.RemoveOldestRecentTurn("Omitted oldest complete turn to fit the recent-turn budget."))
            {
            }
        }

        // Keep prior messages out of modes that do not admit raw history.
        else
        {
            // Record each excluded prior message for inspection.
            foreach (var message in allPriorMessages)
            {
                assembly.AddExcludedMessage(
                    message,
                    $"Raw prior messages are excluded by {mode} mode.");
            }
        }

        // Historical automatic snapshots are archive metadata, never a current prompt source.
        // Model-generated active-turn compaction remains owned by ActiveTurnCompaction.
        return assembly;
    }

    private async Task<RepositoryMemoryAssemblyState> CreateRepositoryMemoryStateAsync(
        ContextAssemblyRequest request,
        TaskSpecification task,
        ConversationAssemblyState conversation,
        CancellationToken cancellationToken)
    {
        // Prepare separate guidance and capacity for repository memory.
        var assembly = new RepositoryMemoryAssemblyState(
            2_000,
            _prompts.Get(PromptFileNames.SystemRepositoryMemoryGuidance),
            _prompts.Get(PromptFileNames.SystemStandingPreferenceGuidance));

        // Skip retrieval when services, policy, or stateless mode prohibit memory.
        if (_repositoryMemoryRetriever is null || !request.RepositoryMemoriesEnabled
            || conversation.Mode == ConversationContextMode.Stateless)
        {
            return assembly;
        }

        // Retrieve memory through the shared repository-scoped path.
        var repositoryIdentity = string.IsNullOrWhiteSpace(request.RepositoryIdentity)
            ? RepositoryIdentity.Create(request.RepositoryPath) : request.RepositoryIdentity;
        var retrieval = await _repositoryMemoryRetriever.RetrieveAsync(
            new RepositoryMemoryRetrievalRequest
            {
                RepositoryIdentity = repositoryIdentity,
                UserTurnId = request.RunId,
                CurrentInstruction = _sanitizer.Sanitize(request.RepositoryMemoryCurrentInstruction ?? conversation.CurrentTurnContent),
                TaskIntent = task.Intent,
                Options = request.RepositoryMemoryOptions ?? new RepositoryMemoryOptions(),
                Concepts = request.RepositoryMemoryConcepts,
                IntentConcepts = request.MemoryIntentConcepts,
                IntentEpoch = request.MemoryIntentEpoch,
            },
            cancellationToken);

        // Include standing preferences independently of situational ranking.
        foreach (var entry in retrieval.StandingPreferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            assembly.AddStandingPreference(entry with { Text = _sanitizer.Sanitize(entry.Text) });
        }

        // Budget situational memories separately from the standing preferences retained above.
        foreach (var candidate in retrieval.Selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sanitized = candidate with { Entry = candidate.Entry with { Text = _sanitizer.Sanitize(candidate.Entry.Text) } };
            var tokens = assembly.EstimateAddition(sanitized);

            // Record candidates that exceed the situational memory budget.
            if (!assembly.TryAdd(sanitized, tokens))
            {
                assembly.AddExcluded(sanitized, "Omitted to fit the repository-memory token budget.", tokens);
            }
        }

        // Preserve retrieval status and cache diagnostics for inspection.
        assembly.ConceptResolutionPending = retrieval.ConceptResolutionPending;
        assembly.SearchDetails = retrieval.SearchDetails;
        assembly.Reductions.AddRange(retrieval.Diagnostics);
        assembly.Reductions.Add($"Memory query cache reused: {retrieval.QueryEmbeddingCacheHit}; ranking cache reused: {retrieval.RankingCacheHit}.");
        return assembly;
    }

    private static int ResolveInputTokenBudget(ModelResolution? resolution, int fallbackBudget)
    {
        // Use configured capacity when no model resolution is available.
        if (resolution is null)
        {
            return fallbackBudget;
        }

        var requestOutputTokenReserve = resolution.EffectiveRequestOutputTokenReserve;

        // Retain compatibility with profiles that specify only input capacity.
        if (resolution.ContextWindow > 0
            && resolution.MaximumOutputTokens == 0
            && requestOutputTokenReserve == 0)
        {
            return resolution.ContextWindow;
        }

        // Reject inconsistent context or output reserve limits.
        if (resolution.ContextWindow <= 0
            || resolution.MaximumOutputTokens <= 0
            || resolution.MaximumOutputTokens > resolution.ContextWindow
            || requestOutputTokenReserve <= 0
            || requestOutputTokenReserve >= resolution.ContextWindow
            || requestOutputTokenReserve > resolution.MaximumOutputTokens)
        {
            throw new InvalidOperationException(
                "The selected model profile has an invalid context or output-token capacity.");
        }

        return resolution.ContextWindow - requestOutputTokenReserve;
    }

    private static List<IReadOnlyList<ConversationMessage>> CreateCompleteTurns(
        IEnumerable<ConversationMessage> messages,
        IReadOnlyList<ConversationMessage> archive)
    {
        // Track chronological user requests and matching assistant receipts by run.
        ConversationMessage[] ordered = [.. messages.OrderBy(message => message.Sequence)];
        var turns = new List<IReadOnlyList<ConversationMessage>>();
        var pendingTurns = new Dictionary<RunId, List<ConversationMessage>>();
        var includedRuns = new HashSet<RunId>();

        // Build complete turns while preserving overlapping run ownership.
        foreach (var message in ordered)
        {
            // Collect user messages for the owning run.
            if (message.Role == ConversationRole.User)
            {
                // Append steering to an existing pending turn.
                if (pendingTurns.TryGetValue(message.RunId, out var pending))
                {
                    pending.Add(message);
                }

                // Start a pending turn for a new run identity.
                else
                {
                    pendingTurns[message.RunId] = [message];
                }
            }

            // Attach assistant receipts only to their matching pending turn.
            else if (message.Role == ConversationRole.Assistant
                && pendingTurns.TryGetValue(message.RunId, out var turn))
            {
                // Overlapping runs may finish in a different order from their requests.
                // A governed run can emit several receipts before its final response.
                if (includedRuns.Add(message.RunId))
                {
                    turns.Add(turn);
                }

                turn.Add(message);
            }
        }

        // Older clones assigned a different run id to every copied message. Retain their
        // original adjacent pairs only when neither side has a counterpart anywhere in the
        // archive; filtering the current/expired messages cannot create legacy eligibility.
        HashSet<RunId> userRuns = [.. archive.Where(message => message.Role == ConversationRole.User)
            .Select(message => message.RunId)];
        HashSet<RunId> assistantRuns = [.. archive.Where(message => message.Role == ConversationRole.Assistant)
            .Select(message => message.RunId)];

        // Recover only eligible adjacent pairs from legacy cloned history.
        for (var index = 0; index + 1 < ordered.Length; index++)
        {
            var user = ordered[index];
            var assistant = ordered[index + 1];

            // Require a legacy adjacent pair with no matching run counterpart.
            if (user.Role == ConversationRole.User
                && assistant.Role == ConversationRole.Assistant
                && assistant.Sequence == user.Sequence + 1
                && user.SchemaVersion == 1
                && assistant.SchemaVersion == 1
                && !assistantRuns.Contains(user.RunId)
                && !userRuns.Contains(assistant.RunId))
            {
                turns.Add([user, assistant]);
            }
        }

        return [.. turns.OrderBy(turn => turn[^1].Sequence)];
    }

    private static PromptAssetReference CreateAssetReference(
        string id,
        string source,
        int position,
        string content)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return new PromptAssetReference(id, $"sha256:{hash}", source, position, content.Length);
    }

    private static string BuildEvidenceContent(IReadOnlyList<Evidence> selected, out IReadOnlyList<ModelContextSource> sources)
    {
        // Render escaped evidence with stable content and provenance identities.
        var parts = selected.Select(item =>
        {
            var digest = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(item.Content)));
            var sourcePath = item.Provenance.SourcePath is null
                ? string.Empty
                : $" path=\"{Escape(item.Provenance.SourcePath)}\"";
            var revision = item.Provenance.RepositoryRevision is null
                ? string.Empty
                : $" revision=\"{Escape(item.Provenance.RepositoryRevision)}\"";
            var invocation = item.Provenance.ToolInvocationId is null
                ? string.Empty
                : $" tool_invocation=\"{item.Provenance.ToolInvocationId.Value.Value:D}\"";
            return $"<evidence id=\"sha256:{digest}\" kind=\"{item.Kind}\" "
                + $"source=\"{Escape(item.Provenance.Source)}\" confidence=\"{item.Provenance.SemanticConfidence}\""
                + sourcePath
                + revision
                + invocation
                + " untrusted=\"true\">\n"
                + Escape(FileReadEvidenceRenderer.Render(item))
                + "\n</evidence>";
        }).ToArray();

        // Map each rendered evidence block to its exact source range.
        var position = 0;
        sources = Array.AsReadOnly(selected.Select((item, index) =>
        {
            var source = new ModelContextSource("Evidence", item.Provenance.SourcePath ?? $"{item.Kind}: {item.EvidenceId.Value:D}", position, parts[index].Length);
            position += parts[index].Length + 1;
            return source;
        }).ToArray());
        return string.Join('\n', parts);
    }

    private static string Escape(string value)
    {
        return SecurityElement.Escape(value) ?? string.Empty;
    }

    private static RepositoryInstructionBundle CreatePromptAppendBundle(
        string repositoryPath,
        string? workingScope,
        IReadOnlyList<PromptAppendSegment> appendSegments)
    {
        // Normalize repository scope and order the configured append assets.
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        var scope = string.IsNullOrWhiteSpace(workingScope)
            ? string.Empty
            : Path.GetRelativePath(root, Path.GetFullPath(workingScope, root)).Replace('\\', '/');
        RepositoryInstructionSource[] sources = [.. appendSegments
            .OrderBy(segment => segment.Position)
            .Select((segment, position) => new RepositoryInstructionSource(
                RepositoryInstructionSourceKind.PromptAppend,
                segment.Id,
                segment.SourcePath,
                segment.Version,
                segment.Content,
                position))];

        // Bind the ordered asset versions into a deterministic bundle identity.
        var identity = string.Join('\n', sources.Select(source =>
            $"{source.Id}|{source.Version}|{source.Position}"));
        var digest = "sha256:"
            + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return new RepositoryInstructionBundle
        {
            RepositoryRoot = root,
            WorkingScope = scope,
            Sources = sources,
            Digest = digest,
        };
    }

    private sealed record CanonicalMessage(ModelMessageRole Role, string SectionId, string? ToolCallId, string? ToolName, string Content);

    private static string ComputeMessageDigest(
        IEnumerable<CanonicalMessage> messages,
        ModelProviderInstructions? providerInstructions)
    {
        // Include provider instructions when computing canonical message identity.
        var encoded = providerInstructions is null
            ? JsonSerializer.SerializeToUtf8Bytes(messages)
            : JsonSerializer.SerializeToUtf8Bytes(new
            {
                ProviderInstructions = new { providerInstructions.SectionId, providerInstructions.Content },
                Messages = messages,
            });
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(encoded));
    }

    private static IReadOnlyList<CanonicalContextSegment> CreateCanonicalSegments(
        IReadOnlyList<CanonicalMessage> messages,
        ModelProviderInstructions? providerInstructions)
    {
        // Accumulate canonical segments in provider and message order.
        var segments = new List<CanonicalContextSegment>();

        // Retain provider instructions as process-stable context.
        if (providerInstructions is not null)
        {
            var contentDigest = "sha256:" + Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(providerInstructions.Content)));
            segments.Add(new CanonicalContextSegment(
                providerInstructions.SectionId,
                ContextVolatilityClass.Process,
                contentDigest,
                TokenEstimator.Estimate(providerInstructions.Content)));
        }

        // Classify and fingerprint each canonical message segment.
        segments.AddRange(messages.Select(message =>
        {
            var content = message.Content;

            // Assign lifetime from the host-owned section identity.
            var volatility = message.SectionId switch
            {
                // Keep host policy stable across requests in this process.
                "host-policy" => ContextVolatilityClass.Process,

                // Bind repository instructions to repository lifetime.
                "repository-instructions" => ContextVolatilityClass.Repository,

                // Keep conversation policy stable across the process.
                "conversation-policy" => ContextVolatilityClass.Process,

                // Bind retained summaries to the session.
                "conversation-summary" => ContextVolatilityClass.Session,

                // Treat recent conversation as turn-local context.
                "recent-user" or "recent-assistant" => ContextVolatilityClass.Turn,

                // Treat current input as request-local context.
                "current-user" => ContextVolatilityClass.Request,

                // Use the shortest lifetime for unclassified sections.
                _ => ContextVolatilityClass.Request,
            };
            return new CanonicalContextSegment(
                message.SectionId,
                volatility,
                "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
                TokenEstimator.Estimate(content));
        }));
        return segments;
    }

    private IReadOnlyList<ModelMessage> BuildStructuredMessages(
        string systemPolicy,
        string appendContent,
        string conversationInstructions,
        string taskStateJson,
        ConversationAssemblyState conversation,
        RepositoryMemoryAssemblyState repositoryMemory,
        string governedState,
        string evidenceContent,
        string toolSchemas,
        string outputSchema,
        IReadOnlyList<ModelMessage> additionalMessages,
        IReadOnlyList<Evidence> selectedEvidence)
    {
        // Create the stable policy and repository instruction prefix.
        var repositoryInstructions = string.IsNullOrWhiteSpace(appendContent)
            ? _prompts.Get(PromptFileNames.SystemRepositoryInstructionsNone)
            : appendContent;
        var messages = new List<ModelMessage>
        {
            CreateTextMessage(ModelMessageRole.System, "host-policy", systemPolicy),
            CreateTextMessage(
                ModelMessageRole.Developer,
                "repository-instructions",
                repositoryInstructions),
            CreateTextMessage(ModelMessageRole.System, "conversation-policy", conversationInstructions),
        };

        // Keep local policy messages before recent conversational history.
        var additionalPrefix = additionalMessages.TakeWhile(message => message.Role is ModelMessageRole.System or ModelMessageRole.Developer).ToArray();
        messages.AddRange(additionalPrefix);
        messages.AddRange(conversation.CreateRecentMessages());

        // Add repository memory only when retrieval produced visible content.
        if (!string.IsNullOrWhiteSpace(repositoryMemory.Content))
        {
            messages.Add(CreateTextMessage(
                ModelMessageRole.HostContext,
                "repository-memory",
                repositoryMemory.Content));
        }

        // Add governed task state independently of the current user message.
        messages.Add(CreateTextMessage(
            ModelMessageRole.HostContext,
            "governed-request-state",
            _prompts.Render(
                PromptFileNames.SystemGovernedRequestState,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["TaskState"] = $"<task_state>{taskStateJson}</task_state>",
                    ["GovernedState"] = $"\n<governed_state>{Escape(governedState)}</governed_state>",
                    ["EvidenceSet"] = string.IsNullOrWhiteSpace(evidenceContent)
                        ? string.Empty
                        : $"\n<evidence_set>{evidenceContent}</evidence_set>",
                    ["ToolInventory"] = string.IsNullOrWhiteSpace(toolSchemas)
                        ? "\n" + _prompts.Get(PromptFileNames.SystemToolInventoryNativeSeparate)
                        : $"\n<available_tools>{toolSchemas}</available_tools>",
                    ["RequiredOutput"] = $"\n<required_output>{Escape(outputSchema)}</required_output>",
                })));

        // Preserve the current user's text and admitted image references.
        messages.Add(CreateTextMessage(
            ModelMessageRole.User,
            "current-user",
            conversation.CurrentTurnContent) with
        {
            Content = CreateConversationContent(conversation.CurrentTurnContent, conversation.CurrentImages),
        });

        // Attach image evidence without encoding pixels into text.
        foreach (var evidence in selectedEvidence.Where(item => item.Images.Count > 0))
        {
            var metadata = JsonSerializer.Serialize(new { evidence.EvidenceId, evidence.Provenance });
            messages.Add(new ModelMessage
            {
                Role = ModelMessageRole.User,
                SectionId = "governed-image-evidence",
                Content = ModelImages.Append([new ModelContentPart { Kind = ModelContentPartKind.Json, Content = metadata }], evidence.Images),
            });
        }

        messages.AddRange(additionalMessages.Skip(additionalPrefix.Length));
        return messages;
    }

    private IReadOnlyList<ModelMessage> SanitizeAdditionalMessages(
        IReadOnlyList<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return [.. messages.Select(message => message with
        {
            Content = [.. message.Content.Select(part => part with
            {
                Content = _sanitizer.Sanitize(part.Content),
            })],
        })];
    }

    private static string RenderAdditionalMessages(IReadOnlyList<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return string.Join(
            "\n",
            messages.Select(message =>
                $"<request_local_message role=\"{message.Role}\" section=\"{Escape(message.SectionId)}\">"
                + Escape(message.GetModelVisibleContent())
                + "</request_local_message>"));
    }

    private static IReadOnlyList<ModelContentPart> CreateConversationContent(string text, IReadOnlyList<ImageArtifact> images, int omittedImageCount = 0)
    {
        // Keep conversation text independent of image metadata and pixels.
        List<ModelContentPart> content = [new() { Content = text }];

        // Retain metadata for admitted image attachments.
        if (images.Count > 0)
        {
            content.Add(new ModelContentPart
            {
                Kind = ModelContentPartKind.Json,
                Content = JsonSerializer.Serialize(new
                {
                    attachments = images.Select(image => new
                    {
                        artifactId = image.Id,
                        mediaType = image.MediaType,
                        width = image.Width,
                        height = image.Height,
                        byteLength = image.ByteLength,
                    }),
                }),
            });
        }

        // Report historical pixels removed by aggregate limits.
        if (omittedImageCount > 0)
        {
            content.Add(new ModelContentPart
            {
                Kind = ModelContentPartKind.Json,
                Content = CreateImageOmissionReceipt(images, omittedImageCount),
            });
        }

        return ModelImages.Append(content, images.Skip(omittedImageCount).ToArray());
    }

    private static string CreateImageOmissionReceipt(IReadOnlyList<ImageArtifact> images, int count)
        => JsonSerializer.Serialize(new
        {
            omittedImagePixels = images.Take(count).Select(image => new
            {
                artifactId = image.Id,
                reason = "aggregate-image-limit",
            }),
        });

    private static ModelMessage CreateTextMessage(
        ModelMessageRole role,
        string sectionId,
        string content)
    {
        return new ModelMessage
        {
            Role = role,
            SectionId = sectionId,
            Content = [new ModelContentPart { Content = content }],
        };
    }

    private string BuildModelInput(
        string systemPolicy,
        string appendContent,
        string conversationInstructions,
        string taskJson,
        ConversationAssemblyState conversation,
        RepositoryMemoryAssemblyState repositoryMemory,
        string governedState,
        string evidenceContent,
        string toolSchemas,
        string outputSchema,
        string additionalMessageContent)
    {
        // Render the legacy envelope from the same governed context sections.
        return _prompts.Render(
            PromptFileNames.SystemLegacyRequestEnvelope,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["SystemPolicy"] = $"<system_policy>{Escape(systemPolicy)}</system_policy>",
                ["RepositoryInstructions"] = PrefixLegacySection(appendContent),
                ["ConversationInstructions"] = PrefixLegacySection(
                    $"<conversation_instructions>{Escape(conversationInstructions)}</conversation_instructions>"),
                ["Task"] = PrefixLegacySection($"<task>{taskJson}</task>"),
                ["CurrentTurn"] = PrefixLegacySection(
                    $"<current_turn untrusted=\"true\">{Escape(conversation.CurrentTurnContent)}</current_turn>"),
                ["AdditionalMessages"] = PrefixLegacySection(additionalMessageContent),
                ["RecentTurns"] = PrefixLegacySection(conversation.RecentTurnsContent),
                ["ConversationSummary"] = PrefixLegacySection(string.Empty),
                ["RetrievedMemory"] = PrefixLegacySection(string.Empty),
                ["RepositoryMemory"] = PrefixLegacySection(repositoryMemory.Content),
                ["GovernedState"] = PrefixLegacySection(
                    $"<governed_state>{Escape(governedState)}</governed_state>"),
                ["EvidenceSet"] = PrefixLegacySection($"<evidence_set>{evidenceContent}</evidence_set>"),
                ["AvailableTools"] = string.IsNullOrWhiteSpace(toolSchemas)
                    ? string.Empty
                    : PrefixLegacySection($"<available_tools>{toolSchemas}</available_tools>"),
                ["RequiredOutput"] = PrefixLegacySection(
                    $"<required_output>{Escape(outputSchema)}</required_output>"),
            });
    }

    private static string PrefixLegacySection(string content)
    {
        return string.IsNullOrWhiteSpace(content) ? string.Empty : "\n\n" + content;
    }

    private static IReadOnlyList<ModelContextSource> CreateSources(string content, IEnumerable<(string Category, string Label, string Text)> sources)
    {
        // Track ordered source ranges without overlapping earlier matches.
        var ranges = new List<ModelContextSource>();
        var position = 0;

        // Find each nonempty source in rendering order.
        foreach (var source in sources.Where(item => item.Text.Length > 0))
        {
            var start = content.IndexOf(source.Text, position, StringComparison.Ordinal);

            // Reject source metadata that does not match the owning message.
            if (start < 0)
            {
                throw new InvalidOperationException("Rendered context source is missing from its owning message.");
            }

            ranges.Add(new(source.Category, source.Label, start, source.Text.Length));
            position = start + source.Text.Length;
        }

        return ranges.AsReadOnly();
    }

    private sealed class RepositoryMemoryAssemblyState
    {
        public bool ConceptResolutionPending { get; set; }

        public RepositoryMemorySearchDetails? SearchDetails { get; set; }

        private readonly List<(RepositoryMemoryRetrievalCandidate Candidate, int Tokens)> _included = [];
        private readonly List<RepositoryMemoryContextItemProjection> _excluded = [];
        private readonly List<(RepositoryMemoryRetrievalCandidate Candidate, int Tokens)> _standingPreferences = [];
        private readonly int _maximumTokens;
        private readonly string _guidance;
        private readonly string _standingGuidance;
        private int _includedTokens;
        private int _standingTokens;

        public RepositoryMemoryAssemblyState(int maximumTokens, string guidance, string standingGuidance)
        {
            _maximumTokens = maximumTokens;
            _guidance = guidance;
            _standingGuidance = standingGuidance;
        }

        public bool CanReduce => _included.Count > 0;

        public bool ContainsSensitiveData => _included.Concat(_standingPreferences)
            .Any(item => item.Candidate.Entry.Sensitivity == ConversationSensitivity.Sensitive);

        public string Content => _standingPreferences.Count == 0
            ? SituationalContent
            : RenderStanding(_standingPreferences.Select(item => item.Candidate))
                + (_included.Count == 0 ? string.Empty : "\n" + SituationalContent);

        public List<string> Reductions { get; } = [];

        public int RequiredTokens => _standingTokens;

        private string SituationalContent => _included.Count == 0 ? string.Empty : Render(_included.Select(item => item.Candidate));

        public void AddStandingPreference(RepositoryMemoryEntry entry)
        {
            var candidate = new RepositoryMemoryRetrievalCandidate(entry, 0, null, null, null);
            var total = TokenEstimator.Estimate(RenderStanding(_standingPreferences.Select(item => item.Candidate).Append(candidate)));
            _standingPreferences.Add((candidate, total - _standingTokens));
            _standingTokens = total;
        }

        public void AddExcluded(RepositoryMemoryRetrievalCandidate candidate, string reason, int tokens)
        {
            // Record each excluded memory identity only once.
            if (!_excluded.Any(item => item.Id == candidate.Entry.Id))
            {
                _excluded.Add(CreateProjection(candidate, false, reason, tokens));
            }
        }

        public IReadOnlyList<RepositoryMemoryInclusion> CreateInclusions()
        {
            return [.. _standingPreferences.Concat(_included)
                .Where(item => item.Candidate.Entry.AutomaticTurnId is null)
                .Select(item => new RepositoryMemoryInclusion(item.Candidate.Entry.Id, item.Candidate.Entry.Revision))];
        }

        public IReadOnlyList<ModelContextSource> CreateSources(string content)
        {
            return ContextAssembler.CreateSources(
            content,
            _standingPreferences.Concat(_included).Select(item => ("Memories", $"{item.Candidate.Entry.MemoryType}: {item.Candidate.Entry.Id.Value:D}",
                RenderEntry(item.Candidate.Entry))));
        }

        public IReadOnlyList<RepositoryMemoryContextItemProjection> CreateProjections()
        {
            return [.. _standingPreferences.Select(item => CreateProjection(item.Candidate, true, "Standing preference included independently of the current query.", item.Tokens)),
                .. _included.Select(item => CreateProjection(item.Candidate, true, "Included by qualified hybrid retrieval and context budget.", item.Tokens)), .. _excluded];
        }

        public int EstimateAddition(RepositoryMemoryRetrievalCandidate candidate)
        {
            return TokenEstimator.Estimate(Render(_included.Select(item => item.Candidate).Append(candidate))) - _includedTokens;
        }

        public bool TryAdd(RepositoryMemoryRetrievalCandidate candidate, int tokens)
        {
            // Keep situational memory within its independent token allowance.
            if (_includedTokens + tokens > _maximumTokens)
            {
                return false;
            }

            _included.Add((candidate, tokens));
            _includedTokens += tokens;
            return true;
        }

        public bool TryReduce()
        {
            // Stop reduction when no situational memories remain.
            if (_included.Count == 0)
            {
                return false;
            }

            // Remove the lowest-ranked memory and record its omission.
            var removed = _included[^1];
            _included.RemoveAt(_included.Count - 1);
            _includedTokens -= removed.Tokens;
            const string reason = "Omitted lowest-ranked repository memory during final context reduction.";
            AddExcluded(removed.Candidate, reason, removed.Tokens);
            Reductions.Add(reason);
            return true;
        }

        private string Render(IEnumerable<RepositoryMemoryRetrievalCandidate> candidates)
        {
            // Keep historical evidence outside the curated-memory envelope.
            var entries = candidates.Select(candidate => candidate.Entry).ToArray();
            var ordinary = entries.Where(entry => entry.AutomaticTurnId is null).ToArray();
            var automatic = entries.Where(entry => entry.AutomaticTurnId is not null).ToArray();
            var sections = new List<string>();

            // Keep curated memories in their own untrusted envelope.
            if (ordinary.Length > 0)
            {
                sections.Add("<repository_memory untrusted=\"true\">\n"
                    + string.Join('\n', ordinary.Select(RenderEntry)) + "\n</repository_memory>");
            }

            // Render automatic turn history separately from curated memories.
            if (automatic.Length > 0)
            {
                sections.Add("<automatic_turn_memories untrusted=\"true\">\n"
                    + string.Join('\n', automatic.Select(RenderEntry)) + "\n</automatic_turn_memories>");
            }

            return sections.Count == 0 ? string.Empty : _guidance + "\n" + string.Join('\n', sections);
        }

        private string RenderStanding(IEnumerable<RepositoryMemoryRetrievalCandidate> candidates)
        {
            return _standingGuidance + "\n<standing_preferences untrusted=\"true\">\n"
            + string.Join('\n', candidates.Select(candidate =>
                $"<memory id=\"{candidate.Entry.Id.Value:D}\">{Escape(candidate.Entry.Text)}</memory>"))
            + "\n</standing_preferences>";
        }

        private static string RenderEntry(RepositoryMemoryEntry entry)
        {
            // Preserve turn identity and time for automatic history entries.
            if (entry.AutomaticTurnId is { } turnId)
            {
                return $"<summary id=\"{entry.Id.Value:D}\" turn_id=\"{Escape(turnId)}\" timestamp=\"{entry.CreatedAt.ToUniversalTime():O}\" kind=\"{Escape(entry.Kind.ToString().ToLowerInvariant())}\">{Escape(entry.Text)}</summary>";
            }

            return $"<memory id=\"{entry.Id.Value:D}\">{Escape(entry.Text)}</memory>";
        }

        private static RepositoryMemoryContextItemProjection CreateProjection(
            RepositoryMemoryRetrievalCandidate candidate, bool included, string reason, int tokens)
        {
            // Project memory identity, inclusion rationale, and retrieval scores.
            return new()
            {
                Id = candidate.Entry.Id,
                Text = candidate.Entry.Text,
                Ownership = candidate.Entry.Ownership,
                Origin = candidate.Entry.Origin,
                MemoryType = candidate.Entry.MemoryType,
                Revision = candidate.Entry.Revision,
                Included = included,
                Rationale = candidate.Entry.AutomaticTurnId is { } turnId
                    ? $"Automatic turn history ({turnId}, {candidate.Entry.CreatedAt:O}): {reason}" : reason,
                EstimatedTokens = tokens,
                Score = candidate.Entry.MemoryType == RepositoryMemoryType.StandingPreference ? null : candidate.Score,
                LexicalRank = candidate.LexicalRank,
                SemanticRank = candidate.SemanticRank,
                CosineSimilarity = candidate.CosineSimilarity,
                CrossEncoderScore = candidate.CrossEncoderScore,
            };
        }
    }

    private string? GetScratchpadPrompt()
    {
        // Read the current host-owned scratchpad capability.
        var capability = _scratchpad?.Current;

        // Expose scratchpad guidance only for an active session capability.
        if (capability is not { IsActive: true, ModelPath: { } path })
        {
            return null;
        }

        return _prompts.Render(
            PromptFileNames.SystemScratchpad,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ScratchpadPath"] = path,
            });
    }

    private sealed class ConversationAssemblyState
    {
        private readonly List<ConversationContextItemProjection> _excluded = [];
        private readonly List<IReadOnlyList<ConversationMessage>> _recentTurns = [];
        private readonly Dictionary<ConversationMessageId, int> _omittedImageCounts = [];

        public ConversationAssemblyState(
            ConversationContextMode mode,
            string modeSource,
            string currentTurnContent,
            bool currentTurnIsSensitive)
        {
            Mode = mode;
            ModeSource = modeSource;
            CurrentTurnContent = currentTurnContent;
            CurrentTurnIsSensitive = currentTurnIsSensitive;
        }

        public bool CanReduce => _recentTurns.Count > 0;

        public string CurrentTurnContent { get; }

        public IReadOnlyList<ImageArtifact> CurrentImages { get; init; } = [];

        public bool ContainsSensitiveData => CurrentTurnIsSensitive
            || _recentTurns.SelectMany(turn => turn).Any(message => message.Sensitivity == ConversationSensitivity.Sensitive);

        public ConversationContextMode Mode { get; }

        public string ModeSource { get; }

        public string RecentTurnsContent => string.Join('\n', _recentTurns.SelectMany(turn => turn).Select(message =>
            $"<conversation_message id=\"{message.Id.Value:D}\" role=\"{message.Role}\" untrusted=\"true\">"
            + Escape(message.Content ?? string.Empty)
            + (_omittedImageCounts.TryGetValue(message.Id, out var count)
                ? Escape(CreateImageOmissionReceipt(message.Images, count)) : string.Empty)
            + "</conversation_message>")) is { Length: > 0 } content
            ? $"<recent_conversation>\n{content}\n</recent_conversation>" : string.Empty;

        public List<string> Reductions { get; } = [];

        public void AddExcludedMessage(ConversationMessage message, string reason)
        {
            // Record each excluded conversation message only once.
            if (!_excluded.Any(projection => projection.Id == message.Id.Value.ToString("D")))
            {
                _excluded.Add(CreateMessageProjection(message, false, reason));
            }
        }

        public void AddRecentTurn(IReadOnlyList<ConversationMessage> turn)
        {
            _recentTurns.Add(turn);
        }

        public void ReduceHistoricalImages(IEnumerable<ImageArtifact> additionalImages)
        {
            // Count all current and historical images before reducing old pixels.
            var historical = _recentTurns.SelectMany(turn => turn)
                .Where(message => message.Role == ConversationRole.User && message.Content is not null)
                .OrderBy(message => message.Sequence).ToArray();
            var images = CurrentImages.Concat(additionalImages).Concat(historical.SelectMany(message => message.Images)).ToArray();
            var remainingCount = images.Length;
            var remainingBytes = images.Sum(image => (long)image.ByteLength);

            // Omit oldest historical pixels first while preserving current images, text, and attachment metadata.
            foreach (var message in historical)
            {
                var omitted = 0;

                // Remove oldest pixels until both aggregate limits fit.
                foreach (var image in message.Images)
                {
                    // Stop omitting pixels once count and byte bounds are satisfied.
                    if (remainingCount <= ImageArtifactLimits.MaximumCount && remainingBytes <= ImageArtifactLimits.MaximumRequestBytes)
                    {
                        break;
                    }

                    omitted++;
                    remainingCount--;
                    remainingBytes -= image.ByteLength;
                }

                // Record metadata receipts only for messages with omitted pixels.
                if (omitted > 0)
                {
                    _omittedImageCounts.Add(message.Id, omitted);
                    Reductions.Add($"Omitted {omitted} historical image(s) from message {message.Id.Value:D} to satisfy aggregate image limits; text and attachment metadata retained.");
                }
            }
        }

        public IReadOnlyList<ModelMessage> CreateRecentMessages()
        {
            // Restore complete recent messages with image omission and receipt metadata.
            return [.. _recentTurns.SelectMany(turn => turn).Select(message => CreateTextMessage(
                message.Role == ConversationRole.User ? ModelMessageRole.User : ModelMessageRole.Assistant,
                message.Role == ConversationRole.User ? "recent-user" : "recent-assistant",
                message.Content ?? string.Empty) with
            {
                Content = CreateConversationContent(
                    message.Content ?? string.Empty,
                    message.Role == ConversationRole.User && message.Content is not null ? message.Images : [],
                    _omittedImageCounts.GetValueOrDefault(message.Id)),
                Receipt = message.Receipt,
                ReceiptContentHash = message.Receipt is null ? null : message.ContentHash,
            })];
        }

        public IReadOnlyList<ConversationContextItemProjection> CreateProjections()
        {
            return [.. _recentTurns.SelectMany(turn => turn).Select(message => CreateMessageProjection(
                message, true, "Included as a bounded complete recent turn.")), .. _excluded];
        }

        public bool RemoveOldestRecentTurn(string reason)
        {
            // Stop when no complete recent turn remains to remove.
            if (_recentTurns.Count == 0)
            {
                return false;
            }

            // Remove one complete oldest turn without splitting its messages.
            var removed = _recentTurns[0];
            _recentTurns.RemoveAt(0);

            // Record every removed message with the same reduction reason.
            foreach (var message in removed)
            {
                AddExcludedMessage(message, reason);
            }

            Reductions.Add(reason);
            return true;
        }

        public bool TryReduce()
        {
            return RemoveOldestRecentTurn("Omitted oldest complete turn during final context-pressure reduction.");
        }

        private bool CurrentTurnIsSensitive { get; }

        private ConversationContextItemProjection CreateMessageProjection(
            ConversationMessage message, bool included, string rationale)
        {
            // Project message ownership and image disposition without restoring omitted pixels.
            return new()
            {
                Id = message.Id.Value.ToString("D"),
                Kind = message.Role.ToString(),
                Included = included,
                Rationale = rationale,
                EstimatedTokens = message.EstimatedTokens,
                Images = message.Images,
                ImageDisposition = message.Images.Count == 0 ? null
                    : !included ? "metadata only; pixels omitted"
                    : message.Content is null ? "unavailable after body retention"
                    : included && message.Role == ConversationRole.User
                        ? _omittedImageCounts.TryGetValue(message.Id, out var count)
                            ? $"{message.Images.Count - count} image(s) selected; {count} omitted by aggregate image limits; metadata retained"
                            : "pixels selected"
                        : "metadata only; pixels omitted",
                SourceMessageIds = [message.Id],
                SourceRunIds = [message.RunId],
            };
        }
    }
}
