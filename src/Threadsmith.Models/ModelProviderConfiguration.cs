namespace Threadsmith.Models;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Threadsmith.Core;

/// <summary>Provider-neutral configuration shared by every compiled model provider.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
public abstract record ModelProviderConfiguration
{
    /// <summary>Stable provider identifier used for catalog layering.</summary>
    public required string Id { get; init; }

    /// <summary>Human-readable provider name.</summary>
    public required string Name { get; init; }

    /// <summary>Whether this provider contributes selectable models.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Logical secret reference resolved only during provider activation.</summary>
    public string? SecretKeyReference { get; init; }

    /// <summary>Models supplied by this provider.</summary>
    public required IReadOnlyList<ModelConfiguration> Models { get; init; }
}

/// <summary>Provider-neutral model metadata used by host selection and policy.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
public abstract record ModelConfiguration
{
    /// <summary>Stable model profile identifier recorded in execution history.</summary>
    public required ModelProfileId Id { get; init; }

    /// <summary>Human-readable model name.</summary>
    public required string Name { get; init; }

    /// <summary>Whether this model is selectable.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Maximum context window in tokens.</summary>
    public int ContextWindow { get; init; }

    /// <summary>Provider-advertised hard maximum response size in tokens.</summary>
    public int MaximumOutputTokens { get; init; }

    /// <summary>
    /// Optional default output-token reserve requested for one turn. When omitted, the provider maximum is used
    /// to preserve existing catalog behavior.
    /// </summary>
    public int? RequestOutputTokenReserve { get; init; }

    /// <summary>Gets the effective per-request output-token reserve.</summary>
    public int EffectiveRequestOutputTokenReserve => RequestOutputTokenReserve ?? MaximumOutputTokens;

    /// <summary>Explicitly enabled input kinds; omitted catalogs retain text-only behavior.</summary>
    public ModelContentTypes SupportedInputContentTypes { get; init; } = ModelContentTypes.Text;

    /// <summary>Explicitly enabled output kinds, independent of input support.</summary>
    public ModelContentTypes SupportedOutputContentTypes { get; init; } = ModelContentTypes.Text;

    /// <summary>Provider features available to the host.</summary>
    public ModelCapabilitySet Capabilities { get; init; } = new();

    /// <summary>Pricing metadata used for budget checks.</summary>
    public ModelCostMetadata Cost { get; init; } = new();

    /// <summary>Whether sensitive content may be sent to the model.</summary>
    public ModelSensitiveDataPolicy SensitiveDataPolicy { get; init; }

    /// <summary>Workloads for which the model is intended; empty means any workload.</summary>
    public IReadOnlyList<WorkloadClass> IntendedWorkloadClasses { get; init; } = [];

    /// <summary>Validated default reasoning level.</summary>
    public ReasoningLevel DefaultReasoningLevel { get; init; }

    /// <summary>Model-defined reasoning levels; omit <see cref="ReasoningLevel.None"/> when reasoning cannot be disabled.</summary>
    public IReadOnlyList<ReasoningLevel> SupportedReasoningLevels { get; init; } = [ReasoningLevel.None];

    /// <summary>Optional sampling temperature.</summary>
    public decimal? Temperature { get; init; }

    /// <summary>Request timeout in seconds; zero disables the provider deadline.</summary>
    public int TimeoutSeconds { get; init; } = 120;

    /// <summary>Maximum streamed UTF-8 output bytes; zero disables this local resource limit.</summary>
    public long MaximumStreamedBytes { get; init; } = ModelProfile.DefaultMaximumStreamedBytes;

    /// <summary>Maximum returned tool calls per response; zero disables this local resource limit.</summary>
    public int MaximumToolCalls { get; init; } = ModelProfile.DefaultMaximumToolCalls;

    /// <summary>Maximum attempts for non-busy transient failures, including the initial request.</summary>
    public int RetryMaxAttempts { get; init; } = 3;

    /// <summary>Delay between retryable attempts in milliseconds.</summary>
    public int RetryDelayMilliseconds { get; init; } = 250;

    /// <summary>Retry window in seconds from the first busy failure; zero disables busy retries.</summary>
    public int RetryBusyTimeoutSeconds { get; init; } = 15;
}

/// <summary>Versioned root for a model-provider catalog.</summary>
public sealed record ModelProviderCatalogConfiguration
{
    /// <summary>Current catalog schema version.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Optional stable default provider identifier.</summary>
    public string? DefaultProviderId { get; init; }

    /// <summary>Optional stable default model identifier.</summary>
    public ModelProfileId? DefaultModelId { get; init; }

    /// <summary>Configured compiled providers.</summary>
    public IReadOnlyList<ModelProviderConfiguration> Providers { get; init; } = [];
}

/// <summary>Bounds applied before untrusted provider catalogs are activated.</summary>
public sealed record ModelProviderCatalogLimits
{
    /// <summary>Maximum bytes accepted from one catalog file.</summary>
    public long MaximumFileBytes { get; init; } = 1024 * 1024;

    /// <summary>Maximum JSON nesting depth.</summary>
    public int MaximumDepth { get; init; } = 32;

    /// <summary>Maximum provider count.</summary>
    public int MaximumProviders { get; init; } = 32;

    /// <summary>Maximum models beneath one provider.</summary>
    public int MaximumModelsPerProvider { get; init; } = 128;

    /// <summary>Maximum aggregate model count.</summary>
    public int MaximumModels { get; init; } = 512;

    /// <summary>Maximum length of any JSON string or property name.</summary>
    public int MaximumStringLength { get; init; } = 4096;

    /// <summary>Maximum properties accepted in one JSON object.</summary>
    public int MaximumPropertiesPerObject { get; init; } = 128;

    /// <summary>Rejects invalid limits before parsing or activating catalogs.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumDepth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumProviders);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumModelsPerProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumModels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumStringLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumPropertiesPerObject);
    }
}

/// <summary>Ephemeral host-owned inputs supplied to a compiled provider factory.</summary>
public sealed record ModelProviderActivationContext
{
    /// <summary>Clock used by the activated provider for deadlines and retry scheduling.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Shared host-owned HTTP client.</summary>
    public required HttpClient HttpClient { get; init; }

    /// <summary>Selected projected host model profile.</summary>
    public required ModelProfile Profile { get; init; }

    /// <summary>Typed provider configuration from the immutable snapshot.</summary>
    public required ModelProviderConfiguration ProviderConfiguration { get; init; }

    /// <summary>Typed model configuration from the immutable snapshot.</summary>
    public required ModelConfiguration ModelConfiguration { get; init; }

    /// <summary>Just-in-time resolved credential, when configured.</summary>
    public string? ResolvedSecret { get; init; }

    /// <summary>Refreshes a rejected credential when the provider can safely replay the request.</summary>
    public Func<string, CancellationToken, Task<string?>>? RefreshResolvedSecretAsync { get; init; }
}

/// <summary>Explicit compiled registration for one provider discriminator.</summary>
public interface IModelProviderRegistration
{
    /// <summary>Allowlisted JSON discriminator.</summary>
    string TypeDiscriminator { get; }

    /// <summary>Optional deployed instruction asset contributed by this provider.</summary>
    ModelProviderInstructionAsset? ProviderInstructionAsset { get; }

    /// <summary>Concrete provider configuration record type.</summary>
    Type ProviderConfigurationType { get; }

    /// <summary>Concrete model configuration record type.</summary>
    Type ModelConfigurationType { get; }

    /// <summary>Compiled model property names that repository layers cannot change on inherited profiles.</summary>
    IReadOnlyList<string> RepositoryProtectedModelProperties => [];

    /// <summary>Validates one typed provider and all provider-specific settings.</summary>
    void Validate(ModelProviderConfiguration provider);

    /// <summary>Projects enabled typed models into host-owned selection profiles.</summary>
    IReadOnlyList<ModelProfile> CreateProfiles(ModelProviderConfiguration provider);

    /// <summary>Creates an ephemeral provider adapter for one selected model.</summary>
    IModelProvider CreateProvider(ModelProviderActivationContext context);
}

/// <summary>Immutable allowlist of compiled provider registrations.</summary>
public sealed class ModelProviderRegistry
{
    private readonly IReadOnlyDictionary<string, IModelProviderRegistration> _registrations;

    /// <summary>Initializes a new instance of the <see cref="ModelProviderRegistry"/> class.</summary>
    public ModelProviderRegistry(IEnumerable<IModelProviderRegistration> registrations)
    {
        // Validate the registration collection before building the allowlist.
        ArgumentNullException.ThrowIfNull(registrations);

        // Prepare a case-insensitive discriminator index.
        var configured = new Dictionary<string, IModelProviderRegistration>(StringComparer.OrdinalIgnoreCase);

        // Admit each compiled provider registration once.
        foreach (var registration in registrations)
        {
            ArgumentNullException.ThrowIfNull(registration);
            ArgumentException.ThrowIfNullOrWhiteSpace(registration.TypeDiscriminator);

            // Require concrete configuration types from the provider contracts.
            if (!typeof(ModelProviderConfiguration).IsAssignableFrom(registration.ProviderConfigurationType)
                || registration.ProviderConfigurationType.IsAbstract
                || !typeof(ModelConfiguration).IsAssignableFrom(registration.ModelConfigurationType)
                || registration.ModelConfigurationType.IsAbstract)
            {
                throw new ArgumentException(
                    $"Provider registration '{registration.TypeDiscriminator}' has invalid configuration types.",
                    nameof(registrations));
            }

            // Reject duplicate discriminators before publishing the registry.
            if (!configured.TryAdd(registration.TypeDiscriminator, registration))
            {
                throw new ArgumentException(
                    $"Model provider discriminator '{registration.TypeDiscriminator}' is registered more than once.",
                    nameof(registrations));
            }
        }

        // Publish only the fully validated registration index.
        _registrations = configured;
    }

    /// <summary>Registered compiled providers keyed by discriminator.</summary>
    public IReadOnlyDictionary<string, IModelProviderRegistration> Registrations => _registrations;

    /// <summary>Gets the registration for an allowlisted discriminator.</summary>
    public IModelProviderRegistration Get(string discriminator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(discriminator);

        // Resolve only allowlisted provider discriminators.
        return _registrations.TryGetValue(discriminator, out var registration)
            ? registration
            : throw new InvalidOperationException($"Unknown model provider type '{discriminator}'.");
    }

    /// <summary>Builds serializer options containing only explicitly registered derived types.</summary>
    public JsonSerializerOptions CreateSerializerOptions()
    {
        // Configure polymorphism from the compiled registration allowlist.
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(typeInfo =>
        {
            // Register concrete provider descriptor types.
            if (typeInfo.Type == typeof(ModelProviderConfiguration))
            {
                typeInfo.PolymorphismOptions = new JsonPolymorphismOptions
                {
                    TypeDiscriminatorPropertyName = "type",
                    IgnoreUnrecognizedTypeDiscriminators = false,
                    UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization,
                };

                // Add only compiled provider types to the serializer.
                foreach (var registration in _registrations.Values)
                {
                    typeInfo.PolymorphismOptions.DerivedTypes.Add(
                        new JsonDerivedType(registration.ProviderConfigurationType, registration.TypeDiscriminator));
                }
            }

            // Register concrete model descriptor types separately.
            else if (typeInfo.Type == typeof(ModelConfiguration))
            {
                typeInfo.PolymorphismOptions = new JsonPolymorphismOptions
                {
                    TypeDiscriminatorPropertyName = "type",
                    IgnoreUnrecognizedTypeDiscriminators = false,
                    UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization,
                };

                // Add only compiled model types to the serializer.
                foreach (var registration in _registrations.Values)
                {
                    typeInfo.PolymorphismOptions.DerivedTypes.Add(
                        new JsonDerivedType(registration.ModelConfigurationType, registration.TypeDiscriminator));
                }
            }
        });

        // Combine the compiled type allowlist with provider-neutral value converters.
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            TypeInfoResolver = resolver,
        };
        options.Converters.Add(new ModelContentTypesJsonConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.Converters.Add(new ModelProviderConfigurationLoader.ModelProfileIdJsonConverter());
        return options;
    }
}

/// <summary>One immutable association between a selectable profile and its compiled provider.</summary>
public sealed record ConfiguredModelDefinition
{
    /// <summary>Projected host-owned model profile.</summary>
    public required ModelProfile Profile { get; init; }

    /// <summary>Stable provider id.</summary>
    public required string ProviderId { get; init; }

    /// <summary>Compiled provider registration.</summary>
    public required IModelProviderRegistration Registration { get; init; }

    /// <summary>Typed provider configuration.</summary>
    public required ModelProviderConfiguration ProviderConfiguration { get; init; }

    /// <summary>Typed model configuration.</summary>
    public required ModelConfiguration ModelConfiguration { get; init; }
}

/// <summary>Immutable effective provider catalog plus host selection projection.</summary>
public sealed class EffectiveModelProviderCatalog : IModelRequestPreparationResolver
{
    private readonly IReadOnlyDictionary<ModelProfileId, ConfiguredModelDefinition> _definitions;

    /// <summary>Initializes a new instance of the <see cref="EffectiveModelProviderCatalog"/> class.</summary>
    public EffectiveModelProviderCatalog(
        ModelProviderCatalogConfiguration configuration,
        ModelProviderRegistry registry,
        bool enforceHttps = true)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(registry);

        // Reject unsupported catalog contracts before creating model bindings.
        if (configuration.SchemaVersion != 1)
        {
            throw new InvalidOperationException(
                $"Unsupported model provider catalog schema version '{configuration.SchemaVersion}'.");
        }

        // Validate registered providers and bind each enabled projected model to its factory.
        var definitions = new Dictionary<ModelProfileId, ConfiguredModelDefinition>();
        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Validate each provider and collect its enabled models.
        foreach (var provider in configuration.Providers)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.Name);

            // Require unique provider identities in the effective catalog.
            if (!providerIds.Add(provider.Id))
            {
                throw new InvalidOperationException($"Duplicate model provider id '{provider.Id}'.");
            }

            // Bind the descriptor runtime type to its compiled registration.
            var discriminator = provider.GetType() == typeof(ModelProviderConfiguration)
                ? throw new InvalidOperationException($"Provider '{provider.Id}' has no registered type.")
                : registry.Registrations.Values
                    .SingleOrDefault(item => item.ProviderConfigurationType == provider.GetType())?.TypeDiscriminator
                    ?? throw new InvalidOperationException($"Provider '{provider.Id}' has an unregistered type.");
            var registration = registry.Get(discriminator);
            registration.Validate(provider);

            // Keep disabled providers out of model selection.
            if (!provider.Enabled)
            {
                continue;
            }

            // Project enabled models and attach provider-owned instruction assets.
            var profiles = registration.CreateProfiles(provider)
                .Select(profile => profile with
                {
                    ProviderInstructionAsset = registration.ProviderInstructionAsset,
                })
                .ToArray();
            var models = provider.Models
                .Where(model => model.Enabled)
                .ToDictionary(model => model.Id);

            // Check each projected profile before adding its factory binding.
            foreach (var profile in profiles)
            {
                // Require a matching enabled model for every projected profile.
                if (!models.TryGetValue(profile.Id, out var model))
                {
                    throw new InvalidOperationException(
                        $"Provider '{provider.Id}' projected an unknown or disabled model '{profile.Id.Value:D}'.");
                }

                // Reject duplicate profile identities across providers.
                if (!definitions.TryAdd(profile.Id, new ConfiguredModelDefinition
                {
                    Profile = profile with { ProviderName = provider.Name },
                    ProviderId = provider.Id,
                    Registration = registration,
                    ProviderConfiguration = provider,
                    ModelConfiguration = model,
                }))
                {
                    throw new InvalidOperationException(
                        $"Model id '{profile.Id.Value:D}' is configured more than once.");
                }
            }
        }

        // Publish the selection projection and verify the configured default binding.
        Configuration = configuration;
        ModelCatalog = new ConfiguredModelCatalog(definitions.Values.Select(item => item.Profile), enforceHttps);
        _definitions = definitions;
        DefaultModelId = configuration.DefaultModelId;

        // Verify an explicit default against the published binding map.
        if (DefaultModelId is { } defaultModelId)
        {
            // Reject missing or disabled default models.
            if (!_definitions.TryGetValue(defaultModelId, out var defaultDefinition))
            {
                throw new InvalidOperationException(
                    $"Default model '{defaultModelId.Value:D}' is missing or disabled.");
            }

            // Require provider and model defaults to identify the same route.
            if (configuration.DefaultProviderId is { } defaultProviderId
                && !string.Equals(defaultProviderId, defaultDefinition.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The configured default provider and model do not match.");
            }
        }

        // A provider default cannot select a model on its own.
        else if (!string.IsNullOrWhiteSpace(configuration.DefaultProviderId))
        {
            throw new InvalidOperationException("A default provider requires a default model id.");
        }
    }

    /// <summary>Typed immutable configuration snapshot.</summary>
    public ModelProviderCatalogConfiguration Configuration { get; }

    /// <summary>Existing host-owned selection catalog.</summary>
    public ConfiguredModelCatalog ModelCatalog { get; }

    /// <summary>Configured default model id.</summary>
    public ModelProfileId? DefaultModelId { get; }

    /// <summary>Enabled provider/model bindings in immutable catalog order.</summary>
    public IReadOnlyList<ConfiguredModelDefinition> Definitions => _definitions.Values.ToArray();

    /// <summary>Gets the compiled binding for a selected profile.</summary>
    public ConfiguredModelDefinition Get(ModelProfileId profileId)
    {
        // Return only enabled profiles captured in this catalog.
        return _definitions.TryGetValue(profileId, out var definition)
            ? definition
            : throw new KeyNotFoundException($"Model profile '{profileId.Value:D}' is not configured.");
    }

    /// <inheritdoc />
    public ModelStreamRequest Prepare(ModelStreamRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Leave unresolved requests unchanged for the normal selection path.
        if (request.ResolvedProfileId is not { } profileId)
        {
            return request;
        }

        var definition = Get(profileId);
        return ModelRequestPreparation.Apply(definition, request);
    }
}

/// <summary>Secret-free diagnostic emitted while constructing a provider catalog snapshot.</summary>
public sealed record ModelProviderCatalogDiagnostic(
    string Kind,
    string Message);

/// <summary>Bounded shared HTTP transport settings loaded through normal configuration layering.</summary>
public sealed record ModelHttpTransportOptions
{
    /// <summary>Gets the maximum age of a pooled connection before DNS-aware recycling.</summary>
    public TimeSpan PooledConnectionLifetime { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets how long an unused pooled connection remains available.</summary>
    public TimeSpan PooledConnectionIdleTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets the maximum duration allowed to establish a transport connection.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the maximum concurrent connections allowed for one endpoint.</summary>
    public int MaxConnectionsPerServer { get; init; } = 16;

    /// <summary>Loads and validates transport settings from the effective layered configuration.</summary>
    public static ModelHttpTransportOptions Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Read pooled connection settings and the handler deadline.
        var pooledLifetimeSeconds = ReadPositive(configuration, "model:http:pooledConnectionLifetimeSeconds", 900);
        var pooledIdleSeconds = ReadPositive(configuration, "model:http:pooledConnectionIdleTimeoutSeconds", 120);
        const int maximumConnectTimeoutSeconds = int.MaxValue / 1000;
        var connectTimeoutSeconds = configuration.GetValue("model:http:connectTimeoutSeconds", 30);

        // Keep the deadline within the HTTP handler range while permitting zero.
        if (connectTimeoutSeconds is < 0 or > maximumConnectTimeoutSeconds)
        {
            throw new InvalidOperationException($"Configuration 'model:http:connectTimeoutSeconds' must be between 0 and {maximumConnectTimeoutSeconds} seconds (the HTTP handler's 32-bit millisecond limit); zero disables the timeout.");
        }

        // Materialize validated transport values for the shared client.
        var maxConnectionsPerServer = ReadPositive(configuration, "model:http:maxConnectionsPerServer", 16);
        return new ModelHttpTransportOptions
        {
            PooledConnectionLifetime = TimeSpan.FromSeconds(pooledLifetimeSeconds),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(pooledIdleSeconds),
            ConnectTimeout = connectTimeoutSeconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(connectTimeoutSeconds),
            MaxConnectionsPerServer = maxConnectionsPerServer,
        };
    }

    private static int ReadPositive(
        IConfiguration configuration,
        string key,
        int defaultValue)
    {
        var value = configuration.GetValue(key, defaultValue);

        // Reject nonpositive values for settings without a disabled state.
        if (value <= 0)
        {
            throw new InvalidOperationException(
                $"Configuration '{key}' must be positive.");
        }

        return value;
    }
}

/// <summary>Provides the catalog files used for presence checks and bounded layer reads.</summary>
public interface IModelProviderCatalogFiles
{
    /// <summary>Checks whether the optional catalog exists.</summary>
    bool Exists(string path);

    /// <summary>Reports the file size before allocating the catalog payload.</summary>
    long GetLength(string path);

    /// <summary>Reads the UTF-8 catalog payload.</summary>
    byte[] ReadAllBytes(string path);
}

/// <summary>Loads and deterministically merges bounded user and repository provider catalogs.</summary>
public static class ModelProviderConfigurationLoader
{
    private static readonly HashSet<string> CredentialPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "apiKey",
        "authorization",
        "bearerToken",
        "credential",
        "credentials",
        "password",
        "secret",
        "token",
    };

    /// <summary>Reads catalogs from the local filesystem.</summary>
    public static IModelProviderCatalogFiles LocalFiles { get; } = new LocalCatalogFiles();

    /// <summary>Loads optional normalized catalog paths into one immutable effective catalog.</summary>
    public static EffectiveModelProviderCatalog Load(
        string userCatalogPath,
        string repositoryCatalogPath,
        ModelProviderRegistry registry,
        ModelProviderCatalogLimits? limits = null,
        bool enforceHttps = true,
        bool includeRepository = true,
        Action<ModelProviderCatalogDiagnostic>? observeDiagnostic = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userCatalogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryCatalogPath);
        ArgumentNullException.ThrowIfNull(registry);

        // Require normalized absolute paths before descriptor loading.
        if (!Path.IsPathFullyQualified(userCatalogPath)
            || !Path.IsPathFullyQualified(repositoryCatalogPath))
        {
            throw new ArgumentException("Model provider catalog paths must be normalized absolute paths.");
        }

        // Load inert descriptors before creating the selectable catalog.
        var configuration = LoadDescriptor(
            userCatalogPath,
            repositoryCatalogPath,
            registry,
            limits,
            includeRepository,
            observeDiagnostic);
        return Materialize(configuration, registry, enforceHttps, observeDiagnostic, limits);
    }

    /// <summary>
    /// Loads, merges, bounds, and allowlist-deserializes a catalog before provider-specific metadata hydration.
    /// The returned descriptor is inert configuration and must be materialized before selection or dispatch.
    /// </summary>
    public static ModelProviderCatalogConfiguration LoadDescriptor(
        string userCatalogPath,
        string repositoryCatalogPath,
        ModelProviderRegistry registry,
        ModelProviderCatalogLimits? limits = null,
        bool includeRepository = true,
        Action<ModelProviderCatalogDiagnostic>? observeDiagnostic = null) =>
        LoadDescriptor(LocalFiles, userCatalogPath, repositoryCatalogPath, registry, limits, includeRepository, observeDiagnostic);

    /// <summary>Loads the requested layers from the supplied file source before provider hydration.</summary>
    public static ModelProviderCatalogConfiguration LoadDescriptor(
        IModelProviderCatalogFiles files,
        string userCatalogPath,
        string repositoryCatalogPath,
        ModelProviderRegistry registry,
        ModelProviderCatalogLimits? limits = null,
        bool includeRepository = true,
        Action<ModelProviderCatalogDiagnostic>? observeDiagnostic = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userCatalogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryCatalogPath);
        ArgumentNullException.ThrowIfNull(registry);

        // Require normalized absolute paths before reading either layer.
        if (!Path.IsPathFullyQualified(userCatalogPath)
            || !Path.IsPathFullyQualified(repositoryCatalogPath))
        {
            throw new ArgumentException("Model provider catalog paths must be normalized absolute paths.");
        }

        // Validate resource limits and read only the requested existing layers.
        limits ??= new ModelProviderCatalogLimits();
        limits.Validate();
        ArgumentNullException.ThrowIfNull(files);
        var user = files.Exists(userCatalogPath) ? ParseLayer(files, userCatalogPath, limits, "user") : null;
        var repository = includeRepository && files.Exists(repositoryCatalogPath)
            ? ParseLayer(files, repositoryCatalogPath, limits, "repository")
            : null;
        observeDiagnostic?.Invoke(new ModelProviderCatalogDiagnostic(
            "layers",
            $"Provider catalog layers discovered: user={user is not null}, repository={repository is not null}."));

        // Merge discovered layers before final tree validation and allowlisted deserialization.
        var effective = user is null
            ? repository?.DeepClone().AsObject() ?? new JsonObject
            {
                ["schemaVersion"] = 1,
                ["providers"] = new JsonArray(),
            }
            : repository is null
                ? user.DeepClone().AsObject()
                : MergeObjects(user, repository, "$", limits, registry);
        ValidateTree(effective, limits, "effective");

        // Deserialize only after the merged tree passes safety checks.
        try
        {
            return effective.Deserialize<ModelProviderCatalogConfiguration>(registry.CreateSerializerOptions())
                ?? throw new InvalidOperationException("The effective model provider catalog is empty.");
        }

        // Translate serializer failures without exposing catalog payloads.
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"The effective model provider catalog is invalid at '{exception.Path ?? "$"}'.",
                exception);
        }
    }

    /// <summary>Applies a bounded repository layer to fully hydrated trusted definitions before final materialization.</summary>
    public static ModelProviderCatalogConfiguration ApplyRepositoryOverrides(
        ModelProviderCatalogConfiguration trusted,
        string repositoryCatalogPath,
        ModelProviderRegistry registry,
        ModelProviderCatalogLimits? limits = null) =>
        ApplyRepositoryOverrides(LocalFiles, trusted, repositoryCatalogPath, registry, limits);

    /// <summary>Applies repository policy from the supplied file source after trusted hydration.</summary>
    public static ModelProviderCatalogConfiguration ApplyRepositoryOverrides(
        IModelProviderCatalogFiles files,
        ModelProviderCatalogConfiguration trusted,
        string repositoryCatalogPath,
        ModelProviderRegistry registry,
        ModelProviderCatalogLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(trusted);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryCatalogPath);

        // Confine override loading to an explicit absolute catalog path.
        if (!Path.IsPathFullyQualified(repositoryCatalogPath))
        {
            throw new ArgumentException("Repository catalog path must be absolute.", nameof(repositoryCatalogPath));
        }

        limits ??= new ModelProviderCatalogLimits();
        limits.Validate();
        ArgumentNullException.ThrowIfNull(files);

        // Preserve trusted definitions when no repository override exists.
        if (!files.Exists(repositoryCatalogPath))
        {
            return trusted;
        }

        // Serialize trusted definitions as inert data before merging overrides.
        var options = registry.CreateSerializerOptions();
        options.IgnoreReadOnlyProperties = true;
        var inherited = JsonSerializer.SerializeToNode(trusted, options)?.AsObject()
            ?? throw new InvalidOperationException("Trusted catalog serialization failed.");
        var overrides = ParseLayer(files, repositoryCatalogPath, limits, "repository");
        var effective = MergeObjects(inherited, overrides, "$", limits, registry);
        ValidateTree(effective, limits, "effective");

        // Deserialize the validated merged override through the same allowlist.
        try
        {
            return effective.Deserialize<ModelProviderCatalogConfiguration>(options)
                ?? throw new InvalidOperationException("The repository catalog is empty.");
        }

        // Report invalid overrides at the catalog boundary.
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The repository model override is invalid.", exception);
        }
    }

    /// <summary>Validates a fully hydrated descriptor and publishes its immutable effective catalog.</summary>
    public static EffectiveModelProviderCatalog Materialize(
        ModelProviderCatalogConfiguration configuration,
        ModelProviderRegistry registry,
        bool enforceHttps = true,
        Action<ModelProviderCatalogDiagnostic>? observeDiagnostic = null,
        ModelProviderCatalogLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(registry);
        limits ??= new();
        limits.Validate();

        // Recheck hydrated provider and model counts before publishing selection state.
        if (configuration.Providers.Count > limits.MaximumProviders
            || configuration.Providers.Any(provider => provider.Models.Count > limits.MaximumModelsPerProvider)
            || configuration.Providers.Sum(provider => (long)provider.Models.Count) > limits.MaximumModels)
        {
            throw new InvalidOperationException("The hydrated provider catalog exceeds model resource limits.");
        }

        // Publish the validated catalog and emit size-only diagnostics.
        var catalog = new EffectiveModelProviderCatalog(configuration, registry, enforceHttps);
        var disabledProviders = configuration.Providers.Count(provider => !provider.Enabled);
        var disabledModels = configuration.Providers.Sum(provider => provider.Models.Count(model => !model.Enabled));
        var diagnosticMessage = $"Effective provider catalog contains {configuration.Providers.Count} providers, "
            + $"{catalog.ModelCatalog.Profiles.Count} selectable models, {disabledProviders} disabled providers, "
            + $"and {disabledModels} disabled models; default provider='{configuration.DefaultProviderId ?? "none"}', "
            + $"default model='{configuration.DefaultModelId?.Value.ToString("D") ?? "none"}'.";
        observeDiagnostic?.Invoke(new ModelProviderCatalogDiagnostic("effective", diagnosticMessage));
        return catalog;
    }

    private static JsonObject ParseLayer(
        IModelProviderCatalogFiles files,
        string path,
        ModelProviderCatalogLimits limits,
        string layerName)
    {
        // Bound allocation before reading untrusted catalog bytes.
        if (files.GetLength(path) > limits.MaximumFileBytes)
        {
            throw new InvalidOperationException(
                $"The {layerName} model provider catalog exceeds the configured byte limit.");
        }

        // Parse inert JSON and validate its complete tree.
        var bytes = files.ReadAllBytes(path);
        try
        {
            var node = JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions
            {
                MaxDepth = limits.MaximumDepth,
            });
            var root = node as JsonObject
                ?? throw new InvalidOperationException($"The {layerName} model provider catalog root must be an object.");
            ValidateTree(root, limits, layerName);
            return root;
        }

        // Translate malformed JSON at the owning catalog layer.
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"The {layerName} model provider catalog contains invalid JSON.",
                exception);
        }
    }

    private static void ValidateTree(JsonObject root, ModelProviderCatalogLimits limits, string layerName)
    {
        // Prepare an explicit bounded-depth walk over inert JSON nodes.
        var pending = new Stack<(JsonNode Node, int Depth, string Path)>();
        pending.Push((root, 1, "$"));

        // Validate every reachable node before catalog deserialization.
        while (pending.Count > 0)
        {
            (var node, var depth, var path) = pending.Pop();

            // Reject nesting beyond the configured parser envelope.
            if (depth > limits.MaximumDepth)
            {
                throw new InvalidOperationException($"The {layerName} catalog exceeds the nesting limit at '{path}'.");
            }

            // Validate object size, property identities, and credential policy.
            if (node is JsonObject item)
            {
                // Limit settings per object before examining its properties.
                if (item.Count > limits.MaximumPropertiesPerObject)
                {
                    throw new InvalidOperationException($"The {layerName} catalog has too many settings at '{path}'.");
                }

                var propertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Check each property and queue its nonnull value.
                foreach ((var name, var value) in item)
                {
                    // Reject duplicate property names under case-insensitive catalog rules.
                    if (!propertyNames.Add(name))
                    {
                        throw new InvalidOperationException(
                            $"The {layerName} catalog contains duplicate property '{name}' at '{path}'.");
                    }

                    // Bound property-name storage.
                    if (name.Length > limits.MaximumStringLength)
                    {
                        throw new InvalidOperationException($"The {layerName} catalog contains an excessive property name.");
                    }

                    // Distinguish allowed secret references from inline credentials.
                    var isSecretReference = string.Equals(
                        name,
                        "secretKeyReference",
                        StringComparison.OrdinalIgnoreCase);
                    var isCredentialName = CredentialPropertyNames.Contains(name)
                        || name.EndsWith("ApiKey", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Authorization", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Credential", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Password", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Secret", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Token", StringComparison.OrdinalIgnoreCase);

                    // Reject inline credentials without resolving any secret.
                    if (!isSecretReference && isCredentialName)
                    {
                        throw new InvalidOperationException(
                            $"Inline credential setting '{name}' is not permitted in the {layerName} catalog.");
                    }

                    // Visit only populated property values.
                    if (value is not null)
                    {
                        pending.Push((value, depth + 1, path + "." + name));
                    }
                }
            }

            // Visit array members in the same depth envelope.
            else if (node is JsonArray array)
            {
                // Queue each populated array member with its diagnostic path.
                for (var index = 0; index < array.Count; index++)
                {
                    // Skip null members during the safety walk.
                    if (array[index] is { } child)
                    {
                        pending.Push((child, depth + 1, $"{path}[{index}]"));
                    }
                }
            }

            // Bound text values independently of object property names.
            else if (node is JsonValue value
                && value.TryGetValue<string>(out var text)
                && text is not null
                && text.Length > limits.MaximumStringLength)
            {
                throw new InvalidOperationException($"The {layerName} catalog contains an excessive string at '{path}'.");
            }
        }

        // Check catalog identities and aggregate counts after the generic JSON safety walk.
        var providers = GetArray(root, "providers") ?? [];

        // Reject excess providers before checking their models.
        if (providers.Count > limits.MaximumProviders)
        {
            throw new InvalidOperationException($"The {layerName} catalog exceeds the provider-count limit.");
        }

        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modelIds = new HashSet<Guid>();
        var modelCount = 0;

        // Validate provider identities and aggregate model counts.
        foreach (var providerNode in providers)
        {
            var provider = providerNode as JsonObject
                ?? throw new InvalidOperationException($"The {layerName} catalog contains a non-object provider.");
            var providerId = GetRequiredString(provider, "id", layerName + " provider");

            // Reject duplicate provider identities in this layer.
            if (!providerIds.Add(providerId))
            {
                throw new InvalidOperationException($"Duplicate provider id '{providerId}' in the {layerName} catalog.");
            }

            var models = GetArray(provider, "models") ?? [];

            // Enforce the per-provider model allowance.
            if (models.Count > limits.MaximumModelsPerProvider)
            {
                throw new InvalidOperationException(
                    $"Provider '{providerId}' exceeds the models-per-provider limit.");
            }

            modelCount += models.Count;

            // Validate every model identity before accepting the layer.
            foreach (var modelNode in models)
            {
                var model = modelNode as JsonObject
                    ?? throw new InvalidOperationException(
                        $"Provider '{providerId}' contains a non-object model in the {layerName} catalog.");
                var modelIdText = GetRequiredString(model, "id", layerName + " model");

                // Require stable GUID model identities.
                if (!Guid.TryParse(modelIdText, out var modelId))
                {
                    throw new InvalidOperationException(
                        $"Model id '{modelIdText}' in the {layerName} catalog is not a GUID.");
                }

                // Reject duplicate model identities across this layer.
                if (!modelIds.Add(modelId))
                {
                    throw new InvalidOperationException(
                        $"Duplicate model id '{modelId:D}' in the {layerName} catalog.");
                }
            }
        }

        // Enforce the aggregate model allowance after all providers are counted.
        if (modelCount > limits.MaximumModels)
        {
            throw new InvalidOperationException($"The {layerName} catalog exceeds the aggregate model-count limit.");
        }
    }

    private static JsonObject MergeObjects(
        JsonObject inherited,
        JsonObject overrides,
        string path,
        ModelProviderCatalogLimits limits,
        ModelProviderRegistry registry)
    {
        // Clone inherited data so merging cannot mutate the trusted source.
        var result = inherited.DeepClone().AsObject();

        // Apply each override using case-insensitive catalog property identities.
        foreach ((var overrideName, var overrideValue) in overrides)
        {
            var existing = result
                .FirstOrDefault(item => string.Equals(item.Key, overrideName, StringComparison.OrdinalIgnoreCase));
            var resultName = existing.Key ?? overrideName;
            var inheritedValue = existing.Key is null ? null : existing.Value;

            // Merge nested objects without losing inherited settings.
            if (overrideValue is JsonObject overrideObject && inheritedValue is JsonObject inheritedObject)
            {
                result[resultName] = MergeObjects(inheritedObject, overrideObject, path + "." + overrideName, limits, registry);
            }

            // Merge provider and model arrays by stable identity.
            else if (overrideValue is JsonArray overrideArray
                && inheritedValue is JsonArray inheritedArray
                && (string.Equals(overrideName, "providers", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(overrideName, "models", StringComparison.OrdinalIgnoreCase)))
            {
                result[resultName] = MergeKeyedArray(
                    inheritedArray,
                    overrideArray,
                    path + "." + overrideName,
                    limits,
                    registry);
            }

            // Replace scalar values and arrays without keyed catalog semantics.
            else
            {
                result[resultName] = overrideValue?.DeepClone();
            }
        }

        return result;
    }

    private static JsonArray MergeKeyedArray(
        JsonArray inherited,
        JsonArray overrides,
        string path,
        ModelProviderCatalogLimits limits,
        ModelProviderRegistry registry)
    {
        // Clone entries and prepare their stable identity index.
        var result = new JsonArray([.. inherited.Select(item => item?.DeepClone())]);
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Index inherited entries before processing repository overrides.
        for (var index = 0; index < result.Count; index++)
        {
            var item = result[index] as JsonObject
                ?? throw new InvalidOperationException($"Catalog entry at '{path}[{index}]' must be an object.");
            positions.Add(GetRequiredString(item, "id", path), index);
        }

        // Match overrides by stable identity, appending only explicitly typed new entries.
        foreach (var overrideNode in overrides)
        {
            var overrideItem = overrideNode as JsonObject
                ?? throw new InvalidOperationException($"Catalog override at '{path}' must be an object.");
            var id = GetRequiredString(overrideItem, "id", path);

            // Require an explicit type before adding a new catalog entry.
            if (!positions.TryGetValue(id, out var position))
            {
                GetRequiredString(overrideItem, "type", path + "['" + id + "']");
                positions.Add(id, result.Count);
                result.Add(overrideItem.DeepClone());
                continue;
            }

            // Read the inherited type before applying entry-specific restrictions.
            var inheritedItem = result[position]?.AsObject()
                ?? throw new InvalidOperationException($"Inherited catalog entry '{id}' is invalid.");
            var inheritedType = GetRequiredString(inheritedItem, "type", path + "['" + id + "']");
            var overrideType = GetString(overrideItem, "type");

            // Prevent overrides from changing the compiled descriptor type.
            if (overrideType is not null
                && !string.Equals(inheritedType, overrideType, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Catalog override for '{id}' cannot change type '{inheritedType}' to '{overrideType}'.");
            }

            // Protect provider protocol settings on inherited model entries.
            if (path.EndsWith(".models", StringComparison.OrdinalIgnoreCase))
            {
                // Compare each provider-declared protected setting.
                foreach (var name in registry.Get(inheritedType).RepositoryProtectedModelProperties)
                {
                    // Check only settings explicitly supplied by this override.
                    if (TryGetPropertyValue(overrideItem, name, out var replacement))
                    {
                        _ = TryGetPropertyValue(inheritedItem, name, out var original);

                        // Reject any changed protected protocol value.
                        if (!JsonNode.DeepEquals(original, replacement))
                        {
                            throw new InvalidOperationException($"Repository catalog cannot change inherited provider protocol setting '{name}'.");
                        }
                    }
                }
            }

            // Keep inherited reasoning compatibility authority unchanged.
            if (path.EndsWith(".models", StringComparison.OrdinalIgnoreCase)
                && TryGetPropertyValue(overrideItem, "reasoningCompatibility", out var overrideReasoningNode))
            {
                _ = TryGetPropertyValue(
                    inheritedItem,
                    "reasoningCompatibility",
                    out var inheritedReasoningNode);
                var inheritedReasoning = inheritedReasoningNode as JsonObject;
                var overrideReasoning = overrideReasoningNode as JsonObject;

                // Prevent repository layers from adding or removing compatibility metadata.
                if ((inheritedReasoning is null) != (overrideReasoning is null))
                {
                    throw new InvalidOperationException(
                        $"Repository catalog cannot add or remove reasoning compatibility for inherited model '{id}'.");
                }

                // Merge directly when neither layer has a compatibility object.
                if (inheritedReasoning is null || overrideReasoning is null)
                {
                    result[position] = MergeObjects(inheritedItem, overrideItem, path + "['" + id + "']", limits, registry);
                    continue;
                }

                // Compare compatibility version and mode independently of other model policy.
                var inheritedVersion = GetInt32(inheritedReasoning, "schemaVersion");
                var overrideVersion = GetInt32(overrideReasoning, "schemaVersion");
                var inheritedMode = GetString(inheritedReasoning, "mode");
                var overrideMode = GetString(overrideReasoning, "mode");

                // Reject changes to the inherited compatibility protocol.
                if ((overrideVersion is not null && overrideVersion != inheritedVersion)
                    || (overrideMode is not null
                        && !string.Equals(inheritedMode, overrideMode, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"Repository catalog cannot change reasoning compatibility mode or version for inherited model '{id}'.");
                }
            }

            // Preserve inherited connection and authentication settings for credentialed providers.
            if (string.Equals(path, "$.providers", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(GetString(inheritedItem, "secretKeyReference")))
            {
                // Allow only repository-mutable provider properties to change.
                foreach ((var name, var value) in overrideItem)
                {
                    var isRepositoryMutableProperty = string.Equals(name, "id", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "type", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "name", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "enabled", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "models", StringComparison.OrdinalIgnoreCase);
                    var inheritedValue = inheritedItem
                        .FirstOrDefault(property => string.Equals(
                            property.Key,
                            name,
                            StringComparison.OrdinalIgnoreCase))
                        .Value;

                    // Reject changed connection and authentication values.
                    if (!isRepositoryMutableProperty && !JsonNode.DeepEquals(inheritedValue, value))
                    {
                        throw new InvalidOperationException(
                            $"Repository catalog cannot override provider connection or authentication setting "
                            + $"'{name}' for inherited credentialed provider '{id}'.");
                    }
                }
            }

            // Apply the validated override without changing the inherited entry.
            result[position] = MergeObjects(inheritedItem, overrideItem, path + "['" + id + "']", limits, registry);
        }

        return result;
    }

    private static bool TryGetPropertyValue(JsonObject item, string name, out JsonNode? value)
    {
        // Resolve property names using the catalog case-insensitive policy.
        foreach ((var propertyName, var propertyValue) in item)
        {
            // Return the first exact catalog identity match.
            if (string.Equals(propertyName, name, StringComparison.OrdinalIgnoreCase))
            {
                value = propertyValue;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static int? GetInt32(JsonObject item, string name)
    {
        var node = item
            .FirstOrDefault(property => string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            .Value;

        // Return only integer values and leave other node kinds absent.
        return node is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : null;
    }

    private static JsonArray? GetArray(JsonObject item, string name)
    {
        var node = item
            .FirstOrDefault(property => string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            .Value;
        return node as JsonArray;
    }

    private static string GetRequiredString(JsonObject item, string name, string location)
    {
        // Require a populated string for catalog identity fields.
        return GetString(item, name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Catalog entry at '{location}' is missing required '{name}'.");
    }

    private static string? GetString(JsonObject item, string name)
    {
        var node = item
            .FirstOrDefault(property => string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            .Value;

        // Return only string values and leave other node kinds absent.
        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
    }

    /// <summary>Serializes stable model identifiers as GUID strings.</summary>
    internal sealed class ModelProfileIdJsonConverter : JsonConverter<ModelProfileId>
    {
        /// <inheritdoc />
        public override ModelProfileId Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            var value = reader.GetString();

            // Reject model identities that are not GUID strings.
            return Guid.TryParse(value, out var id)
                ? new ModelProfileId(id)
                : throw new JsonException("Model id must be a GUID.");
        }

        /// <inheritdoc />
        public override void Write(
            Utf8JsonWriter writer,
            ModelProfileId value,
            JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.Value);
        }
    }

    private sealed class LocalCatalogFiles : IModelProviderCatalogFiles
    {
        public bool Exists(string path) => File.Exists(path);

        public long GetLength(string path) => new FileInfo(path).Length;

        public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);
    }
}
