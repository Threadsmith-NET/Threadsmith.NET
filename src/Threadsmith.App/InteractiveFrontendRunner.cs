namespace Threadsmith.App;

using Microsoft.Extensions.Configuration;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using Threadsmith.Workspaces;
using TUIKit.Terminal;

/// <summary>Composes one selected frontend over the same interactive coordinator.</summary>
internal static class InteractiveFrontendRunner
{
    /// <summary>Owns the single terminal from its first emitted frame through host cleanup.</summary>
    internal static async Task<int> RunStartupAsync(
        Func<TuiKitSurface, SemanticStartupProgress, CancellationToken, Task<int>> initialize,
        CancellationTokenSource processCancellation,
        ITerminalBackend? backend = null,
        SemanticStartupProgress? progress = null,
        Func<string?>? resumeCommand = null,
        TextWriter? exitOutput = null,
        string? resumeShellLabel = null)
    {
        // Keep terminal startup, unsupported-terminal handling, and shutdown output together.
        try
        {
            // Own the surface until startup and workspace execution have both finished.
            var result = 1;
            string? failureDetail = null;
            await using (var surface = new TuiKitSurface(BuiltInThemes.Create()[0], processCancellation.Cancel, backend, deferWorkspace: true))
            {
                progress ??= new SemanticStartupProgress();
                using var observation = progress.ObserveProcess();
                await surface.RunAsync(
                    async token =>
                {
                    // Connect terminal cancellation and present the first startup frame.
                    await using var terminalCancellation = token.Register(processCancellation.Cancel);
                    await surface.BeginProcessStartupAsync(progress, () => observation.Snapshot, token);
                    progress.MarkFirstFrame();

                    // Acknowledge startup failures while the terminal surface is still available.
                    try
                    {
                        result = await initialize(surface, progress, token);
                        if (result is not 0 and not 130)
                        {
                            failureDetail = await surface.AcknowledgeStartupFailureAsync(string.Empty, token);
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException && progress.ReadyTimestamp is null)
                    {
                        failureDetail = await surface.AcknowledgeStartupFailureAsync(Program.FormatErrorDetails(exception), token);
                        result = 1;
                    }
                },
                    processCancellation.Token);
                processCancellation.Token.ThrowIfCancellationRequested();
            }

            if (failureDetail is not null)
            {
                // Preserve the complete bounded diagnostic after the alternate screen is restored.
                await Console.Error.WriteLineAsync(failureDetail);
            }

            return result;
        }
        catch (UnsupportedTerminalException exception)
        {
            await Console.Error.WriteLineAsync(exception.Message);
            return 2;
        }
        finally
        {
            if (resumeCommand?.Invoke() is { } command)
            {
                // Disposal above restores the normal console even when Ctrl+C cancels composition.
                // Shutdown output deliberately does not use the cancelled process token.
                var label = resumeShellLabel is null ? string.Empty : $" ({resumeShellLabel})";
                await (exitOutput ?? Console.Out).WriteLineAsync($"\nTo resume this session{label}:\n{command}");
            }
        }
    }

    /// <summary>Starts the selected frontend over identical shared interaction services.</summary>
    internal static Task RunAsync(ShellRunContext context, CancellationTokenSource processCancellation)
    {
        // Resolve session theme and display preferences before selecting the frontend.
        var (catalog, defaultId) = TuiThemeConfigurationLoader.Load(context.Configuration);
        var themes = new SessionThemePreferences(catalog, defaultId);
        var display = TuiDisplayOptions.Load(context.Configuration);

        // Only the explicitly selected retained frontend can enter interactive execution.
        if (context.CommandLine.InteractiveFrontend != InteractiveFrontendKind.TuiKit)
        {
            throw new InvalidOperationException("Interactive startup requires a selected frontend.");
        }

        return RunTuiKitAsync(context, themes, display, processCancellation);
    }

    private static async Task RunTuiKitAsync(ShellRunContext context, SessionThemePreferences themes, TuiDisplayOptions display, CancellationTokenSource processCancellation)
    {
        // Attach runtime services to the terminal surface created during early startup.
        var surface = context.EarlySurface ?? throw new InvalidOperationException("Interactive startup requires the early terminal surface.");
        await surface.AttachStartupServicesAsync(context.ImageArtifacts, context.ToolStatisticsHealth, context.YoloMode, processCancellation.Token);
        var coordinator = CreateCoordinator(context, themes, display, surface, surface.SetThemeAsync);

        // Read the question-bell preference from trusted configuration only.
        var trusted = ConfigurationBootstrap.BuildTrusted(context.Paths);
        using var trustedLifetime = trusted as IDisposable;
        surface.QuestionBellEnabled = trusted["tui:questions:audio"]?.Equals("bell", StringComparison.OrdinalIgnoreCase) == true;

        // Keep catalog production off the input thread and join it before releasing the application.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(processCancellation.Token);
        var catalog = Task.CompletedTask;
        if (context.Applications.Mentions is { } mentions)
        {
            surface.SetMentionSource(mentions.Read, () => mentions.Status);
            catalog = Task.Run(() => mentions.RunAsync(surface.MentionCatalogPublished, stop.Token), CancellationToken.None);
        }

        // Keep the question presenter attached only for the coordinator's lifetime.
        context.Applications.UserQuestions.Attach(coordinator.PresentUserQuestionAsync);
        try
        {
            await RunCoordinatorAsync(coordinator, context, processCancellation.Token);
        }
        finally
        {
            context.Applications.UserQuestions.Detach();
            surface.SetMentionSource(static () => null);
            await stop.CancelAsync();
            await catalog;
        }
    }

    private static InteractionCoordinator CreateCoordinator(
        ShellRunContext context,
        SessionThemePreferences themes,
        TuiDisplayOptions display,
        IInteractionSurface surface,
        Func<ConfiguredTheme, CancellationToken, Task> applyTheme)
    {
        // Gather frontend contributions and bounded startup diagnostics.
        var extensionHost = context.ExtensionHost ?? throw new InvalidOperationException("Interactive startup requires the extension host.");
        var names = AgentNameConfiguration.Load(context.Configuration);
        var terminalWarnings = surface is TuiKitSurface tuiKit ? tuiKit.ThemeDiagnostics : [];
        var themeCommands = new ThemeCommandContribution(themes, applyTheme, new UserConfigurationThemePreferenceStore(context.Paths.UserConfiguration, context.MaximumUserConfigurationBytes));

        // Compose the frontend-neutral coordinator over shared host services and preferences.
        return new InteractionCoordinator(
            new InteractionPresenter(context.Dispatcher, context.Projections),
            context.Events,
            surface,
            context.Models.Catalog,
            context.Applications.EffectiveStartupProfileId,
            context.Applications.SessionModelPreferences,
            extensionHost,
            context.Applications.SessionUsage,
            context.Configuration.GetValue("tui:footer:enabled", true),
            context.ToolStateManager,
            context.Applications.MutationApprovalPolicy,
            context.Models.ActiveModels is not null,
            context.Applications.ClaudeSkillCatalog,
            sessionLifecycleAvailable: true,
            displayOptions: display.ToInteractionOptions(),
            displayWarnings: themes.Catalog.Warnings.Concat(display.Diagnostics).Concat(context.Applications.StartupDisplayWarnings).Concat(names.Warnings).Concat(terminalWarnings).ToArray(),
            gitQueries: new GitQueryService(HostFoundation.LoadOperationalLimits(context.Configuration).Git),
            webFetchAuthorization: context.WebFetchAuthorization,
            directFetchApprovalPrompt: context.DirectFetchApprovalPrompt,
            frontendCommands: themeCommands,
            codeExploreOutputOptions: context.CodeExploreOutputOptions,
            standingPreferenceWarningThreshold: context.Configuration.GetValue(
                "tools:config:memories:standingPreferenceWarningThreshold",
                3),
            standingPreferenceWarningThresholdProvider: repositoryIdentity => context.Applications.MemoryOptions
                .Capture(repositoryIdentity)
                .StandingPreferenceWarningThreshold,
            agentDisplay: context.Applications.AgentDisplay,
            agentNames: names.Catalog,
            semanticStartupProgress: context.SemanticStartupProgress,
            commandPolicies: context.CommandPolicies,
            startupSessionId: context.CommandLine.RequestedSession,
            automaticMemoryHistory: context.AutomaticMemoryHistory);
    }

    private static Task RunCoordinatorAsync(InteractionCoordinator coordinator, ShellRunContext context, CancellationToken cancellationToken)
    {
        return coordinator.RunAsync(
        context.Paths.RepositoryRoot,
        context.CommandLine.RequestedTrust,
        context.CommandLine.RequestedSolution,
        context.Models.Status,
        context.Paths.RepositoryConfigurationDirectoryExistedAtStartup,
        cancellationToken);
    }
}
