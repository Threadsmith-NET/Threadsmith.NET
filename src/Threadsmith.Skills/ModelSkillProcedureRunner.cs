namespace Threadsmith.Skills;

using System.Globalization;
using System.Text;
using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;

/// <summary>Runs bounded skill procedure turns through the configured provider and central tool pipeline.</summary>
public sealed class ModelSkillProcedureRunner : ISkillProcedureRunner
{
    private readonly ConfiguredModelCatalog? _catalog;
    private readonly SkillRuntimeLimits _limits;
    private readonly IModelProvider _models;
    private readonly IModelProviderInstructionResolver? _providerInstructionResolver;
    private readonly ConfiguredModelCatalog? _trustedCatalog;
    private readonly IModelProvider? _trustedModelProvider;
    private readonly IModelProviderInstructionResolver? _trustedProviderInstructionResolver;
    private readonly IPromptLoader _prompts;
    private readonly SecretOutputSanitizer _sanitizer;
    private readonly Func<SkillInvocationRequest, CancellationToken, Task<ToolInvocationContext>> _toolContext;
    private readonly IToolInvocationPipeline _toolPipeline;
    private readonly ToolRegistry _tools;
    private readonly IConversationToolSnapshotStore _snapshots;
    private readonly SessionUsageProjection? _sessionUsage;
    private readonly IUserQuestionCoordinator? _questions;

    /// <summary>Initializes a new instance of the <see cref="ModelSkillProcedureRunner"/> class.</summary>
    public ModelSkillProcedureRunner(
        IModelProvider models,
        ToolRegistry tools,
        IToolInvocationPipeline toolPipeline,
        SecretOutputSanitizer sanitizer,
        Func<SkillInvocationRequest, CancellationToken, Task<ToolInvocationContext>> toolContext,
        IPromptLoader prompts,
        ConfiguredModelCatalog? catalog = null,
        IModelProviderInstructionResolver? providerInstructionResolver = null,
        SkillRuntimeLimits? limits = null,
        IConversationToolSnapshotStore? snapshots = null,
        SessionUsageProjection? sessionUsage = null,
        IModelProvider? trustedModelProvider = null,
        ConfiguredModelCatalog? trustedCatalog = null,
        IModelProviderInstructionResolver? trustedProviderInstructionResolver = null,
        IUserQuestionCoordinator? questions = null)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(toolPipeline);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(toolContext);
        ArgumentNullException.ThrowIfNull(prompts);

        // Bind shared provider/tool/context services and validate effective procedure limits.
        _questions = questions;
        _limits = limits ?? new();
        _limits.Validate();
        _snapshots = snapshots ?? new ConversationToolSnapshotStore();
        _sessionUsage = sessionUsage;
        _models = models;
        _tools = tools;
        _toolPipeline = toolPipeline;
        _sanitizer = sanitizer;
        _toolContext = toolContext;
        _prompts = prompts;
        _catalog = catalog;
        _providerInstructionResolver = providerInstructionResolver;
        _trustedModelProvider = trustedModelProvider;
        _trustedCatalog = trustedCatalog;
        _trustedProviderInstructionResolver = trustedProviderInstructionResolver;
    }

    /// <inheritdoc />
    public async Task<SkillProcedureResult> RunAsync(
        SkillInvocationPlan plan,
        SkillWorkflowStep step,
        int iteration,
        IReadOnlyList<SkillContextSegment> content,
        string inputJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputJson);
        if (plan.ModelProfileId is null)
        {
            throw new InvalidOperationException("Skill procedure has no compatible configured model.");
        }

        // Bind the planned profile to its ordinary or trusted provider and prompt scope.
        var profileId = plan.ModelProfileId.Value;
        using var promptScope = _prompts.BeginModelScope(profileId);
        var usesTrustedCatalog = plan.Request.ModelUsesTrustedCatalog;
        var models = usesTrustedCatalog
            ? _trustedModelProvider ?? throw new InvalidOperationException("The trusted model provider is unavailable.")
            : _models;
        var catalog = usesTrustedCatalog
            ? _trustedCatalog ?? throw new InvalidOperationException("The trusted model catalog is unavailable.")
            : _catalog;
        var profile = catalog?.Get(profileId);
        var providerInstructions = (usesTrustedCatalog ? _trustedProviderInstructionResolver : _providerInstructionResolver)?.Resolve(profileId);

        // Own model/tool/correction counters within the effective workflow resource envelope.
        var maximumRounds = Math.Max(1, plan.EffectiveBudget.ModelTurns);
        var maximumToolCalls = plan.EffectiveBudget.ToolCalls;
        var toolCalls = 0;
        var corrections = 0;
        var formattingOnly = false;

        // Compile selected output constraints and any maintained authoring input policy.
        var schemas = new BoundedJsonSchemaValidator();
        var outputSchemaContent = content.SingleOrDefault(segment =>
            string.Equals(segment.AssetPath, step.OutputSchemaAsset, StringComparison.OrdinalIgnoreCase));
        var outputSchema = outputSchemaContent is null ? null : schemas.Compile(outputSchemaContent.Content);
        var authoring = CommandPolicyAuthoringPolicy.Applies(plan.Scope, plan.Package.SkillId.Value)
            ? new CommandPolicyAuthoringPolicy(inputJson, plan.RepositoryPath) : null;
        var inputSchemaContent = authoring is null ? null : content.Single(segment =>
            string.Equals(segment.AssetPath, step.InputSchemaAsset, StringComparison.OrdinalIgnoreCase));
        var authoringInputSchema = inputSchemaContent is null ? null : schemas.Compile(inputSchemaContent.Content);

        // Prepare verified script paths once and bind integrity to the ordinary tool context.
        var initialContext = await CreateToolContextAsync(plan, cancellationToken);
        var scripts = await SkillScriptAssets.PrepareForWorkflowAsync(plan, initialContext, cancellationToken);
        var scriptIntegrity = SkillScriptAssets.BindIntegrity(plan, scripts, initialContext);
        initialContext = initialContext with { ScriptSourceIntegrity = scriptIntegrity };

        // Build the initial message from shipped prompt assets and admitted skill content.
        var prompt = BuildPrompt(plan, step, iteration, content, inputJson, scripts);
        var messages = new List<ModelMessage>
        {
            new()
            {
                Role = ModelMessageRole.User,
                SectionId = "skill-procedure",
                Content = [new ModelContentPart { Content = prompt }],
            },
        };

        // Model-driven skills borrow the existing conversation run. Only manual procedures
        // establish and close their own clarification run.
        await using var questionRun = plan.Request.CallerToolSnapshotId is null
            ? _questions?.BeginRun(plan.Request.SessionId, plan.Request.RunId) : null;
        using var transientState = new ModelRequestTransientState();

        // Pin required registrations to the invoking model snapshot or current host registry.
        var callerTools = plan.Request.CallerToolSnapshotId is { } initialCallerSnapshot
            ? _snapshots.Resolve(initialCallerSnapshot, plan.Request.SessionId, plan.Request.RunId) : null;
        var requiredRegistrations = plan.Compatibility.AvailableRequiredTools.Select(toolId =>
            callerTools?.FirstOrDefault(item => item.Tool.Definition.Id.Equals(toolId, StringComparison.OrdinalIgnoreCase))
                ?? (initialContext.IsChildAgent
                    ? throw new UnauthorizedAccessException("A required child skill tool was not captured during admission.")
                    : _tools.GetRegistration(toolId, initialContext))).ToArray();

        // Borrow the caller operation scope or own one here, retaining observed invocation effects.
        await using var ownedScope = initialContext.OperationScope is null ? new ToolOperationScope(cancellationToken) : null;
        var operationScope = initialContext.OperationScope ?? ownedScope
            ?? throw new InvalidOperationException("Skill procedure operation scope was unavailable.");
        var operationState = operationScope.GetOrCreate(
            SkillInvocationOperationState.OperationScopeKey,
            static () => new SkillInvocationOperationState());
        var sideEffects = new List<SkillSideEffectRecord>();
        UserQuestionRequest? undeliveredQuestion = null;
        IUserQuestionCoordinator? deliveryOwner = null;

        // Keep round history and interruption evidence inside one connected cleanup boundary.
        var seenCalls = new ToolCallHistory();
        try
        {
            for (var round = 0; round < maximumRounds; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Refresh live restrictions while retaining operation scope and script integrity.
                var roundContext = (await CreateToolContextAsync(plan, cancellationToken)) with { OperationScope = operationScope, ScriptSourceIntegrity = scriptIntegrity };
                var modelContext = operationScope.RefreshCommandPolicy(roundContext);
                var callerRegistrations = plan.Request.CallerToolSnapshotId is { } callerSnapshot
                    ? _snapshots.Resolve(callerSnapshot, plan.Request.SessionId, plan.Request.RunId)
                    : null;

                // Reject required registration replacement before constructing this round's tool exposure.
                foreach (var required in requiredRegistrations)
                {
                    var current = _tools.GetRegistration(required.Tool.Definition.Id, modelContext);
                    if (!ToolRegistrationIdentity.Matches(current, required))
                    {
                        throw new InvalidOperationException("A required skill tool registration changed during execution.");
                    }
                }

                // Reconcile inherited/required tools, withholding all tools for formatting-only repair.
                var candidateRegistrations = (callerRegistrations
                    ?? _tools.GetRegistrations(plan.Request.SessionId, plan.Request.RunId, modelContext))
                    .Where(item => !plan.Compatibility.AvailableRequiredTools.Contains(item.Tool.Definition.Id, StringComparer.OrdinalIgnoreCase))
                    .Concat(requiredRegistrations).ToArray();
                var available = ConversationToolAvailability.CreateSnapshot(
                    _toolPipeline,
                    _tools,
                    plan.Request.SessionId,
                    plan.Request.RunId,
                    modelContext,
                    toolsWithheld: formattingOnly,
                    candidateRegistrations,
                    _prompts);
                if (!formattingOnly && plan.Compatibility.AvailableRequiredTools.Any(toolId =>
                    !available.Definitions.Any(item => item.Id.Equals(toolId, StringComparison.OrdinalIgnoreCase))))
                {
                    throw new InvalidOperationException("A required skill tool is no longer permitted or available.");
                }

                // Capture round registration identity and response accumulators before request preparation.
                var registrations = available.Registrations.ToDictionary(
                    item => item.Tool.Definition.Id,
                    StringComparer.OrdinalIgnoreCase);
                var modelTools = BuildToolDefinitions(available.Definitions);
                var text = new StringBuilder();
                var toolRequests = new List<ToolRequestModelOutput>();

                // Estimate the complete conversation, native tool schemas, and provider output reserve.
                var outputReserveTokens = profile?.EffectiveRequestOutputTokenReserve ?? 0;
                var canonicalModelTools = ModelToolCanonicalizer.Canonicalize(modelTools);
                var wireEstimate = ModelWireEstimator.Estimate(
                    messages,
                    canonicalModelTools,
                    ToolTransportMode.Native,
                    stablePrefixMessageCount: 0,
                    outputReserveTokens,
                    providerInstructions);

                // Use shared provider preparation with selected capabilities and no exposed reasoning text.
                var modelRequest = ModelRequestPreparation.Prepare(
                    models,
                    new ModelStreamRequest
                    {
                        RunId = plan.Request.RunId,
                        CacheAffinityId = plan.Request.SessionId.Value,
                        Input = prompt,
                        Seed = HashCode.Combine(plan.Request.InvocationId, step.StepId, round),
                        ToolContinuationRound = round,
                        WorkloadClass = ResolveWorkload(step.Kind),
                        RequiredCapabilities = new ModelCapabilitySet
                        {
                            Streaming = true,
                            ToolCalls = modelTools.Count > 0,
                            StructuredOutput = true,
                        },
                        SelectionConstraints = new ModelSelectionConstraints
                        {
                            MinimumContextWindow = plan.EffectiveBudget.ContentTokens,
                            ContainsSensitiveData = plan.Request.Sensitivity == ConversationSensitivity.Sensitive,
                        },
                        ResolvedProfileId = profileId,
                        ReasoningLevel = plan.ReasoningLevel is { } reasoning
                            ? new ReasoningLevel(reasoning)
                            : profile?.DefaultReasoningLevel ?? ReasoningLevel.None,
                        MaximumOutputTokens = profile?.EffectiveRequestOutputTokenReserve,
                        Tools = canonicalModelTools,
                        AllowMultipleToolCalls = true,
                        Messages = messages.ToArray(),
                        WireEstimate = wireEstimate,
                        ProviderInstructions = providerInstructions,
                        IncludeReasoningText = false,
                        TransientState = transientState,
                    });

                // Admit the prepared request's final capacity before capturing model-visible authority.
                wireEstimate = modelRequest.WireEstimate
                    ?? throw new InvalidOperationException("The prepared skill procedure request has no capacity estimate.");
                if (profile is not null && wireEstimate.TotalCapacityTokens > profile.ContextWindow)
                {
                    throw new InvalidOperationException(
                        "The complete skill procedure request exceeds the selected model context window.");
                }

                // Own this advertised-tool snapshot through streaming/result delivery and release on every exit.
                var snapshotId = _snapshots.Capture(
                    plan.Request.SessionId,
                    plan.Request.RunId,
                    available.Registrations,
                    modelContext with
                    {
                        ModelProfileId = modelRequest.ResolvedProfileId,
                        ModelReasoningLevel = modelRequest.ReasoningLevel.ToString(),
                    });
                try
                {
                    // Observe prepared-request usage and validate retained transient provider history.
                    var usageRequestId = new ModelRequestUsageId(plan.Request.RunId, "skill-procedure", round, Guid.NewGuid());
                    modelRequest = _sessionUsage?.ObservePreparedRequest(
                        plan.Request.SessionId,
                        usageRequestId,
                        modelRequest,
                        profile?.ContextWindow) ?? modelRequest;
                    transientState.ValidateHistory(modelRequest);
                    ModelUsage? reportedUsage = null;
                    var receivedEnvelope = false;

                    // Keep streamed usage/envelopes/output and missing-usage cleanup in one request lifecycle.
                    modelContext.ChildBudget?.ReserveModelTurn();
                    try
                    {
                        await foreach (var chunk in models.StreamAsync(
                            modelRequest,
                            cancellationToken))
                        {
                            // Retain usage and continuation envelopes before processing model output.
                            if (chunk.Usage is { } usage)
                            {
                                reportedUsage = usage;
                                _sessionUsage?.Observe(plan.Request.SessionId, usageRequestId, usage);
                            }

                            if (chunk.ResponseEnvelope is { } envelope)
                            {
                                transientState.Accept(modelRequest, envelope);
                                receivedEnvelope = true;
                            }

                            // Bound accumulated response text independently of structured tool requests.
                            if (chunk.Text is { } delta)
                            {
                                text.Append(delta);
                                if (text.Length > _limits.MaximumModelOutputCharacters)
                                {
                                    throw new InvalidDataException("Skill procedure output exceeds its byte-oriented bound.");
                                }
                            }

                            // Admit only tool-request structured output under formatting and remaining-call limits.
                            if (chunk.Output is ToolRequestModelOutput requested)
                            {
                                if (formattingOnly)
                                {
                                    throw new InvalidDataException("Skill output formatting correction requested tools; no tools were executed.");
                                }

                                if (toolRequests.Count >= maximumToolCalls - toolCalls)
                                {
                                    throw new InvalidOperationException("Skill procedure tool-call budget is exhausted.");
                                }

                                toolRequests.Add(requested);
                            }
                            else if (chunk.Output is not null)
                            {
                                throw new InvalidDataException(
                                    "Skill procedure returned a structured output type not declared for skill workflows.");
                            }
                        }
                    }
                    finally
                    {
                        if (reportedUsage is null)
                        {
                            _sessionUsage?.ObserveMissing(plan.Request.SessionId, usageRequestId);
                        }

                        // Charge the same child ledger even when a procedure is cancelled mid-response.
                        var estimated = checked((long)wireEstimate.WireInputTokens + TokenEstimator.Estimate(text.ToString())
                            + toolRequests.Sum(item => TokenEstimator.Estimate(item.ArgumentsJson)));
                        var reported = reportedUsage is null ? 0 : checked(reportedUsage.InputTokens + reportedUsage.OutputTokens);
                        modelContext.ChildBudget?.Charge(new AgentResourceUsage { ModelTokens = Math.Max(estimated, reported) });
                    }

                    // Validate terminal JSON; invalid answers may retry only with tools withheld.
                    if (toolRequests.Count == 0)
                    {
                        var output = ModelJsonCleanup.Clean(text.ToString());
                        output = JsonOutputSanitizer.SanitizeJsonOrText(output, _sanitizer).Trim();
                        try
                        {
                            if (string.IsNullOrWhiteSpace(output))
                            {
                                throw new InvalidDataException("Skill procedure returned empty output.");
                            }

                            if (outputSchema is not null)
                            {
                                _ = schemas.Validate(outputSchema, output);
                            }
                            else
                            {
                                using var document = JsonDocument.Parse(output);
                            }

                            authoring?.ValidateOutput(output);
                        }
                        catch (Exception exception) when (exception is JsonException or InvalidDataException)
                        {
                            if (round + 1 >= maximumRounds)
                            {
                                throw new InvalidDataException(
                                    "Skill final output remains invalid after the model-turn budget was exhausted; completed side effects are preserved.",
                                    exception);
                            }

                            // Preserve completed effects and spend another round solely on formatting repair.
                            formattingOnly = true;
                            modelContext.ChildBudget?.Charge(new AgentResourceUsage { Corrections = 1 });
                            corrections++;
                            var correction = _prompts.Render(
                                PromptFileNames.SkillProcedureOutputCorrection,
                                new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    ["FailureSummary"] = _sanitizer.Sanitize(exception.Message),
                                });
                            messages.Add(new ModelMessage
                            {
                                Role = ModelMessageRole.Assistant,
                                SectionId = "skill-invalid-output",
                                ModelRound = round,
                                Content = [new ModelContentPart { Content = output }],
                            });
                            messages.Add(new ModelMessage
                            {
                                Role = ModelMessageRole.Developer,
                                SectionId = "skill-output-correction",
                                Content = [new ModelContentPart { Content = correction }],
                            });
                            prompt += Environment.NewLine + output + Environment.NewLine + correction;
                            if (receivedEnvelope)
                            {
                                transientState.SealRound(round, messages.ToArray());
                            }

                            continue;
                        }

                        // Recheck packaged citations against live bundle policy before returning an answer.
                        if (PackagedDocumentationPolicy.IsDocumentationSkill(
                            plan.Scope,
                            plan.Package.SkillId.Value))
                        {
                            var documentationContext = await CreateToolContextAsync(plan, cancellationToken);
                            output = await PackagedDocumentationPolicy.ValidateAnswerAsync(
                                output,
                                documentationContext.RepositoryPath,
                                cancellationToken);
                        }

                        // Recheck the authoring repository binding before accepting a completed answer.
                        if (authoring is not null)
                        {
                            _ = await CreateToolContextAsync(plan, cancellationToken);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        return new SkillProcedureResult(output, round + 1, toolCalls, sideEffects.ToArray());
                    }

                    // Bind ordinary tool calls to snapshot identity, live restrictions, and nested-call budgets.
                    var latestContext = await CreateToolContextAsync(plan, cancellationToken);
                    var context = latestContext with
                    {
                        // Adopt only the generation captured before this model response. Keep live
                        // restriction changes, and never refresh queued calls after an Always save.
                        ScriptSourceIntegrity = scriptIntegrity,
                        SecurityPolicy = latestContext.SecurityPolicy == roundContext.SecurityPolicy
                            ? modelContext.SecurityPolicy : latestContext.SecurityPolicy,
                        OperationScope = operationScope,
                        RequestedBy = "model",
                        ModelVisibleToolSnapshotId = snapshotId,
                        ScriptCaller = new ScriptCaller(
                            _snapshots,
                            seenCalls,
                            Reserve: () =>
                            {
                                // Reserve nested script calls against the same procedure-wide tool budget.
                                lock (seenCalls)
                                {
                                    if (toolCalls >= maximumToolCalls)
                                    {
                                        throw new InvalidOperationException("The skill tool-call budget is exhausted.");
                                    }

                                    latestContext.ChildBudget?.Charge(new AgentResourceUsage { ToolCalls = 1 });
                                    toolCalls++;
                                }
                            },
                            Charge: result => latestContext.ScriptCaller?.Charge?.Invoke(result),
                            Normalize: json => SkillCanonicalJson.CanonicalizeValue(ModelJsonCleanup.Clean(json)),
                            ReadSources: latestContext.ScriptCaller?.ReadSources),
                        ModelProfileId = modelRequest.ResolvedProfileId,
                        ModelReasoningLevel = modelRequest.ReasoningLevel.ToString(),
                        ModelContextWindowTokens = profile?.ContextWindow,
                        ModelRequestOutputReserveTokens = profile?.EffectiveRequestOutputTokenReserve,
                        ModelEffectiveInputBudgetTokens = profile is null
                            ? null : Math.Max(1, profile.ContextWindow - profile.EffectiveRequestOutputTokenReserve),
                        ModelRemainingInputBudgetTokens = profile is null
                            ? null : (int)Math.Clamp(profile.ContextWindow - wireEstimate.TotalCapacityTokens, 0L, int.MaxValue),
                    };

                    // Bind every queued request before the central pipeline's whole-batch preflight.
                    var batch = new List<ToolBatchRequest>(toolRequests.Count);
                    ToolBatchPreflightResult? bindingFailure = null;
                    for (var ordinal = 0; ordinal < toolRequests.Count; ordinal++)
                    {
                        var toolRequest = toolRequests[ordinal];

                        // Bind maintained authoring examples and retain the first argument-binding rejection.
                        if (authoring is not null && toolRequest.ToolName.Equals("validate_command_policy", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                toolRequest = toolRequest with { ArgumentsJson = authoring.BindArguments(toolRequest.ArgumentsJson) };
                                toolRequests[ordinal] = toolRequest;
                            }
                            catch (Exception exception) when (exception is JsonException or InvalidDataException or InvalidOperationException or ArgumentException)
                            {
                                bindingFailure ??= new ToolBatchPreflightResult
                                {
                                    FailedOrdinal = ordinal,
                                    FailedToolId = toolRequest.ToolName,
                                    ErrorClassification = ToolErrorClassification.InvalidArguments,
                                    SafeReason = _sanitizer.Sanitize(exception.Message),
                                };
                                authoring.Observe(toolRequest.ArgumentsJson, null);
                            }
                        }

                        // Enforce the declared skill ceiling and the current advertised registration boundary.
                        if (!plan.AvailableToolIds.Contains(toolRequest.ToolName, StringComparer.OrdinalIgnoreCase))
                        {
                            throw new UnauthorizedAccessException("Skill procedure requested an undeclared tool.");
                        }

                        var callContext = modelTools.Any(tool => tool.Name.Equals(toolRequest.ToolName, StringComparison.OrdinalIgnoreCase))
                            ? context
                            : context with { DenyAllTools = true };
                        registrations.TryGetValue(toolRequest.ToolName, out var registration);
                        batch.Add(new ToolBatchRequest(
                            ordinal,
                            $"skill-{plan.Request.InvocationId.Value:N}-{round}-{ordinal}",
                            new ToolInvocationRequest
                            {
                                SessionId = plan.Request.SessionId,
                                RunId = plan.Request.RunId,
                                Phase = plan.Request.Phase,
                                ToolId = toolRequest.ToolName,
                                ExpectedRegistration = registration,
                                ArgumentsJson = toolRequest.ArgumentsJson,
                                Context = callContext,
                            }));
                    }

                    // Resolve one preflight outcome before duplicate admission or dispatch.
                    var preflight = bindingFailure ?? _toolPipeline.PreflightBatch(batch);
                    string? failureSummary = null;
                    IReadOnlyList<ToolBatchResult> results = [];
                    ToolBatchCancelledException? interruptedBatch = null;

                    // Batch validation canonicalizes each request once; the duplicate-tracking commit and
                    // result observation reuse these values by ordinal instead of reparsing request arguments.
                    var canonicalArguments = new string[toolRequests.Count];

                    // Rejected requests still consume the existing budget, just as ordinary failed tool calls do.
                    toolCalls += batch.Count;
                    context.ChildBudget?.Charge(new AgentResourceUsage
                    {
                        ToolCalls = batch.Count,
                        Processes = batch.Count(item => registrations.TryGetValue(item.Invocation.ToolId, out var registration)
                            && registration.Tool.Definition.Category is ToolCategory.ProcessExecution or ToolCategory.CodeExecution),
                    });
                    if (!preflight.Succeeded || preflight.Preparation is null)
                    {
                        context.ChildBudget?.Charge(new AgentResourceUsage { Corrections = 1 });
                        corrections++;
                        failureSummary = preflight.FailedOrdinal is { } failedOrdinal && preflight.FailedToolId is { } failedTool
                            ? _prompts.Render(
                                PromptFileNames.CorrectionToolBatchPreflightFailed,
                                new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    ["Ordinal"] = (failedOrdinal + 1).ToString(CultureInfo.InvariantCulture),
                                    ["Tool"] = failedTool,
                                    ["Reason"] = preflight.SafeReason ?? _prompts.Get(PromptFileNames.CorrectionToolBatchPreflightReason),
                                })
                            : _prompts.Get(PromptFileNames.CorrectionToolBatchPreflightReason);
                    }
                    else
                    {
                        // Validate duplicate rules in temporary history before committing any sibling calls.
                        var batchCalls = new ToolCallHistory(seenCalls);
                        for (var ordinal = 0; ordinal < toolRequests.Count; ordinal++)
                        {
                            var toolRequest = toolRequests[ordinal];
                            var arguments = SkillCanonicalJson.CanonicalizeValue(ModelJsonCleanup.Clean(toolRequest.ArgumentsJson));
                            canonicalArguments[ordinal] = arguments;
                            var accepted = registrations.TryGetValue(toolRequest.ToolName, out var advertised)
                                ? batchCalls.TryAdd(ToolRuntimePolicy.ApplyCeiling(advertised.Tool, modelContext.SecurityPolicy).Definition, arguments, out var rejection)
                                : batchCalls.TryAdd(toolRequest.ToolName, arguments, out rejection);
                            if (!accepted && rejection is not null)
                            {
                                context.ChildBudget?.Charge(new AgentResourceUsage { Corrections = 1 });
                                corrections++;
                                failureSummary = rejection.Render(_prompts, toolRequest.ToolName);
                                break;
                            }
                        }

                        // Only accepted batches enter duplicate tracking; rejected siblings can be resubmitted unchanged.
                        if (failureSummary is null)
                        {
                            for (var ordinal = 0; ordinal < toolRequests.Count; ordinal++)
                            {
                                var toolRequest = toolRequests[ordinal];
                                var arguments = canonicalArguments[ordinal];
                                if (registrations.TryGetValue(toolRequest.ToolName, out var advertised))
                                {
                                    seenCalls.TryAdd(ToolRuntimePolicy.ApplyCeiling(advertised.Tool, modelContext.SecurityPolicy).Definition, arguments);
                                }
                                else
                                {
                                    seenCalls.TryAdd(toolRequest.ToolName, arguments);
                                }
                            }

                            // Dispatch only prepared accepted requests and retain partial results on cancellation.
                            try
                            {
                                results = await _toolPipeline.InvokePreparedBatchAsync(preflight.Preparation, cancellationToken);
                            }
                            catch (ToolBatchCancelledException exception)
                            {
                                results = exception.Results;
                                interruptedBatch = exception;
                            }
                        }
                    }

                    // Observe returned ordinals and effects before propagating any batch interruption.
                    var resultsByOrdinal = results.ToDictionary(result => result.Ordinal, result => result.Result);
                    foreach (var batchRequest in batch)
                    {
                        var toolRequest = toolRequests[batchRequest.Ordinal];
                        resultsByOrdinal.TryGetValue(batchRequest.Ordinal, out var result);
                        if (result is null && interruptedBatch is not null)
                        {
                            continue;
                        }

                        // Rejected batch summaries invalidate authoring evidence rather than proving validation.
                        if (authoring is not null && toolRequest.ToolName.Equals("validate_command_policy", StringComparison.OrdinalIgnoreCase))
                        {
                            authoring.Observe(batchRequest.Invocation.ArgumentsJson, failureSummary is null ? result : null);
                        }

                        // Complete governed clarification while retaining an owner for interrupted delivery.
                        var suspendedQuestion = result?.Suspension;
                        if (suspendedQuestion is not null && result is not null)
                        {
                            var questions = context.UserQuestions as IUserQuestionCoordinator
                                ?? throw new InvalidOperationException("Question coordination is unavailable.");
                            undeliveredQuestion = suspendedQuestion;
                            deliveryOwner = questions;
                            result = await UserQuestionContinuation.CompleteAsync(
                                _toolPipeline,
                                questions,
                                batchRequest.Invocation,
                                result,
                                async token => await _toolContext(plan.Request, token),
                                cancellationToken);
                        }

                        if (suspendedQuestion is not null && result is not null && authoringInputSchema is not null)
                        {
                            authoring?.ObserveAnswer(result, value => schemas.Validate(authoringInputSchema, value));
                        }

                        // Update duplicate outcomes and observed writes before building continuation messages.
                        if (result is not null && registrations.TryGetValue(toolRequest.ToolName, out var completedRegistration))
                        {
                            seenCalls.ObserveResult(completedRegistration.Tool.Definition, canonicalArguments[batchRequest.Ordinal], result);
                        }

                        if (result is { Succeeded: true }
                            && TryCreateSideEffect(toolRequest.ToolName, result, out var sideEffect))
                        {
                            sideEffects.Add(sideEffect);
                            operationState.AddSideEffect(plan.Request.InvocationId, sideEffect);
                        }

                        if (result is not null && context.ChildToolResult is { } observeChildResult)
                        {
                            await observeChildResult(result, cancellationToken);
                        }

                        // Pair tool output or batch correction with matching assistant/tool correlation identity.
                        var boundedResult = failureSummary is not null
                            ? _prompts.Render(
                                preflight.FailedOrdinal is null || preflight.FailedOrdinal == batchRequest.Ordinal
                                    ? PromptFileNames.CorrectionToolBatchRejected
                                    : PromptFileNames.CorrectionToolBatchSiblingRejected,
                                new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    ["AttemptNumber"] = corrections.ToString(CultureInfo.InvariantCulture),
                                    ["MaximumAttempts"] = Math.Min(maximumRounds, maximumToolCalls).ToString(CultureInfo.InvariantCulture),
                                    ["FailureSummary"] = failureSummary,
                                })
                            : (result ?? throw new InvalidOperationException("The tool batch did not return every result.")).ModelResultContent ?? result.ResultJson
                            ?? SkillCanonicalJson.CanonicalizeValue(
                                System.Text.Json.JsonSerializer.Serialize(new
                                {
                                    error = result.ErrorClassification.ToString(),
                                    message = result.Error,
                                }));
                        var toolCallId = batchRequest.CorrelationId;
                        messages.Add(new ModelMessage
                        {
                            Role = ModelMessageRole.Assistant,
                            SectionId = "skill-tool-call",
                            ToolCallId = toolCallId,
                            ToolName = toolRequest.ToolName,
                            ModelRound = round,
                            Content = [new ModelContentPart { Kind = ModelContentPartKind.Json, Content = toolRequest.ArgumentsJson }],
                        });
                        messages.Add(new ModelMessage
                        {
                            Role = ModelMessageRole.Tool,
                            SectionId = "skill-tool-result",
                            ToolCallId = toolCallId,
                            ToolName = toolRequest.ToolName,
                            ModelRound = round,
                            IsError = result?.Succeeded != true,
                            Content = [new ModelContentPart { Kind = ModelContentPartKind.Json, Content = boundedResult }],
                        });
                        if (receivedEnvelope)
                        {
                            transientState.BindToolCall(round, batchRequest.Ordinal, toolCallId);
                        }

                        // Consume clarification only after its answer has entered the conversation history.
                        if (suspendedQuestion is not null && context.UserQuestions is IUserQuestionCoordinator deliveryCoordinator)
                        {
                            await deliveryCoordinator.ConsumeAsync(suspendedQuestion, cancellationToken);
                            undeliveredQuestion = null;
                            deliveryOwner = null;
                        }

                        // Legacy input needs result text; structured messages retain the same model round for all siblings.
                        prompt += _prompts.Render(
                            PromptFileNames.SkillProcedureContinuation,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["ToolName"] = toolRequest.ToolName,
                                ["ToolResult"] = boundedResult,
                            });
                    }

                    // Retain observed sibling results/effects before propagating interruption or sealing history.
                    if (interruptedBatch is not null)
                    {
                        throw interruptedBatch;
                    }

                    if (receivedEnvelope)
                    {
                        transientState.SealRound(round, messages.ToArray());
                    }
                }
                finally
                {
                    _snapshots.Release(snapshotId);
                }
            }

            throw new InvalidOperationException("Skill procedure model-turn budget is exhausted.");
        }
        catch (OperationCanceledException exception) when (sideEffects.Count > 0)
        {
            throw SkillProcedureInterruption.Create(sideEffects.ToArray(), exception);
        }
        catch (Exception exception) when (sideEffects.Count > 0)
        {
            SkillProcedureInterruption.Attach(sideEffects.ToArray(), exception);
            throw;
        }
        finally
        {
            if (undeliveredQuestion is not null && deliveryOwner is not null)
            {
                await deliveryOwner.InterruptAsync(undeliveredQuestion, CancellationToken.None);
            }
        }
    }

    private static bool TryCreateSideEffect(
        string toolName,
        ToolInvocationResult result,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SkillSideEffectRecord? sideEffect)
    {
        sideEffect = null;
        if (!toolName.Equals("write_file", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(result.ResultJson))
        {
            return false;
        }

        // Parse write receipts as artifact evidence; malformed JSON cannot establish a side effect.
        try
        {
            using var document = JsonDocument.Parse(result.ResultJson);
            if (!TryGetProperty(document.RootElement, "Path", out var pathElement)
                || pathElement.ValueKind != JsonValueKind.String
                || pathElement.GetString() is not { Length: > 0 } path)
            {
                return false;
            }

            // Retain an optional byte count without inventing one when the receipt omits it.
            long? bytesWritten = null;
            if (TryGetProperty(document.RootElement, "BytesWritten", out var bytesElement)
                && bytesElement.ValueKind == JsonValueKind.Number
                && bytesElement.TryGetInt64(out var bytes))
            {
                bytesWritten = bytes;
            }

            // Preserve invocation/path provenance for interruption recovery and artifact-claim checks.
            sideEffect = new SkillSideEffectRecord
            {
                Kind = "artifact",
                ToolId = "write_file",
                ToolInvocationId = result.ToolInvocationId,
                Path = path,
                BytesWritten = bytesWritten,
                RecordedAt = DateTimeOffset.UtcNow,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static IReadOnlyList<ModelToolDefinition> BuildToolDefinitions(IEnumerable<ToolDefinition> definitions)
    {
        return definitions.Select(definition => new ModelToolDefinition
        {
            Name = definition.Id,
            Description = definition.Description,
            ArgumentsJsonSchema = definition.InputSchema.JsonSchema,
            PreferStrictArguments = definition.PreferStrictArguments,
        }).ToArray();
    }

    private async Task<ToolInvocationContext> CreateToolContextAsync(
        SkillInvocationPlan plan,
        CancellationToken cancellationToken)
    {
        // Borrow model-snapshot authority when present; manual procedures resolve live host context.
        var context = plan.Request.CallerToolSnapshotId is { } callerSnapshot
            ? _snapshots.ResolveContext(callerSnapshot, plan.Request.SessionId, plan.Request.RunId)
                ?? throw new InvalidOperationException("The invoking model request has no tool authority snapshot.")
            : await _toolContext(plan.Request, cancellationToken);

        // Authoring additionally requires a live repository/workspace match despite snapshotted authority.
        if (CommandPolicyAuthoringPolicy.Applies(plan.Scope, plan.Package.SkillId.Value))
        {
            var live = await _toolContext(plan.Request, cancellationToken);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (live.WorkspaceId != plan.Request.WorkspaceId
                || !string.Equals(live.RepositoryPath, plan.RepositoryPath, comparison))
            {
                throw new InvalidOperationException("The authoring repository context changed during execution.");
            }
        }

        // Narrow documentation procedures to the shipped read-only bundle before intersecting tool access.
        context = PackagedDocumentationPolicy.IsDocumentationSkill(
            plan.Scope,
            plan.Package.SkillId.Value)
                ? PackagedDocumentationPolicy.BindToBundle(context, AppContext.BaseDirectory)
                : context;

        // Intersect inherited allow/deny policy and never raise the request's repository trust.
        var allowedTools = plan.AvailableToolIds.Where(toolId =>
            !context.DenyAllTools
            && (context.AllowedToolIds.Count == 0
                || context.AllowedToolIds.Contains(toolId, StringComparer.OrdinalIgnoreCase))
            && !context.DeniedToolIds.Contains(toolId, StringComparer.OrdinalIgnoreCase)).ToArray();
        return context with
        {
            UserQuestions = context.IsChildAgent ? null : context.UserQuestions ?? _questions,
            RequiredSkillToolIds = plan.Compatibility.AvailableRequiredTools,
            TrustLevel = (RepositoryTrustLevel)Math.Min((int)context.TrustLevel, (int)plan.Request.Trust),
            ModelUsesTrustedCatalog = plan.Request.ModelUsesTrustedCatalog,
            AllowedToolIds = allowedTools,

            // An empty computed intersection must not become the policy's unrestricted empty list.
            DenyAllTools = context.DenyAllTools || allowedTools.Length == 0,
            ActivityOrigin = $"skill:{plan.Scope}:{plan.Package.SkillId.Value}@{plan.Package.Version}:{plan.Request.InvocationId.Value:D}",
        };
    }

    private string BuildPrompt(
        SkillInvocationPlan plan,
        SkillWorkflowStep step,
        int iteration,
        IReadOnlyList<SkillContextSegment> content,
        string inputJson,
        IReadOnlyList<SkillScriptPath> scripts)
    {
        // Frame admitted asset content with its exact path/digest provenance.
        var skillAssets = new StringBuilder();
        foreach (var segment in content)
        {
            skillAssets.AppendLine($"<skill_asset path=\"{segment.AssetPath}\" sha256=\"{segment.Sha256}\">");
            skillAssets.AppendLine(segment.Content);
            skillAssets.AppendLine("</skill_asset>");
        }

        // Render shipped prompt contracts with host context, invocation identity, and unchanged input/assets.
        return _prompts.Get(PromptFileNames.SkillProcedureSystem).ReplaceLineEndings(Environment.NewLine)
            + PromptAssetRenderer.RenderWithPlatformLineEndings(
                _prompts,
                PromptFileNames.SkillProcedureRequest,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["HostContextJson"] = JsonSerializer.Serialize(new
                    {
                        repositoryRoot = plan.RepositoryPath,
                        platform = CommandPolicyAuthoringPolicy.HostPlatform,
                        scripts = scripts.Select(script => new { name = script.Name, scriptPath = script.ScriptPath }),
                    }),
                    ["PackageId"] = plan.Package.SkillId.Value,
                    ["PackageVersion"] = plan.Package.Version,
                    ["PackageDigest"] = plan.Package.Digest.Value,
                    ["StepId"] = step.StepId,
                    ["StepKind"] = $"{step.Kind}",
                    ["Iteration"] = $"{iteration}",
                    ["MaximumIterations"] = $"{step.MaximumIterations}",
                    ["SkillAssets"] = skillAssets.ToString(),
                    ["InputJson"] = inputJson,
                });
    }

    private static WorkloadClass ResolveWorkload(SkillWorkflowStepKind kind)
    {
        return kind switch
        {
            SkillWorkflowStepKind.Summarize => WorkloadClass.Summary,
            SkillWorkflowStepKind.RequestReviews => WorkloadClass.Review,
            _ => WorkloadClass.Planning,
        };
    }
}
