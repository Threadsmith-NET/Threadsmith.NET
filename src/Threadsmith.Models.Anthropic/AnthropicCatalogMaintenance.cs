namespace Threadsmith.Models.Anthropic;

using System.Collections.Concurrent;

/// <summary>Acquires trusted startup metadata and maintains explicit refresh/status without changing published catalogs.</summary>
public sealed class AnthropicCatalogMaintenance : IModelCatalogMaintenance
{
    private readonly IReadOnlyDictionary<string, AnthropicProviderConfiguration> _providers;
    private readonly Func<string, CancellationToken, Task<string?>> _resolveSecret;
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly string _cacheDirectory;
    private readonly ConcurrentDictionary<string, AnthropicCatalogSnapshot> _latest = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initializes a new instance of the <see cref="AnthropicCatalogMaintenance"/> class with trusted startup providers.</summary>
    public AnthropicCatalogMaintenance(
        IEnumerable<AnthropicProviderConfiguration> providers,
        Func<string, CancellationToken, Task<string?>> resolveSecret,
        HttpClient httpClient,
        string cacheDirectory,
        TimeProvider? timeProvider = null)
    {
        // Validate dependencies and capture the trusted provider configuration.
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(resolveSecret);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        _providers = providers.ToDictionary(provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        _resolveSecret = resolveSecret;
        _httpClient = httpClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheDirectory = Path.GetFullPath(cacheDirectory);

        // Seed process-local status from immutable startup acquisition evidence.
        foreach (var provider in _providers.Values)
        {
            // Retain any startup evidence already attached to this provider.
            if (provider.CatalogSnapshot is { } snapshot)
            {
                _latest[provider.Id] = snapshot;
            }
        }
    }

    /// <summary>
    /// Resolves only an explicitly supplied privileged secret boundary and hydrates a complete startup snapshot.
    /// A null cache directory disables persistent metadata reads and writes.
    /// </summary>
    public static async Task<AnthropicProviderConfiguration> HydrateStartupAsync(
        AnthropicProviderConfiguration provider,
        Func<string, CancellationToken, Task<string?>> resolveSecret,
        HttpClient httpClient,
        string? cacheDirectory,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        // Admit the inert trusted descriptor before resolving any credential or metadata.
        timeProvider ??= TimeProvider.System;
        AnthropicCatalogHydrator.ValidateDescriptor(provider);

        // Reject explicit models on a discovery-owned descriptor.
        if (provider.Models.Count != 0)
        {
            throw new InvalidOperationException("Trusted Anthropic descriptors require models: []; use exact modelOverrides for model policy.");
        }

        // Validate the credential and transport boundaries before acquisition.
        ArgumentNullException.ThrowIfNull(resolveSecret);
        ArgumentNullException.ThrowIfNull(httpClient);

        // Preserve an explicitly disabled provider without requesting credentials.
        if (!provider.Enabled)
        {
            return Unavailable(provider, "disabled by trusted provider policy");
        }

        // Resolve credentials only through the supplied privileged boundary.
        var reference = provider.SecretKeyReference ?? throw new InvalidOperationException("Validated secret reference is missing.");
        var key = await resolveSecret(reference, cancellationToken).ConfigureAwait(false);

        // Leave discovery unavailable when no credential can be resolved.
        if (string.IsNullOrWhiteSpace(key))
        {
            return Unavailable(provider, "credential unavailable");
        }

        // Load a validated cache opportunistically without preventing authenticated acquisition.
        AnthropicModelCatalogCache? cache = null;
        AnthropicModelCatalogCacheEntry? cached = null;
        try
        {
            // Read metadata only when persistent caching is enabled.
            if (cacheDirectory is not null)
            {
                cache = AnthropicModelCatalogCache.ForProvider(cacheDirectory, provider.Id, provider.ResourceLimits, timeProvider);
                cached = await cache.LoadAsync(provider.Id, reference, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Cache failures are a defined cache miss; authenticated acquisition may still succeed.
        }

        // Reuse fresh metadata without claiming this process has authenticated account access.
        var fresh = cached is not null && timeProvider.GetUtcNow() - cached.FetchedAt < TimeSpan.FromSeconds(provider.ResourceLimits.MetadataCacheLifetimeSeconds);

        // Hydrate fresh cached metadata without a discovery request.
        if (fresh && cached is not null)
        {
            return Hydrate(provider, cached.Models, new AnthropicCatalogSnapshot { FetchedAt = cached.FetchedAt, Status = "fresh cached metadata; account access not yet verified in this process" });
        }

        // Acquire a complete snapshot; permit stale fallback only for transient discovery failure.
        try
        {
            var models = await DiscoverAsync(httpClient, key, provider.ResourceLimits, timeProvider, cancellationToken).ConfigureAwait(false);
            var fetchedAt = timeProvider.GetUtcNow();
            var saved = cache is not null && await TryStoreAsync(cache, provider.Id, reference, models, fetchedAt, cancellationToken).ConfigureAwait(false);
            return Hydrate(provider, models, new AnthropicCatalogSnapshot
            {
                Authenticated = true,
                FetchedAt = fetchedAt,
                Status = saved ? "authenticated discovery complete" : "authenticated discovery complete; cache write unavailable",
            });
        }
        catch (AnthropicDiscoveryException exception)
        {
            // Invalidate cached metadata after an authoritative credential rejection.
            if (exception.CredentialRejected && cache is not null)
            {
                await TryInvalidateAsync(cache, cancellationToken).ConfigureAwait(false);
            }

            // Retain validated stale metadata only for a transient discovery failure.
            if (exception.Transient && cached is not null)
            {
                return Hydrate(provider, cached.Models, new AnthropicCatalogSnapshot { FetchedAt = cached.FetchedAt, Stale = true, Status = "stale validated metadata; transient discovery failure" });
            }

            // Record discovery failures that cannot use cached metadata.
            return Unavailable(provider, exception.Message, exception.CredentialRejected);
        }
        catch (ModelProviderException)
        {
            return Unavailable(provider, "discovery resource or protocol validation failed");
        }
    }

    /// <inheritdoc />
    public async Task<ModelCatalogProviderStatus> GetStatusAsync(string providerId, CancellationToken cancellationToken = default)
    {
        // Resolve current credential availability for the trusted provider.
        var provider = GetProvider(providerId);
        var reference = provider.SecretKeyReference ?? throw new InvalidOperationException("Configured secret reference is missing.");
        var secret = await _resolveSecret(reference, cancellationToken).ConfigureAwait(false);

        // Combine current credential availability with retained evidence and published selection.
        var snapshot = _latest.TryGetValue(provider.Id, out var latest) ? latest
            : new AnthropicCatalogSnapshot { Status = "metadata unavailable" };
        var hasCredential = !string.IsNullOrWhiteSpace(secret);
        var available = hasCredential && !snapshot.CredentialRejected
            && provider.Enabled && provider.Models.Any(model => model.Enabled);
        return new ModelCatalogProviderStatus
        {
            ProviderId = provider.Id,
            HasCredential = hasCredential,
            IsAuthenticated = hasCredential && snapshot.Authenticated && !snapshot.CredentialRejected,
            IsAvailable = available,
            CacheAge = snapshot.FetchedAt is { } fetchedAt ? _timeProvider.GetUtcNow() - fetchedAt : null,
            Status = Describe(snapshot, hasCredential, available),
        };
    }

    /// <inheritdoc />
    public async Task<ModelCatalogRefreshResult> RefreshAsync(string providerId, CancellationToken cancellationToken = default)
    {
        // Resolve the configured provider and its current credential.
        var provider = GetProvider(providerId);
        var reference = provider.SecretKeyReference ?? throw new InvalidOperationException("Configured secret reference is missing.");
        var secret = await _resolveSecret(reference, cancellationToken).ConfigureAwait(false);

        // Preserve prior metadata but mark refresh unavailable without a credential.
        if (string.IsNullOrWhiteSpace(secret))
        {
            var prior = _latest.TryGetValue(provider.Id, out var known) ? known : new AnthropicCatalogSnapshot { Status = "metadata unavailable" };
            _latest[provider.Id] = prior with { Authenticated = false, Status = "credential unavailable" };
            return new ModelCatalogRefreshResult { ProviderId = provider.Id, Status = "credential unavailable" };
        }

        // Persist refreshed metadata and status without replacing the published startup catalog.
        try
        {
            var cache = AnthropicModelCatalogCache.ForProvider(_cacheDirectory, provider.Id, provider.ResourceLimits, _timeProvider);
            var models = await DiscoverAsync(_httpClient, secret, provider.ResourceLimits, _timeProvider, cancellationToken).ConfigureAwait(false);
            var fetchedAt = _timeProvider.GetUtcNow();
            var hydrated = Hydrate(provider with { Enabled = true }, models, new AnthropicCatalogSnapshot
            {
                Authenticated = true,
                FetchedAt = fetchedAt,
                Status = "metadata refreshed; restart required to rebuild model selection",
            });

            // Publish refreshed process evidence only after the cache write outcome is known.
            var snapshot = hydrated.CatalogSnapshot ?? throw new InvalidOperationException("Hydrated catalog evidence is missing.");

            // Report an unsaved refresh without publishing a successful cache outcome.
            if (!await TryStoreAsync(cache, provider.Id, reference, models, fetchedAt, cancellationToken).ConfigureAwait(false))
            {
                _latest[provider.Id] = snapshot with { Status = "authenticated discovery complete; cache write failed; refresh not saved" };
                return new ModelCatalogRefreshResult { ProviderId = provider.Id, Status = "cache write failed; refresh not saved" };
            }

            // Publish saved refresh evidence while retaining startup model selection.
            _latest[provider.Id] = snapshot;
            return new ModelCatalogRefreshResult
            {
                ProviderId = provider.Id,
                Refreshed = true,
                RestartRequired = true,
                Status = Describe(snapshot, true, provider.Enabled && provider.Models.Any(model => model.Enabled)),
            };
        }
        catch (AnthropicDiscoveryException exception)
        {
            // Preserve prior metadata while updating failed authentication evidence.
            var old = _latest.TryGetValue(provider.Id, out var previous) ? previous
                : new AnthropicCatalogSnapshot { Status = "metadata unavailable" };

            // Remove rejected credential metadata from persistent storage when possible.
            if (exception.CredentialRejected)
            {
                await TryInvalidateAsync(AnthropicModelCatalogCache.ForProvider(_cacheDirectory, provider.Id, provider.ResourceLimits, _timeProvider), cancellationToken).ConfigureAwait(false);
            }

            // Retain the failure as current process evidence for subsequent status requests.
            _latest[provider.Id] = old with { Authenticated = false, CredentialRejected = old.CredentialRejected || exception.CredentialRejected, Status = exception.Message };
            return new ModelCatalogRefreshResult { ProviderId = provider.Id, Status = exception.Message };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ModelProviderException)
        {
            return new ModelCatalogRefreshResult { ProviderId = provider.Id, Status = "metadata refresh failed validation or cache access" };
        }
    }

    private static AnthropicProviderConfiguration Hydrate(
        AnthropicProviderConfiguration provider, IReadOnlyList<AnthropicDiscoveredModel> models, AnthropicCatalogSnapshot snapshot)
    {
        return AnthropicCatalogHydrator.Hydrate(provider with { CatalogSnapshot = snapshot }, models, AnthropicReviewedModels.All);
    }

    private static AnthropicProviderConfiguration Unavailable(AnthropicProviderConfiguration provider, string status, bool rejected = false)
    {
        return provider with { Enabled = false, Models = [], CatalogSnapshot = new AnthropicCatalogSnapshot { Status = status, CredentialRejected = rejected } };
    }

    private static Task<IReadOnlyList<AnthropicDiscoveredModel>> DiscoverAsync(HttpClient httpClient, string key, AnthropicResourceLimits limits, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        return new AnthropicModelDiscoveryService(
            AnthropicModelDiscoveryClient.Create(httpClient, key, TimeSpan.FromMilliseconds(limits.DiscoveryTimeoutMilliseconds), limits, timeProvider),
            limits: limits,
            timeProvider: timeProvider)
            .DiscoverAsync(cancellationToken);
    }

    private static async Task<bool> TryStoreAsync(
        AnthropicModelCatalogCache cache, string providerId, string reference, IReadOnlyList<AnthropicDiscoveredModel> models, DateTimeOffset fetchedAt, CancellationToken cancellationToken)
    {
        // Persist acquired metadata with its provider and credential identity.
        try
        {
            await cache.StoreAsync(
                new AnthropicModelCatalogCacheEntry
                {
                    ProviderId = providerId,
                    SecretReferenceIdentity = AnthropicModelCatalogCache.CreateSecretReferenceIdentity(reference),
                    FetchedAt = fetchedAt,
                    Models = models,
                },
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Treat recoverable cache-access failures as an unsaved acquisition.
            return false;
        }
    }

    private static async Task TryInvalidateAsync(AnthropicModelCatalogCache cache, CancellationToken cancellationToken)
    {
        try
        {
            await cache.InvalidateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Rejection remains authoritative in memory even when disk cleanup is unavailable.
        }
    }

    private static string Describe(AnthropicCatalogSnapshot snapshot, bool hasCredential, bool available)
    {
        var eligible = snapshot.Models.Count(model => model.Eligible);
        var prefix = !hasCredential ? "credential unavailable" : snapshot.Status;
        return prefix + $"; selectable now={available}; eligible metadata={eligible}, excluded={snapshot.Models.Count - eligible}"
            + string.Concat(snapshot.Models.Select(model => $"\n{model.ModelId} | {model.ProfileId.Value:D} | {model.Reason}"));
    }

    private AnthropicProviderConfiguration GetProvider(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        return _providers.TryGetValue(providerId, out var provider) ? provider
            : throw new KeyNotFoundException($"Anthropic provider '{providerId}' is not configured.");
    }
}
