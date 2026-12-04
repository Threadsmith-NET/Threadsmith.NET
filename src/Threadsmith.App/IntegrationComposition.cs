namespace Threadsmith.App;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Extensions.Runtime;
using Threadsmith.Mcp;
using Threadsmith.Telemetry;
using Threadsmith.Tools;

/// <summary>Composes optional extension and MCP integrations around host-owned boundaries.</summary>
internal static class IntegrationComposition
{
    /// <summary>Determines whether ordinary startup should compose optional extensions.</summary>
    internal static bool ShouldComposeExtensionHost(CommandLineOptions commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        return commandLine.McpAction is null;
    }

    /// <summary>Creates a repository-bound extension host without authorizing repository-requested automatic loading.</summary>
    internal static async Task<ExtensionHost> CreateExtensionHostAsync(
        string repositoryRoot,
        bool useInteractiveTerminal,
        DomainEventStream events,
        CapabilityRegistry capabilityRegistry,
        InvocationLeaseAuthority leaseAuthority,
        ILoggerFactory loggerFactory,
        IConfiguration? configuration = null,
        SessionPolicyBinding? policyBinding = null,
        Func<string, Task>? reportDiagnostic = null,
        ISecretResolver? secrets = null,
        Func<SessionId, CancellationToken, Task<RepositoryTrustLevel>>? repositoryTrust = null,
        CancellationToken cancellationToken = default)
    {
        // Construct the repository-bound host without loading extension code.
        var extensionHost = new ExtensionHost(
            events,
            loggerFactory.CreateLogger<ExtensionHost>(),
            shadowCopier: new ShadowCopier(
                TimeSpan.FromMilliseconds(configuration?.GetValue("extensions:stabilityQuietPeriodMilliseconds", 250) ?? 250),
                TimeSpan.FromMilliseconds(configuration?.GetValue("extensions:stabilityTimeoutMilliseconds", 30000) ?? 30000)),
            capabilityRegistry: capabilityRegistry,
            leaseAuthority: leaseAuthority,
            extensionLoggerFactory: loggerFactory,
            repositoryPath: repositoryRoot,
            policyBinding: policyBinding,
            secrets: secrets,
            repositoryTrust: repositoryTrust);

        // Apply discovery selection without treating repository autoload requests as authority.
        var selectionPath = Path.Combine(repositoryRoot, ".threadsmith", "extensions.json");
        var selection = ExtensionSelectionConfig.LoadOrDefault(selectionPath);
        extensionHost.SetDiscoveryDirectory(
            Path.GetFullPath(selection.DiscoveryDirectory, repositoryRoot));
        if (!useInteractiveTerminal || selection.AutoLoad.Count == 0)
        {
            return extensionHost;
        }

        // Report skipped autoload before any discovery or extension construction can occur.
        cancellationToken.ThrowIfCancellationRequested();
        var startupLogger = loggerFactory.CreateLogger("Threadsmith.Startup.Extensions");
        const string diagnostic = "ExtensionAutoloadNotAuthorized: repository extension selection does not authorize code execution. Autoload was skipped before discovery or construction. Use explicit manual extension loading only after reviewing the code; moving the selection file does not grant authority.";
        startupLogger.LogWarning("{Diagnostic} Source: {SelectionPath}", diagnostic, selectionPath);
        if (reportDiagnostic is not null)
        {
            await reportDiagnostic(diagnostic);
        }
        else
        {
            await Console.Error.WriteLineAsync(diagnostic.AsMemory(), cancellationToken);
        }

        return extensionHost;
    }

    /// <summary>Creates the single MCP lifecycle manager shared by startup and both shell surfaces.</summary>
    internal static async Task<IMcpManager> CreateMcpManagerAsync(
        IConfiguration trustedConfiguration,
        bool useInteractiveTerminal,
        ISecretResolver secretResolver,
        SecretOutputSanitizer sanitizer,
        ToolRegistry toolRegistry,
        IToolStateManager toolStateManager,
        IToolInvocationPipeline toolPipeline,
        string repositoryRoot,
        ILoggerFactory loggerFactory,
        IPromptLoader prompts,
        IHookCoordinator? hookCoordinator = null,
        SessionPolicyBinding? policyBinding = null,
        SemanticStartupProgress? startupProgress = null,
        CancellationToken cancellationToken = default)
    {
        // Validate the shared services required by the single MCP lifecycle manager.
        ArgumentNullException.ThrowIfNull(trustedConfiguration);
        ArgumentNullException.ThrowIfNull(secretResolver);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(toolRegistry);
        ArgumentNullException.ThrowIfNull(toolStateManager);
        ArgumentNullException.ThrowIfNull(toolPipeline);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(prompts);

        // Load trusted limits and select interactive or console OAuth surfaces.
        using var startup = startupProgress?.Begin("mcp", "MCP initialization and connections", cancellationToken: cancellationToken);
        var resourceLimits = trustedConfiguration.GetSection("mcp:limits").Get<McpResourceLimits>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        resourceLimits.Validate();
        IBrowserLauncher browserLauncher = useInteractiveTerminal
            ? new SystemBrowserLauncher()
            : new ConsoleBrowserLauncher(Console.Error);
        IOAuthCallbackListener callbackListener = useInteractiveTerminal
            ? new LoopbackOAuthCallbackListener(resourceLimits)
            : new ConsoleOAuthCallbackListener(Console.In, Console.Error);
        var lifecycleSecretStore = new SecretResolverStoreAdapter(
            secretResolver,
            "mcp:oauth-token-cache",
            SecretProviderTrust.UserOwned);

        // Bind OAuth credential ownership to the resolver-backed lifecycle store.
        var tokenStore = new McpOAuthSecretStore(
            lifecycleSecretStore,
            logger: loggerFactory.CreateLogger<McpOAuthSecretStore>());
        var oauthFlow = new McpOAuthFlow(
            browserLauncher,
            callbackListener,
            tokenStore,
            secretResolver,
            loggerFactory.CreateLogger<McpOAuthFlow>());
        var adapter = new McpAdapter(
            profile => profile.Transport switch
            {
                McpTransport.Stdio => new SdkStdioTransport(sanitizer, loggerFactory, resourceLimits),
                McpTransport.Sse or McpTransport.Http => new SdkHttpTransport(secretResolver, loggerFactory, oauthFlow, limits: resourceLimits),
                _ => throw new PlatformNotSupportedException(
                    $"MCP transport '{profile.Transport}' is not supported."),
            },
            secretResolver,
            sanitizer,
            loggerFactory.CreateLogger<McpAdapter>(),
            prompts,
            toolRegistry,
            limits: resourceLimits);

        // Load trusted profiles and connect successful connections to the shared hook boundary.
        var identityManager = new McpIdentityManager(tokenStore, secretResolver, limits: resourceLimits);
        var profiles = McpProfileConfigurationLoader.Load(trustedConfiguration);
        Func<McpConnectionResult, CancellationToken, Task>? connectedCallback = null;
        if (hookCoordinator is not null)
        {
            connectedCallback = (result, token) => InvokeMcpConnectedHookAsync(
                hookCoordinator,
                result,
                token);
        }

        // Compose lifecycle management and explicit-read admission over ordinary host services.
        var manager = new McpManager(
            profiles,
            adapter,
            toolStateManager,
            identityManager,
            sanitizer,
            loggerFactory.CreateLogger<McpManager>(),
            maximumConcurrentConnections: trustedConfiguration.GetValue("mcp:maximumConcurrentConnections", 4),
            connectedCallback: connectedCallback,
            explicitReadAuthorizer: async (profile, capability, token) =>
            {
                // Capture current repository authority for this exact capability read.
                var capturedPolicy = policyBinding?.Current;
                var policyTool = new McpExplicitReadPolicyTool(profile, capability, prompts);

                // Reuse the ordinary tool pipeline to determine whether the read is admitted.
                var decision = await toolPipeline.InvokeAsync(
                    new ToolInvocationRequest
                    {
                        ExpectedRegistration = new ToolRegistration(
                            policyTool,
                            new ToolActivitySource(
                                ToolActivitySourceKind.Mcp,
                                profile.Id)),
                        SessionId = SessionId.New(),
                        RunId = RunId.New(),
                        Phase = RunPhase.Intake,
                        ToolId = capability.Id,
                        ArgumentsJson = "{}",
                        Context = new ToolInvocationContext
                        {
                            RepositoryPath = capturedPolicy?.RepositoryPath ?? repositoryRoot,
                            SecurityPolicy = capturedPolicy,
                            PolicyBinding = policyBinding,
                            TrustLevel = capturedPolicy is { MaximumTrust: < RepositoryTrustLevel.TrustedRead } ? capturedPolicy.MaximumTrust : RepositoryTrustLevel.TrustedRead,
                            ApprovedRoots = ["."],
                            AllowedNetworkHosts = capturedPolicy?.AllowedNetworkHosts.ToArray() ?? trustedConfiguration
                                .GetSection("tools:allowedNetworkHosts").Get<string[]>() ?? [],
                            AllowedToolIds = trustedConfiguration.GetSection("tools:allow").Get<string[]>() ?? [],
                            DeniedToolIds = trustedConfiguration.GetSection("tools:deny").Get<string[]>() ?? [],
                            RequireApprovalToolIds = trustedConfiguration
                                .GetSection("tools:requireApproval").Get<string[]>() ?? [],
                            RequestedBy = "host:mcp-explicit-read",
                        },
                    },
                    token);
                return decision.Succeeded;
            },
            limits: resourceLimits,
            policyBinding: policyBinding,
            startupProgress: startupProgress);

        // Transfer ownership only after autoconnection succeeds; otherwise dispose the manager.
        try
        {
            await manager.AutoConnectAsync(cancellationToken);
            startup?.Complete();
            return manager;
        }
        catch
        {
            await manager.DisposeAsync();
            throw;
        }
    }

    /// <summary>Creates the MCP adapter for legacy composition tests using the former store boundary.</summary>
    internal static Task<IMcpAdapter> CreateMcpAdapterAsync(
        IConfiguration trustedConfiguration,
        bool useInteractiveTerminal,
        ConfigurationSecretStore secretStore,
        SecretOutputSanitizer sanitizer,
        ToolRegistry toolRegistry,
        ILoggerFactory loggerFactory,
        IPromptLoader prompts,
        IHookCoordinator? hookCoordinator = null,
        CancellationToken cancellationToken = default)
    {
        return CreateMcpAdapterAsync(
                trustedConfiguration,
                useInteractiveTerminal,
                new LegacySecretStoreResolver(secretStore),
                sanitizer,
                toolRegistry,
                loggerFactory,
                prompts,
                hookCoordinator,
                cancellationToken);
    }

    /// <summary>Creates the host-owned MCP adapter and auto-connects configured profiles that request it.</summary>
    internal static async Task<IMcpAdapter> CreateMcpAdapterAsync(
        IConfiguration trustedConfiguration,
        bool useInteractiveTerminal,
        ISecretResolver secretResolver,
        SecretOutputSanitizer sanitizer,
        ToolRegistry toolRegistry,
        ILoggerFactory loggerFactory,
        IPromptLoader prompts,
        IHookCoordinator? hookCoordinator = null,
        CancellationToken cancellationToken = default)
    {
        // Load trusted limits and construct the selected OAuth surfaces and transport adapter.
        var resourceLimits = trustedConfiguration.GetSection("mcp:limits").Get<McpResourceLimits>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        resourceLimits.Validate();
        IBrowserLauncher browserLauncher = useInteractiveTerminal
            ? new SystemBrowserLauncher()
            : new ConsoleBrowserLauncher(Console.Error);
        IOAuthCallbackListener callbackListener = useInteractiveTerminal
            ? new LoopbackOAuthCallbackListener(resourceLimits)
            : new ConsoleOAuthCallbackListener(Console.In, Console.Error);
        var lifecycleSecretStore = new SecretResolverStoreAdapter(
            secretResolver,
            "mcp:oauth-token-cache",
            SecretProviderTrust.UserOwned);
        var oauthFlow = new McpOAuthFlow(
            browserLauncher,
            callbackListener,
            new McpOAuthSecretStore(
                lifecycleSecretStore,
                logger: loggerFactory.CreateLogger<McpOAuthSecretStore>()),
            secretResolver,
            loggerFactory.CreateLogger<McpOAuthFlow>());
        var adapter = new McpAdapter(
            profile => profile.Transport switch
            {
                McpTransport.Stdio => new SdkStdioTransport(sanitizer, loggerFactory, resourceLimits),
                McpTransport.Sse or McpTransport.Http => new SdkHttpTransport(secretResolver, loggerFactory, oauthFlow, limits: resourceLimits),
                _ => throw new PlatformNotSupportedException(
                    $"MCP transport '{profile.Transport}' is not supported."),
            },
            secretResolver,
            sanitizer,
            loggerFactory.CreateLogger<McpAdapter>(),
            prompts,
            toolRegistry,
            limits: resourceLimits);

        // Load configured profiles and report only their count during startup.
        var profiles = McpProfileConfigurationLoader.Load(trustedConfiguration);
        var startupLogger = loggerFactory.CreateLogger("Threadsmith.Startup.Mcp");
        if (profiles.Count > 0 && startupLogger.IsEnabled(LogLevel.Information))
        {
            startupLogger.LogInformation("Loaded {Count} MCP connection profile(s).", profiles.Count);
        }

        // Retain adapter ownership across best-effort profile connections and fatal cleanup.
        try
        {
            foreach (var profile in profiles.Where(profile => profile.AutoConnect))
            {
                // Keep each connection attempt, failure report, and connected hook in one boundary.
                try
                {
                    var result = await adapter.ConnectAsync(profile, cancellationToken);
                    if (!result.Succeeded)
                    {
                        startupLogger.LogWarning(
                            "MCP profile '{ProfileId}' failed to auto-connect: {Error}",
                            profile.Id,
                            result.Status.Error);
                    }
                    else if (hookCoordinator is not null)
                    {
                        _ = await hookCoordinator.InvokeAsync(
                            HookPoint.McpConnected,
                            SessionId.New(),
                            null,
                            null,
                            Guid.NewGuid(),
                            0,
                            new Dictionary<string, string>
                            {
                                ["profileId"] = result.ProfileId,
                                ["capabilityCount"] = result.Capabilities.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                ["toolCount"] = result.Tools.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            },
                            cancellationToken: cancellationToken);
                    }
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    startupLogger.LogWarning(
                        "MCP profile '{ProfileId}' could not auto-connect: {Error}",
                        profile.Id,
                        sanitizer.Sanitize(exception.Message));
                }
            }

            return adapter;
        }
        catch
        {
            await adapter.DisposeAsync();
            throw;
        }
    }

    private static async Task InvokeMcpConnectedHookAsync(
        IHookCoordinator hookCoordinator,
        McpConnectionResult result,
        CancellationToken cancellationToken)
    {
        _ = await hookCoordinator.InvokeAsync(
            HookPoint.McpConnected,
            SessionId.New(),
            null,
            null,
            Guid.NewGuid(),
            0,
            new Dictionary<string, string>
            {
                ["profileId"] = result.ProfileId,
                ["capabilityCount"] = result.Capabilities.Count.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                ["toolCount"] = result.Tools.Count.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
            },
            cancellationToken: cancellationToken);
    }
}
