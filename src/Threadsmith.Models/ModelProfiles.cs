namespace Threadsmith.Models;

using Microsoft.Extensions.Configuration;
using Threadsmith.Core;

/// <summary>Workload categories used by host-owned model-selection policy.</summary>
public enum WorkloadClass
{
    /// <summary>General work without a more specific classification.</summary>
    General,

    /// <summary>Task analysis and change planning.</summary>
    Planning,

    /// <summary>Source-code mutation work.</summary>
    CodeEdit,

    /// <summary>Review and verification work.</summary>
    Review,

    /// <summary>Summarization and context compaction.</summary>
    Summary,
}

/// <summary>Controls whether a model endpoint may receive sensitive content.</summary>
public enum ModelSensitiveDataPolicy
{
    /// <summary>Sensitive content must not be sent to the model.</summary>
    Prohibited,

    /// <summary>Sensitive content may be sent when host policy also permits it.</summary>
    Allowed,
}

/// <summary>Capabilities advertised by a configured model profile.</summary>
public sealed record ModelCapabilitySet
{
    /// <summary>Whether streaming responses are supported.</summary>
    public bool Streaming { get; init; }

    /// <summary>Whether typed tool calls are supported.</summary>
    public bool ToolCalls { get; init; }

    /// <summary>Whether schema-constrained structured output is supported.</summary>
    public bool StructuredOutput { get; init; }
}

/// <summary>Per-million-token prices used for conservative cost accounting.</summary>
public sealed record ModelCostMetadata
{
    /// <summary>Whether reviewed ordinary token rates are available; legacy profiles default to available.</summary>
    public bool PricesAvailable { get; init; } = true;

    /// <summary>Optional reviewed cache-category rates.</summary>
    public ModelCachePricing? CachePricing { get; init; }

    /// <summary>Cost per million input tokens.</summary>
    public decimal InputPerMillionTokens { get; init; }

    /// <summary>Cost per million output tokens.</summary>
    public decimal OutputPerMillionTokens { get; init; }

    /// <summary>Combined selection rate including a cold cache write; unavailable rates remain unknown.</summary>
    public decimal? AdmissionCombinedPerMillionTokens => PricesAvailable && CachePricing is not { PricesAvailable: false }
        ? Math.Max(InputPerMillionTokens, CachePricing?.WritePerMillionTokens ?? InputPerMillionTokens) + OutputPerMillionTokens
        : null;

    /// <summary>Calculates cost for the supplied usage.</summary>
    public decimal Calculate(long inputTokens, long outputTokens)
    {
        if (!PricesAvailable)
        {
            throw new ModelProviderException("Reviewed model pricing is unavailable for usage accounting.");
        }

        if (inputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputTokens));
        }

        if (outputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputTokens));
        }

        return ((inputTokens * InputPerMillionTokens)
            + (outputTokens * OutputPerMillionTokens)) / 1_000_000m;
    }

    /// <summary>Conservatively reserves a cold cache write and the complete admitted output ceiling.</summary>
    public decimal CalculateAdmission(long inputTokens, long outputTokens, bool cachingEnabled = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);
        if (!PricesAvailable || (cachingEnabled && CachePricing is { PricesAvailable: false }))
        {
            throw new ModelProviderException("Reviewed model pricing is unavailable for cost admission.");
        }

        var inputRate = cachingEnabled && CachePricing is { } cache
            ? Math.Max(InputPerMillionTokens, cache.WritePerMillionTokens)
            : InputPerMillionTokens;
        return ((inputTokens * inputRate) + (outputTokens * OutputPerMillionTokens)) / 1_000_000m;
    }

    /// <summary>Prices normalized total input once, retaining conservative accounting for absent cache counters.</summary>
    public decimal CalculateUsage(ModelUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentOutOfRangeException.ThrowIfNegative(usage.InputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(usage.OutputTokens);
        if (CachePricing is not { } prices)
        {
            return Calculate(usage.InputTokens, usage.OutputTokens);
        }

        if (!PricesAvailable || !prices.PricesAvailable
            || usage.Cache is not
            {
                CacheReadTokens: { } reads, CacheWriteTokens: { } writes,
                ReadInputSemantics: CacheReadInputSemantics.IncludedInInput
            })
        {
            return CalculateAdmission(usage.InputTokens, usage.OutputTokens);
        }

        if (reads < 0 || writes < 0 || reads > usage.InputTokens || writes > usage.InputTokens - reads)
        {
            throw new ModelProviderException("Provider cache counters exceed normalized input usage.");
        }

        var uncached = usage.InputTokens - reads - writes;
        return ((uncached * InputPerMillionTokens) + (writes * prices.WritePerMillionTokens)
            + (reads * prices.ReadPerMillionTokens) + (usage.OutputTokens * OutputPerMillionTokens)) / 1_000_000m;
    }
}

/// <summary>Reviewed per-million-token prices for explicit cache categories.</summary>
public sealed record ModelCachePricing
{
    /// <summary>Whether reviewed rates are available.</summary>
    public bool PricesAvailable { get; init; } = true;

    /// <summary>Cost per million cache-write tokens.</summary>
    public decimal WritePerMillionTokens { get; init; }

    /// <summary>Cost per million cache-read tokens.</summary>
    public decimal ReadPerMillionTokens { get; init; }

    /// <summary>Date of the authoritative price review.</summary>
    public required string SourceDate { get; init; }
}

/// <summary>Bounded retry settings for a model endpoint.</summary>
public sealed record ModelRetryPolicy
{
    /// <summary>Largest whole-second busy window supported by the platform timer.</summary>
    public const int MaximumBusyTimeoutSeconds = 4_294_967;

    /// <summary>Total attempts for non-busy transient failures, including the initial request.</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>Delay between retryable attempts.</summary>
    public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Retry window from the first busy failure; zero disables busy retries.</summary>
    public TimeSpan BusyTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>A host-configured model endpoint and its policy metadata.</summary>
public sealed record ModelProfile
{
    /// <summary>Default local streamed-output byte limit.</summary>
    public const long DefaultMaximumStreamedBytes = 8 * 1024 * 1024;

    /// <summary>Default local returned-tool-call limit.</summary>
    public const int DefaultMaximumToolCalls = 256;

    /// <summary>Stable profile identifier recorded in execution history.</summary>
    public required ModelProfileId Id { get; init; }

    /// <summary>Human-readable configuration name.</summary>
    public required string Name { get; init; }

    /// <summary>Provider family, such as <c>openai-compatible</c>.</summary>
    public required string Provider { get; init; }

    /// <summary>Optional instruction asset declared by the compiled provider registration.</summary>
    public ModelProviderInstructionAsset? ProviderInstructionAsset { get; init; }

    /// <summary>Configured provider display name, or null for a legacy profile.</summary>
    public string? ProviderName { get; init; }

    /// <summary>Full chat-completions endpoint.</summary>
    public required Uri Endpoint { get; init; }

    /// <summary>Provider model identifier.</summary>
    public required string ModelId { get; init; }

    /// <summary>Logical secret reference resolved outside repository configuration.</summary>
    public string? SecretKeyReference { get; init; }

    /// <summary>Maximum context window in tokens.</summary>
    public int ContextWindow { get; init; }

    /// <summary>Provider-advertised hard maximum response size in tokens.</summary>
    public int MaximumOutputTokens { get; init; }

    /// <summary>Optional default output-token reserve requested for one turn.</summary>
    public int? RequestOutputTokenReserve { get; init; }

    /// <summary>Gets the effective per-request output-token reserve.</summary>
    public int EffectiveRequestOutputTokenReserve => RequestOutputTokenReserve ?? MaximumOutputTokens;

    /// <summary>Whether the provider enforces the request-specific output ceiling.</summary>
    public bool EnforcesRequestOutputTokenLimit { get; init; } = true;

    /// <summary>Explicitly enabled input kinds; omitted catalogs retain text-only behavior.</summary>
    public ModelContentTypes SupportedInputContentTypes { get; init; } = ModelContentTypes.Text;

    /// <summary>Explicitly enabled output kinds, independent of input support.</summary>
    public ModelContentTypes SupportedOutputContentTypes { get; init; } = ModelContentTypes.Text;

    /// <summary>Provider features available to the host.</summary>
    public ModelCapabilitySet Capabilities { get; init; } = new();

    /// <summary>Pricing metadata used for budget checks.</summary>
    public ModelCostMetadata Cost { get; init; } = new();

    /// <summary>Whether sensitive content may be sent to this endpoint.</summary>
    public ModelSensitiveDataPolicy SensitiveDataPolicy { get; init; }

    /// <summary>Workloads for which the profile is intended; empty means any workload.</summary>
    public IReadOnlyList<WorkloadClass> IntendedWorkloadClasses { get; init; } = [];

    /// <summary>Optional provider-specific reasoning effort as configured.</summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>Validated default reasoning level for this profile.</summary>
    public ReasoningLevel DefaultReasoningLevel { get; init; } = ReasoningLevel.None;

    /// <summary>
    /// Reasoning levels this profile supports; defaults to only <see cref="ReasoningLevel.None"/>.
    /// Includes <see cref="ReasoningLevel.None"/> unless reasoning-off support is explicitly disabled.
    /// </summary>
    public IReadOnlyList<ReasoningLevel> SupportedReasoningLevels { get; init; } = [ReasoningLevel.None];

    /// <summary>Effective provider-neutral reasoning behavior.</summary>
    public EffectiveReasoningCapability ReasoningCapability { get; init; } = new();

    /// <summary>Returns <see langword="true"/> when the profile supports the given reasoning level.</summary>
    public bool SupportsReasoningLevel(ReasoningLevel level)
    {
        return (level != ReasoningLevel.None || ReasoningCapability.SupportsReasoningOff != false)
            && SupportedReasoningLevels.Contains(level);
    }

    /// <summary>Optional sampling temperature.</summary>
    public decimal? Temperature { get; init; }

    /// <summary>Per-request timeout; zero disables the provider deadline.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Maximum streamed UTF-8 output bytes; zero disables this local resource limit.</summary>
    public long MaximumStreamedBytes { get; init; } = DefaultMaximumStreamedBytes;

    /// <summary>Maximum returned tool calls per response; zero disables this local resource limit.</summary>
    public int MaximumToolCalls { get; init; } = DefaultMaximumToolCalls;

    /// <summary>Bounded transient retry policy.</summary>
    public ModelRetryPolicy RetryPolicy { get; init; } = new();
}

/// <summary>Hard constraints applied during model selection.</summary>
public sealed record ModelSelectionConstraints
{
    /// <summary>Minimum acceptable context window.</summary>
    public int MinimumContextWindow { get; init; }

    /// <summary>Maximum combined input and output price per million tokens.</summary>
    public decimal? MaximumCombinedCostPerMillionTokens { get; init; }

    /// <summary>Whether the request contains sensitive content.</summary>
    public bool ContainsSensitiveData { get; init; }
}

/// <summary>A host selection request for one configured model.</summary>
public sealed record ModelSelectionRequest
{
    /// <summary>Workload the model will perform.</summary>
    public WorkloadClass WorkloadClass { get; init; }

    /// <summary>Capabilities required before the run may start.</summary>
    public ModelCapabilitySet RequiredCapabilities { get; init; } = new();

    /// <summary>Hard host and session constraints.</summary>
    public ModelSelectionConstraints Constraints { get; init; } = new();

    /// <summary>Optional user or session preference, constrained to the configured catalog.</summary>
    public ModelProfileId? PreferredProfileId { get; init; }
}

/// <summary>An advisory preference over the host's configured model catalog.</summary>
public sealed record ModelPreferenceHint
{
    /// <summary>Workload for which the hint applies.</summary>
    public WorkloadClass WorkloadClass { get; init; }

    /// <summary>Preferred configured profile.</summary>
    public required ModelProfileId PreferredProfileId { get; init; }

    /// <summary>Host-owned identifier for the hint source.</summary>
    public required string Source { get; init; }

    /// <summary>Advisory priority; higher values are considered first.</summary>
    public int Priority { get; init; }

    /// <summary>Human-readable reason supplied by the contributor.</summary>
    public string Rationale { get; init; } = string.Empty;
}

/// <summary>Outcome of capability negotiation against one profile.</summary>
public sealed record ModelCapabilityNegotiationResult(
    bool IsCompatible,
    IReadOnlyList<string> RejectionReasons);

/// <summary>Selected configured profile and an inspectable policy rationale.</summary>
public sealed record ModelSelectionResult(
    ModelProfileId ProfileId,
    IReadOnlyList<string> Rationale);

/// <summary>Resolves a configured profile under host-owned policy.</summary>
public interface IModelSelectionPolicy
{
    /// <summary>Selects a compatible profile or throws when none is available.</summary>
    ModelSelectionResult Resolve(
        ModelSelectionRequest request,
        IReadOnlyList<ModelPreferenceHint>? hints = null);
}

/// <summary>An immutable catalog containing every model the host may select.</summary>
public sealed class ConfiguredModelCatalog
{
    private readonly IReadOnlyList<ModelProfile> _profiles;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConfiguredModelCatalog"/> class.
    /// </summary>
    /// <param name="profiles">The model profiles available for host selection.</param>
    /// <param name="enforceHttps">
    /// When <see langword="true"/> (default), HTTP endpoints are rejected unless they
    /// are loopback. When <see langword="false"/>, any HTTP endpoint is permitted
    /// (for trusted local-network providers).
    /// </param>
    public ConfiguredModelCatalog(IEnumerable<ModelProfile> profiles, bool enforceHttps = true)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ModelProfile[] configured = [.. profiles.Select(DeriveDefaultReasoningCapability)];
        foreach (var profile in configured)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(profile.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(profile.Provider);
            ArgumentException.ThrowIfNullOrWhiteSpace(profile.ModelId);
            var isPermittedEndpoint = string.Equals(
                    profile.Endpoint.Scheme,
                    Uri.UriSchemeHttps,
                    StringComparison.OrdinalIgnoreCase)
                || (string.Equals(
                        profile.Endpoint.Scheme,
                        Uri.UriSchemeHttp,
                        StringComparison.OrdinalIgnoreCase)
                    && (!enforceHttps || profile.Endpoint.IsLoopback));
            if (profile.Id == default
                || !profile.Endpoint.IsAbsoluteUri
                || !isPermittedEndpoint
                || (profile.SecretKeyReference is { } secretKeyReference
                    && !secretKeyReference.StartsWith("secrets:", StringComparison.OrdinalIgnoreCase))
                || profile.ContextWindow <= 0
                || profile.MaximumOutputTokens <= 0
                || profile.MaximumOutputTokens > profile.ContextWindow
                || profile.EffectiveRequestOutputTokenReserve <= 0
                || profile.EffectiveRequestOutputTokenReserve >= profile.ContextWindow
                || profile.EffectiveRequestOutputTokenReserve > profile.MaximumOutputTokens
                || profile.Cost.InputPerMillionTokens < 0
                || profile.Cost.OutputPerMillionTokens < 0
                || profile.Timeout < TimeSpan.Zero
                || profile.MaximumStreamedBytes < 0
                || profile.MaximumToolCalls < 0
                || profile.RetryPolicy.MaxAttempts <= 0
                || profile.RetryPolicy.Delay < TimeSpan.Zero
                || profile.RetryPolicy.BusyTimeout < TimeSpan.Zero
                || profile.RetryPolicy.BusyTimeout > TimeSpan.FromSeconds(ModelRetryPolicy.MaximumBusyTimeoutSeconds)
                || profile.SupportedReasoningLevels.Count == 0
                || profile.SupportedReasoningLevels.Distinct().Count()
                    != profile.SupportedReasoningLevels.Count
                || (profile.ReasoningCapability.SupportsReasoningOff != false
                    && !profile.SupportedReasoningLevels.Contains(ReasoningLevel.None))
                || (profile.ReasoningCapability.SupportsReasoningOff == false
                    && (profile.SupportedReasoningLevels.Contains(ReasoningLevel.None)
                        || profile.ReasoningCapability.Controllability == ReasoningControllability.Unsupported))
                || (profile.Cost.CachePricing is { } cachePricing
                    && (cachePricing.WritePerMillionTokens < 0 || cachePricing.ReadPerMillionTokens < 0
                        || string.IsNullOrWhiteSpace(cachePricing.SourceDate)))
                || !profile.SupportedReasoningLevels.Contains(profile.DefaultReasoningLevel))
            {
                throw new ArgumentException(
                    $"Model profile '{profile.Name}' contains invalid limits or identifiers.",
                    nameof(profiles));
            }
        }

        // Enforce catalog-wide identity uniqueness after validating individual profiles.
        if (configured.Select(profile => profile.Id).Distinct().Count() != configured.Length
            || configured.Select(profile => profile.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                != configured.Length)
        {
            throw new ArgumentException("Configured model profile ids and names must be unique.", nameof(profiles));
        }

        _profiles = configured;
    }

    /// <summary>Profiles available for host selection.</summary>
    public IReadOnlyList<ModelProfile> Profiles => _profiles;

    /// <summary>Gets a profile by stable id.</summary>
    public ModelProfile Get(ModelProfileId profileId)
    {
        return _profiles.FirstOrDefault(profile => profile.Id == profileId)
                ?? throw new KeyNotFoundException($"Model profile '{profileId.Value:D}' is not configured.");
    }

    private static ModelProfile DeriveDefaultReasoningCapability(ModelProfile profile)
    {
        var capability = profile.ReasoningCapability;
        if (capability.SchemaVersion != 0
            || !string.Equals(capability.RequestMode, "legacy-standard", StringComparison.Ordinal)
            || !string.Equals(capability.Provenance, "configured model profile", StringComparison.Ordinal))
        {
            return profile;
        }

        var selectable = profile.SupportedReasoningLevels.Count > 1;
        return profile with
        {
            ReasoningCapability = capability with
            {
                Controllability = selectable
                    ? ReasoningControllability.Selectable
                    : ReasoningControllability.Unsupported,
                SupportedLevels = profile.SupportedReasoningLevels,
                DefaultLevel = selectable ? profile.DefaultReasoningLevel : null,
            },
        };
    }
}

/// <summary>Selects and creates a configured provider for each model request.</summary>
public sealed class ConfiguredModelProvider : IModelProvider, IModelRequestPreparationResolver
{
    private readonly IImageArtifactStore? _images;
    private readonly ConfiguredModelCatalog _catalog;
    private readonly EffectiveModelProviderCatalog _effectiveCatalog;
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly ModelProfileId? _preferredProfileId;
    private readonly Func<ModelProfileId?>? _preferredProfileResolver;
    private readonly Func<string, string, CancellationToken, Task<string?>>? _refreshSecretAsync;
    private readonly Func<string, CancellationToken, Task<string?>> _resolveSecretAsync;
    private readonly IModelSelectionPolicy _selectionPolicy;
    private readonly IOutputSanitizer? _sanitizer;

    /// <summary>Initializes a new instance of the <see cref="ConfiguredModelProvider"/> class for compiled-provider dispatch.</summary>
    public ConfiguredModelProvider(
        HttpClient httpClient,
        EffectiveModelProviderCatalog catalog,
        Func<string, CancellationToken, Task<string?>> resolveSecretAsync,
        ModelProfileId? preferredProfileId = null,
        Func<string, string, CancellationToken, Task<string?>>? refreshSecretAsync = null,
        IImageArtifactStore? images = null,
        TimeProvider? timeProvider = null,
        IOutputSanitizer? sanitizer = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(resolveSecretAsync);
        _httpClient = httpClient;
        _sanitizer = sanitizer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _images = images;
        _effectiveCatalog = catalog;
        _catalog = catalog.ModelCatalog;
        _resolveSecretAsync = resolveSecretAsync;
        _refreshSecretAsync = refreshSecretAsync;
        _preferredProfileId = preferredProfileId ?? catalog.DefaultModelId;
        _selectionPolicy = new DefaultModelSelectionPolicy(_catalog);
    }

    /// <summary>Initializes a new instance of the <see cref="ConfiguredModelProvider"/> class with a request-bound active-profile resolver.</summary>
    public ConfiguredModelProvider(
        HttpClient httpClient,
        EffectiveModelProviderCatalog catalog,
        Func<string, CancellationToken, Task<string?>> resolveSecretAsync,
        Func<ModelProfileId?> preferredProfileResolver,
        Func<string, string, CancellationToken, Task<string?>>? refreshSecretAsync = null,
        IImageArtifactStore? images = null,
        TimeProvider? timeProvider = null,
        IOutputSanitizer? sanitizer = null)
        : this(httpClient, catalog, resolveSecretAsync, refreshSecretAsync: refreshSecretAsync, images: images, timeProvider: timeProvider, sanitizer: sanitizer)
    {
        ArgumentNullException.ThrowIfNull(preferredProfileResolver);
        _preferredProfileResolver = preferredProfileResolver;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ModelChunk> StreamAsync(
        ModelStreamRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return StreamCoreAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public ModelStreamRequest Prepare(ModelStreamRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.ResolvedProfileId is null ? request : _effectiveCatalog.Prepare(request);
    }

    private async IAsyncEnumerable<ModelChunk> StreamCoreAsync(
        ModelStreamRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var requiredCapabilities = request.RequiredCapabilities with { Streaming = true };
        var selectionConstraints = request.SelectionConstraints with
        {
            ContainsSensitiveData = request.SelectionConstraints.ContainsSensitiveData
                || request.ContainsSensitiveData,
        };
        var selection = _selectionPolicy.Resolve(new ModelSelectionRequest
        {
            WorkloadClass = request.WorkloadClass,
            RequiredCapabilities = requiredCapabilities,
            Constraints = selectionConstraints,
            PreferredProfileId = request.ResolvedProfileId
                ?? _preferredProfileResolver?.Invoke()
                ?? _preferredProfileId,
        });
        if (request.ResolvedProfileId is { } resolvedProfileId
            && selection.ProfileId != resolvedProfileId)
        {
            throw new InvalidOperationException(
                $"Resolved model profile '{resolvedProfileId.Value:D}' no longer satisfies host policy.");
        }

        var profile = _catalog.Get(selection.ProfileId);
        if (_images is not null && request.ImageSessionId is { } imageSession)
        {
            request = request with { ResolveImageAsync = (image, token) => _images.ReadImageAsync(image, imageSession, token) };
        }

        // Recheck prepared wire identity and capacity before resolving credentials.
        var admittedPreparation = request.Preparation;
        request = _effectiveCatalog.Prepare(request with { ResolvedProfileId = selection.ProfileId });
        if (admittedPreparation is not null && request.Preparation?.WireDigest != admittedPreparation.WireDigest)
        {
            throw new ModelProviderException("The prepared model request changed after admission; reassemble it before dispatch.");
        }

        if (request.WireEstimate is { } wireEstimate
            && wireEstimate.TotalCapacityTokens > profile.ContextWindow)
        {
            throw new ModelProviderException(
                $"The complete model request requires {wireEstimate.TotalCapacityTokens} tokens but profile "
                + $"'{profile.Name}' permits {profile.ContextWindow}.");
        }

        // Resolve credentials just in time and activate the selected compiled provider.
        var resolvedSecret = profile.SecretKeyReference is { } secretReference
            ? await _resolveSecretAsync(secretReference, cancellationToken)
            : null;
        var definition = _effectiveCatalog.Get(selection.ProfileId);
        var provider = definition.Registration.CreateProvider(new ModelProviderActivationContext
        {
            HttpClient = _httpClient,
            TimeProvider = _timeProvider,
            Profile = profile,
            ProviderConfiguration = definition.ProviderConfiguration,
            ModelConfiguration = definition.ModelConfiguration,
            ResolvedSecret = resolvedSecret,
            RefreshResolvedSecretAsync = profile.SecretKeyReference is { } refreshSecretReference
                && _refreshSecretAsync is not null
                    ? (rejectedSecret, token) => _refreshSecretAsync(
                        refreshSecretReference,
                        rejectedSecret,
                        token)
                    : null,
        });

        // Stream provider chunks while sanitizing translated failures at the host boundary.
        await using var chunks = provider.StreamAsync(request, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool more;
            try
            {
                more = await chunks.MoveNextAsync();
            }
            catch (Exception exception) when (exception is ModelProviderException or TransientModelException)
            {
                var message = exception.Message;
                if (!string.IsNullOrEmpty(resolvedSecret))
                {
                    message = message.Replace(resolvedSecret, "[REDACTED]", StringComparison.Ordinal);
                }

                message = _sanitizer?.Sanitize(message) ?? message;
                var failureDetails = ModelTransportFailure.Inspect(exception);
                throw exception is TransientModelException transient
                    ? new TransientModelException(message)
                    {
                        IsRateLimit = transient.IsRateLimit,
                        IsOverloaded = transient.IsOverloaded,
                        RetryAfter = transient.RetryAfter,
                        FailureDetails = failureDetails,
                    }
                    : new ModelProviderException(message)
                    {
                        IsTextOutputLimit = exception is ModelProviderException { IsTextOutputLimit: true },
                        FailureDetails = failureDetails,
                    };
            }

            if (!more)
            {
                yield break;
            }

            yield return chunks.Current;
        }
    }
}

/// <summary>Loads the configured model catalog from Microsoft.Extensions.Configuration.</summary>
public static class ModelProfileConfigurationLoader
{
    /// <summary>Loads <c>model:profiles</c> without resolving any referenced secrets.</summary>
    public static ConfiguredModelCatalog Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var profiles = new List<ModelProfile>();
        foreach (var section in configuration.GetSection("model:profiles").GetChildren())
        {
            var idText = GetRequired(section, "id");
            if (!Guid.TryParse(idText, out var id))
            {
                throw new InvalidOperationException($"Model profile id '{idText}' is not a GUID.");
            }

            var endpointText = GetRequired(section, "endpoint");
            if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint))
            {
                throw new InvalidOperationException(
                    $"Model profile endpoint '{endpointText}' is not an absolute URI.");
            }

            WorkloadClass[] workloads = [.. section.GetSection("intendedWorkloadClasses")
                .GetChildren()
                .Select(item => Enum.TryParse<WorkloadClass>(item.Value, true, out var workload)
                    && Enum.IsDefined(workload)
                        ? workload
                        : throw new InvalidOperationException(
                            $"Unknown workload class '{item.Value}' in profile '{idText}'."))];
            var policyText = section["sensitiveDataPolicy"] ?? nameof(ModelSensitiveDataPolicy.Prohibited);
            if (!Enum.TryParse<ModelSensitiveDataPolicy>(policyText, true, out var sensitiveDataPolicy)
                || !Enum.IsDefined(sensitiveDataPolicy))
            {
                throw new InvalidOperationException(
                    $"Unknown sensitive-data policy '{policyText}' in profile '{idText}'.");
            }

            // Parse the default and supported reasoning levels before projecting the profile.
            var reasoningEffort = section["reasoningEffort"];
            var defaultReasoningLevel = ReasoningLevel.None;
            if (!string.IsNullOrWhiteSpace(reasoningEffort)
                && !ReasoningLevel.TryParse(reasoningEffort, out defaultReasoningLevel))
            {
                throw new InvalidOperationException(
                    $"Unknown reasoning effort '{reasoningEffort}' in profile '{idText}'.");
            }

            var supportedReasoningLevels = ParseSupportedReasoningLevels(
                section,
                idText,
                defaultReasoningLevel);
            if (!supportedReasoningLevels.Contains(defaultReasoningLevel))
            {
                throw new InvalidOperationException(
                    $"Default reasoning effort '{reasoningEffort}' is not supported by profile '{idText}'.");
            }

            profiles.Add(new ModelProfile
            {
                Id = new ModelProfileId(id),
                Name = GetRequired(section, "name"),
                Provider = GetRequired(section, "provider"),
                Endpoint = endpoint,
                ModelId = GetRequired(section, "modelId"),
                SecretKeyReference = section["secretKeyReference"],
                ContextWindow = section.GetValue<int>("contextWindow"),
                MaximumOutputTokens = section.GetValue<int>("maximumOutputTokens"),
                RequestOutputTokenReserve = section.GetValue<int?>("requestOutputTokenReserve")
                    ?? section.GetValue<int>("maximumOutputTokens"),
                Capabilities = new ModelCapabilitySet
                {
                    Streaming = section.GetValue<bool>("capabilities:streaming"),
                    ToolCalls = section.GetValue<bool>("capabilities:toolCalls"),
                    StructuredOutput = section.GetValue<bool>("capabilities:structuredOutput"),
                },
                Cost = new ModelCostMetadata
                {
                    InputPerMillionTokens = section.GetValue<decimal>("cost:inputPerMillionTokens"),
                    OutputPerMillionTokens = section.GetValue<decimal>("cost:outputPerMillionTokens"),
                },
                SensitiveDataPolicy = sensitiveDataPolicy,
                IntendedWorkloadClasses = workloads,
                ReasoningEffort = reasoningEffort,
                DefaultReasoningLevel = defaultReasoningLevel,
                SupportedReasoningLevels = supportedReasoningLevels,
                ReasoningCapability = new EffectiveReasoningCapability
                {
                    Controllability = supportedReasoningLevels.Count > 1
                        ? ReasoningControllability.Selectable
                        : ReasoningControllability.Unsupported,
                    SupportedLevels = supportedReasoningLevels,
                    DefaultLevel = supportedReasoningLevels.Count > 1
                        ? defaultReasoningLevel
                        : null,
                    Provenance = $"legacy model profile/{id:D}",
                },
                Temperature = section.GetValue<decimal?>("temperature"),
                Timeout = TimeSpan.FromSeconds(section.GetValue("timeoutSeconds", 120)),
                MaximumStreamedBytes = section.GetValue("maximumStreamedBytes", ModelProfile.DefaultMaximumStreamedBytes),
                MaximumToolCalls = section.GetValue("maximumToolCalls", ModelProfile.DefaultMaximumToolCalls),
                RetryPolicy = new ModelRetryPolicy
                {
                    MaxAttempts = section.GetValue("retry:maxAttempts", 3),
                    Delay = TimeSpan.FromMilliseconds(section.GetValue("retry:delayMilliseconds", 250)),
                    BusyTimeout = TimeSpan.FromSeconds(section.GetValue("retry:busyTimeoutSeconds", 15)),
                },
            });
        }

        var enforceHttps = configuration.GetValue("model:enforceModelEndpointHttps", true);
        return new ConfiguredModelCatalog(profiles, enforceHttps);
    }

    private static string GetRequired(IConfigurationSection section, string key)
    {
        return section[key] is { } value && !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new InvalidOperationException(
                    $"Model profile '{section.Path}' is missing required key '{key}'.");
    }

    /// <summary>
    /// Parses <paramref name="section"/>'s <c>reasoning:supportedLevels</c> array and/or
    /// <c>reasoningEffort</c> default, always including <see cref="ReasoningLevel.None"/>.
    /// </summary>
    /// <param name="section">The configuration section for this profile.</param>
    /// <param name="profileIdText">The profile id text for error messages.</param>
    /// <param name="defaultReasoningLevel">The independently parsed configured default.</param>
    /// <returns>A deduplicated list of supported reasoning levels, always including <see cref="ReasoningLevel.None"/>.</returns>
    private static IReadOnlyList<ReasoningLevel> ParseSupportedReasoningLevels(
        IConfigurationSection section,
        string profileIdText,
        ReasoningLevel defaultReasoningLevel)
    {
        var supportedLevels = new List<ReasoningLevel> { ReasoningLevel.None };

        var levelsSection = section.GetSection("reasoning:supportedLevels");
        if (levelsSection.GetChildren().Any())
        {
            foreach (var item in levelsSection.GetChildren())
            {
                if (!ReasoningLevel.TryParse(item.Value, out var level))
                {
                    throw new InvalidOperationException(
                        $"Unknown reasoning level '{item.Value}' in profile '{profileIdText}'.");
                }

                if (!supportedLevels.Contains(level))
                {
                    supportedLevels.Add(level);
                }
            }
        }
        else if (defaultReasoningLevel != ReasoningLevel.None)
        {
            supportedLevels.Add(defaultReasoningLevel);
        }

        return supportedLevels;
    }
}

/// <summary>Negotiates hard requirements before model work begins.</summary>
public static class ModelCapabilityNegotiator
{
    /// <summary>Returns every reason the profile cannot satisfy the request.</summary>
    public static ModelCapabilityNegotiationResult Negotiate(
        ModelProfile profile,
        ModelSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(request);
        var reasons = new List<string>();
        if (request.RequiredCapabilities.Streaming && !profile.Capabilities.Streaming)
        {
            reasons.Add("streaming is required but unsupported");
        }

        if (request.RequiredCapabilities.ToolCalls && !profile.Capabilities.ToolCalls)
        {
            reasons.Add("tool calls are required but unsupported");
        }

        if (request.RequiredCapabilities.StructuredOutput && !profile.Capabilities.StructuredOutput)
        {
            reasons.Add("structured output is required but unsupported");
        }

        if (profile.ContextWindow < request.Constraints.MinimumContextWindow)
        {
            reasons.Add(
                $"context window {profile.ContextWindow} is below required "
                + request.Constraints.MinimumContextWindow);
        }

        var combinedCost = profile.Cost.AdmissionCombinedPerMillionTokens;
        if (request.Constraints.MaximumCombinedCostPerMillionTokens is { } costCeiling
            && (combinedCost is null || combinedCost > costCeiling))
        {
            reasons.Add(combinedCost is null
                ? "reviewed pricing is unavailable for the request cost ceiling"
                : $"combined token cost {combinedCost} exceeds ceiling {costCeiling}");
        }

        if (request.Constraints.ContainsSensitiveData
            && profile.SensitiveDataPolicy != ModelSensitiveDataPolicy.Allowed)
        {
            reasons.Add("sensitive data is prohibited by the profile");
        }

        if (profile.IntendedWorkloadClasses.Count > 0
            && !profile.IntendedWorkloadClasses.Contains(request.WorkloadClass))
        {
            reasons.Add($"profile is not intended for {request.WorkloadClass}");
        }

        return new ModelCapabilityNegotiationResult(reasons.Count == 0, reasons);
    }
}

/// <summary>Selects the lowest-cost compatible profile while honoring bounded preferences.</summary>
public sealed class DefaultModelSelectionPolicy : IModelSelectionPolicy
{
    private readonly ConfiguredModelCatalog _catalog;

    /// <summary>Initializes a new instance of the <see cref="DefaultModelSelectionPolicy"/> class.</summary>
    public DefaultModelSelectionPolicy(ConfiguredModelCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
    }

    /// <inheritdoc />
    public ModelSelectionResult Resolve(
        ModelSelectionRequest request,
        IReadOnlyList<ModelPreferenceHint>? hints = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rationale = new List<string>();
        var compatible = new List<ModelProfile>();
        foreach (var profile in _catalog.Profiles)
        {
            var negotiation = ModelCapabilityNegotiator.Negotiate(profile, request);
            if (negotiation.IsCompatible)
            {
                compatible.Add(profile);
            }
            else
            {
                rationale.Add(
                    $"Rejected {profile.Name}: {string.Join("; ", negotiation.RejectionReasons)}.");
            }
        }

        if (compatible.Count == 0)
        {
            throw new InvalidOperationException(
                "No configured model satisfies the request. " + string.Join(' ', rationale));
        }

        // Apply explicit preference, then advisory hints, only within compatible profiles.
        ModelProfile? selected = null;
        if (request.PreferredProfileId is { } preferredId)
        {
            selected = compatible.FirstOrDefault(profile => profile.Id == preferredId)
                ?? throw new InvalidOperationException(
                    $"Selected model {preferredId.Value:D} is unavailable or incompatible. Automatic model failover is disabled. "
                    + string.Join(' ', rationale));
            rationale.Add(selected is null
                ? $"Ignored preferred profile {preferredId.Value:D} because it is absent or incompatible."
                : $"Selected user/session preference {selected.Name}.");
        }

        if (selected is null && hints is not null)
        {
            foreach (var hint in hints.Where(hint => hint.WorkloadClass == request.WorkloadClass))
            {
                selected = compatible.FirstOrDefault(profile => profile.Id == hint.PreferredProfileId);
                if (selected is not null)
                {
                    rationale.Add($"Applied advisory hint from {hint.Source} for {selected.Name}.");
                    break;
                }

                rationale.Add(
                    $"Ignored advisory hint from {hint.Source}; its profile is absent or incompatible.");
            }
        }

        // Fall back deterministically to the lowest reviewed cost and record the rationale.
        selected ??= compatible
            .OrderBy(profile => profile.Cost.AdmissionCombinedPerMillionTokens ?? decimal.MaxValue)
            .ThenBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
            .First();
        if (!rationale.Any(item => item.StartsWith("Selected", StringComparison.Ordinal)
            || item.StartsWith("Applied", StringComparison.Ordinal)))
        {
            rationale.Add($"Selected lowest-cost compatible profile {selected.Name}.");
        }

        return new ModelSelectionResult(selected.Id, rationale);
    }
}
