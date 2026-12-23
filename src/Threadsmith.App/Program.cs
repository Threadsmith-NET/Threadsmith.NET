namespace Threadsmith.App;

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Extensions.Runtime;
using Threadsmith.Hooks;
using Threadsmith.Mcp;
using Threadsmith.Models.OpenAiCodex;
using Threadsmith.Telemetry;
using Threadsmith.Tools;

/// <summary>Process entry point and composition root for Threadsmith.NET.</summary>
public static class Program
{
    /// <summary>Runs the TUI or the headless command surface.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>Process exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args);
        }
        catch (OperationCanceledException)
        {
            await Console.Error.WriteLineAsync("Threadsmith was canceled.");
            return 130;
        }
        catch (Exception exception)
        {
            await Console.Error.WriteLineAsync(FormatFatalError(exception));
            return 1;
        }
    }

    /// <summary>Runs the composed application after the process-level failure boundary.</summary>
    internal static async Task<int> RunAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var startupProgress = new SemanticStartupProgress();

        // Parse host-owned switches before configuration so invalid command lines fail without side effects.
        var parsedCommandLine = CommandLineParser.Parse(args);
        if (parsedCommandLine.Error is { } commandLineError)
        {
            await Console.Error.WriteLineAsync(commandLineError);
            return 2;
        }

        // Handle version and help output before any configuration or host composition.
        var commandLine = parsedCommandLine.Options
            ?? throw new InvalidOperationException("Successful command-line parsing did not produce options.");
        if (commandLine.ShowVersion)
        {
            var informationalVersion = typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion
                ?? typeof(Program).Assembly.GetName().Version?.ToString()
                ?? "unknown";
            await Console.Out.WriteLineAsync(informationalVersion.Split('+', 2)[0]);
            return 0;
        }

        if (commandLine.ShowHelp)
        {
            await Console.Out.WriteLineAsync(
                "Threadsmith.NET\nUsage: threadsmith [--tui[=tuikit|original]] [--repository PATH] [--solution PATH] [--trust LEVEL] [--resume SESSION-ID] [--resume-database PATH] [--resume-artifacts PATH] [--thinking on|off] [--raw-model-log PATH] [--yolo] [REQUEST]\n"
                + "       threadsmith --mcp ACTION [PROFILE] [CAPABILITY] [key=value ...] [--confirm] [--revoke-current] [--allow-local-cleanup]\n"
                + "       threadsmith [--tui[=tuikit|original]] --codex-login | --codex-status | --codex-logout\n"
                + "       threadsmith --version\n"
                + "--yolo: session-only permission bypass; Ctrl+Alt+Y toggles while idle. Retained across /new, never restored after host restart.");
            return 0;
        }

        // Normalize the conversational authentication alias into the standalone host action.
        var codexAuthenticationAction = commandLine.CodexAuthenticationAction;
        if (codexAuthenticationAction is null
            && commandLine.RequestArguments.Count is 2 or 3
            && string.Equals(commandLine.RequestArguments[0], "/auth", StringComparison.OrdinalIgnoreCase)
            && string.Equals(commandLine.RequestArguments[1], "openai-codex", StringComparison.OrdinalIgnoreCase))
        {
            codexAuthenticationAction = commandLine.RequestArguments.Count == 3
                ? commandLine.RequestArguments[2].ToLowerInvariant()
                : "login";
        }

        if (codexAuthenticationAction is not null)
        {
            return await RunCodexAuthenticationAsync(
                codexAuthenticationAction,
                commandLine.UseInteractiveTerminal,
                CancellationToken.None);
        }

        // Own process cancellation and tolerate callbacks racing with shutdown.
        using var processCancellation = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            try
            {
                processCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A process-global callback can race with shutdown after it is unregistered.
            }
        }

        // Keep the process callback registered only while the selected startup path is running.
        Console.CancelKeyPress += Cancel;
        try
        {
            if (commandLine.UseInteractiveTerminal && commandLine.McpAction is null)
            {
                // Capture the launch shell so shutdown can print a correctly quoted resume command.
                var (launchShell, launchLabel) = ResumeShellDetection.Capture();
                var resumeShell = launchShell == ResumeShell.Unknown
                    ? OperatingSystem.IsWindows() ? ResumeShell.PowerShell : ResumeShell.Posix
                    : launchShell;
                var resumeLabel = launchShell == ResumeShell.Unknown
                    ? $"{(OperatingSystem.IsWindows() ? "PowerShell" : "POSIX shell")} fallback; {(launchLabel.Length == 0 ? "launch shell not identified" : launchLabel)}"
                    : launchLabel;
                string? resumeCommand = null;

                // Begin terminal ownership before composing services that may report startup progress.
                return await InteractiveFrontendRunner.RunStartupAsync(
                    (surface, progress, token) => ComposeAsync(args, commandLine, processCancellation, progress, surface, command => resumeCommand = command, token, resumeShell),
                    processCancellation,
                    progress: startupProgress,
                    resumeCommand: () => resumeCommand,
                    resumeShellLabel: resumeLabel);
            }

            // Headless and MCP modes compose the same host without a terminal surface.
            return await ComposeAsync(args, commandLine, processCancellation, startupProgress, null, null, processCancellation.Token);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    /// <summary>Formats a bounded single-line fatal error without exposing a stack trace.</summary>
    internal static string FormatFatalError(Exception exception)
    {
        return FormatErrorDetails(exception, "Threadsmith could not start or continue: ");
    }

    /// <summary>Preserves nested error causes in a sanitized, bounded diagnostic shared by startup surfaces.</summary>
    internal static string FormatErrorDetails(Exception exception, string prefix = "")
    {
        // Collect distinct nested causes while retaining the outer error context.
        ArgumentNullException.ThrowIfNull(exception);
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var detail = current.Message.Trim();
            if (detail.Length > 0 && !messages.Exists(message => message.Contains(detail, StringComparison.Ordinal)))
            {
                messages.Add(detail);
            }
        }

        // Sanitize and normalize whitespace before adding a bounded user-facing prefix.
        var message = string.Join(
            ' ',
            new SecretOutputSanitizer().Sanitize(string.Join(" ", messages)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (message.Length == 0)
        {
            message = "An unexpected error occurred.";
        }

        message = prefix + message;

        // Keep both the outer setting/file context and the underlying cause when a diagnostic is long.
        return message.Length > 512 ? message[..255] + "…" + message[^256..] : message;
    }

    /// <summary>Runs the standalone host-owned Codex authentication surface.</summary>
    /// <param name="action">Authentication action.</param>
    /// <param name="useInteractiveTerminal">Whether browser-loopback login may be used.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Process exit code.</returns>
    internal static async Task<int> RunCodexAuthenticationAsync(
        string action,
        bool useInteractiveTerminal,
        CancellationToken cancellationToken)
    {
        // Scope the standalone authentication transport and credential/catalog services.
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var oauth = new OpenAiCodexOAuthManager(httpClient);
        var cache = new OpenAiCodexCatalogCache();

        // Dispatch the requested authentication action and return its process exit code.
        switch (action)
        {
            case "status":
                // Report whether stored authentication is currently usable.
                var status = await oauth.GetStatusAsync(cancellationToken);
                await Console.Out.WriteLineAsync(
                    (status.IsAuthenticated
                        ? $"OpenAI Codex authenticated; token expires {status.ExpiresAt:O}."
                        : "OpenAI Codex is not authenticated.")
                    .AsMemory(),
                    cancellationToken);
                return status.IsAuthenticated ? 0 : 1;
            case "logout":
                // Remove credentials together with the cached model metadata.
                await oauth.LogoutAsync();
                await cache.ClearAsync();
                await Console.Out.WriteLineAsync("OpenAI Codex authentication removed from Threadsmith.".AsMemory(), cancellationToken);
                return 0;
            case "login":
                // Select browser-loopback or device authorization according to terminal mode.
                if (useInteractiveTerminal)
                {
                    var listener = new LoopbackOAuthCallbackListener();
                    var listenerReservation = listener.ReserveRedirectUri(1455);
                    var redirectUri = new Uri($"http://localhost:{listenerReservation.Port}/auth/callback");
                    var challenge = OpenAiCodexOAuthManager.CreateBrowserChallenge(redirectUri);
                    await new SystemBrowserLauncher().LaunchAsync(challenge.AuthorizationUri, cancellationToken);
                    var callback = await listener.WaitForCallbackAsync(listenerReservation, cancellationToken);
                    await oauth.CompleteBrowserAsync(challenge, callback, cancellationToken);
                }
                else
                {
                    var challenge = await oauth.StartDeviceAsync(cancellationToken);
                    await Console.Out.WriteLineAsync($"Open {challenge.VerificationUri} and enter code {challenge.UserCode}.".AsMemory(), cancellationToken);
                    await oauth.CompleteDeviceAsync(challenge, TimeSpan.FromMinutes(10), cancellationToken);
                }

                var accessToken = await oauth.GetAccessTokenAsync(cancellationToken)
                    ?? throw new InvalidOperationException("Codex authentication completed without an access token.");

                // Discover and persist the model catalog after authentication completes.
                await Console.Out.WriteLineAsync("Getting latest Codex model list...".AsMemory(), cancellationToken);
                var catalog = await new OpenAiCodexCatalogClient(httpClient)
                    .DiscoverAsync(accessToken, cancellationToken: cancellationToken);
                await cache.SaveAsync(catalog, cancellationToken);
                await Console.Out.WriteLineAsync($"OpenAI Codex authenticated; discovered {catalog.Models.Count} models.".AsMemory(), cancellationToken);
                return 0;
            default:
                await Console.Error.WriteLineAsync(
                    "Unknown Codex authentication action; use login, status, or logout.".AsMemory(),
                    cancellationToken);
                return 2;
        }
    }

    /// <summary>
    /// Preserves the existing testable entry point while delegating first-launch configuration work to
    /// the dedicated configuration bootstrap phase.
    /// </summary>
    /// <param name="userConfigPath">The absolute user configuration file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static Task ScaffoldUserConfigurationIfMissingAsync(string userConfigPath, CancellationToken cancellationToken = default)
    {
        return ConfigurationBootstrap.ScaffoldUserConfigurationIfMissingAsync(userConfigPath, cancellationToken);
    }

    private static async Task<int> ComposeAsync(
        string[] args,
        CommandLineOptions commandLine,
        CancellationTokenSource processCancellation,
        SemanticStartupProgress progress,
        Threadsmith.Tui.TuiKit.TuiKitSurface? surface,
        Action<string?>? captureResumeCommand,
        CancellationToken cancellationToken,
        ResumeShell resumeShell = ResumeShell.Unknown)
    {
        // Resolve every configuration path once so all later phases share one normalized repository identity.
        var paths = progress.Run("configuration.paths", "Configuration paths", () => ConfigurationBootstrap.ResolvePaths(commandLine.RequestedRepository), cancellationToken);
        await progress.RunAsync("configuration.scaffold", "User configuration", token => ScaffoldUserConfigurationIfMissingAsync(paths.UserConfiguration, token), cancellationToken);

        // Build the effective configuration only after bounding untrusted repository-owned files.
        IConfigurationRoot? configuration = null;
        IConfigurationRoot? trustedConfiguration = null;
        var policyBinding = new SessionPolicyBinding();
        policyBinding.YoloMode.TrySetEnabled(commandLine.Yolo);
        try
        {
            configuration = progress.Run("configuration.load", "Load configuration", () => ConfigurationBootstrap.Build(args, paths, commandLine), cancellationToken);
            trustedConfiguration = progress.Run("configuration.trusted", "Trusted configuration", () => ConfigurationBootstrap.BuildTrusted(paths), cancellationToken);
            policyBinding.Publish(progress.Run("configuration.policy", "Security policy", () => SecurityPolicyConfigurationLoader.Load(paths, Guid.NewGuid(), 1), cancellationToken));
            foreach (var diagnostic in policyBinding.Current.Diagnostics)
            {
                await ReportAsync(diagnostic);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException)
        {
            (configuration as IDisposable)?.Dispose();
            (trustedConfiguration as IDisposable)?.Dispose();
            await ReportAsync(ConfigurationBootstrap.FormatLoadError(exception));
            return 2;
        }
        catch
        {
            (configuration as IDisposable)?.Dispose();
            (trustedConfiguration as IDisposable)?.Dispose();
            throw;
        }

        // Retain configuration ownership and apply startup display preferences to the early surface.
        using var configurationLifetime = configuration as IDisposable;
        using var trustedConfigurationLifetime = trustedConfiguration as IDisposable;
        if (surface is not null)
        {
            await surface.ConfigureStartupAsync(configuration, cancellationToken);
        }

        // Use concise phase-local aliases while retaining normalized values from the immutable startup records.
        var repositoryRoot = paths.RepositoryRoot;
        var useInteractiveTerminal = commandLine.UseInteractiveTerminal
            && commandLine.McpAction is null;

        // Attach metadata-only startup timing to the process logging lifetime.
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddDebug());
        var startupLogger = loggerFactory.CreateLogger("Threadsmith.Startup");
        progress.AttachReporter(snapshot =>
        {
            if (startupLogger.IsEnabled(LogLevel.Information))
            {
                startupLogger.LogInformation(
                    "Startup {OperationId} {State} in {ElapsedMilliseconds} ms; start={StartedTimestamp}, firstFrame={FirstFrameTimestamp}, ready={ReadyTimestamp}.",
                    snapshot.Id,
                    snapshot.State,
                    snapshot.Elapsed.TotalMilliseconds,
                    snapshot.Started,
                    progress.FirstFrameTimestamp,
                    progress.ReadyTimestamp);
            }
        });

        // Load deployed prompts and bounded repository overrides before constructing consumers.
        var promptLoader = await progress.RunAsync(
            "prompts.deployed",
            "Deployed prompts",
            token => DeployedPromptLoader.LoadAsync(
            AppContext.BaseDirectory,
            trustedConfiguration.GetSection("context:deployedPrompts:limits").Get<DeployedPromptLoadLimits>(options => options.ErrorOnUnknownConfiguration = true) ?? new(),
            token),
            cancellationToken);
        promptLoader.PublishRepository(await progress.RunAsync(
            "prompts.repository",
            "Repository prompt overrides",
            token => promptLoader.LoadRepositoryAsync(
            paths.RepositoryRoot,
            paths.UserConfiguration,
            token),
            cancellationToken));

        // Report prompt catalog metadata without logging prompt contents.
        var promptLogger = loggerFactory.CreateLogger("Threadsmith.Context.DeployedPrompts");
        if (promptLogger.IsEnabled(LogLevel.Information))
        {
            promptLogger.LogInformation(
                "Loaded {PromptCount} deployed prompt assets totaling {PromptBytes} bytes with catalog digest {CatalogDigest}.",
                promptLoader.Assets.Count,
                promptLoader.TotalBytes,
                promptLoader.CatalogDigest);
        }

        // Initialize durable state and shared host services before composing applications that consume them.
        await using var foundation = await HostFoundation.CreateAsync(
            configuration,
            trustedConfiguration,
            paths,
            loggerFactory,
            promptLoader,
            policyBinding,
            progress,
            cancellationToken);

        // Compose model transport, catalogs, migration, selection, and offline fallback as one owned phase.
        ModelServices composedModels;
        try
        {
            composedModels = await ModelComposition.CreateAsync(
                configuration,
                paths,
                foundation.SecretResolver,
                loggerFactory,
                commandLine.RawModelLogPath,
                trustedConfiguration,
                foundation.ArtifactStore,
                progress,
                cancellationToken);
        }
        catch (InvalidOperationException exception) when (!string.IsNullOrWhiteSpace(commandLine.RawModelLogPath))
        {
            await ReportAsync(exception.Message);
            return 2;
        }

        using var models = composedModels;
        models.SessionPreferences.SetIncludeReasoningText(commandLine.IncludeReasoningText);

        // Capability-backed hook transports must exist before optional integrations publish
        // their connected lifecycle boundaries.
        foundation.HookCoordinator.RegisterAdapter(new Threadsmith.Hooks.McpHookAdapter(
            (descriptor, envelope, cancellationToken) => InvokeCapabilityHookAsync(
                foundation.ToolPipeline,
                descriptor,
                envelope,
                cancellationToken)));
        foundation.HookCoordinator.RegisterAdapter(new ExtensionHookAdapter(
            (descriptor, envelope, cancellationToken) => InvokeCapabilityHookAsync(
                foundation.ToolPipeline,
                descriptor,
                envelope,
                cancellationToken)));

        // Compose MCP before the dispatcher so startup, commands, headless use, and shutdown share one authority.
        await using var mcp = await IntegrationComposition.CreateMcpManagerAsync(
            trustedConfiguration,
            useInteractiveTerminal,
            foundation.SecretResolver,
            foundation.Sanitizer,
            foundation.ToolRegistry,
            foundation.ToolStateManager,
            foundation.ToolPipeline,
            paths.RepositoryRoot,
            loggerFactory,
            foundation.PromptLoader,
            foundation.HookCoordinator,
            policyBinding,
            progress,
            cancellationToken);

        // Compose all command applications around one shared context, policy, and mutation coordinator.
        await using var applications = await ApplicationComposition.CreateAsync(
            new ApplicationCompositionInputs
            {
                Host = new HostCompositionInputs
                {
                    Configuration = configuration,
                    PolicyBinding = policyBinding,
                    ConfigurationArguments = [.. args.Where(argument => argument.StartsWith("--set:", StringComparison.Ordinal))],
                    TrustedConfiguration = trustedConfiguration,
                    Paths = paths,
                    LoggerFactory = loggerFactory,
                    Events = foundation.Events,
                    Projections = foundation.Projections,
                    ExecutionLimits = foundation.ExecutionLimits,
                    OperationalLimits = foundation.OperationalLimits,
                    Sanitizer = foundation.Sanitizer,
                    PromptAppendLoader = foundation.PromptAppendLoader,
                    PromptLoader = foundation.PromptLoader,
                    AutomaticMemoryNotifications = surface,
                    Budget = foundation.Budget,
                },
                Persistence = new PersistenceCompositionInputs
                {
                    ConversationStore = foundation.ConversationStore,
                    RepositoryMemoryStore = foundation.RepositoryMemoryStore,
                    ToolStatistics = foundation.ToolStatistics,
                    SessionLifecycleStore = foundation.SessionLifecycleStore,
                    SessionRestorer = foundation.SessionRestorer,
                    ArtifactStore = foundation.ArtifactStore,
                    ExecutionCheckpoints = foundation.ExecutionCheckpoints,
                    DelegationCheckpoints = foundation.DelegationCheckpoints,
                    SkillStateStore = foundation.SkillStateStore,
                    HookStore = foundation.HookStore,
                    EvidenceStore = foundation.EvidenceStore,
                    RepositoryFacts = foundation.RepositoryFacts,
                },
                Tools = new ToolPolicyCompositionInputs
                {
                    ToolPipeline = foundation.ToolPipeline,
                    ToolRegistry = foundation.ToolRegistry,
                    ToolStateManager = foundation.ToolStateManager,
                    CodeExploreOutputOptions = foundation.CodeExploreOutputOptions,
                    WebFetchAuthorization = foundation.WebFetchAuthorization,
                    RepositorySecretProvider = foundation.RepositorySecretProvider,
                    ProcessManager = foundation.ProcessManager,
                    HookCoordinator = foundation.HookCoordinator,
                },
                Semantic = new SemanticCompositionInputs
                {
                    SemanticEngines = foundation.SemanticEngines,
                    SemanticLifecycleObserver = foundation.SemanticLifecycleObserver,
                    SemanticMutations = foundation.SemanticMutations,
                    SemanticRefreshCoordinator = foundation.SemanticRefreshCoordinator,
                    RepositoryFileObserver = foundation.RepositoryFileObserver,
                    SemanticRefreshPublicationGate = foundation.SemanticRefreshPublicationGate,
                },
                Integration = new IntegrationCompositionInputs
                {
                    McpManager = mcp,
                    Models = models,
                },
            },
            progress,
            cancellationToken);
        var dispatcher = applications.Dispatcher;

        // MCP management is machine-oriented and must reach its single JSON projection before optional
        // extension startup can write diagnostics. Ordinary terminal modes retain extension composition.
        ExtensionHost? extensionHost = null;
        if (IntegrationComposition.ShouldComposeExtensionHost(commandLine))
        {
            using var extensionStartup = progress.Begin("extensions", "Extension host configuration", cancellationToken: cancellationToken);
            extensionHost = await IntegrationComposition.CreateExtensionHostAsync(
                repositoryRoot,
                useInteractiveTerminal,
                foundation.Events,
                foundation.ExtensionCapabilityRegistry,
                foundation.ExtensionLeaseAuthority,
                loggerFactory,
                configuration,
                policyBinding,
                surface is null ? null : ReportAsync,
                foundation.SecretResolver,
                async (sessionId, token) =>
                {
                    // Admit session trust only when the projection matches the composed repository.
                    var state = await foundation.Projections.GetAsync<SessionProjection>(new ProjectionKey("session", sessionId.Value.ToString("D")), token);
                    if (state?.RepositoryPath is { } path && string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot)),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        return state.RepositoryTrust ?? RepositoryTrustLevel.UntrustedInspection;
                    }

                    // Missing or mismatched projections cannot supply repository authority.
                    return RepositoryTrustLevel.UntrustedInspection;
                },
                cancellationToken);
            extensionStartup?.Complete();
        }

        // Run the chosen terminal mode only after its required host services are ready.
        try
        {
            return await ShellRunner.RunAsync(
                new ShellRunContext
                {
                    EarlySurface = surface,
                    YoloMode = policyBinding.YoloMode,
                    ImageArtifacts = foundation.ArtifactStore,
                    ToolStatisticsHealth = foundation.ToolStatistics,
                    SemanticStartupProgress = foundation.SemanticEngines.StartupProgress,
                    CommandLine = commandLine,
                    Paths = paths,
                    Configuration = configuration,
                    MaximumUserConfigurationBytes = trustedConfiguration.GetValue("repository:configurationBytes", 1024 * 1024),
                    Dispatcher = dispatcher,
                    Projections = foundation.Projections,
                    Events = foundation.Events,
                    Models = models,
                    Applications = applications,
                    AutomaticMemoryHistory = applications.AutomaticMemoryHistory,
                    ExtensionHost = extensionHost,
                    ToolStateManager = foundation.ToolStateManager,
                    CodeExploreOutputOptions = foundation.CodeExploreOutputOptions,
                    WebFetchAuthorization = foundation.WebFetchAuthorization,
                    DirectFetchApprovalPrompt = foundation.DirectFetchApprovalPrompt,
                    CommandPolicies = foundation.ToolPipeline.CommandPolicies,
                },
                processCancellation);
        }
        finally
        {
            if (captureResumeCommand is not null)
            {
                var active = applications.SessionLifecycle.ActiveSession;
                var projection = active is null ? null : foundation.Projections.GetSession(active.SessionId);
                var storage = ConfigurationBootstrap.ResolvePersistencePaths(configuration, paths);
                captureResumeCommand(SessionResumeCommand.Create(
                    active,
                    projection?.RepositoryPath ?? paths.RepositoryRoot,
                    projection?.SolutionPath,
                    Environment.ProcessPath,
                    typeof(Program).Assembly.Location,
                    resumeShell,
                    storage.DatabasePath,
                    storage.ArtifactDirectory));
            }
        }

        async Task ReportAsync(string message)
        {
            if (surface is null)
            {
                await Console.Error.WriteLineAsync(message.AsMemory(), cancellationToken);
            }
            else
            {
                await surface.ReportStartupDiagnosticAsync(message, cancellationToken);
            }
        }
    }

    private static async Task<HookHandlerResult> InvokeCapabilityHookAsync(
        IToolInvocationPipeline toolPipeline,
        HookHandlerDescriptor descriptor,
        HookInvocationEnvelope envelope,
        CancellationToken cancellationToken)
    {
        // Resolve the approved immutable capability registration before invoking the hook.
        (var toolId, var registration) = ResolveCapabilityHookRegistration(
            toolPipeline,
            descriptor);

        // Invoke through the ordinary host pipeline with the hook's session and storage binding.
        var result = await toolPipeline.InvokeAsync(
            new ToolInvocationRequest
            {
                ExpectedRegistration = registration,
                StorageBinding = envelope.StorageBinding,
                SessionId = envelope.SessionId,
                RunId = envelope.RunId ?? default,
                Phase = RunPhase.Intake,
                ToolId = toolId,
                ArgumentsJson = JsonSerializer.Serialize(envelope),
                Context = new ToolInvocationContext
                {
                    RepositoryPath = envelope.RepositoryIdentity ?? Directory.GetCurrentDirectory(),
                    TrustLevel = RepositoryTrustLevel.UntrustedInspection,
                    AllowedToolIds = [toolId],
                    RequestedBy = $"hook:{descriptor.Identity.Id.Value}",
                },
            },
            cancellationToken);

        // Translate transport failures or absent output before decoding a host-owned hook result.
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.ResultJson))
        {
            return new HookFailureResult(
                result.ErrorClassification.ToString(),
                result.Error ?? "The capability hook failed.");
        }

        return JsonSerializer.Deserialize<HookHandlerResult>(result.ResultJson)
            ?? new HookFailureResult("malformed-capability-result", "The capability hook returned malformed output.");
    }

    private static (string ToolId, ToolRegistration Registration) ResolveCapabilityHookRegistration(
        IToolInvocationPipeline toolPipeline,
        HookHandlerDescriptor descriptor)
    {
        // Require the concrete host registry rather than accepting a foreign pipeline.
        if (toolPipeline is not ToolInvocationPipeline concretePipeline)
        {
            throw new InvalidOperationException("Capability hooks require the host-owned tool pipeline.");
        }

        // Decode the adapter-specific approved target and locate its current registration.
        var target = descriptor.Target.Split("::", StringSplitOptions.None);
        var toolId = descriptor.AdapterKind switch
        {
            HookAdapterKind.Mcp when target.Length == 4 => target[3],
            HookAdapterKind.Extension when target.Length == 2 => target[1],
            _ => throw new InvalidOperationException(
                "MCP hook targets must be 'profile::server::schema-digest::tool' and extension hook targets must be 'generation::tool'."),
        };
        var registration = concretePipeline.Registry.GetRegistration(toolId);

        // Match the server/schema or extension generation against the approved target identity.
        var identityMatches = descriptor.AdapterKind switch
        {
            HookAdapterKind.Mcp when registration.Implementation is McpImportedTool mcp =>
                string.Equals(mcp.Profile.Id, target[0], StringComparison.Ordinal)
                && string.Equals(mcp.Capability.ServerName, target[1], StringComparison.Ordinal)
                && string.Equals(
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mcp.Capability.InputSchemaJson ?? "{}")))
                        .ToLowerInvariant(),
                    target[2],
                    StringComparison.Ordinal),
            HookAdapterKind.Extension when registration.Implementation is CapabilityProxy extension =>
                Guid.TryParse(target[0], out var generationId)
                && extension.GenerationId == new ExtensionGenerationId(generationId),
            _ => false,
        };

        // Return only registrations whose immutable identity still matches the hook declaration.
        return identityMatches
            ? (toolId, registration)
            : throw new InvalidOperationException("The connected capability does not match the hook's approved immutable identity.");
    }
}
