namespace Threadsmith.Tools;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <summary>Validates, authorizes, executes, bounds, and records every tool request.</summary>
public interface IToolInvocationPipeline
{
    /// <summary>Completes an admitted live suspension without invoking its tool again.</summary>
    Task<ToolInvocationResult> CompleteSuspensionAsync(ToolInvocationRequest request, ToolInvocationResult suspended, UserQuestionResult answer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(suspended with { Suspension = null, Succeeded = true, ResultJson = JsonSerializer.Serialize(answer) });
    }

    /// <summary>Invokes a registered tool through the complete host policy pipeline.</summary>
    Task<ToolInvocationResult> InvokeAsync(
        ToolInvocationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Validates a complete sibling set without publishing events, requesting approval, or executing tools.</summary>
    ToolBatchPreflightResult PreflightBatch(IReadOnlyList<ToolBatchRequest> requests);

    /// <summary>Executes a preflight-prepared sibling set against the validated registration snapshot.</summary>
    Task<IReadOnlyList<ToolBatchResult>> InvokePreparedBatchAsync(
        ToolBatchPreparation preparation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        return InvokeBatchAsync(preparation.Requests, cancellationToken);
    }

    /// <summary>Executes a complete sibling set in deterministic conflict-free waves.</summary>
    async Task<IReadOnlyList<ToolBatchResult>> InvokeBatchAsync(
        IReadOnlyList<ToolBatchRequest> requests,
        CancellationToken cancellationToken = default)
    {
        // Validate the sibling collection before ordered execution.
        ArgumentNullException.ThrowIfNull(requests);

        // Execute siblings in their original ordinal order.
        var results = new List<ToolBatchResult>(requests.Count);

        // Invoke each sibling through the same host policy path.
        foreach (var request in requests.OrderBy(item => item.Ordinal))
        {
            var result = await InvokeAsync(request.Invocation, cancellationToken);
            results.Add(new ToolBatchResult(request.Ordinal, request.CorrelationId, result));
        }

        // Return results in the same order as the invoked siblings.
        return results;
    }
}

/// <summary>Default centralized tool invocation pipeline.</summary>
public sealed partial class ToolInvocationPipeline : IToolInvocationPipeline
{
    private static readonly ActivitySource _activitySource = new("Threadsmith.Tools");
    private static readonly Meter _meter = new("Threadsmith.Tools");
    private static readonly Histogram<double> _latency = _meter.CreateHistogram<double>(
        "threadsmith.tool.duration",
        "ms");

    private static readonly Counter<long> _rejections = _meter.CreateCounter<long>(
        "threadsmith.tool.rejections");

    private readonly ToolPresentationLimits _presentationLimits;
    private readonly SessionPolicyBinding? _policyBinding;
    private readonly IPromptLoader? _prompts;
    private readonly IApprovalPolicy _approvalPolicy;
    private readonly IBudget? _budget;
    private readonly IDomainEventStream _events;
    private readonly ILogger<ToolInvocationPipeline> _logger;
    private readonly IHookCoordinator? _hooks;
    private readonly IPolicyEngine _policy;
    private readonly IToolRegistry _registry;
    private readonly IOutputSanitizer _sanitizer;
    private readonly TimeProvider _timeProvider;
    private readonly IToolTelemetryProducer? _toolTelemetry;
    private readonly IRepositoryStorageBindingSource? _storageBindings;
    private readonly ToolParallelOptions _parallelOptions;
    private readonly ToolSourceConcurrencyLimiter _sourceConcurrencyLimiter = new();

    /// <summary>Gets the host-only scoped command approval adapter.</summary>
    public CommandPolicyCoordinator CommandPolicies { get; }

    /// <summary>Gets the registry used to resolve and identity-fence dynamic registrations.</summary>
    public IToolRegistry Registry => _registry;

    /// <inheritdoc />
    public async Task<ToolInvocationResult> CompleteSuspensionAsync(ToolInvocationRequest request, ToolInvocationResult suspended, UserQuestionResult answer, CancellationToken cancellationToken = default)
    {
        // Validate the continuation inputs before checking question ownership.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(suspended);
        ArgumentNullException.ThrowIfNull(answer);

        // Reject a continuation that does not own the captured question.
        if (suspended.Suspension is not { } question || !string.Equals(request.ToolId, "ask_user", StringComparison.OrdinalIgnoreCase) || question.RunId != request.RunId || question.SessionId != request.SessionId)
        {
            throw new InvalidOperationException("The continuation does not own this question.");
        }

        // Recheck authority before completing the captured suspension.
        cancellationToken.ThrowIfCancellationRequested();
        var succeeded = answer.Status != UserQuestionStatus.Interrupted;

        // Validate the captured policy before accepting a delivered answer.
        if (succeeded && request.Context.SecurityPolicy is { } policy)
        {
            request.Context.PolicyBinding?.Validate(policy);
        }

        // Retain the suspension owner and its original output ceiling.
        var maximumOutputBytes = suspended.SuspensionMaximumOutputBytes
            ?? throw new InvalidOperationException("The continuation has no captured output bound.");
        var completion = suspended.SuspensionCompletion
            ?? throw new InvalidOperationException("The continuation has no terminal publication owner.");
        request = request with { Completion = completion, StorageBinding = completion.Binding };
        var elapsedMilliseconds = completion.SuspendedElapsedMilliseconds;
        var json = JsonSerializer.Serialize(answer);

        // Reject an answer that exceeds the captured output limit.
        if (Encoding.UTF8.GetByteCount(json) > maximumOutputBytes)
        {
            return await completion.CompleteAsync(() => CompleteFailureAsync(
                request,
                suspended.ToolInvocationId,
                ToolErrorClassification.OutputLimitExceeded,
                "The tool result exceeded its declared output bound.",
                question.CreatedAt,
                isTruncated: true,
                elapsedMilliseconds: elapsedMilliseconds));
        }

        // Check the sanitized answer against the same output ceiling.
        json = JsonOutputSanitizer.Sanitize(json, _sanitizer);

        // Recheck the answer size after sanitization.
        if (Encoding.UTF8.GetByteCount(json) > maximumOutputBytes)
        {
            return await completion.CompleteAsync(() => CompleteFailureAsync(
                request,
                suspended.ToolInvocationId,
                ToolErrorClassification.OutputLimitExceeded,
                "The sanitized tool result exceeded its declared output bound.",
                question.CreatedAt,
                isTruncated: true,
                elapsedMilliseconds: elapsedMilliseconds));
        }

        // Set the terminal answer status before publication.
        var error = succeeded ? null : "Clarification was interrupted before delivery.";
        cancellationToken.ThrowIfCancellationRequested();

        // Once publication begins, retain that attempt even if publication or hook audit fails.
        return await completion.CompleteAsync(async () =>
        {
            var status = ToolTelemetryStatus.Failed;

            // Publish completion and run its terminal hook as one owned attempt.
            try
            {
                await _events.PublishAsync(new ToolInvocationCompleted(request.SessionId, _timeProvider.GetUtcNow(), suspended.ToolInvocationId, succeeded, json, Error: error, ElapsedMilliseconds: elapsedMilliseconds) { RunId = request.RunId }, CancellationToken.None);
                await InvokeAfterHookAsync(request, suspended.ToolInvocationId, succeeded, succeeded ? null : nameof(ToolErrorClassification.Cancelled), request.Context.RequestedBy.StartsWith("hook:", StringComparison.Ordinal));
                status = succeeded ? ToolTelemetryStatus.Succeeded : ToolTelemetryStatus.Failed;
                return suspended with { ToolId = request.ToolId, Suspension = null, Succeeded = succeeded, ResultJson = json, Error = error, ErrorClassification = succeeded ? default : ToolErrorClassification.Cancelled };
            }
            finally
            {
                // Record the outcome even when publication fails.
                completion.Record(status, elapsedMilliseconds);
            }
        });
    }

    /// <summary>Initializes a new instance of the <see cref="ToolInvocationPipeline"/> class.</summary>
    public ToolInvocationPipeline(
        IToolRegistry registry,
        IPolicyEngine policy,
        IApprovalPolicy approvalPolicy,
        IDomainEventStream events,
        IOutputSanitizer sanitizer,
        ILogger<ToolInvocationPipeline> logger,
        IBudget? budget = null,
        TimeProvider? timeProvider = null,
        IHookCoordinator? hooks = null,
        ToolParallelOptions? parallelOptions = null,
        ToolPresentationLimits? presentationLimits = null,
        SessionPolicyBinding? policyBinding = null,
        IPromptLoader? prompts = null,
        IToolTelemetryProducer? toolTelemetry = null,
        IRepositoryStorageBindingSource? storageBindings = null)
    {
        // Validate required services before binding optional telemetry.
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(approvalPolicy);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(logger);

        // Require repository attribution when telemetry is enabled.
        if (toolTelemetry is not null && storageBindings is null)
        {
            throw new ArgumentException("Tool telemetry requires the repository storage binding source.", nameof(storageBindings));
        }

        // Bind pipeline services and resolve host defaults.
        _toolTelemetry = toolTelemetry;
        _storageBindings = storageBindings;
        _presentationLimits = presentationLimits ?? new();
        _policyBinding = policyBinding;
        _prompts = prompts;
        _presentationLimits.Validate();
        _registry = registry;
        _policy = policy;
        _approvalPolicy = approvalPolicy;
        CommandPolicies = approvalPolicy as CommandPolicyCoordinator ?? new();
        _events = events;
        _sanitizer = sanitizer;
        _logger = logger;
        _budget = budget;
        _hooks = hooks;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _parallelOptions = parallelOptions ?? ToolParallelOptions.Default;
    }

    /// <inheritdoc />
    public ToolBatchPreflightResult PreflightBatch(IReadOnlyList<ToolBatchRequest> requests)
    {
        // Capture each sibling's policy before validating the batch.
        ArgumentNullException.ThrowIfNull(requests);
        requests = requests.Select(item => item with { Invocation = CapturePolicy(item.Invocation) }).ToArray();

        // Keep suspension and skill calls outside sibling batches.
        if (requests.Count > 1 && requests.FirstOrDefault(item => item.Invocation.ToolId.Equals("ask_user", StringComparison.OrdinalIgnoreCase)
                || item.Invocation.ToolId.Equals("invoke_skill", StringComparison.OrdinalIgnoreCase)) is { } question)
        {
            return new ToolBatchPreflightResult
            {
                FailedOrdinal = question.Ordinal,
                FailedToolId = question.Invocation.ToolId,
                ErrorClassification = ToolErrorClassification.InvalidArguments,
                SafeReason = $"{question.Invocation.ToolId} must be the sole call in a tool batch. No sibling calls were executed.",
            };
        }

        // Accept an empty batch without preparing any calls.
        if (requests.Count == 0)
        {
            return ToolBatchPreflightResult.Success;
        }

        // Reject ambiguous sibling correlation before preparing any call.
        var duplicate = requests
            .GroupBy(request => request.CorrelationId, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1)
            ?.OrderBy(request => request.Ordinal)
            .Skip(1)
            .FirstOrDefault();

        // Reject the second sibling with a repeated correlation identity.
        if (duplicate is not null)
        {
            return new ToolBatchPreflightResult
            {
                FailedOrdinal = duplicate.Ordinal,
                FailedToolId = duplicate.Invocation.ToolId,
                ErrorClassification = ToolErrorClassification.InvalidArguments,
                SafeReason = "Sibling tool-call correlation identifiers must be unique.",
            };
        }

        // Prepare every sibling before admitting the batch, reporting failures in original model order.
        var planner = new ToolConflictPlanner(_registry, CaptureParallelOptions(requests));
        var waves = planner.Plan(requests);

        // Inspect preparation failures in the original sibling order.
        foreach (var planned in waves.SelectMany(static wave => wave).OrderBy(item => item.Request.Ordinal))
        {
            // Return the first invalid sibling without executing the batch.
            if (planned.PreparationError is not null)
            {
                return new ToolBatchPreflightResult
                {
                    FailedOrdinal = planned.Request.Ordinal,
                    FailedToolId = planned.Request.Invocation.ToolId,
                    ErrorClassification = ToolErrorClassification.InvalidArguments,
                    SafeReason = CreatePreflightSafeReason(planned.PreparationError),
                };
            }
        }

        // Retain the validated waves for later execution.
        return new ToolBatchPreflightResult
        {
            Succeeded = true,
            Preparation = new ToolBatchPreparation(waves),
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ToolBatchResult>> InvokePreparedBatchAsync(
        ToolBatchPreparation preparation,
        CancellationToken cancellationToken = default)
    {
        // Validate the captured preparation before batch execution.
        ArgumentNullException.ThrowIfNull(preparation);

        // Return immediately when the preparation contains no calls.
        if (preparation.Requests.Count == 0)
        {
            return [];
        }

        // Execute the captured preparation without rebuilding its registration snapshot.
        return await InvokePlannedWavesAsync(
            preparation.Requests,
            preparation.Waves,
            usePreparedSnapshot: true,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ToolBatchResult>> InvokeBatchAsync(
        IReadOnlyList<ToolBatchRequest> requests,
        CancellationToken cancellationToken = default)
    {
        // Capture sibling policies before planning execution.
        ArgumentNullException.ThrowIfNull(requests);
        requests = requests.Select(item => item with { Invocation = CapturePolicy(item.Invocation) }).ToArray();

        // Avoid planning work for an empty batch.
        if (requests.Count == 0)
        {
            return [];
        }

        // Require a distinct correlation identity for each sibling.
        if (requests.Select(request => request.CorrelationId).Distinct(StringComparer.Ordinal).Count() != requests.Count)
        {
            throw new ToolArgumentValidationException("Sibling tool-call correlation identifiers must be unique.");
        }

        // Plan conflict-free waves from the captured policy.
        var planner = new ToolConflictPlanner(_registry, CaptureParallelOptions(requests));
        var waves = planner.Plan(requests);
        return await InvokePlannedWavesAsync(
            requests,
            waves,
            usePreparedSnapshot: false,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ToolInvocationResult> InvokeAsync(
        ToolInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        // Validate the invocation envelope before capturing host policy.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ToolId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ArgumentsJson);
        ArgumentNullException.ThrowIfNull(request.Context);

        // Freeze policy before entering the owned invocation lifecycle.
        request = CapturePolicy(request);
        return await InvokeCoreAsync(
            request,
            preparationError: null,
            preparedRegistration: null,
            returnCancellationResult: false,
            _timeProvider.GetUtcNow(),
            cancellationToken);
    }

    private ToolInvocationRequest CapturePolicy(ToolInvocationRequest request)
    {
        // Retain current host policy when the request has no captured policy.
        var context = _policyBinding is not null && request.Context.SecurityPolicy is null
            ? request.Context with { SecurityPolicy = _policyBinding.Current, PolicyBinding = _policyBinding }
            : request.Context;
        var binding = request.StorageBinding;

        // Capture repository attribution for telemetry that has no binding.
        if (binding is null && _toolTelemetry is not null)
        {
            binding = _storageBindings?.CaptureBinding();
        }

        // Return the request with its captured policy and repository binding.
        return request with { Context = context, StorageBinding = binding };
    }

    private ToolParallelOptions CaptureParallelOptions(IReadOnlyList<ToolBatchRequest> requests)
    {
        // Intersect host concurrency with every captured policy ceiling.
        var options = _parallelOptions;

        // Apply every sibling policy to the shared concurrency limits.
        foreach (var request in requests)
        {
            // Validate and apply the captured sibling policy.
            if (request.Invocation.Context.SecurityPolicy is { } policy)
            {
                request.Invocation.Context.PolicyBinding?.Validate(policy);
                options = options with
                {
                    Enabled = options.Enabled && policy.ParallelToolsEnabled,
                    MaximumConcurrency = Math.Min(options.MaximumConcurrency, policy.ResourceLimits["tools:parallel:maximumConcurrency"]),
                };
            }
        }

        // Use the common concurrency ceiling for the whole batch.
        return options;
    }

    private async Task<IReadOnlyList<ToolBatchResult>> InvokePlannedWavesAsync(
        IReadOnlyList<ToolBatchRequest> requests,
        IReadOnlyList<IReadOnlyList<PlannedToolInvocation>> waves,
        bool usePreparedSnapshot,
        CancellationToken cancellationToken)
    {
        // Link each wave to all earlier work under one batch lifetime.
        var admittedAt = _timeProvider.GetUtcNow();
        using var batchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task<ToolBatchResult>>(requests.Count);
        var admission = new BatchAdmission();
        var previousWave = Task.CompletedTask;

        // Start each wave with all earlier work as its prerequisite.
        foreach (var wave in waves)
        {
            var prerequisite = previousWave;
#pragma warning disable VSTHRD003 // The batch owns and joins every prerequisite wave; these are context-free scheduling dependencies.
            var waveTasks = wave.Select(planned => InvokeAfterWaveAsync(planned, prerequisite, usePreparedSnapshot, admittedAt, admission, batchCancellation)).ToArray();
#pragma warning restore VSTHRD003
            tasks.AddRange(waveTasks);

            // A queued timeout may finish before its predecessor. Later waves must still
            // wait for every earlier wave, not merely the expired invocation's result.
            previousWave = Task.WhenAll(prerequisite, Task.WhenAll(waveTasks));
        }

        // Join all admitted work before returning ordered results or transferring them through cancellation.
        var results = await Task.WhenAll(tasks);
        var ordered = results.OrderBy(result => result.Ordinal).ToArray();

        // Close live suspensions before transferring cancelled batch results.
        if (cancellationToken.IsCancellationRequested)
        {
            // The caller cannot take ownership of a suspension once the batch throws.
            for (var index = 0; index < ordered.Length; index++)
            {
                var result = ordered[index];

                // Complete a live question that the cancelled caller cannot own.
                if (result.Result.Suspension is not null)
                {
                    var invocation = requests.Single(request => request.Ordinal == result.Ordinal).Invocation;
                    ordered[index] = result with
                    {
                        Result = await CompleteSuspensionAsync(invocation, result.Result, new(UserQuestionStatus.Interrupted, []), CancellationToken.None),
                    };
                }
            }

            // Transfer all terminal results with the batch cancellation.
            throw new ToolBatchCancelledException(ordered, cancellationToken);
        }

        // Return terminal results in the original sibling order.
        return ordered;
    }

    private async Task<ToolBatchResult> InvokeAfterWaveAsync(
        PlannedToolInvocation planned, Task prerequisite, bool usePreparedSnapshot, DateTimeOffset admittedAt, BatchAdmission admission, CancellationTokenSource batchCancellation)
    {
        // Attach terminal ownership before waiting for prerequisite waves.
        var readyRegistration = planned.PreparationError is null ? planned.Registration : null;
        var invocation = usePreparedSnapshot
            ? planned.Request.Invocation
            : planned.Request.Invocation with { ExpectedRegistration = readyRegistration };
        var completion = new ToolSuspensionCompletion(
            _toolTelemetry,
            invocation.StorageBinding,
            planned.Registration?.Tool.Definition.Id ?? invocation.ToolId,
            _timeProvider);
        invocation = invocation with { Completion = completion };

        // Wait for the preceding wave within this call's admission budget.
        try
        {
            batchCancellation.Token.ThrowIfCancellationRequested();
            var deadline = AdmissionDeadline(readyRegistration?.Tool.Definition, admittedAt);

            // Use a bounded wait when this call has an admission deadline.
            if (deadline is { } expires)
            {
                var remaining = expires - _timeProvider.GetUtcNow();

                // Wait only while admission time remains.
                if (remaining > TimeSpan.Zero)
                {
                    await prerequisite.WaitAsync(remaining, _timeProvider, batchCancellation.Token);
                }
            }
            else
            {
                // Use batch cancellation when no admission deadline applies.
                await prerequisite.WaitAsync(batchCancellation.Token);
            }
        }
        catch (TimeoutException)
        {
            // Enter the normal pipeline to publish one correlated expired result, without execution.
        }
        catch (OperationCanceledException) when (batchCancellation.IsCancellationRequested)
        {
            // Handle cancellation below even if it races a completed or expired prerequisite.
        }

        // Keep cancellation and uncertain script outcomes out of later execution.
        var blockedByScriptTimeout = prerequisite.IsCompletedSuccessfully && admission.ScriptTimedOut;

        // Skip work that cancellation or an uncertain script outcome blocks.
        if (batchCancellation.IsCancellationRequested || blockedByScriptTimeout)
        {
            var reason = blockedByScriptTimeout
                ? "Not started because an earlier script timed out and its outcome is unknown."
                : "Skipped because the tool batch was cancelled.";
            var invocationId = ToolInvocationId.New();
            ToolInvocationResult skipped;

            // Publish a not-started outcome for external writes.
            if (planned.Registration is { Tool.Definition.SideEffect: ToolSideEffect.WritesExternalData } registration)
            {
                completion.ExternalWriteDispatched = false;
                var startedAt = _timeProvider.GetUtcNow();
                await PublishStartedAsync(invocation, invocationId, startedAt, registration.Source, activityDetail: null);
                skipped = await CompleteFailureAsync(
                    invocation,
                    invocationId,
                    ToolErrorClassification.Cancelled,
                    reason,
                    startedAt,
                    source: registration.Source,
                    skippedBeforeAdmission: true);
            }
            else
            {
                // Record skipped calls that do not need external-write events.
                completion.Record(ToolTelemetryStatus.Failed, null);
                skipped = new ToolInvocationResult
                {
                    ToolInvocationId = invocationId,
                    ToolId = invocation.ToolId,
                    ErrorClassification = ToolErrorClassification.Cancelled,
                    Error = reason,
                };
            }

            // Preserve sibling correlation for the skipped call.
            return new ToolBatchResult(planned.Request.Ordinal, planned.Request.CorrelationId, skipped);
        }

        // Run the admitted call and propagate its batch failure policy.
        var result = await InvokeCoreAsync(invocation, planned.PreparationError, usePreparedSnapshot ? readyRegistration : null, returnCancellationResult: true, admittedAt, batchCancellation.Token);

        // Block later waves when a dispatched script has an unknown outcome.
        if (completion.ScriptDispatched && result.ErrorClassification == ToolErrorClassification.Timeout)
        {
            // Script calls are exclusive waves. Set the barrier before their wave completes.
            admission.ScriptTimedOut = true;
        }

        // Cancel sibling work when the configured failure policy requires it.
        if (_parallelOptions.FailureMode == ToolBatchFailureMode.CancelBatchOnFailure
            && result.Suspension is null && !result.Succeeded && result.ErrorClassification != ToolErrorClassification.Cancelled)
        {
            await batchCancellation.CancelAsync();
        }

        // Return the terminal result with the observed script dispatch state.
        return new ToolBatchResult(planned.Request.Ordinal, planned.Request.CorrelationId, result with { ScriptDispatched = completion.ScriptDispatched });
    }

    private static DateTimeOffset? AdmissionDeadline(ToolDefinition? definition, DateTimeOffset admittedAt)
    {
        // Leave admission unbounded when no admission budget is declared.
        if (definition is null || definition.AdmissionTimeout is not { } budget)
        {
            return null;
        }

        // The admission budget cannot exceed a shorter tool timeout.
        if (definition.Timeout > TimeSpan.Zero && definition.Timeout < budget)
        {
            budget = definition.Timeout;
        }

        // Convert the bounded admission duration to an absolute deadline.
        return admittedAt + budget;
    }

    private async Task<ToolInvocationResult> InvokeCoreAsync(
        ToolInvocationRequest request,
        string? preparationError,
        ToolRegistration? preparedRegistration,
        bool returnCancellationResult,
        DateTimeOffset admittedAt,
        CancellationToken cancellationToken)
    {
        // Require a complete request before assigning terminal ownership.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);

        // Own terminal accounting and release one-use grants on every exit.
        var completion = request.Completion ?? new ToolSuspensionCompletion(
            _toolTelemetry, request.StorageBinding, request.ToolId, _timeProvider);
        request = request with { Completion = completion };
        var invocationId = ToolInvocationId.New();

        // Run the invocation under one terminal accounting owner.
        try
        {
            return await InvokeCoreOwnedAsync(request, invocationId, preparationError, preparedRegistration, returnCancellationResult, admittedAt, cancellationToken);
        }
        catch (Exception)
        {
            // Cover failures before ordinary execution catches without replacing a selected outcome.
            completion.Record(ToolTelemetryStatus.Failed, null);
            throw;
        }
        finally
        {
            // Release unused one-use authority without removing remembered grants or replay protection.
            CommandPolicies.Grants.Abandon(invocationId.Value);
        }
    }

    private async Task<ToolInvocationResult> InvokeCoreOwnedAsync(
        ToolInvocationRequest request,
        ToolInvocationId invocationId,
        string? preparationError,
        ToolRegistration? preparedRegistration,
        bool returnCancellationResult,
        DateTimeOffset admittedAt,
        CancellationToken cancellationToken)
    {
        // Resolve the registration and capture lifecycle attribution.
        using var promptScope = _prompts?.BeginModelScope(request.Context.ModelProfileId);
        var suppressLifecycleHooks = request.Context.RequestedBy.StartsWith("hook:", StringComparison.Ordinal);
        var startedAt = _timeProvider.GetUtcNow();
        var registration = preparedRegistration;

        // Resolve a live registration only when no prepared snapshot is supplied.
        if (registration is null)
        {
            // Look up the capability without treating an absent tool as a host fault.
            try
            {
                registration = _registry.GetRegistration(request.ToolId, request.Context);
            }
            catch (KeyNotFoundException)
            {
                // Keep missing registration evidence for the normal failure path.
                registration = null;
            }
        }

        // Attach the resolved tool identity and external-write admission state.
        if (request.Completion is { } completion)
        {
            // Mark external writes as not dispatched until execution begins.
            if ((registration ?? request.ExpectedRegistration)?.Tool.Definition.SideEffect == ToolSideEffect.WritesExternalData)
            {
                completion.ExternalWriteDispatched = false;
            }

            // Keep terminal attribution tied to the resolved capability identity.
            completion.ToolId = registration?.Tool.Definition.Id ?? request.ExpectedRegistration?.Tool.Definition.Id ?? request.ToolId;
        }

        // Attribute the invocation even when registration lookup fails.
        var source = registration?.Source
            ?? request.ExpectedRegistration?.Source
            ?? new ToolActivitySource(ToolActivitySourceKind.Unknown);

        // Start tracing without including request arguments.
        using var activity = _activitySource.StartActivity("tool.invoke");
        activity?.SetTag("threadsmith.tool.id", request.ToolId);
        activity?.SetTag("threadsmith.tool.invocation_id", invocationId.Value.ToString("D"));
        activity?.SetTag("threadsmith.tool.arguments_included", false);

        // Publish an invalid-arguments result for a failed batch preparation.
        if (preparationError is not null)
        {
            await PublishStartedAsync(request, invocationId, startedAt, source, activityDetail: null);
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.InvalidArguments,
                preparationError,
                startedAt);
        }

        // Bind validated arguments to the exact runtime capability.
        ITool tool;
        object input;
        try
        {
            // Reject a capability identity that changed after approval.
            if (registration is not null
                && request.ExpectedRegistration is not null
                && !ToolRegistrationIdentity.Matches(registration, request.ExpectedRegistration))
            {
                throw new ToolArgumentValidationException(
                    $"Tool '{request.ToolId}' no longer matches the approved capability identity.");
            }

            // Bind validated input and runtime ceilings to the selected tool.
            tool = registration?.Tool
                ?? request.ExpectedRegistration?.Tool
                ?? _registry.Get(request.ToolId);
            input = tool.DeserializeInput(request.ArgumentsJson);
            tool = ToolRuntimePolicy.ApplyCeiling(tool, request.Context.SecurityPolicy);
            tool = ToolRuntimePolicy.ResolveInvocation(tool, request.Context);
        }
        catch (Exception exception) when (exception is KeyNotFoundException
            or ToolArgumentValidationException
            or ArgumentException)
        {
            // Publish invalid arguments through the normal correlated lifecycle.
            await PublishStartedAsync(request, invocationId, startedAt, source, activityDetail: null);
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.InvalidArguments,
                exception.Message,
                startedAt);
        }

        // Capture invocation bounds and publish start before evaluating policy or requesting consent.
        var executionContext = new ToolExecutionContext(invocationId, request.SessionId, request.RunId, request.Context)
        {
            Phase = request.Phase,
            InvocationKey = request.InvocationKey,
            MaximumOutputBytes = tool.Definition.MaximumOutputBytes,
            Deadline = AdmissionDeadline(tool.Definition, admittedAt),
            CallerCancellation = cancellationToken,
            TimeProvider = _timeProvider,
        };
        var activityDetail = CreateActivityDetail(tool, input);
        var transientActivityDetail = CreateTransientActivityDetail(tool, input, executionContext);
        await PublishStartedAsync(request, invocationId, startedAt, source, activityDetail, transientActivityDetail);

        // Reject a call whose admission deadline has already expired.
        if (executionContext.Deadline <= _timeProvider.GetUtcNow())
        {
            return await CompleteFailureAsync(request, invocationId, ToolErrorClassification.Timeout, "The tool invocation deadline expired while waiting.", startedAt, source: source);
        }

        // Evaluate host policy before consent or execution.
        ToolPolicyDecision policyDecision;

        // Translate policy input failures into a safe denial.
        try
        {
            policyDecision = _policy.Evaluate(tool, input, request.Context);
        }
        catch (Exception exception) when (exception is ArgumentException
            or IOException
            or UnauthorizedAccessException)
        {
            // Deny the call when policy evaluation cannot complete safely.
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.PolicyDenied,
                exception.Message,
                startedAt);
        }

        // Return the host policy denial before consent or execution.
        if (!policyDecision.IsAllowed)
        {
            activity?.SetTag("threadsmith.tool.policy_allowed", false);
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.PolicyDenied,
                policyDecision.Reason,
                startedAt);
        }

        // Record successful policy admission before processing consent.
        activity?.SetTag("threadsmith.tool.policy_allowed", true);

        // Carry host preparation independently of optional command-policy approval metadata.
        if (policyDecision.PreparedRun is { } admittedRun)
        {
            input = admittedRun;
        }

        // Bind command consent to the prepared action identity and current grant epoch.
        Threadsmith.Policies.Contracts.PolicyApprovalRequest? commandApproval = null;
        long? rememberedCommandEpoch = null;

        // Prepare command consent only with complete captured policy evidence.
        if (policyDecision.PreparedRun is { } preparedRun && policyDecision.CommandDecision is { } commandDecision
            && policyDecision.CommandSnapshot is { } commandSnapshot && request.Context.SecurityPolicy is { } commandPolicy)
        {
            input = preparedRun;
            CommandPolicies.EnsureScope(request.SessionId, commandPolicy);
            var prepared = preparedRun.PreparedCommand ?? throw new UnauthorizedAccessException(ShellCommandPreparation.DenialReasonCode);

            // Reuse consent only when the prepared command identity still matches.
            if (CommandPolicies.Grants.HasRemembered(commandDecision, commandSnapshot, prepared.Identity, out var grantEpoch))
            {
                rememberedCommandEpoch = grantEpoch;
                policyDecision = policyDecision with { RequiredApproval = ApprovalLevel.None };
            }

            // Request fresh consent when no matching remembered grant is available.
            else if (commandDecision.RequiresApproval)
            {
                // Remove persistent consent when policy configuration cannot be saved.
                var choices = CommandPolicies.Configuration is null
                    ? commandDecision.Choices.Remove(Threadsmith.Policies.Contracts.PolicyApprovalChoice.Always) : commandDecision.Choices;
                commandApproval = new Threadsmith.Policies.Contracts.PolicyApprovalRequest(
                    invocationId.Value,
                    request.Context.RequestedBy,
                    _sanitizer.Sanitize("The Agent is Requesting Permission to Run a Command\n\n" + prepared.OriginalCommand
                        + "\n\nWorking directory: " + prepared.WorkingDirectory + "\nShell: " + prepared.Launch.FileName
                        + "\nTargets: " + string.Join(", ", prepared.Actions.Select(action => action.CommandKind == Threadsmith.Policies.Contracts.CommandPolicyNames.ShellCommand
                            ? action.ExecutableName + " (shell command)" : action.ResolvedExecutable))
                        + "\nOutcome: " + commandDecision.Outcome + "\nRevision: " + commandSnapshot.ConfigurationRevision
                        + "\nSources: " + string.Join(", ", commandDecision.RuleIds.Select(id => commandSnapshot.Sources.GetValueOrDefault(id) ?? "Machine enforced"))),
                    prepared.Identity,
                    commandPolicy.Fingerprint,
                    CommandPolicies.Grants.Epoch,
                    commandDecision.RuleIds,
                    choices);
            }
        }

        // Let trusted pre-invocation hooks block admission.
        if (_hooks is not null && !suppressLifecycleHooks)
        {
            HookBoundaryDecision hookDecision;

            // Ask the trusted hook boundary to admit the call.
            try
            {
                hookDecision = await _hooks.InvokeAsync(
                    HookPoint.BeforeToolInvocation,
                    request.SessionId,
                    request.RunId,
                    request.Context.RepositoryPath,
                    invocationId.Value,
                    0,
                    new Dictionary<string, string>
                    {
                        ["toolId"] = tool.Definition.Id,
                        ["phase"] = request.Phase.ToString(),
                        ["requestedBy"] = request.Context.RequestedBy,
                    },
                    storageBinding: request.StorageBinding,
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Publish cancellation before returning or propagating it.
                var cancelledResult = await CompleteFailureAsync(
                    request,
                    invocationId,
                    ToolErrorClassification.Cancelled,
                    "The tool invocation was cancelled while running its pre-invocation hooks.",
                    startedAt,
                    source: source);

                // Return cancellation evidence when the batch owns the result.
                if (returnCancellationResult)
                {
                    return cancelledResult;
                }

                // Propagate cancellation after terminal evidence is published.
                throw;
            }

            // Stop calls that a trusted pre-invocation hook blocks.
            if (hookDecision.Decision == HookDecisionKind.Block)
            {
                return await CompleteFailureAsync(
                    request,
                    invocationId,
                    ToolErrorClassification.PolicyDenied,
                    "A trusted managed lifecycle policy blocked the tool invocation.",
                    startedAt);
            }
        }

        // Check call capacity before asking for user approval.
        var budgetDelta = new BudgetDimensions(0, 1, TimeSpan.Zero);
        var budgetCheck = _budget?.Check(budgetDelta);

        // Reject calls that exceed the remaining tool-call budget.
        if (budgetCheck?.IsExhausted == true)
        {
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.PolicyDenied,
                budgetCheck.Reason ?? "The tool-call budget is exhausted.",
                startedAt);
        }

        // Keep exact-diff review with its mutation owner; review other tools here.
        var exactMutationAuthorization = ConfiguredTool.Unwrap(tool) is IExactMutationAuthorizationTool;
        executionContext = executionContext with
        {
            RequireExactDiffReview = exactMutationAuthorization && policyDecision.RequiredApproval != ApprovalLevel.None,
        };
        var reviewedExtension = false;

        // Request consent here only when no exact-diff owner handles review.
        if (policyDecision.RequiredApproval != ApprovalLevel.None && !exactMutationAuthorization)
        {
            var approvalId = ApprovalId.New();
            var action = $"Invoke tool '{tool.Definition.Id}'";
            await _events.PublishAsync(
                new ApprovalRequested(
                    request.SessionId,
                    _timeProvider.GetUtcNow(),
                    approvalId,
                    action,
                    ApprovalRequestKind.ToolInvocation)
                {
                    SchemaVersion = 2,
                },
                CancellationToken.None);
            var approved = false;
            var persistentApprovalSelected = false;
            Threadsmith.Policies.Configuration.PolicyUpdateReceipt? commandSaveReceipt = null;

            // Resolve user consent without granting authority on review failure.
            try
            {
                // Use identity-bound consent for prepared commands.
                if (commandApproval is not null && policyDecision.CommandDecision is { } approvalDecision)
                {
                    var response = await _approvalPolicy.RequestApprovalAsync(commandApproval, cancellationToken);
                    persistentApprovalSelected = response.RequestId == commandApproval.RequestId
                        && response.Choice == Threadsmith.Policies.Contracts.PolicyApprovalChoice.Always
                        && commandApproval.Choices.Contains(response.Choice);

                    // Check that authority remains valid after the user response.
                    if (request.Context.SecurityPolicy is { } captured)
                    {
                        request.Context.PolicyBinding?.Validate(captured);
                    }

                    // Persist consent only for an allowed matching response.
                    if (response.RequestId == commandApproval.RequestId && response.Choice == Threadsmith.Policies.Contracts.PolicyApprovalChoice.Always
                        && commandApproval.Choices.Contains(response.Choice) && CommandPolicies.Configuration is { } configuration
                        && policyDecision.CommandSnapshot is { } savedSnapshot && request.Context.SecurityPolicy is { } priorPolicy)
                    {
                        approved = false;

                        // Acquire ownership of this persistent policy transition.
                        if (CommandPolicies.Grants.BeginPersistent(commandApproval, response, approvalDecision.RuleFingerprint) is { } operation)
                        {
                            // Save the grant under the owned policy transition.
                            try
                            {
                                var update = new Threadsmith.Policies.Configuration.PolicyUpdateRequest(
                                    Threadsmith.Policies.Configuration.PolicyDestination.User,
                                    savedSnapshot.Platform,
                                    savedSnapshot.Shell,
                                    savedSnapshot.ConfigurationRevision,
                                    Threadsmith.Policies.Configuration.PolicyUpdateOperation.Grant,
                                    commandApproval.ContextFingerprint,
                                    Grant: new Threadsmith.Policies.Contracts.PolicyGrant(commandApproval.ContextFingerprint, commandApproval.ContextFingerprint, approvalDecision.RuleFingerprint),
                                    AuthorityTransitionId: operation);
                                var receipt = await configuration.UpdateAsync(update, cancellationToken);
                                commandSaveReceipt = receipt;

                                // Revalidate consent only after the policy update becomes active.
                                if (receipt.Activated && request.Context.PolicyBinding is { } binding)
                                {
                                    var current = binding.Current;

                                    // A focused refresh changes only command policy. Keep all captured child ceilings.
                                    var narrowed = priorPolicy with { Generation = current.Generation, CommandPolicies = current.CommandPolicies };
                                    binding.Validate(narrowed);
                                    request = request with { Context = request.Context with { SecurityPolicy = narrowed } };
                                    executionContext = executionContext with { Invocation = request.Context };
                                    var revalidated = _policy.Evaluate(tool, input, request.Context);

                                    // Accept only the same rule under the refreshed policy.
                                    if (revalidated.IsAllowed && revalidated.CommandDecision?.RuleFingerprint == approvalDecision.RuleFingerprint)
                                    {
                                        approved = CommandPolicies.CompletePersistent(operation, request.SessionId, narrowed, commandApproval, approvalDecision.RuleFingerprint, out var admittedEpoch);

                                        // Transfer the admitted policy epoch to the operation scope.
                                        if (approved)
                                        {
                                            request.Context.OperationScope?.AcceptCommandPolicy(binding, priorPolicy, current, CommandPolicies.Grants, commandApproval.SessionEpoch, admittedEpoch);
                                            commandApproval = commandApproval with { SessionEpoch = admittedEpoch, AuthorityFingerprint = current.Fingerprint };
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                // Release transition ownership on every exit.
                                CommandPolicies.Grants.CancelPersistent(operation);
                            }
                        }
                    }
                    else
                    {
                        // Apply non-persistent consent through the shared grant owner.
                        approved = CommandPolicies.Grants.Approve(commandApproval, response, approvalDecision.RuleFingerprint);
                    }
                }
                else
                {
                    // Build a statement review for tools without command-policy consent.
                    var details = (ConfiguredTool.Unwrap(tool) as IToolStatementReview)?.CreateReview(input, _sanitizer);
                    var writesExternalData = tool.Definition.SideEffect == ToolSideEffect.WritesExternalData;

                    // Warn about external writes that have no statement preview.
                    if (writesExternalData && details is null)
                    {
                        details = "This tool does not provide a statement preview. Approve only if you intend this tool to change external data.";
                    }

                    // Request one-use approval when a complete review is available.
                    if (details is not null)
                    {
                        // Reject a preview that is too large or not safe to display.
                        if (details.Length > IToolStatementReview.MaximumCharacters || _sanitizer.Sanitize(details) != details)
                        {
                            throw new InvalidOperationException("A complete safe approval preview is unavailable.");
                        }

                        // Present the full statement with one-use consent choices.
                        var review = new Threadsmith.Policies.Contracts.PolicyApprovalRequest(
                            invocationId.Value,
                            request.Context.RequestedBy,
                            action,
                            string.Empty,
                            string.Empty,
                            0,
                            [],
                            [Threadsmith.Policies.Contracts.PolicyApprovalChoice.Deny, Threadsmith.Policies.Contracts.PolicyApprovalChoice.Once])
                        {
                            ReviewDetails = writesExternalData
                                ? "External data can change. Source rollback cannot undo this operation.\n" + details
                                : details,
                        };
                        var response = await _approvalPolicy.RequestApprovalAsync(review, cancellationToken);
                        approved = response.RequestId == review.RequestId && response.Choice == Threadsmith.Policies.Contracts.PolicyApprovalChoice.Once;
                        reviewedExtension = approved;
                    }
                    else
                    {
                        // Use the ordinary approval path when no statement review exists.
                        approved = await _approvalPolicy.IsApprovedAsync(action, policyDecision.RequiredApproval, cancellationToken);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or InvalidDataException or JsonException)
            {
                // Fail closed when approval or policy persistence fails.
                approved = false;
            }
            catch (OperationCanceledException)
            {
                // Record approval cancellation before closing the invocation.
                await _events.PublishAsync(
                    new ApprovalDenied(
                        request.SessionId,
                        _timeProvider.GetUtcNow(),
                        approvalId,
                        "The approval request was cancelled."),
                    CancellationToken.None);
                var cancelledResult = await CompleteFailureAsync(
                    request,
                    invocationId,
                    ToolErrorClassification.Cancelled,
                    "The tool invocation was cancelled while awaiting approval.",
                    startedAt);

                // Preserve cancellation as a result when the batch owns completion.
                if (returnCancellationResult)
                {
                    return cancelledResult;
                }

                // Propagate cancellation after closing the approval request.
                throw;
            }
            finally
            {
                // Report the final result of a persistent approval choice.
                if (persistentApprovalSelected && commandApproval is not null)
                {
                    // Report persistence status without granting launch authority.
                    try
                    {
                        await CommandPolicies.ReportCompletionAsync(new CommandApprovalCompletion(commandApproval.RequestId, commandSaveReceipt, approved), CancellationToken.None);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException)
                    {
                        // Display failure cannot authorize a launch or expose persistence details to model events.
                        approved = false;
                        _logger.LogWarning("The command approval completion could not be displayed.");
                    }
                }
            }

            // Publish denial and stop when consent was not granted.
            if (!approved)
            {
                const string reason = "The required user approval was not granted.";
                await _events.PublishAsync(
                    new ApprovalDenied(
                        request.SessionId,
                        _timeProvider.GetUtcNow(),
                        approvalId,
                        reason),
                    CancellationToken.None);
                return await CompleteFailureAsync(
                    request,
                    invocationId,
                    ToolErrorClassification.ApprovalDenied,
                    reason,
                    startedAt);
            }

            // Publish the granted approval before charging execution capacity.
            await _events.PublishAsync(
                new ApprovalGranted(
                    request.SessionId,
                    _timeProvider.GetUtcNow(),
                    approvalId),
                CancellationToken.None);
        }

        // Charge the admitted call after approval, then start its active execution budget.
        var budgetStatus = _budget?.Accrue(budgetDelta);

        // Stop if charging the call exhausts the host budget.
        if (budgetStatus?.IsExhausted == true)
        {
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.PolicyDenied,
                budgetStatus.Reason ?? "The tool-call budget is exhausted.",
                startedAt);
        }

        // Start active execution accounting only after policy and consent succeed.
        executionContext = executionContext with
        {
            ExecutionTimeout = tool.Definition.Timeout,
            ExecutionDeadline = tool.Definition.Timeout == Timeout.InfiniteTimeSpan ? null : _timeProvider.GetUtcNow() + tool.Definition.Timeout,
        };
        using var timeoutCancellation = new ActiveExecutionBudget(tool.Definition.Timeout, cancellationToken, _timeProvider);
        executionContext = executionContext with { ActiveBudget = timeoutCancellation };
        var executionStarted = _timeProvider.GetTimestamp();
        IReadOnlyList<string> observedConcepts = [];
        ToolSourceDetail? sourceDetail = null;
        var scriptSources = new List<ToolProvenanceSource>();

        // Admit, execute, and bound the tool output under one execution budget.
        try
        {
            var remaining = executionContext.Deadline is { } expires
                ? expires - _timeProvider.GetUtcNow() : Timeout.InfiniteTimeSpan;

            // Stop execution when the remaining admission window is empty.
            if (executionContext.Deadline is not null && remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("The tool invocation deadline expired while waiting.");
            }

            // Link admission waiting to both caller cancellation and active execution time.
            using var admissionCancellation = new CancellationTokenSource(remaining, _timeProvider);
            using var waitingCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeoutCancellation.Token, admissionCancellation.Token);

            // Recheck policy and registration immediately before dispatch.
            void Revalidate()
            {
                // Validate the captured authority immediately before dispatch.
                if (request.Context.SecurityPolicy is { } policy)
                {
                    request.Context.PolicyBinding?.Validate(policy);
                }

                // Compare the live registration with the captured capability.
                var current = _registry.GetRegistration(request.ToolId, request.Context);

                // Reject a replaced or removed tool registration.
                if (registration is null || !ToolRegistrationIdentity.Matches(current, registration))
                {
                    throw new InvalidOperationException("The tool registration changed before execution.");
                }
            }

            // Acquire source capacity within the remaining admission window, then recheck authority before dispatch.
            using var admission = new ToolExecutionAdmission(
                _sourceConcurrencyLimiter,
                ToolConcurrencyScope.Create(source, tool.Definition.Id),
                tool.Definition.Scheduling.MaximumSourceConcurrency,
                Revalidate,
                timeoutCancellation.Token);
            await admission.AcquireAsync(waitingCancellation.Token);

            // Revalidate required skill tools after capacity admission.
            if (request.Context.RequiredSkillToolIds.Contains(request.ToolId, StringComparer.OrdinalIgnoreCase))
            {
                Revalidate();
            }

            // Honor waiting cancellation before final authority checks.
            waitingCancellation.Token.ThrowIfCancellationRequested();

            // Check policy validity after the cancellable admission wait.
            if (request.Context.SecurityPolicy is { } capturedPolicy)
            {
                request.Context.PolicyBinding?.Validate(capturedPolicy);
            }

            // Reject admission that expires before command consent is consumed.
            if (executionContext.Deadline <= _timeProvider.GetUtcNow())
            {
                throw new TimeoutException("The tool invocation deadline expired while waiting.");
            }

            // Consume current command authority once before dispatch.
            if ((rememberedCommandEpoch is { } epoch && epoch != CommandPolicies.Grants.Epoch)
                || (commandApproval is not null && !CommandPolicies.Grants.Consume(commandApproval.RequestId, commandApproval.ContextFingerprint, commandApproval.SessionEpoch)))
            {
                throw new UnauthorizedAccessException(ShellCommandPreparation.DenialReasonCode);
            }

            // Retain only normalized concepts that need no sanitization changes.
            observedConcepts = input is IConceptToolInput conceptInput && ConfiguredTool.Unwrap(tool).GetType().Assembly == typeof(MemoriesTool).Assembly
                ? MemoryConcepts.Normalize(conceptInput.Concepts).Where(concept => _sanitizer.Sanitize(concept) == concept).ToArray() : [];

            // Capture script source once and bind its nested tool handlers.
            if (ConfiguredTool.Unwrap(tool) is CSharpScriptTool scriptTool && input is CSharpScriptInput script)
            {
                var prepared = await scriptTool.PrepareSourceAsync(script, executionContext, timeoutCancellation.Token);
                executionContext = executionContext with
                {
                    PreparedScriptSource = prepared,
                    MarkScriptDispatched = request.Completion is { } scriptCompletion ? () => scriptCompletion.ScriptDispatched = true : null,
                    Invocation = request.Context with { ScriptHandlers = CreateScriptHandlers(request, scriptSources) },
                };

                // Retain and execute the same captured string; never reread the selected path.
                var retainSource = prepared.Code.Length <= ToolSourceDetail.MaximumCharacters;
                sourceDetail = new ToolSourceDetail
                {
                    ToolInvocationId = invocationId,
                    Language = "csharp",
                    Availability = retainSource ? ToolSourceAvailability.Available : ToolSourceAvailability.RetentionLimitExceeded,
                    Source = retainSource ? prepared.Code : null,
                };
            }

            // Reject script-origin calls whose normal capability is unavailable.
            if (request.Context.IsScriptOrigin && (request.ExpectedRegistration is not { } expected || !IsNormallyEnabled(expected)))
            {
                throw new UnauthorizedAccessException("Script tool was disabled or replaced.");
            }

            // Identify file reads before capturing their observation boundary.
            var isFileRead = tool.Definition.Id == "read_file";

            // The exact byte-capture time is not exposed for every read mode. Use an earlier
            // boundary so post-read decoding, redaction, or paging cannot make old bytes current.
            DateTimeOffset? observationBoundary = request.Context.IsScriptOrigin || isFileRead ? _timeProvider.GetUtcNow() : null;

            // Admit secrets only for the exact extension input and context.
            if (source.Kind == ToolActivitySourceKind.Extension && policyDecision.AdmittedSecrets is { } secrets
                && ReferenceEquals(secrets.Tool, ConfiguredTool.Unwrap(tool))
                && ReferenceEquals(secrets.Input, input) && ReferenceEquals(secrets.Context, request.Context))
            {
                Revalidate();
                executionContext.AdmitSecretReferences(secrets.Tool, input, secrets.References);
            }

            // Revalidate a reviewed extension before it can execute.
            if (reviewedExtension)
            {
                Revalidate();
            }

            // Dispatch with external-write tracking and preserve live suspension ownership.
            timeoutCancellation.Token.ThrowIfCancellationRequested();
            var externalWrite = tool.Definition.SideEffect == ToolSideEffect.WritesExternalData;
            var execution = externalWrite
                ? await admission.AwaitExternalWriteAsync(
                    (markDispatched, token) => tool.ExecuteExternalWriteAsync(input, executionContext, markDispatched, token),
                    request.Completion,
                    timeoutCancellation.Token)
                : source.Kind == ToolActivitySourceKind.Extension
                    ? await admission.AwaitExecutionAsync(token => tool.ExecuteAsync(input, executionContext, token), timeoutCancellation.Token)
                    : await tool.ExecuteAsync(input, executionContext, timeoutCancellation.Token);
            var executionDuration = _timeProvider.GetElapsedTime(executionStarted);
            var authoritativeElapsedMilliseconds = execution.AuthoritativeElapsedMilliseconds
                ?? ToElapsedMilliseconds(executionDuration);

            // Transfer live question ownership instead of publishing terminal output.
            if (execution.Suspension is { } suspension)
            {
                // Permit suspension only from the compiled clarification tool.
                if (ConfiguredTool.Unwrap(tool) is not AskUserTool)
                {
                    throw new InvalidOperationException("Only the compiled clarification tool may suspend a conversation.");
                }

                // Retain elapsed time for eventual question completion.
                if (request.Completion is { } suspendedCompletion)
                {
                    suspendedCompletion.SuspendedElapsedMilliseconds = authoritativeElapsedMilliseconds;
                }

                // Return live suspension ownership without a terminal completion event.
                return new ToolInvocationResult
                {
                    ToolInvocationId = invocationId,
                    ToolId = tool.Definition.Id,
                    Suspension = suspension,
                    SuspensionMaximumOutputBytes = tool.Definition.MaximumOutputBytes,
                    SuspensionCompletion = request.Completion,
                    Duration = executionDuration,
                };
            }

            // Bound and sanitize completed output without discarding an external write's terminal evidence on cancellation.
            var serializationCancellationToken = externalWrite || execution.Failure?.Classification == ToolErrorClassification.Cancelled
                ? CancellationToken.None
                : timeoutCancellation.Token;
            await using var resultStream = new MemoryStream();
            await JsonSerializer.SerializeAsync(
                resultStream,
                execution.Value,
                execution.Value.GetType(),
                cancellationToken: serializationCancellationToken);

            // Reject serialized output above the tool's byte limit.
            if (resultStream.Length > tool.Definition.MaximumOutputBytes)
            {
                return await CompleteFailureAsync(
                    request,
                    invocationId,
                    ToolErrorClassification.OutputLimitExceeded,
                    "The tool result exceeded its declared output bound.",
                    startedAt,
                    isTruncated: true,
                    source,
                    authoritativeElapsedMilliseconds,
                    concepts: observedConcepts,
                    sourceDetail: sourceDetail);
            }

            // Sanitize serialized output before enforcing the final byte ceiling.
            var resultJson = JsonOutputSanitizer.Sanitize(
                Encoding.UTF8.GetString(resultStream.GetBuffer(), 0, (int)resultStream.Length),
                _sanitizer);

            // Enforce the output limit after centralized sanitization.
            if (ConfiguredTool.Unwrap(tool) is not IPostSanitizationToolOutputBoundary
                && Encoding.UTF8.GetByteCount(resultJson) > tool.Definition.MaximumOutputBytes)
            {
                return await CompleteFailureAsync(
                    request,
                    invocationId,
                    ToolErrorClassification.OutputLimitExceeded,
                    "The sanitized tool result exceeded its declared output bound.",
                    startedAt,
                    isTruncated: true,
                    source,
                    authoritativeElapsedMilliseconds,
                    concepts: observedConcepts,
                    sourceDetail: sourceDetail);
            }

            // Keep separate model-visible output subject to the same host bounds.
            string? modelResultContent = null;

            // Sanitize the separate model-visible payload when it is present.
            if (!string.IsNullOrEmpty(execution.ModelResultContent))
            {
                modelResultContent = JsonOutputSanitizer.SanitizeJsonOrText(execution.ModelResultContent, _sanitizer);

                // Apply the same byte ceiling to model-visible content.
                if (ConfiguredTool.Unwrap(tool) is not IPostSanitizationToolOutputBoundary
                    && Encoding.UTF8.GetByteCount(modelResultContent) > tool.Definition.MaximumOutputBytes)
                {
                    return await CompleteFailureAsync(
                        request,
                        invocationId,
                        ToolErrorClassification.OutputLimitExceeded,
                        "The sanitized model-visible tool result exceeded its declared output bound.",
                        startedAt,
                        isTruncated: true,
                        source,
                        authoritativeElapsedMilliseconds,
                        concepts: observedConcepts,
                        sourceDetail: sourceDetail);
                }
            }

            // Apply any tool-specific fit after centralized sanitization.
            var isTruncated = execution.IsTruncated;

            // Let the output owner fit both sanitized payloads to the byte limit.
            if (ConfiguredTool.Unwrap(tool) is IPostSanitizationToolOutputBoundary outputBoundary)
            {
                var boundedOutput = outputBoundary.BoundSanitizedOutput(
                    resultJson,
                    modelResultContent,
                    request.Context,
                    tool.Definition.MaximumOutputBytes,
                    _sanitizer);
                resultJson = boundedOutput.ResultJson;
                modelResultContent = boundedOutput.ModelResultContent;
                isTruncated |= boundedOutput.WasTruncated;

                // Verify both payloads after the tool-specific output fit.
                if (Encoding.UTF8.GetByteCount(resultJson) > tool.Definition.MaximumOutputBytes
                    || (modelResultContent is not null
                        && Encoding.UTF8.GetByteCount(modelResultContent) > tool.Definition.MaximumOutputBytes))
                {
                    return await CompleteFailureAsync(
                        request,
                        invocationId,
                        ToolErrorClassification.OutputLimitExceeded,
                        "The bounded sanitized tool output exceeded its declared output bound.",
                        startedAt,
                        isTruncated: true,
                        source,
                        authoritativeElapsedMilliseconds,
                        concepts: observedConcepts,
                        sourceDetail: sourceDetail);
                }
            }

            // Publish the admitted terminal output and hooks before returning its attributable result.
            var duration = authoritativeElapsedMilliseconds is { } measured
                ? TimeSpan.FromMilliseconds(measured)
                : TimeSpan.Zero;
            var failure = execution.Failure;
            var succeeded = failure is null;
            var classification = failure?.Classification ?? ToolErrorClassification.None;
            var error = failure is null ? null : _sanitizer.Sanitize(failure.Message);
            activity?.SetTag("threadsmith.tool.succeeded", succeeded);
            activity?.SetTag("threadsmith.tool.error_classification", classification.ToString());
            activity?.SetStatus(succeeded ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            _latency.Record(duration.TotalMilliseconds, new KeyValuePair<string, object?>(
                "threadsmith.tool.id",
                tool.Definition.Id));
            await _events.PublishAsync(
                new ToolInvocationCompleted(
                    request.SessionId,
                    _timeProvider.GetUtcNow(),
                    invocationId,
                    succeeded,
                    resultJson,
                    Error: error,
                    IsTruncated: isTruncated,
                    Source: source,
                    ElapsedMilliseconds: authoritativeElapsedMilliseconds,
                    Outcome: GetOutcome(classification),
                    ModelResultContent: modelResultContent,
                    TransientActivityDetail: NormalizeActivityDetail(
                        execution.TransientActivityDetail,
                        _presentationLimits.MaximumTransientActivityDetailCharacters))
                { RunId = request.RunId, SourceDetail = sourceDetail, IsScriptOrigin = request.Context.IsScriptOrigin },
                CancellationToken.None);
            await InvokeAfterHookAsync(request, invocationId, succeeded, failure?.Classification.ToString(), suppressLifecycleHooks);
            request.Completion?.Record(succeeded ? ToolTelemetryStatus.Succeeded : ToolTelemetryStatus.Failed, authoritativeElapsedMilliseconds);
            return new ToolInvocationResult
            {
                ToolInvocationId = invocationId,
                ToolId = tool.Definition.Id,
                Succeeded = succeeded,

                // Preserve action-level failures in otherwise completed tool output.
                ActionFailure = execution.Value switch
                {
                    ProcessExecutionResult { TimedOut: true } or ValidationToolResult { TimedOut: true } or TargetedTestResult { TimedOut: true } or SourceEditReceipt { Status: SourceEditStatus.RecoveryRequired } => ToolErrorClassification.Timeout,
                    SourceEditReceipt { Status: SourceEditStatus.Denied } => ToolErrorClassification.ApprovalDenied,
                    _ => classification,
                },
                ResultJson = resultJson,
                ModelResultContent = modelResultContent,
                RetainedEvidenceContent = execution.RetainedEvidenceContent is { Length: <= ConversationReceiptChecks.MaximumEvidenceBytes } retained
                    ? JsonOutputSanitizer.SanitizeJsonOrText(retained, _sanitizer) : null,
                Concepts = observedConcepts,
                SourceDetail = sourceDetail,
                ReadObservedAt = isFileRead ? observationBoundary : null,
                ObservationStartedAt = request.Context.IsScriptOrigin ? observationBoundary : null,
                Sources = scriptSources.Count == 0 ? execution.Sources : [.. execution.Sources, .. scriptSources.Distinct()],
                Images = succeeded ? execution.Images ?? [] : [],
                IsTruncated = isTruncated,
                ErrorClassification = classification,
                Error = error,
                Duration = duration,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Classify active-budget cancellation separately from caller cancellation.
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.Timeout,
                "The tool invocation timed out.",
                startedAt,
                source: source,
                elapsedMilliseconds: GetElapsedMilliseconds(executionStarted),
                concepts: observedConcepts,
                sourceDetail: sourceDetail);
        }
        catch (OperationCanceledException)
        {
            // Preserve terminal cancellation evidence before returning or throwing.
            var cancelledResult = await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.Cancelled,
                "The tool invocation was cancelled.",
                startedAt,
                source: source,
                elapsedMilliseconds: GetElapsedMilliseconds(executionStarted),
                concepts: observedConcepts,
                sourceDetail: sourceDetail);

            // Return a correlated cancelled result when the batch owns completion.
            if (returnCancellationResult)
            {
                return cancelledResult;
            }

            // Propagate cancellation after recording the terminal tool result.
            throw;
        }
        catch (ToolExecutionException exception)
        {
            // Retain the tool's authoritative error class and elapsed time.
            var elapsedMilliseconds = exception.AuthoritativeElapsedMilliseconds
                ?? GetElapsedMilliseconds(executionStarted);
            return await CompleteFailureAsync(
                request,
                invocationId,
                exception.ErrorClassification,
                exception.Message,
                startedAt,
                source: source,
                elapsedMilliseconds: elapsedMilliseconds,
                transientError: exception.TransientError,
                concepts: observedConcepts,
                sourceDetail: sourceDetail);
        }
        catch (TimeoutException exception)
        {
            // Publish admission or execution timeout evidence.
            return await CompleteFailureAsync(
                request,
                invocationId,
                ToolErrorClassification.Timeout,
                exception.Message,
                startedAt,
                source: source,
                elapsedMilliseconds: GetElapsedMilliseconds(executionStarted),
                concepts: observedConcepts,
                sourceDetail: sourceDetail);
        }
        catch (Exception exception)
        {
            // Keep diagnostic logging and returned failure text sanitized.
            var sanitizedError = _sanitizer.Sanitize(exception.Message);
#if DEBUG
            var sanitizedDiagnostic = _sanitizer.Sanitize(exception.ToString());
            _logger.LogError(
                "Tool {ToolId} failed for invocation {ToolInvocationId}: {Error}{NewLine}{Diagnostic}",
                tool.Definition.Id,
                invocationId.Value,
                sanitizedError,
                Environment.NewLine,
                sanitizedDiagnostic);
#else
            _logger.LogError(
                "Tool {ToolId} failed for invocation {ToolInvocationId}: {Error}",
                tool.Definition.Id,
                invocationId.Value,
                sanitizedError);
#endif
            return await CompleteFailureAsync(
                request,
                invocationId,
                exception is ToolArgumentValidationException ? ToolErrorClassification.InvalidArguments : ToolErrorClassification.ExecutionFailure,
                sanitizedError,
                startedAt,
                source: source,
                elapsedMilliseconds: GetElapsedMilliseconds(executionStarted),
                concepts: observedConcepts,
                sourceDetail: sourceDetail);
        }
    }

    private string CreatePreflightSafeReason(string? preparationError)
    {
        // Use a safe default when preparation supplied no reason.
        if (string.IsNullOrWhiteSpace(preparationError))
        {
            return "Tool arguments do not match the declared input schema or host invariants.";
        }

        // Bound the sanitized reason for model-visible correction.
        var sanitized = _sanitizer.Sanitize(preparationError);
        return string.IsNullOrWhiteSpace(sanitized)
            ? "Tool arguments do not match the declared input schema or host invariants."
            : BoundSingleLine(sanitized, _presentationLimits.MaximumPreflightReasonCharacters);
    }

    private static string BoundSingleLine(string value, int maximumCharacters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCharacters);

        // Replace controls and whitespace while enforcing the character ceiling.
        var builder = new StringBuilder(Math.Min(value.Length, maximumCharacters));

        // Copy only the characters that fit in the single-line reason.
        foreach (var character in value)
        {
            // Stop before the configured character limit is exceeded.
            if (builder.Length == maximumCharacters)
            {
                break;
            }

            // Replace control characters and whitespace with safe spaces.
            builder.Append(char.IsWhiteSpace(character) || char.IsControl(character) ? ' ' : character);
        }

        // Remove leading and trailing spaces from the bounded reason.
        return builder.ToString().Trim();
    }

    private string? CreateActivityDetail(ITool tool, object input)
    {
        // Optional activity detail must not fail the invocation.
        string? detail;

        // Read optional activity detail without failing the tool call.
        try
        {
            detail = tool.GetActivityDetail(input);
        }
        catch (Exception exception)
        {
            // Omit optional detail when its producer fails.
            _logger.LogWarning(
                exception,
                "Tool {ToolId} failed to create optional activity detail.",
                tool.Definition.Id);
            return null;
        }

        // Apply the shared activity-detail sanitizer and character ceiling.
        return NormalizeActivityDetail(detail, _presentationLimits.MaximumActivityDetailCharacters);
    }

    private string? CreateTransientActivityDetail(ITool tool, object input, ToolExecutionContext context)
    {
        // Skip live detail when the tool does not supply it.
        if (ConfiguredTool.Unwrap(tool) is not ITransientToolActivityDetail transientTool)
        {
            return null;
        }

        // Treat optional live detail as best-effort presentation data.
        try
        {
            return NormalizeActivityDetail(
                transientTool.GetTransientActivityDetail(input, context),
                _presentationLimits.MaximumTransientActivityDetailCharacters);
        }
        catch (Exception)
        {
            // Keep live-detail failure outside the invocation outcome.
            _logger.LogWarning("Tool {ToolId} could not create live activity detail.", tool.Definition.Id);
            return null;
        }
    }

    private string? NormalizeActivityDetail(string? detail, int maximumCharacters)
    {
        // Omit activity detail that has no visible content.
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        // Collapse whitespace without exposing terminal controls.
        var sanitized = _sanitizer.Sanitize(detail);
        var normalized = new StringBuilder(Math.Min(sanitized.Length, maximumCharacters));
        var previousWasWhitespace = false;

        // Normalize each rune without splitting Unicode characters.
        foreach (var rune in sanitized.EnumerateRunes())
        {
            var isWhitespace = Rune.IsWhiteSpace(rune) || Rune.IsControl(rune);

            // Collapse whitespace and control runs to one space.
            if (isWhitespace)
            {
                // Add a separator only after existing visible content.
                if (!previousWasWhitespace && normalized.Length > 0)
                {
                    normalized.Append(' ');
                }

                // Suppress repeated spaces until visible content resumes.
                previousWasWhitespace = true;
            }
            else
            {
                // Preserve visible runes and reset whitespace tracking.
                normalized.Append(rune.ToString());
                previousWasWhitespace = false;
            }

            // Stop once enough content exists to mark truncation.
            if (normalized.Length > maximumCharacters)
            {
                break;
            }
        }

        // Mark truncation without splitting a Unicode rune.
        var result = normalized.ToString().Trim();

        // Replace excess content with a bounded truncation marker.
        if (result.Length > maximumCharacters)
        {
            // Fit the marker itself when the limit leaves no content space.
            if (maximumCharacters <= 3)
            {
                return "..."[..maximumCharacters];
            }

            // Reserve space for the marker before rebuilding the visible prefix.
            var maximumContentCharacters = maximumCharacters - 3;
            normalized.Clear();

            // Rebuild the prefix with room reserved for the marker.
            foreach (var rune in result.EnumerateRunes())
            {
                // Keep only complete runes within the remaining prefix space.
                if (normalized.Length + rune.Utf16SequenceLength > maximumContentCharacters)
                {
                    break;
                }

                // Copy this complete rune into the bounded prefix.
                normalized.Append(rune.ToString());
            }

            // Append the marker after the last complete visible rune.
            result = normalized.ToString().TrimEnd() + "...";
        }

        // Omit detail that became empty after normalization.
        return result.Length == 0 ? null : result;
    }

    private Task PublishStartedAsync(
        ToolInvocationRequest request,
        ToolInvocationId invocationId,
        DateTimeOffset startedAt,
        ToolActivitySource source,
        string? activityDetail,
        string? transientActivityDetail = null)
    {
        // Publish one start event with bounded activity detail and caller attribution.
        return _events.PublishAsync(
            new ToolInvocationStarted(
                request.SessionId,
                startedAt,
                invocationId,
                request.ToolId,
                request.RunId,
                request.Context.RequestedBy,
                source,
                activityDetail,
                transientActivityDetail,
                NormalizeActivityDetail(request.Context.ActivityOrigin, _presentationLimits.MaximumActivityDetailCharacters),
                request.Context.IsScriptOrigin),
            CancellationToken.None);
    }

    private static OperationActivityOutcome GetOutcome(ToolErrorClassification classification)
    {
        // Map the tool error class to the frontend-neutral activity outcome.
        return classification switch
        {
            ToolErrorClassification.None => OperationActivityOutcome.Completed,
            ToolErrorClassification.Cancelled => OperationActivityOutcome.Cancelled,
            ToolErrorClassification.Timeout => OperationActivityOutcome.TimedOut,
            _ => OperationActivityOutcome.Failed,
        };
    }

    private async Task<ToolInvocationResult> CompleteFailureAsync(
        ToolInvocationRequest request,
        ToolInvocationId invocationId,
        ToolErrorClassification classification,
        string error,
        DateTimeOffset startedAt,
        bool isTruncated = false,
        ToolActivitySource? source = null,
        long? elapsedMilliseconds = null,
        string? transientError = null,
        IReadOnlyList<string>? concepts = null,
        ToolSourceDetail? sourceDetail = null,
        bool skippedBeforeAdmission = false)
    {
        // Record failure and translate command-policy denials into safe guidance.
        request.Completion?.Record(ToolTelemetryStatus.Failed, elapsedMilliseconds);
        var metacharacterDenial = ShellCommandPreparation.TryGetUnquotedMetacharacter(error, out var metacharacter);

        // Replace internal command denial codes with safe correction guidance.
        if ((metacharacterDenial || error == ShellCommandPreparation.DenialReasonCode)
            && ConfiguredTool.Unwrap(_registry.Get(request.ToolId)) is RunProcessTool process)
        {
            error = metacharacterDenial
                ? process.UnquotedMetacharacterDenialMessage(metacharacter)
                : process.CommandDenialMessage;
        }

        // Keep durable errors separate from optional transient details.
        var sanitizedError = _sanitizer.Sanitize(error);
        var returnedError = transientError is null
            ? sanitizedError
            : _sanitizer.Sanitize(transientError);
        source ??= ResolveSourceOrUnknown(request.ToolId);
        var duration = elapsedMilliseconds is { } measured
            ? TimeSpan.FromMilliseconds(measured)
            : TimeSpan.Zero;

        // Mark the active trace only for calls that reached admission.
        if (!skippedBeforeAdmission)
        {
            Activity.Current?.SetTag("threadsmith.tool.succeeded", false);
            Activity.Current?.SetTag("threadsmith.tool.error_classification", classification.ToString());
            Activity.Current?.SetStatus(ActivityStatusCode.Error, classification.ToString());
        }

        // Record failure latency under the requested tool identity.
        _latency.Record(duration.TotalMilliseconds, new KeyValuePair<string, object?>(
            "threadsmith.tool.id",
            request.ToolId));

        // Count argument, policy, and consent rejections separately.
        if (classification is ToolErrorClassification.InvalidArguments
            or ToolErrorClassification.PolicyDenied
            or ToolErrorClassification.ApprovalDenied)
        {
            _rejections.Add(1, new KeyValuePair<string, object?>(
                "threadsmith.tool.classification",
                classification.ToString()));
        }

        // Preserve uncertainty when an external write may already have started.
        string? resultJson = null;

        // Report whether the external write started before the failure.
        if (request.Completion?.ExternalWriteDispatched is { } dispatched)
        {
            // Warn against retrying an external write with an unknown outcome.
            if (dispatched)
            {
                const string warning = " External write outcome unknown. Verify external state before retrying.";
                sanitizedError += warning;
                returnedError += warning;
            }

            // Include external-write phase evidence with the sanitized error.
            resultJson = JsonSerializer.Serialize(new { outcome = dispatched ? "unknown" : "notStarted", phase = dispatched ? "execution" : "admission", error = sanitizedError });
        }

        // Publish one correlated terminal event before returning failure.
        var outcome = GetOutcome(classification);
        await _events.PublishAsync(
            new ToolInvocationCompleted(
                request.SessionId,
                _timeProvider.GetUtcNow(),
                invocationId,
                false,
                ResultJson: resultJson,
                Error: sanitizedError,
                IsTruncated: isTruncated,
                Source: source,
                ElapsedMilliseconds: elapsedMilliseconds,
                Outcome: outcome)
            { RunId = request.RunId, SourceDetail = sourceDetail, IsScriptOrigin = request.Context.IsScriptOrigin },
            CancellationToken.None);
        await InvokeAfterHookAsync(
            request,
            invocationId,
            succeeded: false,
            classification.ToString(),
            skippedBeforeAdmission || request.Context.RequestedBy.StartsWith("hook:", StringComparison.Ordinal));
        return new ToolInvocationResult
        {
            SourceDetail = sourceDetail,
            Concepts = concepts ?? [],
            ToolInvocationId = invocationId,
            ToolId = request.ToolId,
            Succeeded = false,
            IsTruncated = isTruncated,
            ErrorClassification = classification,
            Error = returnedError,
            ResultJson = resultJson,
            Duration = duration,
        };
    }

    private ToolActivitySource ResolveSourceOrUnknown(string toolId)
    {
        // Retain a source label even when the registration is no longer present.
        try
        {
            return _registry.GetSource(toolId);
        }
        catch (KeyNotFoundException)
        {
            // Use a host-owned unknown source when lookup cannot resolve it.
            return new ToolActivitySource(ToolActivitySourceKind.Unknown);
        }
    }

    private long? GetElapsedMilliseconds(long startedTimestamp)
    {
        return ToElapsedMilliseconds(_timeProvider.GetElapsedTime(startedTimestamp));
    }

    private static long? ToElapsedMilliseconds(TimeSpan elapsed)
    {
        return elapsed < TimeSpan.Zero ? null : elapsed.Ticks / TimeSpan.TicksPerMillisecond;
    }

    private async Task InvokeAfterHookAsync(
        ToolInvocationRequest request,
        ToolInvocationId invocationId,
        bool succeeded,
        string? classification,
        bool suppressLifecycleHooks)
    {
        // Skip absent hooks and prevent recursive hook invocation.
        if (_hooks is null || suppressLifecycleHooks)
        {
            return;
        }

        // Pass terminal metadata through the trusted after-invocation hook.
        _ = await _hooks.InvokeAsync(
            HookPoint.AfterToolInvocation,
            request.SessionId,
            request.RunId,
            request.Context.RepositoryPath,
            invocationId.Value,
            0,
            new Dictionary<string, string>
            {
                ["toolId"] = request.ToolId,
                ["succeeded"] = succeeded.ToString(),
                ["classification"] = classification ?? "None",
            },
            storageBinding: request.StorageBinding,
            cancellationToken: CancellationToken.None);
    }

    /// <summary>Admission barrier shared by the prerequisite waves of one batch.</summary>
    private sealed class BatchAdmission
    {
        /// <summary>Gets or sets whether a preceding exclusive script wave timed out after dispatch.</summary>
        internal bool ScriptTimedOut { get; set; }
    }
}
