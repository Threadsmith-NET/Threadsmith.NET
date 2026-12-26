namespace Threadsmith.Models;

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Threadsmith.Core;

/// <summary>Closed provider-neutral roles used by structured model requests.</summary>
public enum ModelMessageRole
{
    /// <summary>Stable host policy.</summary>
    System,

    /// <summary>Host-authored repository and phase instructions.</summary>
    Developer,

    /// <summary>Untrusted user or repository content.</summary>
    User,

    /// <summary>Visible assistant content or a normalized tool call.</summary>
    Assistant,

    /// <summary>Normalized result correlated to an assistant tool call.</summary>
    Tool,

    /// <summary>Request-local host state and reference material, kept in chronological position after reusable history.</summary>
    HostContext,
}

/// <summary>Closed content-part kinds supported by provider-neutral requests.</summary>
public enum ModelContentPartKind
{
    /// <summary>Plain UTF-8 text.</summary>
    Text,

    /// <summary>Host-normalized JSON payload.</summary>
    Json,

    /// <summary>Validated raster image referenced through the host artifact store.</summary>
    Image,
}

/// <summary>One immutable provider-neutral message content part.</summary>
public sealed record ModelContentPart
{
    /// <summary>Part kind.</summary>
    public ModelContentPartKind Kind { get; init; } = ModelContentPartKind.Text;

    /// <summary>Sanitized content.</summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>Image metadata; encoded bytes never live in message text.</summary>
    public ImageArtifact? Image { get; init; }

    /// <summary>Whether the part is sent to the model provider.</summary>
    public bool IsModelVisible { get; init; } = true;
}

/// <summary>One immutable chronological provider-neutral model message.</summary>
public sealed record ModelMessage
{
    /// <summary>Trusted original receipt association; never inferred from model-facing text.</summary>
    [JsonIgnore]
    public ConversationReceiptProvenance? Receipt { get; init; }

    /// <summary>Exact archived body identity; any subsequent text reduction revokes its receipt grants.</summary>
    [JsonIgnore]
    public string? ReceiptContentHash { get; init; }

    /// <summary>Host-only source ranges in the final visible text, excluded from serialization and request identity.</summary>
    [JsonIgnore]
    public IReadOnlyList<ModelContextSource> Sources { get; init; } = [];

    /// <summary>Message role.</summary>
    public ModelMessageRole Role { get; init; }

    /// <summary>Stable host section identity used for cache diagnostics.</summary>
    public required string SectionId { get; init; }

    /// <summary>Ordered content parts.</summary>
    public IReadOnlyList<ModelContentPart> Content { get; init; } = [];

    /// <summary>Optional host-generated tool-call identity.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Optional stable tool name for assistant calls and tool results.</summary>
    public string? ToolName { get; init; }

    /// <summary>Transient assistant response grouping used for exact protocol replay.</summary>
    [JsonIgnore]
    public int? ModelRound { get; init; }

    /// <summary>Whether a correlated tool result reports a failure or denial.</summary>
    public bool? IsError { get; init; }

    /// <summary>Returns the provider-visible content text in part order.</summary>
    public string GetModelVisibleContent()
    {
        return string.Concat(Content.Where(static part => part.IsModelVisible).Select(static part => part.Content));
    }

    /// <summary>Returns the provider-visible content character count.</summary>
    public int GetModelVisibleContentLength()
    {
        return Content.Where(static part => part.IsModelVisible).Sum(static part => part.Content.Length);
    }
}

/// <summary>How tool schemas are transported to an adapter.</summary>
public enum ToolTransportMode
{
    /// <summary>Use the provider's native function/tool mechanism.</summary>
    Native,

    /// <summary>Render one deterministic textual inventory for a legacy adapter.</summary>
    Text,
}

/// <summary>Closed volatility classes for model-visible request segments.</summary>
public enum ContextVolatilityClass
{
    /// <summary>Process-stable host policy.</summary>
    Process,

    /// <summary>Repository-stable instruction content.</summary>
    Repository,

    /// <summary>Session-stable governed memory.</summary>
    Session,

    /// <summary>Phase-stable contract and tool policy.</summary>
    Phase,

    /// <summary>Complete chronological turn content.</summary>
    Turn,

    /// <summary>Request-local evidence or tool results.</summary>
    Request,
}

/// <summary>One canonical model-visible segment and its stable identity.</summary>
public sealed record CanonicalContextSegment(
    string Id,
    ContextVolatilityClass Volatility,
    string Digest,
    int EstimatedTokens);

/// <summary>Versioned request layout and cache-family identity.</summary>
public sealed record ModelRequestLayout
{
    /// <summary>Current structured request layout version.</summary>
    public const int CurrentVersion = 2;

    /// <summary>Layout version.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Stable cache family for deliberate phase or generation transitions.</summary>
    public required string CacheFamily { get; init; }

    /// <summary>Digest of the stable prefix before request-local content.</summary>
    public required string StablePrefixDigest { get; init; }

    /// <summary>Number of messages in the stable prefix.</summary>
    public int StablePrefixMessageCount { get; init; }

    /// <summary>Canonical segments in wire order.</summary>
    public IReadOnlyList<CanonicalContextSegment> Segments { get; init; } = [];
}

/// <summary>Provider-neutral exact wire-capacity estimate.</summary>
public sealed record ModelWireEstimate
{
    /// <summary>Complete additive size-only attribution in this estimator's units.</summary>
    [JsonIgnore]
    public IReadOnlyList<ContextUsageComponent> Components { get; init; } = [];

    /// <summary>Human-readable capacity estimation basis.</summary>
    [JsonIgnore]
    public string EstimationBasis { get; init; } = "Four characters per estimated token, rounded per message field, plus framing. Contributions follow model-context order, independent of request-object property serialization.";

    /// <summary>Logical unique content tokens.</summary>
    public int LogicalTokens { get; init; }

    /// <summary>Estimated serialized provider-wire input tokens.</summary>
    public int WireInputTokens { get; init; }

    /// <summary>Estimated stable-prefix wire tokens.</summary>
    public int StablePrefixTokens { get; init; }

    /// <summary>Number of leading attribution components in the host-stable prefix.</summary>
    [JsonIgnore]
    public int StablePrefixComponentCount { get; init; }

    /// <summary>Estimated native tool-schema tokens.</summary>
    public int NativeToolTokens { get; init; }

    /// <summary>Estimated textual tool-schema tokens.</summary>
    public int TextToolTokens { get; init; }

    /// <summary>Estimated provider framing tokens.</summary>
    public int FramingTokens { get; init; }

    /// <summary>Estimated exact request-owned provider-instruction tokens.</summary>
    public int ProviderInstructionTokens { get; init; }

    /// <summary>Host-reserved output/reasoning tokens.</summary>
    public int OutputReserveTokens { get; init; }

    /// <summary>Per-section estimated wire tokens.</summary>
    public IReadOnlyDictionary<string, int> SectionTokens { get; init; }
        = new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal));

    /// <summary>Overflow-safe total capacity consumed by input plus reserve.</summary>
    public long TotalCapacityTokens => (long)WireInputTokens + OutputReserveTokens;
}

/// <summary>Builds conservative host admission estimates from prepared model requests.</summary>
public static class ModelRequestAdmissionEstimator
{
    /// <summary>Combines nonnegative input and output usage without numeric wraparound.</summary>
    public static long SaturatingTokenTotal(long inputTokens, long outputTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);
        return SaturatingAdd(inputTokens, outputTokens);
    }

    /// <summary>Estimates one prepared request using its enforced output ceiling.</summary>
    public static ModelRequestAdmissionEstimate Estimate(ModelStreamRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Resolve complete wire input and the enforced output ceiling.
        var wireEstimate = request.WireEstimate ?? EstimateWire(request);
        var outputTokens = request.AdmissionOutputTokenCeiling
            ?? request.MaximumOutputTokens
            ?? wireEstimate.OutputReserveTokens;

        // Restrict output admission to the remaining model context capacity.
        if (request.AdmissionContextWindowTokens is { } contextWindowTokens)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextWindowTokens);
            outputTokens = Math.Min(
                outputTokens,
                Math.Max(0, contextWindowTokens - wireEstimate.WireInputTokens));
        }

        return Estimate(
            wireEstimate,
            outputTokens,
            request.AdmissionCost,
            request.AdmissionWallClock);
    }

    /// <summary>Estimates one request from its complete wire input, output ceiling, and reviewed pricing.</summary>
    public static ModelRequestAdmissionEstimate Estimate(
        ModelWireEstimate wireEstimate,
        int outputTokens,
        ModelCostMetadata? pricing,
        TimeSpan? wallClock = null)
    {
        ArgumentNullException.ThrowIfNull(wireEstimate);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);

        // Keep cost absent unless reviewed pricing can supply it.
        decimal? cost = null;

        // Calculate charges only from available pricing metadata.
        if (pricing is { PricesAvailable: true })
        {
            // Calculate the complete admission charge without losing overflow safety.
            try
            {
                cost = pricing.CalculateAdmission(wireEstimate.WireInputTokens, outputTokens);
            }

            // Preserve unknown cost when provider pricing cannot be applied.
            catch (ModelProviderException)
            {
                cost = null;
            }

            // Saturate an excessive known charge instead of wrapping it.
            catch (OverflowException)
            {
                cost = decimal.MaxValue;
            }
        }

        return new ModelRequestAdmissionEstimate(
            wireEstimate.WireInputTokens,
            outputTokens,
            1,
            cost,
            wallClock,
            CostIsComplete: cost is not null,
            WallClockIsComplete: wallClock is not null);
    }

    /// <summary>Combines two sequential requests without inventing unknown dimensions.</summary>
    public static ModelRequestAdmissionEstimate Combine(
        ModelRequestAdmissionEstimate first,
        ModelRequestAdmissionEstimate second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        // Add known request dimensions without numeric wraparound.
        var inputTokens = SaturatingAdd(first.InputTokens, second.InputTokens);
        var outputTokens = SaturatingAdd(first.OutputTokens, second.OutputTokens);
        var calls = SaturatingAdd(first.Calls, second.Calls);

        // Retain known cost and duration lower bounds without inventing missing values.
        decimal? cost = first.Cost is not null || second.Cost is not null
            ? SaturatingAdd(first.Cost ?? 0, second.Cost ?? 0)
            : null;
        TimeSpan? wallClock = first.WallClock is not null || second.WallClock is not null
            ? TimeSpan.FromTicks(SaturatingAdd(
                first.WallClock?.Ticks ?? 0,
                second.WallClock?.Ticks ?? 0))
            : null;

        // Mark a dimension complete only when both sequential requests establish it.
        return new ModelRequestAdmissionEstimate(
            inputTokens,
            outputTokens,
            calls,
            cost,
            wallClock,
            first.CostIsComplete && second.CostIsComplete,
            first.WallClockIsComplete && second.WallClockIsComplete);
    }

    /// <summary>Maps known dimensions to the existing execution-budget contract.</summary>
    public static BudgetDimensions ToBudgetDimensions(ModelRequestAdmissionEstimate estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        ArgumentOutOfRangeException.ThrowIfNegative(estimate.InputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(estimate.OutputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(estimate.Calls);
        ArgumentOutOfRangeException.ThrowIfNegative(estimate.Cost ?? 0);

        // Reject negative durations before mapping to execution-budget units.
        if (estimate.WallClock is { } wallClock && wallClock < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(estimate), "Wall-clock admission cannot be negative.");
        }

        return new BudgetDimensions(
            SaturatingTokenTotal(estimate.InputTokens, estimate.OutputTokens),
            estimate.Calls,
            estimate.WallClock ?? TimeSpan.Zero,
            estimate.Cost ?? 0);
    }

    private static long SaturatingAdd(long first, long second)
    {
        // Saturate the token total at the largest supported value.
        return first > long.MaxValue - second ? long.MaxValue : first + second;
    }

    private static int SaturatingAdd(int first, int second)
    {
        // Saturate the call total at the largest supported value.
        return first > int.MaxValue - second ? int.MaxValue : first + second;
    }

    private static decimal SaturatingAdd(decimal first, decimal second)
    {
        // Saturate the known charge at the largest supported value.
        return first > decimal.MaxValue - second ? decimal.MaxValue : first + second;
    }

    private static ModelWireEstimate EstimateWire(ModelStreamRequest request)
    {
        // Use structured messages or the legacy user-input envelope.
        var messages = request.Messages.Count > 0
            ? request.Messages
            :
            [
                new ModelMessage
                {
                    Role = ModelMessageRole.User,
                    SectionId = "current-user",
                    Content = [new ModelContentPart { Content = request.Input }],
                },
            ];

        // Bound the stable prefix to the messages actually estimated.
        var stablePrefixMessageCount = Math.Min(
            request.Layout?.StablePrefixMessageCount ?? 0,
            messages.Count);
        return ModelWireEstimator.Estimate(
            messages,
            request.Tools,
            request.ToolTransportMode,
            stablePrefixMessageCount,
            request.MaximumOutputTokens ?? 0,
            request.ProviderInstructions);
    }
}

/// <summary>Immutable wire-token estimate for one canonical tool inventory.</summary>
public readonly record struct ModelWireToolEstimate
{
    /// <summary>Ordered individual definitions measured with the same inventory rounding.</summary>
    public IReadOnlyList<ContextUsageComponent>? Components { get; init; }

    /// <summary>Estimated native tool-schema tokens.</summary>
    public int NativeToolTokens { get; init; }

    /// <summary>Estimated textual tool-schema tokens.</summary>
    public int TextToolTokens { get; init; }
}

/// <summary>Whether and how a provider reports cache token counters.</summary>
public enum CacheUsageAvailability
{
    /// <summary>The provider did not supply cache counters.</summary>
    Unavailable,

    /// <summary>The provider supplied one or more cache counters.</summary>
    Reported,
}

/// <summary>Whether cache reads are already included in total input tokens.</summary>
public enum CacheReadInputSemantics
{
    /// <summary>The provider contract does not establish the relationship.</summary>
    Unknown,

    /// <summary>Cache-read tokens are included in input tokens.</summary>
    IncludedInInput,

    /// <summary>Cache-read tokens are additional to input tokens.</summary>
    AdditionalToInput,
}

/// <summary>Provider-neutral cache usage without invented absent values.</summary>
public sealed record ModelCacheUsage
{
    /// <summary>Counter availability.</summary>
    public CacheUsageAvailability Availability { get; init; }

    /// <summary>Provider-reported cache-write tokens, when available.</summary>
    public long? CacheWriteTokens { get; init; }

    /// <summary>Provider-reported cache-read tokens, when available.</summary>
    public long? CacheReadTokens { get; init; }

    /// <summary>Relationship between reads and total input.</summary>
    public CacheReadInputSemantics ReadInputSemantics { get; init; }

    /// <summary>Sanitized provider counter family.</summary>
    public string? Provenance { get; init; }
}

/// <summary>Provider cache and continuation optimization capabilities.</summary>
public sealed record ModelCacheCapabilities
{
    /// <summary>Whether the provider automatically caches exact prefixes.</summary>
    public bool AutomaticPrefixCaching { get; init; }

    /// <summary>Whether explicit host-planned cache breakpoints are supported.</summary>
    public bool ExplicitCacheControl { get; init; }

    /// <summary>Whether opaque provider continuation references are supported.</summary>
    public bool StatefulContinuation { get; init; }

    /// <summary>Whether cache-token counters may be reported.</summary>
    public bool ReportsCachedTokens { get; init; }

    /// <summary>Maximum explicit cache breakpoints.</summary>
    public int MaximumBreakpoints { get; init; }

    /// <summary>Minimum provider cacheable prefix.</summary>
    public int MinimumCacheablePrefixTokens { get; init; }
}

/// <summary>Closed classes of deterministic provider cache breakpoint.</summary>
public enum ModelCacheBreakpointClass
{
    /// <summary>After stable host policy.</summary>
    HostPolicy,

    /// <summary>After repository instructions.</summary>
    RepositoryInstructions,

    /// <summary>After canonical native tools.</summary>
    ToolInventory,

    /// <summary>After phase-stable policy.</summary>
    PhasePolicy,

    /// <summary>After the last cacheable request content block, including chronological conversation and tool results.</summary>
    RequestTail,

    /// <summary>After completed conversation history, before request-local state and memories.</summary>
    ConversationHistory,
}

/// <summary>One deterministic provider-neutral cache breakpoint.</summary>
public sealed record ModelCacheBreakpoint(ModelCacheBreakpointClass Class, int AfterMessageIndex);

/// <summary>Bounded deterministic cache breakpoint plan.</summary>
public sealed record ModelCachePlan(IReadOnlyList<ModelCacheBreakpoint> Breakpoints);

/// <summary>Reasons a frozen request prefix must be reassembled.</summary>
public enum ModelContinuationReassemblyReason
{
    /// <summary>No relevant generation changed, so appending is safe.</summary>
    None,

    /// <summary>The execution phase changed.</summary>
    PhaseChanged,

    /// <summary>Repository trust or policy changed.</summary>
    TrustOrPolicyChanged,

    /// <summary>The eligible tool inventory changed.</summary>
    ToolInventoryChanged,

    /// <summary>The repository instruction bundle changed.</summary>
    InstructionBundleChanged,

    /// <summary>Conversation compaction created a new generation.</summary>
    CompactionChanged,

    /// <summary>The selected model or request layout changed.</summary>
    ModelOrLayoutChanged,
}

/// <summary>Opaque-continuation binding fields that never contain the provider reference itself.</summary>
public sealed record ModelContinuationBinding
{
    /// <summary>Provider identifier.</summary>
    public required string ProviderId { get; init; }

    /// <summary>Selected profile identifier.</summary>
    public required ModelProfileId ProfileId { get; init; }

    /// <summary>Request or session generation that owns the continuation.</summary>
    public required string RequestGeneration { get; init; }

    /// <summary>Execution phase captured by the frozen request.</summary>
    public required RunPhase Phase { get; init; }

    /// <summary>Trust and policy generation captured by the frozen request.</summary>
    public required string TrustPolicyGeneration { get; init; }

    /// <summary>Structured request layout version.</summary>
    public int LayoutVersion { get; init; } = ModelRequestLayout.CurrentVersion;

    /// <summary>Instruction bundle digest.</summary>
    public required string InstructionBundleDigest { get; init; }

    /// <summary>Canonical tool inventory digest.</summary>
    public required string ToolInventoryDigest { get; init; }

    /// <summary>Compaction generation.</summary>
    public long? CompactionGeneration { get; init; }

    /// <summary>Canonical stateless request digest.</summary>
    public required string StatelessRequestDigest { get; init; }
}

/// <summary>Deterministically canonicalizes model tool inventories and JSON schemas.</summary>
public static class ModelToolCanonicalizer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    /// <summary>Returns a stable inventory ordered by group and tool id.</summary>
    public static IReadOnlyList<ModelToolDefinition> Canonicalize(
        IEnumerable<ModelToolDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        // Prepare an ordered inventory with unique case-insensitive tool identities.
        var canonical = new List<ModelToolDefinition>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Validate and canonicalize each definition in stable group and name order.
        foreach (var definition in definitions
            .OrderBy(item => ResolveGroup(item.Name), StringComparer.Ordinal)
            .ThenBy(item => item.Name, StringComparer.Ordinal))
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Description);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.ArgumentsJsonSchema);

            // Reject duplicate tool identities before publishing the inventory.
            if (!names.Add(definition.Name))
            {
                throw new InvalidOperationException($"Duplicate model tool id '{definition.Name}'.");
            }

            canonical.Add(definition with
            {
                ArgumentsJsonSchema = CanonicalizeSchema(definition.Name, definition.ArgumentsJsonSchema),
            });
        }

        return canonical;
    }

    /// <summary>Computes the exact canonical inventory digest.</summary>
    public static string ComputeDigest(IReadOnlyList<ModelToolDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var encoded = JsonSerializer.Serialize(definitions, JsonOptions);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(encoded)));
    }

    /// <summary>Renders a single deterministic textual fallback inventory.</summary>
    public static string RenderText(
        IReadOnlyList<ModelToolDefinition> definitions,
        IPromptLoader prompts)
    {
        return RenderText(definitions, prompts, out _);
    }

    /// <summary>Renders the same inventory while retaining source ranges for already-admitted tools.</summary>
    public static string RenderText(IReadOnlyList<ModelToolDefinition> definitions, IPromptLoader prompts, out IReadOnlyList<ModelContextSource> sources)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(prompts);

        // Render admitted tool definitions through the deployed text template.
        var parts = definitions.Select(definition =>
            prompts.Render(
                PromptFileNames.SystemToolInventoryTextFallback,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ToolId"] = System.Security.SecurityElement.Escape(definition.Name),
                    ["Description"] = System.Security.SecurityElement.Escape(definition.Description),
                    ["Schema"] = System.Security.SecurityElement.Escape(definition.ArgumentsJsonSchema),
                })).ToArray();

        // Map each rendered tool back to its exact range in the joined inventory.
        var position = 0;
        sources = Array.AsReadOnly(definitions.Select((definition, index) =>
        {
            var source = new ModelContextSource("Tools", definition.Name, position, parts[index].Length);
            position += parts[index].Length + 1;
            return source;
        }).ToArray());
        return string.Join('\n', parts);
    }

    private static string CanonicalizeSchema(string toolName, string schemaJson)
    {
        // Parse schemas without comments or trailing commas.
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(schemaJson, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
        }

        // Translate schema syntax errors at the tool-definition boundary.
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Tool '{toolName}' has an invalid JSON argument schema.", exception);
        }

        // Require an object schema before recursive canonicalization.
        if (node is not JsonObject schema)
        {
            throw new InvalidOperationException($"Tool '{toolName}' argument schema must be a JSON object.");
        }

        // Reject duplicate properties before canonical ordering can discard their distinction.
        using (var document = JsonDocument.Parse(schemaJson))
        {
            ValidateNoDuplicateProperties(toolName, document.RootElement, "$");
        }

        // Emit deterministic property ordering after duplicate checks succeed.
        var canonical = CanonicalizeNode(schema, propertyName: null);
        return canonical.ToJsonString(JsonOptions);
    }

    private static JsonNode CanonicalizeNode(JsonNode node, string? propertyName)
    {
        // Rebuild object properties in ordinal order.
        if (node is JsonObject jsonObject)
        {
            var result = new JsonObject();

            // Canonicalize each populated child while retaining null values.
            foreach ((var key, var value) in jsonObject.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                result.Add(key, value is null ? null : CanonicalizeNode(value, key));
            }

            return result;
        }

        // Preserve array order except for unordered required-property names.
        if (node is JsonArray jsonArray)
        {
            JsonNode?[] values = [.. jsonArray.Select(value => value?.DeepClone())];

            // Sort required-property names only when every member is a string.
            if (string.Equals(propertyName, "required", StringComparison.Ordinal)
                && values.All(value => value is JsonValue jsonValue
                    && jsonValue.TryGetValue<string>(out _)))
            {
                values = [.. values.OrderBy(value => value?.GetValue<string>(), StringComparer.Ordinal)];
            }

            var result = new JsonArray();

            // Canonicalize each array member without changing other array semantics.
            foreach (var value in values)
            {
                result.Add(value is null ? null : CanonicalizeNode(value, propertyName: null));
            }

            return result;
        }

        return node.DeepClone();
    }

    private static void ValidateNoDuplicateProperties(
        string toolName,
        JsonElement element,
        string path)
    {
        // Validate property identity at each object boundary.
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);

            // Track exact property names and inspect nested schema values.
            foreach (var property in element.EnumerateObject())
            {
                // Reject duplicates before ordering can hide them.
                if (!names.Add(property.Name))
                {
                    throw new InvalidOperationException(
                        $"Tool '{toolName}' schema contains duplicate property '{property.Name}' at '{path}'.");
                }

                ValidateNoDuplicateProperties(toolName, property.Value, $"{path}.{property.Name}");
            }
        }

        // Inspect all array members for nested duplicate properties.
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;

            // Retain the exact array position in error paths.
            foreach (var item in element.EnumerateArray())
            {
                ValidateNoDuplicateProperties(toolName, item, $"{path}[{index}]");
                index++;
            }
        }
    }

    private static string ResolveGroup(string toolName)
    {
        var separator = toolName.IndexOfAny([':', '.', '/']);

        // Use the explicit namespace prefix or the core tool group.
        return separator > 0 ? toolName[..separator] : "core";
    }
}

/// <summary>Provider-neutral wire estimator over canonical structured messages and tools.</summary>
public static class ModelWireEstimator
{
    /// <summary>Estimates one canonical tool inventory for reuse across continuation rounds.</summary>
    public static ModelWireToolEstimate EstimateTools(
        IReadOnlyList<ModelToolDefinition> tools,
        ToolTransportMode toolTransportMode,
        IPromptLoader? prompts = null)
    {
        ArgumentNullException.ThrowIfNull(tools);

        // Prepare independent native and text transport allowances.
        var textToolTokens = 0;
        var components = new List<ContextUsageComponent>();
        var nativeTokens = 0;

        // Estimate the deployed textual inventory for legacy transport.
        if (toolTransportMode == ToolTransportMode.Text)
        {
            var textPrompts = prompts
                ?? throw new InvalidOperationException("Text tool transport requires the deployed prompt catalog.");
            textToolTokens = EstimateCharacters(ModelToolCanonicalizer.RenderText(tools, textPrompts).Length);
            components.Add(new("text-tool-allowance", "Provider overhead/replay", "Text tool capacity allowance", "Capacity allowances", textToolTokens));
        }

        // Attribute native definitions using cumulative inventory rounding.
        else
        {
            var serialized = JsonSerializer.Serialize(tools);
            nativeTokens = EstimateCharacters(serialized.Length);
            using var document = JsonDocument.Parse(serialized);
            var characters = 1;
            var index = 0;

            // Assign the incremental serialized token contribution to each tool.
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var before = EstimateCharacters(characters);
                characters += element.GetRawText().Length + (index == 0 ? 0 : 1);
                components.Add(new($"tools:{index}", "Tools", tools[index].Name, "Native tools", EstimateCharacters(characters) - before));
                index++;
            }

            components.Add(new("tools:framing", "Provider overhead/replay", "Tool inventory framing", "Native tools", nativeTokens - components.Sum(item => item.Tokens)));
        }

        // Publish reusable totals and their ordered attribution.
        return new ModelWireToolEstimate
        {
            NativeToolTokens = nativeTokens,
            TextToolTokens = textToolTokens,
            Components = components.AsReadOnly(),
        };
    }

    /// <summary>Reprices only visible image allowances for proactive pressure, never capacity or billing.</summary>
    public static int EstimatePressureInputTokens(int wireInputTokens, IReadOnlyList<ModelMessage> messages, string? modelId)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Keep the original estimate when model-specific repricing is unavailable.
        if (string.IsNullOrWhiteSpace(modelId) || wireInputTokens == int.MaxValue)
        {
            return wireInputTokens;
        }

        // Keep all prepared framing, tool and private replay allowances in the original units.
        var pressure = (long)wireInputTokens;

        // Reprice only image contributions already included in visible messages.
        foreach (var message in messages)
        {
            // Inspect every part without changing text or framing allowances.
            foreach (var part in message.Content)
            {
                // Replace the conservative allowance only for a visible image.
                if (part.IsModelVisible && part.Image is { } image)
                {
                    pressure -= ModelImages.EstimateTokens(image) - ModelImages.EstimatePressureTokens(image, modelId);
                }
            }
        }

        // A non-additive provider estimate cannot safely be discounted.
        return pressure is > 0 and <= int.MaxValue ? (int)pressure : wireInputTokens;
    }

    /// <summary>Estimates deterministic framing and content capacity.</summary>
    public static ModelWireEstimate Estimate(
        IReadOnlyList<ModelMessage> messages,
        IReadOnlyList<ModelToolDefinition> tools,
        ToolTransportMode toolTransportMode,
        int stablePrefixMessageCount,
        int outputReserveTokens,
        ModelProviderInstructions? providerInstructions = null,
        IPromptLoader? prompts = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return Estimate(
            messages,
            EstimateTools(tools, toolTransportMode, prompts),
            stablePrefixMessageCount,
            outputReserveTokens,
            providerInstructions);
    }

    /// <summary>Estimates deterministic framing and content capacity from a reusable tool estimate.</summary>
    public static ModelWireEstimate Estimate(
        IReadOnlyList<ModelMessage> messages,
        ModelWireToolEstimate tools,
        int stablePrefixMessageCount,
        int outputReserveTokens,
        ModelProviderInstructions? providerInstructions = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfNegative(stablePrefixMessageCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(stablePrefixMessageCount, messages.Count);
        ArgumentOutOfRangeException.ThrowIfNegative(outputReserveTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(tools.NativeToolTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(tools.TextToolTokens);

        // Validate provider-owned instructions before estimating their contribution.
        if (providerInstructions is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerInstructions.SectionId);
            ArgumentNullException.ThrowIfNull(providerInstructions.Content);
        }

        // Prepare section totals and additive component attribution.
        var sections = new Dictionary<string, int>(StringComparer.Ordinal);
        var components = new List<ContextUsageComponent>();
        var logicalTokens = 0;
        var stablePrefixTokens = 0;
        var toolComponents = new List<ContextUsageComponent>(tools.Components ?? []);
        var unattributedTools = (long)tools.NativeToolTokens + tools.TextToolTokens - toolComponents.Sum(item => item.Tokens);

        // Retain tool allowance not covered by individual definition sizes.
        if (unattributedTools > 0)
        {
            toolComponents.Add(new("tools:unallocated", "Tools", "Tool inventory (individual sizes unavailable)", "Tools", unattributedTools));
        }

        // Estimate the optional instruction block independently of messages.
        var providerInstructionTokens = providerInstructions is null
            ? 0
            : EstimateCharacters(providerInstructions.Content.Length);

        // Attribute provider instructions before the ordinary message sequence.
        if (providerInstructions is not null)
        {
            sections[providerInstructions.SectionId] = providerInstructionTokens;
            logicalTokens = providerInstructionTokens;
            stablePrefixTokens = checked(providerInstructionTokens + 3);
            components.Add(new("provider-instructions", "System prompt", providerInstructions.SectionId, "Provider instructions", providerInstructionTokens));
        }

        // Locate the native tool position in the canonical message order.
        var conversationPolicyIndex = messages.Select((message, index) => (message, index))
            .Where(item => item.message.SectionId == "conversation-policy")
            .Select(item => item.index)
            .DefaultIfEmpty(-1)
            .First();
        var nativeToolInsertionIndex = conversationPolicyIndex >= 0
            ? conversationPolicyIndex
            : messages.TakeWhile(message => message.Role is ModelMessageRole.System or ModelMessageRole.Developer).Count();
        var nativeToolsInStablePrefix = tools.NativeToolTokens > 0
            && nativeToolInsertionIndex <= stablePrefixMessageCount;

        // Charge native tools to the stable prefix only when their position belongs to it.
        if (nativeToolsInStablePrefix)
        {
            stablePrefixTokens = checked(stablePrefixTokens + tools.NativeToolTokens);
        }

        // Attribute messages in context order, inserting native tools at their wire position.
        for (var index = 0; index < messages.Count; index++)
        {
            // Insert native tool attribution at its actual wire position.
            if (tools.NativeToolTokens > 0 && index == nativeToolInsertionIndex)
            {
                components.AddRange(toolComponents);
            }

            // Add visible content, image, and tool-correlation contributions.
            var message = messages[index];
            var tokens = checked(
                EstimateCharacters(message.GetModelVisibleContentLength())
                + message.Content.Where(part => part.IsModelVisible && part.Image is not null).Sum(part => ModelImages.EstimateTokens(part.Image ?? throw new InvalidOperationException("Missing image metadata.")))
                + EstimateCharacters(message.ToolCallId?.Length ?? 0)
                + EstimateCharacters(message.ToolName?.Length ?? 0));
            sections[message.SectionId] = sections.TryGetValue(message.SectionId, out var current)
                ? checked(current + tokens)
                : tokens;
            logicalTokens = checked(logicalTokens + tokens);
            components.Add(ContextUsageAttribution.Message(message, index, "Messages", tokens, length => EstimateCharacters(length)));

            // Include only leading stable messages and their framing in prefix totals.
            if (index < stablePrefixMessageCount)
            {
                stablePrefixTokens = checked(stablePrefixTokens + tokens + 3);
            }
        }

        // Append native tools when their wire position follows all messages.
        if (tools.NativeToolTokens > 0 && nativeToolInsertionIndex == messages.Count)
        {
            components.AddRange(toolComponents);
        }

        // Add framing and remaining tool allowances to complete the capacity estimate.
        var framingTokens = checked((messages.Count * 3) + 3 + (providerInstructions is null ? 0 : 3));
        var wireInputTokens = checked(
            logicalTokens
            + tools.NativeToolTokens
            + tools.TextToolTokens
            + framingTokens);

        // Add non-native tool allowances outside native insertion points.
        if (tools.NativeToolTokens == 0)
        {
            components.AddRange(toolComponents);
        }

        // Complete component attribution and publish the immutable wire estimate.
        components.Add(new("framing", "Provider overhead/replay", "Message / request framing", "Capacity allowances", framingTokens));
        var stablePrefixComponentCount = (providerInstructions is null ? 0 : 1)
            + stablePrefixMessageCount
            + (nativeToolsInStablePrefix ? toolComponents.Count : 0);
        return new ModelWireEstimate
        {
            Components = components.AsReadOnly(),
            LogicalTokens = logicalTokens,
            WireInputTokens = wireInputTokens,
            StablePrefixTokens = stablePrefixTokens,
            StablePrefixComponentCount = stablePrefixComponentCount,
            NativeToolTokens = tools.NativeToolTokens,
            TextToolTokens = tools.TextToolTokens,
            FramingTokens = framingTokens,
            ProviderInstructionTokens = providerInstructionTokens,
            OutputReserveTokens = outputReserveTokens,
            SectionTokens = new ReadOnlyDictionary<string, int>(sections),
        };
    }

    private static int EstimateCharacters(int characters)
    {
        // Keep empty fields free and round nonempty fields up to token units.
        return characters == 0
        ? 0
        : Math.Max(1, checked(characters + 3) / 4);
    }
}
