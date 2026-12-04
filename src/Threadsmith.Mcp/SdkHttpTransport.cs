namespace Threadsmith.Mcp;

using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using Threadsmith.Tools;

/// <summary>SDK-backed MCP transport for SSE and streamable-HTTP endpoints.</summary>
internal sealed class SdkHttpTransport : IMcpTransport
{
    private readonly McpResourceLimits _limits;
    private readonly TimeProvider _timeProvider;
    private readonly McpTransportMapping _mapping;
    private readonly ISecretResolver _secretResolver;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly McpOAuthFlow? _oauthFlow;
    private readonly McpOAuthMetadataCompatibilityHandler? _metadataHandler;
    private readonly ILogger<McpCapabilityChangeSubscription> _capabilityLogger;
    private readonly ILogger<SdkHttpTransport> _logger;
    private McpCapabilityChangeSubscription? _capabilityChanges;
    private McpClient? _client;
    private ClientOAuthOptions? _oauthOptions;
    private HttpClientTransport? _transport;

    /// <summary>Initializes a new instance of the <see cref="SdkHttpTransport"/> class.</summary>
    internal SdkHttpTransport(
        ISecretResolver secretResolver,
        ILoggerFactory loggerFactory,
        McpOAuthFlow? oauthFlow = null,
        HttpClient? httpClient = null,
        McpResourceLimits? limits = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(secretResolver);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _limits = limits ?? new();
        _limits.Validate();
        _mapping = new(_limits);
        _secretResolver = secretResolver;
        _oauthFlow = oauthFlow;
        _capabilityLogger = loggerFactory.CreateLogger<McpCapabilityChangeSubscription>();
        _logger = loggerFactory.CreateLogger<SdkHttpTransport>();
        if (httpClient is null)
        {
            _metadataHandler = CreateMetadataCompatibilityHandler(_limits);
            _httpClient = CreateHttpClient(new McpBoundedHttpResponseHandler(_metadataHandler, _limits.MaximumResponseBytes));
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    /// <summary>Initializes a new instance of the <see cref="SdkHttpTransport"/> class for legacy hosts and tests.</summary>
    internal SdkHttpTransport(
        ISecretStore secretStore,
        ILoggerFactory loggerFactory,
        McpOAuthFlow? oauthFlow = null,
        HttpClient? httpClient = null,
        McpResourceLimits? limits = null,
        TimeProvider? timeProvider = null)
        : this(new LegacySecretStoreResolver(secretStore), loggerFactory, oauthFlow, httpClient, limits, timeProvider)
    {
    }

    /// <inheritdoc />
    public int? ProcessId => null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<McpImportedCapability>> StartAsync(
        McpConnectionProfile profile,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(environment);
        using var startupDeadline = new CancellationTokenSource(profile.StartupTimeout, _timeProvider);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, startupDeadline.Token);
        cancellationToken = startup.Token;
        if (_client is not null)
        {
            throw new InvalidOperationException("The MCP HTTP transport is already connected.");
        }

        var headers = await ResolveHeadersAsync(profile, cancellationToken);
        var transportOptions = CreateOptions(profile, headers);

        // The host-owned startup deadline also covers SDK connection and initialization.
        transportOptions.ConnectionTimeout = Timeout.InfiniteTimeSpan;
        ClientOAuthOptions? oauthOptions = null;
        if (profile.OAuth?.Enabled is true)
        {
            var oauthFlow = _oauthFlow
                ?? throw new InvalidOperationException("Interactive MCP OAuth is not configured for this host surface.");
            oauthOptions = await oauthFlow.CreateOptionsAsync(profile, cancellationToken);
            transportOptions.OAuth = oauthOptions;
        }

        var transport = new HttpClientTransport(
            transportOptions,
            _httpClient,
            NullLoggerFactory.Instance,
            ownsHttpClient: false);
        var clientOptions = McpProtocolCompatibility.CreateClientOptions(Timeout.InfiniteTimeSpan);
        try
        {
            var client = await McpClient.CreateAsync(
                transport,
                clientOptions,
                NullLoggerFactory.Instance,
                cancellationToken);
            try
            {
                var capabilityChanges = new McpCapabilityChangeSubscription(
                    client,
                    profile,
                    _capabilityLogger,
                    token => DiscoverCapabilitiesAsync(client, profile, token));
                var capabilities = await DiscoverCapabilitiesAsync(
                    client,
                    profile,
                    cancellationToken);

                // Publish connection ownership only after initial capability discovery succeeds.
                _transport = transport;
                _client = client;
                _capabilityChanges = capabilityChanges;
                _oauthOptions = oauthOptions;
                return capabilities;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }
        catch
        {
            try
            {
                await transport.DisposeAsync();
            }
            finally
            {
                if (oauthOptions is not null)
                {
                    _oauthFlow?.ReleaseRedirectReservation(oauthOptions);
                }
            }

            throw;
        }
    }

    /// <inheritdoc />
    public void SetCapabilityChangeHandler(
        Func<IReadOnlyList<McpImportedCapability>, CancellationToken, Task>? handler)
    {
        var subscription = _capabilityChanges
            ?? throw new InvalidOperationException("The MCP HTTP transport is not connected.");
        subscription.SetHandler(handler);
    }

    /// <inheritdoc />
    public async Task<McpTransportInvocation> InvokeAsync(
        string capabilityId,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityId);
        ArgumentException.ThrowIfNullOrWhiteSpace(argumentsJson);
        var client = _client
            ?? throw new InvalidOperationException("The MCP HTTP transport is not connected.");
        var arguments = McpTransportMapping.DeserializeArguments(argumentsJson);
        var result = await client.CallToolAsync(
            capabilityId,
            arguments,
            cancellationToken: cancellationToken);
        return _mapping.MapInvocation(result);
    }

    /// <inheritdoc />
    public async Task<McpTransportContentResult> ReadResourceAsync(
        McpImportedCapability capability,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(arguments);
        var client = _client
            ?? throw new InvalidOperationException("The MCP HTTP transport is not connected.");
        var result = capability.Kind switch
        {
            McpCapabilityKind.Resource when arguments.Count == 0
                => await client.ReadResourceAsync(
                    capability.ResourceIdentity
                        ?? throw new InvalidOperationException("The MCP resource has no URI."),
                    cancellationToken: cancellationToken),
            McpCapabilityKind.ResourceTemplate
                => await client.ReadResourceAsync(
                    capability.ResourceIdentity
                        ?? throw new InvalidOperationException("The MCP resource template has no URI template."),
                    _mapping.MapArguments(arguments),
                    cancellationToken: cancellationToken),
            _ => throw new InvalidOperationException("The selected MCP capability is not a readable resource."),
        };
        return _mapping.MapResourceContent(result);
    }

    /// <inheritdoc />
    public async Task<McpTransportContentResult> GetPromptAsync(
        McpImportedCapability capability,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(arguments);
        if (capability.Kind != McpCapabilityKind.Prompt)
        {
            throw new InvalidOperationException("The selected MCP capability is not a prompt.");
        }

        var client = _client
            ?? throw new InvalidOperationException("The MCP HTTP transport is not connected.");
        var result = await client.GetPromptAsync(
            capability.ServerName,
            _mapping.MapArguments(arguments),
            cancellationToken: cancellationToken);
        return _mapping.MapPromptContent(result);
    }

    /// <inheritdoc />
    public async Task PingAsync(CancellationToken cancellationToken = default)
    {
        var client = _client
            ?? throw new InvalidOperationException("The MCP HTTP transport is not connected.");
        _ = await client.PingAsync(cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> StopAsync(
        TimeSpan drainKillTimeout,
        CancellationToken cancellationToken = default)
    {
        var capabilityChanges = Interlocked.Exchange(
            ref _capabilityChanges,
            null);
        var client = Interlocked.Exchange(ref _client, null);
        var transport = Interlocked.Exchange(ref _transport, null);
        var oauthOptions = Interlocked.Exchange(ref _oauthOptions, null);
        try
        {
            return await DisposeAllWithinDeadlineAsync(
                [capabilityChanges, client, transport],
                cancellationToken);
        }
        finally
        {
            if (oauthOptions is not null)
            {
                _oauthFlow?.ReleaseRedirectReservation(oauthOptions);
            }

            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(Timeout.InfiniteTimeSpan, CancellationToken.None);
    }

    /// <summary>Attempts every owned async cleanup even when the shared shutdown deadline expires.</summary>
    /// <param name="resources">Owned resources in dependency-safe disposal order.</param>
    /// <param name="cancellationToken">The shared remaining shutdown deadline.</param>
    /// <returns>Whether every cleanup completed successfully within the deadline.</returns>
    internal async Task<bool> DisposeAllWithinDeadlineAsync(
        IReadOnlyList<IAsyncDisposable?> resources,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resources);
        var disposals = new List<Task>(resources.Count);
        foreach (var resource in resources)
        {
            if (resource is null)
            {
                continue;
            }

            try
            {
                disposals.Add(resource.DisposeAsync().AsTask());
            }
            catch (Exception exception)
            {
                disposals.Add(Task.FromException(exception));
            }
        }

        // Start every cleanup before waiting so deadline expiry cannot prevent later resources from being attempted.
        var completedWithinDeadline = true;
        foreach (var disposal in disposals)
        {
            try
            {
                await disposal.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completedWithinDeadline = false;
                ObserveBackgroundFailure(disposal);
            }
            catch (Exception exception)
            {
                completedWithinDeadline = false;
                _logger.LogWarning(
                    "MCP HTTP transport resource cleanup failed with {FailureType} during bounded shutdown.",
                    exception.GetType().Name);
            }
        }

        return completedWithinDeadline;
    }

    /// <summary>Discovers only server-supported and profile-allowed bounded capabilities.</summary>
    internal async Task<IReadOnlyList<McpImportedCapability>> DiscoverCapabilitiesAsync(
        McpClient client,
        McpConnectionProfile profile,
        CancellationToken cancellationToken)
    {
        using var discovery = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        McpCapabilityKind[] families =
        [
            McpCapabilityKind.Tool,
            McpCapabilityKind.Resource,
            McpCapabilityKind.ResourceTemplate,
            McpCapabilityKind.Prompt,
        ];
        var tasks = families
            .Where(kind => profile.AllowedCapabilities.Contains(kind)
                && kind switch
                {
                    McpCapabilityKind.Tool => client.ServerCapabilities.Tools is not null,
                    McpCapabilityKind.Resource or McpCapabilityKind.ResourceTemplate
                        => client.ServerCapabilities.Resources is not null,
                    McpCapabilityKind.Prompt => client.ServerCapabilities.Prompts is not null,
                    _ => false,
                })
            .Select(DiscoverFamilyAsync)
            .ToArray();

        // Join family discovery before rejecting identity collisions across the combined inventory.
        var results = await Task.WhenAll(tasks);
        cancellationToken.ThrowIfCancellationRequested();
        var capabilities = results.SelectMany(result => result).ToArray();
        if (capabilities.Select(capability => capability.Id).Distinct(StringComparer.Ordinal).Count()
            != capabilities.Length)
        {
            throw new InvalidOperationException("The MCP server advertises duplicate normalized capability identities.");
        }

        return capabilities;

        async Task<IReadOnlyList<McpImportedCapability>> DiscoverFamilyAsync(McpCapabilityKind kind)
        {
            try
            {
                return kind switch
                {
                    McpCapabilityKind.Tool => _mapping.MapTools(
                        profile, await client.ListToolsAsync(cancellationToken: discovery.Token)),
                    McpCapabilityKind.Resource => _mapping.MapResources(
                        profile, await client.ListResourcesAsync(cancellationToken: discovery.Token)),
                    McpCapabilityKind.ResourceTemplate => _mapping.MapResourceTemplates(
                        profile, await client.ListResourceTemplatesAsync(cancellationToken: discovery.Token)),
                    McpCapabilityKind.Prompt => _mapping.MapPrompts(
                        profile, await client.ListPromptsAsync(cancellationToken: discovery.Token)),
                    _ => throw new InvalidOperationException("Unsupported MCP capability family."),
                };
            }
            catch
            {
                await discovery.CancelAsync();
                throw;
            }
        }
    }

    /// <summary>Maps a host-owned connection profile to SDK HTTP transport options.</summary>
    internal static HttpClientTransportOptions CreateOptions(
        McpConnectionProfile profile,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new HttpClientTransportOptions
        {
            Endpoint = new Uri(profile.Command, UriKind.Absolute),
            TransportMode = profile.Transport switch
            {
                McpTransport.Sse => HttpTransportMode.Sse,
                McpTransport.Http => HttpTransportMode.StreamableHttp,
                _ => throw new ArgumentException(
                    $"MCP transport '{profile.Transport}' is not an HTTP transport.",
                    nameof(profile)),
            },
            Name = $"threadsmith-{profile.Id}",
            ConnectionTimeout = profile.StartupTimeout,
            AdditionalHeaders = (headers ?? profile.Headers).ToDictionary(
                pair => pair.Key,
                pair => pair.Value,
                StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>Resolves explicitly scoped logical header secrets without retaining them in profile state.</summary>
    internal async Task<IReadOnlyDictionary<string, string>> ResolveHeadersAsync(
        McpConnectionProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Headers.Count > _limits.MaximumHeaders)
        {
            throw new InvalidOperationException($"An MCP profile may define at most {_limits.MaximumHeaders} HTTP headers.");
        }

        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var request = new HttpRequestMessage();
        foreach (var header in profile.Headers)
        {
            if (header.Key.Length is 0 or > 128
                || !request.Headers.TryAddWithoutValidation(header.Key, "validation"))
            {
                throw new InvalidOperationException($"MCP profile '{profile.Id}' contains an invalid HTTP header name.");
            }

            var value = header.Value;
            if (value.StartsWith("secrets:", StringComparison.OrdinalIgnoreCase))
            {
                if (!profile.SecretScope.Contains(value, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"MCP header secret reference '{value}' is outside profile '{profile.Id}' secretScope.");
                }

                var secretRequest = new SecretResolutionRequest
                {
                    Reference = SecretReference.Parse(value),
                    ComponentId = SecretResolutionRequest.CreateConfiguredComponentId("mcp:http", profile.Id),
                    Purpose = "authenticate an explicitly scoped MCP HTTP connection",
                    MinimumTrust = SecretProviderTrust.UserOwned,
                };
                var resolution = await _secretResolver.ResolveAsync(secretRequest, cancellationToken);
                value = resolution.RequireValue(secretRequest);
            }

            if (value.Length > _limits.MaximumHeaderValueCharacters || value.Any(char.IsControl))
            {
                throw new InvalidOperationException(
                    $"MCP profile '{profile.Id}' contains an invalid HTTP header value.");
            }

            resolved[header.Key] = value;
        }

        return resolved;
    }

    /// <summary>Creates the owned metadata compatibility handler with bounded redirect-free transport behavior.</summary>
    internal static McpOAuthMetadataCompatibilityHandler CreateMetadataCompatibilityHandler(McpResourceLimits? limits = null)
    {
        return new McpOAuthMetadataCompatibilityHandler(
            new SocketsHttpHandler
            {
                // Metadata compatibility validates one explicit document hop; automatic HTTP
                // redirects would add unbounded, unvalidated network locations underneath it.
                AllowAutoRedirect = false,

                // Pool lifetime refreshes DNS while retaining reusable connections.
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            },
            limits);
    }

    /// <summary>Creates the owned MCP HTTP client with stable product identification.</summary>
    internal static HttpClient CreateHttpClient(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        var version = typeof(SdkHttpTransport).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue(new ProductHeaderValue("Threadsmith.NET", version)));
        return client;
    }

    private static void ObserveBackgroundFailure(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
