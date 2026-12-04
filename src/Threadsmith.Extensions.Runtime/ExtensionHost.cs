namespace Threadsmith.Extensions.Runtime;

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Extensions.Abstractions;

/// <summary>Loads, activates, and tracks extension generations (plan-15).</summary>
public interface IExtensionHost
{
    /// <summary>Currently loaded generations.</summary>
    IReadOnlyCollection<ExtensionGeneration> Generations { get; }

    /// <summary>Loads and activates one extension generation.</summary>
    /// <param name="request">The load request.</param>
    /// <param name="cancellationToken">A token that cancels the load.</param>
    /// <returns>The activated generation.</returns>
    Task<ExtensionGeneration> LoadAsync(
        ExtensionLoadRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Resolves a generation by id, or null.</summary>
    /// <param name="generationId">The generation id.</param>
    /// <returns>The generation, or null when not found.</returns>
    ExtensionGeneration? Get(ExtensionGenerationId generationId);
}

/// <summary>
/// Default extension host: shadow-copies, loads into a collectible context, discovers
/// <see cref="IThreadsmithExtension"/> by reflection, validates compatibility and trust, activates,
/// and publishes lifecycle events (strategy Â§17.6, Â§17.10, Â§17.12, Â§17.16, Â§17.24).
/// </summary>
public sealed class ExtensionHost : IExtensionHost, IExtensionManager
{
    private const string _manifestFileName = "threadsmith.extension.json";

    private static readonly string _sharedContractAssemblyName =
        typeof(IThreadsmithExtension).Assembly.GetName().Name ?? "Threadsmith.Extensions.Abstractions";

    private static readonly System.Text.Json.JsonSerializerOptions _manifestOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly Threadsmith.Tools.ISecretResolver? _secrets;
    private readonly Func<SessionId, CancellationToken, Task<RepositoryTrustLevel>>? _repositoryTrust;
    private readonly ShadowCopier _shadowCopier;
    private readonly IDomainEventStream _events;
    private readonly ILogger<ExtensionHost> _logger;
    private readonly ILoggerFactory _extensionLoggerFactory;
    private readonly string? _repositoryPath;
    private readonly SessionPolicyBinding? _policyBinding;
    private readonly Dictionary<ExtensionGenerationId, ExtensionGeneration> _generations = [];
    private readonly Dictionary<string, ExtensionId> _stableIds = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly ICapabilityRegistry _capabilities;
    private readonly InvocationLeaseAuthority _leaseAuthority;
    private readonly UnloadProcedure _unloadProcedure;
    private readonly Dictionary<string, DiscoveredPackage> _discoveredPackages = new(StringComparer.OrdinalIgnoreCase);
    private string _discoveryDirectory = ".threadsmith/extensions";

    /// <summary>Initializes a new instance of the <see cref="ExtensionHost"/> class.</summary>
    public ExtensionHost(
        IDomainEventStream events,
        ILogger<ExtensionHost> logger,
        ShadowCopier? shadowCopier = null,
        ICapabilityRegistry? capabilityRegistry = null,
        InvocationLeaseAuthority? leaseAuthority = null,
        ILoggerFactory? extensionLoggerFactory = null,
        string? repositoryPath = null,
        SessionPolicyBinding? policyBinding = null,
        Threadsmith.Tools.ISecretResolver? secrets = null,
        Func<SessionId, CancellationToken, Task<RepositoryTrustLevel>>? repositoryTrust = null)
    {
        _secrets = secrets;
        _repositoryTrust = repositoryTrust;
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(logger);
        _events = events;
        _logger = logger;
        _repositoryPath = repositoryPath is null ? null : Path.GetFullPath(repositoryPath);
        _policyBinding = policyBinding;
        _extensionLoggerFactory = extensionLoggerFactory ?? NullLoggerFactory.Instance;
        _shadowCopier = shadowCopier ?? new ShadowCopier();
        _leaseAuthority = leaseAuthority ?? new(logger);
        _capabilities = capabilityRegistry ?? new CapabilityRegistry(_leaseAuthority, NullLogger<CapabilityRegistry>.Instance);
        _unloadProcedure = new UnloadProcedure(
            events,
            _leaseAuthority,
            _capabilities,
            new UnloadBlockerCatalog(logger),
            _extensionLoggerFactory.CreateLogger<UnloadProcedure>());
    }

    /// <summary>The capability registry populated as extensions activate.</summary>
    public ICapabilityRegistry Capabilities => _capabilities;

    /// <summary>The invocation lease authority backing extension tool leases.</summary>
    public InvocationLeaseAuthority Leases => _leaseAuthority;

    /// <summary>Cooperatively unloads a generation with WeakReference verification (plan-17).</summary>
    public async Task<UnloadResult> UnloadAsync(ExtensionGeneration generation, SessionId sessionId, CancellationToken cancellationToken = default)
    {
        var result = await _unloadProcedure.UnloadAsync(generation, sessionId, cancellationToken);

        // Drop the host's strong reference to the generation so the collectible ALC can die. Keep the
        // entry only when unload was blocked (diagnostics may need it).
        if (result.Outcome == UnloadOutcome.Unloaded)
        {
            lock (_gate)
            {
                _generations.Remove(generation.GenerationId);
            }
        }

        return result;
    }

    /// <summary>The domain event stream (exposed for host-internal wiring and tests).</summary>
    public IDomainEventStream Events => _events;

    /// <summary>The unload procedure (exposed for hot-replacement coordination and tests).</summary>
    public UnloadProcedure UnloadProcedure => _unloadProcedure;

    /// <summary>Sets the discovery directory (relative to the repository root) scanned by <see cref="DiscoverAsync"/>.</summary>
    /// <param name="relativeOrAbsolutePath">The discovery directory.</param>
    public void SetDiscoveryDirectory(string relativeOrAbsolutePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeOrAbsolutePath);
        _discoveryDirectory = relativeOrAbsolutePath;
    }

    /// <inheritdoc />
    IReadOnlyList<ExtensionSummary> IExtensionManager.Summaries => BuildSummaries();

    /// <inheritdoc />
    public async Task<IReadOnlyList<ExtensionSummary>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = CaptureRepositoryPolicy(_repositoryPath);
        var discovered = new Dictionary<string, DiscoveredPackage>(StringComparer.OrdinalIgnoreCase);
        var root = ResolveDiscoveryRoot();
        var summaries = new List<ExtensionSummary>();
        if (Directory.Exists(root))
        {
            // A manifest owns the whole package, including its nested implementation directories.
            if (!AddDiscoveredPackage(root))
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddDiscoveredPackage(dir);
                }
            }
        }

        // Merge in any loaded extensions not present in the discovery directory (e.g. loaded ad hoc).
        foreach (var generation in Generations)
        {
            var id = generation.ExtensionId.Value.ToString();
            if (!summaries.Any(summary => summary.GenerationId == generation.GenerationId))
            {
                discovered[id] = new(BuildSummary(id, generation.StagingPath, null), HasManifest: false);
                summaries.Add(BuildSummary(id, generation.StagingPath, generation));
            }
        }

        // Swap the discovered map atomically under the gate so concurrent readers (LoadAsync,
        // BuildSummaries) never observe a partially-populated or cleared map (F5).
        lock (_gate)
        {
            _discoveredPackages.Clear();
            foreach (var entry in discovered)
            {
                _discoveredPackages[entry.Key] = entry.Value;
            }
        }

        return summaries.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();

        bool AddDiscoveredPackage(string directory)
        {
            if (TryPeekExtensionId(directory, out var manifest, out var hasManifest) is { } id)
            {
                var summary = BuildSummary(id, directory, null, manifest);
                discovered[id] = new(summary, hasManifest);
                var active = FindGeneration(id, activeOnly: false);
                summaries.Add(active is null ? summary : BuildSummary(id, directory, active));
            }

            return hasManifest;
        }
    }

    /// <inheritdoc />
    async Task<ExtensionSummary?> IExtensionManager.LoadAsync(
        string extensionId,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        var trust = _repositoryTrust is null ? RepositoryTrustLevel.TrustedRead : RepositoryTrustLevel.FullyTrustedAutomation;
        if (FindGeneration(extensionId) is { } activeGeneration)
        {
            var policy = CaptureRepositoryPolicy(_repositoryPath);
            trust = _repositoryTrust is null ? trust : await _repositoryTrust(sessionId, cancellationToken);
            if (policy is not null && policy.MaximumTrust < trust)
            {
                trust = policy.MaximumTrust;
            }

            if (trust < activeGeneration.MinimumTrust)
            {
                throw new ExtensionIncompatibleException($"Extension requires repository trust {activeGeneration.MinimumTrust}.");
            }

            return BuildSummary(extensionId, GetDiscoveredPackage(extensionId)?.Summary.Directory ?? string.Empty, activeGeneration);
        }

        // Resolve the selected package, refreshing discovery only when necessary.
        var selectedPackage = GetDiscoveredPackage(extensionId);
        if (selectedPackage is null)
        {
            // Refresh discovery if the id was not yet known.
            await DiscoverAsync(cancellationToken);
            selectedPackage = GetDiscoveredPackage(extensionId);
            if (selectedPackage is null)
            {
                return null;
            }
        }

        // Load the selected package into a fresh staging location.
        var dir = selectedPackage.Summary.Directory;
        var stagingRoot = Path.Combine(Path.GetTempPath(), "threadsmith-extensions", Guid.NewGuid().ToString("N"));
        var generation = await LoadAsync(
            new ExtensionLoadRequest
            {
                ExtensionDirectory = dir,
                EffectiveTrust = trust,
                SessionId = sessionId,
                ShadowStagingRoot = stagingRoot,
            },
            replacedGenerationId: null,
            selectedPackage,
            cancellationToken);
        return BuildSummary(extensionId, dir, generation);
    }

    /// <inheritdoc />
    async Task<bool> IExtensionManager.UnloadAsync(
        string extensionId,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        var generation = FindGeneration(extensionId, activeOnly: false);
        if (generation is null)
        {
            return false;
        }

        var result = await UnloadAsync(generation, sessionId, cancellationToken);
        return result.Outcome == UnloadOutcome.Unloaded;
    }

    /// <inheritdoc />
    async Task<bool> IExtensionManager.UnloadAsync(
        ExtensionGenerationId generationId,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        var generation = Get(generationId);
        if (generation is null)
        {
            return false;
        }

        var result = await UnloadAsync(generation, sessionId, cancellationToken);
        return result.Outcome == UnloadOutcome.Unloaded;
    }

    /// <inheritdoc />
    public ExtensionGeneration? Get(ExtensionGenerationId generationId)
    {
        lock (_gate)
        {
            return _generations.TryGetValue(generationId, out var generation) ? generation : null;
        }
    }

    /// <inheritdoc />
    public Task<ExtensionGeneration> LoadAsync(
        ExtensionLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        return LoadAsync(request, replacedGenerationId: null, selectedPackage: null, cancellationToken);
    }

    /// <summary>Loads a generation as the explicitly authorized successor to an active predecessor.</summary>
    /// <param name="current">The active generation being replaced.</param>
    /// <param name="request">The successor load request.</param>
    /// <param name="cancellationToken">A token that cancels the load.</param>
    /// <returns>The activated and published successor generation.</returns>
    internal async Task<ExtensionGeneration> LoadReplacementAsync(
        ExtensionGeneration current,
        ExtensionLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        lock (_gate)
        {
            if (!_generations.TryGetValue(current.GenerationId, out var registered)
                || !ReferenceEquals(registered, current))
            {
                throw new ArgumentException(
                    "The replacement predecessor is not an active generation.",
                    nameof(current));
            }
        }

        return await LoadAsync(request, current.GenerationId, selectedPackage: null, cancellationToken);
    }

    /// <summary>Resolves the caller and staged entry paths to the same package assembly.</summary>
    internal static string ResolveEntryAssembly(string stagingPath, string? requested, string? staged)
    {
        var requestedPath = NormalizeEntryAssembly(stagingPath, requested);
        var stagedPath = NormalizeEntryAssembly(stagingPath, staged);

        // Case sensitivity can vary by directory even on Windows.
        if (requestedPath is not null && stagedPath is not null
            && !string.Equals(requestedPath, stagedPath, StringComparison.Ordinal))
        {
            throw new ExtensionIncompatibleException("The staged manifest and caller specify different extension entry assemblies.");
        }

        if ((stagedPath ?? requestedPath) is { } entryPath)
        {
            if (!File.Exists(entryPath))
            {
                throw new ExtensionLoadException($"Entry assembly not found: {entryPath}");
            }

            return entryPath;
        }

        string[] dlls = [.. Directory.GetFiles(stagingPath, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path)
                .StartsWith("Threadsmith.Extensions.Abstractions", StringComparison.Ordinal))];
        if (dlls.Length == 0)
        {
            throw new ExtensionLoadException($"No entry assembly was found in '{stagingPath}'.");
        }

        if (dlls.Length == 1)
        {
            return dlls[0];
        }

        // Multiple assemblies present (e.g. a bundled private dependency): prefer the one that references
        // the shared contract assembly. Reading metadata only (MetadataReader) avoids loading the
        // collectible context early.
        string? entry = null;
        foreach (var path in dlls)
        {
            try
            {
                if (ReferencesContractAssembly(path))
                {
                    entry = path;
                    break;
                }
            }
            catch (BadImageFormatException)
            {
                // Skip native/unmanaged payloads (e.g. bundled native dependencies).
            }
        }

        if (entry is not null)
        {
            return entry;
        }

        throw new ExtensionLoadException(
            $"Multiple entry assemblies were found in '{stagingPath}'. Provide a manifest declaring entryAssembly.");
    }

    private List<ExtensionSummary> BuildSummaries()
    {
        var summaries = new List<ExtensionSummary>();
        foreach (var generation in Generations)
        {
            var id = generation.ExtensionId.Value.ToString();
            summaries.Add(BuildSummary(id, generation.StagingPath, generation));
        }

        foreach (var package in GetDiscoveredPackagesSnapshot())
        {
            if (FindGeneration(package.Summary.ExtensionId, activeOnly: false) is null)
            {
                summaries.Add(package.Summary);
            }
        }

        return summaries;
    }

    private DiscoveredPackage? GetDiscoveredPackage(string extensionId)
    {
        lock (_gate)
        {
            return _discoveredPackages.GetValueOrDefault(extensionId);
        }
    }

    private IReadOnlyList<DiscoveredPackage> GetDiscoveredPackagesSnapshot()
    {
        lock (_gate)
        {
            return [.. _discoveredPackages.Values];
        }
    }

    private static ExtensionSummary BuildSummary(string extensionId, string directory, ExtensionGeneration? active, ExtensionManifest? manifest = null)
    {
        return new ExtensionSummary
        {
            ExtensionId = extensionId,
            GenerationId = active?.GenerationId,
            Name = active?.Descriptor.Name ?? Path.GetFileName(directory),
            Version = active?.Descriptor.Version ?? "\u2014",
            State = active?.State.ToString() ?? "Discovered",
            IsLoaded = active is not null,
            RequiredTrust = active?.MinimumTrust ?? (manifest is null ? null : RequiredTrust(manifest.RequiredTrust, manifest.Permissions)),
            AccessTypes = active?.Descriptor.AccessTypes ?? CollectAccessTypes(manifest?.Permissions ?? [], manifest?.AccessTypes ?? []),
            ToolCount = active?.Tools.Count ?? 0,
            ModelPreferenceContributorCount = active?.ModelPreferenceContributors.Count ?? 0,
            Directory = directory,
        };
    }

    private ExtensionGeneration? FindGeneration(string extensionId, bool activeOnly = true)
    {
        lock (_gate)
        {
            ExtensionGeneration? retirementCandidate = null;
            foreach (var generation in _generations.Values)
            {
                if (string.Equals(generation.Descriptor.Id, extensionId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(generation.ExtensionId.Value.ToString(), extensionId, StringComparison.OrdinalIgnoreCase))
                {
                    if (generation.State == ExtensionLifecycleState.Active)
                    {
                        return generation;
                    }

                    retirementCandidate ??= generation;
                }
            }

            // Load ignores retired generations, but presentation and unload must retain
            // cleanup after cancellation left a generation in Deactivating or UnloadBlocked.
            return activeOnly ? null : retirementCandidate;
        }
    }

    private string ResolveDiscoveryRoot()
    {
        return Path.IsPathRooted(_discoveryDirectory)
            ? _discoveryDirectory
            : Path.GetFullPath(_discoveryDirectory);
    }

    private static string? TryPeekExtensionId(
        string extensionDirectory,
        out ExtensionManifest? packageManifest,
        out bool hasManifest)
    {
        packageManifest = null;

        // Peek the extension id without loading the assembly: prefer a manifest, then the first DLL
        // that references the shared contract assembly. Returns null when no extension is found.
        var manifestPath = Path.Combine(extensionDirectory, _manifestFileName);
        hasManifest = File.Exists(manifestPath);
        if (hasManifest)
        {
            try
            {
                using var stream = File.OpenRead(manifestPath);
                var manifest = System.Text.Json.JsonSerializer.Deserialize<ExtensionManifest>(stream, _manifestOptions);
                if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Id))
                {
                    _ = RequiredTrust(manifest.RequiredTrust, manifest.Permissions);
                    packageManifest = manifest;
                    return manifest.Id;
                }
            }
            catch
            {
                // Malformed manifest; fall through to assembly probing.
            }
        }

        foreach (var dll in Directory.EnumerateFiles(extensionDirectory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            if (ReferencesContractAssembly(dll))
            {
                // Use the assembly name as a provisional id until the extension is loaded and its
                // descriptor is read.
                return Path.GetFileNameWithoutExtension(dll);
            }
        }

        return null;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<ExtensionGeneration> Generations
    {
        get
        {
            lock (_gate)
            {
                return [.. _generations.Values];
            }
        }
    }

    private async Task<ExtensionGeneration> LoadAsync(
        ExtensionLoadRequest request,
        ExtensionGenerationId? replacedGenerationId,
        DiscoveredPackage? selectedPackage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        // Snapshot caller-owned settings before the first await. Never infer repository identity
        // from the process working directory or from the extension installation directory.
        var explicitSettings = request.Configuration is { } supplied
            ? ExtensionSelectionConfig.Snapshot(supplied) : null;
        var repositoryPath = request.RepositoryPath is { } requestedRepository
            ? Path.GetFullPath(requestedRepository) : _repositoryPath;
        var repositoryPolicy = CaptureRepositoryPolicy(repositoryPath);
        if (_repositoryTrust is not null)
        {
            var sessionTrust = await _repositoryTrust(request.SessionId, cancellationToken);
            if (sessionTrust < request.EffectiveTrust)
            {
                request = request with { EffectiveTrust = sessionTrust };
            }
        }

        if (repositoryPolicy is not null && request.EffectiveTrust > repositoryPolicy.MaximumTrust)
        {
            request = request with { EffectiveTrust = repositoryPolicy.MaximumTrust };
        }

        request = request with { RepositoryPath = repositoryPath, Configuration = explicitSettings };
        var selection = explicitSettings is null && repositoryPath is not null
            ? ExtensionSelectionConfig.Load(Path.Combine(repositoryPath, ".threadsmith", "extensions.json"), deferSettings: true)
            : null;
        var expectedId = selectedPackage?.Summary.ExtensionId ?? request.Manifest?.Id;
        ExtensionId? discoveredId = string.IsNullOrWhiteSpace(expectedId) ? null : ResolveStableId(expectedId);
        string? stagingPath = null;
        ExtensionLoadContext? loadContext = null;
        var lifecycle = new ExtensionLifecycle();
        var generationId = ExtensionGenerationId.New();
        ExtensionGeneration? generation = null;
        var activationCompleted = false;
        try
        {
            if (discoveredId is { } selectedId)
            {
                await PublishDiscoveredAsync(request.SessionId, selectedId, cancellationToken);
            }

            // Stage the package before reading its authoritative manifest.
            stagingPath = await _shadowCopier.StageAsync(
                request.ExtensionDirectory,
                request.ShadowStagingRoot,
                cancellationToken);
            lifecycle.TransitionTo(ExtensionLifecycleState.Validating);
            ExtensionManifest? package = null;
            var manifestPath = Path.Combine(stagingPath, _manifestFileName);
            if (File.Exists(manifestPath))
            {
                await using var stream = File.OpenRead(manifestPath);
                package = await System.Text.Json.JsonSerializer.DeserializeAsync<ExtensionManifest>(stream, _manifestOptions, cancellationToken)
                    ?? throw new ExtensionIncompatibleException("Invalid extension manifest.");
            }

            // Manager lookup accepts case-insensitive input, but the selected package's canonical
            // ID must match the staged ID exactly: repository settings use ordinal keys.
            if ((selectedPackage is { HasManifest: true } && package is null)
                || (package is not null && !string.IsNullOrWhiteSpace(expectedId)
                    && !string.Equals(expectedId, package.Id, StringComparison.Ordinal)))
            {
                throw new ExtensionIncompatibleException("The staged manifest does not match the selected extension identity.");
            }

            var manifest = package ?? request.Manifest;
            var extensionId = discoveredId ?? ResolveStableId(manifest?.Id);
            if (discoveredId is null)
            {
                discoveredId = extensionId;
                await PublishDiscoveredAsync(request.SessionId, extensionId, cancellationToken);
            }

            // Admit contract compatibility and package trust before loading extension code.
            ValidateCompatibility(package);
            ValidateCompatibility(request.Manifest);
            ValidateNoBundledContract(stagingPath);
            var packageTrust = RequiredTrust(package?.RequiredTrust ?? ExtensionTrustRequirement.None, package?.Permissions ?? []);
            var requestedTrust = RequiredTrust(request.Manifest?.RequiredTrust ?? ExtensionTrustRequirement.None, request.Manifest?.Permissions ?? []);
            packageTrust = (RepositoryTrustLevel)Math.Max((int)packageTrust, (int)requestedTrust);
            if (request.EffectiveTrust < packageTrust)
            {
                throw new ExtensionIncompatibleException($"Extension requires repository trust {packageTrust}.");
            }

            var entryAssemblyPath = ResolveEntryAssembly(stagingPath, request.Manifest?.EntryAssembly, package?.EntryAssembly);
            var entryClass = SelectEntryClass(request.Manifest?.EntryClass, package?.EntryClass);
            lifecycle.TransitionTo(ExtensionLifecycleState.Loading);
            loadContext = new ExtensionLoadContext(entryAssemblyPath, _sharedContractAssemblyName);
            var extensionType = DiscoverExtensionType(loadContext, entryAssemblyPath, entryClass);

            // Construct the extension instance exactly once (F2: a throwaway prototype would run any
            // constructor side effects twice and could pin the collectible ALC). The same instance is
            // activated below; its Descriptor is read before activation so permissions can be validated.
            var instance = ConstructExtension(extensionType);
            var descriptor = ReadDescriptor(instance, manifest);
            var declaredPermissions = descriptor.Permissions.Concat(request.Manifest?.Permissions ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var minimumTrust = RequiredTrust(descriptor.RequiredTrust, declaredPermissions);
            minimumTrust = (RepositoryTrustLevel)Math.Max((int)minimumTrust, (int)packageTrust);
            if (request.EffectiveTrust < minimumTrust)
            {
                throw new ExtensionIncompatibleException($"Extension requires repository trust {minimumTrust}.");
            }

            if (request.Configuration is null)
            {
                request = request with
                {
                    Configuration = selection?.GetSettings(descriptor.Id)
                        ?? System.Collections.Frozen.FrozenDictionary<string, string?>.Empty,
                };
            }

            // Bind the instance to host-owned generation metadata and permitted services.
            generation = new(
                extensionId,
                generationId,
                descriptor with
                {
                    Permissions = Array.AsReadOnly(declaredPermissions),
                    AccessTypes = CollectAccessTypes(declaredPermissions, descriptor.AccessTypes.Concat(request.Manifest?.AccessTypes ?? [])),
                    Capabilities = Array.AsReadOnly(descriptor.Capabilities.ToArray()),
                },
                manifest,
                loadContext,
                instance,
                stagingPath,
                entryAssemblyPath)
            {
                MinimumTrust = minimumTrust,
                SecretResolver = declaredPermissions.Any(name => string.Equals(name.Replace("-", string.Empty), "SecretAccess", StringComparison.OrdinalIgnoreCase)) ? _secrets : null,
                Budget = new(generationId),
                RepositoryPath = repositoryPath,
            };

            // Activate privately, then recheck cancellation and repository authority.
            lifecycle.TransitionTo(ExtensionLifecycleState.Activating);
            generation.State = lifecycle.State;
            await ActivateExtensionAsync(instance, generation, request, cancellationToken);
            activationCompleted = true;
            cancellationToken.ThrowIfCancellationRequested();
            if (_repositoryTrust is not null && await _repositoryTrust(request.SessionId, cancellationToken) < minimumTrust)
            {
                throw new ExtensionIncompatibleException($"Extension requires repository trust {minimumTrust}.");
            }

            if (repositoryPolicy is not null)
            {
                _policyBinding?.Validate(repositoryPolicy);
            }

            // Commit capability registration and active-generation publication with the event batch.
            try
            {
                await _events.PublishCommittedBatchAsync(
                    [new ExtensionActivated(request.SessionId, DateTimeOffset.UtcNow, extensionId)],
                    () =>
                    {
                        if (repositoryPolicy is not null)
                        {
                            _policyBinding?.Validate(repositoryPolicy);
                        }

                        RegisterCapabilities(generation, replacedGenerationId);
                        lifecycle.TransitionTo(ExtensionLifecycleState.Active);
                        generation.State = lifecycle.State;
                        generation.LoadContextWeakReference = new WeakReference(loadContext);
                        lock (_gate)
                        {
                            _generations[generationId] = generation;
                        }

                        return true;
                    },
                    cancellationToken);
            }
            catch (CommittedDomainEventDeliveryException)
            {
                // Registration is authoritative; delivery failure must not roll back a successor.
                _logger.LogWarning("ExtensionActivationDeliveryIncomplete: generation {GenerationId} is active but event delivery did not complete.", generationId);
            }

            return generation;
        }
        catch (Exception exception)
        {
            // Revoke registrations and retire any activated instance before reporting load failure.
            _capabilities.RemoveGeneration(generationId);
            _leaseAuthority.RemoveBook(generationId);
            if (activationCompleted && generation is not null)
            {
                if (!await _unloadProcedure.RollbackActivationAsync(generation))
                {
                    _logger.LogWarning("ExtensionActivationRollbackIncomplete: unpublished generation {GenerationId} cleanup did not complete. A restart may be necessary.", generationId);
                }
            }
            else
            {
                loadContext?.Unload();
            }

            if (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Extension load failed: {Message}", exception.Message);
            }

            if (stagingPath is not null)
            {
                ShadowCopier.Discard(stagingPath);
            }

            var failedExtensionId = discoveredId ?? ExtensionId.New();
            if (discoveredId is null)
            {
                // A direct load can fail before staging yields a logical identity.
                await PublishDiscoveredAsync(request.SessionId, failedExtensionId, CancellationToken.None);
            }

            await _events.PublishAsync(
                new ExtensionLoadFailed(
                    request.SessionId,
                    DateTimeOffset.UtcNow,
                    failedExtensionId,
                    exception.Message),
                CancellationToken.None);
            throw;
        }
    }

    private Task PublishDiscoveredAsync(SessionId sessionId, ExtensionId extensionId, CancellationToken cancellationToken) =>
        _events.PublishAsync(new ExtensionDiscovered(sessionId, DateTimeOffset.UtcNow, extensionId), cancellationToken);

    private EffectiveSessionPolicy? CaptureRepositoryPolicy(string? repositoryPath)
    {
        var policy = _policyBinding?.Current;
        if (policy is not null && (repositoryPath is null
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(policy.RepositoryPath)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException("ExtensionRepositoryStale: restart Threadsmith in the active repository before discovering or loading extensions.");
        }

        return policy;
    }

    private static void ValidateNoBundledContract(string stagingPath)
    {
        // The extension package must not contain the shared contract assembly; the extension loads the
        // host's single shared copy from the default context (Â§17.11, gap #5). Detect the duplicate
        // explicitly so the rejection surfaces as DuplicateContractAssemblyException rather than a
        // wrapped ReflectionTypeLoadException.
        var bundled = Path.Combine(stagingPath, _sharedContractAssemblyName + ".dll");
        if (File.Exists(bundled))
        {
            throw new DuplicateContractAssemblyException(_sharedContractAssemblyName, bundled);
        }
    }

    private static Type DiscoverExtensionType(
        ExtensionLoadContext loadContext,
        string entryAssemblyPath,
        string? entryClass)
    {
        var assembly = loadContext.LoadFromAssemblyPath(entryAssemblyPath);
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            var loader = exception.LoaderExceptions.Length > 0
                ? (exception.LoaderExceptions[0] ?? exception)
                : exception;
            throw new ExtensionLoadException("Failed to load extension types.", loader);
        }

        // Select a concrete contract implementation, requiring an explicit choice when ambiguous.
        List<Type> candidates = [.. types
            .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericType: false }
                && typeof(IThreadsmithExtension).IsAssignableFrom(t))];

        if (candidates.Count == 0)
        {
            var assemblyName = assembly.GetName().Name ?? "<unknown>";
            throw new ExtensionLoadException(
                $"No concrete {nameof(IThreadsmithExtension)} implementation was found in '{assemblyName}'.");
        }

        if (!string.IsNullOrWhiteSpace(entryClass))
        {
            return candidates.Find(type => string.Equals(type.FullName, entryClass, StringComparison.Ordinal))
                ?? throw new ExtensionLoadException($"Entry class '{entryClass}' is not a concrete {nameof(IThreadsmithExtension)} in the entry assembly.");
        }

        if (candidates.Count > 1)
        {
            var assemblyName = assembly.GetName().Name ?? "<unknown>";
            throw new ExtensionLoadException(
                $"Multiple {nameof(IThreadsmithExtension)} implementations were found in '{assemblyName}'. "
                + "Specify EntryClass in the manifest to select the extension to activate.");
        }

        return candidates[0];
    }

    private static IThreadsmithExtension ConstructExtension(Type extensionType)
    {
        try
        {
            return (IThreadsmithExtension?)Activator.CreateInstance(extensionType)
                ?? throw new ExtensionLoadException(
                    $"Failed to construct extension type '{extensionType.FullName}'.");
        }
        catch (Exception exception) when (exception is not ExtensionLoadException)
        {
            throw new ExtensionLoadException(
                $"Failed to construct extension type '{extensionType.FullName}'.",
                exception);
        }
    }

    private static ExtensionDescriptor ReadDescriptor(IThreadsmithExtension instance, ExtensionManifest? manifest)
    {
        var descriptor = instance.Descriptor;
        if (manifest is null)
        {
            return descriptor;
        }

        return descriptor with
        {
            Id = string.IsNullOrWhiteSpace(manifest.Id) ? descriptor.Id : manifest.Id,
            Name = string.IsNullOrWhiteSpace(manifest.Name) ? descriptor.Name : manifest.Name,
            Version = string.IsNullOrWhiteSpace(manifest.Version) ? descriptor.Version : manifest.Version,
            ContractVersion = string.IsNullOrWhiteSpace(manifest.HostApiVersion)
                ? descriptor.ContractVersion
                : NormalizeHostApiVersion(manifest.HostApiVersion),
            Capabilities = manifest.Capabilities.Count > 0 ? manifest.Capabilities : descriptor.Capabilities,
            AccessTypes = CollectAccessTypes(descriptor.AccessTypes, manifest.AccessTypes),
            Permissions = descriptor.Permissions.Concat(manifest.Permissions).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

    private static void ValidateCompatibility(ExtensionManifest? manifest)
    {
        if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.HostApiVersion)
            && NormalizeHostApiVersion(manifest.HostApiVersion).Split('.')[0] != ExtensionContractVersion.Current.Split('.')[0])
        {
            throw new ExtensionIncompatibleException(
                $"Extension '{manifest.Id}' requires host API version '{manifest.HostApiVersion}' "
                + $"but the host supports '{ExtensionContractVersion.Current}'.");
        }
    }

    private static string NormalizeHostApiVersion(string version)
        => string.Equals(version, "current", StringComparison.OrdinalIgnoreCase) ? ExtensionContractVersion.Current : version;

    private static IReadOnlyList<string> CollectAccessTypes(IEnumerable<string> permissions, IEnumerable<string> descriptions)
    {
        return Array.AsReadOnly(permissions.Concat(descriptions).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static RepositoryTrustLevel RequiredTrust(ExtensionTrustRequirement declared, IReadOnlyList<string> permissions)
    {
        var minimum = CapabilityProxy.MapTrust(declared);
        foreach (var level in Enum.GetValues<RepositoryTrustLevel>())
        {
            if (level >= minimum && permissions.All(name => IsPermissionGranted(name, GrantPermissions(level))))
            {
                return level;
            }
        }

        throw new ExtensionIncompatibleException("Unsupported extension permissions.");
    }

    private static ExtensionPermission GrantPermissions(RepositoryTrustLevel trust)
    {
        var granted = ExtensionPermission.None;
        if (trust >= RepositoryTrustLevel.TrustedRead)
        {
            granted |= ExtensionPermission.RepositoryRead | ExtensionPermission.HostEventObservation;
        }

        if (trust >= RepositoryTrustLevel.TrustedBuild)
        {
            granted |= ExtensionPermission.ProcessExecute | ExtensionPermission.NetworkAccess
                | ExtensionPermission.ModelProviderAccess;
        }

        if (trust >= RepositoryTrustLevel.TrustedMutation)
        {
            granted |= ExtensionPermission.RepositoryWrite | ExtensionPermission.SessionArtifactAccess
                | ExtensionPermission.UiCommandContribution;
        }

        if (trust >= RepositoryTrustLevel.FullyTrustedAutomation)
        {
            granted |= ExtensionPermission.SecretAccess;
        }

        return granted;
    }

    private static bool IsPermissionGranted(string permission, ExtensionPermission granted)
    {
        // Permission names follow the kebab-case manifest convention (Â§17.8) e.g. "repository-read".
        var normalized = permission.Replace("-", string.Empty);
        return Enum.TryParse<ExtensionPermission>(normalized, ignoreCase: true, out var requested)
            && (granted & requested) == requested;
    }

    private static string? SelectEntryClass(string? requested, string? staged)
    {
        if (!string.IsNullOrWhiteSpace(requested) && !string.IsNullOrWhiteSpace(staged)
            && !string.Equals(requested, staged, StringComparison.Ordinal))
        {
            throw new ExtensionIncompatibleException("The staged manifest and caller specify different extension entry classes.");
        }

        return string.IsNullOrWhiteSpace(staged) ? requested : staged;
    }

    private static string? NormalizeEntryAssembly(string stagingPath, string? entryAssembly)
    {
        if (string.IsNullOrWhiteSpace(entryAssembly))
        {
            return null;
        }

        if (!Path.IsPathRooted(entryAssembly))
        {
            var path = Path.GetFullPath(entryAssembly, Path.GetFullPath(stagingPath));
            var relative = Path.GetRelativePath(stagingPath, path);
            if (!Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return path;
            }
        }

        throw new ExtensionIncompatibleException("The entry assembly must be inside the staged extension package.");
    }

    private static bool ReferencesContractAssembly(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        if (!peReader.HasMetadata)
        {
            return false;
        }

        var reader = peReader.GetMetadataReader();
        foreach (var handle in reader.AssemblyReferences)
        {
            var reference = reader.GetAssemblyReference(handle);
            var name = reader.GetString(reference.Name);
            if (name?.StartsWith("Threadsmith.Extensions.Abstractions", StringComparison.Ordinal) == true)
            {
                return true;
            }
        }

        return false;
    }

    private async Task ActivateExtensionAsync(
        IThreadsmithExtension instance,
        ExtensionGeneration generation,
        ExtensionLoadRequest request,
        CancellationToken cancellationToken)
    {
        var logger = new ExtensionLogger(CreateExtensionLogger(generation.Descriptor), generation.SecretProtection);
        var configuration = new ExtensionConfiguration(request.Configuration
            ?? System.Collections.Frozen.FrozenDictionary<string, string?>.Empty);
        var collector = new ExtensionCapabilityCollector(generation);
        var hostInformation = new ExtensionHostInformation
        {
            HostVersion = request.HostVersion,
            ContractVersion = ExtensionContractVersion.Current,
            RepositoryPath = request.RepositoryPath,
        };
        var context = new ExtensionActivationContext(
            hostInformation,
            configuration,
            logger,
            collector,
            generation.Lifetime.Token);

        // Invoke extension activation and translate failures at the host boundary.
        try
        {
            await instance.ActivateAsync(context, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ExtensionValidationException exception)
        {
            var reason = generation.SecretProtection.SafeLogMessage(exception.Message);
            if (string.IsNullOrWhiteSpace(reason))
            {
                reason = "Extension validation failed.";
            }

            const int maximumReasonLength = 2048;
            if (reason.Length > maximumReasonLength)
            {
                reason = reason[..maximumReasonLength] + " [truncated]";
            }

            throw new ExtensionActivationException(reason);
        }
        catch (Exception exception)
        {
            throw new ExtensionActivationException(
                $"Extension '{generation.Descriptor.Id}' failed during activation.",
                exception);
        }
    }

    private void RegisterCapabilities(
        ExtensionGeneration generation,
        ExtensionGenerationId? replacedGenerationId)
    {
        // After successful activation, wire the extension's registered capabilities into the global
        // capability registry so the tool pipeline can resolve and invoke them (plan-16 Â§2).
        _capabilities.RegisterGeneration(generation, replacedGenerationId);
    }

    private ILogger CreateExtensionLogger(ExtensionDescriptor descriptor)
    {
        // Derive the extension-facing logger from the host's logger factory so extension log output
        // flows through the host pipeline. A no-op factory is used when the host does not supply one
        // (e.g. isolated unit tests).
        var category = string.IsNullOrWhiteSpace(descriptor.Id)
            ? "Threadsmith.Extensions.Unknown"
            : $"Threadsmith.Extensions.{descriptor.Id}";
        return _extensionLoggerFactory.CreateLogger(category);
    }

    private ExtensionId ResolveStableId(string? logicalId)
    {
        var key = string.IsNullOrWhiteSpace(logicalId) ? Guid.NewGuid().ToString("N") : logicalId;
        lock (_gate)
        {
            if (_stableIds.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var id = ExtensionId.New();
            _stableIds[key] = id;
            return id;
        }
    }

    private sealed record DiscoveredPackage(ExtensionSummary Summary, bool HasManifest);
}
