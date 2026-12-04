namespace Threadsmith.Models.OpenAiCompatible;

using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Streams chat completions from a configured OpenAI-compatible HTTP endpoint.</summary>
internal class OpenAiCompatibleModelProvider : IModelProvider
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string? _apiKey;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly HttpClient? _httpClient;
    private readonly int? _maximumStreamedCharacters;
    private readonly ModelProfile _profile;
    private readonly bool _promptCacheKeyEnabled;
    private readonly OpenAiReasoningCompatibilityConfiguration? _reasoningCompatibility;
    private readonly TimeProvider _timeProvider;

    /// <summary>Identifies compatible private replay payloads.</summary>
    protected virtual string ReplayProtocol => _reasoningCompatibility?.ReplayField == OpenAiReasoningReplayField.Reasoning
        ? "openai-compatible-reasoning-alias" : "openai-compatible-reasoning";

    /// <summary>Whether this protocol can retain completed tool exchanges.</summary>
    protected virtual bool SupportsReasoningReplay => _profile.Provider == "openai-compatible"
        && _reasoningCompatibility is { SupportsReasoningReplay: true };

    /// <summary>Initializes a new instance of the <see cref="OpenAiCompatibleModelProvider"/> class.</summary>
    /// <remarks>The API key is resolved by the composition root and is never persisted by this type.</remarks>
    public OpenAiCompatibleModelProvider(
        HttpClient httpClient,
        ModelProfile profile,
        string? apiKey = null,
        IReadOnlyDictionary<string, string>? headers = null,
        OpenAiReasoningCompatibilityConfiguration? reasoningCompatibility = null,
        int? maximumStreamedCharacters = null,
        bool promptCacheKeyEnabled = false,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumStreamedCharacters.GetValueOrDefault());
        if (!string.Equals(profile.Provider, ProviderFamily, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(profile.Provider, "openai", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Provider '{profile.Provider}' is not OpenAI-compatible.",
                nameof(profile));
        }

        // Retain the validated profile, transport, and protocol-specific settings.
        _httpClient = httpClient;
        _maximumStreamedCharacters = maximumStreamedCharacters;
        _profile = profile;
        _apiKey = apiKey;
        _headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _reasoningCompatibility = reasoningCompatibility;
        _promptCacheKeyEnabled = promptCacheKeyEnabled;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ModelChunk> StreamAsync(
        ModelStreamRequest request,
        CancellationToken cancellationToken = default)
    {
        // Admit the request against this adapter's selected identity and capabilities.
        ArgumentNullException.ThrowIfNull(request);
        if (request.ResolvedProfileId is { } resolvedProfileId
            && resolvedProfileId != _profile.Id)
        {
            throw new ModelProviderException(
                $"Resolved model profile '{resolvedProfileId}' does not match adapter profile "
                + $"'{_profile.Id}'.");
        }

        if (!_profile.Capabilities.Streaming)
        {
            throw new InvalidOperationException(
                $"Model profile '{_profile.Name}' does not advertise streaming support.");
        }

        if (request.Tools.Count > 0 && !_profile.Capabilities.ToolCalls)
        {
            throw new InvalidOperationException(
                $"Model profile '{_profile.Name}' does not advertise tool-call support.");
        }

        if (request.ContainsSensitiveData
            && _profile.SensitiveDataPolicy != ModelSensitiveDataPolicy.Allowed)
        {
            throw new ModelProviderException(
                $"Model profile '{_profile.Name}' prohibits sensitive request content.");
        }

        // Resolve the output ceiling before entering the asynchronous transport lifecycle.
        var maximumOutputTokens = request.MaximumOutputTokens ?? DefaultOutputCeiling;
        if (maximumOutputTokens <= 0 || maximumOutputTokens > _profile.MaximumOutputTokens)
        {
            throw new ModelProviderException(
                "The requested output ceiling must be between 1 and the resolved profile maximum of "
                + $"{_profile.MaximumOutputTokens} tokens.");
        }

        return StreamCoreAsync(request, maximumOutputTokens, cancellationToken);
    }

    /// <summary>Compiled protocol identity used by validation and diagnostics.</summary>
    protected virtual string ProviderFamily => "openai-compatible";

    /// <summary>Projects compiled protocol differences after canonical message and tool projection.</summary>
    protected virtual void ProjectRequest(JsonObject body, ModelStreamRequest request)
    {
    }

    /// <summary>Whether strict tool schema rewriting is supported by this protocol profile.</summary>
    protected virtual bool SupportsStrictArguments => true;

    /// <summary>Whether a response can contain several tool calls.</summary>
    protected virtual bool AllowsParallelTools(ModelStreamRequest request) => request.AllowMultipleToolCalls != false;

    /// <summary>Creates response-local private reasoning state.</summary>
    protected virtual ReasoningAccumulator CreateReasoningAccumulator() => new();

    /// <summary>Normalizes optional protocol charge metadata without changing conservative estimates.</summary>
    protected virtual ModelUsage NormalizeUsage(ModelUsage usage, JsonElement? charge) => usage;

    /// <summary>Owns bounded detached reasoning for one response, never for an adapter lifetime.</summary>
    protected class ReasoningAccumulator
    {
        /// <summary>Whether tool continuation requires exact private protocol state.</summary>
        public virtual bool RequiresPrivateReplay => false;

        /// <summary>Consumes optional protocol detail fragments and returns display text.</summary>
        public virtual string? Append(JsonElement? details, string? text) => text;

        /// <summary>Projects complete private protocol state onto an assistant replay message.</summary>
        public virtual JsonElement? Complete() => null;
    }

    /// <summary>Initializes a new instance of the <see cref="OpenAiCompatibleModelProvider"/> class for credential-free projection.</summary>
    protected OpenAiCompatibleModelProvider(ModelProfile profile)
    {
        _profile = profile;
        _headers = new Dictionary<string, string>();
        _timeProvider = TimeProvider.System;
    }

    /// <summary>Serializes the same canonical wire projection used for dispatch.</summary>
    protected ReadOnlyMemory<byte> ProjectWireRequest(ModelStreamRequest request)
    {
        var tools = ModelToolCanonicalizer.Canonicalize(request.Tools);
        return CreateRequestContent(request, request.MaximumOutputTokens ?? DefaultOutputCeiling, tools, ModelToolWireNameMap.Create(tools));
    }

    /// <summary>Whether this compiled subclass requires post-projection wire changes.</summary>
    protected virtual bool HasRequestProjection => false;

    /// <summary>Default output ceiling used by preparation and dispatch.</summary>
    protected virtual int DefaultOutputCeiling => _profile.MaximumOutputTokens;

    /// <summary>Whether the protocol requires an explicit SSE done marker.</summary>
    protected virtual bool RequiresDoneMarker => false;

    /// <summary>Projects compiled private replay fields after shared correlation.</summary>
    protected virtual void ProjectReplay(JsonObject response)
    {
    }

    /// <summary>Validates available response identity before replay can be committed.</summary>
    protected virtual void ValidateResponseIdentity(string? model, string? provider)
    {
    }

    private async IAsyncEnumerable<ModelChunk> StreamCoreAsync(
        ModelStreamRequest request,
        int maximumOutputTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Bind the selected profile and validate retained private replay capacity.
        request = request with { ResolvedProfileId = request.ResolvedProfileId ?? _profile.Id };
        if (!SupportsReasoningReplay && request.TransientState is { HasResponses: true })
        {
            throw new ModelProviderException("This model does not support private reasoning replay; start a fresh turn.");
        }

        ProviderResponseReplay.Validate(request, _profile, _apiKey ?? string.Empty, ReplayProtocol);
        if (request.TransientState is { HasResponses: true }
            && ProviderResponseReplay.Estimate(request, _profile).TotalCapacityTokens > _profile.ContextWindow)
        {
            throw new ModelProviderException("Private reasoning replay exceeds the selected context window.");
        }

        // Resolve images and create shared naming and cancellation state for all attempts.
        request = await ModelImages.ResolveAsync(request, _profile, cancellationToken);
        var canonicalTools = ModelToolCanonicalizer.Canonicalize(request.Tools);
        var toolNameMap = ModelToolWireNameMap.Create(canonicalTools);
        using var deadlineCancellation = _profile.Timeout > TimeSpan.Zero
            ? new CancellationTokenSource(_profile.Timeout, _timeProvider)
            : null;
        using var requestCancellation = deadlineCancellation is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCancellation.Token);

        // Reuse one wire projection while shared resilience controls attempt delivery.
        var requestContent = CreateRequestContent(request, maximumOutputTokens, canonicalTools, toolNameMap);
        ModelUsage? interruptedUsage = null;
        await foreach (var chunk in ModelStreamResilience.ExecuteAsync(
            SendAttemptAsync, _profile.RetryPolicy, _timeProvider, _profile.Timeout, requestCancellation.Token, cancellationToken))
        {
            yield return chunk;
        }

        async IAsyncEnumerable<ModelChunk> SendAttemptAsync(int attempt, [EnumeratorCancellation] CancellationToken token)
        {
            // Own one HTTP request per attempt and retain earlier interrupted accounting.
            var previousUsage = interruptedUsage;
            using var message = new HttpRequestMessage(HttpMethod.Post, _profile.Endpoint);
            if (!string.IsNullOrWhiteSpace(_apiKey))
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            }

            foreach ((var name, var value) in _headers)
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }

            message.Content = new ReadOnlyMemoryContent(requestContent);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            HttpResponseMessage response;

            // Observe submission and distinguish deadline expiry from transient transport failure.
            try
            {
                token.ThrowIfCancellationRequested();
                var pendingResponse = (_httpClient ?? throw new InvalidOperationException("Projection-only adapter cannot submit requests.")).SendAsync(
                    message, HttpCompletionOption.ResponseHeadersRead, token);
                request.SubmissionObserver?.Invoke();
                response = await pendingResponse.ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                if (token.IsCancellationRequested)
                {
                    throw CreateTimeoutException(exception);
                }

                throw new TransientModelException(
                    $"Model endpoint transport was cancelled before response headers after {attempt} attempts; "
                    + "the model request deadline did not expire.",
                    exception);
            }
            catch (HttpRequestException exception) when (IsTransientTransportFailure(exception))
            {
                throw new TransientModelException($"Model endpoint transport remained unavailable after {attempt} attempts.", exception);
            }

            // Admit the HTTP status and consume the stream within response ownership.
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var statusCode = response.StatusCode;
                    var details = await ProviderErrorDetails.ReadAsync(response, _apiKey, token, _timeProvider);
                    if (statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable || (int)statusCode == 529)
                    {
                        throw new TransientModelException(ProviderErrorDetails.PreferMessage(details, $"Model endpoint remained unavailable after {attempt} attempts (HTTP {(int)statusCode})."))
                        {
                            IsRateLimit = statusCode == HttpStatusCode.TooManyRequests,
                            IsOverloaded = statusCode == HttpStatusCode.ServiceUnavailable || (int)statusCode == 529,
                            RetryAfter = ModelStreamRetry.ReadRetryAfter(response.Headers, _timeProvider.GetUtcNow()),
                        };
                    }

                    throw new ModelProviderException(ProviderErrorDetails.PreferMessage(details, $"Model endpoint rejected the request with HTTP {(int)statusCode}."));
                }

                // Translate connection failures while forwarding validated response chunks.
                await using var chunks = ReadResponseAsync(
                    response, request, canonicalTools, toolNameMap, maximumOutputTokens, requestCancellation, token).GetAsyncEnumerator(token);
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await chunks.MoveNextAsync();
                    }
                    catch (Exception exception) when (exception is IOException
                        || (exception is HttpRequestException transport && IsTransientTransportFailure(transport)))
                    {
                        token.ThrowIfCancellationRequested();
                        throw new TransientModelException(
                            $"Model endpoint connection ended before completion ({TransportFailureKind(exception)}).", exception);
                    }

                    if (!hasNext)
                    {
                        yield break;
                    }

                    // Publish cumulative usage rather than dropping costs from prior attempts.
                    var chunk = chunks.Current;
                    if (chunk.Usage is { } usage)
                    {
                        var cumulative = ModelStreamRetry.CombineUsage(previousUsage, usage);
                        interruptedUsage = cumulative;
                        chunk = chunk with { Usage = cumulative };
                    }

                    yield return chunk;
                }
            }
        }
    }

    private async IAsyncEnumerable<ModelChunk> ReadResponseAsync(
        HttpResponseMessage response,
        ModelStreamRequest request,
        IReadOnlyList<ModelToolDefinition> canonicalTools,
        ModelToolWireNameMap toolNameMap,
        int maximumOutputTokens,
        CancellationTokenSource requestCancellation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Classify stream-opening cancellation before taking ownership of the reader.
        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw requestCancellation.IsCancellationRequested
                ? CreateTimeoutException(exception)
                : new TransientModelException("Model endpoint transport was cancelled while opening the response stream.", exception);
        }

        // Keep all per-response accumulation inside the stream and reader lifetime.
        await using (stream)
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            var toolCalls = new Dictionary<int, ToolCallAccumulator>();
            long completionCharacters = 0;
            long toolCallCount = 0;
            var outputTracker = new StreamedOutputTracker(_profile.MaximumStreamedBytes, _maximumStreamedCharacters);
            var usageReported = false;
            long reportedOutputTokens = 0;
            var textGuard = canonicalTools.Count > 0 ? new NativeToolTextGuard() : null;
            var orphanedToolArguments = false;
            var completed = false;
            var receivedDone = false;

            // Guard interrupted responses from releasing an unconfirmed tool batch.
            void RejectUnconfirmedTools()
            {
                if (request.StopOnUnconfirmedToolStream && toolCalls.Count != 0)
                {
                    throw new ModelProviderException("The tool stream ended without confirmed tool-call completion; no tools were released.");
                }
            }

            // Retain private reasoning and correlated calls until terminal accounting is final.
            string? terminalReason = null;
            var reasoningState = CreateReasoningAccumulator();
            var replayReasoning = SupportsReasoningReplay ? new StringBuilder() : null;
            var replayText = SupportsReasoningReplay ? new StringBuilder() : null;
            OpenAiMessage? pendingReplayResponse = null;
            IReadOnlyList<ModelChunk> pendingReplayToolChunks = [];

            // Read SSE data while distinguishing transport interruption from valid completion.
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(cancellationToken);
                }
                catch (Exception exception) when (request.StopOnUnconfirmedToolStream && toolCalls.Count != 0 && !cancellationToken.IsCancellationRequested && exception is IOException or HttpRequestException or OperationCanceledException)
                {
                    throw new ModelProviderException("The connection was interrupted during a tool call; no tools were released.");
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    throw requestCancellation.IsCancellationRequested
                        ? CreateTimeoutException(exception)
                        : new TransientModelException("Model endpoint transport was cancelled while reading the response stream.", exception);
                }

                if (line is null)
                {
                    if (!completed)
                    {
                        RejectUnconfirmedTools();
                        throw new TransientModelException("Model endpoint connection ended without a completed response.");
                    }

                    break;
                }

                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var payload = line.AsSpan(5).Trim().ToString();
                if (string.Equals(payload, "[DONE]", StringComparison.Ordinal))
                {
                    receivedDone = true;
                    break;
                }

                // Parse each payload before interpreting usage, errors, or choice deltas.
                OpenAiStreamEnvelope envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<OpenAiStreamEnvelope>(payload, _jsonOptions)
                        ?? throw new JsonException("The provider chunk was empty.");
                }
                catch (JsonException exception)
                {
                    throw new MalformedModelOutputException(
                        "The provider returned a malformed streaming chunk.",
                        exception);
                }

                var rateLimited = envelope.Error is { } rateLimitError && ModelStreamRetry.IsRateLimitError(rateLimitError);
                var overloaded = envelope.Error is { } overloadError && ModelStreamRetry.IsOverloadError(overloadError);
                var retryable = rateLimited || overloaded;

                // Report available usage conservatively, including interrupted attempts.
                if (envelope.Usage is { } reportedUsage
                    && (!retryable || reportedUsage.PromptTokens != 0 || reportedUsage.CompletionTokens != 0
                        || reportedUsage.Cost is not null || reportedUsage.PromptTokenDetails is not null
                        || reportedUsage.CacheReadInputTokens is not null || reportedUsage.CacheCreationInputTokens is not null
                        || reportedUsage.CompletionTokenDetails.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)))
                {
                    if (reportedUsage.PromptTokens < 0 || reportedUsage.CompletionTokens < 0)
                    {
                        throw new MalformedModelOutputException(
                            "The provider returned negative token usage.");
                    }

                    var inputCount = reportedUsage.PromptTokens ?? request.WireEstimate?.WireInputTokens ?? EstimateTokenCount(request.Input.Length);
                    var outputCount = reportedUsage.CompletionTokens ?? EstimateTokenCount(completionCharacters);
                    var reasoningCount = ReasoningTokenUsage.Read(reportedUsage.CompletionTokenDetails, "reasoning_tokens", reportedUsage.CompletionTokens ?? long.MaxValue);
                    outputCount = Math.Max(outputCount, reasoningCount ?? 0);
                    usageReported = true;
                    reportedOutputTokens = Math.Max(reportedOutputTokens, outputCount);
                    var conservativeInputTokens = Math.Max(
                        inputCount,
                        request.WireEstimate?.WireInputTokens ?? EstimateTokenCount(request.Input.Length));
                    var conservativeOutputTokens = Math.Max(
                        outputCount,
                        EstimateTokenCount(completionCharacters));
                    yield return new ModelChunk
                    {
                        IsInterruptedUsage = retryable,
                        Usage = NormalizeUsage(
                            new ModelUsage(
                            inputCount,
                            outputCount,
                            _profile.Cost.Calculate(
                                conservativeInputTokens,
                                conservativeOutputTokens),
                            IsEstimate: reportedUsage.PromptTokens is null || reportedUsage.CompletionTokens is null,
                            Cache: CreateCacheUsage(reportedUsage))
                            {
                                ReasoningTokens = reasoningCount,
                            },
                            reportedUsage.Cost),
                    };
                }

                // Validate identity and reject provider failures before publishing choice output.
                ValidateResponseIdentity(envelope.Model, envelope.Provider);

                if (retryable)
                {
                    RejectUnconfirmedTools();
                    throw new TransientModelException(ProviderErrorDetails.PreferMessage(ProviderErrorDetails.Format(envelope.Error ?? default, _apiKey, envelope.Provider, envelope.RequestId, envelope.Id), "The model endpoint reported temporary provider unavailability inside the response stream."))
                    { IsRateLimit = rateLimited, IsOverloaded = overloaded };
                }

                if (envelope.Error is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } error)
                {
                    var code = error.ValueKind == JsonValueKind.Object
                        && error.TryGetProperty("code", out var errorCode)
                        && errorCode.ValueKind == JsonValueKind.Number
                        && errorCode.TryGetInt32(out var status)
                        && status is >= 400 and <= 599
                            ? $" (code {status})"
                            : string.Empty;

                    throw new ModelProviderException(
                        ProviderErrorDetails.PreferMessage(ProviderErrorDetails.Format(error, _apiKey, envelope.Provider, envelope.RequestId, envelope.Id), $"The model endpoint reported an error inside the response stream{code}. "));
                }

                // Process deltas once and reject any changes after a terminal choice.
                foreach (var choice in envelope.Choices)
                {
                    if (completed)
                    {
                        if (choice.Delta.Content is { Length: > 0 } || choice.Delta.ToolCalls.Count > 0
                            || (choice.Delta.ReasoningDetails is { } trailingDetails && (trailingDetails.ValueKind != JsonValueKind.Array || trailingDetails.GetArrayLength() != 0)) || ResolveReasoningDelta(choice.Delta) is { Length: > 0 }
                            || (choice.FinishReason is not null && choice.FinishReason != terminalReason))
                        {
                            throw new MalformedModelOutputException("The provider changed a completed response.");
                        }

                        continue;
                    }

                    // Account for reasoning before retaining or displaying its text.
                    if (choice.Delta.ReasoningDetails is { } detailBytes)
                    {
                        outputTracker.Add(detailBytes.GetRawText());
                    }

                    var reasoning = reasoningState.Append(choice.Delta.ReasoningDetails, ResolveReasoningDelta(choice.Delta));
                    if (reasoning is { Length: > 0 })
                    {
                        outputTracker.Add(reasoning);
                        completionCharacters += reasoning.Length;
                        replayReasoning?.Append(reasoning);
                        if (request.IncludeReasoningText != false)
                        {
                            yield return new ModelChunk { Reasoning = reasoning };
                        }
                    }

                    // Buffer possible tool-parameter tails before forwarding visible assistant text.
                    if (choice.Delta.Content is { Length: > 0 } content)
                    {
                        outputTracker.Add(content);
                        completionCharacters += content.Length;
                        replayText?.Append(content);
                        var visibleContent = textGuard?.Append(content) ?? content;
                        if (!orphanedToolArguments && visibleContent.Length > 0)
                        {
                            yield return new ModelChunk { Text = visibleContent };
                        }
                    }

                    // Bound and assemble indexed tool identifiers, names, and arguments.
                    foreach (var toolCall in choice.Delta.ToolCalls)
                    {
                        if (!toolCalls.TryGetValue(toolCall.Index, out var accumulator))
                        {
                            toolCallCount++;
                            if (_profile.MaximumToolCalls > 0 && toolCallCount > _profile.MaximumToolCalls)
                            {
                                throw new MalformedModelOutputException(
                                    "The provider exceeded the maximum accumulated tool-call count.");
                            }

                            accumulator = new ToolCallAccumulator();
                            toolCalls.Add(toolCall.Index, accumulator);
                        }

                        accumulator.AppendId(toolCall.Id, outputTracker);
                        if (toolCall.Function is { } function)
                        {
                            accumulator.AppendName(function.Name, outputTracker);
                            accumulator.AppendArguments(function.Arguments, outputTracker);
                            completionCharacters += (long)(function.Name?.Length ?? 0)
                                + (function.Arguments?.Length ?? 0);
                        }
                    }

                    // Close visible text and retain any private tool exchange for the usage trailer.
                    if (choice.FinishReason is { } finishReason)
                    {
                        completed = true;
                        terminalReason = finishReason;
                        if (textGuard is not null)
                        {
                            orphanedToolArguments |= textGuard.Complete(toolCallCount > 0, out var remainingText);
                            if (remainingText.Length > 0)
                            {
                                yield return new ModelChunk { Text = remainingText };
                            }
                        }

                        if (orphanedToolArguments)
                        {
                            // Keep reading the usage trailer, but release no calls from this response.
                            continue;
                        }

                        var calls = toolCalls.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
                        IReadOnlyList<ModelChunk> toolChunks = [];
                        if (finishReason == "tool_calls" && calls.Length > 0 && SupportsReasoningReplay
                            && (replayReasoning is { Length: > 0 } || reasoningState.Complete() is not null))
                        {
                            pendingReplayResponse = new OpenAiMessage
                            {
                                Role = "assistant",
                                Content = replayText?.ToString(),
                                ReasoningDetails = reasoningState.Complete(),
                                ReasoningContent = _reasoningCompatibility?.ReplayField == OpenAiReasoningReplayField.Reasoning ? null : replayReasoning?.ToString(),
                                Reasoning = _reasoningCompatibility?.ReplayField == OpenAiReasoningReplayField.Reasoning ? replayReasoning?.ToString() : null,
                                ToolCalls = calls.Select(call => new OpenAiMessageToolCall
                                {
                                    Id = call.Id,
                                    Function = new OpenAiMessageFunctionCall { Name = call.Name, Arguments = call.Arguments },
                                }).ToArray(),
                            };

                            // The usage trailer follows finish_reason. Keep the correlated batch
                            // behind its envelope until the immutable replay allowance is final.
                            pendingReplayToolChunks = toolChunks;
                            continue;
                        }

                        pendingReplayToolChunks = toolChunks;
                    }
                }
            }

            // Flush buffered text and require the protocol's terminal markers.
            if (textGuard is not null)
            {
                orphanedToolArguments |= textGuard.Complete(toolCallCount > 0, out var remainingText);
                if (remainingText.Length > 0)
                {
                    yield return new ModelChunk { Text = remainingText };
                }
            }

            if (!completed || (RequiresDoneMarker && !receivedDone))
            {
                RejectUnconfirmedTools();
            }

            if (RequiresDoneMarker && (!completed || !receivedDone))
            {
                throw new TransientModelException("Model endpoint connection ended without a completed response.");
            }

            // Supply estimated usage before rejecting malformed or unsafe tool output.
            if (!usageReported)
            {
                var inputTokens = request.WireEstimate?.WireInputTokens
                    ?? EstimateTokenCount(request.Input.Length);
                var outputTokens = EstimateTokenCount(completionCharacters);
                yield return new ModelChunk
                {
                    Usage = NormalizeUsage(
                        new ModelUsage(
                        inputTokens,
                        outputTokens,
                        _profile.Cost.Calculate(inputTokens, outputTokens),
                        IsEstimate: true),
                        null),
                };
            }

            // Admit completion, replay support, and batch size before validating invocations.
            if (orphanedToolArguments)
            {
                throw new MalformedInvocationException(new MalformedInvocationDiagnostic
                {
                    Kind = MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                    ProviderFamily = ProviderFamily,
                    ToolCallCount = toolCalls.Count,
                    SafeMessage = "The provider emitted tool parameters as assistant text. "
                        + "The tool batch was not executed because its arguments may be incomplete.",
                });
            }

            if (toolCalls.Count > 0 && terminalReason is not null && terminalReason != "tool_calls")
            {
                if (terminalReason == "length")
                {
                    throw new MalformedInvocationException(new MalformedInvocationDiagnostic
                    {
                        Kind = MalformedInvocationFailureKind.TruncatedArguments,
                        ProviderFamily = ProviderFamily,
                        ToolCallCount = toolCalls.Count,
                        SafeMessage = ModelOutputValidator.TruncatedInvocationMessage,
                    });
                }

                throw new MalformedModelOutputException("The provider returned tools without a successful tool-call completion.");
            }

            if (toolCalls.Count > 0 && reasoningState.RequiresPrivateReplay && !SupportsReasoningReplay)
            {
                throw new ModelProviderException("The provider returned signed reasoning that this profile cannot safely replay; the tool batch was not executed.");
            }

            if (toolCalls.Count > 1 && !AllowsParallelTools(request))
            {
                throw new MalformedModelOutputException("The provider returned multiple tools when parallel calls are unavailable.");
            }

            // Validate the full batch and publish any owned replay envelope before its tools.
            pendingReplayToolChunks = DrainToolCalls(toolCalls, toolNameMap, terminalReason == "length" || reportedOutputTokens >= maximumOutputTokens);

            if (pendingReplayResponse is { ToolCalls: { } replayCalls })
            {
                cancellationToken.ThrowIfCancellationRequested();
                var responseNode = JsonSerializer.SerializeToNode(pendingReplayResponse, _jsonOptions)
                    ?? throw new ModelProviderException("Missing assistant response.");
                ProjectReplay(responseNode.AsObject());
                var replay = ProviderResponseReplay.Create(
                    request,
                    _profile,
                    _apiKey ?? string.Empty,
                    ReplayProtocol,
                    responseNode,
                    replayCalls.Select(call => call.Id).ToArray(),
                    Math.Max(reportedOutputTokens, EstimateTokenCount(completionCharacters)));
                try
                {
                    yield return new ModelChunk { ResponseEnvelope = replay };
                }
                finally
                {
                    if (!replay.IsRetained)
                    {
                        replay.Dispose();
                    }
                }
            }

            // Release correlated tools in order, then expose the host-owned finish reason.
            foreach (var toolChunk in pendingReplayToolChunks)
            {
                yield return toolChunk;
            }

            if (terminalReason is not null)
            {
                yield return new ModelChunk
                {
                    FinishReason = terminalReason switch
                    {
                        "stop" => ModelFinishReason.Stop,
                        "tool_calls" => ModelFinishReason.ToolCalls,
                        "length" => ModelFinishReason.Length,
                        _ => ModelFinishReason.Other,
                    },
                };
            }
        }
    }

    private ReadOnlyMemory<byte> CreateRequestContent(
        ModelStreamRequest request,
        int maximumOutputTokens,
        IReadOnlyList<ModelToolDefinition> canonicalTools,
        ModelToolWireNameMap toolNameMap)
    {
        // Validate tool schemas and project canonical names with optional strict rewriting.
        var tools = new List<OpenAiTool>(canonicalTools.Count);
        foreach (var definition in canonicalTools)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Description);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.ArgumentsJsonSchema);
            JsonDocument schema;
            try
            {
                schema = JsonDocument.Parse(definition.ArgumentsJsonSchema);
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException(
                    $"Tool '{definition.Name}' has an invalid JSON argument schema.",
                    exception);
            }

            using (schema)
            {
                if (schema.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException(
                        $"Tool '{definition.Name}' argument schema must be a JSON object.");
                }

                var wireToolName = toolNameMap.ToWireName(definition.Name);
                var strictSchema = SupportsStrictArguments && definition.PreferStrictArguments
                    ? ModelToolStrictSchemaProjector.TryCreateStrictFunctionSchema(
                        definition.Name,
                        definition.ArgumentsJsonSchema)
                    : null;
                using var providerSchema = strictSchema is null
                    ? schema
                    : JsonDocument.Parse(strictSchema);
                tools.Add(new OpenAiTool
                {
                    Function = new OpenAiFunction
                    {
                        Name = wireToolName,
                        Description = definition.Description,
                        Parameters = providerSchema.RootElement.Clone(),
                        Strict = strictSchema is null ? null : true,
                    },
                });
            }
        }

        // Combine history, reasoning controls, and tool-aware response formatting.
        var compatibilityFields = new JsonObject();
        ApplyReasoningCompatibility(compatibilityFields, request);
        var body = new OpenAiChatRequest
        {
            Model = _profile.ModelId,
            ReasoningCompatibility = compatibilityFields.Count == 0 ? null : compatibilityFields.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)),
            PromptCacheKey = _promptCacheKeyEnabled
                ? (request.CacheAffinityId ?? request.RunId.Value).ToString("D")
                : null,
            Messages = CreateMessages(request, toolNameMap),
            Stream = true,
            StreamOptions = new OpenAiStreamOptions { IncludeUsage = true },
            MaximumOutputTokens = maximumOutputTokens,
            Temperature = _profile.Temperature,
            Seed = request.Seed,

            // JSON-only grammars can prevent native tool-call emission.
            ResponseFormat = request.RequiredCapabilities.StructuredOutput && tools.Count == 0
                ? new OpenAiResponseFormat { Type = "json_object" }
                : null,
            ReasoningEffort = _reasoningCompatibility is null
                ? ResolveReasoningEffort(request)
                : null,
            Tools = tools.Count == 0 ? null : tools,
            ToolChoice = tools.Count == 0 ? null : "auto",
            ParallelToolCalls = tools.Count == 0 ? null : request.AllowMultipleToolCalls,
        };

        // Reserve image transport capacity and apply any compiled protocol projection.
        var imageBytes = request.Messages.SelectMany(message => message.Content)
            .Where(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)
            .Sum(part => part.Image is { } image && request.ImageData.TryGetValue(image.Id, out var imageData) ? ((imageData.Length + 2L) / 3) * 4 : 0);
        var buffer = new ArrayBufferWriter<byte>(checked((int)imageBytes + 65536));
        using var writer = new Utf8JsonWriter(buffer);
        if (HasRequestProjection)
        {
            var projected = JsonSerializer.SerializeToNode(body, _jsonOptions)?.AsObject()
                ?? throw new ModelProviderException("Missing request projection.");
            ProjectRequest(projected, request);
            projected.WriteTo(writer, _jsonOptions);
        }
        else
        {
            JsonSerializer.Serialize(writer, body, _jsonOptions);
        }

        writer.Flush();
        return buffer.WrittenMemory;
    }

    private static IReadOnlyList<OpenAiMessage> CreateMessages(
        ModelStreamRequest request,
        ModelToolWireNameMap toolNameMap)
    {
        if (request.Messages.Count == 0)
        {
            return [new OpenAiMessage { Role = "user", Content = request.Input }];
        }

        // Track chronological private replay and defer images until each tool-result group ends.
        var messages = new List<OpenAiMessage>(request.Messages.Count);
        var pendingImages = new List<OpenAiMessage>();
        var replay = request.TransientState?.Responses.ToDictionary(item => item.Binding.ModelRound) ?? [];
        var usedReplay = new HashSet<int>();

        // Preserve history order while replacing each retained assistant round exactly once.
        for (var messageIndex = 0; messageIndex < request.Messages.Count; messageIndex++)
        {
            var message = request.Messages[messageIndex];
            if (message.Role != ModelMessageRole.Tool && pendingImages.Count > 0)
            {
                messages.AddRange(pendingImages);
                pendingImages.Clear();
            }

            if (message.Role == ModelMessageRole.Assistant && message.ModelRound is { } round && replay.TryGetValue(round, out var envelope))
            {
                if (usedReplay.Add(round))
                {
                    messages.Add(ProviderResponseReplay.Read(envelope, request, messageIndex).Deserialize<OpenAiMessage>(_jsonOptions)
                        ?? throw new ModelProviderException("Missing private assistant response."));
                }

                continue;
            }

            // Project ordinary roles and tool correlation using model-visible content only.
            var content = message.GetModelVisibleContent();
            switch (message.Role)
            {
                case ModelMessageRole.System:
                    AddSystemMessage(messages, content);
                    break;
                case ModelMessageRole.Developer:
                case ModelMessageRole.HostContext:
                    AddUserMessage(
                        messages,
                        $"<threadsmith_host_context>\n{content}\n</threadsmith_host_context>");
                    break;
                case ModelMessageRole.User:
                    if (message.Content.Any(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image))
                    {
                        messages.Add(new OpenAiMessage { Role = "user", Content = CreateImageContent(request, message) });
                    }
                    else
                    {
                        AddUserMessage(messages, content);
                    }

                    break;
                case ModelMessageRole.Assistant when message.ToolCallId is not null
                    && message.ToolName is not null:
                    AddAssistantToolCall(
                        messages,
                        new OpenAiMessageToolCall
                        {
                            Id = message.ToolCallId,
                            Function = new OpenAiMessageFunctionCall
                            {
                                Name = toolNameMap.ToWireName(message.ToolName),
                                Arguments = content,
                            },
                        });
                    break;
                case ModelMessageRole.Assistant:
                    messages.Add(new OpenAiMessage { Role = "assistant", Content = content });
                    break;
                case ModelMessageRole.Tool when message.ToolCallId is not null:
                    messages.Add(new OpenAiMessage
                    {
                        Role = "tool",
                        Content = content,
                        ToolCallId = message.ModelRound is { } resultRound && replay.ContainsKey(resultRound)
                            ? request.TransientState?.GetWireToolCallId(resultRound, message.ToolCallId) : message.ToolCallId,
                    });
                    if (message.Content.Any(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image))
                    {
                        pendingImages.Add(new OpenAiMessage { Role = "user", Content = CreateImageContent(request, message) });
                    }

                    break;
                default:
                    throw new InvalidOperationException(
                        $"Structured model message '{message.SectionId}' has invalid tool correlation.");
            }
        }

        // Flush trailing image evidence and reject replay without a history position.
        messages.AddRange(pendingImages);
        if (usedReplay.Count != replay.Count)
        {
            throw new ModelProviderException("Private response has no chronological history position.");
        }

        return messages;
    }

    private static OpenAiImageContent CreateImageContent(ModelStreamRequest request, ModelMessage message)
        => new(request, message);

    [JsonConverter(typeof(OpenAiImageContentConverter))]
    private sealed record OpenAiImageContent(ModelStreamRequest Request, ModelMessage Message);

    private sealed class OpenAiImageContentConverter : JsonConverter<OpenAiImageContent>
    {
        public override OpenAiImageContent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, OpenAiImageContent value, JsonSerializerOptions options)
        {
            // Label tool-sourced images without repeating the tool result's text.
            writer.WriteStartArray();
            if (value.Message.Role == ModelMessageRole.Tool)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", JsonSerializer.Serialize(new { tool_call_id = value.Message.ToolCallId, source = "tool_evidence" }));
                writer.WriteEndObject();
            }

            // Serialize visible parts in order while owning temporary base64 buffers locally.
            foreach (var part in value.Message.Content.Where(part => part.IsModelVisible))
            {
                if (part.Image is { } image && part.Kind == ModelContentPartKind.Image)
                {
                    if (!value.Request.ImageData.TryGetValue(image.Id, out var bytes))
                    {
                        throw new ModelProviderException("Image bytes were not resolved before request serialization.");
                    }

                    writer.WriteStartObject();
                    writer.WriteString("type", "image_url");
                    writer.WriteStartObject("image_url");
                    writer.WritePropertyName("url");

                    // These fixed prefixes and base64 ASCII need no JSON escaping. Keep ordinary text
                    // on the normal serializer encoder, and avoid expanding '+' into six UTF-8 bytes.
                    var prefix = image.MediaType == "image/png" ? "\"data:image/png;base64,"u8 : "\"data:image/jpeg;base64,"u8;
                    var encoded = ArrayPool<byte>.Shared.Rent(prefix.Length + Base64.GetMaxEncodedToUtf8Length(bytes.Length) + 1);
                    try
                    {
                        prefix.CopyTo(encoded);
                        Base64.EncodeToUtf8(bytes.Span, encoded.AsSpan(prefix.Length), out _, out var written);
                        encoded[prefix.Length + written] = (byte)'"';
                        writer.WriteRawValue(encoded.AsSpan(0, prefix.Length + written + 1), skipInputValidation: true);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(encoded, clearArray: true);
                    }

                    writer.WriteString("detail", "high");
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                else if (value.Message.Role != ModelMessageRole.Tool)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", part.Content);
                    writer.WriteEndObject();
                }
            }

            writer.WriteEndArray();
        }
    }

    private static void AddSystemMessage(List<OpenAiMessage> messages, string content)
    {
        if (messages.Count > 0 && messages[^1].Role == "system")
        {
            var previous = messages[^1];
            messages[^1] = previous with
            {
                Content = string.Concat(previous.Content, "\n\n", content),
            };
            return;
        }

        messages.Add(new OpenAiMessage { Role = "system", Content = content });
    }

    private static void AddAssistantToolCall(
        List<OpenAiMessage> messages,
        OpenAiMessageToolCall toolCall)
    {
        if (messages.Count > 0
            && messages[^1] is { Role: "assistant", Content: null, ToolCalls: not null } previous)
        {
            messages[^1] = previous with { ToolCalls = [.. previous.ToolCalls, toolCall] };
            return;
        }

        messages.Add(new OpenAiMessage
        {
            Role = "assistant",
            ToolCalls = [toolCall],
        });
    }

    private static void AddUserMessage(List<OpenAiMessage> messages, string content)
    {
        if (messages.Count > 0 && messages[^1].Role == "user" && messages[^1].Content is string)
        {
            var previous = messages[^1];
            messages[^1] = previous with
            {
                Content = string.Concat(previous.Content, "\n\n", content),
            };
            return;
        }

        messages.Add(new OpenAiMessage { Role = "user", Content = content });
    }

    private ModelCacheUsage CreateCacheUsage(OpenAiUsage usage)
    {
        // Resolve supported cache counters without inventing absent provider measurements.
        var cacheReadTokens = usage.PromptTokenDetails?.CachedTokens
            ?? usage.CacheReadInputTokens;
        var cacheWriteTokens = usage.PromptTokenDetails?.CreatedCacheTokens
            ?? usage.PromptTokenDetails?.CacheWriteTokens
            ?? usage.CacheCreationInputTokens;
        if (cacheReadTokens is < 0 || cacheWriteTokens is < 0)
        {
            throw new MalformedModelOutputException("The provider returned negative cache token usage.");
        }

        // Preserve counter availability, input semantics, and provider provenance.
        var reported = cacheReadTokens is not null || cacheWriteTokens is not null;
        return new ModelCacheUsage
        {
            Availability = reported
                ? CacheUsageAvailability.Reported
                : CacheUsageAvailability.Unavailable,
            CacheReadTokens = cacheReadTokens,
            CacheWriteTokens = cacheWriteTokens,
            ReadInputSemantics = cacheReadTokens is not null
                ? CacheReadInputSemantics.IncludedInInput
                : CacheReadInputSemantics.Unknown,
            Provenance = reported ? ProviderFamily + ":usage" : null,
        };
    }

    private static long EstimateTokenCount(long characterCount)
    {
        return characterCount == 0 ? 0 : Math.Max(1, (characterCount + 3L) / 4L);
    }

    /// <summary>
    /// Resolves the <c>reasoning_effort</c> string to send in the request body, or <see langword="null"/>
    /// to omit the field when the profile is a non-reasoning model (supports only <see cref="ReasoningLevel.None"/>)
    /// or the requested level is not supported by the profile.
    /// </summary>
    /// <param name="request">The stream request carrying the reasoning level.</param>
    /// <returns>The model-defined reasoning effort string, or <see langword="null"/> to omit.</returns>
    private string? ResolveReasoningEffort(ModelStreamRequest request)
    {
        var requested = request.ReasoningLevel;

        // Non-reasoning model (supports only None): omit the field entirely.
        if (_profile.SupportedReasoningLevels.Count == 1)
        {
            return null;
        }

        // Reasoning model but the requested level is not supported: clamp to None.
        if (!_profile.SupportsReasoningLevel(requested))
        {
            requested = ReasoningLevel.None;
        }

        return requested.Value;
    }

    private void ApplyReasoningCompatibility(JsonObject body, ModelStreamRequest request)
    {
        var compatibility = _reasoningCompatibility;
        if (compatibility is null)
        {
            return;
        }

        if (!_profile.SupportsReasoningLevel(request.ReasoningLevel))
        {
            var supported = string.Join(", ", _profile.SupportedReasoningLevels);
            throw new ModelProviderException(
                $"Reasoning level '{request.ReasoningLevel}' is unsupported by model profile "
                + $"'{_profile.Name}'. Supported levels: {supported}.");
        }

        // Emit only the request shape declared by the validated compatibility mode.
        switch (compatibility.Mode)
        {
            case OpenAiReasoningControlMode.StandardEffort:
                if (request.ReasoningLevel != ReasoningLevel.None)
                {
                    body["reasoning_effort"] = request.ReasoningLevel.Value;
                }

                break;
            case OpenAiReasoningControlMode.MappedEffort:
                body["reasoning_effort"] = compatibility.LevelMap[request.ReasoningLevel];
                break;
            case OpenAiReasoningControlMode.ChatTemplate:
                var enabled = request.ReasoningLevel != ReasoningLevel.None;
                body["chat_template_kwargs"] = compatibility.ChatTemplateKind switch
                {
                    OpenAiChatTemplateKind.EnableThinkingWithPreservation => new JsonObject
                    {
                        ["enable_thinking"] = enabled,
                        ["preserve_thinking"] = true,
                    },
                    OpenAiChatTemplateKind.ThinkingWithEffort => new JsonObject
                    {
                        ["thinking"] = enabled,
                        ["reasoning_effort"] = compatibility.LevelMap[request.ReasoningLevel],
                    },
                    OpenAiChatTemplateKind.EnableThinkingWithPreservationAndEffort => new JsonObject
                    {
                        ["enable_thinking"] = enabled,
                        ["preserve_thinking"] = true,
                        ["reasoning_effort"] = compatibility.LevelMap[request.ReasoningLevel],
                    },
                    _ => throw new InvalidOperationException("The configured chat-template kind is invalid."),
                };
                break;
            case OpenAiReasoningControlMode.Fixed:
                ApplyFixedRequest(body, compatibility.FixedRequestKind);
                break;
            case OpenAiReasoningControlMode.Unsupported:
                if (compatibility.FixedRequestKind == OpenAiFixedRequestKind.DisableThinkingWithPreservation)
                {
                    ApplyFixedRequest(body, compatibility.FixedRequestKind);
                }

                break;
            case OpenAiReasoningControlMode.AlwaysOn:
                break;
            default:
                throw new InvalidOperationException("The configured reasoning mode is invalid.");
        }
    }

    private static void ApplyFixedRequest(JsonObject body, OpenAiFixedRequestKind? kind)
    {
        switch (kind)
        {
            case OpenAiFixedRequestKind.ThinkingEnvironmentBudget4096:
                body["LLM_ENABLE_THINKING"] = true;
                body["LLM_REASONING_BUDGET"] = 4096;
                return;
            case OpenAiFixedRequestKind.DisableThinkingWithPreservation:
                body["chat_template_kwargs"] = new JsonObject
                {
                    ["enable_thinking"] = false,
                    ["preserve_thinking"] = true,
                };
                return;
            default:
                throw new InvalidOperationException("The configured fixed reasoning request kind is invalid.");
        }
    }

    private string? ResolveReasoningDelta(OpenAiDelta delta)
    {
        return _reasoningCompatibility?.ResponseMode switch
        {
            OpenAiReasoningResponseMode.None => null,
            OpenAiReasoningResponseMode.ReasoningContent => delta.ReasoningContent,
            OpenAiReasoningResponseMode.Reasoning => delta.Reasoning,
            OpenAiReasoningResponseMode.ReasoningText => delta.ReasoningText,
            OpenAiReasoningResponseMode.KnownFields => ResolveKnownReasoningDelta(delta),
            null => ResolveKnownReasoningDelta(delta),
            _ => throw new MalformedModelOutputException("The configured reasoning response mode is invalid."),
        };
    }

    private static string? ResolveKnownReasoningDelta(OpenAiDelta delta)
    {
        return !string.IsNullOrEmpty(delta.ReasoningContent)
            ? delta.ReasoningContent
            : !string.IsNullOrEmpty(delta.Reasoning)
                ? delta.Reasoning
                : delta.ReasoningText;
    }

    private IReadOnlyList<ModelChunk> DrainToolCalls(
        Dictionary<int, ToolCallAccumulator> toolCalls,
        ModelToolWireNameMap toolNameMap,
        bool outputLimitReached)
    {
        // Validate every invocation in wire order before constructing any releasable chunks.
        var calls = toolCalls
            .OrderBy(item => item.Key)
            .Select(item => item.Value)
            .ToArray();
        for (var index = 0; index < calls.Length; index++)
        {
            var output = new ToolRequestModelOutput(
                toolNameMap.ToCanonicalName(calls[index].Name),
                calls[index].Arguments);
            ModelOutputValidator.ValidateInvocation(
                output,
                providerFamily: ProviderFamily,
                toolOrdinal: index,
                toolCallCount: calls.Length,
                outputLimitReached: outputLimitReached);
        }

        // Materialize the accepted batch and clear its mutable accumulation state.
        var chunks = calls
            .Select(call => new ModelChunk
            {
                Output = new ToolRequestModelOutput(
                    toolNameMap.ToCanonicalName(call.Name),
                    call.Arguments),
            })
            .ToArray();
        toolCalls.Clear();
        return chunks;
    }

    private static string TransportFailureKind(Exception exception)
    {
        return exception switch
        {
            HttpIOException io => $"HTTP {io.HttpRequestError}",
            HttpRequestException http => $"HTTP {http.HttpRequestError}",
            _ => "I/O failure",
        };
    }

    private static bool IsTransientTransportFailure(HttpRequestException exception)
    {
        return exception.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError
            or HttpRequestError.HttpProtocolError
            or HttpRequestError.ResponseEnded;
    }

    private ModelProviderTimeoutException CreateTimeoutException(Exception exception)
    {
        return new(
                $"Model profile '{_profile.Name}' exceeded its {_profile.Timeout} request timeout.",
                exception);
    }

    /// <summary>Counts streamed output independently of tokenizer estimates.</summary>
    private sealed class StreamedOutputTracker
    {
        private readonly long _maximumBytes;
        private readonly int? _maximumCharacters;
        private long _bytes;
        private long _characters;

        /// <summary>Initializes a new instance of the <see cref="StreamedOutputTracker"/> class.</summary>
        public StreamedOutputTracker(long maximumBytes, int? maximumCharacters)
        {
            _maximumBytes = maximumBytes;
            _maximumCharacters = maximumCharacters;
        }

        /// <summary>Accounts for one delta before forwarding or retaining it.</summary>
        public void Add(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            _bytes = checked(_bytes + Encoding.UTF8.GetByteCount(value));
            _characters = checked(_characters + value.Length);
            if ((_maximumBytes > 0 && _bytes > _maximumBytes)
                || (_maximumCharacters is > 0 && _characters > _maximumCharacters.Value))
            {
                throw new MalformedModelOutputException(
                    "The provider exceeded the configured maximum streamed output size.");
            }
        }
    }

    private sealed class ToolCallAccumulator
    {
        private readonly StringBuilder _arguments = new();
        private readonly StringBuilder _id = new();
        private readonly StringBuilder _name = new();

        public string Arguments => _arguments.ToString();

        public string Id => _id.ToString();

        public string Name => _name.ToString();

        public void AppendArguments(
            string? value,
            StreamedOutputTracker tracker)
        {
            Append(_arguments, value, tracker);
        }

        public void AppendId(
            string? value,
            StreamedOutputTracker tracker)
        {
            Append(_id, value, tracker);
        }

        public void AppendName(
            string? value,
            StreamedOutputTracker tracker)
        {
            Append(_name, value, tracker);
        }

        private static void Append(
            StringBuilder builder,
            string? value,
            StreamedOutputTracker tracker)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            tracker.Add(value);
            builder.Append(value);
        }
    }

    private sealed record OpenAiChatRequest
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ReasoningCompatibility { get; init; }

        [JsonPropertyName("model")]
        public required string Model { get; init; }

        [JsonPropertyName("prompt_cache_key")]
        public string? PromptCacheKey { get; init; }

        [JsonPropertyName("messages")]
        public IReadOnlyList<OpenAiMessage> Messages { get; init; } = [];

        [JsonPropertyName("stream")]
        public bool Stream { get; init; }

        [JsonPropertyName("stream_options")]
        public OpenAiStreamOptions? StreamOptions { get; init; }

        [JsonPropertyName("max_completion_tokens")]
        public int MaximumOutputTokens { get; init; }

        [JsonPropertyName("temperature")]
        public decimal? Temperature { get; init; }

        [JsonPropertyName("seed")]
        public int Seed { get; init; }

        [JsonPropertyName("response_format")]
        public OpenAiResponseFormat? ResponseFormat { get; init; }

        [JsonPropertyName("reasoning_effort")]
        public string? ReasoningEffort { get; init; }

        [JsonPropertyName("tools")]
        public IReadOnlyList<OpenAiTool>? Tools { get; init; }

        [JsonPropertyName("tool_choice")]
        public string? ToolChoice { get; init; }

        [JsonPropertyName("parallel_tool_calls")]
        public bool? ParallelToolCalls { get; init; }
    }

    private sealed record OpenAiTool
    {
        [JsonPropertyName("type")]
        public string Type { get; init; } = "function";

        [JsonPropertyName("function")]
        public required OpenAiFunction Function { get; init; }
    }

    private sealed record OpenAiFunction
    {
        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("description")]
        public required string Description { get; init; }

        [JsonPropertyName("parameters")]
        public required JsonElement Parameters { get; init; }

        [JsonPropertyName("strict")]
        public bool? Strict { get; init; }
    }

    private sealed record OpenAiResponseFormat
    {
        [JsonPropertyName("type")]
        public required string Type { get; init; }
    }

    private sealed record OpenAiMessage
    {
        [JsonPropertyName("reasoning_details")]
        public JsonElement? ReasoningDetails { get; init; }

        [JsonPropertyName("reasoning")]
        public string? Reasoning { get; init; }

        [JsonPropertyName("reasoning_content")]
        public string? ReasoningContent { get; init; }

        [JsonPropertyName("role")]
        public required string Role { get; init; }

        [JsonPropertyName("content")]
        public object? Content { get; init; }

        [JsonPropertyName("tool_calls")]
        public IReadOnlyList<OpenAiMessageToolCall>? ToolCalls { get; init; }

        [JsonPropertyName("tool_call_id")]
        public string? ToolCallId { get; init; }
    }

    private sealed record OpenAiMessageToolCall
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("type")]
        public string Type { get; init; } = "function";

        [JsonPropertyName("function")]
        public required OpenAiMessageFunctionCall Function { get; init; }
    }

    private sealed record OpenAiMessageFunctionCall
    {
        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("arguments")]
        public required string Arguments { get; init; }
    }

    private sealed record OpenAiStreamOptions
    {
        [JsonPropertyName("include_usage")]
        public bool IncludeUsage { get; init; }
    }

    private sealed record OpenAiStreamEnvelope
    {
        [JsonPropertyName("id")]
        public JsonElement Id { get; init; }

        [JsonPropertyName("request_id")]
        public JsonElement RequestId { get; init; }

        [JsonPropertyName("model")]
        public string? Model { get; init; }

        [JsonPropertyName("provider")]
        public string? Provider { get; init; }

        [JsonPropertyName("error")]
        public JsonElement? Error { get; init; }

        [JsonPropertyName("choices")]
        public IReadOnlyList<OpenAiChoice> Choices { get; init; } = [];

        [JsonPropertyName("usage")]
        public OpenAiUsage? Usage { get; init; }
    }

    private sealed record OpenAiChoice
    {
        [JsonPropertyName("delta")]
        public OpenAiDelta Delta { get; init; } = new();

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; init; }
    }

    private sealed record OpenAiDelta
    {
        [JsonPropertyName("reasoning_details")]
        public JsonElement? ReasoningDetails { get; init; }

        [JsonPropertyName("content")]
        public string? Content { get; init; }

        [JsonPropertyName("reasoning")]
        public string? Reasoning { get; init; }

        [JsonPropertyName("reasoning_content")]
        public string? ReasoningContent { get; init; }

        [JsonPropertyName("reasoning_text")]
        public string? ReasoningText { get; init; }

        [JsonPropertyName("tool_calls")]
        public IReadOnlyList<OpenAiToolCallDelta> ToolCalls { get; init; } = [];
    }

    private sealed record OpenAiToolCallDelta
    {
        [JsonPropertyName("index")]
        public int Index { get; init; }

        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("function")]
        public OpenAiFunctionDelta? Function { get; init; }
    }

    private sealed record OpenAiFunctionDelta
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; init; }
    }

    private sealed record OpenAiUsage
    {
        [JsonPropertyName("cost")]
        public JsonElement? Cost { get; init; }

        [JsonPropertyName("prompt_tokens")]
        public long? PromptTokens { get; init; }

        [JsonPropertyName("completion_tokens")]
        public long? CompletionTokens { get; init; }

        [JsonPropertyName("prompt_tokens_details")]
        public OpenAiPromptTokenDetails? PromptTokenDetails { get; init; }

        [JsonPropertyName("completion_tokens_details")]
        public JsonElement CompletionTokenDetails { get; init; }

        [JsonPropertyName("cache_read_input_tokens")]
        public long? CacheReadInputTokens { get; init; }

        [JsonPropertyName("cache_creation_input_tokens")]
        public long? CacheCreationInputTokens { get; init; }
    }

    private sealed record OpenAiPromptTokenDetails
    {
        [JsonPropertyName("cache_write_tokens")]
        public long? CacheWriteTokens { get; init; }

        [JsonPropertyName("cached_tokens")]
        public long? CachedTokens { get; init; }

        [JsonPropertyName("created_cache_tokens")]
        public long? CreatedCacheTokens { get; init; }
    }
}
