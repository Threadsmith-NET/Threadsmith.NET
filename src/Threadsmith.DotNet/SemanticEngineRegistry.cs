namespace Threadsmith.DotNet;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <summary>Owns one independent semantic engine for each opened workspace.</summary>
public sealed class SemanticEngineRegistry : ISemanticEngineResolver, ISourceEditAnalyzer, IAsyncDisposable
{
    /// <summary>Gets optional, transient startup phase observations shared by the existing semantic owners.</summary>
    public SemanticStartupProgress StartupProgress { get; }

    private readonly TimeSpan? _cancellationBackstop;
    private readonly int _maximumConfigurationBytes;
    private readonly SemanticResourceLimits _resourceLimits;
    private readonly ConcurrentDictionary<WorkspaceId, SemanticEngine> _engines = new();
    private readonly IPromptLoader _prompts;
    private readonly IOutputSanitizer? _outputSanitizer;
    private readonly TimeProvider _timeProvider;
    private readonly IDomainEventStream _events;
    private readonly ILoggerFactory _loggerFactory;
    private Func<SemanticLoadRequest, SemanticConfidenceLevel, CancellationToken, Task>? _confidencePublisher;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="SemanticEngineRegistry"/> class.</summary>
    public SemanticEngineRegistry(
        IDomainEventStream events,
        ILoggerFactory loggerFactory,
        IPromptLoader prompts,
        TimeSpan? cancellationBackstop = null,
        SemanticResourceLimits? resourceLimits = null,
        SemanticStartupProgress? startupProgress = null,
        TimeProvider? timeProvider = null,
        int maximumConfigurationBytes = 1024 * 1024,
        IOutputSanitizer? outputSanitizer = null)
    {
        // Validate registry dependencies and execution bounds.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConfigurationBytes);
        _maximumConfigurationBytes = maximumConfigurationBytes;
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        // Reject a cancellation backstop that cannot provide a wait period.
        if (cancellationBackstop <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cancellationBackstop));
        }

        // Retain shared services for each workspace engine.
        StartupProgress = startupProgress ?? new SemanticStartupProgress();
        _resourceLimits = resourceLimits ?? new SemanticResourceLimits();
        _resourceLimits.Validate();
        _prompts = prompts;
        _outputSanitizer = outputSanitizer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _events = events;
        _loggerFactory = loggerFactory;
        _cancellationBackstop = cancellationBackstop;
    }

    /// <summary>Initializes a new instance of the <see cref="SemanticEngineRegistry"/> class with an immutable in-memory snapshot.</summary>
    internal SemanticEngineRegistry(
        IDomainEventStream events,
        ILoggerFactory loggerFactory,
        IPromptLoader prompts,
        WorkspaceId workspaceId,
        Microsoft.CodeAnalysis.Solution solution,
        TimeProvider timeProvider)
        : this(events, loggerFactory, prompts, timeProvider: timeProvider)
    {
        // Install the caller-owned snapshot without opening an MSBuild workspace.
        ArgumentNullException.ThrowIfNull(solution);
        _engines[workspaceId] = new SemanticEngine(
            events,
            loggerFactory.CreateLogger<SemanticEngine>(),
            prompts,
            new SemanticPreparationLimits(),
            timeProvider: timeProvider,
            initialSolution: solution);
    }

    /// <summary>Loads semantic state into the engine owned by the request workspace.</summary>
    public Task<SemanticLoadResult> LoadAsync(
        SemanticLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GetOrCreateEngine(request.WorkspaceId).LoadAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public SemanticConfidenceLevel GetConfidence(WorkspaceId workspaceId)
    {
        return GetEngine(workspaceId).Confidence;
    }

    /// <summary>Gets the engine identity and source/coverage version without starting semantic work.</summary>
    /// <param name="workspaceId">The active workspace identity.</param>
    /// <returns>The default value when no compiled semantic snapshot is available.</returns>
    public (Guid Engine, long Solution, long Generation) GetMentionVersion(WorkspaceId workspaceId)
    {
        return Volatile.Read(ref _disposed) == 0 && _engines.TryGetValue(workspaceId, out var engine)
            ? engine.GetMentionVersion()
            : default;
    }

    /// <summary>Projects admitted source types without loading or refreshing the workspace.</summary>
    /// <param name="workspaceId">The active workspace identity.</param>
    /// <param name="repositoryPath">The repository root for relative source paths.</param>
    /// <param name="files">Admitted slash-normalized relative paths, with the platform path comparer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Immutable host-owned types and their declared methods, or an empty array when unavailable.</returns>
    public Task<ImmutableArray<MentionType>> GetMentionTypesAsync(
        WorkspaceId workspaceId,
        string repositoryPath,
        ImmutableHashSet<string> files,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentNullException.ThrowIfNull(files);
        cancellationToken.ThrowIfCancellationRequested();
        return Volatile.Read(ref _disposed) == 0 && _engines.TryGetValue(workspaceId, out var engine)
            ? engine.GetMentionTypesAsync(repositoryPath, files, cancellationToken)
            : Task.FromResult(ImmutableArray<MentionType>.Empty);
    }

    /// <inheritdoc />
    public bool HasSemanticInputs(WorkspaceId workspaceId, string repositoryPath, MutationEffectSnapshot snapshot)
    {
        return _engines.TryGetValue(workspaceId, out var engine)
            && engine.HasSemanticInputs(repositoryPath, snapshot);
    }

    /// <inheritdoc />
    public Task<SourceEditAnalysis?> AnalyzeCandidateAsync(ApplySourceEditCommand command, string repositoryPath, MutationEffectSnapshot snapshot, TimeSpan immediateAllowance, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _engines.TryGetValue(command.WorkspaceId, out var engine)
            ? engine.AnalyzeCandidateAsync(command, repositoryPath, snapshot, immediateAllowance, cancellationToken)
            : Task.FromResult<SourceEditAnalysis?>(null);
    }

    /// <inheritdoc />
    public SourceEditAnalysis? GetLatestAnalysis(SessionId sessionId, RunId runId, WorkspaceId workspaceId, Guid effectId)
    {
        return _engines.TryGetValue(workspaceId, out var engine)
            ? engine.GetLatestEditAnalysis(sessionId, runId, effectId)
            : null;
    }

    /// <inheritdoc />
    public void ConfirmApplied(WorkspaceId workspaceId, Guid effectId)
    {
        // Confirm the edit only in an engine that is still registered.
        if (_engines.TryGetValue(workspaceId, out var engine))
        {
            engine.ConfirmEditApplied(effectId);
        }
    }

    /// <inheritdoc />
    public void DiscardCandidate(WorkspaceId workspaceId, Guid effectId)
    {
        // Discard the candidate only in an engine that is still registered.
        if (_engines.TryGetValue(workspaceId, out var engine))
        {
            engine.DiscardEditCandidate(effectId);
        }
    }

    /// <summary>Gets a stable snapshot of the loaded host-owned project inventory.</summary>
    public IReadOnlyList<SemanticProjectInfo> GetProjects(WorkspaceId workspaceId)
    {
        return GetEngine(workspaceId).GetProjects();
    }

    /// <summary>Gets the authoritative normalized load request for a workspace.</summary>
    public SemanticLoadRequest GetLoadRequest(WorkspaceId workspaceId)
    {
        return GetEngine(workspaceId).LoadedRequest;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SymbolResult>> FindSymbolsAsync(
        WorkspaceId workspaceId,
        string query,
        CancellationToken cancellationToken = default)
    {
        return GetEngine(workspaceId).FindSymbolsAsync(query, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ReferenceResult>> FindReferencesAsync(
        WorkspaceId workspaceId,
        string symbolId,
        bool allowTextFallback = false,
        CancellationToken cancellationToken = default)
    {
        return GetEngine(workspaceId).FindReferencesAsync(
                symbolId,
                allowTextFallback,
                cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ImplementationResult>> FindImplementationsAsync(
        WorkspaceId workspaceId,
        string symbolId,
        CancellationToken cancellationToken = default)
    {
        return GetEngine(workspaceId).FindImplementationsAsync(symbolId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<Diagnostic>> GetDiagnosticsAsync(
        WorkspaceId workspaceId,
        IReadOnlyList<string> projectPaths,
        IReadOnlyList<string> changedFiles,
        CancellationToken cancellationToken = default)
    {
        return GetEngine(workspaceId).GetDiagnosticsAsync(projectPaths, changedFiles, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Stop new admission before draining each owned engine once.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Detach the inventory before waiting for compiler cleanup.
        SemanticEngine[] engines = [.. _engines.Values];
        _engines.Clear();

        // Drain all detached engine resources.
        foreach (var engine in engines)
        {
            await engine.DisposeAsync();
        }
    }

    /// <summary>Loads semantic state while the lifecycle observer controls terminal publication.</summary>
    internal Task<SemanticLoadResult> LoadForBindingAsync(
        SemanticLoadRequest request,
        CancellationToken cancellationToken)
    {
        // Leave lifecycle publication to the binding owner.
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return GetOrCreateEngine(request.WorkspaceId)
            .LoadCoreAsync(
                request,
                publishLoadCompleted: false,
                publishConfidenceChanged: false,
                allowTextFallback: true,
                cancellationToken);
    }

    /// <summary>Acknowledges the observer's exact initial result before background coverage can publish.</summary>
    internal Task CompleteInitialPublicationAsync(SemanticLoadResult result, bool succeeded, CancellationToken cancellationToken)
    {
        return _engines.TryGetValue(result.WorkspaceId, out var engine)
            ? engine.CompleteInitialPublicationAsync(result, succeeded, cancellationToken)
            : Task.CompletedTask;
    }

    /// <summary>Connects progressive coverage to the authoritative workspace binding fan-out.</summary>
    internal void SetConfidencePublisher(Func<SemanticLoadRequest, SemanticConfidenceLevel, CancellationToken, Task> publisher)
    {
        _confidencePublisher = publisher;

        // Apply the publisher to engines that already exist.
        foreach (var engine in _engines.Values)
        {
            engine.SetConfidencePublisher(publisher);
        }
    }

    /// <summary>Gets the concrete engine for an internal serialized semantic mutation.</summary>
    internal SemanticEngine GetEngine(WorkspaceId workspaceId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _engines.TryGetValue(workspaceId, out var engine)
            ? engine
            : throw new InvalidOperationException("The semantic workspace is not active.");
    }

    /// <summary>Finds admitted semantic state without recreating an unloaded or retired workspace.</summary>
    internal SemanticEngine? FindEngine(WorkspaceId workspaceId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _engines.GetValueOrDefault(workspaceId);
    }

    /// <summary>Removes the retired binding's engine before asynchronously draining its compiler resources.</summary>
    internal Task ReleaseWorkspaceAsync(WorkspaceId workspaceId)
    {
        return _engines.TryRemove(workspaceId, out var engine)
            ? engine.DisposeAsync().AsTask()
            : Task.CompletedTask;
    }

    /// <summary>Creates state only at an explicit load or binding admission boundary.</summary>
    internal SemanticEngine GetOrCreateEngine(WorkspaceId workspaceId)
    {
        // Reject invalid admission before creating workspace state.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // Require a workspace identity before registry admission.
        if (workspaceId == default)
        {
            throw new ArgumentException("A semantic query requires a workspace identity.", nameof(workspaceId));
        }

        // Reuse the workspace engine and attach the current confidence publisher.
        var engine = _engines.GetOrAdd(workspaceId, _ => new SemanticEngine(
            _events,
            _loggerFactory.CreateLogger<SemanticEngine>(),
            _prompts,
            _cancellationBackstop,
            _resourceLimits,
            StartupProgress,
            _timeProvider,
            _maximumConfigurationBytes,
            _outputSanitizer));

        // Connect the current publisher before returning the engine.
        if (_confidencePublisher is { } publisher)
        {
            engine.SetConfidencePublisher(publisher);
        }

        return engine;
    }
}
