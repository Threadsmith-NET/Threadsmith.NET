namespace Threadsmith.DotNet;

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <summary>Provides confidence-aware Roslyn and MSBuild semantic discovery.</summary>
public sealed partial class SemanticEngine : ISemanticEngine
{
    private const int MaximumSlowProjectSamples = 3;
    private static readonly Lock _msBuildGate = new();
    private readonly int _maximumConfigurationBytes;
    private static readonly SemanticRefreshInventory EmptyRefreshInventory = new(
        FrozenSet<string>.Empty,
        FrozenSet<string>.Empty,
        FrozenSet<string>.Empty,
        FrozenSet<string>.Empty);

    private readonly TimeSpan _cancellationBackstop;
    private readonly SemanticResourceLimits _resourceLimits;
    private readonly EditAnalysisOptions _editOptions;
    private readonly DiagnosticReportingPolicy _diagnosticReporting;
    private readonly IPromptLoader _prompts;
    private readonly IOutputSanitizer? _outputSanitizer;
    private readonly IDomainEventStream _events;
    private readonly Lock _gate = new();
    private readonly ConcurrentQueue<string> _invalidations = new();
    private readonly ILogger<SemanticEngine> _logger;
    private readonly SemanticStartupProgress? _startupProgress;
    private static VisualStudioInstance? _registeredMsBuildInstance;
    private static int _semanticLoadSequence;
    private static int _versionFactsLogged;
    private HashSet<ProjectId> _compiledProjects = [];
    private SemanticConfidenceLevel _confidence;
    private SemanticLoadRequest? _lastRequest;
    private IReadOnlyList<SemanticProjectInfo> _projects = [];
    private long _generation;
    private Solution? _solution;
    private SemanticRefreshInventory _refreshInventory = EmptyRefreshInventory;
    private MSBuildWorkspace? _workspace;

    /// <summary>Initializes a new instance of the <see cref="SemanticEngine"/> class.</summary>
    public SemanticEngine(
        IDomainEventStream events,
        ILogger<SemanticEngine> logger,
        IPromptLoader prompts,
        TimeSpan? cancellationBackstop = null,
        SemanticResourceLimits? resourceLimits = null,
        SemanticStartupProgress? startupProgress = null,
        TimeProvider? timeProvider = null,
        int maximumConfigurationBytes = 1024 * 1024,
        IOutputSanitizer? outputSanitizer = null)
    {
        // Validate dependencies and compiler cancellation bounds.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConfigurationBytes);
        _maximumConfigurationBytes = maximumConfigurationBytes;
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(logger);

        // Require a positive compiler cancellation wait period.
        if (cancellationBackstop <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cancellationBackstop));
        }

        // Capture immutable limits and shared services for each generation.
        _resourceLimits = resourceLimits ?? new SemanticResourceLimits();
        _resourceLimits.Validate();
        _preparationLimits = new(_resourceLimits);
        _editOptions = _resourceLimits.EditAnalysis.Capture();
        _advisorySlots = new(AdvisoryCapacity, AdvisoryCapacity);
        _analyzerTimeProvider = timeProvider ?? TimeProvider.System;
        _diagnosticReporting = new(_editOptions);
        _prompts = prompts;
        _outputSanitizer = outputSanitizer;
        _events = events;
        _logger = logger;
        _startupProgress = startupProgress;
        _cancellationBackstop = cancellationBackstop ?? TimeSpan.FromSeconds(2);
    }

    /// <inheritdoc />
    public SemanticConfidenceLevel Confidence
    {
        get
        {
            lock (_gate)
            {
                return _confidence;
            }
        }
    }

    /// <summary>Captures a stable snapshot of the current host-owned semantic project inventory.</summary>
    public IReadOnlyList<SemanticProjectInfo> GetProjects()
    {
        lock (_gate)
        {
            return _projects.ToArray();
        }
    }

    /// <summary>Gets the authoritative request that produced the loaded workspace.</summary>
    internal SemanticLoadRequest LoadedRequest
    {
        get
        {
            lock (_gate)
            {
                return _lastRequest
                    ?? throw new InvalidOperationException("No semantic solution has been loaded.");
            }
        }
    }

    /// <inheritdoc />
    public Task<SemanticLoadResult> LoadAsync(
        SemanticLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        return LoadCoreAsync(
            request,
            publishLoadCompleted: true,
            publishConfidenceChanged: true,
            allowTextFallback: true,
            cancellationToken);
    }

    /// <summary>Loads semantic state with explicit initial-load lifecycle publication control.</summary>
    public Task<SemanticLoadResult> LoadCoreAsync(
        SemanticLoadRequest request,
        bool publishLoadCompleted,
        bool publishConfidenceChanged,
        bool allowTextFallback,
        CancellationToken cancellationToken)
    {
        return LoadCoreAsync(request, publishLoadCompleted, publishConfidenceChanged, allowTextFallback, sourceRefresh: null, cancellationToken);
    }

    private async Task<SemanticLoadResult> LoadCoreAsync(
        SemanticLoadRequest request,
        bool publishLoadCompleted,
        bool publishConfidenceChanged,
        bool allowTextFallback,
        IReadOnlyList<SemanticDocumentRefresh>? sourceRefresh,
        CancellationToken cancellationToken)
    {
        // Validate the load request and capture its preparation owner.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RepositoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SolutionPath);
        var measurement = new SemanticLoadMeasurementState(
            IsDirectProjectSelection(request.SolutionPath) ? "project" : "solution",
            Interlocked.Increment(ref _semanticLoadSequence) == 1 ? "cold" : "warm");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var callerCancellation = cancellationToken;
        long ownership;
        CancellationToken ownershipToken;

        lock (_gate)
        {
            ownership = _preparationOwnership;
            ownershipToken = _preparationOwnerLifetime.Token;
        }

        // Serialize generation transitions and retain one terminal measurement owner.
        using var loadLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _engineLifetime.Token, ownershipToken);
        cancellationToken = loadLifetime.Token;
        var transitionAcquired = false;

        try
        {
            await _transition.WaitAsync(cancellationToken);
            transitionAcquired = true;
            lock (_gate)
            {
                // Reject load admission after its preparation owner was retired.
                if (ownership != _preparationOwnership)
                {
                    throw new InvalidOperationException("The semantic preparation owner changed before load admission.");
                }
            }

            return await LoadCoreImplementationAsync(
                request,
                publishLoadCompleted,
                publishConfidenceChanged,
                allowTextFallback,
                measurement,
                ownership,
                sourceRefresh,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            measurement.Outcome = "cancelled";
            callerCancellation.ThrowIfCancellationRequested();

            throw;
        }
        finally
        {
            RecordSemanticLoadMeasurement(measurement);

            // Release the transition permit only when this load acquired it.
            if (transitionAcquired)
            {
                _transition.Release();
            }
        }
    }

#pragma warning disable SA1202 // The private implementation keeps one measurement owner around the public load operation.
    private async Task<SemanticLoadResult> LoadCoreImplementationAsync(
        SemanticLoadRequest request,
        bool publishLoadCompleted,
        bool publishConfidenceChanged,
        bool allowTextFallback,
        SemanticLoadMeasurementState measurement,
        long ownership,
        IReadOnlyList<SemanticDocumentRefresh>? sourceRefresh,
        CancellationToken cancellationToken)
    {
        // Reject selections outside the repository before reading project metadata.
        var repositoryPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(request.RepositoryPath));
        var solutionPath = Path.GetFullPath(request.SolutionPath);

        // Require an existing selection inside the repository.
        if (!IsPathWithinRoot(solutionPath, repositoryPath)
            || !File.Exists(solutionPath))
        {
            throw new InvalidOperationException("The semantic solution must exist under the repository root.");
        }

        // Discover project membership and inert metadata before deciding whether build trust permits evaluation.
        var isDirectProject = measurement.Mode == "project";
        var projectPaths = new List<string>();

        // Use the selected project without parsing solution membership.
        if (isDirectProject)
        {
            projectPaths.Add(solutionPath);
        }

        // Read declared project paths from the selected solution.
        else
        {
            // Inspect each solution line for a supported project entry.
            foreach (var line in await File.ReadAllLinesAsync(solutionPath, cancellationToken))
            {
                var relativePath = line.Split('"')
                    .FirstOrDefault(part => part.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                        || part.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                        || part.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase));

                // Skip solution lines that do not declare a project.
                if (relativePath is null)
                {
                    continue;
                }

                var projectPath = Path.GetFullPath(
                    relativePath.Replace('\\', Path.DirectorySeparatorChar),
                    Path.GetDirectoryName(solutionPath) ?? repositoryPath);

                // Retain only project paths inside the repository.
                if (IsPathWithinRoot(projectPath, repositoryPath))
                {
                    projectPaths.Add(projectPath);
                }
            }
        }

        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        SemanticProjectInfo[] metadata =
        [
            .. projectPaths
                .Distinct(pathComparer)
                .Select(path => File.Exists(path)
                    ? ReadProjectInfo(path)
                    : new SemanticProjectInfo(
                        Path.GetFileNameWithoutExtension(path),
                        path,
                        [],
                        SemanticConfidenceLevel.ProjectGraphOnly,
                        [],
                        [])),
        ];
        measurement.ExpectedProjects = metadata.Length;
        var normalizedRequest = request with
        {
            RepositoryPath = repositoryPath,
            SolutionPath = solutionPath,
        };

        // Return text metadata when repository trust does not permit evaluation.
        if (request.TrustLevel < RepositoryTrustLevel.TrustedBuild)
        {
            SemanticProjectInfo[] textOnly = [.. metadata.Select(project => project with { Confidence = SemanticConfidenceLevel.TextOnly })];
            var textConfidence = textOnly.Length == 0
                ? SemanticConfidenceLevel.None
                : SemanticConfidenceLevel.TextOnly;
            var timings = await ReplaceStateAsync(
                solution: null,
                workspace: null,
                compiledProjects: [],
                projects: textOnly,
                confidence: textConfidence,
                normalizedRequest,
                measurement,
                ownership,
                publishLoadCompleted,
                publishConfidenceChanged,
                cancellationToken);
            measurement.Outcome = "completed";
            measurement.LoadedProjects = textOnly.Length;
            measurement.FailedProjects = textOnly.Length;
            measurement.Confidence = textConfidence;
            return new SemanticLoadResult(
                request.WorkspaceId,
                Confidence,
                textOnly,
                ["MSBuild evaluation requires TrustedBuild; text-only project metadata was loaded."])
            { Timings = timings };
        }

        // Open the compiler graph under bounded abandonment, retaining cleanup ownership until handoff.
        var diagnostics = new ConcurrentQueue<string>();
        var evaluationTimer = Stopwatch.StartNew();
        using var evaluationProgress = _startupProgress?.Begin(request.SessionId, SemanticStartupPhase.OpenWorkspace, cancellationToken);
        (MSBuildWorkspace Workspace, Solution Solution) load;
        MSBuildWorkspace? provisionalWorkspace = null;
        var capturedRestoreInputs = FrozenDictionary<string, ImmutableArray<SemanticRestoreInput>>.Empty;
        var loadFailures = new ConcurrentQueue<(ProjectId? Project, string Cause)>();
        try
        {
            load = await RunNonCooperativeAsync(
                async operationToken =>
                {
                    EnsureMsBuildRegistered(_logger);

                    // Apply inert repository settings to the design-time workspace.
                    var resolver = RepositoryWorkloadResolverSetting.Read(repositoryPath, _maximumConfigurationBytes);
                    var loadProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    // Apply the repository's explicit workload resolver setting.
                    if (resolver.HasValue)
                    {
                        loadProperties.Add("MSBuildEnableWorkloadResolver", resolver.Value ? "true" : "false");
                    }

                    // Supply solution context only for a solution load.
                    if (!isDirectProject)
                    {
                        loadProperties.Add("SolutionDir", Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(solutionPath) ?? repositoryPath) + Path.DirectorySeparatorChar);
                    }

                    var workspace = MSBuildWorkspace.Create(loadProperties, RoslynWorkspaceHost.Services);
                    provisionalWorkspace = workspace;
                    workspace.LoadMetadataForReferencedProjects = true;
                    workspace.RegisterWorkspaceFailedHandler(eventArgs =>
                    {
                        // Bound and sanitize the loader evidence before retaining it for users or the model.
                        var diagnostic = eventArgs.Diagnostic;
                        var cause = _outputSanitizer?.Sanitize(diagnostic.Message) ?? "Design-time load detail unavailable.";
                        cause = string.Join(' ', cause.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                        cause = cause[..Math.Min(cause.Length, _editOptions.MaximumDiagnosticMessageCharacters)];
                        diagnostics.Enqueue($"{diagnostic.Kind}: {cause}");

                        // Retain failure ownership for project health checks.
                        if (diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                        {
                            measurement.IncrementWorkspaceFailure();
                            loadFailures.Enqueue(((diagnostic as ProjectDiagnostic)?.ProjectId, cause));
                        }
                    });

                    // Report graph opening only when debug output is enabled.
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Opening semantic MSBuild graph {GraphLoadPath}", solutionPath);
                    }

                    // Capture evaluated inputs for project health and later scoped reuse.
                    using var importCapture = new GraphInputCapture(this, workspace.Properties, normalizedRequest, measurement.Progress, operationToken);

                    // Capture evaluated inputs for each declared project.
                    foreach (var entry in metadata)
                    {
                        importCapture.Capture(entry.FilePath);
                    }

                    Solution solution;
                    try
                    {
                        // Open the design-time graph while observing additional evaluated project inputs.
                        if (isDirectProject)
                        {
                            var project = await workspace.OpenProjectAsync(solutionPath, importCapture, operationToken);
                            solution = project.Solution;
                        }

                        // Open all project members for a solution selection.
                        else
                        {
                            solution = await workspace.OpenSolutionAsync(solutionPath, importCapture, operationToken);
                        }
                    }
                    finally
                    {
                        // Retain expected restore inputs even when Roslyn cannot open the graph.
                        capturedRestoreInputs = importCapture.RestoreInputs.ToFrozenDictionary(
                            pair => pair.Key, pair => pair.Value.ToImmutableArray(), pathComparer);
                    }

                    // Read each post-load restore identity once for both health and scoped reuse.
                    var restoreIdentities = new Dictionary<string, string?>(pathComparer);

                    // Verify each restore input after graph evaluation.
                    foreach (var path in capturedRestoreInputs.Keys)
                    {
                        try
                        {
                            restoreIdentities.Add(path, ReadRestoreIdentity(path, normalizedRequest, operationToken));
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                        {
                            // An absent entry means this identity could not be verified after load.
                            _logger.LogDebug(exception, "Could not verify an evaluated restore input after load.");
                        }
                    }

                    // Record confined dependency edges while their original targets are still visible.
                    var retainedProjects = solution.Projects.Where(project => project.FilePath is { } file && IsPathWithinRoot(file, repositoryPath))
                        .Select(project => project.Id).ToHashSet();
                    var unavailableBinaries = CaptureGraphBinaryInputs(
                        workspace, solution.Projects.Where(project => retainedProjects.Contains(project.Id)), operationToken);
                    var failures = CaptureReferenceFailures(
                        solution,
                        capturedRestoreInputs,
                        loadFailures,
                        restoreIdentities,
                        unavailableBinaries,
                        operationToken,
                        retainedProjects,
                        importCapture.UnverifiedRestoreOwners);
                    _referenceFailures.Add(workspace, failures);

                    // The baseline authorizes scoped reloads; it is not required to use the opened graph.
                    try
                    {
                        var opened = solution.Projects.Select(project => project.FilePath).OfType<string>()
                            .Where(path => IsPathWithinRoot(path, repositoryPath)).ToHashSet(pathComparer);

                        // Retain a reload baseline only for a verified healthy graph.
                        if (failures.Count == 0 && VerifyGraphImportBaseline(importCapture.Snapshot(opened), restoreIdentities, opened, workspace.Properties, normalizedRequest, operationToken) is { } baseline)
                        {
                            _resolvedImportBaselines.Add(workspace, baseline);
                        }

                        // Explain why no reusable import baseline was retained.
                        else if (_logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.LogDebug("No resolved import baseline was established for {SolutionPath}", solutionPath);
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        operationToken.ThrowIfCancellationRequested();

                        // Report baseline verification failure without discarding the graph.
                        if (_logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.LogDebug(exception, "Could not verify the resolved import baseline for {SolutionPath}; keeping the opened workspace", solutionPath);
                        }
                    }

                    return (Workspace: workspace, Solution: solution);
                },
                abandoned => DisposeCompilerWorkspace(abandoned.Workspace),
                failedOperationCleanup: () =>
                {
                    // Dispose the provisional workspace when graph loading failed.
                    if (provisionalWorkspace is { } failed)
                    {
                        DisposeCompilerWorkspace(failed);
                    }
                },
                cancellationToken: cancellationToken);
            evaluationProgress?.Complete();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            evaluationTimer.Stop();
            measurement.EvaluationDuration = evaluationTimer.Elapsed;
            evaluationProgress?.Dispose();
            measurement.EnsureWorkspaceFailure();
            _logger.LogWarning(
                exception,
                "Semantic MSBuild loading failed for solution {SolutionPath}; using text metadata",
                solutionPath);

            // Keep evaluated recovery inputs when a design-time refresh cannot open its solution.
            if (!allowTextFallback && capturedRestoreInputs.Count == 0)
            {
                throw new InvalidOperationException(
                    "Semantic MSBuild refresh failed.",
                    exception);
            }

            var detail = _outputSanitizer?.Sanitize(exception.Message) ?? exception.GetType().Name;
            var failure = new SemanticReferenceFailure("WorkspaceLoadFailed", "design-time build", null, null, detail[..Math.Min(detail.Length, _editOptions.MaximumDiagnosticMessageCharacters)]);
            diagnostics.Enqueue($"MSBuild load failed: {failure.Detail}");
            SemanticProjectInfo[] degradedProjects = [.. metadata.Select(project => project with { Confidence = SemanticConfidenceLevel.TextOnly, ReferenceFailure = failure })];
            var degradedConfidence = degradedProjects.Length == 0
                ? SemanticConfidenceLevel.None
                : SemanticConfidenceLevel.TextOnly;
            var timings = await ReplaceStateAsync(
                solution: null,
                workspace: null,
                compiledProjects: [],
                projects: degradedProjects,
                confidence: degradedConfidence,
                normalizedRequest,
                measurement,
                ownership,
                publishLoadCompleted,
                publishConfidenceChanged,
                cancellationToken,
                restoreInputs: capturedRestoreInputs);
            measurement.LoadedProjects = degradedProjects.Length;
            measurement.FailedProjects = degradedProjects.Length;
            measurement.Confidence = degradedConfidence;
            return new SemanticLoadResult(
                request.WorkspaceId,
                degradedConfidence,
                degradedProjects,
                diagnostics.ToArray())
            { Timings = timings };
        }
        finally
        {
            measurement.EvaluationDuration = evaluationTimer.Elapsed;
        }

        // Confine evaluated projects and document inputs before publishing the loaded graph.
        using var workspaceLease = new WorkspaceLease(load.Workspace, RetireCompilerWorkspace);
        var confinementStarted = Stopwatch.GetTimestamp();
        using var confinementProgress = _startupProgress?.Begin(request.SessionId, SemanticStartupPhase.ConfineInputs, cancellationToken);
        var confinedSolution = load.Solution;

        // Remove projects and documents that repository policy does not admit.
        foreach (var project in confinedSolution.Projects.ToArray())
        {
            // Exclude projects without a repository-local project file.
            if (project.FilePath is null || !IsPathWithinRoot(project.FilePath, repositoryPath))
            {
                diagnostics.Enqueue(
                    $"Project '{project.Name}' was excluded because it is outside the repository root.");
                measurement.IncrementWorkspaceFailure();
                measurement.ExcludedProjects++;
                confinedSolution = confinedSolution.RemoveProject(project.Id);
                continue;
            }

            // Exclude source documents rejected by path policy.
            foreach (var document in project.Documents
                .Where(document => !IsSemanticInputPathAllowed(document.FilePath, normalizedRequest))
                .ToArray())
            {
                diagnostics.Enqueue(
                    $"Document '{document.Name}' was excluded by repository path policy.");
                measurement.IncrementWorkspaceFailure();
                confinedSolution = confinedSolution.RemoveDocument(document.Id);
            }

            // Exclude rejected repository-local analyzer inputs.
            foreach (var document in project.AdditionalDocuments
                .Where(document => IsRepositoryLocalSemanticInputRejected(
                    document.FilePath,
                    normalizedRequest))
                .ToArray())
            {
                diagnostics.Enqueue(
                    $"Additional document '{document.Name}' was excluded by repository path policy.");
                measurement.IncrementWorkspaceFailure();
                confinedSolution = confinedSolution.RemoveAdditionalDocument(document.Id);
            }

            // Exclude rejected repository-local analyzer configuration.
            foreach (var document in project.AnalyzerConfigDocuments
                .Where(document => IsRepositoryLocalSemanticInputRejected(
                    document.FilePath,
                    normalizedRequest))
                .ToArray())
            {
                diagnostics.Enqueue(
                    $"Analyzer config '{document.Name}' was excluded by repository path policy.");
                measurement.IncrementWorkspaceFailure();
                confinedSolution = confinedSolution.RemoveAnalyzerConfigDocument(document.Id);
            }
        }

        load = (load.Workspace, confinedSolution);
        measurement.ConfinementDuration = Stopwatch.GetElapsedTime(confinementStarted);
        confinementProgress?.Complete();

        // A source-addition fallback still evaluates the entire graph, but a verified
        // equivalent configuration need not discard Roslyn's existing project state.
        if (sourceRefresh is not null
            && await TryPublishSourceGraphAsync(load.Workspace, load.Solution, normalizedRequest, sourceRefresh, ownership, measurement.WorkspaceFailureCount > 0, capturedRestoreInputs, cancellationToken) is { } reused)
        {
            measurement.LoadedProjects = reused.Projects.Count;
            lock (_gate)
            {
                measurement.CompiledProjects = _compiledProjects.Count;
                _preparationHasWorkspaceFailures |= measurement.WorkspaceFailureCount > 0;
            }

            measurement.Confidence = reused.Confidence;
            measurement.Outcome = "completed";
            return reused with { Diagnostics = diagnostics.ToArray(), Timings = measurement.CaptureTimings() };
        }

        // Measure readiness separately from graph evaluation and confinement.
        var compilationStarted = Stopwatch.GetTimestamp();
        using var compilationProgress = _startupProgress?.Begin(request.SessionId, SemanticStartupPhase.PrepareCompilation, cancellationToken);

        // Refresh admission needs a current usable generation, just like startup. Remaining
        // projects use the same bounded demand preparation and background warming path.
        var loadedProjects = load.Solution.Projects.Select(project =>
        {
            var info = metadata.FirstOrDefault(item => string.Equals(item.FilePath, project.FilePath, PathComparison));
            var loadedInfo = info is null
                ? new SemanticProjectInfo(
                    project.Name,
                    project.FilePath ?? string.Empty,
                    [],
                    SemanticConfidenceLevel.ProjectGraphOnly,
                    project.ProjectReferences.Select(reference => load.Solution.GetProject(reference.ProjectId)?.Name ?? string.Empty).ToArray(),
                    [])
                : info with { Name = project.Name, Confidence = SemanticConfidenceLevel.ProjectGraphOnly };
            return loadedInfo with { ReferenceFailure = GetReferenceFailure(load.Solution, project.Id) };
        }).ToList();
        var loadedPaths = loadedProjects.Select(project => project.FilePath).ToHashSet(StringComparerForCurrentPlatform());
        loadedProjects.AddRange(metadata.Where(info => !loadedPaths.Contains(info.FilePath)));
        var refreshInventory = CreateRefreshInventory(load.Solution, normalizedRequest, cancellationToken) with { RestoreInputs = capturedRestoreInputs };
        SemanticCompilationCoordinator? previousPreparation;
        lock (_gate)
        {
            // Reject evaluated state after its owner was replaced.
            if (ownership != _preparationOwnership)
            {
                throw new InvalidOperationException("The semantic preparation owner changed during evaluation.");
            }

            previousPreparation = _preparation;
            previousPreparation?.Abort();
        }

        var preparation = CreatePreparationCoordinator(load.Solution, new HashSet<ProjectId>());
        var previousState = CaptureReplacementState();
        try
        {
            // Drain the previous preparation before installing its replacement.
            if (previousPreparation is not null)
            {
                await previousPreparation.DisposeAsync();
            }

            // Install graph-only state behind the initial-publication barrier before demanding readiness.
            previousState = CaptureReplacementState();
            await _preparationPublication.WaitAsync(cancellationToken);
            try
            {
                lock (_gate)
                {
                    // Keep retired owners from publishing loaded state.
                    if (ownership != _preparationOwnership)
                    {
                        throw new InvalidOperationException("The semantic preparation owner changed before load publication.");
                    }

                    _workspace = load.Workspace;
                    _solution = load.Solution;
                    ResetEditAnalysisInputs();
                    _refreshInventory = refreshInventory;
                    _compiledProjects = [];
                    _projects = loadedProjects;
                    _confidence = SemanticConfidenceLevel.ProjectGraphOnly;
                    _lastRequest = normalizedRequest;
                    _preparation = preparation;
                    _preparationDiagnostics.Clear();
                    _preparationFailures = 0;
                    _preparationSlowSamples.Clear();
                    _preparationHasWorkspaceFailures = measurement.WorkspaceFailureCount > 0;
                    _expectedPreparationPaths = metadata.Select(info => info.FilePath).ToArray();
                    _initialPublication = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _allowPreparationEvents = false;
                    _pendingInitialResult = null;
                    _generation++;
                    _solutionGeneration = _generation;
                }
            }
            finally
            {
                _preparationPublication.Release();
            }

            // Prepare a bounded frontier until one project succeeds or every candidate settles.
            var ranked = RankReadinessProjects(load.Solution, solutionPath);
            var pending = new List<Task<SemanticPreparationOutcome>>();
            var next = 0;

            // Seek one usable project while bounded preparation work remains.
            while (next < ranked.Length || pending.Count > 0)
            {
                // Fill the readiness frontier without exceeding its limit.
                while (pending.Count < _preparationLimits.Frontier && next < ranked.Length)
                {
                    pending.Add(preparation.PrepareAsync(ranked[next++], demand: true, cancellationToken));
                }

                var completed = await Task.WhenAny(pending);
                pending.Remove(completed);

                // End initial readiness once a project is usable.
                if ((await completed).Succeeded)
                {
                    compilationProgress?.Complete();
                    break;
                }
            }

            lock (_gate)
            {
                // Reject readiness from a load whose owner changed.
                if (ownership != _preparationOwnership)
                {
                    throw new InvalidOperationException("The semantic preparation owner changed during loading.");
                }
            }
        }
        catch
        {
            await preparation.DisposeAsync();
            RestoreReplacementState(previousState, preparation, ownership);
            throw;
        }

        // Retain the accepted workspace and retire the predecessor only after readiness preparation succeeds.
        workspaceLease.TransferOwnership();

        // Retire the predecessor workspace after ownership transfers.
        if (!ReferenceEquals(previousState.Workspace, load.Workspace))
        {
            RetireCompilerWorkspace(previousState.Workspace);
        }

        var aggregate = Confidence;
        measurement.CompilationDuration = Stopwatch.GetElapsedTime(compilationStarted);
        var initialFailures = _preparationFailures;
        var result = new SemanticLoadResult(
            request.WorkspaceId,
            aggregate,
            GetProjects(),
            diagnostics.Concat(_preparationDiagnostics).ToArray())
        { Timings = measurement.CaptureTimings() };
        lock (_gate)
        {
            // Fence initial lifecycle evidence to the active load owner.
            if (ownership != _preparationOwnership)
            {
                throw new InvalidOperationException("The semantic preparation owner changed before initial publication.");
            }

            _pendingInitialResult = result;
            _pendingInitialOwnership = ownership;
        }

        // Publish initial lifecycle evidence before releasing progressive preparation publication.
        try
        {
            // Publish a changed confidence level when this load owns that event.
            if (publishConfidenceChanged && previousState.Confidence != aggregate)
            {
                await _events.PublishAsync(new SemanticConfidenceChanged(request.SessionId, DateTimeOffset.UtcNow, aggregate.ToString()), cancellationToken);
            }

            // Complete initial-load publication before releasing background work.
            if (publishLoadCompleted)
            {
                await _events.PublishAsync(new SemanticLoadCompleted(request.SessionId, DateTimeOffset.UtcNow, request.WorkspaceId, aggregate.ToString()) { Timings = result.Timings }, cancellationToken);
                await CompleteInitialPublicationAsync(result, succeeded: true, cancellationToken);
            }

            // Release refresh preparation after its confidence publication.
            else if (publishConfidenceChanged)
            {
                // A full refresh owns its confidence publication rather than an initial-load
                // lifecycle pair. Release preparation after that publication succeeds.
                await CompleteInitialPublicationAsync(result, succeeded: true, cancellationToken);
            }
        }
        catch
        {
            await CompleteInitialPublicationAsync(result, succeeded: false, CancellationToken.None);
            throw;
        }

        // Complete measurements with the published readiness result.
        measurement.Outcome = "completed";
        measurement.LoadedProjects = loadedProjects.Count;
        measurement.CompiledProjects = result.Projects.Count(info => info.Confidence == SemanticConfidenceLevel.FullSemantic);
        measurement.FailedProjects = initialFailures;
        lock (_gate)
        {
            measurement.SlowProjectSamples.AddRange(_preparationSlowSamples);
        }

        measurement.Confidence = aggregate;
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SymbolResult>> FindSymbolsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        // Prepare one current snapshot for declaration search.
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var preparedSolution = await EnsurePreparedAsync(null, "symbols", requireSuccess: true, cancellationToken);
        (var solution, var compiledProjects, var confidence, var _) = CaptureSemanticState(preparedSolution);
        return await RunPreparedOperationAsync<IReadOnlyList<SymbolResult>>(
            preparedSolution,
            async operationToken =>
            {
                // Search only projects with proven compilation coverage.
                var symbols = new List<ISymbol>();

                // Collect declarations from each compiled project.
                foreach (var project in solution.Projects.Where(project => compiledProjects.Contains(project.Id)))
                {
                    var declarations = await SymbolFinder.FindDeclarationsAsync(
                        project,
                        query,
                        ignoreCase: true,
                        SymbolFilter.TypeAndMember,
                        operationToken);
                    symbols.AddRange(declarations);
                }

                // Project distinct declarations into host-owned source results before checking snapshot currency.
                var results = new List<SymbolResult>();
                var locationContext = CreateLocationContext(solution);

                // Project each distinct declaration into source evidence.
                foreach (var symbol in symbols.Distinct(SymbolEqualityComparer.Default))
                {
                    var identity = CreateIdentity(symbol);

                    // Include each source location of this declaration.
                    foreach (var location in symbol.Locations.Where(location => location.IsInSource))
                    {
                        var source = CreateLocation(solution, location, locationContext);

                        // Return only locations mapped to loaded source documents.
                        if (source is not null)
                        {
                            results.Add(new SymbolResult(identity, source, confidence));
                        }
                    }
                }

                EnsurePreparedSolutionCurrent(preparedSolution);
                return results;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReferenceResult>> FindReferencesAsync(
        string symbolId,
        bool allowTextFallback = false,
        CancellationToken cancellationToken = default)
    {
        // Capture readiness before selecting semantic search or explicit text fallback.
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        SemanticLoadRequest? request;
        SemanticConfidenceLevel confidence;
        lock (_gate)
        {
            request = _lastRequest;
            confidence = _confidence;
        }

        // Text fallback requires caller consent and bounded repository traversal.
        if (confidence < SemanticConfidenceLevel.PartialCompilation)
        {
            // Reject fallback without caller consent or a loaded repository.
            if (!allowTextFallback || request is null)
            {
                throw new InvalidOperationException(
                    $"FindReferences requires PartialCompilation; current confidence is {confidence}. "
                    + "Restore the repository with the selected SDK or opt into text fallback.");
            }

            // Track traversal bounds while enforcing repository path policy.
            var simpleName = symbolId[(symbolId.LastIndexOf('.') + 1)..]
                .Split(['(', ':'], StringSplitOptions.None)[0];
            var fallback = new List<ReferenceResult>();
            var pending = new Stack<string>();
            pending.Push(request.RepositoryPath);
            var inspectedEntries = 0;
            var inspectedFiles = 0;
            var prohibitedPaths = request.ProhibitedPaths ?? [];
            var prohibitedPathCaseContext = new RepositoryPathCaseContext(request.RepositoryPath);

            // Traverse repository folders within the fallback resource limits.
            while (pending.Count > 0
                && inspectedEntries < _resourceLimits.MaximumFallbackEntries
                && inspectedFiles < _resourceLimits.MaximumFallbackFiles
                && fallback.Count < _resourceLimits.MaximumFallbackMatches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                string[] entries;
                try
                {
                    entries = Directory.GetFileSystemEntries(directory);
                }
                catch (Exception exception) when (exception is IOException
                    or UnauthorizedAccessException
                    or System.Security.SecurityException)
                {
                    // Report inaccessible folders without stopping fallback search.
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(
                            exception,
                            "Skipping inaccessible semantic fallback directory {Directory}: {ErrorType}",
                            directory,
                            exception.GetType().Name);
                    }

                    continue;
                }

                // Inspect each directory entry within path and resource policy.
                foreach (var entry in entries)
                {
                    // Stop scanning when the entry limit is reached.
                    if (++inspectedEntries > _resourceLimits.MaximumFallbackEntries)
                    {
                        break;
                    }

                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(entry);
                    }
                    catch (Exception exception) when (exception is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException)
                    {
                        // Report inaccessible entries without stopping fallback search.
                        if (_logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.LogDebug(
                                exception,
                                "Skipping inaccessible semantic fallback entry {Path}: {ErrorType}",
                                entry,
                                exception.GetType().Name);
                        }

                        continue;
                    }

                    // Do not follow reparse points during fallback traversal.
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    var relative = Path.GetRelativePath(request.RepositoryPath, entry).Replace('\\', '/');

                    // Skip paths prohibited by repository policy.
                    if (RepositoryPathPolicy.IsProhibited(relative, prohibitedPaths, request.RepositoryPath, prohibitedPathCaseContext))
                    {
                        continue;
                    }

                    // Queue eligible directories instead of treating them as files.
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        var name = Path.GetFileName(entry);

                        // Exclude Git metadata and build-output folders.
                        if (name is not ".git" and not "bin" and not "obj")
                        {
                            pending.Push(entry);
                        }

                        continue;
                    }

                    // Admit only C# files within file-count and byte limits.
                    if (!entry.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                        || ++inspectedFiles > _resourceLimits.MaximumFallbackFiles
                        || new FileInfo(entry).Length > _resourceLimits.MaximumFallbackFileBytes)
                    {
                        continue;
                    }

                    // Return text locations without claiming semantic symbol identity.
                    using var reader = new StreamReader(entry);
                    var lineNumber = 0;

                    // Scan lines until the file ends or the match limit is reached.
                    while (fallback.Count < _resourceLimits.MaximumFallbackMatches
                        && await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        lineNumber++;
                        var column = line.IndexOf(simpleName, StringComparison.Ordinal);

                        // Retain source coordinates for each matching line.
                        if (column >= 0)
                        {
                            fallback.Add(new ReferenceResult(
                                new SemanticSymbolIdentity(symbolId, simpleName, "TextMatch"),
                                new SemanticSourceLocation(
                                    string.Empty,
                                    string.Empty,
                                    entry,
                                    new SourceRange(
                                        lineNumber,
                                        column + 1,
                                        lineNumber,
                                        column + simpleName.Length + 1),
                                    IsGeneratedPath(entry),
                                    IsLinked: false),
                                SemanticConfidenceLevel.TextOnly));
                        }
                    }
                }
            }

            return fallback;
        }

        // Resolve compiler references against one prepared current solution.
        var preparedSolution = await EnsurePreparedAsync(null, "references", requireSuccess: true, cancellationToken);
        (var solution, var _, var currentConfidence, var _) = CaptureSemanticState(preparedSolution);
        return await RunPreparedOperationAsync<IReadOnlyList<ReferenceResult>>(
            preparedSolution,
            async operationToken =>
            {
                var symbol = await ResolveSymbolAsync(solution, symbolId, operationToken);
                var referencedSymbols = await SymbolFinder.FindReferencesAsync(symbol, solution, operationToken);
                var results = new List<ReferenceResult>();
                var identity = CreateIdentity(symbol);
                var locationContext = CreateLocationContext(solution);

                // Project each compiler reference into source evidence.
                foreach (var reference in referencedSymbols.SelectMany(item => item.Locations))
                {
                    var source = CreateLocation(solution, reference.Location, locationContext);

                    // Return references only when their source document is loaded.
                    if (source is not null)
                    {
                        results.Add(new ReferenceResult(identity, source, currentConfidence));
                    }
                }

                EnsurePreparedSolutionCurrent(preparedSolution);
                return results;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImplementationResult>> FindImplementationsAsync(
        string symbolId,
        CancellationToken cancellationToken = default)
    {
        // Prepare the solution before resolving implementation relationships.
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);
        var preparedSolution = await EnsurePreparedAsync(null, "implementations", requireSuccess: true, cancellationToken);
        (var solution, var _, var confidence, var _) = CaptureSemanticState(preparedSolution);
        return await RunPreparedOperationAsync<IReadOnlyList<ImplementationResult>>(
            preparedSolution,
            async operationToken =>
            {
                var symbol = await ResolveSymbolAsync(solution, symbolId, operationToken);

                // Project implementation declarations into host-owned source locations.
                var implementations = await SymbolFinder.FindImplementationsAsync(symbol, solution, cancellationToken: operationToken);
                var results = new List<ImplementationResult>();
                var locationContext = CreateLocationContext(solution);

                // Project each implementation declaration into source evidence.
                foreach (var implementation in implementations)
                {
                    var identity = CreateIdentity(implementation);

                    // Include each source location of this implementation.
                    foreach (var location in implementation.Locations.Where(location => location.IsInSource))
                    {
                        var source = CreateLocation(solution, location, locationContext);

                        // Return implementations only from loaded source documents.
                        if (source is not null)
                        {
                            results.Add(new ImplementationResult(identity, source, confidence));
                        }
                    }
                }

                EnsurePreparedSolutionCurrent(preparedSolution);
                return results;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public void QueueInvalidation(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _invalidations.Enqueue(path);
    }

    /// <inheritdoc />
    public async Task<SemanticConfidenceLevel> ApplyInvalidationsAsync(
        CancellationToken cancellationToken = default)
    {
        // Serialize invalidation with other generation transitions.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _engineLifetime.Token);
        await _transition.WaitAsync(lifetime.Token);
        try
        {
            return await ApplyInvalidationsCoreAsync(lifetime.Token);
        }
        finally
        {
            _transition.Release();
        }
    }

    private async Task<SemanticConfidenceLevel> ApplyInvalidationsCoreAsync(CancellationToken cancellationToken)
    {
        // Retain the generation when no invalidations are queued.
        cancellationToken.ThrowIfCancellationRequested();

        // Keep the current confidence when there is no queued invalidation.
        if (_invalidations.IsEmpty)
        {
            return Confidence;
        }

        SemanticLoadRequest? request;
        SemanticConfidenceLevel previous;
        SemanticCompilationCoordinator? preparation;

        // Cancellation before publication ownership must retain both queued invalidations and preparation.
        await _preparationPublication.WaitAsync(cancellationToken);
        try
        {
            var changed = false;

            // Drain queued invalidations into one generation transition.
            while (_invalidations.TryDequeue(out _))
            {
                changed = true;
            }

            // Leave state unchanged if another owner already drained the queue.
            if (!changed)
            {
                return Confidence;
            }

            lock (_gate)
            {
                preparation = _preparation;
                preparation?.Abort();
                _preparation = null;
                request = _lastRequest;
                previous = _confidence;
                _confidence = SemanticConfidenceLevel.ProjectGraphOnly;
                _compiledProjects = [];
                ResetEditAnalysisInputs();
                _generation++;
                _solutionGeneration = _generation;
            }
        }
        finally
        {
            _preparationPublication.Release();
        }

        // Drain preparation retired by the invalidation.
        if (preparation is not null)
        {
            await preparation.DisposeAsync();
        }

        // Publish the confidence loss only when it changes loaded state.
        if (request is not null && previous != SemanticConfidenceLevel.ProjectGraphOnly)
        {
            await _events.PublishAsync(
                new SemanticConfidenceChanged(
                    request.SessionId,
                    DateTimeOffset.UtcNow,
                    nameof(SemanticConfidenceLevel.ProjectGraphOnly)),
                cancellationToken);
        }

        return Confidence;
    }

    /// <inheritdoc />
    public Task<SemanticLoadResult> PromoteAsync(CancellationToken cancellationToken = default)
    {
        // Reload the authoritative selection through the normal load lifecycle.
        SemanticLoadRequest request;
        lock (_gate)
        {
            request = _lastRequest
                ?? throw new InvalidOperationException("No semantic solution has been loaded.");
        }

        return LoadAsync(request, cancellationToken);
    }

    /// <summary>Reloads the last semantic selection without publishing an initial-load completion.</summary>
    public Task<SemanticLoadResult> RefreshFullAsync(CancellationToken cancellationToken = default)
    {
        return RefreshFullAsync(sourceRefresh: null, cancellationToken);
    }

    /// <summary>Reloads authoritative configuration, retaining verified project state for an admitted source batch.</summary>
    internal Task<SemanticLoadResult> RefreshFullAsync(IReadOnlyList<SemanticDocumentRefresh>? sourceRefresh, CancellationToken cancellationToken)
    {
        // Retain the authoritative selection without another initial-load publication.
        SemanticLoadRequest request;
        lock (_gate)
        {
            request = _lastRequest
                ?? throw new InvalidOperationException("No semantic solution has been loaded.");
        }

        return LoadCoreAsync(
            request,
            publishLoadCompleted: false,
            publishConfidenceChanged: true,
            allowTextFallback: false,
            sourceRefresh,
            cancellationToken);
    }

    /// <summary>Atomically publishes replacement text for proven existing loaded documents.</summary>
    public Task<SemanticLoadResult> RefreshDocumentsAsync(
        IReadOnlyList<SemanticDocumentRefresh> documents,
        CancellationToken cancellationToken = default)
    {
        return PublishDocumentsAsync(documents, null, cancellationToken);
    }

    private async Task<SemanticLoadResult> PublishDocumentsAsync(
        IReadOnlyList<SemanticDocumentRefresh> documents,
        ProjectSourceAddition? addition,
        CancellationToken cancellationToken)
    {
        // Bind refresh admission to the current preparation lifetime.
        long ownership;
        CancellationToken ownershipToken;
        lock (_gate)
        {
            ownership = _preparationOwnership;
            ownershipToken = _preparationOwnerLifetime.Token;
        }

        // Serialize document publication with other generation transitions.
        using var refreshLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _engineLifetime.Token, ownershipToken);
        await _transition.WaitAsync(refreshLifetime.Token);
        try
        {
            lock (_gate)
            {
                // Reject refresh admission after its owner was retired.
                if (ownership != _preparationOwnership)
                {
                    throw new InvalidOperationException("The semantic preparation owner changed before refresh admission.");
                }
            }

            return await RefreshDocumentsCoreAsync(documents, addition, ownership, refreshLifetime.Token);
        }
        finally
        {
            _transition.Release();
        }
    }

    private async Task<SemanticLoadResult> RefreshDocumentsCoreAsync(
        IReadOnlyList<SemanticDocumentRefresh> documents,
        ProjectSourceAddition? addition,
        long ownership,
        CancellationToken cancellationToken)
    {
        // Capture the active solution before validating immutable replacements.
        ArgumentNullException.ThrowIfNull(documents);
        cancellationToken.ThrowIfCancellationRequested();
        SemanticCompilationCoordinator? previousPreparation;
        lock (_gate)
        {
            previousPreparation = _preparation;
        }

        Solution solution;
        HashSet<ProjectId> compiledProjects;
        IReadOnlyList<SemanticProjectInfo> projects;
        SemanticLoadRequest request;
        SemanticConfidenceLevel confidence;
        long generation;
        lock (_gate)
        {
            solution = _solution
                ?? throw new InvalidOperationException("No compiler-aware semantic solution has been loaded.");
            request = _lastRequest
                ?? throw new InvalidOperationException("No semantic solution has been loaded.");
        }

        // Require project membership evidence from the current solution owner.
        if (addition is not null && (addition.Ownership != ownership || !ReferenceEquals(addition.Base, solution)))
        {
            throw new InvalidOperationException("The project membership evidence belongs to an obsolete solution.");
        }

        // Build and validate immutable document replacements before retiring the current preparation owner.
        var replacement = addition?.Replacement ?? solution;

        // Overlay each admitted source document on the replacement snapshot.
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(document.Path);
            var documentIds = replacement.GetDocumentIdsWithFilePath(fullPath);

            // Require an existing repository-local C# document.
            if (!IsPathWithinRoot(fullPath, request.RepositoryPath)
                || !IsCSharpSourcePath(fullPath)
                || documentIds.Length == 0)
            {
                throw new InvalidOperationException(
                    "Incremental semantic refresh requires an existing loaded C# document.");
            }

            // Update all linked identities for this physical source file.
            foreach (var documentId in documentIds)
            {
                replacement = replacement.WithDocumentText(
                    documentId,
                    SourceText.From(document.Text, Encoding.UTF8),
                    PreservationMode.PreserveIdentity);
            }
        }

        // Validate replacement inputs before obsoleting useful shared work.
        lock (_gate)
        {
            // Reject replacement inputs if their owner changed during validation.
            if (ownership != _preparationOwnership)
            {
                throw new InvalidOperationException("The semantic preparation owner changed during refresh validation.");
            }

            // Reuse an exact validated edit candidate when every endpoint matches.
            if (addition is null && _editCandidate is { Promotable: true } candidate && ReferenceEquals(candidate.Base, solution)
                && candidate.Endpoints.Count == documents.Count
                && documents.All(document => candidate.Endpoints.TryGetValue(Path.GetFullPath(document.Path), out var identity)
                    && identity.Equals(document.ContentIdentity, StringComparison.OrdinalIgnoreCase)))
            {
                replacement = candidate.Solution;
            }

            previousPreparation?.Abort();
        }

        // Drain preparation retired by source replacement.
        if (previousPreparation is not null)
        {
            await previousPreparation.DisposeAsync();
        }

        lock (_gate)
        {
            // Require the same owner and source after preparation cleanup.
            if (ownership != _preparationOwnership || !ReferenceEquals(_solution, solution))
            {
                throw new InvalidOperationException("The semantic solution changed during refresh validation.");
            }

            compiledProjects = [.. _compiledProjects];
            projects = _projects.ToArray();
            confidence = _confidence;
            generation = _generation;
        }

        // Text replacement preserves evaluated project coverage. Roslyn invalidates dependent
        // compilations in the immutable solution and materializes them when a query or explicit
        // validation needs them; publishing source must not compile the downstream graph.
        var preparation = CreatePreparationCoordinator(replacement, compiledProjects);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                // Reject publication if source or generation changed during preparation.
                if (ownership != _preparationOwnership || _generation != generation || !ReferenceEquals(_solution, solution))
                {
                    throw new InvalidOperationException("The semantic workspace changed while refresh was being prepared.");
                }

                // Incremental replacement retains the lifecycle owner's outstanding publication barrier.
                if (addition is not null)
                {
                    // Update import evidence only for a retained compiler workspace.
                    if (_workspace is { } workspace)
                    {
                        // Install verified import inputs supplied by the source addition.
                        if (addition.Inputs is { } inputs)
                        {
                            _resolvedImportBaselines.AddOrUpdate(workspace, inputs);
                        }

                        // Remove reuse evidence when no verified import inputs remain.
                        else
                        {
                            _resolvedImportBaselines.Remove(workspace);
                        }
                    }

                    // Invalidate cached input scopes after graph verification.
                    if (addition.GraphVerified)
                    {
                        _projectInputScopes.Clear();
                    }

                    _refreshInventory = _refreshInventory with { SourceDocuments = addition.SourcePaths };
                }

                _solution = replacement;
                _preparation = preparation;
                _generation++;
                _solutionGeneration = _generation;

                // Reconcile retained edit analysis with the published replacement.
                if (_editCandidate is { } candidate)
                {
                    // Promote analysis when its exact candidate became authoritative.
                    if (ReferenceEquals(replacement, candidate.Solution))
                    {
                        candidate.Result = candidate.Result with { CommittedGeneration = _solutionGeneration, CandidateReused = true, Revision = candidate.Result.Revision + 1 };
                        Interlocked.Increment(ref _editCandidatePromotions);
                        SemanticLoadMetrics.EditCandidatePromotions.Add(1);
                        candidate.Promotion.TrySetResult();
                    }

                    // Retire analysis for a candidate that was not published.
                    else
                    {
                        candidate.ScopedProjectRefresh = addition is null ? null : new(_solutionGeneration, addition.ChangedProjects);
                        candidate.Result = candidate.Result with { Obsolete = true, Pending = false, Revision = candidate.Result.Revision + 1 };
                        candidate.Cancel();
                    }
                }
            }
        }
        catch
        {
            await preparation.DisposeAsync();
            SemanticCompilationCoordinator? recovered;
            lock (_gate)
            {
                recovered = ownership == _preparationOwnership ? CreatePreparationCoordinator(solution, compiledProjects) : null;

                // Restore preparation only while the failed refresh still owns the state.
                if (recovered is not null)
                {
                    _preparation = recovered;

                    // Resume recovered warming only after initial publication.
                    if (_allowPreparationEvents)
                    {
                        recovered.Warm(RankReadinessProjects(solution, request.SolutionPath));
                        _warmObservation = ObserveWarmAsync(recovered);
                    }
                }
            }

            throw;
        }

        // Resume background coverage after the replacement is installed.
        lock (_gate)
        {
            // Resume replacement warming only after initial publication.
            if (_allowPreparationEvents)
            {
                preparation.Warm(RankReadinessProjects(replacement, request.SolutionPath));
                _warmObservation = ObserveWarmAsync(preparation);
            }
        }

        return new SemanticLoadResult(request.WorkspaceId, confidence, projects, []);
    }

    /// <summary>Gets normalized paths for the currently loaded source documents.</summary>
    public IReadOnlySet<string> GetLoadedDocumentPaths()
    {
        // Return document paths admitted by the current load request.
        lock (_gate)
        {
            // Return an empty inventory when no loaded source policy exists.
            if (_solution is null || _lastRequest is null)
            {
                return new HashSet<string>(StringComparerForCurrentPlatform());
            }

            return GetTextDocumentPaths(
                _solution.Projects.SelectMany(project => project.Documents),
                _lastRequest);
        }
    }

    /// <summary>Gets the exact Roslyn document inventory used for refresh classification.</summary>
    public SemanticRefreshInventory GetRefreshInventory()
    {
        lock (_gate)
        {
            return _refreshInventory;
        }
    }

    /// <summary>Captures current loaded source text identities for refresh no-op suppression.</summary>
    public Task<IReadOnlyList<SemanticDocumentRefresh>> GetLoadedDocumentsAsync(
        CancellationToken cancellationToken = default)
    {
        return GetLoadedDocumentsAsync(retainText: true, cancellationToken);
    }

    /// <summary>Captures identities without retaining decoded content when reconciliation only needs hashes.</summary>
    internal Task<IReadOnlyList<SemanticDocumentRefresh>> GetLoadedDocumentsAsync(
        bool retainText,
        CancellationToken cancellationToken)
    {
        // Capture the solution and policy used to select refresh inputs.
        Solution? solution;
        SemanticLoadRequest? request;
        lock (_gate)
        {
            solution = _solution;
            request = _lastRequest;
        }

        // Return no documents when a loaded snapshot is unavailable.
        if (solution is null || request is null)
        {
            return Task.FromResult<IReadOnlyList<SemanticDocumentRefresh>>([]);
        }

        return RunSnapshotOperationAsync<IReadOnlyList<SemanticDocumentRefresh>>(
            solution,
            async token =>
            {
                // Read each physical input once with bounded file-read concurrency.
                var documents = solution.Projects
                    .SelectMany(project => project.Documents
                        .Where(document => IsSemanticRefreshInputPathAllowed(document.FilePath, request))
                        .Cast<TextDocument>()
                        .Concat(project.AdditionalDocuments
                            .Where(document => IsSemanticRefreshInputPathAllowed(document.FilePath, request)))
                        .Concat(project.AnalyzerConfigDocuments
                            .Where(document => IsSemanticRefreshInputPathAllowed(document.FilePath, request))))
                    .GroupBy(
                        document => Path.GetFullPath(document.FilePath ?? string.Empty),
                        StringComparerForCurrentPlatform())
                    .Select(group => group.First())
                    .ToArray();
                var captured = new SemanticDocumentRefresh[documents.Length];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, documents.Length),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = _resourceLimits.MaximumConcurrentFileReads,
                        CancellationToken = token,
                    },
                    async (index, readToken) =>
                    {
                        var document = documents[index];
                        var text = await document.GetTextAsync(readToken);
                        var content = retainText ? text.ToString() : string.Empty;
                        var identity = SemanticTextIdentity.Compute(text, readToken);
                        captured[index] = new SemanticDocumentRefresh(
                            Path.GetFullPath(document.FilePath ?? string.Empty),
                            content,
                            identity);
                    });
                return captured;
            },
            cancellationToken);
    }

    /// <summary>Gets fast compiler diagnostics from the loaded Roslyn solution.</summary>
    public async Task<IReadOnlyList<Threadsmith.Core.Diagnostic>> GetDiagnosticsAsync(
        IReadOnlyList<string> projectPaths,
        IReadOnlyList<string> changedFiles,
        CancellationToken cancellationToken = default)
    {
        // Prepare the requested projects or the full loaded solution.
        ArgumentNullException.ThrowIfNull(projectPaths);
        ArgumentNullException.ThrowIfNull(changedFiles);
        SemanticPreparationReceipt? preparedSolution = null;

        // Prepare global coverage when no narrower project selection is supplied.
        if (projectPaths.Count == 0)
        {
            preparedSolution = await EnsurePreparedAsync(null, "diagnostics", requireSuccess: true, cancellationToken);
        }

        // Prepare only the project scopes requested by the caller.
        else
        {
            // Require a consistent prepared snapshot across all scopes.
            foreach (var projectPath in projectPaths)
            {
                var current = await EnsurePreparedAsync(projectPath, "diagnostics", requireSuccess: true, cancellationToken);

                // Reject diagnostic preparation that spans different source snapshots.
                if (preparedSolution is not null && preparedSolution != current)
                {
                    throw new InvalidOperationException("The semantic solution changed during diagnostic preparation.");
                }

                preparedSolution = current;
            }
        }

        // Refresh diagnostic inputs without publishing replacement source state.
        (var solution, var compiledProjects, var confidence, var repositoryPath) =
            CaptureSemanticState(preparedSolution);
        var pathComparer = StringComparerForCurrentPlatform();
        var requestedPaths = new HashSet<string>(
            projectPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath),
            pathComparer);
        var refreshPaths = changedFiles.Concat(GetDiagnosticRefreshPaths(solution, compiledProjects, requestedPaths));
        return await RunPreparedOperationAsync<IReadOnlyList<Threadsmith.Core.Diagnostic>>(
            preparedSolution,
            async token =>
            {
                // Project diagnostics only from admitted compiled projects.
                var diagnosticSolution = await RefreshChangedDocumentsAsync(solution, refreshPaths, repositoryPath, token);
                var diagnostics = new List<Threadsmith.Core.Diagnostic>();
                SemanticLocationContext? context = null;

                // Collect compiler diagnostics for eligible project instances.
                foreach (var project in diagnosticSolution.Projects)
                {
                    token.ThrowIfCancellationRequested();

                    // Skip projects without proven compilation coverage.
                    if (!compiledProjects.Contains(project.Id))
                    {
                        continue;
                    }

                    var projectPath = project.FilePath is null ? null : Path.GetFullPath(project.FilePath);

                    // Exclude projects outside an explicit diagnostic selection.
                    if (requestedPaths.Count > 0
                        && (projectPath is null || !requestedPaths.Contains(projectPath)))
                    {
                        continue;
                    }

                    var compilation = await project.GetCompilationAsync(token);

                    // Skip project instances that cannot supply a compilation.
                    if (compilation is null)
                    {
                        continue;
                    }

                    context ??= CreateLocationContext(diagnosticSolution);
                    var targetFramework = project.FilePath is { } filePath
                        && context.TargetFrameworks.TryGetValue(filePath, out var framework)
                            ? framework
                            : string.Empty;

                    // Convert each compiler diagnostic into host-owned evidence.
                    foreach (var diagnostic in compilation.GetDiagnostics(token))
                    {
                        var location = diagnostic.Location == Location.None
                            ? null
                            : CreateLocation(diagnosticSolution, diagnostic.Location, context);
                        var relativeFile = location?.FilePath is null
                            ? null
                            : Path.GetRelativePath(repositoryPath, location.FilePath).Replace('\\', '/');
                        var range = location?.Range;
                        var message = diagnostic.GetMessage();
                        diagnostics.Add(new Threadsmith.Core.Diagnostic
                        {
                            Id = string.Join(
                                ':',
                                diagnostic.Id,
                                project.Name,
                                relativeFile ?? string.Empty,
                                range?.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                                range?.StartColumn.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                                message),
                            Code = diagnostic.Id,
                            Severity = diagnostic.Severity switch
                            {
                                Microsoft.CodeAnalysis.DiagnosticSeverity.Error => Threadsmith.Core.DiagnosticSeverity.Error,
                                Microsoft.CodeAnalysis.DiagnosticSeverity.Warning => Threadsmith.Core.DiagnosticSeverity.Warning,
                                _ => Threadsmith.Core.DiagnosticSeverity.Info,
                            },
                            Project = project.Name,
                            TargetFramework = targetFramework,
                            File = relativeFile,
                            Range = range,
                            Message = message,
                            Confidence = confidence,
                        });
                    }
                }

                return diagnostics;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Stop admission before detaching owned compiler state.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _engineLifetime.CancelAsync();

        // Finish resource cleanup even after the engine lifetime is cancelled.
        await _transition.WaitAsync(CancellationToken.None);
        SemanticCompilationCoordinator? preparation;
        MSBuildWorkspace? workspace;
        lock (_gate)
        {
            preparation = _preparation;
            _preparation = null;
            _initialPublication.TrySetCanceled(CancellationToken.None);
            workspace = _workspace;
            _workspace = null;
            _solution = null;
            _refreshInventory = EmptyRefreshInventory;
            _compiledProjects = [];
            _editCandidate?.Cancel();
        }

        // Drain detached preparation before releasing compiler resources.
        if (preparation is not null)
        {
            await preparation.DisposeAsync();
        }

        // Join terminal warming before retiring the workspace and ownership lifetime.
#pragma warning disable VSTHRD003 // The engine owns its terminal warming observation.
        await _warmObservation;
#pragma warning restore VSTHRD003
        RetireCompilerWorkspace(workspace);
        _preparationOwnerLifetime.Dispose();
        _transition.Release();
    }

    /// <summary>Captures semantic readiness before deciding whether code_explore can return source.</summary>
    internal CodeExploreReadinessSnapshot CaptureCodeExploreReadinessSnapshot()
    {
        // Capture source identity and coverage without starting compiler work.
        lock (_gate)
        {
            return new CodeExploreReadinessSnapshot(
                _solution,
                _compiledProjects.ToHashSet(),
                _confidence,
                _lastRequest?.RepositoryPath,
                _lastRequest?.SolutionPath,
                _generation,
                _solutionGeneration);
        }
    }

    /// <summary>Captures immutable Roslyn references for one fenced advanced semantic query.</summary>
    internal AdvancedSemanticSnapshot CaptureAdvancedSnapshot(SemanticPreparationReceipt? preparedSolution = null)
    {
        // Require compiler coverage and load policy before admitting a snapshot.
        lock (_gate)
        {
            CheckPreparedSolution(preparedSolution);

            // Require a loaded compiler snapshot for advanced queries.
            if (_confidence < SemanticConfidenceLevel.PartialCompilation
                || _solution is null
                || _lastRequest is null)
            {
                throw new InvalidOperationException(
                    $"Advanced semantic queries require PartialCompilation; current confidence is {_confidence}.");
            }

            return new AdvancedSemanticSnapshot(
                _solution,
                _compiledProjects.ToHashSet(),
                _confidence,
                _lastRequest.RepositoryPath,
                _lastRequest.SolutionPath,
                _generation);
        }
    }

    /// <summary>Returns whether a captured advanced-query generation is still current.</summary>
    internal bool IsCurrentGeneration(long generation)
    {
        lock (_gate)
        {
            // Coverage promotion does not change immutable source identity. Source replacements reset the floor.
            return _disposed == 0
                && generation >= _solutionGeneration && generation <= _generation;
        }
    }

    /// <summary>Captures immutable Roslyn references for one serialized semantic mutation turn.</summary>
    internal SemanticMutationSnapshot CaptureMutationSnapshot(SemanticPreparationReceipt? preparedSolution = null)
    {
        // Fence mutation evidence to the current prepared source generation.
        lock (_gate)
        {
            CheckPreparedSolution(preparedSolution);

            // Require loaded compiler evidence before a semantic mutation.
            if (_confidence < SemanticConfidenceLevel.PartialCompilation
                || _solution is null
                || _lastRequest is null)
            {
                throw new InvalidOperationException(
                    $"Semantic mutations require PartialCompilation; current confidence is {_confidence}. "
                    + "Restore the repository with the selected SDK or propose an explicitly approved text patch.");
            }

            return new SemanticMutationSnapshot(
                _solution,
                _compiledProjects.ToHashSet(),
                _confidence,
                _lastRequest.RepositoryPath,
                _generation);
        }
    }

    /// <summary>Rejects mutation results computed against superseded or disposed semantic inputs.</summary>
    internal void EnsureMutationSnapshotCurrent(SemanticMutationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // Reject mutation evidence after its source generation changed.
        if (!IsCurrentGeneration(snapshot.Generation))
        {
            throw new InvalidOperationException("Semantic inputs changed while the mutation was being computed. Read current semantic evidence before retrying.");
        }
    }

    private static IReadOnlySet<string> GetTextDocumentPaths(
        IEnumerable<TextDocument> documents,
        SemanticLoadRequest request)
    {
        return documents
            .Select(document => document.FilePath)
            .Where(path => IsSemanticInputPathAllowed(path, request))
            .Select(path => Path.GetFullPath(path ?? string.Empty))
            .ToHashSet(StringComparerForCurrentPlatform());
    }

    private static SemanticRefreshInventory CreateRefreshInventory(
        Solution? solution,
        SemanticLoadRequest request,
        CancellationToken cancellationToken)
    {
        // Use an empty refresh inventory when no compiler solution exists.
        if (solution is null)
        {
            return EmptyRefreshInventory;
        }

        // Membership belongs to this solution publication. Callbacks only look up paths;
        // filesystem safety is revalidated at the boundary that actually reads an input.
        return new SemanticRefreshInventory(
            GetRefreshDocumentPaths(solution.Projects.SelectMany(project => project.Documents), request, cancellationToken),
            GetRefreshDocumentPaths(solution.Projects.SelectMany(project => project.AdditionalDocuments), request, cancellationToken),
            GetRefreshDocumentPaths(solution.Projects.SelectMany(project => project.AnalyzerConfigDocuments), request, cancellationToken),
            GetReferencePaths(solution, request, cancellationToken));
    }

    private static IReadOnlySet<string> GetRefreshDocumentPaths(
        IEnumerable<TextDocument> documents,
        SemanticLoadRequest request,
        CancellationToken cancellationToken)
    {
        // Freeze admitted document membership for refresh classification.
        var paths = new HashSet<string>(StringComparerForCurrentPlatform());

        // Include only documents admitted for refresh classification.
        foreach (var path in documents.Select(document => document.FilePath))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Retain the normalized path only after policy admission.
            if (IsSemanticRefreshInputPathAllowed(path, request))
            {
                paths.Add(Path.GetFullPath(path ?? string.Empty));
            }
        }

        return paths.ToFrozenSet(StringComparerForCurrentPlatform());
    }

    private static IReadOnlySet<string> GetReferencePaths(
        Solution solution,
        SemanticLoadRequest request,
        CancellationToken cancellationToken)
    {
        // Track admitted analyzer and metadata reference paths.
        var paths = new HashSet<string>(StringComparerForCurrentPlatform());

        // Inspect analyzer and metadata reference paths across loaded projects.
        foreach (var path in solution.Projects
            .SelectMany(project => project.AnalyzerReferences
                .Select(reference => reference.FullPath)
                .Concat(project.MetadataReferences
                    .OfType<PortableExecutableReference>()
                    .Select(reference => reference.FilePath))))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Retain only reference paths admitted by repository policy.
            if (IsSemanticInputPathAllowed(path, request))
            {
                paths.Add(Path.GetFullPath(path ?? string.Empty));
            }
        }

        return paths.ToFrozenSet(StringComparerForCurrentPlatform());
    }

    private static Dictionary<string, DocumentId[]> CreateDocumentsByPath(Solution solution)
    {
        // Preserve linked document identities for each physical source path.
        var comparer = StringComparerForCurrentPlatform();
        return solution.Projects
            .SelectMany(project => project.Documents)
            .Where(document => !string.IsNullOrWhiteSpace(document.FilePath))
            .GroupBy(document => Path.GetFullPath(document.FilePath ?? string.Empty), comparer)
            .ToDictionary(
                group => group.Key,
                group => group.Select(document => document.Id).ToArray(),
                comparer);
    }

    private static string ToRepositoryRelativePath(string repositoryPath, string fullPath)
    {
        var relative = Path.GetRelativePath(repositoryPath, fullPath);
        return relative.Equals("..", StringComparison.Ordinal)
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathRooted(relative)
                ? fullPath
                : relative.Replace('\\', '/');
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static StringComparer StringComparerForCurrentPlatform()
    {
        return OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
    }

    private static bool IsDirectProjectSelection(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathWithinRoot(string path, string root)
    {
        return path.Equals(root, PathComparison)
                || path.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
    }

    private static bool IsRepositoryLocalSemanticInputRejected(
        string? path,
        SemanticLoadRequest request)
    {
        // Reject invalid local inputs without rejecting external references.
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            return IsPathWithinRoot(fullPath, request.RepositoryPath)
                && !IsSemanticInputPathAllowed(fullPath, request);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return true;
        }
    }

    private static bool IsSemanticInputPathAllowed(
        string? path,
        SemanticLoadRequest request)
    {
        // Normalize the path before checking repository confinement.
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return false;
        }

        // Reject semantic inputs outside the repository root.
        if (!IsPathWithinRoot(fullPath, request.RepositoryPath))
        {
            return false;
        }

        // Reject reparse traversal and configured prohibited paths.
        if (SemanticPathSafety.HasReparseComponent(request.RepositoryPath, fullPath))
        {
            return false;
        }

        var relativePath = Path.GetRelativePath(request.RepositoryPath, fullPath)
            .Replace(Path.DirectorySeparatorChar, '/');
        return !RepositoryPathPolicy.IsProhibited(
            relativePath,
            request.ProhibitedPaths ?? [],
            request.RepositoryPath);
    }

    private static bool IsSemanticRefreshInputPathAllowed(
        string? path,
        SemanticLoadRequest request)
    {
        // Exclude generated refresh inputs after ordinary path-policy admission.
        if (!IsSemanticInputPathAllowed(path, request))
        {
            return false;
        }

        return !SemanticRefreshPathPolicy.IsIgnoredGeneratedDocument(
            request.RepositoryPath,
            Path.GetFullPath(path ?? string.Empty));
    }

    private static SemanticProjectInfo ReadProjectInfo(string projectPath)
    {
        // Read declared frameworks and references without evaluating MSBuild.
        var document = XDocument.Load(projectPath, LoadOptions.None);
        string[] frameworks =
        [
            .. document.Descendants()
                .Where(element => element.Name.LocalName is "TargetFramework" or "TargetFrameworks")
                .SelectMany(element => element.Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                .Select(value => value.Trim())
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        string[] projectReferences =
        [
            .. document.Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value ?? string.Empty),
        ];
        string[] packageReferences =
        [
            .. document.Descendants()
                .Where(element => element.Name.LocalName == "PackageReference")
                .Select(element => element.Attribute("Include")?.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value ?? string.Empty),
        ];
        return new SemanticProjectInfo(
            Path.GetFileNameWithoutExtension(projectPath),
            projectPath,
            frameworks,
            SemanticConfidenceLevel.TextOnly,
            projectReferences,
            packageReferences);
    }

    private static SemanticSymbolIdentity CreateIdentity(ISymbol symbol)
    {
        var id = symbol.GetDocumentationCommentId()
            ?? $"{symbol.Kind}:{symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
        return new SemanticSymbolIdentity(
            id,
            symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            symbol.Kind.ToString());
    }

    private static SemanticLocationContext CreateLocationContext(Solution solution)
    {
        // Cache linked-file counts and framework metadata for location projection.
        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var documentCounts = solution.Projects
            .SelectMany(project => project.Documents)
            .Where(document => !string.IsNullOrWhiteSpace(document.FilePath))
            .GroupBy(document => document.FilePath ?? string.Empty, pathComparer)
            .ToDictionary(group => group.Key, group => group.Count(), pathComparer);
        var targetFrameworks = solution.Projects
            .Where(project => project.FilePath is not null && File.Exists(project.FilePath))
            .GroupBy(project => project.FilePath ?? string.Empty, pathComparer)
            .ToDictionary(
                group => group.Key,
                group => ReadProjectInfo(group.Key).TargetFrameworks is [var framework, ..] ? framework ?? string.Empty : string.Empty,
                pathComparer);
        return new SemanticLocationContext(documentCounts, targetFrameworks);
    }

    private static SemanticSourceLocation? CreateLocation(
        Solution solution,
        Location location,
        SemanticLocationContext context)
    {
        // Ignore locations that have no loaded source document.
        if (!location.IsInSource || location.SourceTree is null)
        {
            return null;
        }

        var document = solution.GetDocument(location.SourceTree);

        // Ignore source trees that have no loaded document.
        if (document is null)
        {
            return null;
        }

        // Project source coordinates and linked/generated status into host-owned data.
        var lineSpan = location.GetLineSpan();
        var filePath = document.FilePath ?? lineSpan.Path;
        var targetFramework = document.Project.FilePath is { } projectPath
            && context.TargetFrameworks.TryGetValue(projectPath, out var framework)
                ? framework
                : string.Empty;
        var linked = context.DocumentCounts.TryGetValue(filePath, out var count) && count > 1;
        return new SemanticSourceLocation(
            document.Project.Name,
            targetFramework,
            filePath,
            new SourceRange(
                lineSpan.StartLinePosition.Line + 1,
                lineSpan.StartLinePosition.Character + 1,
                lineSpan.EndLinePosition.Line + 1,
                lineSpan.EndLinePosition.Character + 1),
            IsGeneratedPath(filePath),
            linked);
    }

    private static bool IsGeneratedPath(string path)
    {
        return path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
                || path.Contains(
                    $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ISymbol> ResolveSymbolAsync(
        Solution solution,
        string symbolId,
        CancellationToken cancellationToken)
    {
        // Resolve the stable declaration identity from loaded compilations.
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync(cancellationToken);

            // Skip projects that cannot resolve declaration identities.
            if (compilation is null)
            {
                continue;
            }

            var symbol = DocumentationCommentId.GetFirstSymbolForDeclarationId(symbolId, compilation);

            // Return the first compiler-resolved declaration for the stable identity.
            if (symbol is not null)
            {
                return symbol;
            }
        }

        throw new KeyNotFoundException($"Semantic symbol '{symbolId}' is not loaded.");
    }

    private (Solution Solution, HashSet<ProjectId> CompiledProjects, SemanticConfidenceLevel Confidence, string RepositoryPath)
        CaptureSemanticState(SemanticPreparationReceipt? preparedSolution = null)
    {
        // Validate prepared-solution currency before capturing search state.
        lock (_gate)
        {
            CheckPreparedSolution(preparedSolution);

            // Require a loaded compiled snapshot before semantic search.
            if (_confidence < SemanticConfidenceLevel.PartialCompilation || _solution is null || _lastRequest is null)
            {
                throw new InvalidOperationException(
                    $"Semantic search requires PartialCompilation; current confidence is {_confidence}.");
            }

            return (_solution, [.. _compiledProjects], _confidence, _lastRequest.RepositoryPath);
        }
    }

    private static IEnumerable<string> GetDiagnosticRefreshPaths(
        Solution solution,
        IReadOnlySet<ProjectId> compiledProjects,
        IReadOnlySet<string> requestedProjectPaths)
    {
        // Refresh source only for the compiled projects selected for diagnostics.
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(compiledProjects);
        ArgumentNullException.ThrowIfNull(requestedProjectPaths);

        return solution.Projects
            .Where(project => compiledProjects.Contains(project.Id) && (requestedProjectPaths.Count == 0
                || (project.FilePath is not null
                    && requestedProjectPaths.Contains(Path.GetFullPath(project.FilePath)))))
            .SelectMany(project => project.Documents)
            .Select(document => document.FilePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path ?? string.Empty));
    }

    private static async Task<Solution> RefreshChangedDocumentsAsync(
        Solution solution,
        IEnumerable<string> changedFiles,
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        // Normalize and deduplicate repository-local diagnostic inputs.
        var comparer = StringComparerForCurrentPlatform();
        string[] normalizedPaths =
        [
            .. changedFiles
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.IsPathRooted(path)
                    ? Path.GetFullPath(path)
                    : Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar), repositoryPath))
                .Where(path => IsPathWithinRoot(path, repositoryPath))
                .Distinct(comparer),
        ];

        // Keep the original snapshot when no local diagnostic inputs changed.
        if (normalizedPaths.Length == 0)
        {
            return solution;
        }

        var documentsByPath = CreateDocumentsByPath(solution);

        // Overlay changed, removed, and new documents without publishing state.
        var refreshed = solution;

        // Apply each changed physical source path to the diagnostic overlay.
        foreach (var changedPath in normalizedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            documentsByPath.TryGetValue(changedPath, out var documentIds);
            SourceText? sourceText = null;

            // Read current text only for existing C# inputs.
            if (File.Exists(changedPath) && IsCSharpSourcePath(changedPath))
            {
                var existingDocument = documentIds is { Length: > 0 } ? solution.GetDocument(documentIds[0]) : null;
                var existingText = existingDocument is null ? null : await existingDocument.GetTextAsync(cancellationToken);
                sourceText = await SemanticDiagnosticTextReader.ReadAsync(changedPath, existingText, cancellationToken);
            }

            // Update or remove all loaded identities for an existing path.
            if (documentIds is not null)
            {
                // Replace text for a source file that still exists.
                if (sourceText is not null)
                {
                    // Update each linked document unless its content is unchanged.
                    foreach (var documentId in documentIds)
                    {
                        var document = refreshed.GetDocument(documentId);

                        // Preserve unchanged document text and identity.
                        if (document is not null
                            && (await document.GetTextAsync(cancellationToken)).ContentEquals(sourceText))
                        {
                            continue;
                        }

                        refreshed = refreshed.WithDocumentText(
                            documentId,
                            sourceText,
                            PreservationMode.PreserveIdentity);
                    }
                }

                // Remove loaded documents when the physical source is unavailable.
                else
                {
                    // Remove every linked identity for this physical path.
                    foreach (var documentId in documentIds)
                    {
                        refreshed = refreshed.RemoveDocument(documentId);
                    }
                }

                continue;
            }

            // Do not add a new document without current source text.
            if (sourceText is null)
            {
                continue;
            }

            // Add new source to each project that contains its physical path.
            foreach (var project in FindContainingProjects(refreshed, changedPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                refreshed = refreshed.AddDocument(
                    DocumentId.CreateNewId(project.Id),
                    Path.GetFileName(changedPath),
                    sourceText,
                    GetDocumentFolders(project.FilePath, changedPath),
                    changedPath);
            }
        }

        // Diagnostic overlays do not publish source state. The refresh coordinator owns replacement generations.
        return refreshed;
    }

    private static bool IsCSharpSourcePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<Project> FindContainingProjects(Solution solution, string sourcePath)
    {
        // Select projects whose physical folder contains the new source file.
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        return
        [
            .. solution.Projects.Where(project =>
            {
                // Skip projects without a physical project directory.
                if (project.FilePath is null)
                {
                    return false;
                }

                var projectDirectory = Path.GetDirectoryName(project.FilePath);
                return !string.IsNullOrWhiteSpace(projectDirectory)
                    && IsPathWithinRoot(sourcePath, Path.GetFullPath(projectDirectory));
            }),
        ];
    }

    private static IReadOnlyList<string> GetDocumentFolders(string? projectPath, string sourcePath)
    {
        // Preserve relative folders only for source inside the project directory.
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return [];
        }

        var projectDirectory = Path.GetDirectoryName(projectPath);
        var sourceDirectory = Path.GetDirectoryName(sourcePath);

        // Require both directories before calculating source folders.
        if (string.IsNullOrWhiteSpace(projectDirectory)
            || string.IsNullOrWhiteSpace(sourceDirectory))
        {
            return [];
        }

        var relativeDirectory = Path.GetRelativePath(projectDirectory, sourceDirectory);

        // Omit folders for the project root and paths outside the project.
        if (relativeDirectory == "."
            || relativeDirectory.StartsWith("..", StringComparison.Ordinal))
        {
            return [];
        }

        return
        [
            .. relativeDirectory.Split(
                Path.DirectorySeparatorChar,
                StringSplitOptions.RemoveEmptyEntries),
        ];
    }

    private async Task<SemanticLoadTimings> ReplaceStateAsync(
        Solution? solution,
        MSBuildWorkspace? workspace,
        HashSet<ProjectId> compiledProjects,
        IReadOnlyList<SemanticProjectInfo> projects,
        SemanticConfidenceLevel confidence,
        SemanticLoadRequest request,
        SemanticLoadMeasurementState measurement,
        long ownership,
        bool publishLoadCompleted,
        bool publishConfidenceChanged,
        CancellationToken cancellationToken,
        Action? stateCommitted = null,
        IReadOnlyDictionary<string, ImmutableArray<SemanticRestoreInput>>? restoreInputs = null)
    {
        // Carry recovery inputs into metadata-only publication when graph opening failed.
        cancellationToken.ThrowIfCancellationRequested();
        var refreshInventory = CreateRefreshInventory(solution, request, cancellationToken);

        // Retain captured restore inputs in the replacement inventory.
        if (restoreInputs is not null)
        {
            refreshInventory = refreshInventory with { RestoreInputs = restoreInputs };
        }

        // Replace preparation and semantic state under the shared publication barrier.
        MSBuildWorkspace? previousWorkspace;
        SemanticCompilationCoordinator? previousPreparation;
        SemanticConfidenceLevel previousConfidence;
        await _preparationPublication.WaitAsync(cancellationToken);

        try
        {
            lock (_gate)
            {
                // Reject metadata publication from a retired preparation owner.
                if (ownership != _preparationOwnership)
                {
                    throw new InvalidOperationException("The semantic preparation owner changed before metadata publication.");
                }

                previousWorkspace = _workspace;
                previousPreparation = _preparation;
                previousPreparation?.Abort();
                _preparation = null;
                _pendingInitialResult = null;

                // Retire the publication barrier independently of the refresh caller.
                _initialPublication.TrySetCanceled(CancellationToken.None);
                previousConfidence = _confidence;
                _workspace = workspace;
                _solution = solution;
                ResetEditAnalysisInputs();
                _refreshInventory = refreshInventory;
                _compiledProjects = compiledProjects;
                _projects = projects;
                _confidence = confidence;
                _lastRequest = request;
                _generation++;
                _solutionGeneration = _generation;
                stateCommitted?.Invoke();
            }
        }
        finally
        {
            _preparationPublication.Release();
        }

        // Drain preparation retired by metadata replacement.
        if (previousPreparation is not null)
        {
            await previousPreparation.DisposeAsync();
        }

        // Retire the old workspace when replacement changed its identity.
        if (!ReferenceEquals(previousWorkspace, workspace))
        {
            RetireCompilerWorkspace(previousWorkspace);
        }

        // Publish lifecycle events after replacement state and cleanup are complete.
        var timings = measurement.CaptureTimings();

        // Publish confidence only when requested and changed.
        if (publishConfidenceChanged && previousConfidence != confidence)
        {
            await _events.PublishAsync(
                new SemanticConfidenceChanged(
                    request.SessionId,
                    DateTimeOffset.UtcNow,
                    confidence.ToString()),
                cancellationToken);
        }

        // Publish initial-load completion when this replacement owns the lifecycle.
        if (publishLoadCompleted)
        {
            await _events.PublishAsync(
                new SemanticLoadCompleted(
                    request.SessionId,
                    DateTimeOffset.UtcNow,
                    request.WorkspaceId,
                    confidence.ToString())
                { Timings = timings },
                cancellationToken);
        }

        return timings;
    }

#pragma warning restore SA1202
    private static void AddSlowProjectSample(
        List<ProjectCompilationSample> samples,
        string projectName,
        TimeSpan duration)
    {
        samples.Add(new ProjectCompilationSample(projectName, duration));
        samples.Sort(static (left, right) => right.Duration.CompareTo(left.Duration));

        // Keep only the bounded set of slowest project samples.
        if (samples.Count > MaximumSlowProjectSamples)
        {
            samples.RemoveAt(samples.Count - 1);
        }
    }

    private static string GetInformationalVersion(Assembly assembly)
    {
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }

    private static string SanitizeProjectName(string projectName)
    {
        // Bound project labels and remove characters unsuitable for diagnostic summaries.
        const int maximumLength = 64;
        var length = Math.Min(projectName.Length, maximumLength);
        var sanitized = new StringBuilder(length);

        // Replace unsupported characters in the bounded project label.
        for (var index = 0; index < length; index++)
        {
            var character = projectName[index];
            sanitized.Append(char.IsLetterOrDigit(character) || character is '.' or '-' or '_'
                ? character
                : '_');
        }

        return sanitized.ToString();
    }

    private static IReadOnlyList<string> ValidateAnalyzerReferences(
        Project project,
        HashSet<object> validatedReferences,
        CancellationToken cancellationToken)
    {
        // Validate each analyzer reference once and retain a bounded failure sample.
        var failedReferences = new List<string>(MaximumSlowProjectSamples);

        // Check each distinct analyzer reference for load failures.
        foreach (var reference in project.AnalyzerReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Skip references already checked in this validation scope.
            if (!validatedReferences.Add(reference.Id))
            {
                continue;
            }

            // Observe loader failures while constructing analyzers and generators.
            var analyzerLoadFailed = false;
            EventHandler<AnalyzerLoadFailureEventArgs>? loadFailureHandler = null;

            // Observe file-reference load failures during analyzer construction.
            if (reference is AnalyzerFileReference fileReference)
            {
                loadFailureHandler = (_, _) => analyzerLoadFailed = true;
                fileReference.AnalyzerLoadFailed += loadFailureHandler;
            }

            try
            {
                var analyzers = reference.GetAnalyzersForAllLanguages();
                var generators = reference.GetGeneratorsForAllLanguages();

                // Record references whose loader reported a failure.
                if (analyzerLoadFailed)
                {
                    AddFailedAnalyzerReference(failedReferences, reference.Display);
                }

                // Verify the assembly when no analyzer or generator was discovered.
                else if (analyzers.IsEmpty && generators.IsEmpty)
                {
                    // Record references without a readable assembly path.
                    if (string.IsNullOrWhiteSpace(reference.FullPath)
                        || !File.Exists(reference.FullPath))
                    {
                        AddFailedAnalyzerReference(failedReferences, reference.Display);
                        continue;
                    }

                    _ = AssemblyName.GetAssemblyName(reference.FullPath);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                AddFailedAnalyzerReference(failedReferences, reference.Display);
            }
            finally
            {
                // Detach the temporary load-failure observer.
                if (reference is AnalyzerFileReference fileReferenceForCleanup
                    && loadFailureHandler is not null)
                {
                    fileReferenceForCleanup.AnalyzerLoadFailed -= loadFailureHandler;
                }
            }
        }

        return failedReferences;
    }

    private static void AddFailedAnalyzerReference(List<string> failedReferences, string? display)
    {
        // Stop retaining analyzer failures when the sample limit is reached.
        if (failedReferences.Count >= MaximumSlowProjectSamples)
        {
            return;
        }

        failedReferences.Add(SanitizeProjectName(Path.GetFileNameWithoutExtension(display ?? "unknown")));
    }

    private static void EnsureMsBuildRegistered(ILogger logger)
    {
        lock (_msBuildGate)
        {
            // Register the selected MSBuild instance once.
            if (!MSBuildLocator.IsRegistered)
            {
                _registeredMsBuildInstance = MSBuildLocator.RegisterDefaults();
            }

            LogSemanticToolchainVersionFacts(logger);
        }
    }

    private static void LogSemanticToolchainVersionFacts(ILogger logger)
    {
        // Report the selected compiler toolchain once per process.
        if (!logger.IsEnabled(LogLevel.Debug)
            || Interlocked.Exchange(ref _versionFactsLogged, 1) != 0)
        {
            return;
        }

        var msBuildAssembly = Assembly.Load(new AssemblyName("Microsoft.Build"));
        logger.LogDebug(
            "Semantic toolchain selected: SDK/MSBuild instance {InstanceVersion}; MSBuild {MSBuildVersion}; discovery {DiscoveryType}; Roslyn compiler {CompilerVersion}; Roslyn workspaces {WorkspacesVersion}",
            _registeredMsBuildInstance?.Version.ToString() ?? "externally-registered",
            GetInformationalVersion(msBuildAssembly),
            _registeredMsBuildInstance?.DiscoveryType.ToString() ?? "external",
            GetInformationalVersion(typeof(Compilation).Assembly),
            GetInformationalVersion(typeof(MSBuildWorkspace).Assembly));
    }

    private void RecordSemanticLoadMeasurement(SemanticLoadMeasurementState measurement)
    {
        // Record terminal load measurements from captured durations and counts.
        var totalDuration = Stopwatch.GetElapsedTime(measurement.TotalStarted);
        var workingSetBytes = Environment.WorkingSet;
        SemanticLoadMetrics.Record(
            measurement.Mode,
            measurement.Temperature,
            measurement.Outcome,
            measurement.Confidence,
            totalDuration,
            measurement.EvaluationDuration,
            measurement.ConfinementDuration,
            measurement.CompilationDuration,
            measurement.ExpectedProjects,
            measurement.LoadedProjects,
            measurement.ExcludedProjects,
            measurement.FailedProjects,
            measurement.CompiledProjects,
            measurement.WorkspaceFailureCount,
            workingSetBytes);

        // Build the progress summary only when information logging is enabled.
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Semantic load {Outcome}: mode {Mode}; temperature {Temperature}; total {TotalMs} ms; evaluation {EvaluationMs} ms; progress {ProgressOperations}; confinement {ConfinementMs} ms; compilation {CompilationMs} ms; projects expected {ExpectedProjects}, loaded {LoadedProjects}, excluded {ExcludedProjects}, failed {FailedProjects}, compiled {CompiledProjects}; workspace failures {WorkspaceFailures}; confidence {Confidence}; working set {WorkingSetBytes} bytes",
                measurement.Outcome,
                measurement.Mode,
                measurement.Temperature,
                totalDuration.TotalMilliseconds,
                measurement.EvaluationDuration.TotalMilliseconds,
                measurement.Progress.Summary,
                measurement.ConfinementDuration.TotalMilliseconds,
                measurement.CompilationDuration.TotalMilliseconds,
                measurement.ExpectedProjects,
                measurement.LoadedProjects,
                measurement.ExcludedProjects,
                measurement.FailedProjects,
                measurement.CompiledProjects,
                measurement.WorkspaceFailureCount,
                measurement.Confidence,
                workingSetBytes);
        }

        // Include the bounded slow-project sample only in debug output.
        if (_logger.IsEnabled(LogLevel.Debug) && measurement.SlowProjectSamples.Count > 0)
        {
            var summary = string.Join(
                ", ",
                measurement.SlowProjectSamples.Select(sample =>
                    $"{sample.ProjectName}={sample.Duration.TotalMilliseconds:F3}ms"));
            _logger.LogDebug("Slowest semantic project compilations: {SlowProjects}", summary);
        }
    }

    private sealed class SemanticLoadMeasurementState(string mode, string temperature)
    {
        private int _workspaceFailureCount;

        public int CompiledProjects { get; set; }

        public TimeSpan CompilationDuration { get; set; }

        public SemanticConfidenceLevel Confidence { get; set; }

        public TimeSpan ConfinementDuration { get; set; }

        public int ExcludedProjects { get; set; }

        public int ExpectedProjects { get; set; }

        public int FailedProjects { get; set; }

        public int LoadedProjects { get; set; }

        public string Mode { get; } = mode;

        public string Outcome { get; set; } = "failed";

        public ProjectLoadProgressCollector Progress { get; } = new();

        public List<ProjectCompilationSample> SlowProjectSamples { get; } =
            [with(MaximumSlowProjectSamples)];

        public string Temperature { get; } = temperature;

        public long TotalStarted { get; } = Stopwatch.GetTimestamp();

        public TimeSpan EvaluationDuration { get; set; }

        public int WorkspaceFailureCount => Volatile.Read(ref _workspaceFailureCount);

        public SemanticLoadTimings CaptureTimings()
        {
            return new(
            Stopwatch.GetElapsedTime(TotalStarted).TotalMilliseconds,
            EvaluationDuration.TotalMilliseconds,
            ConfinementDuration.TotalMilliseconds,
            CompilationDuration.TotalMilliseconds);
        }

        public void EnsureWorkspaceFailure()
        {
            _ = Interlocked.CompareExchange(ref _workspaceFailureCount, 1, 0);
        }

        public void IncrementWorkspaceFailure()
        {
            _ = Interlocked.Increment(ref _workspaceFailureCount);
        }
    }

    private sealed class ProjectLoadProgressCollector : IProgress<ProjectLoadProgress>
    {
        private readonly ConcurrentDictionary<ProjectLoadOperation, int> _operations = new();
        private readonly ILogger? _scopedLoadLogger;

        public ProjectLoadProgressCollector(ILogger? scopedLoadLogger = null)
        {
            _scopedLoadLogger = scopedLoadLogger;
        }

        public string Summary => string.Join(
            ",",
            _operations
                .OrderBy(static pair => pair.Key)
                .Select(static pair => $"{pair.Key}={pair.Value}"));

        public void Report(ProjectLoadProgress value)
        {
            _operations.AddOrUpdate(value.Operation, 1, static (_, count) => count + 1);

            // Report scoped project builds only when debug logging is enabled.
            if (value.Operation == ProjectLoadOperation.Build && _scopedLoadLogger is { } logger && logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("Built semantic scoped project {ScopedProjectBuildPath}", value.FilePath);
            }
        }
    }

    private sealed record ProjectCompilationSample(string ProjectName, TimeSpan Duration);

    private sealed class WorkspaceLease : IDisposable
    {
        private readonly Action<Workspace> _retire;
        private MSBuildWorkspace? _workspace;

        public WorkspaceLease(MSBuildWorkspace workspace, Action<Workspace> retire)
        {
            _workspace = workspace;
            _retire = retire;
        }

        public void TransferOwnership()
        {
            _workspace = null;
        }

        public void Dispose()
        {
            // Retire an untransferred workspace at most once.
            if (Interlocked.Exchange(ref _workspace, null) is { } workspace)
            {
                _retire(workspace);
            }
        }
    }

    private async Task<T> RunNonCooperativeAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        Action<T>? abandonedResultCleanup = null,
        Solution? sourceSolution = null,
        Action? failedOperationCleanup = null,
        Action<Task<T>>? retainActualOperation = null,
        CancellationToken? retainedCandidateLifetime = null,
        CancellationToken queryDeadline = default,
        CancellationToken cancellationToken = default)
    {
        // Separate host waiting from compiler callbacks before acquiring shared resources.
        using var hostWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, queryDeadline);
        var operationCancellation = new CompilerOperationCancellation(_logger, retainedCandidateLifetime ?? cancellationToken, queryDeadline);
        var operationToken = operationCancellation.Token;
        try
        {
            await AcquireCompilerResourcesAsync(sourceSolution, hostWait.Token);
        }
        catch
        {
            await operationCancellation.DisposeAsync();
            throw;
        }

        // Let actual compiler completion own cancellation cleanup and resource release, even after caller abandonment.
        var task = Task.Run(
            async () =>
            {
                var succeeded = false;
                try
                {
                    var result = await operation(operationToken);
                    succeeded = true;
                    return result;
                }
                finally
                {
                    try
                    {
                        await operationCancellation.DisposeAsync();

                        // Clean up provisional state when the compiler operation failed.
                        if (!succeeded)
                        {
                            failedOperationCleanup?.Invoke();
                        }
                    }
                    finally
                    {
                        ReleaseCompilerResources(sourceSolution);
                    }
                }
            },
            CancellationToken.None);
        retainActualOperation?.Invoke(task);
        try
        {
            // The host deadline cannot share the callback queue exposed to compiler extensions.
            return await task.WaitAsync(hostWait.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || queryDeadline.IsCancellationRequested)
        {
            // Bound the foreground join, preserving deadline-only results or transferring late cleanup to a continuation.
            var backstop = retainedCandidateLifetime is { IsCancellationRequested: false }
                ? Task.CompletedTask
                : Task.Delay(_cancellationBackstop, _analyzerTimeProvider, CancellationToken.None);
            var completed = await Task.WhenAny(
                task,
                backstop);

            // Handle compiler completion that arrived within the bounded wait.
            if (completed == task)
            {
                try
                {
                    var abandonedResult = await task;

                    // Return a completed result when only the query deadline expired.
                    if (queryDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        return abandonedResult;
                    }

                    abandonedResultCleanup?.Invoke(abandonedResult);
                }
                catch (OperationCanceledException)
                {
                    // Cancellation is the expected bounded-wait outcome.
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Abandoned semantic operation faulted during backstop wait");
                }
            }

            // Transfer late completion and cleanup to the task continuation.
            else
            {
                _ = task.ContinueWith(
                    completedTask =>
                    {
                        // Dispose abandoned results after successful late completion.
                        if (completedTask.Status == TaskStatus.RanToCompletion)
                        {
                            try
                            {
                                abandonedResultCleanup?.Invoke(completedTask.Result);
                            }
                            catch (Exception exception)
                            {
                                _logger.LogWarning(
                                    exception,
                                    "Abandoned semantic operation cleanup failed after cancellation");
                            }
                        }

                        // Observe and report faults from abandoned compiler work.
                        else if (completedTask.IsFaulted)
                        {
                            _logger.LogWarning(
                                completedTask.Exception,
                                "Abandoned semantic operation faulted after cancellation");
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw new SemanticOperationAbandonedException(task, operationToken);
            }

            throw;
        }
    }

    private sealed record SemanticLocationContext(
        IReadOnlyDictionary<string, int> DocumentCounts,
        IReadOnlyDictionary<string, string> TargetFrameworks);
}

/// <summary>Prepared current text for one existing loaded semantic document.</summary>
public sealed record SemanticDocumentRefresh(string Path, string Text, string ContentIdentity);
