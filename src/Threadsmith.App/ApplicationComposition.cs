namespace Threadsmith.App;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Embeddings.Local;
using Threadsmith.Execution;
using Threadsmith.Hooks;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Mcp;
using Threadsmith.Models;
using Threadsmith.Persistence;
using Threadsmith.Reranking.Local;
using Threadsmith.Skills;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Threadsmith.Validation;
using Threadsmith.Workspaces;

/// <summary>Composes session, mutation, repository, and validation command applications.</summary>
internal static class ApplicationComposition
{
    /// <summary>Composes background extraction with the same policy authority as foreground model calls.</summary>
    internal static AutomaticMemoryWorker CreateAutomaticMemoryWorker(
        IModelProvider model,
        ITextEmbeddingGenerator embeddings,
        Func<string, IAutomaticMemoryStore> captureStore,
        IOutputSanitizer sanitizer,
        ILogger<AutomaticMemoryWorker> logger,
        IPromptLoader prompts,
        IHookCoordinator hooks,
        SessionUsageProjection usage,
        Func<AutomaticTurnSummary, CancellationToken, Task> persisted,
        Func<AutomaticMemoryTurnSnapshot, ModelRequestUsageId, ModelUsage?, CancellationToken, Task> requestCompleted,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        return new AutomaticMemoryWorker(
            model,
            embeddings,
            captureStore,
            sanitizer,
            logger,
            prompts,
            usage,
            persisted,
            clock,
            requestCompleted: requestCompleted,
            hooks: hooks);
    }

    /// <summary>Composes agent discovery and policy without starting model or inference services.</summary>
    internal static AgentCatalog CreateAgentCatalog(
        IConfiguration trustedConfiguration,
        string repositoryRoot,
        string applicationBaseDirectory,
        SkillCatalogOptions catalogOptions,
        PolicyStoreResourceLimits policyLimits,
        string? userProfileDirectory = null)
    {
        // Agent approvals are independent of skills and repository-controlled configuration.
        var userProfile = userProfileDirectory ?? HostStoragePaths.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var policy = new SkillTrustPolicySnapshot
        {
            TrustedSignerPublicKeys = trustedConfiguration.GetSection("agents:trustedSigners").Get<Dictionary<string, string>>() ?? [],
            AllowlistedDigests = trustedConfiguration.GetSection("agents:allowlistedPackages").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
            EnabledSelectors = trustedConfiguration.GetSection("agents:enabledSelectors").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
            DisabledSelectors = trustedConfiguration.GetSection("agents:disabledSelectors").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
            RevokedDigests = trustedConfiguration.GetSection("agents:revokedDigests").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
            DeniedSkillIds = trustedConfiguration.GetSection("agents:deniedAgentIds").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
            DeniedPublishers = trustedConfiguration.GetSection("agents:deniedPublishers").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
            RevokedSigners = trustedConfiguration.GetSection("agents:revokedSigners").Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
        };

        // The caller owns refresh, registration, and disposal of this same catalog instance.
        return new AgentCatalog(
            [
                new(SkillScope.Maintained, Path.Combine(applicationBaseDirectory, "agents"), "application:agents", IsMaintained: true),
                new(SkillScope.User, Path.Combine(userProfile, ".threadsmith", "agents"), "user:~/.threadsmith/agents"),
                new(SkillScope.Repository, Path.Combine(repositoryRoot, ".threadsmith", "agents"), "repository:.threadsmith/agents", IsRepositoryControlled: true),
            ],
            Path.Combine(userProfile, ".threadsmith", "agent-policy.json"),
            policy,
            catalogOptions,
            policyLimits);
    }

    /// <summary>Prevents repository skill metadata from widening host discovery and activation ceilings.</summary>
    internal static ClaudeSkillCompatibilityOptions LoadClaudeSkillLimits(IConfiguration configuration, IConfiguration trustedConfiguration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(trustedConfiguration);

        // Read trusted compatibility ceilings and the effective discovery preferences.
        const string section = "skills:claudeLimits";
        var trusted = trustedConfiguration.GetSection(section).Get<ClaudeSkillCompatibilityOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        var effective = configuration.GetSection(section).Get<ClaudeSkillCompatibilityOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? trusted;

        // Repository preferences may narrow each bound but cannot raise the host ceiling.
        return new()
        {
            MaximumRoots = Math.Min(effective.MaximumRoots, trusted.MaximumRoots),
            MaximumCandidates = Math.Min(effective.MaximumCandidates, trusted.MaximumCandidates),
            MaximumFrontmatterBytes = Math.Min(effective.MaximumFrontmatterBytes, trusted.MaximumFrontmatterBytes),
            MaximumInstructionBytes = Math.Min(effective.MaximumInstructionBytes, trusted.MaximumInstructionBytes),
            MaximumFiles = Math.Min(effective.MaximumFiles, trusted.MaximumFiles),
            MaximumAggregateBytes = Math.Min(effective.MaximumAggregateBytes, trusted.MaximumAggregateBytes),
        };
    }

    /// <summary>Combines trusted catalogLimits ceilings with narrower repository-inclusive settings.</summary>
    internal static SkillCatalogOptions LoadSkillCatalogLimits(IConfiguration configuration, IConfiguration trustedConfiguration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(trustedConfiguration);

        // Bind trusted and effective catalog bounds independently.
        const string section = "skills:catalogLimits";
        var trusted = trustedConfiguration.GetSection(section).Get<SkillCatalogOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        var effective = configuration.GetSection(section).Get<SkillCatalogOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? trusted;

        // Intersect every catalog resource preference with its trusted ceiling.
        return new()
        {
            MaximumManifestBytes = Math.Min(effective.MaximumManifestBytes, trusted.MaximumManifestBytes),
            MaximumPackages = Math.Min(effective.MaximumPackages, trusted.MaximumPackages),
            MaximumAssetsPerPackage = Math.Min(effective.MaximumAssetsPerPackage, trusted.MaximumAssetsPerPackage),
            MaximumAssetBytes = Math.Min(effective.MaximumAssetBytes, trusted.MaximumAssetBytes),
            MaximumTextCharacters = Math.Min(effective.MaximumTextCharacters, trusted.MaximumTextCharacters),
            MaximumRequiredTools = Math.Min(effective.MaximumRequiredTools, trusted.MaximumRequiredTools),
            MaximumContractVersions = Math.Min(effective.MaximumContractVersions, trusted.MaximumContractVersions),
            MaximumApprovalCategories = Math.Min(effective.MaximumApprovalCategories, trusted.MaximumApprovalCategories),
            MaximumWorkloads = Math.Min(effective.MaximumWorkloads, trusted.MaximumWorkloads),
            MaximumModelProfiles = Math.Min(effective.MaximumModelProfiles, trusted.MaximumModelProfiles),
            MaximumIdentifierCharacters = Math.Min(effective.MaximumIdentifierCharacters, trusted.MaximumIdentifierCharacters),
            MaximumVersionCharacters = Math.Min(effective.MaximumVersionCharacters, trusted.MaximumVersionCharacters),
            MaximumPathCharacters = Math.Min(effective.MaximumPathCharacters, trusted.MaximumPathCharacters),
        };
    }

    /// <summary>Combines trusted schemaLimits ceilings with narrower repository-inclusive settings.</summary>
    internal static SkillSchemaOptions LoadSkillSchemaLimits(IConfiguration configuration, IConfiguration trustedConfiguration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(trustedConfiguration);

        // Bind trusted and effective schema-validation bounds independently.
        const string section = "skills:schemaLimits";
        var trusted = trustedConfiguration.GetSection(section).Get<SkillSchemaOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        var effective = configuration.GetSection(section).Get<SkillSchemaOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? trusted;

        // Keep every effective schema bound within its trusted host ceiling.
        return new()
        {
            MaximumSchemaBytes = Math.Min(effective.MaximumSchemaBytes, trusted.MaximumSchemaBytes),
            MaximumValueBytes = Math.Min(effective.MaximumValueBytes, trusted.MaximumValueBytes),
            MaximumDepth = Math.Min(effective.MaximumDepth, trusted.MaximumDepth),
            MaximumProperties = Math.Min(effective.MaximumProperties, trusted.MaximumProperties),
            MaximumArrayItems = Math.Min(effective.MaximumArrayItems, trusted.MaximumArrayItems),
            MaximumPropertyNameCharacters = Math.Min(effective.MaximumPropertyNameCharacters, trusted.MaximumPropertyNameCharacters),
            MaximumEnumValues = Math.Min(effective.MaximumEnumValues, trusted.MaximumEnumValues),
            MaximumMetadataCharacters = Math.Min(effective.MaximumMetadataCharacters, trusted.MaximumMetadataCharacters),
        };
    }

    /// <summary>Combines trusted installerLimits ceilings with narrower repository-inclusive settings.</summary>
    internal static SkillInstallerOptions LoadSkillInstallerLimits(IConfiguration configuration, IConfiguration trustedConfiguration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(trustedConfiguration);

        // Read trusted installation ceilings and effective archive preferences.
        const string section = "skills:installerLimits";
        var trusted = trustedConfiguration.GetSection(section).Get<SkillInstallerOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        var effective = configuration.GetSection(section).Get<SkillInstallerOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? trusted;

        // Bound archive size, extracted bytes, and file count by trusted limits.
        return new()
        {
            MaximumArchiveBytes = Math.Min(effective.MaximumArchiveBytes, trusted.MaximumArchiveBytes),
            MaximumExtractedBytes = Math.Min(effective.MaximumExtractedBytes, trusted.MaximumExtractedBytes),
            MaximumFiles = Math.Min(effective.MaximumFiles, trusted.MaximumFiles),
        };
    }

    /// <summary>Creates the shared context assembler, session state, governed mutation path, and dispatcher.</summary>
    internal static async Task<ApplicationServices> CreateAsync(ApplicationCompositionInputs inputs, SemanticStartupProgress? startupProgress = null, CancellationToken cancellationToken = default)
    {
        // Create the locally owned embedding resources before composing their consumers.
        ArgumentNullException.ThrowIfNull(inputs);
        var embeddings = new LocalTextEmbeddingGenerator(inputs.Host.Configuration.GetValue("embeddings:disposalTimeoutMilliseconds", 10000));
        LocalTextCrossEncoder? reranker = null;
        HybridRepositoryMemoryRetriever? memoryRetriever = null;

        // Transfer inference resources only with a complete result; otherwise unwind partial creation.
        try
        {
            reranker = new LocalTextCrossEncoder(GetRerankerCpuThreads(inputs.Host.Configuration), inputs.Host.Configuration.GetValue("reranking:disposalTimeoutMilliseconds", 10000));
            memoryRetriever = new HybridRepositoryMemoryRetriever(inputs.Persistence.RepositoryMemoryStore, embeddings, reranker);
            return await CreateCoreAsync(inputs, embeddings, reranker, memoryRetriever, startupProgress ?? new SemanticStartupProgress(), cancellationToken);
        }
        catch
        {
            memoryRetriever?.Dispose();
            if (reranker is not null)
            {
                await reranker.DisposeAsync();
            }

            await embeddings.DisposeAsync();
            throw;
        }
    }

    /// <summary>Builds the always-active production command middleware pipeline.</summary>
    /// <param name="loggerFactory">The shared logger factory.</param>
    /// <returns>Exactly one metadata-only telemetry middleware. Existing logger and activity filtering controls emission; repository configuration cannot alter activation or fields.</returns>
    internal static ICommandMiddleware[] CreateProductionMiddleware(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        return
        [
            new CommandTelemetryMiddleware(loggerFactory.CreateLogger<CommandTelemetryMiddleware>()),
        ];
    }

    /// <summary>Returns the active transactional baseline when one has been registered for mutation.</summary>
    internal static WorkspaceBaseline? TryGetWorkspaceBaseline(
        ITransactionalWorkspaceResolver? resolver,
        WorkspaceId? workspaceId)
    {
        // A missing resolver or workspace leaves no transactional baseline to inspect.
        if (resolver is null || workspaceId is null)
        {
            return null;
        }

        // A workspace not yet registered for mutation also has no baseline.
        try
        {
            return resolver.GetWorkspace(workspaceId.Value).Baseline;
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Reads the restart-scoped local reranker CPU limit before any inference resource is created.</summary>
    internal static int GetRerankerCpuThreads(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var cpuThreads = configuration.GetValue("reranking:cpuThreads", 8);
        ArgumentOutOfRangeException.ThrowIfLessThan(cpuThreads, 1);
        return cpuThreads;
    }

    /// <summary>Loads trusted active-turn summary bounds while keeping repository configuration excluded.</summary>
    /// <summary>Creates the bounded standing-preference advisory when the strict threshold is exceeded.</summary>
    internal static IReadOnlyList<string> CreateStandingPreferenceWarnings(int count, int threshold)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfNegative(threshold);
        return count > threshold
            ? [$"You now have {count} preference memories. You may want to consider adding some of these to AGENTS.md for the repo."]
            : [];
    }

    /// <summary>Captures current repository tool authority for explicit host operations.</summary>
    internal static ToolInvocationContext CreateToolInvocationContext(
        HostCompositionInputs host,
        SessionProjection? state,
        IScratchpadSessionCapabilityProvider? scratchpad = null)
    {
        return CreateToolInvocationContext(
            host,
            state?.WorkspaceId,
            state?.RepositoryPath ?? host.Paths.RepositoryRoot,
            state?.RepositoryTrust ?? RepositoryTrustLevel.UntrustedInspection,
            scratchpad);
    }

    /// <summary>Captures the same read authority from a lightweight repository binding.</summary>
    internal static ToolInvocationContext CreateToolInvocationContext(
        HostCompositionInputs host,
        WorkspaceId? workspace,
        string root,
        RepositoryTrustLevel trust,
        IScratchpadSessionCapabilityProvider? scratchpad)
    {
        var policy = host.PolicyBinding.Current;
        return new ToolInvocationContext
        {
            WorkspaceId = workspace,
            RepositoryPath = root,
            SecurityPolicy = policy,
            PolicyBinding = host.PolicyBinding,
            Scratchpad = scratchpad?.Current
                ?? ScratchpadSessionCapability.Disabled(ScratchpadDisabledReason.NotConfigured),
            TrustLevel = trust,
            ApprovedRoots = ["."],
            ProhibitedPaths = policy.ProhibitedPaths,
            AllowedExecutables = policy.AllowedExecutables,
            AllowedNetworkHosts = policy.AllowedNetworkHosts,
            AllowedToolIds = policy.AllowedTools.IsDefault ? [] : policy.AllowedTools,
            DenyAllTools = !policy.AllowedTools.IsDefault && policy.AllowedTools.Length == 0,
            DeniedToolIds = policy.DeniedTools,
            RequireApprovalToolIds = policy.ReviewTools,
            RequestedBy = "model",
        };
    }

    private static async Task<ApplicationServices> CreateCoreAsync(
        ApplicationCompositionInputs inputs,
        LocalTextEmbeddingGenerator embeddings,
        LocalTextCrossEncoder reranker,
        HybridRepositoryMemoryRetriever memoryRetriever,
        SemanticStartupProgress progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        // Cohesive non-owning composition inputs grouped by responsibility. Each bundle references
        // already-initialized instances constructed by the owning composition phase; none are disposed here.
        using var composition = progress.Begin("applications", "Application services", cancellationToken: cancellationToken);
        var host = inputs.Host;
        var persistence = inputs.Persistence;
        var tools = inputs.Tools;
        var semantic = inputs.Semantic;
        var integration = inputs.Integration;

        // Resolve model hints through host-owned catalog policy; an offline session has no resolver.
        var modelHints = new InMemoryModelPreferenceSnapshotProvider();
        IModelResolver? modelResolver = integration.Models.Catalog.Profiles.Count > 0
            ? new ModelResolver(integration.Models.Catalog, modelHints)
            : null;
        var providerInstructionResolver = new ModelProviderInstructionResolver(
            integration.Models.Catalog,
            host.PromptLoader);
        var trustedProviderInstructionResolver = new ModelProviderInstructionResolver(
            integration.Models.TrustedCatalog,
            host.PromptLoader);

        // Capture conversation, prompt-append, and repository-instruction context preferences.
        var conversationPolicy = host.Configuration
            .GetSection("context:conversation")
            .Get<ConversationContextPolicy>() ?? new ConversationContextPolicy();
        var promptAppendFiles = host.Configuration
            .GetSection("prompt append files")
            .Get<string[]>() ?? [];
        var repositoryInstructionResolver = new RepositoryInstructionResolver(
                host.Sanitizer,
                host.Configuration.GetSection("context:instructions:limits").Get<RepositoryInstructionLimits>(options => options.ErrorOnUnknownConfiguration = true));
        var conversationToolSnapshots = new ConversationToolSnapshotStore();
        var contextOptions = new ContextAssemblerOptions
        {
            PromptAppendFiles = promptAppendFiles,
            Conversation = conversationPolicy,
        };

        // Initialize repository memory against the current repository binding.
        var memoryOptions = new RepositoryMemoryConfiguration(host.Configuration, host.TrustedConfiguration, host.Paths.RepositoryRoot);
        var memoryService = new RepositoryMemoryService(persistence.RepositoryMemoryStore, embeddings, host.Sanitizer, host.LoggerFactory.CreateLogger<RepositoryMemoryService>(), memoryRetriever);
        var initialRepositoryIdentity = RepositoryIdentity.Create(host.Paths.RepositoryRoot);
        var initialMemoryOptions = memoryOptions.Capture(initialRepositoryIdentity);
        await progress.RunAsync("memory.capacity", "Memory capacity", token => memoryService.EnforceCapacityAsync(initialRepositoryIdentity, initialMemoryOptions, token), cancellationToken);
        var initialMemorySnapshot = await progress.RunAsync("memory.snapshot", "Memory initialization", token => memoryService.GetSnapshotAsync(initialRepositoryIdentity, token), cancellationToken);
        var initialStandingPreferenceCount = initialMemorySnapshot.Entries.Count(entry => entry.MemoryType == RepositoryMemoryType.StandingPreference);
        var startupDisplayWarnings = CreateStandingPreferenceWarnings(
            initialStandingPreferenceCount,
            initialMemoryOptions.StandingPreferenceWarningThreshold);
        if (integration.Models.ActiveModels?.RepositorySelectionWarning is { } modelDiagnostic)
        {
            startupDisplayWarnings = [.. startupDisplayWarnings, modelDiagnostic];
        }

        if (host.Configuration.GetSection("context:repositoryMemory").Exists())
        {
            host.LoggerFactory.CreateLogger<RepositoryMemoryService>().LogWarning(
                "context:repositoryMemory is retired and ignored. Configure tools:config:memories:MaxNumberOfRepoMemories (20) and Recall:MaximumResults (3), and Recall:SemanticMinimum (0.47) instead.");
        }

        // Activate transient scratchpad storage before exposing it to context or tool consumers.
        var scratchpad = new ScratchpadLifecycle(
            host.ConfigurationArguments,
            (IConfigurationRoot)host.Configuration,
            host.Paths,
            tools.ProcessManager,
            tools.ToolStateManager,
            tools.ToolRegistry,
            host.LoggerFactory.CreateLogger<ScratchpadLifecycle>(),
            host.PolicyBinding);
        try
        {
            startupDisplayWarnings = startupDisplayWarnings.Concat(
                await progress.RunAsync("scratchpad", "Scratchpad initialization", scratchpad.StartAsync, cancellationToken)).ToArray();
        }
        catch
        {
            await ((IAsyncDisposable)scratchpad).DisposeAsync();
            throw;
        }

        // Compose one context assembler with deferred skill availability and shared evidence sources.
        SkillApplication? skillApplication = null;
        var contextAssembler = new ContextAssembler(
            persistence.EvidenceStore,
            new TokenEstimator(),
            new ContextPolicy(),
            host.PromptAppendLoader,
            host.Sanitizer,
            host.Events,
            host.PromptLoader,
            contextOptions,
            modelResolver,
            persistence.ConversationStore,
            repositoryInstructionResolver,
            providerInstructionResolver: providerInstructionResolver,
            repositoryMemoryRetriever: memoryRetriever,
            requestPreparationResolver: integration.Models.Provider as IModelRequestPreparationResolver,
            scratchpad: scratchpad,
            documentationSkillEnabled: cancellationToken => (skillApplication
                ?? throw new InvalidOperationException("Skill application is not initialized."))
                .IsDocumentationSkillEnabledAsync(cancellationToken));

        // Session preferences and usage are shared by headless and interactive surfaces so both project
        // the same effective profile, reasoning level, and provider-neutral accounting.
        var preferences = integration.Models.SessionPreferences;
        var usage = new SessionUsageProjection();
        var agentDisplay = new AgentDisplayStream(host.ExecutionLimits);
        var repositoryMemoryApplication = new RepositoryMemoryApplication(memoryService, memoryOptions);
        var automaticMemoryHistory = new AutomaticMemoryHistory(persistence.RepositoryMemoryStore, memoryOptions, embeddings, host.Sanitizer);

        // Resolve trusted compaction policy and any dedicated auxiliary model before building the compactor.
        var activeTurnCompactionPolicy = CreateActiveTurnCompactionPolicy(
            host.TrustedConfiguration);
        var activeTurnCompactionModelProfile = ModelComposition.ResolveActiveTurnCompactionProfile(
            host.TrustedConfiguration,
            integration.Models.TrustedCatalog);
        var activeTurnCompactionProfile = activeTurnCompactionModelProfile is null
            ? null
            : new ActiveTurnCompactionCandidateProfile
            {
                ProfileId = activeTurnCompactionModelProfile.Id,
                ContextWindowTokens = activeTurnCompactionModelProfile.ContextWindow,
                OutputReserveTokens =
                    activeTurnCompactionModelProfile.EffectiveRequestOutputTokenReserve,
                MaximumOutputTokens = activeTurnCompactionModelProfile.MaximumOutputTokens,
                EnforcesRequestOutputTokenLimit =
                    activeTurnCompactionModelProfile.EnforcesRequestOutputTokenLimit,
                ReasoningLevel = activeTurnCompactionModelProfile.DefaultReasoningLevel,
                SupportsReasoningOff = activeTurnCompactionModelProfile.SupportsReasoningLevel(ReasoningLevel.None),
                SensitiveDataPolicy = activeTurnCompactionModelProfile.SensitiveDataPolicy,
                Cost = activeTurnCompactionModelProfile.Cost,
                ProviderInstructions = trustedProviderInstructionResolver.Resolve(
                    activeTurnCompactionModelProfile.Id),
            };
        var activeTurnCandidateProvider = activeTurnCompactionModelProfile is null
            ? integration.Models.Provider
            : integration.Models.TrustedProvider;
        var activeTurnCompactor = new ActiveTurnCompactor(
            new ModelActiveTurnCompactionCandidateProvider(
                activeTurnCandidateProvider,
                activeTurnCompactionPolicy,
                host.PromptLoader),
            new ActiveTurnCompactionValidator(
                activeTurnCompactionPolicy,
                host.Sanitizer,
                host.PromptLoader),
            activeTurnCompactionPolicy,
            host.PromptLoader);

        // Coordinate conversation inspection, mutation approval, steering, and clarification over shared state.
        var conversationContextApplication = new ConversationContextApplication(contextAssembler, usage);
        var approvalPolicy = new MutationApprovalPolicyService(
            host.Configuration,
            host.Paths.RepositoryConfiguration,
            host.PolicyBinding,
            persistence.RepositoryFacts);
        var correctiveMessages = new CorrectiveMessageFactory(host.PromptLoader);
        var runSteering = new RunSteeringCoordinator(host.ExecutionLimits);
        var userQuestions = new UserQuestionCoordinator(host.Events, runSteering, host.PolicyBinding, host.Sanitizer, host.ExecutionLimits);
        var validationStages = GetValidationStages(host.Configuration);
        Func<ModelProfileId, CancellationToken, Task<ActiveModelSelectionResult>>? resolvedFallbackSelector = null;
        Func<ModelProfileId, CancellationToken, Task<ActiveModelSelectionResult>>? selectResolvedFallback =
            integration.Models.ActiveModels is null
                ? null
                : (profileId, cancellationToken) =>
                    (resolvedFallbackSelector
                        ?? throw new InvalidOperationException(
                            "Active-model fallback selection is not initialized."))(
                        profileId,
                        cancellationToken);
        var mutationCoordinator = new TransactionalWorkspaceCoordinator(
            host.Events,
            mutationApprovalPolicy: approvalPolicy,
            hooks: tools.HookCoordinator,
            semanticMutationAttribution: semantic.SemanticRefreshCoordinator,
            resourceLimits: host.OperationalLimits.Workspace);

        // Validation reuses the tracked process manager and publishes normalized host-owned evidence.
        var buildExecutor = new BuildExecutor(
            host.Events,
            new DiagnosticNormalizer(),
            host.LoggerFactory.CreateLogger<BuildExecutor>(),
            limits: host.OperationalLimits.Validation,
            policyBinding: host.PolicyBinding);
        var testPipeline = new TestValidationPipeline(
            new TestDiscoverer(tools.ProcessManager, host.OperationalLimits.Validation, host.PolicyBinding),
            new TestRunner(tools.ProcessManager, host.Events, host.OperationalLimits.Validation, host.PolicyBinding),
            host.Events);
        var validationApplication = new ValidationApplication(
            new BaselineBuildCapture(buildExecutor),
            new ValidationPipeline(
                buildExecutor,
                new DiagnosticClassifier(),
                new DiagnosticCorrelator(),
                new AcceptanceGate(),
                testPipeline,
                host.Events,
                semantic.SemanticEngines),
            tools.HookCoordinator,
            host.PolicyBinding);

        // Use the same transactional coordinator and semantic feedback path for governed source edits.
        var sourceEdits = new SourceEditApplication(
            mutationCoordinator,
            mutationCoordinator,
            mutationCoordinator,
            persistence.ExecutionCheckpoints,
            persistence.ExecutionCheckpoints,
            new ExecutionArtifactPublisher(persistence.ArtifactStore),
            host.Events,
            host.PromptLoader,
            host.Sanitizer,
            semantic.SemanticMutations,
            host.OperationalLimits.Workspace,
            semantic.SemanticEngines,
            semantic.SemanticRefreshCoordinator,
            reviews: mutationCoordinator,
            previews: mutationCoordinator,
            editAnalysisOptions: host.OperationalLimits.Semantic.EditAnalysis,
            logger: host.LoggerFactory.CreateLogger<SourceEditApplication>(),
            policyBinding: host.PolicyBinding);
        var sourceEditTool = new SourceEditTool(sourceEdits, host.PromptLoader, host.OperationalLimits.Workspace);

        // Track registrations and background ownership before any extraction work can start.
        IDomainEventSubscription? sessionCheckpointSubscription = null;
        AgentCatalog? agentCatalog = null;
        DelegateAgentsTool? delegateAgentsTool = null;
        var memoriesTool = new MemoriesTool(memoryService, memoryOptions, host.PromptLoader);
        AutomaticMemoryWorker? automaticMemoryWorker = null;
        SessionApplication? notificationApplication = null;
        SessionLifecycleApplication? notificationLifecycle = null;
        try
        {
            // Capture physical storage before admission; headless uses the same worker without presentation.
            automaticMemoryWorker = CreateAutomaticMemoryWorker(
                activeTurnCandidateProvider,
                embeddings,
                persistence.RepositoryMemoryStore.CaptureAutomaticMemoryStore,
                host.Sanitizer,
                host.LoggerFactory.CreateLogger<AutomaticMemoryWorker>(),
                host.PromptLoader,
                tools.HookCoordinator,
                usage,
                persisted: async (summary, token) =>
                {
                    if (host.AutomaticMemoryNotifications is { } surface)
                    {
                        await surface.TryPresentAutomaticMemoryAsync(
                            summary,
                            candidate =>
                            {
                                var application = Volatile.Read(ref notificationApplication);
                                var active = Volatile.Read(ref notificationLifecycle)?.ActiveSession;
                                return active is not null
                                    && active.SessionId.Value.ToString("D") == candidate.SessionId
                                    && active.RepositoryIdentity == candidate.RepositoryIdentity
                                    && application?.IsAutomaticMemoryNotificationCurrent(candidate) == true;
                            },
                            token);
                    }
                },
                requestCompleted: (snapshot, requestId, requestUsage, token) =>
                {
                    var lifecycle = Volatile.Read(ref notificationLifecycle)
                        ?? throw new InvalidOperationException("Session lifecycle is not initialized.");
                    return lifecycle.CheckpointBackgroundUsageAsync(snapshot.RepositoryIdentity, snapshot.SessionId, requestId, requestUsage, token);
                });

            // Status toasts follow the session even when a subsequent turn has started.
            if (host.AutomaticMemoryNotifications is { } notifications)
            {
                automaticMemoryWorker.ActivityChanged += activity => notifications.PostAutomaticMemoryActivity(activity, () =>
                {
                    var active = Volatile.Read(ref notificationLifecycle)?.ActiveSession;
                    return active?.SessionId == activity.SessionId && active.RepositoryIdentity == activity.RepositoryIdentity;
                });
            }

            // Compose the main session loop over shared context, tools, models, and mutation authority.
            var sessionApplication = new SessionApplication(
                host.Events,
                integration.Models.Provider,
                host.Budget,
                host.Sanitizer,
                host.LoggerFactory.CreateLogger<SessionApplication>(),
                tools.ToolPipeline,
                async (sessionId, cancellationToken) =>
                {
                    var key = new ProjectionKey("session", sessionId.Value.ToString("D"));
                    var state = await host.Projections.GetAsync<SessionProjection>(
                        key,
                        cancellationToken);
                    return CreateToolInvocationContext(host, state, scratchpad);
                },
                contextAssembler,
                persistence.EvidenceStore,
                tools.ToolRegistry,
                integration.Models.PreferredProfileId,
                host.ExecutionLimits,
                preferences,
                usage,
                persistence.ConversationStore,
                conversationPolicy.Mode,
                hooks: tools.HookCoordinator,
                budgetFactory: host.Budget.CreateScope,
                userUrlIntake: async (sessionId, runId, messageId, rawMessage, cancellationToken) =>
                {
                    // Respect current tool availability and any fresh-message consent requirement.
                    if (!tools.ToolStateManager.IsEnabled("web_request")
                        || tools.ToolStateManager.RequiresCurrentMessageUrlConsent())
                    {
                        return [];
                    }

                    var key = new ProjectionKey("session", sessionId.Value.ToString("D"));
                    var state = await host.Projections.GetAsync<SessionProjection>(
                        key,
                        cancellationToken);

                    // Issue URL grants against the current session's captured repository authority.
                    var invocationContext = CreateToolInvocationContext(host, state, scratchpad);
                    return tools.WebFetchAuthorization.IssueCurrentUserMessageUrls(
                        invocationContext.RepositoryPath,
                        sessionId,
                        runId,
                        messageId,
                        rawMessage,
                        invocationContext);
                },
                activeTurnCompactor: activeTurnCompactor,
                activeTurnCompactionPolicy: activeTurnCompactionPolicy,
                activeTurnCompactionProfile: activeTurnCompactionProfile,
                goalAssessmentProvider: activeTurnCandidateProvider,
                selectActiveModel: selectResolvedFallback,
                conversationToolSnapshots: conversationToolSnapshots,
                steering: runSteering,
                correctiveMessages: correctiveMessages,
                prompts: host.PromptLoader,
                semanticRefreshCoordinator: semantic.SemanticRefreshCoordinator,
                repositoryMemories: memoryService,
                repositoryMemoryOptions: memoryOptions,
                sourceEdits: sourceEdits,
                imageArtifacts: persistence.ArtifactStore,
                userQuestions: userQuestions,
                receiptEvidenceStore: persistence.ArtifactStore,
                sessionLifecycleStore: persistence.SessionLifecycleStore,
                yoloMode: host.PolicyBinding.YoloMode,
                automaticMemoryWorker: automaticMemoryWorker);
            Volatile.Write(ref notificationApplication, sessionApplication);
            automaticMemoryHistory.Clearing += sessionApplication.InvalidateAutomaticMemoryNotifications;

            // The foundation-owned coordinator may prepare work before session composition, but publication
            // delegates to this sole run-lifetime authority once it exists.
            semantic.SemanticRefreshPublicationGate.Attach(sessionApplication);
            semantic.SemanticRefreshCoordinator.SetActiveWorkInspector(() => sessionApplication.HasActiveWork);

            // Mutation coordination is shared across repository lifecycle, proposal application, and dispatch.
            var repositoryBindings = new RepositoryScopedBindingCoordinator(
                host.Paths.RepositoryRoot,
                tools.ToolStateManager,
                integration.Models.ActiveModels,
                approvalPolicy,
                tools.RepositorySecretProvider,
                integration.McpManager,
                persistence.RepositoryMemoryStore,
                memoryOptions,
                repositoryRoot => ConfigurationBootstrap.Build(host.ConfigurationArguments, ConfigurationBootstrap.ResolvePaths(repositoryRoot)),
                host.PolicyBinding,
                promptLoader: host.PromptLoader as DeployedPromptLoader,
                repositoryChanging: sessionApplication.InvalidateAutomaticMemoryNotifications);
            tools.ToolPipeline.CommandPolicies.AttachConfiguration(new Threadsmith.Policies.Configuration.PolicyConfigurationService(repositoryBindings), () => host.PolicyBinding.Current);

            // Add memory and source editing to the ordinary shared registry.
            tools.ToolRegistry.RegisterOrReplace(memoriesTool, new ToolActivitySource(ToolActivitySourceKind.BuiltIn, "memories"));
            tools.ToolRegistry.RegisterOrReplace(sourceEditTool, new ToolActivitySource(ToolActivitySourceKind.BuiltIn, "source-edit"));
            repositoryBindings.AttachScratchpad(scratchpad);
            var repositoryLifecycle = new RepositoryLifecycle(
                host.Events,
                persistence.RepositoryFacts,
                new DotNetEnvironmentResolver(),
                mutationCoordinator,
                host.LoggerFactory.CreateLogger<RepositoryLifecycle>(),
                mutationApprovalPolicy: null,
                repositoryOpened: repositoryBindings.BindRepositoryAsync,
                resourceLimits: host.OperationalLimits.Workspace,
                maximumConfigurationBytes: host.TrustedConfiguration.GetValue("repository:configurationBytes", 1024 * 1024),
                repositoryOpenWarnings: () => repositoryBindings.LastWarnings,
                policyBinding: host.PolicyBinding,
                activeSession: () => repositoryBindings.ActiveSessionId);

            // Validate trusted scheduling limits before constructing any child execution resources.
            var delegateAgentsOptions = host.TrustedConfiguration
                .GetSection("agents:delegation")
                .Get<DelegateAgentsOptions>(options => options.ErrorOnUnknownConfiguration = true) ?? new DelegateAgentsOptions();
            delegateAgentsOptions.Validate();
            var agentSchedulerOptions = new AgentSchedulerOptions
            {
                QueueCapacity = host.TrustedConfiguration.GetValue("agents:queueCapacity", 32),
                MaximumActiveChildren = host.TrustedConfiguration.GetValue("agents:maxActiveGlobal", 4),
                MaximumActiveChildrenPerParent = host.TrustedConfiguration.GetValue("agents:maxActivePerParent", 3),
                ShutdownTimeout = TimeSpan.FromSeconds(
                    host.TrustedConfiguration.GetValue("agents:shutdownTimeoutSeconds", 30d)),
            };
            agentSchedulerOptions.Validate();
            if (!delegateAgentsOptions.EnforceOperationalLimits)
            {
                agentSchedulerOptions = agentSchedulerOptions with
                {
                    QueueCapacity = 0,
                    MaximumActiveChildren = 0,
                    MaximumActiveChildrenPerParent = 0,
                    ShutdownTimeout = TimeSpan.Zero,
                };
            }

            // Share one catalog authority between management, plan admission, and queued child execution.
            var skillCatalogOptions = LoadSkillCatalogLimits(host.Configuration, host.TrustedConfiguration);
            agentCatalog = CreateAgentCatalog(
                host.TrustedConfiguration,
                host.Paths.RepositoryRoot,
                AppContext.BaseDirectory,
                skillCatalogOptions,
                host.OperationalLimits.PolicyStores);
            await agentCatalog.HandleAsync(new ListAgentsCommand(), cancellationToken);
            repositoryBindings.AttachAgentCatalog(agentCatalog);

            // Share child scheduling, checkpoints, model policy, and evidence admission.
            var agentScheduler = new AgentRunScheduler(
                agentSchedulerOptions,
                logger: host.LoggerFactory.CreateLogger<AgentRunScheduler>(),
                sanitizer: host.Sanitizer);
            var delegationCoordinator = new DelegationCoordinator(
                agentScheduler,
                persistence.DelegationCheckpoints,
                host.Events,
                delegateAgentsOptions.EnforceOperationalLimits ? delegateAgentsOptions.ProgressCheckpointTimeout : TimeSpan.Zero,
                sanitizer: host.Sanitizer,
                evidenceStore: persistence.EvidenceStore,
                logger: host.LoggerFactory.CreateLogger<DelegationCoordinator>(),
                usage: usage);
            var childModelSelection = new AgentModelSelector(
                integration.Models.Catalog,
                new DefaultModelSelectionPolicy(integration.Models.Catalog),
                providerInstructionResolver,
                integration.Models.RoleModels,
                trustedProviderInstructionResolver);

            // Advertise delegation only when configured model policy can select a child role.
            ModelExplorerAssignmentRunnerFactory? explorerRunners = null;
            if (integration.Models.Catalog.Profiles.Count > 0)
            {
                if (Enum.GetValues<AgentRole>().Any(role => childModelSelection.CanSelectRole(
                    role,
                    delegateAgentsOptions.EffectiveChildBudget,
                    ConversationSensitivity.None)))
                {
                    var childInstructions = new ChildAgentInstructionProvider(
                        repositoryInstructionResolver,
                        host.PromptAppendLoader,
                        promptAppendFiles);
                    explorerRunners = new ModelExplorerAssignmentRunnerFactory(
                        new AgentContextAssembler(persistence.EvidenceStore),
                        new AgentFindingAdmission(persistence.EvidenceStore),
                        childModelSelection,
                        integration.Models.Provider,
                        tools.ToolPipeline,
                        persistence.EvidenceStore,
                        childInstructions,
                        conversationToolSnapshots,
                        host.Sanitizer,
                        delegateAgentsOptions,
                        host.PromptLoader,
                        usage,
                        integration.Models.TrustedProvider,
                        activeTurnCompactionProfile,
                        agentDisplay,
                        host.ExecutionLimits,
                        agentCatalog);
                    delegateAgentsTool = new DelegateAgentsTool(
                        new DelegateAgentsPlanFactory(
                            mutationCoordinator,
                            preferences,
                            conversationToolSnapshots,
                            host.PromptLoader,
                            delegateAgentsOptions,
                            childModelSelection,
                            agentCatalog,
                            tools.ToolRegistry),
                        explorerRunners,
                        delegationCoordinator,
                        delegateAgentsOptions,
                        host.PromptLoader,
                        runSteering);
                    tools.ToolRegistry.RegisterOrReplace(
                        delegateAgentsTool,
                        new ToolActivitySource(
                            ToolActivitySourceKind.BuiltIn,
                            "delegate-agents"));
                }
            }

            // Skill discovery remains metadata-only until an explicit verify or invoke boundary.
            var userProfile = Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var userSkillRoot = Path.Combine(userProfile, ".threadsmith", "skills");
            var skillSources = new List<SkillCatalogSource>
            {
                new(
                    SkillScope.Maintained,
                    Path.Combine(AppContext.BaseDirectory, "MaintainedSkills"),
                    "threadsmith-maintained",
                    IsMaintained: true),
                new(
                    SkillScope.User,
                    userSkillRoot,
                    "user:~/.threadsmith/skills"),
                new(
                    SkillScope.Machine,
                    Path.Combine(
                        Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        "Threadsmith",
                        "skills"),
                    "machine:Threadsmith/skills"),
            };
            if (host.Configuration.GetValue("skills:repositoryCatalogEnabled", true))
            {
                skillSources.Add(new SkillCatalogSource(
                    SkillScope.Repository,
                    Path.Combine(host.Paths.RepositoryRoot, ".threadsmith", "skills"),
                    "repository:.threadsmith/skills",
                    IsRepositoryControlled: true));
            }

            var organizationCatalog = host.TrustedConfiguration["skills:organizationCatalogPath"];
            if (!string.IsNullOrWhiteSpace(organizationCatalog))
            {
                skillSources.Add(new SkillCatalogSource(
                    SkillScope.Organization,
                    organizationCatalog,
                    "organization:trusted-configuration"));
            }

            // Bind bounded native and compatibility catalogs before evaluating trusted skill policy.
            var skillSchemaOptions = LoadSkillSchemaLimits(host.Configuration, host.TrustedConfiguration);
            var skillCatalog = new SkillCatalog(skillSources, skillCatalogOptions);
            var claudeSkillCatalog = new ClaudeSkillCompatibilityCatalog(
            [
                new ClaudeSkillRoot(
                    SkillScope.User,
                    Path.Combine(userProfile, ".claude", "skills"),
                    "user:~/.claude/skills"),
                new ClaudeSkillRoot(
                    SkillScope.Repository,
                    Path.Combine(host.Paths.RepositoryRoot, ".claude", "skills"),
                    "repository:.claude/skills",
                    IsRepositoryControlled: true),
            ],
            LoadClaudeSkillLimits(host.Configuration, host.TrustedConfiguration));

            // Keep signer, selector, revocation, and publisher grants in trusted configuration.
            var baseSkillPolicy = new SkillTrustPolicySnapshot
            {
                TrustedSignerPublicKeys = host.TrustedConfiguration
                    .GetSection("skills:trustedSigners")
                    .Get<Dictionary<string, string>>() ?? [],
                AllowlistedDigests = host.TrustedConfiguration
                    .GetSection("skills:allowlistedPackages")
                    .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
                EnabledSelectors = host.TrustedConfiguration
                    .GetSection("skills:enabledSelectors")
                    .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
                RevokedDigests = host.TrustedConfiguration
                    .GetSection("skills:revokedDigests")
                    .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
                DeniedSkillIds = host.TrustedConfiguration
                    .GetSection("skills:deniedSkillIds")
                    .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
                DeniedPublishers = host.TrustedConfiguration
                    .GetSection("skills:deniedPublishers")
                    .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
                RevokedSigners = host.TrustedConfiguration
                    .GetSection("skills:revokedSigners")
                    .Get<string[]>()?.ToHashSet(StringComparer.Ordinal) ?? [],
            };

            // Initialize policy-backed verification and refresh metadata without executing skill content.
            var skillRuntimeLimits = host.TrustedConfiguration.GetSection("skills:runtimeLimits").Get<SkillRuntimeLimits>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
            skillRuntimeLimits.Validate();
            var skillPolicy = new FileSkillTrustPolicyProvider(
                Path.Combine(userProfile, ".threadsmith", "skill-policy.json"),
                baseSkillPolicy,
                host.OperationalLimits.PolicyStores);

            var nativeSkillVerifier = new SkillPackageVerifier(skillPolicy, skillCatalogOptions);
            var compatibleSkillCatalog = new CompatibleSkillCatalog(skillCatalog, claudeSkillCatalog, progress);
            await compatibleSkillCatalog.RefreshAsync(cancellationToken);
            repositoryBindings.AttachSkillCatalogs(
                skillCatalog,
                claudeSkillCatalog,
                compatibleSkillCatalog);
            var skillVerifier = new CompatibleSkillPackageVerifier(
                nativeSkillVerifier,
                compatibleSkillCatalog,
                skillPolicy);
            var skillCompatibility = new SkillCompatibilityEvaluator(
                tools.ToolRegistry,
                integration.Models.Catalog,
                SkillRequirementSet.HostContractVersion,
                trustedModels: integration.Models.TrustedCatalog);
            var skillSchemas = new BoundedJsonSchemaValidator(skillSchemaOptions);

            // Compose explicit skill execution with bounded schemas, shared tools, and live host context.
            var skillWorkflow = new SkillWorkflowOrchestrator(
                compatibleSkillCatalog,
                skillVerifier,
                skillCompatibility,
                new CompatibleSkillContentLoader(
                    new SkillContentLoader(host.Sanitizer, host.PromptLoader),
                    compatibleSkillCatalog,
                    host.Sanitizer),
                skillSchemas,
                new ModelSkillProcedureRunner(
                    integration.Models.Provider,
                    tools.ToolRegistry,
                    tools.ToolPipeline,
                    host.Sanitizer,
                    async (request, cancellationToken) =>
                    {
                        var key = new ProjectionKey("session", request.SessionId.Value.ToString("D"));
                        var state = await host.Projections.GetAsync<SessionProjection>(
                            key,
                            cancellationToken);
                        return CreateToolInvocationContext(host, state, scratchpad);
                    },
                    host.PromptLoader,
                    integration.Models.Catalog,
                    providerInstructionResolver,
                    skillRuntimeLimits,
                    conversationToolSnapshots,
                    usage,
                    integration.Models.TrustedProvider,
                    integration.Models.TrustedCatalog,
                    trustedProviderInstructionResolver,
                    userQuestions),
                host.PromptLoader,
                persistence.SkillStateStore,
                async (sessionId, cancellationToken) =>
                {
                    // Revalidate workflow authority against the current session projection.
                    var key = new ProjectionKey("session", sessionId.Value.ToString("D"));
                    var state = await host.Projections.GetAsync<SessionProjection>(
                        key,
                        cancellationToken) ?? throw new InvalidOperationException(
                            "The current session state is unavailable for skill workflow revalidation.");

                    // Capture model preferences and host budget for this exact workflow boundary.
                    var selection = preferences.Capture();
                    return new SkillInvocationHostContext
                    {
                        WorkspaceId = state.WorkspaceId,
                        RepositoryPath = state.RepositoryPath ?? host.Paths.RepositoryRoot,
                        Trust = state.RepositoryTrust ?? RepositoryTrustLevel.UntrustedInspection,
                        Phase = state.Phase,
                        DefaultBudget = host.TrustedConfiguration.GetSection("skills:budget").Get<SkillBudget>() ?? new SkillBudget(),
                        ModelProfileId = selection.ProfileId,
                        ReasoningLevel = selection.Reasoning.ToString(),
                    };
                },
                host.Events,
                conversationToolSnapshots,
                skillRuntimeLimits,
                tools: tools.ToolRegistry);

            // Expose verified installation and invocation through the ordinary skill command/tool surfaces.
            skillApplication = new SkillApplication(
                compatibleSkillCatalog,
                skillVerifier,
                skillPolicy,
                skillCompatibility,
                skillWorkflow,
                persistence.SkillStateStore,
                new SkillPackageInstaller(
                    userSkillRoot,
                    Path.Combine(userProfile, ".threadsmith", "skill-quarantine"),
                    LoadSkillInstallerLimits(host.Configuration, host.TrustedConfiguration),
                    skillCatalogOptions));
            var invokeSkillTool = new InvokeSkillTool(
                skillWorkflow,
                host.PromptLoader,
                skillRuntimeLimits,
                compatibleSkillCatalog,
                persistence.SkillStateStore);
            var inspectSkillTool = new InspectSkillTool(skillApplication, skillApplication, host.PromptLoader, skillSchemas, skillRuntimeLimits);
            tools.ToolRegistry.RegisterOrReplace(
                invokeSkillTool,
                new ToolActivitySource(ToolActivitySourceKind.BuiltIn, "invoke-skill"));
            tools.ToolRegistry.RegisterOrReplace(
                inspectSkillTool,
                new ToolActivitySource(ToolActivitySourceKind.BuiltIn, "inspect-skill"));

            // Bind hook management and durable session activation to the same application lifecycle.
            var hookApplication = new HookManagementApplication(tools.HookCoordinator, persistence.HookStore, host.Events);
            var sessionLifecycle = new SessionLifecycleApplication(
                host.Paths.RepositoryRoot,
                persistence.SessionLifecycleStore,
                persistence.SessionRestorer,
                sessionApplication,
                host.Projections,
                host.Events,
                persistence.EvidenceStore,
                contextAssembler,
                usage,
                integration.Models.ActiveModels,
                modelExchangeLog: integration.Models.RawModelLog,
                prepareNewSession: scratchpad.BeginNewSessionAsync,
                executionCheckpoints: persistence.ExecutionCheckpoints,
                sessionActivated: _ =>
                {
                    sessionApplication.InvalidateAutomaticMemoryNotifications();
                    tools.ToolPipeline.CommandPolicies.Reset();
                },
                logger: host.LoggerFactory.CreateLogger<SessionLifecycleApplication>(),
                releaseSessionWorkspaces: async (sessionId, cancellationToken) =>
                {
                    await repositoryLifecycle.ReleaseSessionAsync(sessionId, cancellationToken);
                    if (semantic.SemanticLifecycleObserver is { } observer)
                    {
                        await observer.ReleaseSessionAsync(sessionId, cancellationToken);
                    }
                });
            Volatile.Write(ref notificationLifecycle, sessionLifecycle);
            repositoryBindings.AttachSessionLifecycle(sessionLifecycle);

            // Observe committed repository bindings and checkpoint completed turns on the shared event stream.
            sessionCheckpointSubscription = host.Events.Subscribe(
                async (domainEvent, token) =>
                {
                    // Reflect repository bindings before processing later turn-completion events.
                    if (domainEvent is RepositoryOpened opened)
                    {
                        await repositoryLifecycle.ObserveRepositoryBindingAsync(opened, token);
                    }

                    // Persist completion checkpoints independently of the finished run's cancellation token.
                    if (domainEvent is RunCompleted or SkillInvocationCompleted
                        or SkillWorkflowCheckpointWritten { Status: SkillInvocationStatus.AwaitingHost })
                    {
                        await sessionLifecycle.CheckpointCompletedTurnAsync(
                            domainEvent.SessionId,
                            CancellationToken.None);
                    }
                });

            // Collect shared application handlers, then add optional statistics and model-maintenance commands.
            var handlers = new List<object>
            {
                userQuestions,
                sessionApplication,
                semantic.SemanticRefreshCoordinator,
                sessionLifecycle,
                tools.CodeExploreOutputOptions,
                hookApplication,
                sourceEdits,
                delegationCoordinator,
                skillApplication,
                agentCatalog,
                conversationContextApplication,
                repositoryMemoryApplication,
                repositoryLifecycle,
                semantic.SemanticMutations,
                validationApplication,
                new CodexAuthenticationApplication(host.Paths),
                integration.McpManager,
            };
            if (persistence.ToolStatistics is { } statistics)
            {
                handlers.Add(new ToolStatisticsApplication(statistics, persistence.RepositoryMemoryStore));
            }

            if (integration.Models.CatalogMaintenance is { } catalogMaintenance)
            {
                handlers.Add(new ModelCatalogMaintenanceApplication(catalogMaintenance));
            }

            if (integration.Models.ActiveModels is { } activeModels)
            {
                var activeModelSelection = new ActiveModelSelectionApplication(
                    activeModels,
                    contextAssembler,
                    host.Projections,
                    sessionLifecycle.CheckpointActiveSelectionAsync);
                resolvedFallbackSelector = (profileId, cancellationToken) =>
                    activeModelSelection.HandleAsync(
                        new SelectActiveModelCommand(profileId),
                        cancellationToken);
                handlers.Add(activeModelSelection);
            }

            // Transfer ownership only after the production command dispatcher is fully composed.
            var dispatcher = new CommandDispatcher(
                handlers,
                CreateProductionMiddleware(host.LoggerFactory));
            composition?.Complete();
            return new ApplicationServices(
                dispatcher,
                mutationCoordinator,
                agentScheduler,
                skillWorkflow,
                tools.ToolRegistry,
                invokeSkillTool,
                inspectSkillTool,
                delegateAgentsTool,
                sourceEditTool,
                approvalPolicy,
                preferences,
                usage,
                sessionLifecycle,
                sessionCheckpointSubscription,
                integration.Models.StartupProfile?.Id,
                claudeSkillCatalog,
                validationStages,
                embeddings,
                reranker,
                memoriesTool,
                memoryRetriever,
                memoryOptions,
                startupDisplayWarnings,
                agentDisplay,
                scratchpad,
                new EffectiveConfigurationPreflight(
                    integration.Models.ActiveModels, childModelSelection, delegateAgentsOptions.EffectiveChildBudget),
                userQuestions,
                agentCatalog,
                automaticMemoryHistory,
                automaticMemoryWorker,
                RepositoryMentionPublisher.Create(host, sessionLifecycle, scratchpad, semantic.SemanticEngines));
        }
        catch
        {
            // Stop extraction before releasing captured storage and local inference dependencies.
            notificationApplication?.InvalidateAutomaticMemoryNotifications();
            if (automaticMemoryWorker is not null)
            {
                await automaticMemoryWorker.DisposeAsync();
            }

            // Stop partial background observers before removing registrations and shared mutation resources.
            agentCatalog?.Dispose();
            if (sessionCheckpointSubscription is not null)
            {
                await sessionCheckpointSubscription.DisposeAsync();
            }

            if (delegateAgentsTool is not null)
            {
                tools.ToolRegistry.Remove(delegateAgentsTool.Definition.Id, delegateAgentsTool);
            }

            tools.ToolRegistry.Remove(sourceEditTool.Definition.Id, sourceEditTool);
            tools.ToolRegistry.Remove(memoriesTool.Definition.Id, memoriesTool);
            await mutationCoordinator.DisposeAsync();
            await ((IAsyncDisposable)scratchpad).DisposeAsync();
            throw;
        }
    }

    private static ActiveTurnCompactionPolicy CreateActiveTurnCompactionPolicy(
        IConfiguration trustedConfiguration)
    {
        ArgumentNullException.ThrowIfNull(trustedConfiguration);

        // Bind only trusted summary bounds onto the compiled policy defaults.
        var defaults = new ActiveTurnCompactionPolicy();
        var section = trustedConfiguration.GetSection("context:activeTurnCompaction");
        var policy = defaults with
        {
            SummaryBudgetTokens = section.GetValue(
                "summaryBudgetTokens",
                defaults.SummaryBudgetTokens),
            ModelOutputBudgetPercent = section.GetValue(
                "modelOutputBudgetPercent",
                defaults.ModelOutputBudgetPercent),
        };

        // Validate the complete compaction policy before any model consumer can use it.
        policy.Validate();
        return policy;
    }

    /// <summary>Resolves configured validation stages or the compiled default set.</summary>
    private static IReadOnlyList<MutationValidationStage> GetValidationStages(IConfiguration configuration)
    {
        // Use the compiled stage sequence when no explicit stage list is configured.
        var configured = configuration.GetSection("validation:stages").Get<string[]>() ?? [];
        if (configured.Length == 0)
        {
            return
            [
                MutationValidationStage.Semantic,
                MutationValidationStage.Compile,
                MutationValidationStage.Diagnostics,
                MutationValidationStage.Tests,
            ];
        }

        // Parse supported names and reject unknown stages before deduplicating the result.
        var stages = new List<MutationValidationStage>();
        foreach (var stage in configured)
        {
            if (string.Equals(stage, "semantic", StringComparison.OrdinalIgnoreCase))
            {
                stages.Add(MutationValidationStage.Semantic);
            }
            else if (string.Equals(stage, "compile", StringComparison.OrdinalIgnoreCase))
            {
                stages.Add(MutationValidationStage.Compile);
            }
            else if (string.Equals(stage, "diagnostics", StringComparison.OrdinalIgnoreCase))
            {
                stages.Add(MutationValidationStage.Diagnostics);
            }
            else if (string.Equals(stage, "tests", StringComparison.OrdinalIgnoreCase))
            {
                stages.Add(MutationValidationStage.Tests);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Unsupported validation stage '{stage}'.");
            }
        }

        return stages
            .Distinct()
            .ToArray();
    }
}

/// <summary>Cohesive non-owning composition inputs grouped by subsystem responsibility, replacing the flat aggregate parameter bag.</summary>
/// <remarks>Passive views only: each bundle references already-initialized instances constructed by the owning composition phase and neither creates nor disposes them.</remarks>
internal sealed record ApplicationCompositionInputs
{
    /// <summary>Gets shared host state and runtime services.</summary>
    internal required HostCompositionInputs Host { get; init; }

    /// <summary>Gets durable persistence stores.</summary>
    internal required PersistenceCompositionInputs Persistence { get; init; }

    /// <summary>Gets the governed tool pipeline, policy, and process coordination.</summary>
    internal required ToolPolicyCompositionInputs Tools { get; init; }

    /// <summary>Gets repository semantic-engine and mutation services.</summary>
    internal required SemanticCompositionInputs Semantic { get; init; }

    /// <summary>Gets the single MCP lifecycle authority and composed model services.</summary>
    internal required IntegrationCompositionInputs Integration { get; init; }
}

/// <summary>Shared host state, runtime services, and loaded resources owned by the host foundation phase.</summary>
internal sealed record HostCompositionInputs
{
    /// <summary>Gets effective layered configuration.</summary>
    internal required IConfiguration Configuration { get; init; }

    /// <summary>Gets the single host policy publication boundary.</summary>
    internal SessionPolicyBinding PolicyBinding { get; init; } = new();

    /// <summary>Gets host CLI overrides preserved when repository and session layers are rebound.</summary>
    internal string[] ConfigurationArguments { get; init; } = [];

    /// <summary>Gets the machine/user/environment configuration used for credential-bearing policy.</summary>
    internal required IConfiguration TrustedConfiguration { get; init; }

    /// <summary>Gets normalized startup paths.</summary>
    internal required ConfigurationPaths Paths { get; init; }

    /// <summary>Gets the shared logger factory.</summary>
    internal required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>Gets the shared domain event stream.</summary>
    internal required DomainEventStream Events { get; init; }

    /// <summary>Gets queryable in-memory domain projections.</summary>
    internal required InMemoryProjectionStore Projections { get; init; }

    /// <summary>Gets bounded model execution limits.</summary>
    internal required ExecutionLimits ExecutionLimits { get; init; }

    /// <summary>Gets validated application resource limits.</summary>
    internal OperationalLimits OperationalLimits { get; init; } = new();

    /// <summary>Gets the shared secret-output sanitizer.</summary>
    internal required SecretOutputSanitizer Sanitizer { get; init; }

    /// <summary>Gets the bounded untrusted prompt-append loader.</summary>
    internal required PromptAppendLoader PromptAppendLoader { get; init; }

    /// <summary>Gets the immutable deployed prompt catalog.</summary>
    internal required IPromptLoader PromptLoader { get; init; }

    /// <summary>Gets optional idle-only informational output; headless execution leaves it unset.</summary>
    internal IAutomaticMemoryNotificationSurface? AutomaticMemoryNotifications { get; init; }

    /// <summary>Gets the session execution budget.</summary>
    internal required ExecutionBudget Budget { get; init; }
}

/// <summary>Durable stores owned by the persistence initialization phase.</summary>
internal sealed record PersistenceCompositionInputs
{
    /// <summary>Gets durable conversation archive and governed memory storage.</summary>
    internal required SqliteConversationStore ConversationStore { get; init; }

    /// <summary>Gets durable local repository-scoped cross-session memory storage.</summary>
    internal required RepositoryBoundMemoryStore RepositoryMemoryStore { get; init; }

    /// <summary>Gets the foundation-owned ordered tool statistics store, when composed.</summary>
    internal IToolStatisticsStore? ToolStatistics { get; init; }

    /// <summary>Gets repository-bound durable session metadata and clone storage.</summary>
    internal required SqliteSessionLifecycleStore SessionLifecycleStore { get; init; }

    /// <summary>Gets tolerant session event/conversation restoration.</summary>
    internal required SessionRestorer SessionRestorer { get; init; }

    /// <summary>Gets sanitized content-addressed artifact storage.</summary>
    internal required ArtifactStore ArtifactStore { get; init; }

    /// <summary>Gets atomic approved-plan execution checkpoints.</summary>
    internal required ExecutionCheckpointStore ExecutionCheckpoints { get; init; }

    /// <summary>Gets atomic parallel-agent delegation checkpoints.</summary>
    internal required DelegationCheckpointStore DelegationCheckpoints { get; init; }

    /// <summary>Gets atomic governed-skill pins and workflow checkpoints.</summary>
    internal required SqliteSkillStateStore SkillStateStore { get; init; }

    /// <summary>Gets durable lifecycle-hook approvals and audit.</summary>
    internal required SqliteHookStore HookStore { get; init; }

    /// <summary>Gets governed evidence storage.</summary>
    internal required EvidenceStore EvidenceStore { get; init; }

    /// <summary>Gets persisted repository discovery facts.</summary>
    internal required SqliteRepositoryFactsStore RepositoryFacts { get; init; }
}

/// <summary>Tool pipeline, repository-scoped policy, process, fetch-authorization, secret, and hook coordination.</summary>
internal sealed record ToolPolicyCompositionInputs
{
    /// <summary>Gets the governed tool invocation pipeline.</summary>
    internal required ToolInvocationPipeline ToolPipeline { get; init; }

    /// <summary>Gets the effective built-in and extension tool registry.</summary>
    internal required ToolRegistry ToolRegistry { get; init; }

    /// <summary>Gets mutable repository-scoped tool availability state.</summary>
    internal required ToolStateManager ToolStateManager { get; init; }

    /// <summary>Gets host-owned per-session code_explore output state.</summary>
    internal required CodeExploreOutputOptions CodeExploreOutputOptions { get; init; }

    /// <summary>Gets transient governed web-fetch authority for fresh message intake.</summary>
    internal required WebFetchAuthorizationAuthority WebFetchAuthorization { get; init; }

    /// <summary>Gets repository-bound lower-trust static-secret lookup.</summary>
    internal required RepositorySecretProvider RepositorySecretProvider { get; init; }

    /// <summary>Gets the tracked external process manager.</summary>
    internal required ProcessManager ProcessManager { get; init; }

    /// <summary>Gets the host-owned lifecycle-hook coordinator.</summary>
    internal required HookCoordinator HookCoordinator { get; init; }
}

/// <summary>Repository semantic-engine registry and semantic mutation operations.</summary>
internal sealed record SemanticCompositionInputs
{
    /// <summary>Gets the foundation-owned loader whose queued work must be fenced on session retirement.</summary>
    internal SemanticLifecycleObserver? SemanticLifecycleObserver { get; init; }

    /// <summary>Shared raw file observation owned by the host foundation.</summary>
    internal required IRepositoryFileObserver RepositoryFileObserver { get; init; }

    /// <summary>Gets the repository semantic-engine registry.</summary>
    internal required SemanticEngineRegistry SemanticEngines { get; init; }

    /// <summary>Gets semantic mutation operations backed by loaded workspaces.</summary>
    internal required SemanticMutationEngine SemanticMutations { get; init; }

    /// <summary>Gets the single workspace semantic-refresh authority.</summary>
    internal required SemanticRefreshCoordinator SemanticRefreshCoordinator { get; init; }

    /// <summary>Gets the one-time router that connects refresh publication to active-run lifetime.</summary>
    internal required SemanticRefreshPublicationGateRouter SemanticRefreshPublicationGate { get; init; }
}

/// <summary>The single MCP lifecycle authority and already-composed model selection and provider services.</summary>
internal sealed record IntegrationCompositionInputs
{
    /// <summary>Gets the single MCP lifecycle authority composed before the dispatcher.</summary>
    internal required IMcpManager McpManager { get; init; }

    /// <summary>Gets composed model selection and provider services.</summary>
    internal required ModelServices Models { get; init; }
}

/// <summary>Atomically rebinds repository-scoped services and restores the prior repository after any failure.</summary>
internal sealed partial class RepositoryScopedBindingCoordinator
{
    private readonly DeployedPromptLoader? _promptLoader;
    private readonly Action? _repositoryChanging;
    private readonly SessionPolicyBinding? _policyBinding;
    private readonly Guid _policyBindingId;
    private readonly ActiveModelSelectionService? _activeModels;
    private readonly MutationApprovalPolicyService _approvalPolicy;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RepositorySecretProvider _repositorySecretProvider;
    private readonly IMcpManager _mcpManager;
    private readonly ToolStateManager _toolState;
    private readonly RepositoryBoundMemoryStore? _memoryStore;
    private readonly RepositoryMemoryConfiguration? _memoryOptions;
    private readonly Func<string, IConfigurationRoot>? _memoryConfigurationLoader;
    private readonly Func<string, ConfigurationPaths> _configurationPaths;
    private readonly string? _startupAuthorityFingerprint;
    private bool _initialSkillBindingPending = true;
    private long _policyGeneration = 1;
    private ClaudeSkillCompatibilityCatalog? _claudeSkills;
    private CompatibleSkillCatalog? _compatibleSkills;
    private string _currentRepositoryRoot;
    private SkillCatalog? _nativeSkills;
    private AgentCatalog? _agents;
    private SessionLifecycleApplication? _sessionLifecycle;
    private ScratchpadLifecycle? _scratchpad;

    /// <summary>Gets warnings from the latest successful repository binding.</summary>
    internal IReadOnlyList<string> LastWarnings { get; private set; } = [];

    /// <summary>Gets the session selected by the attached lifecycle after repository binding.</summary>
    internal SessionId? ActiveSessionId => _sessionLifecycle?.ActiveSession?.SessionId;

    /// <summary>Initializes a new instance of the <see cref="RepositoryScopedBindingCoordinator"/> class.</summary>
    internal RepositoryScopedBindingCoordinator(
        string initialRepositoryRoot,
        ToolStateManager toolState,
        ActiveModelSelectionService? activeModels,
        MutationApprovalPolicyService approvalPolicy,
        RepositorySecretProvider repositorySecretProvider,
        IMcpManager mcpManager,
        RepositoryBoundMemoryStore? memoryStore = null,
        RepositoryMemoryConfiguration? memoryOptions = null,
        Func<string, IConfigurationRoot>? memoryConfigurationLoader = null,
        SessionPolicyBinding? policyBinding = null,
        Func<string, ConfigurationPaths>? configurationPaths = null,
        DeployedPromptLoader? promptLoader = null,
        Action? repositoryChanging = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initialRepositoryRoot);
        ArgumentNullException.ThrowIfNull(toolState);
        ArgumentNullException.ThrowIfNull(approvalPolicy);
        ArgumentNullException.ThrowIfNull(repositorySecretProvider);
        ArgumentNullException.ThrowIfNull(mcpManager);

        // Retain the normalized repository and the services that must move together on rebind.
        _currentRepositoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(initialRepositoryRoot));
        _toolState = toolState;
        _activeModels = activeModels;
        _approvalPolicy = approvalPolicy;
        _repositorySecretProvider = repositorySecretProvider;
        _mcpManager = mcpManager;
        _memoryStore = memoryStore;
        _memoryOptions = memoryOptions;
        _memoryConfigurationLoader = memoryConfigurationLoader;
        _configurationPaths = configurationPaths ?? ConfigurationBootstrap.ResolvePaths;

        // Capture startup authority identity so later repository transitions cannot replace integrations.
        _policyBinding = policyBinding;
        _promptLoader = promptLoader;
        _repositoryChanging = repositoryChanging;
        _startupAuthorityFingerprint = policyBinding?.Current.StartupAuthorityFingerprint;
        _policyBindingId = policyBinding?.Current.BindingId ?? Guid.NewGuid();
    }

    /// <summary>Attaches the catalogs constructed later in the composition sequence.</summary>
    internal void AttachSkillCatalogs(
        SkillCatalog nativeSkills,
        ClaudeSkillCompatibilityCatalog claudeSkills,
        CompatibleSkillCatalog compatibleSkills)
    {
        ArgumentNullException.ThrowIfNull(nativeSkills);
        ArgumentNullException.ThrowIfNull(claudeSkills);
        ArgumentNullException.ThrowIfNull(compatibleSkills);
        _nativeSkills = nativeSkills;
        _claudeSkills = claudeSkills;
        _compatibleSkills = compatibleSkills;
    }

    /// <summary>Attaches the separate agent catalog to the same repository transition.</summary>
    internal void AttachAgentCatalog(AgentCatalog agents)
    {
        ArgumentNullException.ThrowIfNull(agents);
        _agents = agents;
    }

    /// <summary>Attaches the lifecycle authority constructed later in the composition sequence.</summary>
    internal void AttachSessionLifecycle(SessionLifecycleApplication sessionLifecycle)
    {
        ArgumentNullException.ThrowIfNull(sessionLifecycle);
        if (_sessionLifecycle is not null)
        {
            throw new InvalidOperationException("The session lifecycle authority is already attached.");
        }

        _sessionLifecycle = sessionLifecycle;
    }

    /// <summary>Attaches the repository-bound transient scratchpad lifecycle.</summary>
    internal void AttachScratchpad(ScratchpadLifecycle scratchpad)
    {
        ArgumentNullException.ThrowIfNull(scratchpad);
        _scratchpad = scratchpad;
    }

    /// <summary>Rebinds every repository-scoped service as one recoverable repository-open boundary.</summary>
    internal async Task BindRepositoryAsync(
        string repositoryRoot,
        CancellationToken cancellationToken = default)
    {
        // Serialize normalized repository transitions with command-policy publication.
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        var nextRepositoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Require an idle session and retain the prior root for rollback.
            _sessionLifecycle?.EnsureIdle();
            LastWarnings = [];
            var previousRepositoryRoot = _currentRepositoryRoot;
            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var sameRepository = nextRepositoryRoot.Equals(previousRepositoryRoot, pathComparison);
            var scratchpadRebindAttempted = false;
            if (!sameRepository)
            {
                _repositoryChanging?.Invoke();
            }

            // Keep candidate preparation, service rebinding, publication, and rollback in one boundary.
            try
            {
                // Prepare prompts and policy while refusing changes to startup-bound adapter definitions.
                var nextPaths = _configurationPaths(nextRepositoryRoot);
                var promptCandidate = _promptLoader is null ? null
                    : await _promptLoader.LoadRepositoryAsync(nextRepositoryRoot, nextPaths.UserConfiguration, cancellationToken);
                _policyBinding?.Invalidate();
                var nextConfiguration = (_memoryConfigurationLoader
                    ?? (root => ConfigurationBootstrap.Build([], _configurationPaths(root))))(nextRepositoryRoot);
                using var nextConfigurationLifetime = nextConfiguration as IDisposable;
                var candidatePolicy = _policyBinding is null ? null : SecurityPolicyConfigurationLoader.Load(nextPaths, _policyBindingId, ++_policyGeneration);
                if (candidatePolicy is not null && candidatePolicy.StartupAuthorityFingerprint != _startupAuthorityFingerprint)
                {
                    throw new InvalidDataException("PolicyGenerationStale: specialized integration definitions changed; restart Threadsmith to validate and rebuild MCP, hook, skill, provider and secret adapters before continuing.");
                }

                // Model composition already bound the initial repository. Rebinding it here would
                // overwrite a session selection restored before startup repository discovery.
                if (_activeModels is not null && (!_initialSkillBindingPending || !sameRepository))
                {
                    await _activeModels.BindRepositoryAsync(nextRepositoryRoot, cancellationToken);
                }

                // Move tool, approval, secret, MCP, and scratchpad state to the validated repository.
                await _toolState.BindRepositoryAsync(nextRepositoryRoot, cancellationToken);
                await _approvalPolicy.BindRepositoryAsync(nextRepositoryRoot, cancellationToken);
                _repositorySecretProvider.BindRepository(nextRepositoryRoot);
                await _mcpManager.RebindRepositoryAsync(cancellationToken);
                if (_scratchpad is not null && !sameRepository)
                {
                    scratchpadRebindAttempted = true;
                    await _scratchpad.BindRepositoryAsync(nextRepositoryRoot, cancellationToken);
                }

                // Composition already published these exact roots for the first repository open.
                if (!_initialSkillBindingPending || !sameRepository)
                {
                    if (_nativeSkills is not null)
                    {
                        await _nativeSkills.BindRepositoryAsync(nextRepositoryRoot, cancellationToken);
                    }

                    if (_agents is not null)
                    {
                        await _agents.BindRepositoryAsync(nextRepositoryRoot, cancellationToken);
                    }

                    if (_claudeSkills is not null)
                    {
                        await _claudeSkills.BindRepositoryAsync(nextRepositoryRoot, cancellationToken);
                    }

                    if (_compatibleSkills is not null)
                    {
                        _ = await _compatibleSkills.RefreshAsync(cancellationToken);
                    }
                }

                // Rebind durable session and memory state through the attached lifecycle when available.
                if (_sessionLifecycle is not null)
                {
                    await _sessionLifecycle.BindRepositoryAsync(
                        nextRepositoryRoot,
                        token => BindMemoryRepositoryAsync(nextRepositoryRoot, nextConfiguration, token),
                        cancellationToken);
                }
                else
                {
                    await BindMemoryRepositoryAsync(nextRepositoryRoot, nextConfiguration, cancellationToken);
                }

                // Publish live authority and prompts only after all dependent rebindings succeed.
                if (candidatePolicy is not null)
                {
                    _policyBinding?.Publish(candidatePolicy);
                }

                _currentRepositoryRoot = nextRepositoryRoot;
                if (promptCandidate is not null)
                {
                    _promptLoader?.PublishRepository(promptCandidate);
                }

                // Expose diagnostics from this successful transition and finish initial binding.
                LastWarnings = [
                    .. candidatePolicy?.Diagnostics ?? [],
                    .. _activeModels?.RepositorySelectionWarning is { } modelWarning ? new[] { modelWarning } : [],
                    .. !sameRepository ? _scratchpad?.LastActivationWarnings ?? [] : [],
                ];
                _initialSkillBindingPending = false;
            }
            catch (Exception exception)
            {
                // Restore the prior repository and preserve both failures if recovery is incomplete.
                var rollbackFailure = await RollBackAsync(previousRepositoryRoot, scratchpadRebindAttempted);
                if (rollbackFailure is not null)
                {
                    throw new AggregateException(
                        "Repository-scoped services could not be restored after repository open failed.",
                        exception,
                        rollbackFailure);
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task BindMemoryRepositoryAsync(string repositoryRoot, IConfiguration configuration, CancellationToken cancellationToken)
    {
        // Optional memory composition leaves no repository-specific storage to move.
        if (_memoryStore is null || _memoryOptions is null)
        {
            return;
        }

        // Commit the durable binding before publishing its matching in-memory options.
        var options = _memoryOptions.ReadRepositoryOptions(configuration);
        await _memoryStore.BindRepositoryAsync(repositoryRoot, options, cancellationToken);
        _memoryOptions.BindRepository(repositoryRoot, options);
    }

    private async Task<Exception?> RollBackAsync(string repositoryRoot, bool restoreScratchpad)
    {
        // Attempt every recovery step and retain failures instead of abandoning later restores.
        var failures = new List<Exception>();
        async Task RestoreAsync(Func<Task> restoreAsync)
        {
            try
            {
                await restoreAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        // Restore native and compatibility catalog roots before other repository-scoped services.
        if (_agents is not null)
        {
            await RestoreAsync(() => _agents.BindRepositoryAsync(repositoryRoot));
        }

        if (_nativeSkills is not null)
        {
            await RestoreAsync(() => _nativeSkills.BindRepositoryAsync(repositoryRoot));
        }

        if (_claudeSkills is not null)
        {
            await RestoreAsync(() => _claudeSkills.BindRepositoryAsync(repositoryRoot));
        }

        if (_compatibleSkills is not null)
        {
            await RestoreAsync(async () => _ = await _compatibleSkills.RefreshAsync());
        }

        // Restore approval, tool availability, and scratchpad state to the prior repository.
        await RestoreAsync(() => _approvalPolicy.BindRepositoryAsync(repositoryRoot));
        await RestoreAsync(() => _toolState.BindRepositoryAsync(repositoryRoot));
        if (_scratchpad is not null && restoreScratchpad)
        {
            await RestoreAsync(() => _scratchpad.RestoreRepositoryAsync(repositoryRoot));
        }

        // Restore privileged adapter bindings and model selection after ordinary repository state.
        _repositorySecretProvider.BindRepository(repositoryRoot);
        await RestoreAsync(() => _mcpManager.RebindRepositoryAsync());
        if (_activeModels is not null)
        {
            await RestoreAsync(() => _activeModels.BindRepositoryAsync(repositoryRoot));
        }

        // Report recovery failure without losing individual restore errors.
        return failures.Count switch
        {
            0 => null,
            1 => failures[0],
            _ => new AggregateException(failures),
        };
    }
}

/// <summary>Owns composed command applications and their shared transactional coordinator.</summary>
internal sealed class ApplicationServices : IAsyncDisposable
{
    /// <summary>Gets the preflight sharing the live parent and child routing authorities.</summary>
    internal EffectiveConfigurationPreflight ConfigurationPreflight { get; }

    private readonly AgentRunScheduler _agentScheduler;
    private readonly AgentCatalog? _agentCatalog;
    private readonly LocalTextEmbeddingGenerator _embeddings;
    private readonly LocalTextCrossEncoder _reranker;
    private readonly MemoriesTool _memoriesTool;
    private readonly HybridRepositoryMemoryRetriever _memoryRetriever;
    private readonly DelegateAgentsTool? _delegateAgentsTool;
    private readonly SourceEditTool _sourceEditTool;
    private readonly InvokeSkillTool _invokeSkillTool;
    private readonly InspectSkillTool _inspectSkillTool;
    private readonly TransactionalWorkspaceCoordinator _mutationCoordinator;
    private readonly SkillWorkflowOrchestrator _skillWorkflow;
    private readonly ToolRegistry _toolRegistry;
    private readonly IDomainEventSubscription _sessionCheckpointSubscription;
    private readonly ScratchpadLifecycle _scratchpad;
    private readonly AutomaticMemoryWorker? _automaticMemoryWorker;

    /// <summary>Initializes a new instance of the <see cref="ApplicationServices"/> class.</summary>
    internal ApplicationServices(
        CommandDispatcher dispatcher,
        TransactionalWorkspaceCoordinator mutationCoordinator,
        AgentRunScheduler agentScheduler,
        SkillWorkflowOrchestrator skillWorkflow,
        ToolRegistry toolRegistry,
        InvokeSkillTool invokeSkillTool,
        InspectSkillTool inspectSkillTool,
        DelegateAgentsTool? delegateAgentsTool,
        SourceEditTool sourceEditTool,
        MutationApprovalPolicyService mutationApprovalPolicy,
        SessionModelPreferences sessionModelPreferences,
        SessionUsageProjection sessionUsage,
        SessionLifecycleApplication sessionLifecycle,
        IDomainEventSubscription sessionCheckpointSubscription,
        ModelProfileId? effectiveStartupProfileId,
        IClaudeSkillCompatibilityCatalog claudeSkillCatalog,
        IReadOnlyList<MutationValidationStage> validationStages,
        LocalTextEmbeddingGenerator embeddings,
        LocalTextCrossEncoder reranker,
        MemoriesTool memoriesTool,
        HybridRepositoryMemoryRetriever memoryRetriever,
        RepositoryMemoryConfiguration memoryOptions,
        IReadOnlyList<string> startupDisplayWarnings,
        AgentDisplayStream agentDisplay,
        ScratchpadLifecycle scratchpad,
        EffectiveConfigurationPreflight configurationPreflight,
        UserQuestionCoordinator userQuestions,
        AgentCatalog? agentCatalog = null,
        IAutomaticMemoryHistoryOperations? automaticMemoryHistory = null,
        AutomaticMemoryWorker? automaticMemoryWorker = null,
        RepositoryMentionPublisher? mentions = null)
    {
        Mentions = mentions;

        // Retain frontend-neutral preflight and clarification services before shared application state.
        ArgumentNullException.ThrowIfNull(configurationPreflight);
        ConfigurationPreflight = configurationPreflight;
        UserQuestions = userQuestions;
        ArgumentNullException.ThrowIfNull(claudeSkillCatalog);
        ArgumentNullException.ThrowIfNull(sessionCheckpointSubscription);
        ArgumentNullException.ThrowIfNull(validationStages);
        ArgumentNullException.ThrowIfNull(startupDisplayWarnings);

        // Own the command dispatcher, dynamic tool registrations, and execution coordinators.
        Dispatcher = dispatcher;
        _mutationCoordinator = mutationCoordinator;
        _agentScheduler = agentScheduler;
        _agentCatalog = agentCatalog;
        _skillWorkflow = skillWorkflow;
        _toolRegistry = toolRegistry;
        _invokeSkillTool = invokeSkillTool;
        _inspectSkillTool = inspectSkillTool;
        _delegateAgentsTool = delegateAgentsTool;
        _sourceEditTool = sourceEditTool;

        // Share session selection, usage, lifecycle checkpoints, and compatibility projections.
        MutationApprovalPolicy = mutationApprovalPolicy;
        SessionModelPreferences = sessionModelPreferences;
        SessionUsage = sessionUsage;
        AgentDisplay = agentDisplay;
        SessionLifecycle = sessionLifecycle;
        _sessionCheckpointSubscription = sessionCheckpointSubscription;
        EffectiveStartupProfileId = effectiveStartupProfileId;
        ClaudeSkillCatalog = claudeSkillCatalog;
        ValidationStages = validationStages;

        // Own local inference, memory, and scratchpad resources until application shutdown.
        _embeddings = embeddings;
        _reranker = reranker;
        _memoriesTool = memoriesTool;
        _memoryRetriever = memoryRetriever;
        MemoryOptions = memoryOptions;
        AutomaticMemoryHistory = automaticMemoryHistory;
        _automaticMemoryWorker = automaticMemoryWorker;
        StartupDisplayWarnings = startupDisplayWarnings;
        _scratchpad = scratchpad;
    }

    /// <summary>Gets the catalog producer started only by the interactive frontend.</summary>
    internal RepositoryMentionPublisher? Mentions { get; }

    /// <summary>Gets the dispatcher exposed to terminal command surfaces.</summary>
    internal CommandDispatcher Dispatcher { get; }

    /// <summary>Gets live clarification coordination shared with the interactive frontend.</summary>
    internal UserQuestionCoordinator UserQuestions { get; }

    /// <summary>Gets the effective mutation approval policy service.</summary>
    internal MutationApprovalPolicyService MutationApprovalPolicy { get; }

    /// <summary>Gets mutable session model preferences shared with the terminal.</summary>
    internal SessionModelPreferences SessionModelPreferences { get; }

    /// <summary>Gets provider-neutral cumulative usage shared with the terminal.</summary>
    internal SessionUsageProjection SessionUsage { get; }

    /// <summary>Gets bounded transient child display observations.</summary>
    internal AgentDisplayStream AgentDisplay { get; }

    /// <summary>Gets the serialized host-owned active-session authority.</summary>
    internal SessionLifecycleApplication SessionLifecycle { get; }

    /// <summary>Gets the selected startup profile identifier, when configured.</summary>
    internal ModelProfileId? EffectiveStartupProfileId { get; }

    /// <summary>Gets metadata-only Claude-style compatibility discovery.</summary>
    internal IClaudeSkillCompatibilityCatalog ClaudeSkillCatalog { get; }

    /// <summary>Gets the host-owned resolved post-apply validation stages.</summary>
    internal IReadOnlyList<MutationValidationStage> ValidationStages { get; }

    /// <summary>Gets the live rebound repository-memory options provider.</summary>
    internal RepositoryMemoryConfiguration MemoryOptions { get; }

    /// <summary>Gets read-only automatic history and confirmed repository-scoped deletion.</summary>
    internal IAutomaticMemoryHistoryOperations? AutomaticMemoryHistory { get; }

    /// <summary>Gets bounded host-authored startup warnings for terminal delivery.</summary>
    internal IReadOnlyList<string> StartupDisplayWarnings { get; }

    /// <summary>Releases transactional staging resources after all command surfaces stop.</summary>
    public async ValueTask DisposeAsync()
    {
        // Retain failures so extraction and dependency cleanup still run if foreground shutdown fails.
        var failures = new List<Exception>();
        async Task DisposeStepAsync(Func<Task> disposeAsync)
        {
            try
            {
                await disposeAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        // Join foreground work first, then stop extraction before storage, models, and embeddings.
        await DisposeStepAsync(() => SessionLifecycle.StopRunsAsync(CancellationToken.None));
        if (_automaticMemoryWorker is not null)
        {
            await DisposeStepAsync(async () => await _automaticMemoryWorker.DisposeAsync());
        }

        // Stop checkpoint delivery before withdrawing dynamic tools.
        await DisposeStepAsync(async () => await _sessionCheckpointSubscription.DisposeAsync());
        await DisposeStepAsync(() =>
        {
            // Withdraw delegation registration before releasing its application-owned resources.
            if (_delegateAgentsTool is not null)
            {
                _toolRegistry.Remove(_delegateAgentsTool.Definition.Id, _delegateAgentsTool);
            }

            // Remove the remaining memory, mutation, and skill entry points before disposing their owners.
            _toolRegistry.Remove(_memoriesTool.Definition.Id, _memoriesTool);
            _toolRegistry.Remove(_sourceEditTool.Definition.Id, _sourceEditTool);
            _toolRegistry.Remove(_invokeSkillTool.Definition.Id, _invokeSkillTool);
            _toolRegistry.Remove(_inspectSkillTool.Definition.Id, _inspectSkillTool);
            return Task.CompletedTask;
        });

        // Join skill and child execution before disposing interactive and mutation state.
        await DisposeStepAsync(async () => await _skillWorkflow.DisposeAsync());
        await DisposeStepAsync(async () => await _agentScheduler.DisposeAsync());
        await DisposeStepAsync(() =>
        {
            _agentCatalog?.Dispose();
            UserQuestions.Dispose();
            return Task.CompletedTask;
        });
        await DisposeStepAsync(async () => await _mutationCoordinator.DisposeAsync());
        await DisposeStepAsync(async () => await ((IAsyncDisposable)_scratchpad).DisposeAsync());

        // Release retrieval before its local inference resources.
        await DisposeStepAsync(() =>
        {
            _memoryRetriever.Dispose();
            return Task.CompletedTask;
        });
        await DisposeStepAsync(async () => await _reranker.DisposeAsync());
        await DisposeStepAsync(async () => await _embeddings.DisposeAsync());

        // Report all shutdown failures only after the remaining cleanup steps have been attempted.
        if (failures.Count == 1)
        {
            throw failures[0];
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("Application shutdown encountered multiple failures.", failures);
        }
    }
}
