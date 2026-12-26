namespace Threadsmith.App;

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Models.Anthropic;
using Threadsmith.Models.OpenAiCodex;
using Threadsmith.Models.OpenAiCompatible;
using Threadsmith.Models.OpenAiCompatible.OpenRouter;
using Threadsmith.Tools;

/// <summary>Composes model catalogs, provider dispatch, startup selection, and the shared HTTP transport.</summary>
internal static class ModelComposition
{
    private static readonly TimeSpan CodexStartupTokenTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Creates model services for legacy composition tests using the former store boundary.</summary>
    internal static Task<ModelServices> CreateAsync(
        IConfiguration configuration,
        ConfigurationPaths paths,
        ConfigurationSecretStore secretStore,
        ILoggerFactory loggerFactory,
        string? rawModelLogPath = null)
    {
        return CreateAsync(configuration, paths, new LegacySecretStoreResolver(secretStore), loggerFactory, rawModelLogPath);
    }

    /// <summary>Creates either configured compiled providers or the deterministic offline provider.</summary>
    internal static async Task<ModelServices> CreateAsync(
        IConfiguration configuration,
        ConfigurationPaths paths,
        ISecretResolver secretResolver,
        ILoggerFactory loggerFactory,
        string? rawModelLogPath = null,
        IConfiguration? trustedConfiguration = null,
        IImageArtifactStore? images = null,
        SemanticStartupProgress? startupProgress = null,
        CancellationToken cancellationToken = default)
    {
        // Validate composition inputs and retain an owned trusted configuration only when needed.
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(secretResolver);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        var progress = startupProgress ?? new SemanticStartupProgress();
        using var composition = progress.Begin("models", "Model services", cancellationToken: cancellationToken);
        var effectiveTrustedConfiguration = trustedConfiguration ?? ConfigurationBootstrap.BuildTrusted(paths);
        using var ownedTrustedConfiguration = trustedConfiguration is null
            ? effectiveTrustedConfiguration as IDisposable
            : null;
        trustedConfiguration = effectiveTrustedConfiguration;

        // Validate explicit raw logging before opening or rotating any request-content log.
        var validatedRawModelLogPath = await ValidateRawModelLogPathAsync(
            paths.RepositoryRoot,
            rawModelLogPath,
            cancellationToken).ConfigureAwait(false);
        var modelExchangeLog = string.IsNullOrWhiteSpace(validatedRawModelLogPath)
            ? null
            : new JsonlModelExchangeLog(validatedRawModelLogPath, async (archivePath, token) =>
                _ = await ValidateRawModelLogPathAsync(paths.RepositoryRoot, archivePath, token).ConfigureAwait(false));

        // Rotate the log only when logging is enabled.
        if (modelExchangeLog is not null)
        {
            await modelExchangeLog.RotateAsync(cancellationToken).ConfigureAwait(false);
        }

        // One application-lifetime pool follows Microsoft's HttpClient guidance. Profile cancellation owns
        // request deadlines, while bounded handler settings refresh DNS and constrain connection resources.
        var transportOptions = ModelHttpTransportOptions.Load(configuration);
        var codexTimeoutSeconds = LoadCodexTimeoutSeconds(trustedConfiguration);
        var requestPriorityTier = LoadCodexPriorityTier(trustedConfiguration);
        var httpClient = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = transportOptions.PooledConnectionLifetime,
            PooledConnectionIdleTimeout = transportOptions.PooledConnectionIdleTimeout,
            ConnectTimeout = transportOptions.ConnectTimeout,
            MaxConnectionsPerServer = transportOptions.MaxConnectionsPerServer,
            UseCookies = false,
            AllowAutoRedirect = false,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        // Retain transport and OAuth ownership until a complete service result can take over.
        OpenAiCodexOAuthManager? codexOAuth = null;
        try
        {
            // Load ordinary and trusted catalogs through the same compiled provider registry.
            var openAiRegistration = new OpenAiCompatibleProviderRegistration();
            var codexRegistration = new OpenAiCodexProviderRegistration { RequestPriorityTier = requestPriorityTier };
            var anthropicRegistration = new AnthropicProviderRegistration();
            var registry = new ModelProviderRegistry([openAiRegistration, codexRegistration, anthropicRegistration, new OpenRouterProviderRegistration()]);
            var userDirectory = Path.GetDirectoryName(paths.UserConfiguration)
                ?? throw new InvalidOperationException("The user configuration path has no parent directory.");
            var storage = new CatalogStorage(ModelProviderConfigurationLoader.LocalFiles, userDirectory, TimeProvider.System);
            var (effectiveCatalog, trustedCatalog) = await progress.RunAsync("models.catalogs", "Model configuration and catalogs", token => LoadCatalogsAsync(configuration, trustedConfiguration, paths, openAiRegistration, registry, loggerFactory, secretResolver, httpClient, progress, storage, token), cancellationToken).ConfigureAwait(false);

            // Reject catalog declarations of the host-owned provider.
            if (effectiveCatalog?.Configuration.Providers.Any(
                provider => provider is OpenAiCodexProviderConfiguration) == true)
            {
                throw new InvalidOperationException(
                    "The openai-codex provider is host-owned and cannot be declared by user or repository catalogs.");
            }

            // Bound optional Codex credential acquisition and read its user-owned catalog cache.
            codexOAuth = new OpenAiCodexOAuthManager(
                httpClient,
                Path.Combine(userDirectory, "credentials", "openai-codex.json"));
            var codexCache = new OpenAiCodexCatalogCache(
                Path.Combine(userDirectory, "openai-codex-models.json"));
            using var codexStartupToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            codexStartupToken.CancelAfter(CodexStartupTokenTimeout);
            using var credentials = progress.Begin("models.credentials", "Model credentials", cancellationToken: cancellationToken);
            var codexAccessToken = await GetOptionalCodexAccessTokenAsync(
                codexOAuth.GetAccessTokenAsync,
                loggerFactory.CreateLogger("Threadsmith.Models.OpenAiCodex.Startup"),
                credentials,
                codexStartupToken.Token,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            credentials?.Complete();
            var codexConfiguration = codexAccessToken is null
                ? null
                : await codexCache.LoadAsync(codexStartupToken.Token).ConfigureAwait(false);

            // Refresh stale capability metadata only when authenticated cached models require it.
            using var refresh = progress.Begin("models.codex.refresh", "Codex catalog refresh", cancellationToken: cancellationToken);

            // Refresh only authenticated models with incomplete capabilities.
            if (codexConfiguration is not null && codexAccessToken is not null
                && (codexConfiguration.RequiresCapabilityRefresh || (requestPriorityTier
                    && codexConfiguration.Models.Cast<OpenAiCodexModelConfiguration>().Any(model => model.SupportsPriorityTier is null))))
            {
                var catalogClient = new OpenAiCodexCatalogClient(httpClient);
                codexConfiguration = await RefreshCodexCatalogAsync(
                    codexConfiguration,
                    token => catalogClient.DiscoverAsync(codexAccessToken, cancellationToken: token),
                    codexCache.SaveAsync,
                    loggerFactory.CreateLogger("Threadsmith.Models.OpenAiCodex.Startup"),
                    refresh,
                    codexStartupToken.Token,
                    cancellationToken).ConfigureAwait(false);
            }

            // Mark the refresh as unnecessary when cached capabilities suffice.
            else
            {
                refresh?.Skip();
            }

            // Add authenticated Codex models as host-owned entries in both catalog views.
            if (codexConfiguration is not null)
            {
                codexConfiguration = codexConfiguration with
                {
                    Models = codexConfiguration.Models
                        .Select(model => ApplyCodexContentConfiguration(model, trustedConfiguration) with { TimeoutSeconds = codexTimeoutSeconds })
                        .ToArray(),
                };
                var enforceHttps = configuration.GetValue("model:enforceModelEndpointHttps", true);
                effectiveCatalog = AddHostOwnedCodexProvider(
                    effectiveCatalog,
                    codexConfiguration,
                    registry,
                    enforceHttps);
                trustedCatalog = AddHostOwnedCodexProvider(
                    trustedCatalog,
                    codexConfiguration,
                    registry,
                    enforceHttps);
            }

            // Freeze model definitions and role routes before choosing the initial profile.
            var catalog = effectiveCatalog?.ModelCatalog
                ?? ModelProfileConfigurationLoader.Load(configuration);
            var roleModels = AgentRoleModelConfiguration.Load(trustedConfiguration, trustedCatalog, effectiveCatalog);

            // A configured catalog chooses a startup profile through the same host policy used at runtime.
            // An empty catalog deliberately retains the deterministic offline flow for local demonstrations.
            var preferredProfileId = effectiveCatalog?.DefaultModelId;
            var startupProfile = ResolveStartupProfile(configuration, catalog, effectiveCatalog?.DefaultModelId);

            // Create live provider routing when a startup model is available.
            if (startupProfile is not null)
            {
                var isNamedDefault = string.Equals(
                    startupProfile.Name,
                    configuration["model:defaultProfile"],
                    StringComparison.OrdinalIgnoreCase);

                // A policy fallback is display state only; explicit defaults are persistent request preferences.
                preferredProfileId = effectiveCatalog?.DefaultModelId is not null || isNamedDefault
                    ? startupProfile.Id
                    : null;
                var configuredProviders = effectiveCatalog
                    ?? throw new InvalidOperationException("Selectable models require a compiled provider catalog.");
                var preferences = new SessionModelPreferences(
                    startupProfile.Id,
                    startupProfile.DefaultReasoningLevel);
                var activeModels = new ActiveModelSelectionService(
                    configuredProviders,
                    preferences,
                    paths.RepositoryConfiguration,
                    trustedConfiguration.GetValue("repository:configurationBytes", 1024 * 1024));

                // Share provider construction while preserving each route's required credential trust.
                var anthropicSecretReferences = configuredProviders.Configuration.Providers.OfType<AnthropicProviderConfiguration>()
                    .Select(item => item.SecretKeyReference).ToHashSet(StringComparer.OrdinalIgnoreCase);

                // Bind credential resolution and refresh to the selected trust level.
                ConfiguredModelProvider CreateConfiguredProvider(
                    EffectiveModelProviderCatalog providerCatalog,
                    Func<ModelProfileId?> selectCurrentProfile,
                    SecretProviderTrust minimumSecretTrust) =>
                    new(
                        httpClient,
                        providerCatalog,
                        async (secretReference, cancellationToken) => string.Equals(
                            secretReference,
                            OpenAiCodexProviderRegistration.OAuthSecretReference,
                            StringComparison.Ordinal)
                                ? await codexOAuth.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false)
                                : await ResolveModelSecretAsync(
                                    secretResolver,
                                    secretReference,
                                    anthropicSecretReferences.Contains(secretReference) ? SecretProviderTrust.UserOwned : minimumSecretTrust,
                                    cancellationToken).ConfigureAwait(false),
                        selectCurrentProfile,
                        async (secretReference, rejectedSecret, cancellationToken) => string.Equals(
                            secretReference,
                            OpenAiCodexProviderRegistration.OAuthSecretReference,
                            StringComparison.Ordinal)
                                ? await codexOAuth.RefreshAccessTokenAsync(
                                    rejectedSecret,
                                    cancellationToken).ConfigureAwait(false)
                                : null,
                        images,
                        sanitizer: new Threadsmith.Telemetry.SecretOutputSanitizer());

                // Create ordinary session routing with optional process-owned exchange logging.
                var provider = CreateOptionalLoggingProvider(
                    CreateConfiguredProvider(
                        configuredProviders,
                        () => preferences.CurrentProfileId,
                        SecretProviderTrust.RepositoryOwned),
                    modelExchangeLog);

                // Keep auxiliary routing on repository-excluding definitions and trusted credentials.
                var trustedModelCatalog = trustedCatalog?.ModelCatalog
                    ?? new ConfiguredModelCatalog([]);
                var trustedProvider = trustedCatalog is null
                    ? provider
                    : CreateOptionalLoggingProvider(
                        CreateConfiguredProvider(
                            trustedCatalog,
                            static () => null,
                            SecretProviderTrust.UserOwned),
                        modelExchangeLog);
                composition?.Complete();
                return new ModelServices(
                        httpClient,
                        catalog,
                        provider,
                        activeModels.Current.Profile,
                        effectiveCatalog?.DefaultModelId,
                        activeModels.Current.Profile.Name,
                        preferences,
                        activeModels,
                        codexOAuth,
                        trustedModelCatalog,
                        trustedProvider,
                        roleModels)
                {
                    RawModelLog = modelExchangeLog,
                    CatalogMaintenance = effectiveCatalog is null ? null : new AnthropicCatalogMaintenance(
                            trustedCatalog?.Configuration.Providers.OfType<AnthropicProviderConfiguration>() ?? [],
                            (reference, token) => ResolveModelSecretAsync(secretResolver, reference, SecretProviderTrust.UserOwned, token),
                            httpClient,
                            userDirectory),
                };
            }

            // Preserve the deterministic offline flow when no configured startup model is available.
            var script = new ScriptedSession
            {
                Turns =
                [
                    new ScriptedTurn { Text = "Inspecting the request." },
                    new ScriptedTurn
                    {
                        ToolName = "list_files",
                        ArgumentsJson = "{\"path\":\".\",\"maximumEntries\":20}",
                    },
                    new ScriptedTurn
                    {
                        Text = "Scripted session complete.",
                        Usage = new ModelUsage(8, 6),
                    },
                ],
            };
            composition?.Complete();
            return new ModelServices(
                httpClient,
                catalog,
                CreateOptionalLoggingProvider(
                    new FakeModelProvider(script, TimeSpan.FromMilliseconds(25)),
                    modelExchangeLog),
                startupProfile: null,
                preferredProfileId: null,
                "Scripted demo (offline)",
                new SessionModelPreferences(),
                activeModels: null,
                roleModels: roleModels)
            {
                RawModelLog = modelExchangeLog,
                CatalogMaintenance = new AnthropicCatalogMaintenance(
                    trustedCatalog?.Configuration.Providers.OfType<AnthropicProviderConfiguration>() ?? [],
                    (reference, token) => ResolveModelSecretAsync(secretResolver, reference, SecretProviderTrust.UserOwned, token),
                    httpClient,
                    userDirectory),
            };
        }
        catch
        {
            // Ownership transfers only with a successful ModelServices result.
            codexOAuth?.Dispose();
            httpClient.Dispose();
            throw;
        }
    }

    /// <summary>Resolves the shared trusted compaction model and reasoning for main and child loops.</summary>
    internal static ModelProfile? ResolveActiveTurnCompactionProfile(
        IConfiguration trustedConfiguration,
        ConfiguredModelCatalog catalog)
    {
        // Validate the trusted configuration and catalog inputs.
        ArgumentNullException.ThrowIfNull(trustedConfiguration);
        ArgumentNullException.ThrowIfNull(catalog);

        // Optional reasoning is valid only alongside an explicit compaction profile identity.
        var configuredProfileId = trustedConfiguration["context:activeTurnCompaction:profileId"];
        var configuredReasoning = trustedConfiguration["context:activeTurnCompaction:reasoningLevel"];

        // Leave compaction on the active model when no override is set.
        if (configuredProfileId is null)
        {
            // Reject a reasoning override without a profile identity.
            if (configuredReasoning is not null)
            {
                throw new InvalidOperationException(
                    "Trusted context:activeTurnCompaction:reasoningLevel requires profileId.");
            }

            return null;
        }

        // Parse the configured identity and translate missing profiles into an actionable error.
        if (string.IsNullOrWhiteSpace(configuredProfileId)
            || !Guid.TryParse(configuredProfileId, out var profileGuid))
        {
            throw new InvalidOperationException(
                "Trusted context:activeTurnCompaction:profileId must be a valid model profile GUID.");
        }

        // Resolve the configured identity through the existing catalog.
        ModelProfile profile;

        // Translate missing profiles into a configuration error.
        try
        {
            profile = catalog.Get(new ModelProfileId(profileGuid));
        }
        catch (KeyNotFoundException exception)
        {
            throw new InvalidOperationException(
                "Trusted active-turn compaction configuration refers to a missing or disabled model profile.",
                exception);
        }

        // Apply a reasoning override only when the selected profile supports it.
        if (configuredReasoning is not null)
        {
            // Reject reasoning levels that the selected profile cannot use.
            if (!ReasoningLevel.TryParse(configuredReasoning, out var reasoning)
                || !profile.SupportsReasoningLevel(reasoning))
            {
                throw new InvalidOperationException(
                    "Trusted context:activeTurnCompaction:reasoningLevel must be supported by the selected profile.");
            }

            profile = profile with { DefaultReasoningLevel = reasoning };
        }

        // Require summary-workload streaming compatibility before exposing the compaction profile.
        var negotiation = ModelCapabilityNegotiator.Negotiate(
            profile,
            new ModelSelectionRequest
            {
                WorkloadClass = WorkloadClass.Summary,
                RequiredCapabilities = new ModelCapabilitySet { Streaming = true },
            });

        // Reject profiles that cannot perform the summary workload.
        if (!negotiation.IsCompatible)
        {
            throw new InvalidOperationException(
                $"Active-turn compaction profile '{profile.Name}' is incompatible: "
                + string.Join("; ", negotiation.RejectionReasons) + ".");
        }

        return profile;
    }

    /// <summary>Validates an explicit raw model exchange log path before any request content can be persisted.</summary>
    internal static async Task<string?> ValidateRawModelLogPathAsync(
        string repositoryRoot,
        string? rawModelLogPath,
        CancellationToken cancellationToken)
    {
        // An absent log path needs no validation or storage allocation.
        if (string.IsNullOrWhiteSpace(rawModelLogPath))
        {
            return null;
        }

        // Normalize explicit paths and accept destinations outside the repository directly.
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        var fullRepositoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var fullLogPath = Path.GetFullPath(rawModelLogPath);

        // Accept external destinations without repository index checks.
        if (!IsPathInsideDirectory(fullRepositoryRoot, fullLogPath))
        {
            return fullLogPath;
        }

        // Reject tracked or staged log paths, including indexed ancestors.
        var relative = Path.GetRelativePath(fullRepositoryRoot, fullLogPath).Replace('\\', '/');

        // Check the destination and each ancestor against the index.
        foreach (var indexPath in GetApplicableIndexPaths(relative))
        {
            var indexed = await RunGitAsync(
                fullRepositoryRoot,
                [
                    "ls-files",
                    "--stage",
                    "--",
                    ":(literal)" + indexPath,
                    ":(exclude,glob)" + indexPath + "/**",
                ],
                cancellationToken).ConfigureAwait(false);

            // Stop if the index state cannot be verified.
            if (indexed.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "Raw model exchange logging was requested for a repository path, "
                    + "but Git index state could not be verified.");
            }

            // Reject any tracked or staged destination or ancestor.
            if (!string.IsNullOrWhiteSpace(indexed.StandardOutput))
            {
                throw new InvalidOperationException(
                    "Raw model exchange logging was requested for a repository path that is tracked or staged. "
                    + "Choose an untracked Git-ignored path such as .inbox/model-exchange.jsonl.");
            }
        }

        // Repository-contained logs also require effective Git-ignore protection.
        var ignored = await RunGitAsync(
            fullRepositoryRoot,
            ["check-ignore", "--no-index", "-q", "--", relative],
            cancellationToken).ConfigureAwait(false);

        // Require ignore protection before storing request content.
        if (ignored.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "Raw model exchange logging was requested for a repository path that is not effectively Git-ignored. "
                + "Choose an ignored path such as .inbox/model-exchange.jsonl or update .gitignore first.");
        }

        return fullLogPath;
    }

    /// <summary>Recovers failures from the optional bounded Codex startup authentication attempt.</summary>
    internal static async Task<string?> GetOptionalCodexAccessTokenAsync(
        Func<CancellationToken, Task<string?>> getAccessTokenAsync,
        ILogger logger,
        SemanticStartupProgress.Operation? startupOperation,
        CancellationToken attemptCancellationToken,
        CancellationToken cancellationToken)
    {
        // Validate the optional authentication boundary.
        ArgumentNullException.ThrowIfNull(getAccessTokenAsync);
        ArgumentNullException.ThrowIfNull(logger);

        // Recover optional authentication failures without suppressing caller cancellation.
        try
        {
            return await getAccessTokenAsync(attemptCancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException
            or InvalidDataException
            or JsonException
            or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            startupOperation?.Fail("Authentication unavailable; continuing without Codex models.");
            logger.LogWarning(
                "Optional Codex authentication is unavailable during startup ({FailureType}); "
                + "continuing without Codex models.",
                exception.GetType().Name);
            return null;
        }
    }

    /// <summary>Refreshes live capabilities independently of optional cache persistence.</summary>
    internal static async Task<OpenAiCodexProviderConfiguration> RefreshCodexCatalogAsync(
        OpenAiCodexProviderConfiguration cached,
        Func<CancellationToken, Task<OpenAiCodexProviderConfiguration>> discoverAsync,
        Func<OpenAiCodexProviderConfiguration, CancellationToken, Task> saveAsync,
        ILogger logger,
        SemanticStartupProgress.Operation? progress,
        CancellationToken attemptCancellationToken,
        CancellationToken cancellationToken)
    {
        // Retain cached capabilities when bounded live discovery is unavailable.
        OpenAiCodexProviderConfiguration refreshed;
        try
        {
            refreshed = await discoverAsync(attemptCancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Fail("Refresh unavailable; using cached model capabilities.");
            logger.LogWarning("Codex capability refresh unavailable; using cached model capabilities.");
            return cached;
        }

        // Cache persistence is best-effort and cannot discard successfully refreshed capabilities.
        try
        {
            await saveAsync(refreshed, attemptCancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("Could not save the Codex capability cache; using refreshed capabilities for this session.");
        }

        // Complete the refresh only after honoring caller cancellation independently of cache failure.
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Complete();
        return refreshed;
    }

    /// <summary>Resolves a typed model credential only at the outbound provider boundary.</summary>
    internal static async Task<string?> ResolveModelSecretAsync(
        ISecretResolver secretResolver,
        string secretReference,
        SecretProviderTrust minimumTrust,
        CancellationToken cancellationToken)
    {
        // Describe the credential use and required trust at the outbound boundary.
        var request = new SecretResolutionRequest
        {
            Reference = SecretReference.Parse(secretReference),
            ComponentId = "models:provider",
            Purpose = "authenticate an outbound configured model request",
            MinimumTrust = minimumTrust,
        };

        // Reveal the resolved value only for this provider request.
        var result = await secretResolver.ResolveAsync(request, cancellationToken).ConfigureAwait(false);
        return result.Value?.Reveal();
    }

    /// <summary>Hydrates user-owned discovery once, then validates independent trusted and ordinary catalogs.</summary>
    internal static async Task<(EffectiveModelProviderCatalog? Ordinary, EffectiveModelProviderCatalog? Trusted)> LoadCatalogsAsync(
        IConfiguration configuration,
        IConfiguration trustedConfiguration,
        ConfigurationPaths paths,
        OpenAiCompatibleProviderRegistration openAiRegistration,
        ModelProviderRegistry registry,
        ILoggerFactory loggerFactory,
        ISecretResolver secrets,
        HttpClient httpClient,
        SemanticStartupProgress? startupProgress,
        CatalogStorage storage,
        CancellationToken cancellationToken)
    {
        // Validate trusted catalog limits and preserve the legacy path when no catalog files exist.
        var catalogLimits = trustedConfiguration.GetSection("model:catalogLimits").Get<ModelProviderCatalogLimits>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        catalogLimits.Validate();
        var hasCatalog = storage.Files.Exists(paths.UserProviderCatalog) || storage.Files.Exists(paths.RepositoryProviderCatalog);

        // Use legacy loading when dedicated catalogs are absent.
        if (!hasCatalog)
        {
            return (LoadEffectiveCatalog(configuration, trustedConfiguration, paths, openAiRegistration, registry, loggerFactory),
                LoadTrustedCatalog(trustedConfiguration, paths, openAiRegistration, registry, loggerFactory));
        }

        // Load the repository-excluding descriptor before any provider discovery or layering.
        OpenAiCompatibleProviderRegistration.EnsureConfigurationIsUnambiguous(
            hasCatalog, configuration.GetSection("model:profiles").GetChildren().Any());
        var descriptor = ModelProviderConfigurationLoader.LoadDescriptor(
            storage.Files,
            Path.GetFullPath(paths.UserProviderCatalog),
            Path.GetFullPath(paths.RepositoryProviderCatalog),
            registry,
            limits: catalogLimits,
            includeRepository: false);

        // Hydrate user-owned Anthropic discovery while retaining other provider definitions unchanged.
        var providers = new List<ModelProviderConfiguration>(descriptor.Providers.Count);
        var catalogLogger = loggerFactory.CreateLogger("Threadsmith.Models.ProviderCatalog");

        // Hydrate each trusted discovery provider once.
        foreach (var provider in descriptor.Providers)
        {
            // Preserve providers that do not use Anthropic discovery.
            if (provider is not AnthropicProviderConfiguration anthropic)
            {
                providers.Add(provider);
                continue;
            }

            using var providerProgress = startupProgress?.Begin($"models.anthropic.{anthropic.Id}", "Anthropic credentials and catalog", parentId: "models.catalogs", cancellationToken: cancellationToken);
            var hydrated = await AnthropicCatalogMaintenance.HydrateStartupAsync(
                anthropic,
                (reference, token) => ResolveModelSecretAsync(secrets, reference, SecretProviderTrust.UserOwned, token),
                httpClient,
                storage.CacheDirectory,
                storage.TimeProvider,
                cancellationToken).ConfigureAwait(false);

            // Report disabled providers without a discovery failure.
            if (!anthropic.Enabled)
            {
                providerProgress?.Skip();
            }

            // Report unavailable or stale discovery metadata.
            else if (!hydrated.Enabled || hydrated.CatalogSnapshot is { Stale: true })
            {
                providerProgress?.Fail("Discovery unavailable; using cached metadata or continuing without this provider.");
            }

            // Mark successful discovery as complete.
            else
            {
                providerProgress?.Complete();
            }

            providers.Add(hydrated);

            // Log discovery status when information logging is enabled.
            if (catalogLogger.IsEnabled(LogLevel.Information))
            {
                catalogLogger.LogInformation(
                    "Anthropic provider {ProviderId}: {Status}; eligible={Eligible}, excluded={Excluded}",
                    anthropic.Id,
                    hydrated.CatalogSnapshot?.Status,
                    hydrated.CatalogSnapshot?.Models.Count(model => model.Eligible) ?? 0,
                    hydrated.CatalogSnapshot?.Models.Count(model => !model.Eligible) ?? 0);
            }
        }

        // Apply repository narrowing only after trusted discovery definitions are fully hydrated.
        var trustedDescriptor = descriptor with { Providers = providers.AsReadOnly() };
        var ordinaryDescriptor = ModelProviderConfigurationLoader.ApplyRepositoryOverrides(
            storage.Files, trustedDescriptor, Path.GetFullPath(paths.RepositoryProviderCatalog), registry, catalogLimits);
        var trustedAnthropic = providers.OfType<AnthropicProviderConfiguration>()
            .ToDictionary(provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var ordinaryProviders = new List<ModelProviderConfiguration>(ordinaryDescriptor.Providers.Count);

        // Apply repository restrictions to the trusted provider definitions.
        foreach (var provider in ordinaryDescriptor.Providers)
        {
            // Preserve ordinary providers that need no discovery override.
            if (provider is not AnthropicProviderConfiguration candidate)
            {
                ordinaryProviders.Add(provider);
                continue;
            }

            // Reject discovery providers introduced by repository configuration.
            if (!trustedAnthropic.TryGetValue(candidate.Id, out var trustedProvider))
            {
                throw new InvalidOperationException("Repository configuration cannot introduce Anthropic discovery providers.");
            }

            ordinaryProviders.Add(AnthropicRepositoryModelOverrides.Apply(trustedProvider, candidate));
        }

        // Defaults resolve only after hydration and layering; neither partially validated catalog escapes.
        var trusted = ModelProviderConfigurationLoader.Materialize(
            trustedDescriptor,
            registry,
            trustedConfiguration.GetValue("model:enforceModelEndpointHttps", true),
            limits: catalogLimits);
        var ordinary = ModelProviderConfigurationLoader.Materialize(
            ordinaryDescriptor with { Providers = ordinaryProviders.AsReadOnly() },
            registry,
            configuration.GetValue("model:enforceModelEndpointHttps", true),
            limits: catalogLimits);
        return (ordinary, trusted);
    }

    /// <summary>Supplies the catalog file source, optional metadata cache location and discovery clock.</summary>
    internal sealed record CatalogStorage(IModelProviderCatalogFiles Files, string? CacheDirectory, TimeProvider TimeProvider);

    /// <summary>Reads the trusted opt-in to priority processing for native Codex requests.</summary>
    internal static bool LoadCodexPriorityTier(IConfiguration trustedConfiguration)
    {
        // Read the trusted service-tier value without accepting unknown structure.
        ArgumentNullException.ThrowIfNull(trustedConfiguration);
        const string path = "model:openAiCodex:serviceTier";
        var section = trustedConfiguration.GetSection(path);

        // Accept only the supported trusted service tiers.
        return section.Value switch
        {
            // Keep normal service when the setting is absent.
            null when !section.GetChildren().Any() => false,

            // Accept explicit normal service.
            "normal" => false,

            // Enable priority service only through its explicit value.
            "priority" => true,

            // Reject unsupported values or structured configuration.
            _ => throw new InvalidOperationException($"Trusted configuration '{path}' must be 'normal' or 'priority'."),
        };
    }

    /// <summary>Loads the trusted total deadline for each native Codex request.</summary>
    internal static int LoadCodexTimeoutSeconds(IConfiguration trustedConfiguration)
    {
        // Preserve the provider default when no trusted deadline override is present.
        ArgumentNullException.ThrowIfNull(trustedConfiguration);
        const string path = "model:openAiCodex:timeoutSeconds";
        const int maximumSeconds = (int)(uint.MaxValue / 1000);
        var configured = trustedConfiguration[path];

        // Use the provider deadline when no override is present.
        if (configured is null)
        {
            return OpenAiCodexProviderRegistration.DefaultTimeoutSeconds;
        }

        // Constrain configured seconds to the timer's supported range.
        if (!int.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > maximumSeconds)
        {
            throw new InvalidOperationException(
                $"Trusted configuration '{path}' must be between 0 and {maximumSeconds} seconds.");
        }

        return seconds;
    }

    private static ModelConfiguration ApplyCodexContentConfiguration(ModelConfiguration model, IConfiguration configuration)
    {
        // Read content-type overrides for this provider model.
        var codex = (OpenAiCodexModelConfiguration)model;
        var section = configuration.GetSection("model:openAiCodex:models:" + codex.ModelId);
        var input = section["supportedInputContentTypes"];
        var output = section["supportedOutputContentTypes"];

        // Preserve advertised content types unless a trusted override exists.
        return codex with
        {
            SupportedInputContentTypes = input is null ? model.SupportedInputContentTypes : JsonSerializer.Deserialize<ModelContentTypes>(JsonSerializer.Serialize(input)),
            SupportedOutputContentTypes = output is null ? model.SupportedOutputContentTypes : JsonSerializer.Deserialize<ModelContentTypes>(JsonSerializer.Serialize(output)),
        };
    }

    private static bool IsPathInsideDirectory(string directory, string path)
    {
        // Normalize both paths before comparing directory boundaries.
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var normalizedPath = Path.GetFullPath(path);

        // Match the directory itself or either supported separator form.
        return string.Equals(normalizedDirectory, normalizedPath, PathComparison)
            || normalizedPath.StartsWith(
                normalizedDirectory + Path.DirectorySeparatorChar,
                PathComparison)
            || normalizedPath.StartsWith(
                normalizedDirectory + Path.AltDirectorySeparatorChar,
                PathComparison);
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static IEnumerable<string> GetApplicableIndexPaths(string relative)
    {
        var current = relative;

        // Visit the path and each nonempty ancestor.
        while (!string.IsNullOrEmpty(current))
        {
            yield return current;
            var separator = current.LastIndexOf('/');
            current = separator > 0 ? current[..separator] : null;
        }
    }

    private static async Task<RawModelLogGitProcessResult> RunGitAsync(
        string repositoryRoot,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        // Configure a shell-free Git process with redirected output and caller-owned cancellation.
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = repositoryRoot,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            },
        };

        // Supply literal arguments and a stable repository/output configuration.
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("core.quotepath=false");
        process.StartInfo.ArgumentList.Add("-C");
        process.StartInfo.ArgumentList.Add(repositoryRoot);

        // Append each argument without shell interpretation.
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        // Keep execution, output draining, cancellation cleanup, and launch failure handling together.
        try
        {
            // Return an unavailable result if Git does not start.
            if (!process.Start())
            {
                return new RawModelLogGitProcessResult(-1, string.Empty);
            }

            // Drain both redirected streams while waiting for process completion.
            var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var standardError = process.StandardError.ReadToEndAsync(cancellationToken);

            // Stop the process tree if the caller cancels the wait.
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                await standardError.ConfigureAwait(false);
                return new RawModelLogGitProcessResult(
                    process.ExitCode,
                    await standardOutput.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new RawModelLogGitProcessResult(-1, string.Empty);
        }
        catch (InvalidOperationException)
        {
            return new RawModelLogGitProcessResult(-1, string.Empty);
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        // Allow the process to exit concurrently with cleanup.
        try
        {
            // Kill only a process that is still running.
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private sealed record RawModelLogGitProcessResult(int ExitCode, string StandardOutput);

    /// <summary>Wraps the provider with explicit model exchange diagnostics when requested for this process.</summary>
    private static IModelProvider CreateOptionalLoggingProvider(
        IModelProvider provider,
        JsonlModelExchangeLog? modelExchangeLog)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return modelExchangeLog is null
            ? provider
            : new LoggingModelProvider(provider, modelExchangeLog);
    }

    /// <summary>Adds one host-owned authenticated Codex provider to a catalog without permitting overrides.</summary>
    private static EffectiveModelProviderCatalog AddHostOwnedCodexProvider(
        EffectiveModelProviderCatalog? catalog,
        OpenAiCodexProviderConfiguration codexConfiguration,
        ModelProviderRegistry registry,
        bool enforceHttps)
    {
        // Reject collisions with the immutable identity of the authenticated host-owned provider.
        var baseConfiguration = catalog?.Configuration ?? new ModelProviderCatalogConfiguration();

        // Reject any catalog entry that collides with the host-owned identity.
        if (baseConfiguration.Providers.Any(provider => string.Equals(
            provider.Id,
            codexConfiguration.Id,
            StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "The authenticated Codex provider is host-owned and may not be overridden by provider catalogs.");
        }

        // Extend the catalog and fill only defaults that the existing configuration leaves unset.
        ModelProviderConfiguration[] providers = [.. baseConfiguration.Providers, codexConfiguration];
        return new EffectiveModelProviderCatalog(
            baseConfiguration with
            {
                Providers = providers,
                DefaultProviderId = baseConfiguration.DefaultProviderId ?? codexConfiguration.Id,
                DefaultModelId = baseConfiguration.DefaultModelId ?? codexConfiguration.Models[0].Id,
            },
            registry,
            enforceHttps);
    }

    /// <summary>Loads only repository-excluding model definitions eligible for trusted auxiliary work.</summary>
    private static EffectiveModelProviderCatalog? LoadTrustedCatalog(
        IConfiguration trustedConfiguration,
        ConfigurationPaths paths,
        OpenAiCompatibleProviderRegistration openAiRegistration,
        ModelProviderRegistry registry,
        ILoggerFactory loggerFactory)
    {
        // Prefer the dedicated user catalog without admitting repository-owned definitions.
        var enforceHttps = trustedConfiguration.GetValue("model:enforceModelEndpointHttps", true);

        // Load the user catalog without repository-owned definitions.
        if (File.Exists(paths.UserProviderCatalog))
        {
            return ModelProviderConfigurationLoader.Load(
                Path.GetFullPath(paths.UserProviderCatalog),
                Path.GetFullPath(paths.RepositoryProviderCatalog),
                registry,
                limits: trustedConfiguration.GetSection("model:catalogLimits").Get<ModelProviderCatalogLimits>(options => options.ErrorOnUnknownConfiguration = true),
                enforceHttps: enforceHttps,
                includeRepository: false,
                observeDiagnostic: null);
        }

        // Adapt nonempty legacy trusted profiles while reporting their deprecation once at startup.
        var legacyCatalog = ModelProfileConfigurationLoader.Load(trustedConfiguration);

        // Leave trusted auxiliary routing unavailable for an empty catalog.
        if (legacyCatalog.Profiles.Count == 0)
        {
            return null;
        }

        loggerFactory.CreateLogger("Threadsmith.Models.ProviderCatalog").LogWarning(
            "Legacy model:profiles configuration is deprecated for trusted auxiliary model selection; "
            + "migrate to ~/.threadsmith/providers.json before a future announced removal milestone.");
        return openAiRegistration.CreateLegacyCatalog(legacyCatalog, enforceHttps);
    }

    /// <summary>Loads dedicated catalogs or adapts legacy profiles without allowing ambiguous mixed schemas.</summary>
    private static EffectiveModelProviderCatalog? LoadEffectiveCatalog(
        IConfiguration configuration,
        IConfiguration trustedConfiguration,
        ConfigurationPaths paths,
        OpenAiCompatibleProviderRegistration openAiRegistration,
        ModelProviderRegistry registry,
        ILoggerFactory loggerFactory)
    {
        // Reject ambiguous mixed schemas before loading either catalog representation.
        var hasProviderCatalog = File.Exists(paths.UserProviderCatalog)
            || File.Exists(paths.RepositoryProviderCatalog);
        var hasLegacyProfiles = configuration.GetSection("model:profiles").GetChildren().Any();
        OpenAiCompatibleProviderRegistration.EnsureConfigurationIsUnambiguous(
            hasProviderCatalog,
            hasLegacyProfiles);

        // Load dedicated catalogs with their diagnostics and trusted resource ceilings.
        var enforceHttps = configuration.GetValue("model:enforceModelEndpointHttps", true);

        // Load dedicated catalogs when either configuration layer supplies one.
        if (hasProviderCatalog)
        {
            var catalogLogger = loggerFactory.CreateLogger("Threadsmith.Models.ProviderCatalog");
            return ModelProviderConfigurationLoader.Load(
                Path.GetFullPath(paths.UserProviderCatalog),
                Path.GetFullPath(paths.RepositoryProviderCatalog),
                registry,
                limits: trustedConfiguration.GetSection("model:catalogLimits").Get<ModelProviderCatalogLimits>(options => options.ErrorOnUnknownConfiguration = true),
                enforceHttps: enforceHttps,
                observeDiagnostic: diagnostic =>
                {
                    // Emit catalog diagnostics only when information logging is enabled.
                    if (catalogLogger.IsEnabled(LogLevel.Information))
                    {
                        catalogLogger.LogInformation(
                            "{DiagnosticKind}: {DiagnosticMessage}",
                            diagnostic.Kind,
                            diagnostic.Message);
                    }
                });
        }

        // Fall back to legacy adaptation only when no dedicated catalog is present.
        var legacyCatalog = ModelProfileConfigurationLoader.Load(configuration);

        // Keep the offline path when legacy profiles are also absent.
        if (legacyCatalog.Profiles.Count == 0)
        {
            return null;
        }

        // Warn once at startup while preserving exact legacy behavior through in-memory adaptation.
        loggerFactory.CreateLogger("Threadsmith.Models.ProviderCatalog").LogWarning(
            "Legacy model:profiles configuration is deprecated; migrate to ~/.threadsmith/providers.json "
            + "and repository .threadsmith/providers.json before a future announced removal milestone.");
        return openAiRegistration.CreateLegacyCatalog(legacyCatalog, enforceHttps);
    }

    /// <summary>Resolves the configured default or host-policy fallback used to initialize session state.</summary>
    private static ModelProfile? ResolveStartupProfile(
        IConfiguration configuration,
        ConfiguredModelCatalog catalog,
        ModelProfileId? preferredProfileId)
    {
        // An empty catalog deliberately leaves startup model selection unavailable.
        if (catalog.Profiles.Count == 0)
        {
            return null;
        }

        // Honor an explicit catalog default or matching configured profile name first.
        var preferredName = configuration["model:defaultProfile"];
        var profile = preferredProfileId is { } configuredDefault
            ? catalog.Get(configuredDefault)
            : catalog.Profiles.FirstOrDefault(candidate => string.Equals(
                candidate.Name,
                preferredName,
                StringComparison.OrdinalIgnoreCase));

        // Return the explicit configured choice when it exists.
        if (profile is not null)
        {
            return profile;
        }

        // Reject a missing named default rather than silently changing models.
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            throw new InvalidDataException("The configured default model is unavailable. Automatic model failover is disabled.");
        }

        // With no assigned default, use host capability policy for the initial selection.
        var selection = new DefaultModelSelectionPolicy(catalog).Resolve(
            new ModelSelectionRequest
            {
                WorkloadClass = WorkloadClass.General,
                RequiredCapabilities = new ModelCapabilitySet { Streaming = true },
            });
        return catalog.Get(selection.ProfileId);
    }
}

/// <summary>Owns model composition results and the application-lifetime HTTP connection pool.</summary>
internal sealed class ModelServices : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly IDisposable? _additionalResource;

    /// <summary>Initializes a new instance of the <see cref="ModelServices"/> class.</summary>
    internal ModelServices(
        HttpClient httpClient,
        ConfiguredModelCatalog catalog,
        IModelProvider provider,
        ModelProfile? startupProfile,
        ModelProfileId? preferredProfileId,
        string status,
        SessionModelPreferences sessionPreferences,
        ActiveModelSelectionService? activeModels,
        IDisposable? additionalResource = null,
        ConfiguredModelCatalog? trustedCatalog = null,
        IModelProvider? trustedProvider = null,
        AgentRoleModelPolicy? roleModels = null)
    {
        // Validate the service result before retaining its owned transport and optional resources.
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        ArgumentNullException.ThrowIfNull(sessionPreferences);

        // Retain ordinary/trusted routing state and the shared session preferences.
        _httpClient = httpClient;
        _additionalResource = additionalResource;
        Catalog = catalog;
        Provider = provider;
        TrustedCatalog = trustedCatalog ?? catalog;
        TrustedProvider = trustedProvider ?? provider;
        RoleModels = roleModels ?? new AgentRoleModelPolicy();
        StartupProfile = startupProfile;
        PreferredProfileId = preferredProfileId;
        Status = status;
        SessionPreferences = sessionPreferences;
        ActiveModels = activeModels;
    }

    /// <summary>Gets the immutable host-owned selectable model catalog.</summary>
    internal ConfiguredModelCatalog Catalog { get; }

    /// <summary>Gets the provider used for session model requests.</summary>
    internal IModelProvider Provider { get; }

    /// <summary>Gets the repository-excluding profiles eligible for trusted auxiliary model work.</summary>
    internal ConfiguredModelCatalog TrustedCatalog { get; }

    /// <summary>Gets the repository-excluding provider router used for trusted auxiliary model work.</summary>
    internal IModelProvider TrustedProvider { get; }

    /// <summary>Gets the immutable startup role-routing policy and trusted provider identities.</summary>
    internal AgentRoleModelPolicy RoleModels { get; }

    /// <summary>Gets the profile used to initialize session preferences, when configured.</summary>
    internal ModelProfile? StartupProfile { get; }

    /// <summary>Gets the stable preferred profile passed to model-aware applications.</summary>
    internal ModelProfileId? PreferredProfileId { get; }

    /// <summary>Gets the sanitized startup status displayed by terminal surfaces.</summary>
    internal string Status { get; }

    /// <summary>Gets shared active model/reasoning preferences.</summary>
    internal SessionModelPreferences SessionPreferences { get; }

    /// <summary>Gets runtime model selection, when configured models are available.</summary>
    internal ActiveModelSelectionService? ActiveModels { get; }

    /// <summary>Gets the shared explicitly enabled raw log for session-boundary rotation.</summary>
    internal JsonlModelExchangeLog? RawModelLog { get; init; }

    /// <summary>Gets optional provider metadata maintenance for shared command composition.</summary>
    internal IModelCatalogMaintenance? CatalogMaintenance { get; init; }

    /// <summary>Disposes the shared HTTP client and its owned sockets handler after all model use completes.</summary>
    public void Dispose()
    {
        _additionalResource?.Dispose();
        _httpClient.Dispose();
    }

    /// <summary>Resolves the exact ordinary or trusted dispatcher selected for one child request.</summary>
    internal IModelProvider ResolveAgentProvider(AgentModelSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return selection.UsesTrustedCatalog ? TrustedProvider : Provider;
    }
}
