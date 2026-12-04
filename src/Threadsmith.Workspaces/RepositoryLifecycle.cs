namespace Threadsmith.Workspaces;

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;

/// <summary>Coordinates safe repository opening, solution selection, and baseline capture.</summary>
public sealed class RepositoryLifecycle :
    ICommandHandler<GetRepositoryTrustCommand, RepositoryTrustState?>,
    ICommandHandler<GetRepositoryInitializationStatusCommand, RepositoryInitializationStatus>,
    ICommandHandler<InitializeRepositoryCommand, RepositoryInitializationResult>,
    ICommandHandler<OpenRepositoryCommand, RepositoryOpenResult>,
    ICommandHandler<SelectSolutionCommand, SolutionSelectionResult>,
    ICommandHandler<WorkloadResolverCommand, bool?>,
    ICommandHandler<RecordBaselineCommand, WorkspaceBaseline>
{
    private static readonly Histogram<double> _baselineDuration =
        WorkspaceMetrics.Meter.CreateHistogram<double>("threadsmith.workspace.baseline.duration", "ms");

    private static readonly Counter<long> _baselineFiles =
        WorkspaceMetrics.Meter.CreateCounter<long>("threadsmith.workspace.baseline.files");

    private static readonly Counter<long> _skippedFileSystemEntries =
        WorkspaceMetrics.Meter.CreateCounter<long>("threadsmith.workspace.filesystem.skipped");

    private static readonly HashSet<string> _baselineExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".props", ".targets",
    };

    private static readonly HashSet<string> _baselineFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".editorconfig", "global.json", "NuGet.config",
    };

    private static readonly HashSet<string> _solutionExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sln", ".slnx", ".csproj", ".fsproj", ".vbproj",
    };

    private static readonly HashSet<string> _solutionContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sln", ".slnx",
    };

    private static readonly HashSet<string> _projectExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj",
    };

    private readonly WorkspaceResourceLimits _resourceLimits;
    private readonly int _maximumConfigurationBytes;
    private readonly IDomainEventStream _events;

    private readonly IRepositoryFactsStore _factsStore;

    private readonly DotNetEnvironmentResolver _environmentResolver;

    private readonly ILogger<RepositoryLifecycle> _logger;

    private readonly TransactionalWorkspaceCoordinator? _mutationCoordinator;

    private readonly IMutationApprovalPolicy? _mutationApprovalPolicy;

    private readonly Func<string, CancellationToken, Task>? _repositoryOpened;
    private readonly SessionPolicyBinding? _policyBinding;
    private readonly Func<IReadOnlyList<string>>? _repositoryOpenWarnings;
    private readonly Func<SessionId, string, CancellationToken, Task>? _repositoryReady;
    private readonly Func<SessionId?>? _activeSession;

    private readonly Lock _sessionGate = new();
    private readonly SemaphoreSlim _baselineRegistrationGate = new(1, 1);

    private readonly Dictionary<WorkspaceId, RepositorySession> _sessions = [];

    private readonly Dictionary<SessionId, WorkspaceId> _workspacesBySession = [];

    /// <summary>Initializes a new instance of the <see cref="RepositoryLifecycle"/> class.</summary>
    public RepositoryLifecycle(
        IDomainEventStream events,
        IRepositoryFactsStore factsStore,
        DotNetEnvironmentResolver environmentResolver,
        TransactionalWorkspaceCoordinator? mutationCoordinator = null,
        ILogger<RepositoryLifecycle>? logger = null,
        IMutationApprovalPolicy? mutationApprovalPolicy = null,
        Func<string, CancellationToken, Task>? repositoryOpened = null,
        WorkspaceResourceLimits? resourceLimits = null,
        int maximumConfigurationBytes = 1024 * 1024,
        Func<IReadOnlyList<string>>? repositoryOpenWarnings = null,
        Func<SessionId, string, CancellationToken, Task>? repositoryReady = null,
        SessionPolicyBinding? policyBinding = null,
        Func<SessionId?>? activeSession = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(factsStore);
        ArgumentNullException.ThrowIfNull(environmentResolver);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConfigurationBytes);
        _maximumConfigurationBytes = maximumConfigurationBytes;
        _resourceLimits = resourceLimits ?? new();
        _resourceLimits.Validate();
        _events = events;
        _factsStore = factsStore;
        _environmentResolver = environmentResolver;
        _mutationCoordinator = mutationCoordinator;
        _logger = logger ?? NullLogger<RepositoryLifecycle>.Instance;
        _mutationApprovalPolicy = mutationApprovalPolicy;
        _repositoryOpened = repositoryOpened;
        _repositoryOpenWarnings = repositoryOpenWarnings;
        _repositoryReady = repositoryReady;
        _policyBinding = policyBinding;
        _activeSession = activeSession;
    }

    /// <inheritdoc />
    public async Task<RepositoryTrustState?> HandleAsync(
        GetRepositoryTrustCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.RepositoryPath);
        cancellationToken.ThrowIfCancellationRequested();
        var repositoryPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(command.RepositoryPath));
        return await _factsStore.GetTrustAsync(repositoryPath, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryInitializationStatus> HandleAsync(
        GetRepositoryInitializationStatusCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.RepositoryPath);
        return RepositoryInitializer.GetStatusAsync(command.RepositoryPath, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryInitializationResult> HandleAsync(
        InitializeRepositoryCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.RepositoryPath);
        return RepositoryInitializer.InitializeAsync(command.RepositoryPath, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RepositoryOpenResult> HandleAsync(
        OpenRepositoryCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.RepositoryPath);
        cancellationToken.ThrowIfCancellationRequested();
        var repositoryPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(command.RepositoryPath));
        if (!Directory.Exists(repositoryPath))
        {
            throw new DirectoryNotFoundException($"Repository root '{repositoryPath}' does not exist.");
        }

        var attributes = File.GetAttributes(repositoryPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Repository roots cannot be symbolic links or junctions.");
        }

        // Rebind repository authority using remembered trust within the caller's ceiling.
        _policyBinding?.Invalidate();
        var persisted = await _factsStore.GetAsync(repositoryPath, cancellationToken);
        var remembered = await _factsStore.GetTrustAsync(repositoryPath, cancellationToken);
        var effectiveTrust = remembered is not null && remembered.Level > command.RequestedTrust
            ? remembered.Level
            : command.RequestedTrust;
        var rememberedTrust = effectiveTrust;
        if (command.TrustCeiling is { } ceiling && effectiveTrust > ceiling)
        {
            effectiveTrust = ceiling;
        }

        var grantedAt = remembered is not null && remembered.Level == effectiveTrust
            ? remembered.GrantedAt
            : DateTimeOffset.UtcNow;
        var trust = new RepositoryTrustState(repositoryPath, effectiveTrust, grantedAt);
        if (_policyBinding is not null && _repositoryOpened is not null)
        {
            _policyBinding.PrepareRepositoryTrust(effectiveTrust);
            await _repositoryOpened(repositoryPath, cancellationToken);
        }

        // Read bounded repository preferences, retaining host-owned mutation roots and prohibitions.
        var openingPolicy = _policyBinding?.Current;
        var configPath = NormalizeUnderRoot(
            repositoryPath,
            Path.Combine(".threadsmith", "config.json"));
        if (File.Exists(configPath) && new FileInfo(configPath).Length > _maximumConfigurationBytes)
        {
            throw new InvalidDataException("Repository configuration exceeds the configured byte limit.");
        }

        var repositorySettings = ConfigurationDocument.Read(configPath, _maximumConfigurationBytes);
        var workloadResolverPreference = RepositoryWorkloadResolverSetting.Read(repositorySettings);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(ConfigurationDocument.Flatten(repositorySettings, projectPreferencesOnly: _policyBinding is not null))
            .Build();
        var configuredSolution = configuration["solution:path"];
        string[] approvedRoots = [.. configuration.GetSection("editableRoots")
            .GetChildren()
            .Select(item => item.Value)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item ?? string.Empty)];
        if (approvedRoots.Length == 0)
        {
            approvedRoots = ["."];
        }

        string[] prohibitedPaths = [.. configuration.GetSection("prohibitedPaths")
            .GetChildren()
            .Select(item => item.Value)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item ?? string.Empty)];
        if (_policyBinding is not null)
        {
            var policy = _policyBinding.Current;
            approvedRoots = [.. policy.MutationRoots.Select(root => Path.GetRelativePath(repositoryPath, root))];
            prohibitedPaths = [.. policy.ProhibitedPaths];
        }

        foreach (var approvedRoot in approvedRoots)
        {
            var approvedPath = NormalizeUnderRoot(repositoryPath, approvedRoot);
            if (Directory.Exists(approvedPath)
                && (File.GetAttributes(approvedPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException("Approved roots cannot be symbolic links or junctions.");
            }
        }

        // Discover admissible solution candidates and reconcile the remembered preference.
        var config = new RepositoryConfigurationSnapshot(
            configuredSolution,
            approvedRoots,
            prohibitedPaths);
        string[] discovered = [.. EnumerateSafeFiles(repositoryPath, requireComplete: false, cancellationToken)
            .Where(path => _solutionExtensions.Contains(Path.GetExtension(path)) && !IsProhibited(repositoryPath, path, prohibitedPaths))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)];
        var solutionFiles = discovered
            .Where(path => _solutionContainerExtensions.Contains(Path.GetExtension(path)))
            .ToList();
        if (solutionFiles.Count == 0)
        {
            solutionFiles.AddRange(discovered.Where(path =>
                _projectExtensions.Contains(Path.GetExtension(path))));
        }

        if (!string.IsNullOrWhiteSpace(configuredSolution))
        {
            var configuredPath = NormalizeUnderRoot(repositoryPath, configuredSolution);
            if (!File.Exists(configuredPath))
            {
                try
                {
                    await PersistSolutionPreferenceAsync(repositoryPath, null, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        exception,
                        "Could not clear stale remembered solution for {RepositoryPath}: {Message}",
                        repositoryPath,
                        exception.Message);
                }

                configuredSolution = null;
                config = config with { SolutionPath = null };
            }
            else
            {
                if (IsProhibited(repositoryPath, configuredPath, prohibitedPaths))
                {
                    throw new UnauthorizedAccessException("The configured solution path is prohibited.");
                }

                solutionFiles.RemoveAll(path => string.Equals(path, configuredPath, PathComparison));
                solutionFiles.Insert(0, configuredPath);
            }
        }

        var environment = effectiveTrust >= RepositoryTrustLevel.TrustedRead
            ? await DotNetEnvironmentResolver.ResolveAsync(
                repositoryPath,
                configuration["build:configuration"] ?? "Debug",
                configuration["build:platform"] ?? "Any CPU",
                effectiveTrust >= RepositoryTrustLevel.TrustedBuild,
                _resourceLimits,
                cancellationToken)
            : null;
        if (_mutationApprovalPolicy is not null)
        {
            await _mutationApprovalPolicy.BindRepositoryAsync(repositoryPath, cancellationToken);
        }

        if (openingPolicy is not null)
        {
            _policyBinding?.Validate(openingPolicy);
        }

        // Persist repository facts while keeping remembered trust separate from this opening's ceiling.
        var workspaceId = WorkspaceId.New();
        var facts = new RepositoryFacts(
            workspaceId,
            repositoryPath,
            trust with { Level = rememberedTrust },
            persisted?.SolutionPath,
            persisted?.TargetFrameworks.ToArray() ?? [],
            environment ?? persisted?.Environment);
        if (remembered?.Level != rememberedTrust)
        {
            await _factsStore.SetTrustAsync(facts.Trust, cancellationToken);
        }

        await _factsStore.UpsertAsync(facts, cancellationToken);
        if (_repositoryOpened is not null && _policyBinding is null)
        {
            await _repositoryOpened(repositoryPath, cancellationToken);
        }

        // Binding can create a new durable session for a different repository.
        var sessionId = _activeSession?.Invoke() ?? command.SessionId;
        var session = new RepositorySession(
            sessionId,
            workspaceId,
            repositoryPath,
            trust,
            config,
            environment,
            persisted?.SolutionPath,
            persisted?.TargetFrameworks.ToArray() ?? [])
        {
            SecurityPolicy = openingPolicy,
        };
        await _baselineRegistrationGate.WaitAsync(cancellationToken);
        try
        {
            WorkspaceId? retired;
            lock (_sessionGate)
            {
                retired = DetachSessionLocked(sessionId);
                _sessions.Add(workspaceId, session);
                _workspacesBySession.Add(sessionId, workspaceId);
            }

            if (retired is { } previous && _mutationCoordinator is not null)
            {
                await _mutationCoordinator.ReleaseWorkspaceAsync(previous, CancellationToken.None);
            }
        }
        finally
        {
            _baselineRegistrationGate.Release();
        }

        await _events.PublishAsync(
            new RepositoryOpened(
                sessionId,
                DateTimeOffset.UtcNow,
                repositoryPath,
                workspaceId,
                effectiveTrust,
                prohibitedPaths)
            {
                SchemaVersion = 2,
            },
            cancellationToken);
        if (_repositoryReady is not null)
        {
            await _repositoryReady(sessionId, repositoryPath, cancellationToken);
        }

        return new RepositoryOpenResult(
            workspaceId,
            repositoryPath,
            trust,
            config,
            environment,
            solutionFiles)
        {
            SessionId = sessionId,
            SemanticWorkloadResolverEnabled = workloadResolverPreference ?? GetSdkWorkloadResolverDefault(environment),
            Warnings = _repositoryOpenWarnings?.Invoke() ?? [],
        };
    }

    /// <inheritdoc />
    public async Task<bool?> HandleAsync(WorkloadResolverCommand command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RepositorySession session;
        lock (_sessionGate)
        {
            session = _sessions.GetValueOrDefault(command.WorkspaceId)
                ?? throw new InvalidOperationException("Open a repository first.");
        }

        ValidateSessionPolicy(session);
        if (command.Enabled is { } enabled)
        {
            await RepositoryWorkloadResolverSetting.SaveAsync(session.RepositoryPath, enabled, _maximumConfigurationBytes, cancellationToken);
            return enabled;
        }

        return RepositoryWorkloadResolverSetting.Read(session.RepositoryPath, _maximumConfigurationBytes);
    }

    /// <inheritdoc />
    public async Task<SolutionSelectionResult> HandleAsync(
        SelectSolutionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SolutionPath);
        cancellationToken.ThrowIfCancellationRequested();
        RepositorySession? session;
        lock (_sessionGate)
        {
            _sessions.TryGetValue(command.WorkspaceId, out session);
        }

        if (session is null || session.SessionId != command.SessionId)
        {
            throw new InvalidOperationException("The workspace is not open for this session.");
        }

        ValidateSessionPolicy(session);
        if (session.Trust.Level < RepositoryTrustLevel.TrustedRead)
        {
            throw new UnauthorizedAccessException(
                "Solution selection requires TrustedRead. Reopen the repository after granting read trust.");
        }

        var solutionPath = NormalizeUnderRoot(session.RepositoryPath, command.SolutionPath);
        if (!File.Exists(solutionPath))
        {
            throw new FileNotFoundException("The selected solution does not exist.", solutionPath);
        }

        if (IsProhibited(session.RepositoryPath, solutionPath, session.Configuration.ProhibitedPaths))
        {
            throw new UnauthorizedAccessException("The selected solution path is prohibited.");
        }

        var extension = Path.GetExtension(solutionPath);
        if (!_solutionExtensions.Contains(extension))
        {
            throw new InvalidDataException("Select a .sln, .slnx, or supported project file.");
        }

        // Read project membership from the selected file without evaluating MSBuild.
        var projectPaths = new List<string>();
        if (_projectExtensions.Contains(extension))
        {
            projectPaths.Add(solutionPath);
        }
        else if (string.Equals(extension, ".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var document = XDocument.Load(solutionPath, LoadOptions.None);
            projectPaths.AddRange(document.Descendants()
                .Where(element => element.Name.LocalName == "Project")
                .Select(element => element.Attribute("Path")?.Value)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => NormalizeUnderRoot(
                    session.RepositoryPath,
                    Path.Combine(Path.GetDirectoryName(solutionPath) ?? session.RepositoryPath, path ?? string.Empty))));
        }
        else
        {
            // Plan 05 intentionally reads the stable quoted project-path field without MSBuild
            // evaluation. Plan 06 owns replacing this compatibility parser with semantic loading.
            foreach (var line in await File.ReadAllLinesAsync(solutionPath, cancellationToken))
            {
                var parts = line.Split('"');
                if (parts.Length < 6 || parts[0].TrimStart().StartsWith("ProjectSection", StringComparison.Ordinal))
                {
                    continue;
                }

                var projectPath = parts[5];
                if (!_projectExtensions.Contains(Path.GetExtension(projectPath)))
                {
                    continue;
                }

                var portableProjectPath = projectPath
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar);
                projectPaths.Add(NormalizeUnderRoot(
                    session.RepositoryPath,
                    Path.Combine(
                        Path.GetDirectoryName(solutionPath) ?? session.RepositoryPath,
                        portableProjectPath)));
            }
        }

        var targetFrameworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var projectPath in projectPaths.Distinct(PathComparer))
        {
            if (!File.Exists(projectPath)
                || IsProhibited(session.RepositoryPath, projectPath, session.Configuration.ProhibitedPaths))
            {
                continue;
            }

            ValidateSessionPolicy(session);
            var project = XDocument.Load(projectPath, LoadOptions.None);
            foreach (var property in project.Descendants()
                .Where(element => element.Name.LocalName is "TargetFramework" or "TargetFrameworks"))
            {
                foreach (var framework in property.Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    targetFrameworks.Add(framework.Trim());
                }
            }
        }

        string[] frameworks = [.. targetFrameworks.OrderBy(item => item, StringComparer.OrdinalIgnoreCase)];
        var environment = session.Environment;
        if (session.Trust.Level >= RepositoryTrustLevel.TrustedBuild && environment is not null)
        {
            ValidateSessionPolicy(session);
            environment = await DotNetEnvironmentResolver.RestoreAsync(
                environment,
                session.RepositoryPath,
                solutionPath,
                _resourceLimits,
                cancellationToken);
        }

        // Publish the selected session state, then remember the preference and repository facts.
        ValidateSessionPolicy(session);
        var updated = session with
        {
            SolutionPath = solutionPath,
            TargetFrameworks = frameworks,
            Environment = environment,
        };
        lock (_sessionGate)
        {
            if (!_sessions.ContainsKey(command.WorkspaceId))
            {
                throw new InvalidOperationException("The workspace was replaced while selecting a solution.");
            }

            _sessions[command.WorkspaceId] = updated;
        }

        var rememberedSolutionPath = Path.GetRelativePath(session.RepositoryPath, solutionPath)
            .Replace('\\', '/');
        try
        {
            ValidateSessionPolicy(session);
            await PersistSolutionPreferenceAsync(
                session.RepositoryPath,
                rememberedSolutionPath,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Could not remember selected solution {SolutionPath}: {Message}",
                solutionPath,
                exception.Message);
        }

        ValidateSessionPolicy(session);
        await _factsStore.UpsertAsync(
            new RepositoryFacts(
                updated.WorkspaceId,
                updated.RepositoryPath,
                updated.Trust,
                solutionPath,
                frameworks,
                updated.Environment),
            cancellationToken);
        await _events.PublishAsync(
            new SolutionLoaded(
                command.SessionId,
                DateTimeOffset.UtcNow,
                solutionPath,
                command.WorkspaceId,
                frameworks),
            cancellationToken);
        return new SolutionSelectionResult(command.WorkspaceId, solutionPath, frameworks);
    }

    /// <inheritdoc />
    public async Task<WorkspaceBaseline> HandleAsync(
        RecordBaselineCommand command,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RepositorySession? session;
        lock (_sessionGate)
        {
            _sessions.TryGetValue(command.WorkspaceId, out session);
        }

        if (session is null || session.SessionId != command.SessionId)
        {
            throw new InvalidOperationException("The workspace is not open for this session.");
        }

        ValidateSessionPolicy(session);
        if (session.Trust.Level < RepositoryTrustLevel.TrustedRead)
        {
            throw new UnauthorizedAccessException(
                "Baseline capture requires TrustedRead. Reopen the repository after granting read trust.");
        }

        // Admit baseline membership and aggregate byte limits before opening files for hashing.
        var stopwatch = Stopwatch.StartNew();
        var candidates = new Dictionary<string, long>(PathComparer);
        long totalBytes = 0;
        foreach (var path in EnumerateBaselineFiles(
            session.RepositoryPath,
            session.Configuration.ApprovedRoots,
            session.Configuration.ProhibitedPaths,
            requireComplete: false,
            cancellationToken))
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || candidates.ContainsKey(path))
            {
                continue;
            }

            var length = info.Length;
            if (length > _resourceLimits.MaximumBaselineContentBytes - totalBytes)
            {
                throw new InvalidOperationException("Workspace baseline content exceeds the configured baseline-byte limit.");
            }

            candidates.Add(path, length);
            totalBytes += length;
        }

        // Hash admitted files with bounded concurrency and reject length changes during capture.
        var hashes = new ConcurrentBag<WorkspaceFileHash>();
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, _resourceLimits.MaximumConcurrentBaselineHashes)),
            },
            async (candidate, token) =>
            {
                ValidateSessionPolicy(session);
                var (path, length) = candidate;
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return;
                }

                var relativePath = Path.GetRelativePath(session.RepositoryPath, path).Replace('\\', '/');
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length != length)
                {
                    throw new InvalidOperationException($"Workspace baseline file '{relativePath}' changed before capture completed.");
                }

                var hash = await SHA256.HashDataAsync(stream, token);
                if (stream.Length != length)
                {
                    throw new InvalidOperationException($"Workspace baseline file '{relativePath}' changed before capture completed.");
                }

                hashes.Add(new WorkspaceFileHash(relativePath, Convert.ToHexStringLower(hash), length));
            });
        WorkspaceFileHash[] files = [.. hashes.OrderBy(item => item.RelativePath, StringComparer.Ordinal)];
        stopwatch.Stop();
        _baselineDuration.Record(stopwatch.Elapsed.TotalMilliseconds);
        _baselineFiles.Add(files.LongLength);
        ValidateSessionPolicy(session);
        var gitRevision = await RunGitQueryAsync(
            session.RepositoryPath,
            ["rev-parse", "HEAD"],
            cancellationToken);
        ValidateSessionPolicy(session);
        var gitStatus = await RunGitQueryAsync(
            session.RepositoryPath,
            ["status", "--short", "--untracked-files=normal"],
            cancellationToken);
        var gitStatusLines = gitStatus?.ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Take(_resourceLimits.MaximumBaselineStatusLines)
            .ToArray() ?? [];
        ValidateSessionPolicy(session);
        var baseline = new WorkspaceBaseline(
            command.WorkspaceId,
            session.RepositoryPath,
            DateTimeOffset.UtcNow,
            files,
            gitRevision?.Trim(),
            gitStatusLines,
            session.Configuration.ApprovedRoots.ToArray(),
            session.SolutionPath,
            session.Environment?.Configuration ?? "Debug",
            session.Environment?.Platform ?? "AnyCPU",
            session.Trust.Level,
            session.Configuration.ProhibitedPaths.ToArray())
        {
            SecurityPolicy = session.SecurityPolicy,
        };

        // Serialize registration with session retirement and reject a capture whose session was replaced.
        await _baselineRegistrationGate.WaitAsync(cancellationToken);
        try
        {
            lock (_sessionGate)
            {
                if (!_sessions.TryGetValue(command.WorkspaceId, out var current) || !ReferenceEquals(current, session)
                    || !_workspacesBySession.TryGetValue(command.SessionId, out var currentId) || currentId != command.WorkspaceId)
                {
                    throw new InvalidOperationException("The workspace was retired while its baseline was being captured.");
                }
            }

            if (_mutationCoordinator is not null)
            {
                await _mutationCoordinator.RegisterBaselineAsync(
                    baseline,
                    isolation: null,
                    capturedFiles: null,
                    deferRecovery: true,
                    cancellationToken: cancellationToken);
            }
        }
        finally
        {
            _baselineRegistrationGate.Release();
        }

        return baseline;
    }

    /// <summary>Tracks aliases seeded by same-repository session transitions without capturing another baseline.</summary>
    public async Task ObserveRepositoryBindingAsync(RepositoryOpened opened, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opened);
        await _baselineRegistrationGate.WaitAsync(cancellationToken);
        try
        {
            WorkspaceId? retired;
            lock (_sessionGate)
            {
                if (!_sessions.ContainsKey(opened.WorkspaceId)
                    || (_workspacesBySession.TryGetValue(opened.SessionId, out var current) && current == opened.WorkspaceId))
                {
                    return;
                }

                retired = DetachSessionLocked(opened.SessionId);
                _workspacesBySession[opened.SessionId] = opened.WorkspaceId;
            }

            if (retired is { } previous && _mutationCoordinator is not null)
            {
                await _mutationCoordinator.ReleaseWorkspaceAsync(previous, CancellationToken.None);
            }
        }
        finally
        {
            _baselineRegistrationGate.Release();
        }
    }

    /// <summary>Releases an inactive session's baseline only when no other session shares it.</summary>
    public async Task ReleaseSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        await _baselineRegistrationGate.WaitAsync(cancellationToken);
        try
        {
            WorkspaceId? retired;
            lock (_sessionGate)
            {
                retired = DetachSessionLocked(sessionId);
            }

            if (retired is { } workspaceId && _mutationCoordinator is not null)
            {
                await _mutationCoordinator.ReleaseWorkspaceAsync(workspaceId, CancellationToken.None);
            }
        }
        finally
        {
            _baselineRegistrationGate.Release();
        }
    }

    /// <summary>Shares baseline input membership policy between capture and evidence verification.</summary>
    internal static IEnumerable<string> EnumerateBaselineFiles(
        string repositoryPath,
        IReadOnlyList<string> approvedRoots,
        IReadOnlyList<string> prohibitedPaths,
        bool requireComplete,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prohibitedPathCaseContext = new RepositoryPathCaseContext(repositoryPath);
        foreach (var approvedRoot in approvedRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = NormalizeUnderRoot(repositoryPath, approvedRoot);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var path in EnumerateSafeFiles(root, requireComplete, cancellationToken))
            {
                if ((_baselineExtensions.Contains(Path.GetExtension(path)) || _baselineFileNames.Contains(Path.GetFileName(path)))
                    && !IsProhibited(repositoryPath, path, prohibitedPaths, prohibitedPathCaseContext))
                {
                    yield return path;
                }
            }
        }
    }

    /// <summary>Enumerates regular repository files, optionally rejecting incomplete enumeration.</summary>
    internal static IEnumerable<string> EnumerateSafeFiles(
        string root,
        bool requireComplete,
        CancellationToken cancellationToken = default)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception exception) when (!requireComplete && exception is IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException)
            {
                _skippedFileSystemEntries.Add(
                    1,
                    new KeyValuePair<string, object?>("exception.type", exception.GetType().Name));
                continue;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception exception) when (!requireComplete && exception is IOException
                    or UnauthorizedAccessException
                    or System.Security.SecurityException)
                {
                    _skippedFileSystemEntries.Add(
                        1,
                        new KeyValuePair<string, object?>("exception.type", exception.GetType().Name));
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    var name = Path.GetFileName(entry);
                    if (name is not ".git" and not "bin" and not "obj")
                    {
                        pending.Push(entry);
                    }

                    continue;
                }

                yield return Path.GetFullPath(entry);
            }
        }
    }

    private async Task<string?> RunGitQueryAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using var process = GitProcess.CreateProcess(repositoryPath, arguments, preserveOutputFormat: true);

        try
        {
            var maximumOutputCharacters = _resourceLimits.MaximumProcessOutputCharacters;
            var result = await GitProcess.ExecuteAsync(
                process,
                (owned, token) => GitProcess.ReadBoundedAsync(owned.StandardOutput, maximumOutputCharacters, token),
                maximumOutputCharacters,
                cancellationToken: cancellationToken);
            var error = result.Error.Text;
            if (result.ExitCode != 0)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Git baseline query failed in {RepositoryPath}: {Error}",
                        repositoryPath,
                        error[..Math.Min(error.Length, 1024)]);
                }

                return null;
            }

            return result.Output.Text;
        }
        catch (Exception exception) when (exception is Win32Exception
            or IOException
            or InvalidOperationException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                exception,
                "Git is unavailable while capturing the baseline for {RepositoryPath}",
                repositoryPath);
            }

            return null;
        }
    }

    private static string NormalizeUnderRoot(string repositoryPath, string candidatePath)
    {
        var fullPath = Path.GetFullPath(candidatePath, repositoryPath);
        var relative = Path.GetRelativePath(repositoryPath, fullPath);
        if (relative == ".."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            throw new UnauthorizedAccessException($"Path '{candidatePath}' escapes the repository root.");
        }

        var currentPath = repositoryPath;
        foreach (var segment in relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, segment);
            if (!File.Exists(currentPath) && !Directory.Exists(currentPath))
            {
                break;
            }

            if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Path '{candidatePath}' traverses a symbolic link or junction.");
            }
        }

        return fullPath;
    }

    private static bool IsProhibited(
        string repositoryPath,
        string path,
        IReadOnlyList<string> prohibitedPaths,
        RepositoryPathCaseContext? caseContext = null)
    {
        var relative = Path.GetRelativePath(repositoryPath, path).Replace('\\', '/');
        return RepositoryPathPolicy.IsProhibited(relative, prohibitedPaths, repositoryPath, caseContext);
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static bool? GetSdkWorkloadResolverDefault(MsBuildEnvironmentSnapshot? environment)
    {
        if (Environment.GetEnvironmentVariable("MSBuildEnableWorkloadResolver") is { Length: > 0 } value)
        {
            return value.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        return environment?.SdkBasePath is { } sdkPath
            ? !File.Exists(Path.Combine(sdkPath, "DisableWorkloadResolver.sentinel"))
            : null;
    }

    private async Task PersistSolutionPreferenceAsync(
        string repositoryPath,
        string? solutionRelativePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configurationDirectory = NormalizeUnderRoot(repositoryPath, ".threadsmith");
        var configurationPath = NormalizeUnderRoot(
            repositoryPath,
            Path.Combine(".threadsmith", "config.json"));
        if (Directory.Exists(configurationDirectory)
            && (File.GetAttributes(configurationDirectory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException(
                "The repository configuration directory cannot be a symbolic link or junction.");
        }

        await RepositorySettingsCoordinator.UpdateAsync(
            configurationPath,
            token =>
            {
                token.ThrowIfCancellationRequested();
                var root = ConfigurationDocument.ReadObject(configurationPath, _maximumConfigurationBytes);

                JsonObject solution;
                if (root["solution"] is JsonObject existingSolution)
                {
                    solution = existingSolution;
                }
                else
                {
                    solution = [];
                    root["solution"] = solution;
                }

                solution["path"] = solutionRelativePath is null
                    ? null
                    : JsonValue.Create(solutionRelativePath);
                var serialized = root.ToJsonString(
                    new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
                if (Encoding.UTF8.GetByteCount(serialized) > _maximumConfigurationBytes)
                {
                    throw new InvalidDataException("The updated repository configuration exceeds its configured byte limit.");
                }

                return Task.FromResult<RepositorySettingsUpdate?>(new(Encoding.UTF8.GetBytes(serialized)));
            },
            cancellationToken: cancellationToken);
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private WorkspaceId? DetachSessionLocked(SessionId sessionId)
    {
        if (!_workspacesBySession.Remove(sessionId, out var workspaceId)
            || _workspacesBySession.ContainsValue(workspaceId))
        {
            return null;
        }

        _sessions.Remove(workspaceId);
        return workspaceId;
    }

    private void ValidateSessionPolicy(RepositorySession session)
    {
        _policyBinding?.Validate(session.SecurityPolicy
            ?? throw new UnauthorizedAccessException("PolicyGenerationStale: reopen the repository."));
    }

    private sealed record RepositorySession(
        SessionId SessionId,
        WorkspaceId WorkspaceId,
        string RepositoryPath,
        RepositoryTrustState Trust,
        RepositoryConfigurationSnapshot Configuration,
        MsBuildEnvironmentSnapshot? Environment,
        string? SolutionPath,
        IReadOnlyList<string> TargetFrameworks)
    {
        public EffectiveSessionPolicy? SecurityPolicy { get; init; }
    }

    private static class WorkspaceMetrics
    {
        public static readonly Meter Meter = new("Threadsmith.Workspaces");
    }
}
