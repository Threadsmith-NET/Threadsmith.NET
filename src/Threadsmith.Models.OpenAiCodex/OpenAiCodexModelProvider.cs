namespace Threadsmith.Models.OpenAiCodex;

using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Native authenticated Codex Responses streaming adapter.</summary>
internal sealed class OpenAiCodexModelProvider : IModelProvider
{
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly ModelProfile _profile;
    private readonly bool _requestPriorityTier;
    private readonly Func<string, CancellationToken, Task<string?>>? _refreshAccessTokenAsync;

    /// <summary>Initializes a new instance of the <see cref="OpenAiCodexModelProvider"/> class.</summary>
    public OpenAiCodexModelProvider(
        HttpClient httpClient,
        ModelProfile profile,
        string accessToken,
        Func<string, CancellationToken, Task<string?>>? refreshAccessTokenAsync,
        TimeProvider? timeProvider = null,
        bool requestPriorityTier = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        _httpClient = httpClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _profile = profile;
        _requestPriorityTier = requestPriorityTier;
        AccessToken = accessToken;
        _refreshAccessTokenAsync = refreshAccessTokenAsync;
    }

    private string AccessToken { get; }

    /// <inheritdoc />
    public IAsyncEnumerable<ModelChunk> StreamAsync(
        ModelStreamRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContainsSensitiveData
            && _profile.SensitiveDataPolicy != ModelSensitiveDataPolicy.Allowed)
        {
            throw new ModelProviderException(
                $"Model profile '{_profile.Name}' prohibits sensitive request content.");
        }

        // Validate the requested reserve against the separately enforced profile output maximum.
        var profileOutputLimit = _profile.MaximumOutputTokens;
        if (request.MaximumOutputTokens is { } maximumOutputTokens
            && (maximumOutputTokens <= 0 || maximumOutputTokens > profileOutputLimit))
        {
            throw new ModelProviderException(
                "The requested output ceiling must be between 1 and the resolved profile maximum of "
                + $"{profileOutputLimit} tokens.");
        }

        return ClassifyStreamFailureAsync(StreamCoreAsync(request, profileOutputLimit, cancellationToken), cancellationToken);
    }

    private static async IAsyncEnumerable<ModelChunk> ClassifyStreamFailureAsync(
        IAsyncEnumerable<ModelChunk> source,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Preserve caller cancellation while translating timeout and transient read failures.
        await using var enumerator = source.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ModelProviderTimeoutException("The Codex Responses stream timed out.", exception);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException
                && ModelTransportFailure.Inspect(exception) is { IsTransient: true } transport)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Never replay consumed output: callers may already have observed a tool or text chunk.
                throw new TransientModelException($"The Codex Responses connection ended before completion ({transport.Category}).", exception);
            }

            if (!hasNext)
            {
                yield break;
            }

            yield return enumerator.Current;
        }
    }

    private async IAsyncEnumerable<ModelChunk> StreamCoreAsync(
        ModelStreamRequest request,
        int profileOutputLimit,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        request = request with { ResolvedProfileId = request.ResolvedProfileId ?? _profile.Id };
        if (request.ResolvedProfileId != _profile.Id)
        {
            throw new ModelProviderException("Resolved model profile does not match the Codex adapter.");
        }

        var canonicalTools = ModelToolCanonicalizer.Canonicalize(request.Tools);

        // Codex cannot enforce a per-request token limit. Reserve input capacity here;
        // completed usage is checked against the separate profile maximum.
        var outputReserve = request.MaximumOutputTokens ?? _profile.EffectiveRequestOutputTokenReserve;
        ValidateCapacity(request, canonicalTools, outputReserve);
        request = await ModelImages.ResolveAsync(request, _profile, cancellationToken);
        var toolNameMap = ModelToolWireNameMap.Create(canonicalTools);
        using var deadline = new CancellationTokenSource(_profile.Timeout > TimeSpan.Zero ? _profile.Timeout : Timeout.InfiniteTimeSpan, _timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        var accessToken = AccessToken;
        var replayedAfterAuthenticationRejection = false;
        ModelUsage? interruptedUsage = null;

        // Share retry policy and total deadline while retaining interrupted-attempt usage.
        await foreach (var chunk in ModelStreamResilience.ExecuteAsync(
            (_, token) => ClassifyStreamFailureAsync(SendAttemptAsync(token), cancellationToken),
            _profile.RetryPolicy,
            _timeProvider,
            _profile.Timeout,
            timeout.Token,
            cancellationToken))
        {
            if (chunk.Usage is { } usage)
            {
                var combined = ModelStreamRetry.CombineUsage(interruptedUsage, usage);
                if (chunk.IsInterruptedUsage)
                {
                    interruptedUsage = combined;
                }

                yield return chunk with { Usage = combined };
            }
            else
            {
                yield return chunk;
            }
        }

        async IAsyncEnumerable<ModelChunk> SendAttemptAsync([EnumeratorCancellation] CancellationToken token)
        {
            // Authentication refresh remains one challenge replay, independent of transient retries.
            while (true)
            {
                ProviderResponseReplay.Validate(request, _profile, accessToken, "openai-codex-reasoning");
                using var message = CreateRequest(request, accessToken, canonicalTools, toolNameMap);
                token.ThrowIfCancellationRequested();
                var pendingResponse = _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
                request.SubmissionObserver?.Invoke();
                using var response = await pendingResponse.ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    await foreach (var chunk in ReadResponseAsync(response, request, accessToken, toolNameMap, profileOutputLimit, token))
                    {
                        yield return chunk;
                    }

                    yield break;
                }

                // Replay one conclusively rejected credential after refresh, never a consumed success.
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    && !replayedAfterAuthenticationRejection && _refreshAccessTokenAsync is not null)
                {
                    var refreshedToken = await _refreshAccessTokenAsync(accessToken, token).ConfigureAwait(false);
                    replayedAfterAuthenticationRejection = true;
                    if (!string.IsNullOrWhiteSpace(refreshedToken))
                    {
                        accessToken = refreshedToken;
                        continue;
                    }
                }

                throw await CreateFailureAsync(response, accessToken, token).ConfigureAwait(false);
            }
        }
    }

    private async IAsyncEnumerable<ModelChunk> ReadResponseAsync(
        HttpResponseMessage response,
        ModelStreamRequest request,
        string accessToken,
        ModelToolWireNameMap toolNameMap,
        int profileOutputLimit,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        await foreach (var chunk in ReadEventsAsync(
            reader,
            request,
            accessToken,
            toolNameMap,
            profileOutputLimit,
            _profile.MaximumStreamedBytes,
            _profile.MaximumToolCalls,
            cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    private HttpRequestMessage CreateRequest(
        ModelStreamRequest request,
        string accessToken,
        IReadOnlyList<ModelToolDefinition> canonicalTools,
        ModelToolWireNameMap toolNameMap)
    {
        // Build the native envelope with request-owned instructions, history, and private replay.
        var cacheAffinityKey = (request.CacheAffinityId ?? request.RunId.Value).ToString("D");
        JsonObject body = new()
        {
            ["model"] = _profile.ModelId,
            ["store"] = false,
            ["stream"] = true,
            ["prompt_cache_key"] = cacheAffinityKey,
            ["instructions"] = request.ProviderInstructions?.Content
                ?? throw new InvalidOperationException(
                    "Native Codex requests require request-owned provider instructions."),
            ["input"] = CreateInput(request, toolNameMap),
            ["include"] = new JsonArray("reasoning.encrypted_content"),
            ["reasoning"] = new JsonObject
            {
                ["effort"] = ToProviderReasoning(request.ReasoningLevel),
                ["summary"] = "auto",
            },
            ["text"] = new JsonObject { ["verbosity"] = "medium" },
        };

        // Apply trusted processing priority and the host's optional parallel-call policy.
        if (_requestPriorityTier)
        {
            body["service_tier"] = "priority";
        }

        if (request.AllowMultipleToolCalls is { } allowMultipleToolCalls)
        {
            body["parallel_tool_calls"] = allowMultipleToolCalls;
        }

        // Advertise canonical native functions with explicit strict-schema support.
        if (canonicalTools.Count > 0)
        {
            JsonArray tools = [];
            foreach (var tool in canonicalTools)
            {
                var strictSchema = tool.PreferStrictArguments
                    ? ModelToolStrictSchemaProjector.TryCreateStrictFunctionSchema(
                        tool.Name,
                        tool.ArgumentsJsonSchema)
                    : null;
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = toolNameMap.ToWireName(tool.Name),
                    ["description"] = tool.Description,
                    ["parameters"] = JsonNode.Parse(strictSchema ?? tool.ArgumentsJsonSchema),
                    ["strict"] = strictSchema is not null,
                });
            }

            body["tools"] = tools;
            body["tool_choice"] = "auto";
        }

        // Bind the serialized body to authenticated transport and account/session routing.
        HttpRequestMessage message = new(HttpMethod.Post, OpenAiCodexProviderRegistration.ResponsesEndpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        message.Headers.TryAddWithoutValidation("originator", "threadsmith");
        message.Headers.TryAddWithoutValidation("OpenAI-Beta", "responses=experimental");
        message.Headers.TryAddWithoutValidation("session-id", cacheAffinityKey);
        message.Headers.TryAddWithoutValidation("x-client-request-id", Guid.NewGuid().ToString("D"));
        var accountId = OpenAiCodexTokenClaims.TryGetAccountId(accessToken);
        if (accountId is not null)
        {
            message.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);
        }

        return message;
    }

    private void ValidateCapacity(
        ModelStreamRequest request,
        IReadOnlyList<ModelToolDefinition> canonicalTools,
        int outputReserveTokens)
    {
        // Require complete request-owned instructions and the supplied wire-capacity estimate.
        var providerInstructions = request.ProviderInstructions
            ?? throw new ModelProviderException(
                "Native Codex requests require request-owned provider instructions.");
        var suppliedEstimate = request.WireEstimate
            ?? throw new ModelProviderException(
                "Native Codex requests require a complete provider-wire capacity estimate.");
        var messages = request.Messages.Count == 0
            ?
            [
                new ModelMessage
                {
                    Role = ModelMessageRole.User,
                    SectionId = "legacy-input",
                    Content = [new ModelContentPart { Content = request.Input }],
                },
            ]
            : request.Messages;
        var stablePrefixMessageCount = request.Layout?.StablePrefixMessageCount ?? 0;
        if (stablePrefixMessageCount > messages.Count)
        {
            throw new ModelProviderException(
                "The Codex request layout exceeds the provider-visible message count.");
        }

        // Recompute visible message/tool capacity and include retained private replay allowances.
        var expectedEstimate = ModelWireEstimator.Estimate(
            messages,
            canonicalTools,
            request.ToolTransportMode,
            stablePrefixMessageCount,
            outputReserveTokens,
            providerInstructions);
        var replayEstimate = ProviderResponseReplay.IncludeAllowance(request, expectedEstimate);

        // Direct adapter callers may supply the neutral estimate; catalog callers supply prepared capacity.
        var suppliedInputTokens = request.Preparation is null ? expectedEstimate.WireInputTokens : replayEstimate.WireInputTokens;
        if (suppliedEstimate.LogicalTokens != expectedEstimate.LogicalTokens
            || suppliedEstimate.WireInputTokens != suppliedInputTokens
            || suppliedEstimate.StablePrefixTokens != expectedEstimate.StablePrefixTokens
            || suppliedEstimate.StablePrefixComponentCount != expectedEstimate.StablePrefixComponentCount
            || suppliedEstimate.NativeToolTokens != expectedEstimate.NativeToolTokens
            || suppliedEstimate.TextToolTokens != expectedEstimate.TextToolTokens
            || suppliedEstimate.FramingTokens != expectedEstimate.FramingTokens
            || suppliedEstimate.ProviderInstructionTokens != expectedEstimate.ProviderInstructionTokens
            || suppliedEstimate.OutputReserveTokens != expectedEstimate.OutputReserveTokens
            || suppliedEstimate.SectionTokens.Count != expectedEstimate.SectionTokens.Count
            || expectedEstimate.SectionTokens.Any(expected =>
                !suppliedEstimate.SectionTokens.TryGetValue(expected.Key, out var supplied)
                || supplied != expected.Value))
        {
            throw new ModelProviderException(
                "The Codex request provider-wire capacity estimate does not match its provider-visible content.");
        }

        // Enforce the context window only after all supplied estimate components agree.
        var requiredTokens = replayEstimate.TotalCapacityTokens;
        if (requiredTokens > _profile.ContextWindow)
        {
            throw new ModelProviderException(
                $"The complete Codex request requires {requiredTokens} tokens but profile "
                + $"'{_profile.Name}' permits {_profile.ContextWindow}.");
        }
    }

    private static JsonArray CreateInput(
        ModelStreamRequest request,
        ModelToolWireNameMap toolNameMap)
    {
        if (request.Messages.Count == 0)
        {
            return
            [
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "input_text", ["text"] = request.Input },
                    },
                },
            ];
        }

        // Index retained rounds for chronological replacement of assistant tool exchanges.
        JsonArray input = [];
        var replay = request.TransientState?.Responses.ToDictionary(item => item.Binding.ModelRound) ?? [];
        var usedReplay = new HashSet<int>();

        // Preserve original ordering and project each private assistant response exactly once.
        for (var messageIndex = 0; messageIndex < request.Messages.Count; messageIndex++)
        {
            var message = request.Messages[messageIndex];
            if (message.Role == ModelMessageRole.Assistant && message.ModelRound is { } round && replay.TryGetValue(round, out var envelope))
            {
                if (usedReplay.Add(round))
                {
                    foreach (var item in ProviderResponseReplay.Read(envelope, request, messageIndex).AsArray())
                    {
                        input.Add(item?.DeepClone());
                    }
                }

                continue;
            }

            // Project ordinary tool calls/results using canonical names and original wire correlation.
            var content = message.GetModelVisibleContent();
            if (message.Role == ModelMessageRole.Assistant
                && message.ToolCallId is not null
                && message.ToolName is not null)
            {
                input.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = message.ToolCallId,
                    ["name"] = toolNameMap.ToWireName(message.ToolName),
                    ["arguments"] = content,
                });
                continue;
            }

            if (message.Role == ModelMessageRole.Tool && message.ToolCallId is not null)
            {
                input.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = message.ModelRound is { } resultRound && replay.ContainsKey(resultRound)
                        ? request.TransientState?.GetWireToolCallId(resultRound, message.ToolCallId) : message.ToolCallId,
                    ["output"] = message.Content.Any(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)
                        ? CreateContent(request, message, "input_text") : JsonValue.Create(content),
                });
                continue;
            }

            // Map remaining history roles and image/text content to Responses messages.
            var role = message.Role switch
            {
                ModelMessageRole.System => "system",
                ModelMessageRole.Developer => "developer",
                ModelMessageRole.HostContext => "developer",
                ModelMessageRole.User => "user",
                ModelMessageRole.Assistant => "assistant",
                _ => throw new InvalidOperationException(
                    $"Structured model message '{message.SectionId}' has invalid tool correlation."),
            };
            var contentType = message.Role == ModelMessageRole.Assistant
                ? "output_text"
                : "input_text";
            input.Add(new JsonObject
            {
                ["role"] = role,
                ["content"] = message.Content.Any(part => part.IsModelVisible && part.Kind == ModelContentPartKind.Image)
                    ? CreateContent(request, message, contentType)
                    : new JsonArray { new JsonObject { ["type"] = contentType, ["text"] = content } },
            });
        }

        if (usedReplay.Count != replay.Count)
        {
            throw new ModelProviderException("Private response has no chronological history position.");
        }

        return input;
    }

    private static JsonArray CreateContent(ModelStreamRequest request, ModelMessage message, string textType)
    {
        return new JsonArray(message.Content.Where(part => part.IsModelVisible).Select(part => (JsonNode)(part.Image is { } image && part.Kind == ModelContentPartKind.Image
            ? new JsonObject { ["type"] = "input_image", ["image_url"] = $"data:{image.MediaType};base64,{ModelImages.GetBase64(request, image)}", ["detail"] = "high" }
            : new JsonObject { ["type"] = textType, ["text"] = part.Content })).ToArray());
    }

    private async IAsyncEnumerable<ModelChunk> ReadEventsAsync(
        StreamReader reader,
        ModelStreamRequest request,
        string accessToken,
        ModelToolWireNameMap toolNameMap,
        int maximumOutputTokens,
        long maximumStreamedBytes,
        int maximumToolCalls,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const string unconfirmedToolsMessage = "The Codex Responses stream ended with an unconfirmed tool batch. No actions were dispatched.";

        // Track bounded completed items and whether interruption could leave tools unconfirmed.
        var completedItems = new SortedDictionary<int, JsonElement>();
        var sawText = false;
        var sawOtherOutput = false;
        long retainedItemBytes = 0;
        long streamedOutputBytes = 0;

        // Read SSE payloads without treating an unconfirmed end of stream as completion.
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (request.StopOnUnconfirmedToolStream && sawOtherOutput
                && !cancellationToken.IsCancellationRequested && exception is IOException or HttpRequestException or OperationCanceledException)
            {
                throw new ModelProviderException(unconfirmedToolsMessage, exception);
            }

            if (line is null)
            {
                RejectUnconfirmedTools();
                throw new TransientModelException("The Codex Responses connection ended without a completed response.");
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var payload = line.AsSpan(5).TrimStart().ToString();
            if (payload.Length == 0 || string.Equals(payload, "[DONE]", StringComparison.Ordinal))
            {
                continue;
            }

            // Classify visible deltas, completed items, and terminal provider outcomes.
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var type = GetString(root, "type");
            if (type is "response.output_item.added" or "response.output_item.done"
                && root.TryGetProperty("item", out var streamedItem))
            {
                sawOtherOutput |= GetString(streamedItem, "type") is not ("message" or "reasoning");
            }

            sawOtherOutput |= type?.Contains("_call", StringComparison.Ordinal) == true;
            switch (type)
            {
                case "response.output_text.delta":
                    if (GetString(root, "delta") is { Length: > 0 } text)
                    {
                        sawText = true;
                        AddStreamedOutput(text);
                        yield return new ModelChunk { Text = text };
                    }

                    break;
                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                    if (GetString(root, "delta") is { Length: > 0 } reasoning)
                    {
                        AddStreamedOutput(reasoning);
                        yield return new ModelChunk { Reasoning = reasoning };
                    }

                    break;
                case "response.output_item.done":
                    if (root.TryGetProperty("item", out var item))
                    {
                        var index = root.TryGetProperty("output_index", out var outputIndex) ? outputIndex.GetInt32() : completedItems.Count;
                        if (index < 0 || (completedItems.TryGetValue(index, out var existing) && !JsonElement.DeepEquals(existing, item)))
                        {
                            throw new MalformedModelOutputException("Conflicting completed Codex output items.");
                        }

                        if (!completedItems.ContainsKey(index))
                        {
                            RetainItem(item);
                            completedItems.Add(index, item.Clone());
                        }
                    }

                    break;
                case "response.completed":
                    var usage = TryReadUsage(root);
                    if (usage is not null)
                    {
                        // Completed requests consume tokens even when their output is rejected.
                        yield return new ModelChunk { Usage = usage };
                        EnforceProfileOutputLimit(usage);
                    }

                    // Completed response output is authoritative when supplied; added/delta events
                    // are not substitutes for the endpoint's final opaque reasoning items.
                    if (root.TryGetProperty("response", out var finalResponse)
                        && finalResponse.TryGetProperty("output", out var finalOutput) && finalOutput.ValueKind == JsonValueKind.Array)
                    {
                        completedItems.Clear();
                        retainedItemBytes = 0;
                        foreach (var outputItem in finalOutput.EnumerateArray())
                        {
                            RetainItem(outputItem);
                            completedItems.Add(completedItems.Count, outputItem.Clone());
                        }
                    }

                    // Bound the terminal tool batch and account for retained arguments/private reasoning.
                    var calls = completedItems.Values.Where(value => GetString(value, "type") == "function_call").ToArray();
                    if (maximumToolCalls > 0 && calls.Length > maximumToolCalls)
                    {
                        throw new ModelProviderException("The Codex response exceeded the configured tool-call limit.");
                    }

                    foreach (var call in calls)
                    {
                        AddStreamedOutput(GetString(call, "name"));
                        AddStreamedOutput(GetString(call, "arguments"));
                    }

                    foreach (var reasoningItem in completedItems.Values.Where(value => GetString(value, "type") == "reasoning"))
                    {
                        AddStreamedOutput(GetString(reasoningItem, "encrypted_content"));
                    }

                    // Validate every invocation before offering any correlated replay or executable output.
                    var pendingToolCalls = calls.Select(call => new PendingCodexToolCall(GetString(call, "name"), GetString(call, "arguments"))).ToArray();
                    var toolOutputs = CreateCodexToolOutputs(pendingToolCalls, toolNameMap);
                    if (toolOutputs.Count > 0 && completedItems.Values.Any(value => GetString(value, "type") == "reasoning"))
                    {
                        var responseItems = new JsonArray([.. completedItems.Values.Select(value => JsonNode.Parse(value.GetRawText()))]);
                        var callIds = calls.Select(call => GetString(call, "call_id") ?? string.Empty).ToArray();
                        var replay = ProviderResponseReplay.Create(request, _profile, accessToken, "openai-codex-reasoning", responseItems, callIds, usage?.OutputTokens ?? 0);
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

                    // Release the validated tools in order, followed by the terminal finish reason.
                    foreach (var output in toolOutputs)
                    {
                        yield return new ModelChunk { Output = output };
                    }

                    yield return new ModelChunk
                    {
                        FinishReason = toolOutputs.Count > 0 ? ModelFinishReason.ToolCalls : ModelFinishReason.Stop,
                    };
                    yield break;
                case "response.failed":
                case "response.incomplete":
                case "error":
                    {
                        // Preserve failed-attempt usage before classifying truncation or retryable errors.
                        var errorRoot = root.TryGetProperty("response", out var failedResponse) && failedResponse.ValueKind == JsonValueKind.Object ? failedResponse : root;
                        var failedUsage = TryReadFailedUsage(root);
                        if (failedUsage is not null)
                        {
                            yield return new ModelChunk { Usage = failedUsage, IsInterruptedUsage = true };
                        }

                        if (errorRoot.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                        {
                            sawOtherOutput |= output.EnumerateArray().Any(item => GetString(item, "type") is not ("message" or "reasoning"));
                        }

                        RejectUnconfirmedTools();
                        if (type == "response.incomplete" && sawText && !sawOtherOutput
                            && errorRoot.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object
                            && GetString(details, "reason") == "max_output_tokens"
                            && (output.ValueKind is JsonValueKind.Undefined or JsonValueKind.Array))
                        {
                            EnforceProfileOutputLimit(failedUsage);
                            throw new ModelProviderException("Codex reached the text output limit.") { IsTextOutputLimit = true };
                        }

                        var rateLimited = ModelStreamRetry.IsRateLimitError(errorRoot);
                        var overloaded = ModelStreamRetry.IsOverloadError(errorRoot);
                        if (rateLimited || overloaded)
                        {
                            throw new TransientModelException(ProviderErrorDetails.PreferMessage(ProviderErrorDetails.Format(errorRoot, accessToken), "The Codex Responses stream reported temporary provider unavailability."))
                            { IsRateLimit = rateLimited, IsOverloaded = overloaded };
                        }

                        throw new ModelProviderException(ProviderErrorDetails.PreferMessage(ProviderErrorDetails.Format(errorRoot, accessToken), "The Codex Responses stream reported a provider error."));
                    }
            }
        }

        void EnforceProfileOutputLimit(ModelUsage? usage)
        {
            if (usage?.OutputTokens > maximumOutputTokens)
            {
                throw new ModelProviderException("The Codex response usage exceeded the configured profile output-token maximum.");
            }
        }

        void RejectUnconfirmedTools()
        {
            if (request.StopOnUnconfirmedToolStream && sawOtherOutput)
            {
                throw new ModelProviderException(unconfirmedToolsMessage);
            }
        }

        void RetainItem(JsonElement item)
        {
            retainedItemBytes = checked(retainedItemBytes + Encoding.UTF8.GetByteCount(item.GetRawText()));
            if (retainedItemBytes > ModelProfile.DefaultMaximumStreamedBytes)
            {
                throw new ModelProviderException("The Codex response exceeded the private item retention limit.");
            }
        }

        void AddStreamedOutput(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            streamedOutputBytes = checked(streamedOutputBytes + Encoding.UTF8.GetByteCount(value));
            if (maximumStreamedBytes > 0 && streamedOutputBytes > maximumStreamedBytes)
            {
                throw new ModelProviderException(
                    $"The Codex response exceeded the configured stream limit of {maximumStreamedBytes} bytes.");
            }
        }
    }

    private static IReadOnlyList<ToolRequestModelOutput> CreateCodexToolOutputs(
        IReadOnlyList<PendingCodexToolCall> pendingToolCalls,
        ModelToolWireNameMap toolNameMap)
    {
        if (pendingToolCalls.Count == 0)
        {
            return [];
        }

        // Canonicalize and validate the entire batch before returning any tool outputs.
        var outputs = new ToolRequestModelOutput[pendingToolCalls.Count];
        for (var index = 0; index < pendingToolCalls.Count; index++)
        {
            var pending = pendingToolCalls[index];
            var output = new ToolRequestModelOutput(
                toolNameMap.ToCanonicalName(pending.Name ?? string.Empty),
                pending.Arguments ?? string.Empty);
            ModelOutputValidator.ValidateInvocation(
                output,
                providerFamily: "openai-codex",
                toolOrdinal: index,
                toolCallCount: pendingToolCalls.Count);
            outputs[index] = output;
        }

        return outputs;
    }

    private static ModelUsage? TryReadFailedUsage(JsonElement root)
    {
        if (!root.TryGetProperty("response", out var response)
            || response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("usage", out var usage)
            || usage.ValueKind != JsonValueKind.Object
            || GetNullableInt64(usage, "input_tokens") is not >= 0
            || GetNullableInt64(usage, "output_tokens") is not >= 0)
        {
            return null;
        }

        try
        {
            return TryReadUsage(root);
        }
        catch (ModelProviderException)
        {
            // Failed-attempt accounting is best-effort; the terminal provider error owns classification and reporting.
            return null;
        }
    }

    private static ModelUsage? TryReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("response", out var response)
            || !response.TryGetProperty("usage", out var usage))
        {
            return null;
        }

        // Read reported totals and optional cache counters without inventing absent measurements.
        var input = GetInt64(usage, "input_tokens");
        var output = GetInt64(usage, "output_tokens");
        long? cachedInput = null;
        if (usage.TryGetProperty("input_tokens_details", out var details))
        {
            cachedInput = GetNullableInt64(details, "cached_tokens");
        }

        if (cachedInput is < 0)
        {
            throw new ModelProviderException("The Codex stream returned negative cache token usage.");
        }

        // Preserve cache provenance and the reasoning subset included in total output tokens.
        var cache = cachedInput is null
            ? null
            : new ModelCacheUsage
            {
                Availability = CacheUsageAvailability.Reported,
                CacheReadTokens = cachedInput,
                ReadInputSemantics = CacheReadInputSemantics.IncludedInInput,
                Provenance = "openai-codex:input_tokens_details",
            };
        usage.TryGetProperty("output_tokens_details", out var outputDetails);
        return new ModelUsage(input, output, Cache: cache)
        {
            ReasoningTokens = ReasoningTokenUsage.Read(outputDetails, "reasoning_tokens", output),
        };
    }

    private async Task<Exception> CreateFailureAsync(
        HttpResponseMessage response,
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        var statusCode = response.StatusCode;
        var details = await ProviderErrorDetails.ReadAsync(response, accessToken, cancellationToken, _timeProvider).ConfigureAwait(false);

        // Retry eligibility comes from headers; an optional error body may never finish arriving.
        if (statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout || (int)statusCode == 529)
        {
            return new TransientModelException(ProviderErrorDetails.PreferMessage(details, $"Codex returned transient HTTP {(int)statusCode}."))
            {
                IsRateLimit = statusCode == HttpStatusCode.TooManyRequests,
                IsOverloaded = statusCode == HttpStatusCode.ServiceUnavailable || (int)statusCode == 529,
                RetryAfter = ModelStreamRetry.ReadRetryAfter(response.Headers, DateTimeOffset.UtcNow),
            };
        }

        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new ModelProviderException(ProviderErrorDetails.PreferMessage(details, $"Codex authentication is missing, expired, or unauthorized. HTTP {(int)statusCode}.")),
            _ => new ModelProviderException(ProviderErrorDetails.PreferMessage(details, $"Codex rejected the request with HTTP {(int)statusCode}.")),
        };
    }

    private static string ToProviderReasoning(ReasoningLevel level)
    {
        return level.Value;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long GetInt64(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.TryGetInt64(out var result) ? result : 0;
    }

    private static long? GetNullableInt64(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var result)
                ? result : null;
    }

    private sealed record PendingCodexToolCall(string? Name, string? Arguments);
}
