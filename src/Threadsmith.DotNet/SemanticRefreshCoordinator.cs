namespace Threadsmith.DotNet;

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <summary>Bounds for transient notification queues and diagnostic text during semantic refresh.</summary>
public sealed record SemanticRefreshResourceLimits
{
    /// <summary>Initializes a new instance of the <see cref="SemanticRefreshResourceLimits"/> class.</summary>
    public SemanticRefreshResourceLimits(
        int maximumPendingPaths = 1024,
        int maximumRecentHostEchoIdentities = 1024,
        int maximumSafeReasonLength = 256,
        int maximumStableFileReadAttempts = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPendingPaths);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRecentHostEchoIdentities);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSafeReasonLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumStableFileReadAttempts);
        MaximumStableFileReadAttempts = maximumStableFileReadAttempts;
        MaximumPendingPaths = maximumPendingPaths;
        MaximumRecentHostEchoIdentities = maximumRecentHostEchoIdentities;
        MaximumSafeReasonLength = maximumSafeReasonLength;
    }

    /// <summary>Gets the maximum attempts to capture a stable file.</summary>
    public int MaximumStableFileReadAttempts { get; }

    /// <summary>Gets the maximum pending path count.</summary>
    public int MaximumPendingPaths { get; }

    /// <summary>Gets the maximum retained host echo identity count.</summary>
    public int MaximumRecentHostEchoIdentities { get; }

    /// <summary>Gets the maximum safe failure-reason character count.</summary>
    public int MaximumSafeReasonLength { get; }

    /// <summary>Gets the production semantic refresh resource limits.</summary>
    public static SemanticRefreshResourceLimits Production { get; } = new();
}

/// <summary>Owns workspace-scoped monitoring and single-flight semantic refresh convergence.</summary>
public sealed class SemanticRefreshCoordinator :
    ISemanticRefreshCoordinator,
    ISemanticHostMutationAttribution,
    ICommandHandler<EnsureSemanticCurrentCommand, SemanticRefreshResult>,
    ICommandHandler<ForceSemanticRefreshCommand, SemanticRefreshResult>,
    ICommandHandler<RecoverValidationBaselineCommand, ValidationBaselineRecoveryResult>
{
    private static readonly TimeSpan _defaultMaximumBurstWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _defaultRecentHostEchoLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _defaultSettleInterval = TimeSpan.FromMilliseconds(350);
    private readonly Dictionary<SessionId, WorkspaceBinding> _bindings = [];
    private readonly Dictionary<WorkspaceId, WorkspaceBinding> _workspaceBindings = [];
    private readonly ISemanticRefreshBackend _backend;
    private readonly IDomainEventStream _events;
    private readonly ISemanticFileSnapshotReader? _fileSnapshotReader;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly ILogger<SemanticRefreshCoordinator> _logger;
    private readonly SemanticStartupProgress? _startupProgress;
    private readonly TimeSpan _maximumBurstWindow;
    private readonly ISemanticPathSafetyValidator? _pathSafetyValidator;
    private readonly ISemanticRefreshPublicationGate? _publicationGate;
    private readonly TimeSpan _recentHostEchoLifetime;
    private readonly SemanticRefreshResourceLimits _resourceLimits;
    private readonly int _maximumConcurrentFileReads;
    private readonly TimeSpan _settleInterval;
    private readonly TimeProvider _timeProvider;
    private readonly IRepositoryFileObserver _fileObserver;
    private readonly bool _ownsFileObserver;
    private readonly bool _watchFileSystem;
    private long _nextBindingGeneration;
    private int _disposed;
    private Func<bool>? _hasActiveWork;

    /// <summary>Initializes a new instance of the <see cref="SemanticRefreshCoordinator"/> class.</summary>
    public SemanticRefreshCoordinator(
        SemanticEngineRegistry semanticEngines,
        IDomainEventStream events,
        ILogger<SemanticRefreshCoordinator> logger,
        ISemanticRefreshPublicationGate? publicationGate = null,
        TimeProvider? timeProvider = null,
        TimeSpan? settleInterval = null,
        TimeSpan? maximumBurstWindow = null,
        SemanticRefreshResourceLimits? resourceLimits = null,
        IRepositoryFileObserver? fileObserver = null,
        SemanticResourceLimits? semanticResourceLimits = null)
        : this(
            new RegistrySemanticRefreshBackend(semanticEngines),
            events,
            logger,
            publicationGate,
            timeProvider,
            settleInterval,
            maximumBurstWindow,
            watchFileSystem: true,
            fileSnapshotReader: null,
            pathSafetyValidator: null,
            resourceLimits: resourceLimits,
            fileObserver: fileObserver,
            semanticResourceLimits: semanticResourceLimits)
    {
        semanticEngines.SetConfidencePublisher(PublishWorkspaceConfidenceAsync);
        _startupProgress = semanticEngines.StartupProgress;
    }

    /// <inheritdoc />
    public bool IsCurrent(SessionId sessionId)
    {
        var binding = GetBinding(sessionId, required: false);
        if (binding is null)
        {
            return true;
        }

        lock (binding.Gate)
        {
            return !binding.IsObsolete
                && !binding.IsLoading
                && binding.BindingFailure is null
                && !binding.HasWork;
        }
    }

    /// <inheritdoc />
    public bool TryGetWorkspaceId(SessionId sessionId, out WorkspaceId workspaceId)
    {
        lock (_gate)
        {
            if (_bindings.TryGetValue(sessionId, out var binding))
            {
                workspaceId = binding.Request.WorkspaceId;
                return true;
            }
        }

        workspaceId = default;
        return false;
    }

    /// <inheritdoc />
    public bool TryAdmitCurrent(
        SessionId sessionId,
        WorkspaceId expectedWorkspaceId,
        Func<bool> admit)
    {
        ArgumentNullException.ThrowIfNull(admit);
        lock (_gate)
        {
            if (!_bindings.TryGetValue(sessionId, out var binding))
            {
                return expectedWorkspaceId == default && admit();
            }

            if (binding.Request.WorkspaceId != expectedWorkspaceId)
            {
                return false;
            }

            lock (binding.Gate)
            {
                return !binding.IsObsolete
                    && !binding.IsLoading
                    && binding.BindingFailure is null
                    && !binding.HasWork
                    && admit();
            }
        }
    }

    /// <summary>Initializes a new instance of the <see cref="SemanticRefreshCoordinator"/> class with a testable backend.</summary>
    internal SemanticRefreshCoordinator(
        ISemanticRefreshBackend backend,
        IDomainEventStream events,
        ILogger<SemanticRefreshCoordinator> logger,
        ISemanticRefreshPublicationGate? publicationGate = null,
        TimeProvider? timeProvider = null,
        TimeSpan? settleInterval = null,
        TimeSpan? maximumBurstWindow = null,
        bool watchFileSystem = false,
        ISemanticFileSnapshotReader? fileSnapshotReader = null,
        ISemanticPathSafetyValidator? pathSafetyValidator = null,
        TimeSpan? recentHostEchoLifetime = null,
        Func<string, FileSystemWatcher>? watcherFactory = null,
        SemanticRefreshResourceLimits? resourceLimits = null,
        SemanticStartupProgress? startupProgress = null,
        IRepositoryFileObserver? fileObserver = null,
        SemanticResourceLimits? semanticResourceLimits = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(logger);
        if (settleInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(settleInterval));
        }

        if (maximumBurstWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumBurstWindow));
        }

        if (recentHostEchoLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(recentHostEchoLifetime));
        }

        _backend = backend;
        _startupProgress = startupProgress;
        _events = events;
        _fileSnapshotReader = fileSnapshotReader;
        _logger = logger;
        _publicationGate = publicationGate;
        _recentHostEchoLifetime = recentHostEchoLifetime ?? _defaultRecentHostEchoLifetime;
        _resourceLimits = resourceLimits ?? SemanticRefreshResourceLimits.Production;
        var semanticLimits = semanticResourceLimits ?? new SemanticResourceLimits();
        semanticLimits.Validate();
        _maximumConcurrentFileReads = semanticLimits.MaximumConcurrentFileReads;
        _pathSafetyValidator = pathSafetyValidator;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _settleInterval = settleInterval ?? _defaultSettleInterval;
        _maximumBurstWindow = maximumBurstWindow ?? _defaultMaximumBurstWindow;
        _fileObserver = fileObserver ?? new RepositoryFileObserver(watcherFactory ?? (static path => new FileSystemWatcher(path)), logger);
        _ownsFileObserver = fileObserver is null;
        if (_maximumBurstWindow < _settleInterval)
        {
            throw new ArgumentException(
                "The maximum burst window cannot be shorter than the settle interval.",
                nameof(maximumBurstWindow));
        }

        _watchFileSystem = watchFileSystem;
    }

    /// <summary>Installs a pending lifecycle binding before its initial semantic load begins.</summary>
    public async Task<long> BeginBindingAsync(
        SemanticLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = await BeginBindingCoreAsync(request, cancellationToken);
        return result.Generation;
    }

    /// <inheritdoc />
    public async Task BindAsync(
        SemanticLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        await BindCoreAsync(request, expectedGeneration: null, cancellationToken);
    }

    /// <summary>Completes only the exact pending lifecycle binding that began the load.</summary>
    public Task CompleteBindingAsync(
        SemanticLoadRequest request,
        long expectedGeneration,
        CancellationToken cancellationToken)
    {
        return BindCoreAsync(request, expectedGeneration, cancellationToken);
    }

    /// <summary>Binds directly or completes an exact pending lifecycle generation.</summary>
    public async Task BindCoreAsync(
        SemanticLoadRequest request,
        long? expectedGeneration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var repositoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.RepositoryPath));
        if (!Directory.Exists(repositoryPath))
        {
            throw new InvalidOperationException("The semantic repository binding no longer exists.");
        }

        var normalizedRequest = request with
        {
            RepositoryPath = repositoryPath,
            SolutionPath = Path.GetFullPath(request.SolutionPath),
        };
        WorkspaceBinding binding;
        var reusedPendingBinding = false;
        var bindingsToDispose = new HashSet<WorkspaceBinding>();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_bindings.TryGetValue(request.SessionId, out var pending)
                && pending.IsLoading
                && (!expectedGeneration.HasValue || pending.Generation == expectedGeneration.Value)
                && pending.Request.WorkspaceId == request.WorkspaceId
                && PathComparer.Equals(pending.Request.SolutionPath, normalizedRequest.SolutionPath))
            {
                binding = pending;
                reusedPendingBinding = true;
            }
            else
            {
                if (expectedGeneration.HasValue)
                {
                    throw new OperationCanceledException(
                        "The pending semantic binding was superseded before it completed.");
                }

                binding = new WorkspaceBinding(
                    normalizedRequest,
                    Interlocked.Increment(ref _nextBindingGeneration),
                    _watchFileSystem,
                    _fileObserver);
                if (_workspaceBindings.Remove(request.WorkspaceId, out var replacedWorkspace))
                {
                    // Direct binding adopts the engine's already-loaded preparation and retires older operations.
                    MarkBindingObsolete(replacedWorkspace, retainCurrentPreparation: true);
                    foreach (var alias in replacedWorkspace.SessionIds)
                    {
                        _bindings[alias] = binding;
                        binding.SessionIds.Add(alias);
                    }

                    replacedWorkspace.SessionIds.Clear();
                    bindingsToDispose.Add(replacedWorkspace);
                }

                if (_bindings.TryGetValue(request.SessionId, out var replacedSession)
                    && !ReferenceEquals(replacedSession, binding))
                {
                    DetachSessionBindingLocked(request.SessionId, bindingsToDispose);
                }

                _bindings[request.SessionId] = binding;
                binding.SessionIds.Add(request.SessionId);
                _workspaceBindings[request.WorkspaceId] = binding;
            }
        }

        await DisposeBindingsAsync(bindingsToDispose);

        // Establish monitoring and reconcile loaded identities before opening refresh admission.
        try
        {
            using var monitoringProgress = _startupProgress?.Begin(request.SessionId, SemanticStartupPhase.StartMonitoring, cancellationToken);
            binding.StartWatching(
                change => QueueChange(binding, change),
                () => QueueRecovery(binding, restartWatcher: true));
            monitoringProgress?.Complete();
            using var documentsProgress = _startupProgress?.Begin(request.SessionId, SemanticStartupPhase.ReadDocuments, cancellationToken);
            var loadedDocuments = (await _backend.GetLoadedDocumentsAsync(
                request.WorkspaceId,
                cancellationToken)).Where(document => !SemanticRefreshPathPolicy.IsIgnoredGeneratedDocument(request.RepositoryPath, document.Path)).ToArray();
            documentsProgress?.Complete();
            var loadedInventory = _backend.GetRefreshInventory(request.WorkspaceId);
            lock (binding.Gate)
            {
                // Publish exact restore membership before enabling its watchers.
                binding.WatchedInventory = loadedInventory;
                foreach (var document in loadedDocuments)
                {
                    binding.AppliedIdentities[document.Path] = document.ContentIdentity;
                }
            }

            // Add exact non-recursive roots for loaded documents that intentionally live beneath
            // a normally ignored directory without interrupting the already-active monitor.
            using var reconciliationProgress = _startupProgress?.Begin(request.SessionId, SemanticStartupPhase.ReconcileSnapshots, cancellationToken);
            binding.StartWatching(
                change => QueueChange(binding, change),
                () => QueueRecovery(binding, restartWatcher: true));
            await SeedAuthoritativeInputIdentitiesAsync(binding, cancellationToken);
            await ReconcileBoundDocumentsAsync(binding, loadedDocuments, cancellationToken);
            reconciliationProgress?.Complete();
            lock (binding.Gate)
            {
                ThrowIfObsolete(binding);
                binding.IsLoading = false;
                binding.BindingFailure = null;
                binding.InitialLoadCompletion.TrySetResult();
                if (binding.HasWork)
                {
                    _ = EnsureWorkerLockedAsync(binding);
                }
            }
        }
        catch (Exception exception)
        {
            binding.StopWatching();
            if (reusedPendingBinding || exception is InvalidDataException)
            {
                lock (binding.Gate)
                {
                    binding.BindingFailure = exception;
                    if (reusedPendingBinding)
                    {
                        binding.InitialLoadCompletion.TrySetException(
                            exception is InvalidDataException
                                ? exception
                                : new InvalidOperationException(
                                    "Semantic loading completed, but repository monitoring could not start."));
                    }
                }
            }
            else
            {
                lock (_gate)
                {
                    foreach (var alias in binding.SessionIds.ToArray())
                    {
                        if (_bindings.TryGetValue(alias, out var current)
                            && ReferenceEquals(current, binding))
                        {
                            _bindings.Remove(alias);
                        }
                    }

                    binding.SessionIds.Clear();
                    if (_workspaceBindings.TryGetValue(request.WorkspaceId, out var currentWorkspace)
                        && ReferenceEquals(currentWorkspace, binding))
                    {
                        MarkBindingObsolete(binding);
                        _workspaceBindings.Remove(request.WorkspaceId);
                    }
                }

                await DisposeBindingAsync(binding);
            }

            throw;
        }
    }

    /// <summary>Fails a pending lifecycle binding so request admission remains closed.</summary>
    public Task FailBindingAsync(
        SessionId sessionId,
        string safeReason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(safeReason);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = GetBinding(sessionId, required: false);
        if (binding is not null)
        {
            lock (binding.Gate)
            {
                if (binding.IsLoading)
                {
                    binding.BindingFailure = new InvalidOperationException(safeReason);
                    binding.InitialLoadCompletion.TrySetException(binding.BindingFailure);
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>Fails only the exact pending lifecycle binding that began the load.</summary>
    public Task FailBindingAsync(
        SessionId sessionId,
        long expectedGeneration,
        string safeReason,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(safeReason);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = GetBinding(sessionId, required: false);
        if (binding is not null)
        {
            lock (binding.Gate)
            {
                if (binding.IsLoading && binding.Generation == expectedGeneration)
                {
                    binding.BindingFailure = new InvalidOperationException(safeReason);
                    binding.InitialLoadCompletion.TrySetException(binding.BindingFailure);
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task UnbindAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bindingsToDispose = new HashSet<WorkspaceBinding>();
        lock (_gate)
        {
            DetachSessionBindingLocked(sessionId, bindingsToDispose);
        }

        foreach (var binding in bindingsToDispose)
        {
            await DisposeBindingAsync(binding);
        }
    }

    /// <inheritdoc />
    public ValueTask ObserveChangeAsync(
        SemanticFileChange change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentException.ThrowIfNullOrWhiteSpace(change.Path);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var binding = GetBinding(change.SessionId, required: false);
        if (binding is null)
        {
            return ValueTask.CompletedTask;
        }

        QueueChange(binding, change);
        if (change.Kind == SemanticFileChangeKind.Renamed
            && !string.IsNullOrWhiteSpace(change.PreviousPath))
        {
            QueueChange(binding, change with
            {
                Path = change.PreviousPath,
                Kind = SemanticFileChangeKind.Deleted,
                PreviousPath = null,
            });
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<SemanticRefreshResult> EnsureCurrentAsync(
        SessionId sessionId,
        SemanticRefreshReason reason,
        CancellationToken cancellationToken = default)
    {
        var binding = GetBinding(sessionId, required: false);
        if (binding is null)
        {
            return CreateCleanResult(default, reason, SemanticConfidenceLevel.None, 0, 0);
        }

        var waitedForRefresh = false;
        while (true)
        {
            Task? initialLoad = null;
            Task? worker = null;
            lock (binding.Gate)
            {
                ThrowIfObsolete(binding);
                if (binding.BindingFailure is not null)
                {
                    throw new InvalidOperationException(
                        "The semantic repository binding could not establish current state.",
                        binding.BindingFailure);
                }

                if (binding.IsLoading)
                {
                    initialLoad = binding.InitialLoadCompletion.Task;
                }
                else if (!binding.HasWork)
                {
                    if (waitedForRefresh && binding.LastResult is not null)
                    {
                        return binding.LastResult;
                    }

                    return CreateCleanResult(
                        binding.Request.WorkspaceId,
                        reason,
                        _backend.GetConfidence(binding.Request.WorkspaceId),
                        binding.DirtyVersion,
                        binding.AppliedVersion);
                }
                else
                {
                    if (binding.Worker is not null)
                    {
                        SemanticRefreshMetrics.JoinedWaiters.Add(1);
                    }

                    worker = EnsureWorkerLockedAsync(binding);
                }
            }

            var pending = initialLoad ?? worker
                ?? throw new InvalidOperationException("Semantic refresh admission state is invalid.");
            await pending.WaitAsync(cancellationToken);
            waitedForRefresh |= worker is not null;
        }
    }

    /// <inheritdoc />
    public async Task<SemanticRefreshResult> ForceRefreshAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        var binding = GetBinding(sessionId, required: true)
            ?? throw new InvalidOperationException("No repository solution is bound for semantic refresh.");
        SemanticRefreshMetrics.Forced.Add(1);
        while (true)
        {
            Task? initialLoad;
            lock (binding.Gate)
            {
                ThrowIfObsolete(binding);
                if (binding.BindingFailure is not null)
                {
                    throw new InvalidOperationException(
                        "The semantic repository binding could not establish current state.",
                        binding.BindingFailure);
                }

                initialLoad = binding.IsLoading ? binding.InitialLoadCompletion.Task : null;
            }

            if (initialLoad is null)
            {
                break;
            }

            await initialLoad.WaitAsync(cancellationToken);
        }

        // Coalesce concurrent force requests onto one version, then await that exact obligation.
        long requestedForce;
        lock (binding.Gate)
        {
            ThrowIfObsolete(binding);
            if (binding.ForceRequestedVersion == binding.ForceAppliedVersion)
            {
                binding.ForceRequestedVersion++;
            }

            requestedForce = binding.ForceRequestedVersion;
            if (!binding.IsLoading)
            {
                _ = EnsureWorkerLockedAsync(binding);
            }
        }

        while (true)
        {
            Task worker;
            lock (binding.Gate)
            {
                ThrowIfObsolete(binding);
                if (binding.ForceAppliedVersion >= requestedForce)
                {
                    return binding.LastResult
                        ?? throw new InvalidOperationException(
                            "The forced semantic refresh completed without a result.");
                }

                worker = EnsureWorkerLockedAsync(binding);
            }

            await worker.WaitAsync(cancellationToken);
        }
    }

    /// <inheritdoc />
    public Task<SemanticRefreshResult> HandleAsync(
        EnsureSemanticCurrentCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return EnsureCurrentAsync(command.SessionId, command.Reason, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SemanticRefreshResult> HandleAsync(
        ForceSemanticRefreshCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return ForceRefreshAsync(command.SessionId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ValidationBaselineRecoveryResult> HandleAsync(
        RecoverValidationBaselineCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var binding = GetBinding(command.SessionId, required: false);
        if (binding is null || _publicationGate is null || _hasActiveWork is null)
        {
            return new(false, null, "Baseline recovery is unavailable without a bound workspace and run admission authority.");
        }

        // Use the ordinary full refresh. It does not accept a diagnostic baseline.
        await ForceRefreshAsync(command.SessionId, cancellationToken);
        return await _publicationGate.PublishAsync(
            command.SessionId,
            binding.Request.WorkspaceId,
            async token =>
        {
            if (_hasActiveWork())
            {
                return new ValidationBaselineRecoveryResult(false, null, "Baseline recovery was not accepted because a run is active. Wait for all runs to finish and retry.");
            }

            // The gate blocks new run admission. Binding settlement is checked again at acceptance.
            return await _backend.RecoverValidationBaselineAsync(
                binding.Request.WorkspaceId,
                command.SessionId,
                binding.Request.RepositoryPath,
                accept =>
                {
                    lock (binding.Gate)
                    {
                        if (binding.IsObsolete || binding.IsLoading || binding.BindingFailure is not null
                            || binding.HasWork || binding.ActiveHostMutations.Count != 0)
                        {
                            return new(false, null, "Baseline recovery was not accepted because semantic inputs changed during the checks. Retry after refresh completes.");
                        }

                        return accept();
                    }
                },
                token);
        },
            cancellationToken);
    }

    /// <summary>Connects manual recovery to the application run owner; inspected under the publication gate.</summary>
    public void SetActiveWorkInspector(Func<bool> hasActiveWork)
    {
        ArgumentNullException.ThrowIfNull(hasActiveWork);
        _hasActiveWork = hasActiveWork;
    }

    /// <inheritdoc />
    public Task<SemanticHostMutationRegistration?> RegisterExpectedWritesAsync(
        SessionId sessionId,
        WorkspaceId workspaceId,
        MutationSetId mutationSetId,
        IReadOnlyList<SemanticHostWriteExpectation> writes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = GetBinding(sessionId, required: false);
        if (binding is null || binding.Request.WorkspaceId != workspaceId)
        {
            return Task.FromResult<SemanticHostMutationRegistration?>(null);
        }

        var prepared = new List<(string Path, HashSet<string> Identities, bool ExistedBefore)>();
        foreach (var write in writes)
        {
            var fullPath = NormalizePath(binding, write.RelativePath);
            if (fullPath is null || !IsPotentiallyRelevant(binding, fullPath, SemanticFileChangeKind.Changed))
            {
                continue;
            }

            var identities = new HashSet<string>(StringComparer.Ordinal)
            {
                write.ContentIdentity,
            };
            if (write.AllowMissingTransition)
            {
                identities.Add("missing");
            }

            if (!string.IsNullOrWhiteSpace(write.CompensationContentIdentity))
            {
                identities.Add(write.CompensationContentIdentity);
            }

            prepared.Add((fullPath, identities, write.ExistedBefore));
        }

        lock (binding.Gate)
        {
            ThrowIfObsolete(binding);

            // Register expected identities atomically with the mutation fence that delays refresh.
            var pathShapes = prepared.ToDictionary(
                item => item.Path,
                item => item.ExistedBefore,
                PathComparer);
            if (binding.CompletingHostMutations.Contains(mutationSetId)
                || !binding.ActiveHostMutations.TryAdd(mutationSetId, pathShapes))
            {
                throw new InvalidOperationException(
                    "The semantic host-write registration is already active.");
            }

            foreach (var write in prepared)
            {
                binding.HostIdentities[write.Path] = write.Identities;
                binding.HostMismatchPaths.Remove(write.Path);
            }
        }

        SemanticHostMutationRegistration registration = new(
            sessionId,
            workspaceId,
            mutationSetId,
            binding.Generation);
        return Task.FromResult<SemanticHostMutationRegistration?>(registration);
    }

    /// <inheritdoc />
    public async Task CompleteExpectedWritesAsync(
        SemanticHostMutationRegistration registration,
        IReadOnlyList<string> relativePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = GetBinding(registration.SessionId, required: false);
        if (binding is not null
            && (binding.Generation != registration.BindingGeneration
                || binding.Request.WorkspaceId != registration.WorkspaceId))
        {
            return;
        }

        if (binding is not null)
        {
            var paths = relativePaths
                .Select(path => NormalizePath(binding, path))
                .Where(path => path is not null)
                .Select(path => path ?? string.Empty)
                .ToArray();
            IReadOnlyDictionary<string, bool>? pathShapes;
            lock (binding.Gate)
            {
                if (binding.IsObsolete
                    || !binding.ActiveHostMutations.Remove(
                        registration.MutationSetId,
                        out pathShapes))
                {
                    return;
                }

                binding.CompletingHostMutations.Add(registration.MutationSetId);
            }

            try
            {
                foreach (var path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsPotentiallyRelevant(binding, path, SemanticFileChangeKind.Changed))
                    {
                        continue;
                    }

                    var content = await ReadStableFileAsync(binding, path, cancellationToken);
                    if (!content.IsStable)
                    {
                        QueueRecovery(binding);
                        continue;
                    }

                    SemanticRefreshReason source;
                    lock (binding.Gate)
                    {
                        var matches = binding.HostIdentities.TryGetValue(path, out var identities)
                            && identities.Contains(content.Identity);
                        source = matches
                            ? SemanticRefreshReason.HostMutation
                            : SemanticRefreshReason.ExternalChange;
                        if (!matches)
                        {
                            binding.HostMismatchPaths.Add(path);
                        }
                    }

                    var existedBefore = pathShapes?.TryGetValue(path, out var existed) == true && existed;
                    var kind = content.Exists
                        ? existedBefore
                            ? SemanticFileChangeKind.Changed
                            : SemanticFileChangeKind.Created
                        : SemanticFileChangeKind.Deleted;
                    QueueChange(
                        binding,
                        new SemanticFileChange(
                            registration.SessionId,
                            path,
                            kind,
                            source));
                }
            }
            finally
            {
                lock (binding.Gate)
                {
                    // Keep the worker fenced until every completion snapshot has been
                    // classified; refreshing earlier consumes the expected identities.
                    binding.CompletingHostMutations.Remove(registration.MutationSetId);
                }
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetimeCancellation.CancelAsync();
        WorkspaceBinding[] bindings;
        lock (_gate)
        {
            bindings = [.. _workspaceBindings.Values];
            foreach (var binding in bindings)
            {
                MarkBindingObsolete(binding);
                binding.SessionIds.Clear();
            }

            _bindings.Clear();
            _workspaceBindings.Clear();
        }

        foreach (var binding in bindings)
        {
            await DisposeBindingAsync(binding);
        }

        _lifetimeCancellation.Dispose();
        if (_ownsFileObserver)
        {
            _fileObserver.Dispose();
        }
    }

    /// <summary>Captures surviving aliases whose queued loads must be fenced before initialization changes owner.</summary>
    internal SemanticLoadRequest[] GetPendingLoadSuccessors(SessionId sessionId)
    {
        lock (_gate)
        {
            if (!_bindings.TryGetValue(sessionId, out var binding) || binding.SessionIds.Count < 2)
            {
                return [];
            }

            lock (binding.Gate)
            {
                if ((!binding.IsLoading && !binding.InitialPublicationPending) || binding.Request.SessionId != sessionId)
                {
                    return [];
                }

                return [.. binding.SessionIds.Where(id => id != sessionId).Select(id => binding.Request with { SessionId = id })];
            }
        }
    }

    /// <summary>Records successful initial publication only for the exact lifecycle binding.</summary>
    internal void CompleteInitialPublication(SessionId sessionId, long generation)
    {
        lock (_gate)
        {
            if (_bindings.TryGetValue(sessionId, out var binding) && binding.Generation == generation)
            {
                lock (binding.Gate)
                {
                    binding.InitialPublicationPending = false;
                }
            }
        }
    }

    /// <summary>Begins lifecycle binding and reports whether the workspace already has one authority.</summary>
    internal Task<SemanticBindingBeginResult> BeginBindingForLifecycleAsync(
        SemanticLoadRequest request,
        CancellationToken cancellationToken)
    {
        return BeginBindingCoreAsync(request, cancellationToken);
    }

    /// <summary>Runs a lifecycle-selected replacement load at the workspace publication boundary.</summary>
    internal Task<SemanticLoadResult> PublishLifecycleBindingAsync(
        SemanticLoadRequest request,
        Func<CancellationToken, Task<SemanticLoadResult>> publication,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(publication);
        return _publicationGate is null
            ? publication(cancellationToken)
            : _publicationGate.PublishAsync(
                request.SessionId,
                request.WorkspaceId,
                publication,
                cancellationToken);
    }

    /// <summary>Publishes a reused binding's current confidence in order with workspace preparation.</summary>
    internal async Task PublishReusedBindingAsync(
        SemanticLoadRequest request,
        Func<SemanticConfidenceLevel, CancellationToken, Task> publication,
        CancellationToken cancellationToken)
    {
        var binding = GetBinding(request.SessionId, required: true)
            ?? throw new InvalidOperationException("No semantic workspace binding is available.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, binding.LifetimeCancellation.Token);
        await EnsureCurrentAsync(request.SessionId, SemanticRefreshReason.UserAdmission, lifetime.Token);
        await _backend.PublishCurrentConfidenceAsync(request.WorkspaceId, publication, lifetime.Token);
    }

    /// <summary>Confirms stable inputs and routes unverified changes to the existing refresh queue.</summary>
    internal static IReadOnlyDictionary<string, StableFileContent> CompareAuthoritativeInputs(
        SemanticRefreshInventory inventory,
        AuthoritativeInputSnapshot? beforeSnapshot,
        AuthoritativeInputSnapshot currentSnapshot,
        Action<string, SemanticFileChangeKind> changed,
        Action recover)
    {
        // Validate snapshot stability before admitting any content identities.
        if (beforeSnapshot is not null)
        {
            EnsureCompleteAuthoritativeSnapshot(beforeSnapshot, "Semantic refresh inputs changed outside safe snapshot constraints.");
        }

        EnsureCompleteAuthoritativeSnapshot(
            currentSnapshot,
            "Semantic refresh inputs changed outside safe snapshot constraints.");

        var needsRecovery = beforeSnapshot?.SourcePaths.SetEquals(currentSnapshot.SourcePaths) == false;

        // Confirm unchanged current inputs and queue differences across the union of both snapshots.
        var confirmed = new Dictionary<string, StableFileContent>(PathComparer);
        var paths = new HashSet<string>(inventory.RestoreInputs.Keys, PathComparer);
        if (beforeSnapshot is not null)
        {
            paths.UnionWith(beforeSnapshot.Contents.Keys);
            paths.UnionWith(currentSnapshot.Contents.Keys);
        }

        foreach (var path in paths)
        {
            var previous = beforeSnapshot?.Contents.GetValueOrDefault(path);
            var current = currentSnapshot.Contents.GetValueOrDefault(path)
                ?? new StableFileContent(false, true, null, "missing");

            // Newly discovered restore paths have an evaluated identity even on first bind.
            if (inventory.RestoreInputs.TryGetValue(path, out var owners))
            {
                if (owners.Any(owner => owner.ByteIdentity != (current.Exists ? current.ByteIdentity : null)))
                {
                    needsRecovery = true;
                    continue;
                }

                previous ??= current;
            }

            var before = previous ?? new StableFileContent(false, true, null, "missing");
            if (!before.IsStable || !current.IsStable)
            {
                throw new InvalidDataException(
                    "Semantic refresh input stability could not be established.");
            }

            // A path first discovered during evaluation may have an earlier text-based snapshot.
            var sameIdentity = inventory.UsesByteIdentity(path)
                ? string.Equals(current.ByteIdentity, before.ByteIdentity, StringComparison.Ordinal)
                : string.Equals(current.Identity, before.Identity, StringComparison.Ordinal);
            if (sameIdentity)
            {
                if (currentSnapshot.CurrentPaths.Contains(path))
                {
                    confirmed[path] = current;
                }

                continue;
            }

            var changeKind = current.Exists
                ? before.Exists
                    ? SemanticFileChangeKind.Changed
                    : SemanticFileChangeKind.Created
                : SemanticFileChangeKind.Deleted;
            changed(path, changeKind);
        }

        // Coalesce unstable restore inputs and membership changes into one recovery request.
        if (needsRecovery)
        {
            recover();
        }

        return confirmed;
    }

    /// <summary>Queues a deterministic watcher recovery signal for focused verification.</summary>
    internal void ObserveFileSystemWatcherError(SessionId sessionId)
    {
        var binding = GetBinding(sessionId, required: false);
        if (binding is not null)
        {
            QueueRecovery(binding, restartWatcher: true);
        }
    }

    /// <summary>Gets the active host-write registration count for focused verification.</summary>
    internal int GetActiveHostMutationCount(SessionId sessionId)
    {
        var binding = GetBinding(sessionId, required: false);
        if (binding is null)
        {
            return 0;
        }

        lock (binding.Gate)
        {
            return binding.ActiveHostMutations.Count + binding.CompletingHostMutations.Count;
        }
    }

    private async Task<SemanticBindingBeginResult> BeginBindingCoreAsync(
        SemanticLoadRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var repositoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.RepositoryPath));
        if (!Directory.Exists(repositoryPath))
        {
            throw new InvalidOperationException("The semantic repository binding no longer exists.");
        }

        var normalizedRequest = request with
        {
            RepositoryPath = repositoryPath,
            SolutionPath = Path.GetFullPath(request.SolutionPath),
        };
        WorkspaceBinding binding;
        var reusedWorkspaceBinding = false;
        var bindingsToDispose = new HashSet<WorkspaceBinding>();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_workspaceBindings.TryGetValue(request.WorkspaceId, out var existing)
                && AreEquivalentBindings(existing.Request, normalizedRequest)
                && (!_bindings.TryGetValue(request.SessionId, out var sessionBinding)
                    || !ReferenceEquals(sessionBinding, existing)))
            {
                binding = existing;
                reusedWorkspaceBinding = true;
                DetachSessionBindingLocked(request.SessionId, bindingsToDispose);
                _bindings[request.SessionId] = binding;
                binding.SessionIds.Add(request.SessionId);
            }
            else
            {
                _backend.EnsureWorkspace(request.WorkspaceId);
                binding = new WorkspaceBinding(
                    normalizedRequest,
                    Interlocked.Increment(ref _nextBindingGeneration),
                    _watchFileSystem,
                    _fileObserver)
                {
                    IsLoading = true,
                    InitialPublicationPending = true,
                };
                if (_workspaceBindings.Remove(request.WorkspaceId, out var replacedWorkspace))
                {
                    MarkBindingObsolete(replacedWorkspace);
                    foreach (var alias in replacedWorkspace.SessionIds)
                    {
                        _bindings[alias] = binding;
                        binding.SessionIds.Add(alias);
                    }

                    replacedWorkspace.SessionIds.Clear();
                    bindingsToDispose.Add(replacedWorkspace);
                }

                if (_bindings.TryGetValue(request.SessionId, out var replacedSession)
                    && !ReferenceEquals(replacedSession, binding))
                {
                    DetachSessionBindingLocked(request.SessionId, bindingsToDispose);
                }

                _bindings[request.SessionId] = binding;
                binding.SessionIds.Add(request.SessionId);
                _workspaceBindings[request.WorkspaceId] = binding;
            }
        }

        if (!reusedWorkspaceBinding)
        {
            try
            {
                // Initial load reconciliation compares this snapshot with the loaded workspace. Starting
                // native monitoring first would expose its bounded buffer to design-time build output.
                using var snapshotProgress = _startupProgress?.Begin(request.SessionId, SemanticStartupPhase.CaptureSnapshots, cancellationToken);
                var initialSnapshot = await CaptureAuthoritativeInputSnapshotAsync(
                    binding,
                    _backend.GetRefreshInventory(binding.Request.WorkspaceId),
                    additionalPaths: [],
                    binaryAdditionalPaths: [],
                    includePotentialBinaryInputs: true,
                    cancellationToken);
                EnsureCompleteAuthoritativeSnapshot(
                    initialSnapshot,
                    "Initial semantic inputs could not be captured as stable, accessible files.");
                lock (binding.Gate)
                {
                    ThrowIfObsolete(binding);
                    binding.InitialInputSnapshot = initialSnapshot;
                }

                snapshotProgress?.Complete();
            }
            catch (Exception exception)
            {
                var stopWatching = false;
                lock (binding.Gate)
                {
                    if (!binding.IsObsolete)
                    {
                        stopWatching = true;
                        binding.InitialLoadCompletion.TrySetException(
                            new InvalidOperationException(
                                "Semantic repository monitoring could not start.",
                                exception));
                    }
                }

                if (stopWatching)
                {
                    binding.StopWatching();
                }

                await DisposeBindingsAsync(bindingsToDispose);
                throw;
            }
        }

        await DisposeBindingsAsync(bindingsToDispose);
        return new SemanticBindingBeginResult(binding.Generation, reusedWorkspaceBinding);
    }

    private static bool AreEquivalentBindings(
        SemanticLoadRequest current,
        SemanticLoadRequest replacement)
    {
        return PathComparer.Equals(current.RepositoryPath, replacement.RepositoryPath)
            && PathComparer.Equals(current.SolutionPath, replacement.SolutionPath)
            && current.TrustLevel == replacement.TrustLevel
            && (current.ProhibitedPaths ?? []).SequenceEqual(
                replacement.ProhibitedPaths ?? [],
                StringComparer.OrdinalIgnoreCase);
    }

    private void DetachSessionBindingLocked(
        SessionId sessionId,
        HashSet<WorkspaceBinding> bindingsToDispose)
    {
        if (!_bindings.Remove(sessionId, out var previous))
        {
            return;
        }

        previous.SessionIds.Remove(sessionId);
        if (previous.SessionIds.Count == 0)
        {
            if (_workspaceBindings.TryGetValue(previous.Request.WorkspaceId, out var current)
                && ReferenceEquals(current, previous))
            {
                _workspaceBindings.Remove(previous.Request.WorkspaceId);
            }

            MarkBindingObsolete(previous, releaseWorkspace: true);
            bindingsToDispose.Add(previous);
        }
    }

    private async Task DisposeBindingsAsync(IEnumerable<WorkspaceBinding> bindings)
    {
        foreach (var binding in bindings)
        {
            await DisposeBindingAsync(binding);
        }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static void ThrowIfObsolete(WorkspaceBinding binding)
    {
        if (binding.IsObsolete)
        {
            throw new InvalidOperationException("The semantic repository binding is no longer active.");
        }
    }

    private static SemanticRefreshResult CreateCleanResult(
        WorkspaceId workspaceId,
        SemanticRefreshReason reason,
        SemanticConfidenceLevel confidence,
        long dirtyVersion,
        long appliedVersion)
    {
        return new SemanticRefreshResult(
            default,
            workspaceId,
            reason,
            SemanticRefreshMode.Incremental,
            0,
            dirtyVersion,
            appliedVersion,
            confidence,
            TimeSpan.Zero,
            WasRefreshed: false);
    }

    private WorkspaceBinding? GetBinding(SessionId sessionId, bool required)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_gate)
        {
            if (_bindings.TryGetValue(sessionId, out var binding))
            {
                return binding;
            }
        }

        if (required)
        {
            throw new InvalidOperationException("No repository solution is bound for semantic refresh.");
        }

        return null;
    }

    private async Task PublishWorkspaceConfidenceAsync(
        SemanticLoadRequest request,
        SemanticConfidenceLevel confidence,
        CancellationToken cancellationToken)
    {
        WorkspaceBinding? binding;
        lock (_gate)
        {
            _workspaceBindings.TryGetValue(request.WorkspaceId, out binding);
        }

        if (binding is null)
        {
            return;
        }

        lock (binding.Gate)
        {
            if (binding.IsObsolete || !AreEquivalentBindings(binding.Request, request))
            {
                return;
            }
        }

        using var publicationLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, binding.LifetimeCancellation.Token);
        foreach (var sessionId in GetBindingSessionIds(binding))
        {
            lock (_gate)
            {
                if (!_bindings.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, binding))
                {
                    continue;
                }
            }

            publicationLifetime.Token.ThrowIfCancellationRequested();
            await _events.PublishAsync(new SemanticConfidenceChanged(sessionId, _timeProvider.GetUtcNow(), confidence.ToString()), publicationLifetime.Token);
        }
    }

    private SessionId[] GetBindingSessionIds(WorkspaceBinding binding)
    {
        lock (_gate)
        {
            return [.. binding.SessionIds];
        }
    }

    private void MarkBindingObsolete(WorkspaceBinding binding, bool retainCurrentPreparation = false, bool releaseWorkspace = false)
    {
        lock (binding.Gate)
        {
            if (binding.IsObsolete)
            {
                return;
            }

            binding.IsObsolete = true;

            // Called under the binding-map gate: capture/fence this owner before a replacement can be installed.
            binding.PreparationRetirement = releaseWorkspace
                ? _backend.ReleaseWorkspaceAsync(binding.Request.WorkspaceId)
                : _backend.RetirePreparationAsync(binding.Request.WorkspaceId, retainCurrentPreparation, CancellationToken.None);
            if (binding.IsLoading)
            {
                binding.InitialLoadCompletion.TrySetException(
                    new InvalidOperationException(
                        "The semantic repository binding is no longer active."));
            }
        }
    }

    private void QueueChange(WorkspaceBinding binding, SemanticFileChange change)
    {
        if (IsStopping(binding))
        {
            return;
        }

        var fullPath = NormalizePath(binding, change.Path);
        if (fullPath is null)
        {
            return;
        }

        var directoryExists = Directory.Exists(fullPath);
        if (change.Kind == SemanticFileChangeKind.Changed && directoryExists)
        {
            return;
        }

        if (!IsPotentiallyRelevant(binding, fullPath, change.Kind))
        {
            return;
        }

        lock (binding.Gate)
        {
            if (binding.IsObsolete || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            binding.DirtyVersion++;
            if (change.Source != SemanticRefreshReason.Recovery
                && SemanticRefreshPathPolicy.RequiresWatcherRestart(change.Kind, directoryExists, binding.WatchesDirectory(fullPath)))
            {
                binding.WatcherRestartRequired = true;
            }

            var observedAt = _timeProvider.GetUtcNow();
            binding.BurstStartedAt ??= observedAt;
            binding.LastObservedAt = observedAt;
            if (binding.PendingChanges.Count >= _resourceLimits.MaximumPendingPaths
                && !binding.PendingChanges.ContainsKey(fullPath))
            {
                binding.PendingChanges.Clear();
                binding.RecoveryRequired = true;
            }
            else
            {
                binding.PendingChanges[fullPath] = MergeChange(
                    binding.PendingChanges.GetValueOrDefault(fullPath),
                    change with { Path = fullPath });
            }

            if (!binding.IsLoading)
            {
                _ = EnsureWorkerLockedAsync(binding);
            }
        }
    }

    private void QueueRecovery(WorkspaceBinding binding, bool restartWatcher = false)
    {
        SemanticRefreshMetrics.RecoveryRequested.Add(1);
        lock (binding.Gate)
        {
            if (binding.IsObsolete || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            binding.DirtyVersion++;
            binding.RecoveryRequired = true;
            binding.WatcherRestartRequired |= restartWatcher;
            var observedAt = _timeProvider.GetUtcNow();
            binding.BurstStartedAt ??= observedAt;
            binding.LastObservedAt = observedAt;
            if (!binding.IsLoading)
            {
                _ = EnsureWorkerLockedAsync(binding);
            }
        }
    }

    private static SemanticFileChange MergeChange(
        SemanticFileChange? current,
        SemanticFileChange replacement)
    {
        if (current is null)
        {
            return replacement;
        }

        var source = current.Source == SemanticRefreshReason.ExternalChange
            || replacement.Source == SemanticRefreshReason.ExternalChange
            ? SemanticRefreshReason.ExternalChange
            : replacement.Source;
        var kind = current.Kind == SemanticFileChangeKind.Uncertain
            || replacement.Kind == SemanticFileChangeKind.Uncertain
            ? SemanticFileChangeKind.Uncertain
            : replacement.Kind;
        return replacement with { Kind = kind, Source = source };
    }

    private bool IsPotentiallyRelevant(
        WorkspaceBinding binding,
        string path,
        SemanticFileChangeKind kind)
    {
        if (SemanticRefreshPathPolicy.IsIgnoredGeneratedDocument(binding.Request.RepositoryPath, path))
        {
            return false;
        }

        if (kind == SemanticFileChangeKind.Uncertain && PathComparer.Equals(path, binding.Request.RepositoryPath))
        {
            return true;
        }

        lock (binding.Gate)
        {
            if (binding.IsObsolete || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (binding.IsLoading)
            {
                // During handoff, preserve exact restore notifications and topology changes above them.
                var discovered = binding.WatchedInventory;
                return SemanticRefreshPathPolicy.ShouldBufferDuringLoad(binding.Request.RepositoryPath, path, discovered)
                    || (discovered is not null && kind != SemanticFileChangeKind.Changed && binding.HasCompilerDescendants(path, discovered));
            }
        }

        SemanticRefreshInventory inventory;
        try
        {
            inventory = _backend.GetRefreshInventory(binding.Request.WorkspaceId);
        }
        catch (ObjectDisposedException) when (IsStopping(binding))
        {
            // FileSystemWatcher can deliver a callback that was already queued when shutdown
            // disabled and disposed the watcher. Suppress disposal only after this binding or
            // the coordinator has actually entered shutdown.
            return false;
        }

        return SemanticRefreshPathPolicy.Classify(binding.Request.RepositoryPath, path, inventory) != SemanticInputKind.None
            || (kind is SemanticFileChangeKind.Created or SemanticFileChangeKind.Deleted or SemanticFileChangeKind.Renamed or SemanticFileChangeKind.Uncertain
                && binding.HasCompilerDescendants(path, inventory))
            || (!SemanticRefreshPathPolicy.IsIgnoredPath(binding.Request.RepositoryPath, path)
                && (Directory.Exists(path) || binding.WatchesDirectory(path)));
    }

    private bool IsStopping(WorkspaceBinding binding)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        lock (binding.Gate)
        {
            return binding.IsObsolete;
        }
    }

    private Task EnsureWorkerLockedAsync(WorkspaceBinding binding)
    {
        binding.Worker ??= Task.Run(
            () => ProcessBindingAsync(binding),
            CancellationToken.None);
        return binding.Worker;
    }

    private async Task ProcessBindingAsync(WorkspaceBinding binding)
    {
        var lastFailedTarget = 0L;
        var sequence = new RefreshSequence();
        try
        {
            while (true)
            {
                var delay = GetSettleDelay(binding);
                if (delay is null)
                {
                    if (!await TryPublishConvergedCompletionAsync(
                        binding,
                        sequence,
                        binding.LifetimeCancellation.Token))
                    {
                        continue;
                    }

                    lock (binding.Gate)
                    {
                        if (!binding.HasWork)
                        {
                            return;
                        }
                    }

                    sequence = new RefreshSequence();
                    continue;
                }

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay.Value, _timeProvider, binding.LifetimeCancellation.Token);
                    continue;
                }

                RefreshBatch batch;
                lock (binding.Gate)
                {
                    ThrowIfObsolete(binding);
                    batch = binding.CaptureBatch();
                }

                try
                {
                    await RefreshBatchAsync(
                        binding,
                        batch,
                        sequence,
                        binding.LifetimeCancellation.Token);
                }
                catch (OperationCanceledException) when (binding.LifetimeCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    lastFailedTarget = batch.TargetDirtyVersion;
                    RestoreFailedBatch(binding, batch);
                    throw new InvalidOperationException(
                        "Semantic refresh could not establish current state.",
                        exception);
                }
            }
        }
        catch (OperationCanceledException) when (binding.LifetimeCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (sequence.HasStarted)
            {
                await PublishRefreshFailureAsync(binding, sequence, exception, CancellationToken.None);
            }

            throw;
        }
        finally
        {
            lock (binding.Gate)
            {
                binding.Worker = null;
                if (!binding.IsObsolete
                    && binding.HasWork
                    && binding.DirtyVersion > lastFailedTarget)
                {
                    _ = EnsureWorkerLockedAsync(binding);
                }
            }
        }
    }

    private TimeSpan? GetSettleDelay(WorkspaceBinding binding)
    {
        lock (binding.Gate)
        {
            if (binding.IsObsolete || !binding.HasWork)
            {
                return null;
            }

            if (binding.HostMutationInProgress)
            {
                return _settleInterval;
            }

            if (binding.ForceRequestedVersion > binding.ForceAppliedVersion)
            {
                return TimeSpan.Zero;
            }

            var now = _timeProvider.GetUtcNow();
            var settleDeadline = binding.LastObservedAt + _settleInterval;
            var burstDeadline = (binding.BurstStartedAt ?? now) + _maximumBurstWindow;
            var deadline = settleDeadline <= burstDeadline ? settleDeadline : burstDeadline;
            return deadline <= now ? TimeSpan.Zero : deadline - now;
        }
    }

    private async Task PublishRefreshActivityAsync(
        WorkspaceBinding binding,
        RefreshSequence sequence,
        CancellationToken cancellationToken)
    {
        if (sequence.PublishedMode == sequence.Mode)
        {
            return;
        }

        var isStart = !sequence.HasStarted;
        sequence.MarkActivityPublished(_timeProvider.GetTimestamp());
        foreach (var sessionId in GetBindingSessionIds(binding))
        {
            var occurredAt = _timeProvider.GetUtcNow();
            DomainEvent activity = isStart
                ? new SemanticRefreshStarted(
                    sessionId,
                    occurredAt,
                    sequence.RefreshId,
                    binding.Request.WorkspaceId,
                    sequence.Reason,
                    sequence.Mode,
                    sequence.ChangedPaths.Count,
                    sequence.DirtyVersion)
                {
                    TriggerPaths = CaptureTriggerPaths(binding, sequence),
                }
                : new SemanticRefreshModeChanged(
                    sessionId,
                    occurredAt,
                    sequence.RefreshId,
                    binding.Request.WorkspaceId,
                    sequence.Reason,
                    sequence.Mode,
                    sequence.ChangedPaths.Count);
            await PublishSafelyAsync(activity, cancellationToken);
        }
    }

    private async Task<bool> TryPublishConvergedCompletionAsync(
        WorkspaceBinding binding,
        RefreshSequence sequence,
        CancellationToken cancellationToken)
    {
        if (!sequence.HasStarted)
        {
            return true;
        }

        SemanticRefreshResult result;
        lock (binding.Gate)
        {
            ThrowIfObsolete(binding);
            if (binding.HasWork)
            {
                return false;
            }

            var duration = _timeProvider.GetElapsedTime(sequence.StartedTimestamp);
            result = new SemanticRefreshResult(
                sequence.RefreshId,
                binding.Request.WorkspaceId,
                sequence.Reason,
                sequence.Mode,
                sequence.ChangedPaths.Count,
                binding.DirtyVersion,
                binding.AppliedVersion,
                sequence.Confidence,
                duration,
                WasRefreshed: true);
            binding.LastResult = result;
        }

        foreach (var sessionId in GetBindingSessionIds(binding))
        {
            await PublishSafelyAsync(
                new SemanticRefreshCompleted(
                    sessionId,
                    _timeProvider.GetUtcNow(),
                    result.RefreshId,
                    result.WorkspaceId,
                    result.Reason,
                    result.Mode,
                    result.ChangedFileCount,
                    result.DirtyVersion,
                    result.AppliedVersion,
                    result.Confidence,
                    ToElapsedMilliseconds(result.Duration))
                {
                    TriggerPaths = CaptureTriggerPaths(binding, sequence),
                },
                cancellationToken);
        }

        return true;
    }

    private async Task RefreshBatchAsync(
        WorkspaceBinding binding,
        RefreshBatch batch,
        RefreshSequence sequence,
        CancellationToken cancellationToken)
    {
        var prepared = await PrepareBatchAsync(binding, batch, cancellationToken);
        if (prepared.HasUnstableSnapshot)
        {
            var unstableReason = batch.RecoveryRequired || batch.Changes.Any(change => change.Source == SemanticRefreshReason.Recovery)
                ? SemanticRefreshReason.Recovery
                : prepared.Changes.Any(change => change.Source == SemanticRefreshReason.ExternalChange)
                    ? SemanticRefreshReason.ExternalChange
                    : SemanticRefreshReason.HostMutation;
            sequence.RecordAttempt(
                unstableReason,
                SemanticRefreshMode.Full,
                prepared.Changes,
                batch.TargetDirtyVersion);
            await PublishRefreshActivityAsync(binding, sequence, cancellationToken);
            throw new InvalidDataException(
                "Semantic refresh preparation observed an unstable filesystem snapshot.");
        }

        if (!prepared.ForceFull && prepared.Changes.Count == 0)
        {
            if (batch.RestartWatcher)
            {
                binding.RestartWatching(change => QueueChange(binding, change), () => QueueRecovery(binding, restartWatcher: true));
            }

            lock (binding.Gate)
            {
                ThrowIfObsolete(binding);
                binding.AppliedVersion = Math.Max(binding.AppliedVersion, batch.TargetDirtyVersion);
                var cleanReason = batch.RecoveryRequired || batch.Changes.Any(change => change.Source == SemanticRefreshReason.Recovery)
                    ? SemanticRefreshReason.Recovery
                    : batch.Changes.Any(change => change.Source == SemanticRefreshReason.ExternalChange)
                        ? SemanticRefreshReason.ExternalChange
                        : SemanticRefreshReason.HostMutation;
                if (!sequence.HasStarted)
                {
                    binding.LastResult = CreateCleanResult(
                        binding.Request.WorkspaceId,
                        cleanReason,
                        _backend.GetConfidence(binding.Request.WorkspaceId),
                        binding.DirtyVersion,
                        binding.AppliedVersion);
                }
            }

            sequence.RecordNoOp(batch);

            RecordCycle(SemanticRefreshMode.Incremental, "noop", TimeSpan.Zero);
            return;
        }

        // Select project-membership refresh where possible, otherwise incremental replacement or full reload.
        var projectRefresh = !prepared.ForceFull && prepared.Changes.Any(change => change.IsSourceAddition)
            && prepared.Changes.All(change => !change.RequiresFullRefresh || change.IsSourceAddition);
        var sourceRefresh = projectRefresh ? prepared.Changes.Select(change => change.ToDocument()).ToArray() : null;
        var mode = prepared.ForceFull || (!projectRefresh && prepared.Changes.Any(change => change.RequiresFullRefresh))
            ? SemanticRefreshMode.Full
            : SemanticRefreshMode.Incremental;
        var manualForce = batch.TargetForceVersion > binding.ForceAppliedVersion;
        var reason = batch.RecoveryRequired || batch.Changes.Any(change => change.Source == SemanticRefreshReason.Recovery)
            ? SemanticRefreshReason.Recovery
            : manualForce
                ? SemanticRefreshReason.Manual
                : prepared.Changes.Any(change => change.Source == SemanticRefreshReason.ExternalChange)
                    ? SemanticRefreshReason.ExternalChange
                    : SemanticRefreshReason.HostMutation;
        sequence.RecordAttempt(reason, mode, prepared.Changes, batch.TargetDirtyVersion);
        var startedAt = _timeProvider.GetTimestamp();

        AuthoritativeInputSnapshot? preRefreshInputs = null;
        async Task<SemanticLoadResult> PublishAsync(CancellationToken publicationToken)
        {
            // Waiting for an active run is queued work, not compiler refresh time.
            startedAt = _timeProvider.GetTimestamp();
            await PublishRefreshActivityAsync(binding, sequence, publicationToken);
            if (batch.RestartWatcher)
            {
                binding.RestartWatching(
                    change => QueueChange(binding, change),
                    () => QueueRecovery(binding, restartWatcher: true));
            }

            if (projectRefresh)
            {
                var result = await _backend.TryRefreshProjectsAsync(
                    binding.Request.WorkspaceId,
                    prepared.Changes.Select(change => change.ToDocument()).ToArray(),
                    publicationToken);
                if (result is not null)
                {
                    return result;
                }

                projectRefresh = false;
                mode = SemanticRefreshMode.Full;
                sequence.RecordAttempt(reason, mode, prepared.Changes, batch.TargetDirtyVersion);
                await PublishRefreshActivityAsync(binding, sequence, publicationToken);
            }

            if (mode == SemanticRefreshMode.Full)
            {
                // An active run can change inputs while publication is waiting for admission.
                preRefreshInputs = await CaptureAuthoritativeInputSnapshotAsync(
                    binding,
                    _backend.GetRefreshInventory(binding.Request.WorkspaceId),
                    additionalPaths: [],
                    binaryAdditionalPaths: [],
                    includePotentialBinaryInputs: false,
                    publicationToken);
                EnsureCompleteAuthoritativeSnapshot(
                    preRefreshInputs,
                    "Semantic refresh inputs could not be captured as stable, accessible files.");
                return await _backend.RefreshFullAsync(
                    binding.Request.WorkspaceId,
                    sourceRefresh,
                    publicationToken);
            }

            var documents = prepared.Changes.Select(change => change.ToDocument()).ToArray();
            return await _backend.RefreshIncrementalAsync(
                binding.Request.WorkspaceId,
                documents,
                publicationToken);
        }

        // Publish through the workspace gate before verifying which captured inputs remain current.
        var loadResult = _publicationGate is null
            ? await PublishAsync(cancellationToken)
            : await _publicationGate.PublishAsync(
                binding.Request.SessionId,
                binding.Request.WorkspaceId,
                PublishAsync,
                cancellationToken);
        IReadOnlyList<SemanticDocumentRefresh> refreshedDocuments = [];
        SemanticRefreshInventory? refreshedInventory = null;
        IReadOnlyDictionary<string, StableFileContent> confirmedCurrentInputs =
            new Dictionary<string, StableFileContent>(PathComparer);
        IReadOnlyDictionary<string, StableFileContent> confirmedPreparedInputs =
            new Dictionary<string, StableFileContent>(PathComparer);
        if (mode == SemanticRefreshMode.Full)
        {
            refreshedDocuments = (await _backend.GetLoadedDocumentsAsync(
                binding.Request.WorkspaceId,
                cancellationToken)).Where(document => !SemanticRefreshPathPolicy.IsIgnoredGeneratedDocument(binding.Request.RepositoryPath, document.Path)).ToArray();
            refreshedInventory = _backend.GetRefreshInventory(binding.Request.WorkspaceId);
            var capturedInputs = preRefreshInputs
                ?? throw new InvalidOperationException(
                    "A full refresh started without an input snapshot.");
            confirmedCurrentInputs = await ReconcileFullRefreshSnapshotAsync(
                binding,
                refreshedDocuments,
                refreshedInventory,
                capturedInputs,
                cancellationToken);
            confirmedPreparedInputs = await ConfirmPreparedInputIdentitiesAsync(
                binding,
                prepared.Changes,
                refreshedDocuments,
                refreshedInventory,
                confirmedCurrentInputs,
                cancellationToken);
        }

        if (projectRefresh)
        {
            confirmedPreparedInputs = await ConfirmPreparedInputIdentitiesAsync(
                binding,
                prepared.Changes,
                [],
                _backend.GetRefreshInventory(binding.Request.WorkspaceId),
                confirmedCurrentInputs,
                cancellationToken);
        }

        if (mode == SemanticRefreshMode.Full || projectRefresh)
        {
            var verifiedInputs = confirmedCurrentInputs.Concat(confirmedPreparedInputs)
                .GroupBy(pair => pair.Key, PathComparer)
                .ToDictionary(group => group.Key, group => group.Last().Value.Exists ? group.Last().Value.ByteIdentity : null, PathComparer);

            cancellationToken.ThrowIfCancellationRequested();

            Action? continueEdit;
            lock (binding.Gate)
            {
                ThrowIfObsolete(binding);

                // Capture generation-bound authority atomically with respect to binding retirement.
                // Recovery owns the next full graph when restore or source inputs changed during this load.
                continueEdit = binding.RecoveryRequired ? null
                    : _backend.CaptureEditAfterGraphRefreshContinuation(binding.Request.WorkspaceId, verifiedInputs);
            }

            // The owned worker leaves refresh versions unsettled until replacement installation completes.
            // Scope enumeration and analysis startup must not run under the coordinator gate.
            continueEdit?.Invoke();
        }

        // Commit verified identities and settled versions only after graph-refresh continuation completes.
        var duration = _timeProvider.GetElapsedTime(startedAt);
        lock (binding.Gate)
        {
            ThrowIfObsolete(binding);
            if (mode == SemanticRefreshMode.Full)
            {
                _ = refreshedInventory
                    ?? throw new InvalidOperationException(
                        "A full refresh completed without a refreshed inventory.");
                binding.WatchedInventory = refreshedInventory;
                ReplaceAppliedIdentitiesAfterFullRefresh(
                    binding,
                    refreshedDocuments,
                    confirmedCurrentInputs,
                    confirmedPreparedInputs);
            }
            else
            {
                foreach (var change in prepared.Changes.Where(change => change.Content.IsStable))
                {
                    binding.AppliedIdentities[change.Path] = change.Content.Identity;
                }
            }

            RememberAppliedHostEchoIdentities(binding, prepared.Changes);
            foreach (var change in prepared.Changes)
            {
                binding.HostIdentities.Remove(change.Path);
                binding.HostMismatchPaths.Remove(change.Path);
            }

            binding.AppliedVersion = Math.Max(binding.AppliedVersion, batch.TargetDirtyVersion);
            if (prepared.ForceFull)
            {
                binding.ForceAppliedVersion = Math.Max(
                    binding.ForceAppliedVersion,
                    batch.TargetForceVersion);
            }
        }

        if (mode == SemanticRefreshMode.Full)
        {
            try
            {
                binding.RestartWatching(
                    change => QueueChange(binding, change),
                    () => QueueRecovery(binding, restartWatcher: true));
            }
            catch
            {
                QueueRecovery(binding, restartWatcher: true);
                throw;
            }
        }

        sequence.RecordSuccess(loadResult.Confidence);
        RecordCycle(mode, "success", duration);
        lock (binding.Gate)
        {
            if (binding.DirtyVersion > batch.TargetDirtyVersion)
            {
                SemanticRefreshMetrics.DirtyFollowUps.Add(1);
            }
        }
    }

    private async Task<PreparedBatch> PrepareBatchAsync(
        WorkspaceBinding binding,
        RefreshBatch batch,
        CancellationToken cancellationToken)
    {
        var inventory = _backend.GetRefreshInventory(binding.Request.WorkspaceId);
        var prepared = new List<PreparedChange>();
        var hasUnstableSnapshot = false;
        foreach (var change in batch.Changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var classification = Classify(
                change,
                inventory,
                binding,
                cancellationToken);
            if (classification == SemanticChangeClassification.Irrelevant)
            {
                continue;
            }

            var readAsBinary = inventory.UsesByteIdentity(change.Path);
            var content = await ReadStableFileAsync(
                binding,
                change.Path,
                cancellationToken,
                readAsBinary,
                retainText: !inventory.RestoreInputs.ContainsKey(change.Path));
            if (!content.IsStable)
            {
                hasUnstableSnapshot = true;
                prepared.Add(new PreparedChange(
                    change.Path,
                    change.Source,
                    RequiresFullRefresh: true,
                    content));
                continue;
            }

            lock (binding.Gate)
            {
                if (binding.AppliedIdentities.TryGetValue(change.Path, out var appliedIdentity)
                    && string.Equals(appliedIdentity, content.Identity, StringComparison.Ordinal))
                {
                    binding.HostIdentities.Remove(change.Path);
                    binding.HostMismatchPaths.Remove(change.Path);
                    continue;
                }

                if (TryMatchRecentHostEchoIdentity(
                    binding,
                    change.Path,
                    content.Identity,
                    _timeProvider.GetUtcNow()))
                {
                    binding.AppliedIdentities[change.Path] = content.Identity;
                    binding.HostIdentities.Remove(change.Path);
                    binding.HostMismatchPaths.Remove(change.Path);
                    continue;
                }

                var source = !binding.HostMismatchPaths.Contains(change.Path)
                    && binding.HostIdentities.TryGetValue(change.Path, out var hostIdentities)
                    && hostIdentities.Contains(content.Identity)
                    ? SemanticRefreshReason.HostMutation
                    : change.Source;
                var requiresFullRefresh = classification != SemanticChangeClassification.Incremental
                    || content.Text is null;
                prepared.Add(new PreparedChange(
                    change.Path,
                    source,
                    requiresFullRefresh,
                    content,
                    classification == SemanticChangeClassification.SourceAddition && content.Text is not null));
            }
        }

        return new PreparedBatch(
            prepared,
            batch.TargetForceVersion > binding.ForceAppliedVersion || batch.RecoveryRequired,
            hasUnstableSnapshot);
    }

    private void RememberAppliedHostEchoIdentities(
        WorkspaceBinding binding,
        IReadOnlyList<PreparedChange> preparedChanges)
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var expired in binding.RecentHostEchoIdentities
            .Where(item => item.Value.ExpiresAt <= now)
            .Select(item => item.Key)
            .ToArray())
        {
            binding.RecentHostEchoIdentities.Remove(expired);
        }

        foreach (var change in preparedChanges.Where(
            change => change.Content.IsStable
                && change.Source == SemanticRefreshReason.HostMutation))
        {
            if (!binding.AppliedIdentities.TryGetValue(change.Path, out var appliedIdentity)
                || !string.Equals(
                    appliedIdentity,
                    change.Content.Identity,
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (!binding.RecentHostEchoIdentities.ContainsKey(change.Path)
                && binding.RecentHostEchoIdentities.Count >= _resourceLimits.MaximumRecentHostEchoIdentities)
            {
                var oldest = binding.RecentHostEchoIdentities.MinBy(
                    item => item.Value.ExpiresAt);
                binding.RecentHostEchoIdentities.Remove(oldest.Key);
            }

            binding.RecentHostEchoIdentities[change.Path] = new RecentHostEchoIdentity(
                change.Content.Identity,
                now + _recentHostEchoLifetime);
        }
    }

    private static bool TryMatchRecentHostEchoIdentity(
        WorkspaceBinding binding,
        string path,
        string identity,
        DateTimeOffset now)
    {
        if (!binding.RecentHostEchoIdentities.TryGetValue(path, out var recent))
        {
            return false;
        }

        if (recent.ExpiresAt <= now
            || !string.Equals(recent.Identity, identity, StringComparison.Ordinal))
        {
            binding.RecentHostEchoIdentities.Remove(path);
            return false;
        }

        return true;
    }

    private static void ReplaceAppliedIdentitiesAfterFullRefresh(
        WorkspaceBinding binding,
        IReadOnlyList<SemanticDocumentRefresh> refreshedDocuments,
        IReadOnlyDictionary<string, StableFileContent> confirmedCurrentInputs,
        IReadOnlyDictionary<string, StableFileContent> confirmedPreparedInputs)
    {
        binding.AppliedIdentities.Clear();

        foreach (var document in refreshedDocuments)
        {
            binding.AppliedIdentities[document.Path] = document.ContentIdentity;
        }

        foreach (var input in confirmedCurrentInputs)
        {
            binding.AppliedIdentities[input.Key] = input.Value.Identity;
        }

        foreach (var input in confirmedPreparedInputs)
        {
            binding.AppliedIdentities[input.Key] = input.Value.Identity;
        }
    }

    private async Task<IReadOnlyDictionary<string, StableFileContent>> ConfirmPreparedInputIdentitiesAsync(
        WorkspaceBinding binding,
        IReadOnlyList<PreparedChange> preparedChanges,
        IReadOnlyList<SemanticDocumentRefresh> refreshedDocuments,
        SemanticRefreshInventory refreshedInventory,
        IReadOnlyDictionary<string, StableFileContent> confirmedCurrentInputs,
        CancellationToken cancellationToken)
    {
        var loadedDocumentPaths = refreshedDocuments
            .Select(document => document.Path)
            .ToHashSet(PathComparer);
        var confirmed = new Dictionary<string, StableFileContent>(PathComparer);
        foreach (var change in preparedChanges.Where(change => change.Content.IsStable))
        {
            if (loadedDocumentPaths.Contains(change.Path)
                || confirmedCurrentInputs.ContainsKey(change.Path))
            {
                continue;
            }

            var readAsBinary = refreshedInventory.UsesByteIdentity(change.Path);
            var current = await ReadStableFileAsync(
                binding,
                change.Path,
                cancellationToken,
                readAsBinary);
            if (!current.IsStable || (current.Exists && current.Text is null && !readAsBinary))
            {
                throw new InvalidDataException(
                    "A prepared semantic input could not be verified after full refresh.");
            }

            if (string.Equals(current.Identity, change.Content.Identity, StringComparison.Ordinal))
            {
                confirmed[change.Path] = current;
                continue;
            }

            var kind = current.Exists
                ? change.Content.Exists
                    ? SemanticFileChangeKind.Changed
                    : SemanticFileChangeKind.Created
                : SemanticFileChangeKind.Deleted;
            QueueChange(
                binding,
                new SemanticFileChange(
                    binding.Request.SessionId,
                    change.Path,
                    kind));
        }

        return confirmed;
    }

    private async Task<IReadOnlyDictionary<string, StableFileContent>> ReconcileFullRefreshSnapshotAsync(
        WorkspaceBinding binding,
        IReadOnlyList<SemanticDocumentRefresh> refreshedDocuments,
        SemanticRefreshInventory refreshedInventory,
        AuthoritativeInputSnapshot preRefreshInputs,
        CancellationToken cancellationToken)
    {
        // Capture current document and control inputs after publication.
        var verifiedDocuments = await ReconcileBoundDocumentsAsync(binding, refreshedDocuments, cancellationToken);
        var postRefreshInputs = await CaptureAuthoritativeInputSnapshotAsync(
            binding,
            refreshedInventory,
            preRefreshInputs.Contents.Keys,
            preRefreshInputs.BinaryPaths,
            includePotentialBinaryInputs: false,
            cancellationToken);

        // Recheck newly discovered inputs against the exact bytes observed during evaluation.
        var verifiedInputs = ReconcileAuthoritativeInputSnapshots(
            binding,
            refreshedInventory,
            preRefreshInputs,
            postRefreshInputs);
        return verifiedInputs.Concat(verifiedDocuments)
            .GroupBy(pair => pair.Key, PathComparer)
            .ToDictionary(group => group.Key, group => group.Last().Value, PathComparer);
    }

    private IReadOnlyDictionary<string, StableFileContent> ReconcileAuthoritativeInputSnapshots(
        WorkspaceBinding binding,
        SemanticRefreshInventory inventory,
        AuthoritativeInputSnapshot? beforeSnapshot,
        AuthoritativeInputSnapshot currentSnapshot)
        => CompareAuthoritativeInputs(
            inventory,
            beforeSnapshot,
            currentSnapshot,
            (path, kind) => QueueChange(binding, new SemanticFileChange(binding.Request.SessionId, path, kind)),
            () => QueueRecovery(binding));

    private async Task SeedAuthoritativeInputIdentitiesAsync(
        WorkspaceBinding binding,
        CancellationToken cancellationToken)
    {
        // Compare the loaded graph with the initial observer snapshot when available.
        AuthoritativeInputSnapshot? initialSnapshot;
        lock (binding.Gate)
        {
            initialSnapshot = binding.InitialInputSnapshot;
        }

        var inventory = _backend.GetRefreshInventory(binding.Request.WorkspaceId);
        var currentSnapshot = await CaptureAuthoritativeInputSnapshotAsync(
            binding,
            inventory,
            initialSnapshot is null ? [] : initialSnapshot.Contents.Keys,
            initialSnapshot is null ? [] : initialSnapshot.BinaryPaths,
            includePotentialBinaryInputs: false,
            cancellationToken);
        var confirmed = ReconcileAuthoritativeInputSnapshots(binding, inventory, initialSnapshot, currentSnapshot);

        // Publish confirmed identities before opening user admission.
        lock (binding.Gate)
        {
            ThrowIfObsolete(binding);
            binding.InitialInputSnapshot = null;
            foreach (var input in confirmed)
            {
                binding.AppliedIdentities[input.Key] = input.Value.Identity;
            }
        }
    }

    private static IReadOnlyList<string> CaptureTriggerPaths(WorkspaceBinding binding, RefreshSequence sequence)
    {
        // Paths have already passed binding confinement and prohibited-path admission.
        // Retain names, never file contents or absolute machine paths, in the lifecycle.
        var paths = new List<string>();
        var characters = 0;
        foreach (var path in sequence.ChangedPaths.Order(PathComparer))
        {
            var relative = Path.GetRelativePath(binding.Request.RepositoryPath, path).Replace('\\', '/');
            if (paths.Count == 16 || characters + relative.Length > 4096)
            {
                break;
            }

            paths.Add(relative);
            characters += relative.Length;
        }

        return paths.ToArray();
    }

    private async Task<AuthoritativeInputSnapshot> CaptureAuthoritativeInputSnapshotAsync(
        WorkspaceBinding binding,
        SemanticRefreshInventory inventory,
        IEnumerable<string> additionalPaths,
        IEnumerable<string> binaryAdditionalPaths,
        bool includePotentialBinaryInputs,
        CancellationToken cancellationToken)
    {
        // Seed both inventory membership and byte comparisons for evaluated restore inputs.
        var paths = new HashSet<string>(inventory.RestoreInputs.Keys, PathComparer);
        var currentPaths = new HashSet<string>(paths, PathComparer);
        var binaryPaths = new HashSet<string>(inventory.RestoreInputs.Keys, PathComparer);
        var sourcePaths = new HashSet<string>(PathComparer);
        var isComplete = AddCurrentFullReloadInputs(
            binding,
            inventory.FullReloadInputs,
            paths,
            currentPaths,
            binaryPaths);
        AddCurrentRepositoryInputs(
            binding,
            paths,
            currentPaths,
            binaryPaths,
            sourcePaths,
            includePotentialBinaryInputs,
            cancellationToken);

        // Carry earlier paths through the reconciliation read to detect deletions.
        foreach (var path in additionalPaths)
        {
            var normalized = NormalizePath(binding, path);
            if (normalized is null)
            {
                isComplete = false;
                continue;
            }

            paths.Add(normalized);
        }

        foreach (var path in binaryAdditionalPaths)
        {
            var normalized = NormalizePath(binding, path);
            if (normalized is null)
            {
                isComplete = false;
                continue;
            }

            binaryPaths.Add(normalized);
        }

        // Capture admitted inputs with bounded concurrency, retaining identities rather than source text.
        var orderedPaths = paths.ToArray();
        var captured = await ReadStableFilesAsync(binding, orderedPaths, binaryPaths, cancellationToken);
        var contents = new Dictionary<string, StableFileContent>(PathComparer);
        for (var index = 0; index < orderedPaths.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            contents[orderedPaths[index]] = captured[index] with { Text = null };
        }

        return new AuthoritativeInputSnapshot(
            contents,
            currentPaths,
            binaryPaths,
            sourcePaths,
            isComplete);
    }

    private static bool AddCurrentFullReloadInputs(
        WorkspaceBinding binding,
        IEnumerable<string> inputs,
        HashSet<string> paths,
        HashSet<string> currentPaths,
        HashSet<string> binaryPaths)
    {
        var isComplete = true;
        foreach (var input in inputs)
        {
            var normalized = NormalizePath(binding, input);
            if (normalized is null)
            {
                isComplete = false;
                continue;
            }

            paths.Add(normalized);
            currentPaths.Add(normalized);
            binaryPaths.Add(normalized);
        }

        return isComplete;
    }

    private static void AddCurrentRepositoryInputs(
        WorkspaceBinding binding,
        HashSet<string> paths,
        HashSet<string> currentPaths,
        HashSet<string> binaryPaths,
        HashSet<string> sourcePaths,
        bool includePotentialBinaryInputs,
        CancellationToken cancellationToken)
    {
        var directories = new Stack<string>();
        directories.Push(binding.Request.RepositoryPath);
        while (directories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = directories.Pop();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(
                    directory,
                    "*",
                    SearchOption.TopDirectoryOnly))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (SemanticRefreshPathPolicy.IsIgnoredPath(binding.Request.RepositoryPath, entry)
                            || NormalizePath(binding, entry) is null)
                        {
                            continue;
                        }

                        directories.Push(entry);
                        continue;
                    }

                    if (SemanticRefreshPathPolicy.IsIgnoredPath(binding.Request.RepositoryPath, entry))
                    {
                        continue;
                    }

                    var isGraphControl = SemanticRefreshPathPolicy.IsGraphControlPath(entry);
                    var isSource = SemanticRefreshPathPolicy.Classify(binding.Request.RepositoryPath, entry) == SemanticInputKind.Source;
                    var isPotentialBinaryInput = includePotentialBinaryInputs
                        && IsPotentialBinaryInputPath(entry);
                    if (!isGraphControl && !isPotentialBinaryInput && !isSource)
                    {
                        continue;
                    }

                    var normalized = NormalizePath(binding, entry);
                    if (normalized is null)
                    {
                        continue;
                    }

                    if (isSource)
                    {
                        // Membership catches compile-item changes before monitoring starts without
                        // reading source contents; loaded document reconciliation owns text changes.
                        sourcePaths.Add(normalized);
                    }

                    if (isGraphControl || isPotentialBinaryInput)
                    {
                        paths.Add(normalized);
                    }

                    if (isGraphControl)
                    {
                        currentPaths.Add(normalized);
                    }

                    if (isPotentialBinaryInput)
                    {
                        binaryPaths.Add(normalized);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"Semantic input scan could not enumerate '{directory}': {exception.Message}", exception);
            }
        }

        var solutionPath = NormalizePath(binding, binding.Request.SolutionPath)
            ?? throw new InvalidDataException($"Selected solution '{binding.Request.SolutionPath}' is outside the supported semantic input paths.");

        paths.Add(solutionPath);
        currentPaths.Add(solutionPath);
    }

    private static void EnsureCompleteAuthoritativeSnapshot(
        AuthoritativeInputSnapshot snapshot,
        string message)
    {
        if (!snapshot.IsComplete)
        {
            throw new InvalidDataException(message);
        }

        foreach (var (path, content) in snapshot.Contents)
        {
            if (!content.IsStable)
            {
                throw new InvalidDataException($"Semantic input '{path}' could not be verified as stable and accessible.");
            }
        }
    }

    private static bool IsPotentialBinaryInputPath(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".netmodule", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".winmd", StringComparison.OrdinalIgnoreCase);
    }

    private static SemanticChangeClassification Classify(
        SemanticFileChange change,
        SemanticRefreshInventory inventory,
        WorkspaceBinding binding,
        CancellationToken cancellationToken)
    {
        var request = binding.Request;
        var repositoryPath = request.RepositoryPath;
        var path = change.Path;
        var input = SemanticRefreshPathPolicy.Classify(repositoryPath, path, inventory);

        // A watcher can still cover a directory that has been replaced by a file. Retire
        // the watcher as usual, but retain source-addition eligibility if no inputs were lost.
        var wasWatchedDirectory = binding.WatchesDirectory(path);
        if (input == SemanticInputKind.None || Directory.Exists(path)
            || (wasWatchedDirectory && (binding.HasCompilerDescendants(path, inventory) || !File.Exists(path))))
        {
            if (change.Kind == SemanticFileChangeKind.Uncertain && PathComparer.Equals(path, repositoryPath))
            {
                return SemanticChangeClassification.Full;
            }

            return binding.HasCompilerDescendants(path, inventory)
                || DirectoryContainsCompilerInputs(request, path, inventory, cancellationToken)
                ? SemanticChangeClassification.Full
                : SemanticChangeClassification.Irrelevant;
        }

        // Preparation decides whether a file is missing from the stable read. A
        // rename in progress can make a separate existence probe stale.
        if (input != SemanticInputKind.Source || change.Kind == SemanticFileChangeKind.Uncertain)
        {
            return SemanticChangeClassification.Full;
        }

        return inventory.SourceDocuments.Contains(path)
            ? SemanticChangeClassification.Incremental
            : SemanticChangeClassification.SourceAddition;
    }

    private static bool DirectoryContainsCompilerInputs(SemanticLoadRequest request, string directory, SemanticRefreshInventory inventory, CancellationToken cancellationToken)
    {
        var repositoryPath = request.RepositoryPath;
        if (!Directory.Exists(directory) || SemanticRefreshPathPolicy.IsIgnoredPath(repositoryPath, directory))
        {
            return false;
        }

        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (NormalizePath(request, entry) is null || SemanticRefreshPathPolicy.IsIgnoredPath(repositoryPath, entry))
                    {
                        continue;
                    }

                    if (Directory.Exists(entry))
                    {
                        pending.Push(entry);
                    }
                    else if (SemanticRefreshPathPolicy.Classify(repositoryPath, entry, inventory) != SemanticInputKind.None)
                    {
                        return true;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Authoritative refresh must resolve inaccessible directory membership.
                return true;
            }
        }

        return false;
    }

    private static string? NormalizePath(WorkspaceBinding binding, string path)
    {
        return NormalizePath(binding.Request, path);
    }

    private static string? NormalizePath(SemanticLoadRequest request, string path)
    {
        try
        {
            var fullPath = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(
                    path.Replace('/', Path.DirectorySeparatorChar),
                    request.RepositoryPath);
            var relativePath = Path.GetRelativePath(request.RepositoryPath, fullPath);
            if (relativePath.Equals("..", StringComparison.Ordinal)
                || relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || Path.IsPathRooted(relativePath)
                || RepositoryPathPolicy.IsProhibited(
                    relativePath.Replace('\\', '/'),
                    request.ProhibitedPaths ?? [],
                    request.RepositoryPath))
            {
                return null;
            }

            return SemanticPathSafety.HasReparseComponent(request.RepositoryPath, fullPath)
                ? null
                : fullPath;
        }
        catch (Exception exception) when (exception is ArgumentException
            or IOException
            or NotSupportedException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<StableFileContent> ReadStableFileAsync(
        WorkspaceBinding binding,
        string path,
        CancellationToken cancellationToken,
        bool readAsBinary = false,
        bool retainText = true)
    {
        if (!IsSafeForRead(binding, path))
        {
            return CreateUnsafeSnapshot(path);
        }

        if (_fileSnapshotReader is not null)
        {
            var snapshot = await _fileSnapshotReader.ReadAsync(
                path,
                readAsBinary,
                cancellationToken);
            if (!IsSafeForRead(binding, path))
            {
                return CreateUnsafeSnapshot(path);
            }

            return new StableFileContent(
                snapshot.Exists,
                snapshot.IsStable,
                snapshot.Text,
                snapshot.Identity)
            { ByteIdentity = snapshot.ByteIdentity };
        }

        for (var attempt = 0; attempt < _resourceLimits.MaximumStableFileReadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSafeForRead(binding, path))
            {
                return CreateUnsafeSnapshot(path);
            }

            if (!File.Exists(path))
            {
                return new StableFileContent(false, true, null, "missing");
            }

            var before = new FileInfo(path);
            before.Refresh();
            string? text = null;
            string? textIdentity = null;
            byte[] contentHash;
            try
            {
                if (!IsSafeForRead(binding, path))
                {
                    return CreateUnsafeSnapshot(path);
                }

                if (readAsBinary)
                {
                    await using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 81920,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    contentHash = await SHA256.HashDataAsync(stream, cancellationToken);
                }
                else
                {
                    // Roslyn compares decoded text, while mutation receipts identify exact bytes.
                    // Capture both from the same read so BOMs and encodings cannot break edit continuation.
                    await using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 81920,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    using var hash = SHA256.Create();
                    await using var hashingStream = new CryptoStream(stream, hash, CryptoStreamMode.Read);
                    using var reader = new StreamReader(hashingStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    if (retainText)
                    {
                        text = await reader.ReadToEndAsync(cancellationToken);
                    }
                    else
                    {
                        textIdentity = await SemanticTextIdentity.ComputeAsync(reader, cancellationToken);
                    }

                    contentHash = hash.Hash ?? throw new InvalidDataException("The semantic input byte hash is unavailable.");
                }
            }
            catch (FileNotFoundException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), _timeProvider, cancellationToken);
                continue;
            }
            catch (IOException)
            {
                if (attempt + 1 == _resourceLimits.MaximumStableFileReadAttempts)
                {
                    return new StableFileContent(File.Exists(path), false, null, "unreadable");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), _timeProvider, cancellationToken);
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                return new StableFileContent(File.Exists(path), false, null, "unreadable");
            }

            // Recheck confinement and file metadata before accepting the paired text and byte identities.
            var after = new FileInfo(path);
            if (!IsSafeForRead(binding, path))
            {
                return CreateUnsafeSnapshot(path);
            }

            if (after.Exists
                && before.Length == after.Length
                && before.LastWriteTimeUtc == after.LastWriteTimeUtc)
            {
                var byteIdentity = Convert.ToHexString(contentHash);
                var identity = readAsBinary ? byteIdentity
                    : textIdentity ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty)));
                return new StableFileContent(true, true, text, identity) { ByteIdentity = byteIdentity };
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), _timeProvider, cancellationToken);
        }

        return new StableFileContent(File.Exists(path), false, null, "unstable");
    }

    private static StableFileContent CreateUnsafeSnapshot(string path)
    {
        return new StableFileContent(File.Exists(path), false, null, "unsafe-path-transition");
    }

    private bool IsSafeForRead(WorkspaceBinding binding, string path)
    {
        if (_pathSafetyValidator is not null)
        {
            return _pathSafetyValidator.IsSafe(binding.Request.RepositoryPath, path);
        }

        var normalized = NormalizePath(binding, path);
        return normalized is not null && PathComparer.Equals(normalized, path);
    }

    private async Task<StableFileContent[]> ReadStableFilesAsync(
        WorkspaceBinding binding,
        IReadOnlyList<string> paths,
        IReadOnlySet<string>? binaryPaths,
        CancellationToken cancellationToken)
    {
        var captured = new StableFileContent[paths.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, paths.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = _maximumConcurrentFileReads,
                CancellationToken = cancellationToken,
            },
            async (index, token) => captured[index] = await ReadStableFileAsync(
                binding,
                paths[index],
                token,
                readAsBinary: binaryPaths?.Contains(paths[index]) == true,
                retainText: false));
        return captured;
    }

    private async Task<IReadOnlyDictionary<string, StableFileContent>> ReconcileBoundDocumentsAsync(
        WorkspaceBinding binding,
        IReadOnlyList<SemanticDocumentRefresh> loadedDocuments,
        CancellationToken cancellationToken)
    {
        var paths = loadedDocuments.Select(document => document.Path).ToArray();
        var captured = await ReadStableFilesAsync(binding, paths, null, cancellationToken);
        var verified = new Dictionary<string, StableFileContent>(PathComparer);
        for (var index = 0; index < loadedDocuments.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = loadedDocuments[index];
            var current = captured[index];
            if (!current.IsStable)
            {
                throw new InvalidDataException(
                    "A loaded semantic text document could not be verified as stable.");
            }

            if (!string.Equals(
                current.Identity,
                document.ContentIdentity,
                StringComparison.Ordinal))
            {
                var changeKind = current.Exists
                    ? SemanticFileChangeKind.Changed
                    : SemanticFileChangeKind.Deleted;
                QueueChange(
                    binding,
                    new SemanticFileChange(
                        binding.Request.SessionId,
                        document.Path,
                        changeKind));
            }
            else
            {
                verified[document.Path] = current with { Text = null };
            }
        }

        return verified;
    }

    private async Task PublishRefreshFailureAsync(
        WorkspaceBinding binding,
        RefreshSequence sequence,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var cause = exception is InvalidOperationException { InnerException: { } inner } ? inner : exception;
        var failureKind = binding.IsObsolete
            ? SemanticRefreshFailureKind.BindingObsolete
            : cause is InvalidDataException
                ? SemanticRefreshFailureKind.UnstableSnapshot
                : SemanticRefreshFailureKind.Infrastructure;
        var safeReason = failureKind switch
        {
            SemanticRefreshFailureKind.BindingObsolete =>
                "The repository binding changed before semantic refresh completed.",
            SemanticRefreshFailureKind.UnstableSnapshot =>
                "Repository files did not remain stable long enough to refresh.",
            _ => "Semantic refresh could not establish current state. Retry with /semantic_refresh.",
        };
        var duration = _timeProvider.GetElapsedTime(sequence.StartedTimestamp);
        foreach (var sessionId in GetBindingSessionIds(binding))
        {
            // Trigger paths were already supplied by the start event. Re-evaluating path
            // policy here could repeat the exception and strand the visible activity again.
            await PublishSafelyAsync(
                new SemanticRefreshFailed(
                    sessionId,
                    _timeProvider.GetUtcNow(),
                    sequence.RefreshId,
                    binding.Request.WorkspaceId,
                    sequence.Reason,
                    sequence.Mode,
                    sequence.ChangedPaths.Count,
                    sequence.DirtyVersion,
                    binding.AppliedVersion,
                    failureKind,
                    safeReason[..Math.Min(safeReason.Length, _resourceLimits.MaximumSafeReasonLength)],
                    ToElapsedMilliseconds(duration)),
                cancellationToken);
        }

        _logger.LogWarning(exception, "Semantic refresh failed for workspace {WorkspaceId}", binding.Request.WorkspaceId.Value);
        RecordCycle(sequence.Mode, "failure", duration);
    }

    private void RestoreFailedBatch(WorkspaceBinding binding, RefreshBatch batch)
    {
        lock (binding.Gate)
        {
            if (binding.IsObsolete)
            {
                return;
            }

            foreach (var change in batch.Changes)
            {
                binding.PendingChanges[change.Path] = MergeChange(
                    binding.PendingChanges.GetValueOrDefault(change.Path),
                    change);
            }

            binding.RecoveryRequired |= batch.RecoveryRequired;
            binding.WatcherRestartRequired |= batch.RestartWatcher;
            binding.BurstStartedAt ??= _timeProvider.GetUtcNow();
            binding.LastObservedAt = _timeProvider.GetUtcNow();
        }
    }

    private async Task PublishSafelyAsync(
        IDomainEvent domainEvent,
        CancellationToken cancellationToken)
    {
        try
        {
            await _events.PublishAsync(domainEvent, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Semantic refresh lifecycle publication failed for {EventType}",
                domainEvent.GetType().Name);
        }
    }

    private static long ToElapsedMilliseconds(TimeSpan elapsed)
    {
        return Math.Max(0, (long)elapsed.TotalMilliseconds);
    }

    private static void RecordCycle(
        SemanticRefreshMode mode,
        string outcome,
        TimeSpan duration)
    {
        var modeTag = new KeyValuePair<string, object?>("mode", mode.ToString());
        var outcomeTag = new KeyValuePair<string, object?>("outcome", outcome);
        SemanticRefreshMetrics.Cycles.Add(1, modeTag, outcomeTag);
        SemanticRefreshMetrics.Duration.Record(duration.TotalMilliseconds, modeTag, outcomeTag);
    }

    private async Task DisposeBindingAsync(WorkspaceBinding binding)
    {
        Task? worker;
        lock (binding.Gate)
        {
            if (binding.DisposalStarted)
            {
                return;
            }

            binding.DisposalStarted = true;
            binding.IsObsolete = true;
            if (binding.HasWork || binding.Worker is not null)
            {
                SemanticRefreshMetrics.ObsoleteDiscarded.Add(1);
            }

            if (binding.IsLoading)
            {
                binding.InitialLoadCompletion.TrySetException(
                    new InvalidOperationException(
                        "The semantic repository binding is no longer active."));
            }

            worker = binding.Worker;
        }

        binding.StopWatching();
        await binding.LifetimeCancellation.CancelAsync();
        if (worker is not null)
        {
            try
            {
#pragma warning disable VSTHRD003 // Detached binding cleanup joins its owned worker independently of the former waiter.
                await worker;
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException) when (binding.LifetimeCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        exception,
                        "Observed a failed semantic refresh while disposing workspace {WorkspaceId}",
                        binding.Request.WorkspaceId.Value);
                }
            }
        }

#pragma warning disable VSTHRD003 // This task captured the retired preparation before the binding-map gate was released.
        await binding.PreparationRetirement;
#pragma warning restore VSTHRD003
        binding.LifetimeCancellation.Dispose();
    }

    /// <summary>Optional text and paired content identities captured by a stable read.</summary>
    internal sealed record StableFileContent(
        bool Exists,
        bool IsStable,
        string? Text,
        string Identity)
    {
        /// <summary>Exact bytes from the same stable read as the text identity.</summary>
        public string ByteIdentity { get; init; } = Identity;
    }

    /// <summary>Generation-scoped input membership and file identities.</summary>
    internal sealed record AuthoritativeInputSnapshot(
        IReadOnlyDictionary<string, StableFileContent> Contents,
        IReadOnlySet<string> CurrentPaths,
        IReadOnlySet<string> BinaryPaths,
        IReadOnlySet<string> SourcePaths,
        bool IsComplete);

    private enum SemanticChangeClassification
    {
        Irrelevant,
        SourceAddition,
        Incremental,
        Full,
    }

    private sealed class WorkspaceBinding
    {
        private readonly Lock _watcherGate = new();
        private readonly IRepositoryFileObserver _fileObserver;
        private readonly bool _watchFileSystem;
        private readonly List<IRepositoryDirectoryObservation> _watchers = [];
        private IReadOnlySet<string> _watchedDirectories = new HashSet<string>(PathComparer);
        private SemanticRefreshInventory? _ancestorInventory;
        private HashSet<string> _compilerAncestorDirectories = new(PathComparer);

        public WorkspaceBinding(
            SemanticLoadRequest request,
            long generation,
            bool watchFileSystem,
            IRepositoryFileObserver fileObserver)
        {
            Request = request;
            Generation = generation;
            _watchFileSystem = watchFileSystem;
            _fileObserver = fileObserver;
            AppliedIdentities = new Dictionary<string, string>(PathComparer);
            HostIdentities = new Dictionary<string, HashSet<string>>(PathComparer);
            HostMismatchPaths = new HashSet<string>(PathComparer);
            PendingChanges = new Dictionary<string, SemanticFileChange>(PathComparer);
            RecentHostEchoIdentities = new Dictionary<string, RecentHostEchoIdentity>(PathComparer);
            SessionIds = [];
        }

        public SemanticRefreshInventory? WatchedInventory { get; set; }

        public Dictionary<string, string> AppliedIdentities { get; }

        public Dictionary<MutationSetId, IReadOnlyDictionary<string, bool>> ActiveHostMutations { get; } = [];

        public HashSet<MutationSetId> CompletingHostMutations { get; } = [];

        public long AppliedVersion { get; set; }

        public Exception? BindingFailure { get; set; }

        public DateTimeOffset? BurstStartedAt { get; set; }

        public long DirtyVersion { get; set; }

        public bool DisposalStarted { get; set; }

        public Task PreparationRetirement { get; set; } = Task.CompletedTask;

        public long ForceAppliedVersion { get; set; }

        public long ForceRequestedVersion { get; set; }

        public long Generation { get; }

        public Lock Gate { get; } = new();

        public bool HasWork => DirtyVersion > AppliedVersion
            || ForceRequestedVersion > ForceAppliedVersion;

        public Dictionary<string, HashSet<string>> HostIdentities { get; }

        public HashSet<string> HostMismatchPaths { get; }

        public bool HostMutationInProgress => ActiveHostMutations.Count > 0 || CompletingHostMutations.Count > 0;

        public AuthoritativeInputSnapshot? InitialInputSnapshot { get; set; }

        public TaskCompletionSource InitialLoadCompletion { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public bool InitialPublicationPending { get; set; }

        public bool IsLoading { get; set; }

        public bool IsObsolete { get; set; }

        public DateTimeOffset LastObservedAt { get; set; }

        public SemanticRefreshResult? LastResult { get; set; }

        public CancellationTokenSource LifetimeCancellation { get; } = new();

        public Dictionary<string, SemanticFileChange> PendingChanges { get; }

        public bool RecoveryRequired { get; set; }

        public Dictionary<string, RecentHostEchoIdentity> RecentHostEchoIdentities { get; }

        public SemanticLoadRequest Request { get; }

        public HashSet<SessionId> SessionIds { get; }

        public Task? Worker { get; set; }

        public bool WatcherRestartRequired { get; set; }

        public RefreshBatch CaptureBatch()
        {
            var batch = new RefreshBatch(
                PendingChanges.Values.ToArray(),
                DirtyVersion,
                ForceRequestedVersion,
                RecoveryRequired,
                WatcherRestartRequired);
            PendingChanges.Clear();
            RecoveryRequired = false;
            WatcherRestartRequired = false;
            BurstStartedAt = null;
            return batch;
        }

        public void StartWatching(
            Action<SemanticFileChange> changed,
            Action failed)
        {
            if (!_watchFileSystem)
            {
                return;
            }

            lock (_watcherGate)
            {
                try
                {
                    var before = CaptureWatcherTopology();
                    var existingPaths = new HashSet<string>(
                        _watchers.Select(watcher => watcher.Path),
                        PathComparer);
                    foreach (var path in before.Roots)
                    {
                        if (!existingPaths.Add(path))
                        {
                            continue;
                        }

                        var watcher = CreateWatcher(
                            path,
                            changed,
                            failed);
                        _watchers.Add(watcher);
                    }

                    Volatile.Write(ref _watchedDirectories, new HashSet<string>(_watchers.Select(watcher => watcher.Path), PathComparer));
                    QueueTopologyChangeIfNeeded(
                        before,
                        CaptureWatcherTopology(),
                        changed);
                }
                catch
                {
                    DisposeWatchers();
                    throw;
                }
            }
        }

        public bool HasCompilerDescendants(string path, SemanticRefreshInventory inventory)
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_ancestorInventory, inventory))
                {
                    // Cache exact input ancestors for directory creation, removal and rename events.
                    var ancestors = new HashSet<string>(PathComparer);
                    foreach (var input in inventory.SourceDocuments.Concat(inventory.AdditionalDocuments)
                        .Concat(inventory.AnalyzerConfigDocuments).Concat(inventory.FullReloadInputs).Concat(inventory.RestoreInputs.Keys))
                    {
                        if (SemanticRefreshPathPolicy.Classify(Request.RepositoryPath, input, inventory) == SemanticInputKind.None)
                        {
                            continue;
                        }

                        var directory = Path.GetDirectoryName(input);
                        while (directory is not null && ancestors.Add(directory))
                        {
                            directory = Path.GetDirectoryName(directory);
                        }
                    }

                    // Publish the index with the inventory whose membership it describes.
                    _compilerAncestorDirectories = ancestors;
                    _ancestorInventory = inventory;
                }

                return _compilerAncestorDirectories.Contains(Path.TrimEndingDirectorySeparator(path));
            }
        }

        public bool WatchesDirectory(string path)
        {
            return Volatile.Read(ref _watchedDirectories).Contains(path);
        }

        public void RestartWatching(
            Action<SemanticFileChange> changed,
            Action failed)
        {
            if (!_watchFileSystem)
            {
                return;
            }

            lock (_watcherGate)
            {
                var replacements = new List<IRepositoryDirectoryObservation>();
                try
                {
                    var before = CaptureWatcherTopology();
                    foreach (var path in before.Roots)
                    {
                        _watchers.FirstOrDefault(watcher => PathComparer.Equals(watcher.Path, path))?.Restart();
                        var replacement = CreateWatcher(path, changed, failed);
                        replacements.Add(replacement);
                    }

                    // Transfer coverage to the complete replacement set before disposing prior subscriptions.
                    var replaced = _watchers.ToArray();
                    _watchers.Clear();
                    _watchers.AddRange(replacements);
                    replacements.Clear();
                    foreach (var watcher in replaced)
                    {
                        watcher.Dispose();
                    }

                    Volatile.Write(ref _watchedDirectories, new HashSet<string>(_watchers.Select(watcher => watcher.Path), PathComparer));
                    QueueTopologyChangeIfNeeded(
                        before,
                        CaptureWatcherTopology(),
                        changed);
                }
                catch
                {
                    foreach (var watcher in replacements)
                    {
                        watcher.Dispose();
                    }

                    throw;
                }
            }
        }

        public void StopWatching()
        {
            lock (_watcherGate)
            {
                DisposeWatchers();
            }
        }

        private IRepositoryDirectoryObservation CreateWatcher(
            string path,
            Action<SemanticFileChange> changed,
            Action failed)
        {
            return _fileObserver.Subscribe(
                path,
                change =>
                {
                    changed(new SemanticFileChange(Request.SessionId, change.Path, change.Kind, change.ObservationRestarted ? SemanticRefreshReason.Recovery : SemanticRefreshReason.ExternalChange, change.PreviousPath));
                    if (change.PreviousPath is { } previous)
                    {
                        changed(new SemanticFileChange(Request.SessionId, previous, SemanticFileChangeKind.Deleted));
                    }
                },
                failed);
        }

        private void DisposeWatchers()
        {
            foreach (var watcher in _watchers)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
            Volatile.Write(ref _watchedDirectories, new HashSet<string>(PathComparer));
        }

        private WatcherTopology CaptureWatcherTopology()
        {
            var prohibitedPathCaseContext = new RepositoryPathCaseContext(Request.RepositoryPath);
            var roots = new List<string>();
            var entries = new HashSet<string>(PathComparer);
            var scheduled = new HashSet<string>(PathComparer) { Request.RepositoryPath };
            var pending = new Stack<string>();
            pending.Push(Request.RepositoryPath);
            while (pending.TryPop(out var current))
            {
                CaptureDirectory(current, discoverChildren: true);
            }

            // Add nonrecursive coverage for loaded inputs beneath directories excluded from ordinary traversal.
            foreach (var path in AppliedIdentities.Keys.Concat(WatchedInventory?.RestoreInputs.Keys ?? []))
            {
                if (SemanticRefreshPathPolicy.IsIgnoredGeneratedDocument(Request.RepositoryPath, path))
                {
                    continue;
                }

                var directory = Path.GetDirectoryName(path);

                // Watch the nearest existing ancestor until restore creates the expected directory.
                while (directory is not null && !Directory.Exists(directory))
                {
                    directory = Path.GetDirectoryName(directory);
                }

                if (directory is not null && !scheduled.Contains(directory) && IsSafeExplicitWatcherDirectory(directory))
                {
                    scheduled.Add(directory);
                    CaptureDirectory(directory, discoverChildren: false);
                }
            }

            // Transfer ownership to this private snapshot; neither collection is mutated after capture.
            return new WatcherTopology(roots.AsReadOnly(), entries);

            void CaptureDirectory(string current, bool discoverChildren)
            {
                LifetimeCancellation.Token.ThrowIfCancellationRequested();
                roots.Add(current);
                SemanticLoadMetrics.WatcherDirectoryVisits.Add(1);
                try
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                    {
                        LifetimeCancellation.Token.ThrowIfCancellationRequested();
                        if (Directory.Exists(entry))
                        {
                            var relative = Path.GetRelativePath(Request.RepositoryPath, entry).Replace('\\', '/');
                            if (discoverChildren
                                && !SemanticRefreshPathPolicy.IsIgnoredDirectorySegment(Path.GetFileName(entry))
                                && !RepositoryPathPolicy.IsProhibited(relative, Request.ProhibitedPaths ?? [], Request.RepositoryPath, prohibitedPathCaseContext)
                                && !IsReparsePoint(entry)
                                && scheduled.Add(entry))
                            {
                                pending.Push(entry);
                            }

                            continue;
                        }

                        var normalized = NormalizePath(Request, entry);
                        if (normalized is not null
                            && !SemanticRefreshPathPolicy.IsIgnoredGeneratedDocument(Request.RepositoryPath, normalized)
                            && (AppliedIdentities.ContainsKey(normalized)
                                || SemanticRefreshPathPolicy.Classify(Request.RepositoryPath, normalized) != SemanticInputKind.None))
                        {
                            entries.Add(normalized);
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Keep the existing conservative snapshot/recovery path for inaccessible entries.
                }
            }
        }

        private sealed record WatcherTopology(IReadOnlyList<string> Roots, IReadOnlySet<string> Entries);

        private void QueueTopologyChangeIfNeeded(
            WatcherTopology before,
            WatcherTopology after,
            Action<SemanticFileChange> changed)
        {
            foreach (var path in after.Entries.Except(before.Entries, PathComparer))
            {
                changed(new SemanticFileChange(Request.SessionId, path, SemanticFileChangeKind.Created));
            }

            foreach (var path in before.Entries.Except(after.Entries, PathComparer))
            {
                changed(new SemanticFileChange(Request.SessionId, path, SemanticFileChangeKind.Deleted));
            }

            // File membership and monitoring topology have different consequences. Compare
            // discovered roots with installed coverage even when a new directory is empty.
            var installed = Volatile.Read(ref _watchedDirectories);
            var discovered = new HashSet<string>(after.Roots, PathComparer);
            foreach (var directory in discovered.Except(installed, PathComparer))
            {
                changed(new SemanticFileChange(Request.SessionId, directory, SemanticFileChangeKind.Created));
            }

            foreach (var directory in installed.Except(discovered, PathComparer))
            {
                changed(new SemanticFileChange(Request.SessionId, directory, SemanticFileChangeKind.Deleted));
            }
        }

        private bool IsSafeExplicitWatcherDirectory(string directory)
        {
            // Resolve the proposed nonrecursive watch root against this repository.
            string relative;
            try
            {
                relative = Path.GetRelativePath(Request.RepositoryPath, directory)
                    .Replace('\\', '/');
            }
            catch (Exception exception) when (exception is ArgumentException
                or IOException
                or NotSupportedException)
            {
                return false;
            }

            // Recheck confinement and links immediately before installing the watch.
            return !relative.Equals("..", StringComparison.Ordinal)
                && !relative.StartsWith("../", StringComparison.Ordinal)
                && !Path.IsPathRooted(relative)
                && !RepositoryPathPolicy.IsProhibited(
                    relative,
                    Request.ProhibitedPaths ?? [],
                    Request.RepositoryPath)
                && Directory.Exists(directory)
                && !SemanticPathSafety.HasReparseComponent(Request.RepositoryPath, directory);
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                return true;
            }
        }
    }

    private sealed record RefreshBatch(
        IReadOnlyList<SemanticFileChange> Changes,
        long TargetDirtyVersion,
        long TargetForceVersion,
        bool RecoveryRequired,
        bool RestartWatcher);

    private sealed record PreparedBatch(
        IReadOnlyList<PreparedChange> Changes,
        bool ForceFull,
        bool HasUnstableSnapshot);

    private sealed record PreparedChange(
        string Path,
        SemanticRefreshReason Source,
        bool RequiresFullRefresh,
        StableFileContent Content,
        bool IsSourceAddition = false)
    {
        public SemanticDocumentRefresh ToDocument() =>
            new(Path, Content.Text ?? throw new InvalidOperationException("A source document requires text."), Content.Identity);
    }

    private sealed record RecentHostEchoIdentity(
        string Identity,
        DateTimeOffset ExpiresAt);

    private sealed class RefreshSequence
    {
        private bool _hasReason;

        public HashSet<string> ChangedPaths { get; } = new(PathComparer);

        public SemanticConfidenceLevel Confidence { get; private set; }

        public long DirtyVersion { get; private set; }

        public bool HasStarted => PublishedMode.HasValue;

        public SemanticRefreshMode? PublishedMode { get; private set; }

        public SemanticRefreshMode Mode { get; private set; } = SemanticRefreshMode.Incremental;

        public SemanticRefreshReason Reason { get; private set; } = SemanticRefreshReason.HostMutation;

        public SemanticRefreshId RefreshId { get; } = SemanticRefreshId.New();

        public long StartedTimestamp { get; private set; }

        public void MarkActivityPublished(long timestamp)
        {
            if (!HasStarted)
            {
                StartedTimestamp = timestamp;
            }

            PublishedMode = Mode;
        }

        public void RecordAttempt(
            SemanticRefreshReason reason,
            SemanticRefreshMode mode,
            IReadOnlyList<PreparedChange> changes,
            long dirtyVersion)
        {
            RecordReason(reason);
            if (mode == SemanticRefreshMode.Full)
            {
                Mode = SemanticRefreshMode.Full;
            }

            foreach (var change in changes)
            {
                ChangedPaths.Add(change.Path);
            }

            DirtyVersion = Math.Max(DirtyVersion, dirtyVersion);
        }

        public void RecordNoOp(RefreshBatch batch) => DirtyVersion = Math.Max(DirtyVersion, batch.TargetDirtyVersion);

        public void RecordSuccess(SemanticConfidenceLevel confidence)
        {
            Confidence = confidence;
        }

        private void RecordReason(SemanticRefreshReason reason)
        {
            if (!_hasReason || GetReasonPriority(reason) > GetReasonPriority(Reason))
            {
                Reason = reason;
                _hasReason = true;
            }
        }

        private static int GetReasonPriority(SemanticRefreshReason reason)
        {
            return reason switch
            {
                SemanticRefreshReason.Recovery => 4,
                SemanticRefreshReason.Manual => 3,
                SemanticRefreshReason.ExternalChange => 2,
                SemanticRefreshReason.HostMutation => 1,
                _ => 0,
            };
        }
    }
}

/// <summary>Exact loaded Roslyn document membership used for conservative refresh classification.</summary>
public sealed record SemanticRefreshInventory(
    IReadOnlySet<string> SourceDocuments,
    IReadOnlySet<string> AdditionalDocuments,
    IReadOnlySet<string> AnalyzerConfigDocuments,
    IReadOnlySet<string> FullReloadInputs)
{
    /// <summary>Evaluated restore files, including missing files, and the projects that consume them.</summary>
    public IReadOnlyDictionary<string, ImmutableArray<SemanticRestoreInput>> RestoreInputs { get; init; } = FrozenDictionary<string, ImmutableArray<SemanticRestoreInput>>.Empty;

    /// <summary>Identifies files whose evaluated identity covers their exact bytes.</summary>
    internal bool UsesByteIdentity(string path) => FullReloadInputs.Contains(path) || RestoreInputs.ContainsKey(path);
}

/// <summary>Project and evaluated framework consuming a generated NuGet file at graph-load time.</summary>
public sealed record SemanticRestoreInput(string ProjectPath, string TargetFramework, bool Required, string? ByteIdentity);

/// <summary>Describes whether lifecycle binding installed or reused a workspace authority.</summary>
internal sealed record SemanticBindingBeginResult(
    long Generation,
    bool ReusedWorkspaceBinding);

/// <summary>Test seam for semantic refresh execution without filesystem timing.</summary>
internal interface ISemanticRefreshBackend
{
    /// <summary>Admits a workspace before initial lifecycle loading.</summary>
    void EnsureWorkspace(WorkspaceId workspaceId)
    {
    }

    /// <summary>Releases the last binding's compiler state, draining existing compiler users.</summary>
    Task ReleaseWorkspaceAsync(WorkspaceId workspaceId)
    {
        return RetirePreparationAsync(workspaceId, false, CancellationToken.None);
    }

    /// <summary>Captures generation-bound edit authority for invocation outside the coordinator gate.</summary>
    Action? CaptureEditAfterGraphRefreshContinuation(WorkspaceId workspaceId, IReadOnlyDictionary<string, string?> verifiedInputs)
    {
        return null;
    }

    /// <summary>Stops preparation after the last workspace binding owner detaches.</summary>
    Task RetirePreparationAsync(WorkspaceId workspaceId, bool retainCurrentPreparation, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>Runs fresh checks and accepts their complete origins under the coordinator's settlement fence.</summary>
    Task<ValidationBaselineRecoveryResult> RecoverValidationBaselineAsync(
        WorkspaceId workspaceId,
        SessionId sessionId,
        string repositoryPath,
        Func<Func<ValidationBaselineRecoveryResult>, ValidationBaselineRecoveryResult> publish,
        CancellationToken cancellationToken)
        => Task.FromResult(new ValidationBaselineRecoveryResult(false, null, "This semantic backend does not support baseline recovery."));

    /// <summary>Gets current workspace confidence.</summary>
    SemanticConfidenceLevel GetConfidence(WorkspaceId workspaceId);

    /// <summary>Captures confidence and publishes it under the preparation publication boundary.</summary>
    Task PublishCurrentConfidenceAsync(
        WorkspaceId workspaceId,
        Func<SemanticConfidenceLevel, CancellationToken, Task> publication,
        CancellationToken cancellationToken)
    {
        return publication(GetConfidence(workspaceId), cancellationToken);
    }

    /// <summary>Gets exact loaded semantic document membership by Roslyn document kind.</summary>
    SemanticRefreshInventory GetRefreshInventory(WorkspaceId workspaceId);

    /// <summary>Gets current loaded document content identities.</summary>
    Task<IReadOnlyList<SemanticDocumentRefresh>> GetLoadedDocumentsAsync(
        WorkspaceId workspaceId,
        CancellationToken cancellationToken);

    /// <summary>Resolves evaluated project membership or requests the authoritative reload fallback.</summary>
    Task<SemanticLoadResult?> TryRefreshProjectsAsync(
        WorkspaceId workspaceId, IReadOnlyList<SemanticDocumentRefresh> documents, CancellationToken cancellationToken)
        => Task.FromResult<SemanticLoadResult?>(null);

    /// <summary>Publishes a prepared incremental replacement.</summary>
    Task<SemanticLoadResult> RefreshIncrementalAsync(
        WorkspaceId workspaceId,
        IReadOnlyList<SemanticDocumentRefresh> documents,
        CancellationToken cancellationToken);

    /// <summary>Performs an authoritative full reload.</summary>
    Task<SemanticLoadResult> RefreshFullAsync(
        WorkspaceId workspaceId,
        IReadOnlyList<SemanticDocumentRefresh>? sourceRefresh,
        CancellationToken cancellationToken);
}

/// <summary>Deterministic file snapshot seam for semantic refresh tests.</summary>
internal interface ISemanticFileSnapshotReader
{
    /// <summary>Reads one path as a stable semantic content identity.</summary>
    Task<SemanticFileSnapshot> ReadAsync(
        string path,
        bool readAsBinary,
        CancellationToken cancellationToken);
}

/// <summary>Deterministic seam for path identity and reparse-transition validation.</summary>
internal interface ISemanticPathSafetyValidator
{
    /// <summary>Returns whether the exact path identity remains confined and free of reparses.</summary>
    bool IsSafe(string repositoryPath, string path);
}

/// <summary>One file observation used during refresh preparation.</summary>
internal sealed record SemanticFileSnapshot(
    bool Exists,
    bool IsStable,
    string? Text,
    string Identity)
{
    /// <summary>Gets the exact byte hash used to verify mutation receipts independently of decoded text.</summary>
    public string ByteIdentity { get; init; } = Identity;
}

/// <summary>Adapts the semantic engine registry to refresh execution.</summary>
internal sealed class RegistrySemanticRefreshBackend : ISemanticRefreshBackend
{
    private readonly SemanticEngineRegistry _semanticEngines;

    /// <summary>Initializes a new instance of the <see cref="RegistrySemanticRefreshBackend"/> class.</summary>
    public RegistrySemanticRefreshBackend(SemanticEngineRegistry semanticEngines)
    {
        ArgumentNullException.ThrowIfNull(semanticEngines);
        _semanticEngines = semanticEngines;
    }

    /// <inheritdoc />
    public void EnsureWorkspace(WorkspaceId workspaceId)
    {
        _semanticEngines.GetOrCreateEngine(workspaceId);
    }

    /// <inheritdoc />
    public Task ReleaseWorkspaceAsync(WorkspaceId workspaceId)
    {
        return _semanticEngines.ReleaseWorkspaceAsync(workspaceId);
    }

    /// <inheritdoc />
    public Action? CaptureEditAfterGraphRefreshContinuation(WorkspaceId workspaceId, IReadOnlyDictionary<string, string?> verifiedInputs)
    {
        return _semanticEngines.GetEngine(workspaceId).CaptureEditAfterGraphRefreshContinuation(verifiedInputs);
    }

    /// <inheritdoc />
    public Task RetirePreparationAsync(WorkspaceId workspaceId, bool retainCurrentPreparation, CancellationToken cancellationToken)
    {
        return _semanticEngines.GetEngine(workspaceId).RetirePreparationAsync(retainCurrentPreparation, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ValidationBaselineRecoveryResult> RecoverValidationBaselineAsync(
        WorkspaceId workspaceId,
        SessionId sessionId,
        string repositoryPath,
        Func<Func<ValidationBaselineRecoveryResult>, ValidationBaselineRecoveryResult> publish,
        CancellationToken cancellationToken)
        => _semanticEngines.GetEngine(workspaceId).RecoverValidationBaselineAsync(sessionId, repositoryPath, publish, cancellationToken);

    /// <inheritdoc />
    public SemanticConfidenceLevel GetConfidence(WorkspaceId workspaceId)
    {
        return _semanticEngines.GetConfidence(workspaceId);
    }

    /// <inheritdoc />
    public Task PublishCurrentConfidenceAsync(
        WorkspaceId workspaceId,
        Func<SemanticConfidenceLevel, CancellationToken, Task> publication,
        CancellationToken cancellationToken)
    {
        return _semanticEngines.GetEngine(workspaceId).PublishCurrentConfidenceAsync(publication, cancellationToken);
    }

    /// <inheritdoc />
    public SemanticRefreshInventory GetRefreshInventory(WorkspaceId workspaceId)
    {
        return _semanticEngines.GetEngine(workspaceId).GetRefreshInventory();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SemanticDocumentRefresh>> GetLoadedDocumentsAsync(
        WorkspaceId workspaceId,
        CancellationToken cancellationToken)
    {
        return _semanticEngines.GetEngine(workspaceId)
            .GetLoadedDocumentsAsync(retainText: false, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SemanticLoadResult?> TryRefreshProjectsAsync(
        WorkspaceId workspaceId, IReadOnlyList<SemanticDocumentRefresh> documents, CancellationToken cancellationToken)
        => _semanticEngines.GetEngine(workspaceId).TryRefreshProjectsAsync(documents, cancellationToken);

    /// <inheritdoc />
    public Task<SemanticLoadResult> RefreshIncrementalAsync(
        WorkspaceId workspaceId,
        IReadOnlyList<SemanticDocumentRefresh> documents,
        CancellationToken cancellationToken)
    {
        return _semanticEngines.GetEngine(workspaceId)
            .RefreshDocumentsAsync(documents, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SemanticLoadResult> RefreshFullAsync(
        WorkspaceId workspaceId,
        IReadOnlyList<SemanticDocumentRefresh>? sourceRefresh,
        CancellationToken cancellationToken)
    {
        return _semanticEngines.GetEngine(workspaceId).RefreshFullAsync(sourceRefresh, cancellationToken);
    }
}
