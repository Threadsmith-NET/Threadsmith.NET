namespace Threadsmith.Validation;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Threadsmith.Core;
using Threadsmith.Tools;

/// <summary>One trusted NuGet advisory source and optional logical credential.</summary>
public sealed record NuGetAdvisorySourceOptions(
    string Name,
    Uri Source,
    string? Username = null,
    string? SecretReference = null);

/// <summary>Runs bounded exploratory .NET health and validation operations through the tracked process owner.</summary>
public sealed partial class NativeValidationToolService : INativeValidationToolService
{
    private readonly ValidationResourceLimits _limits;
    private readonly ConcurrentDictionary<string, DiagnosticContinuation> _diagnosticContinuations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DiagnosticRun> _diagnosticRuns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StoredDiscoveredTest> _discoveredTests = new(StringComparer.Ordinal);
    private readonly IProcessManager _processManager;
    private readonly DiagnosticNormalizer _normalizer;
    private readonly ISecretResolver? _secretResolver;
    private readonly IReadOnlyList<NuGetAdvisorySourceOptions> _sources;
    private readonly TestDiscoverer _testDiscoverer;

    /// <summary>Initializes a new instance of the <see cref="NativeValidationToolService"/> class.</summary>
    public NativeValidationToolService(
        IProcessManager processManager,
        IEnumerable<Uri>? sources = null,
        DiagnosticNormalizer? normalizer = null)
        : this(
            processManager,
            secretResolver: null,
            (sources ?? []).Select((source, index) =>
                new NuGetAdvisorySourceOptions($"source-{index + 1}", source)),
            normalizer: normalizer)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="NativeValidationToolService"/> class with trusted sources and final-boundary secret resolution.</summary>
    public NativeValidationToolService(
        IProcessManager processManager,
        ISecretResolver? secretResolver,
        IEnumerable<NuGetAdvisorySourceOptions> sources,
        ValidationResourceLimits? limits = null,
        DiagnosticNormalizer? normalizer = null)
    {
        ArgumentNullException.ThrowIfNull(processManager);
        ArgumentNullException.ThrowIfNull(sources);
        _limits = limits ?? new ValidationResourceLimits();
        _limits.Validate();
        _processManager = processManager;
        _normalizer = normalizer ?? new DiagnosticNormalizer();
        _secretResolver = secretResolver;
        _testDiscoverer = new TestDiscoverer(processManager, _limits);

        // Admit bounded trusted sources and complete credential configuration before retaining them.
        NuGetAdvisorySourceOptions[] configuredSources = [.. sources];
        if (configuredSources.Length > _limits.MaximumAdvisorySources
            || configuredSources.Any(source => !IsValidSource(source)
                || (source.SecretReference is not null && secretResolver is null)))
        {
            throw new ArgumentException(
                "Package advisory sources must be bounded named credential-free HTTPS URIs with complete logical credential configuration.",
                nameof(sources));
        }

        _sources = configuredSources
            .DistinctBy(source => source.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (_sources.Count != configuredSources.Length)
        {
            throw new ArgumentException("Package advisory source names must be unique.", nameof(sources));
        }
    }

    /// <summary>Initializes a new instance of the <see cref="NativeValidationToolService"/> class for legacy hosts and tests.</summary>
    public NativeValidationToolService(
        IProcessManager processManager,
        ISecretStore secretStore,
        IEnumerable<NuGetAdvisorySourceOptions> sources)
        : this(processManager, new LegacySecretStoreResolver(secretStore), sources)
    {
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ConfiguredNetworkHosts => _sources
        .Select(source => source.Source.Host)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <inheritdoc />
    public IReadOnlyList<string> ConfiguredSecretReferences => _sources
        .Select(source => source.SecretReference)
        .Where(reference => reference is not null)
        .Select(reference => reference ?? string.Empty)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <inheritdoc />
    public async Task<NuGetDependencyHealthResult> InspectPackagesAsync(
        string repositoryPath,
        RunId runId,
        NuGetDependencyHealthRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var root = NormalizeRoot(repositoryPath);
        var project = ResolveTarget(root, request.ProjectPath, requireProject: true);
        var assetsPath = Path.Combine(Path.GetDirectoryName(project) ?? root, "obj", "project.assets.json");
        var omissions = new List<string>();
        var dependencies = new List<NuGetDependencyNode>();
        DateTimeOffset? generatedAt = null;

        // Read existing restore assets without triggering restore or network access.
        if (!File.Exists(assetsPath))
        {
            omissions.Add("Existing restore assets are absent; no restore was attempted.");
        }
        else
        {
            var relativeAssets = Path.GetRelativePath(root, assetsPath);
            ValidationPathGuard.EnsureNoReparsePointTraversal(
                root,
                assetsPath,
                relativeAssets,
                "NuGet assets");
            var info = new FileInfo(assetsPath);
            if (info.Length > _limits.MaximumAssetsBytes)
            {
                throw new InvalidDataException("NuGet restore assets exceed the inspection size limit.");
            }

            generatedAt = info.LastWriteTimeUtc;
            await using var stream = File.OpenRead(assetsPath);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            dependencies.AddRange(ParseDependencies(document.RootElement, request.IncludeTransitive));
        }

        // Query trusted sources only when requested, retaining omissions from each advisory category.
        IReadOnlyList<PackageAdvisory> advisories = [];
        var sourceNames = new List<string> { "project.assets.json" };
        if (request.SourceMode == PackageHealthSourceMode.ConfiguredSources)
        {
            if (_sources.Count == 0)
            {
                omissions.Add("No trusted package advisory sources are configured.");
            }
            else
            {
                using var queryContext = await CreateNuGetQueryContextAsync(cancellationToken);
                var collected = new List<PackageAdvisory>();
                var advisoryOutputTruncated = false;
                foreach (var category in new[] { "--vulnerable", "--deprecated", "--outdated" })
                {
                    var process = await RunWithEnvironmentAsync(
                        root,
                        runId,
                        CreatePackageArguments(project, queryContext.ConfigurationPath, category),
                        request.ExecutionTimeout ?? TimeSpan.FromSeconds(60),
                        queryContext.EnvironmentVariables,
                        cancellationToken);
                    if (!process.TimedOut && process.ExitCode == 0)
                    {
                        if (process.StandardOutputTruncated || process.StandardErrorTruncated)
                        {
                            advisoryOutputTruncated = true;
                            omissions.Add($"Configured-source {category[2..]} query output was truncated.");
                        }

                        try
                        {
                            collected.AddRange(ParseAdvisories(
                                process.StandardOutput,
                                _limits.MaximumAdvisories - collected.Count));
                        }
                        catch (JsonException)
                        {
                            omissions.Add($"Configured-source {category[2..]} query returned malformed JSON.");
                        }
                    }
                    else
                    {
                        omissions.Add($"Configured-source {category[2..]} query did not complete successfully.");
                    }
                }

                sourceNames.AddRange(_sources.Select(source => source.Source.GetLeftPart(UriPartial.Authority)));
                advisories = collected
                    .Distinct()
                    .Take(_limits.MaximumAdvisories)
                    .ToArray();

                if (advisoryOutputTruncated)
                {
                    omissions.Add("One or more configured-source advisory results were incomplete.");
                }
            }
        }

        // Bound the delivered inventory and report completeness separately from freshness.
        NuGetDependencyNode[] boundedDependencies = [.. dependencies
            .OrderBy(item => item.TargetFramework, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Take(_limits.MaximumDependencies)];
        var truncated = boundedDependencies.Length != dependencies.Count
            || advisories.Count >= _limits.MaximumAdvisories
            || omissions.Any(omission => omission.Contains("truncated", StringComparison.OrdinalIgnoreCase));
        var complete = File.Exists(assetsPath)
            && (request.SourceMode == PackageHealthSourceMode.Offline
                || (_sources.Count > 0 && omissions.Count == 0));
        return new NuGetDependencyHealthResult(
            boundedDependencies,
            advisories,
            generatedAt,
            DateTimeOffset.UtcNow,
            complete,
            request.SourceMode == PackageHealthSourceMode.Offline,
            generatedAt is null || DateTimeOffset.UtcNow - generatedAt > TimeSpan.FromDays(7),
            sourceNames,
            omissions,
            truncated,
            ValidationAuthority.Exploratory);
    }

    /// <inheritdoc />
    public Task<ValidationToolResult> BuildAsync(
        string repositoryPath,
        RunId runId,
        BuildToolRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunValidationAsync(
            repositoryPath,
            runId,
            request,
            ValidationInvocationKind.Build,
            ["build"],
            DiagnosticOrigin.Compiler,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ValidationToolResult> AnalyzeAsync(
        string repositoryPath,
        RunId runId,
        AnalyzerToolRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunValidationAsync(
            repositoryPath,
            runId,
            request,
            ValidationInvocationKind.Analyzer,
            ["build", "-property:RunAnalyzers=true", "-property:RunAnalyzersDuringBuild=true"],
            DiagnosticOrigin.Analyzer,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ValidationToolResult> CheckFormatAsync(
        string repositoryPath,
        RunId runId,
        FormatCheckRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var root = NormalizeRoot(repositoryPath);
        var target = ResolveTarget(root, request.TargetPath, requireProject: false);
        string[] arguments =
        [
            "format", target, "--no-restore", "--verify-no-changes", "--verbosity", "minimal",
        ];
        var process = await RunAsync(
            root,
            runId,
            arguments,
            request.ExecutionTimeout ?? TimeSpan.FromMilliseconds(_limits.TimeoutMilliseconds),
            cancellationToken);
        var output = string.Concat(process.StandardOutput, Environment.NewLine, process.StandardError).Trim();
        var invocationId = CreateIdentity(string.Join('|', runId.Value, ValidationInvocationKind.FormatCheck, DateTimeOffset.UtcNow.Ticks, target));
        _diagnosticRuns[invocationId] = new DiagnosticRun(
            invocationId,
            runId,
            root,
            Path.GetRelativePath(root, target).Replace('\\', '/'),
            DiagnosticOrigin.Analyzer,
            [],
            DateTimeOffset.UtcNow);
        TrimIndexes();
        return new ValidationToolResult(
            invocationId,
            ValidationInvocationKind.FormatCheck,
            ValidationAuthority.Exploratory,
            !process.TimedOut && process.ExitCode == 0,
            Path.GetRelativePath(root, target).Replace('\\', '/'),
            arguments,
            [],
            output,
            process.ExitCode ?? -1,
            process.Duration,
            process.TimedOut,
            process.StandardOutputTruncated || process.StandardErrorTruncated);
    }

    /// <inheritdoc />
    public Task<DiagnosticQueryResult> QueryDiagnosticsAsync(
        string repositoryPath,
        DiagnosticQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var root = NormalizeRoot(repositoryPath);
        var offset = 0;
        var effectiveQuery = query;

        // Consume a repository-bound continuation without allowing its filters to change.
        if (query.ContinuationToken is { } continuationToken)
        {
            if (HasDiagnosticFilters(query)
                || continuationToken.Length > 128
                || continuationToken.Any(character => !Uri.IsHexDigit(character))
                || !_diagnosticContinuations.TryRemove(continuationToken, out var continuation)
                || !RepositoryPathsEqual(continuation.RepositoryPath, root))
            {
                throw new ArgumentException("The diagnostic continuation token is invalid, expired, or combined with new filters.", nameof(query));
            }

            effectiveQuery = continuation.Query;
            offset = continuation.Offset;
        }

        if (new[] { effectiveQuery.InvocationId, effectiveQuery.Project, effectiveQuery.File, effectiveQuery.Code }
            .Any(value => value is { Length: > 1024 }))
        {
            throw new ArgumentOutOfRangeException(nameof(query), "Diagnostic query text exceeds host limits.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var items = _diagnosticRuns.Values
            .Where(run => RepositoryPathsEqual(run.RepositoryPath, root))
            .OrderBy(run => run.CreatedAt)
            .ThenBy(run => run.InvocationId, StringComparer.Ordinal)
            .SelectMany(run => run.Diagnostics.Select(diagnostic =>
                new DiagnosticQueryItem(run.InvocationId, run.RunId, run.ScopePath, run.Origin, ValidationAuthority.Exploratory, diagnostic)));
        if (!string.IsNullOrWhiteSpace(effectiveQuery.InvocationId))
        {
            items = items.Where(item => item.InvocationId.Equals(effectiveQuery.InvocationId, StringComparison.Ordinal));
        }

        if (effectiveQuery.RunId is { } runId)
        {
            items = items.Where(item => item.RunId == runId);
        }

        if (!string.IsNullOrWhiteSpace(effectiveQuery.Project))
        {
            items = items.Where(item => item.Diagnostic.Project.Equals(effectiveQuery.Project, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(effectiveQuery.File))
        {
            var file = effectiveQuery.File.Replace('\\', '/');
            items = items.Where(item => string.Equals(item.Diagnostic.File, file, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(effectiveQuery.Code))
        {
            items = items.Where(item => item.Diagnostic.Code.Equals(effectiveQuery.Code, StringComparison.OrdinalIgnoreCase));
        }

        if (effectiveQuery.Severity is { } severity)
        {
            items = items.Where(item => item.Diagnostic.Severity == severity);
        }

        if (effectiveQuery.Origin is { } origin)
        {
            items = items.Where(item => item.Origin == origin);
        }

        if (effectiveQuery.BaselineClass is { } classification)
        {
            items = items.Where(item => item.Diagnostic.Classification == classification);
        }

        // Page the filtered results and retain the next offset with the original query.
        DiagnosticQueryItem[] all = [.. items];
        offset = Math.Min(offset, all.Length);
        DiagnosticQueryItem[] page = [.. all.Skip(offset).Take(Math.Min(_limits.DiagnosticPageSize, _limits.MaximumModelDiagnostics))];
        string? nextToken = null;
        if (offset + page.Length < all.Length)
        {
            nextToken = CreateIdentity($"diagnostic-continuation|{Guid.NewGuid():N}");
            _diagnosticContinuations[nextToken] = new DiagnosticContinuation(
                root,
                effectiveQuery with { ContinuationToken = null },
                offset + page.Length,
                DateTimeOffset.UtcNow);
        }

        TrimIndexes();
        return Task.FromResult(new DiagnosticQueryResult(
            page,
            all.Length,
            nextToken));
    }

    /// <inheritdoc />
    public async Task<TestDiscoveryResult> DiscoverTestsAsync(
        string repositoryPath,
        RunId runId,
        TestDiscoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateTestFilters(request);

        var root = NormalizeRoot(repositoryPath);
        var projectPath = ResolveTarget(root, request.ProjectPath, requireProject: true);
        var project = ReadTestProject(root, projectPath);
        var traitFilter = request.Trait is { } trait
            ? $"{trait.Name}={EscapeTestFilterValue(trait.Value)}"
            : null;
        var cases = await _testDiscoverer.DiscoverCasesAsync(
            runId,
            root,
            [project],
            traitFilter,
            request.ExecutionTimeout ?? TimeSpan.FromMilliseconds(_limits.TimeoutMilliseconds),
            cancellationToken);
        var discoveredCases = cases
            .Where(testCase => testCase.FullyQualifiedName.Length <= 1024)
            .Select(testCase => new StoredDiscoveredTest(root, CreateDiscoveredTest(root, testCase), testCase.Id))
            .ToDictionary(stored => stored.Test.Id.Value, StringComparer.Ordinal);
        DiscoveredTest[] discovered = [.. discoveredCases.Values.Select(stored => stored.Test)];
        var overlongNamesOmitted = discovered.Length != cases.Count;
        if (request.Trait is { } selectedTrait)
        {
            discovered = [.. discovered.Select(test => test with
            {
                Traits = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [selectedTrait.Name] = selectedTrait.Value,
                },
            })];
        }

        // Retain only bounded matching identities for subsequent targeted execution.
        DiscoveredTest[] all = [.. ApplyTestFilters(discovered, request)];
        DiscoveredTest[] bounded = [.. all.Take(_limits.MaximumDiscoveredTests)];
        foreach (var test in bounded)
        {
            _discoveredTests[test.Id.Value] = discoveredCases[test.Id.Value] with { Test = test };
        }

        var discoveryId = CreateIdentity(string.Join('|', projectPath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return new TestDiscoveryResult(
            discoveryId,
            bounded,
            project.Framework.ToString(),
            FormatDiscoveryFilter(request),
            DateTimeOffset.UtcNow,
            overlongNamesOmitted || bounded.Length != all.Length,
            ValidationAuthority.Exploratory);
    }

    /// <inheritdoc />
    public string ResolveTestProjectPath(string repositoryPath, DiscoveredTestId testId)
    {
        ArgumentNullException.ThrowIfNull(testId);
        if (testId.Value.Length is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(testId), "Test identity length is invalid.");
        }

        var root = NormalizeRoot(repositoryPath);
        if (!_discoveredTests.TryGetValue(testId.Value, out var stored)
            || !stored.RepositoryPath.Equals(
                root,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The test identity is unknown, expired, or belongs to another repository; discover tests again.");
        }

        return stored.Test.ProjectPath;
    }

    /// <inheritdoc />
    public async Task<TargetedTestResult> RunTargetedTestAsync(
        string repositoryPath,
        RunId runId,
        TargetedTestRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.TestId);
        if (request.TestId.Value.Length is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Test identity length is invalid.");
        }

        var root = NormalizeRoot(repositoryPath);
        _ = ResolveTestProjectPath(root, request.TestId);
        if (!_discoveredTests.TryGetValue(request.TestId.Value, out var stored))
        {
            throw new InvalidOperationException("The test identity expired before execution; discover tests again.");
        }

        var test = stored.Test;
        var projectPath = ResolveTarget(root, test.ProjectPath, requireProject: true);
        var project = ReadTestProject(root, projectPath);

        // Select the runner-specific identity filter without restoring or rebuilding the project.
        string effectiveFilter;
        var arguments = new List<string>();
        if (project.Framework == TestFramework.MicrosoftTestingPlatform)
        {
            effectiveFilter = test.FullyQualifiedName;
            arguments.AddRange(["test", "--project", projectPath, "--no-restore", "--no-build"]);
            AddConfigurationAndFramework(arguments, request.Configuration, request.TargetFramework);
            arguments.AddRange(["--", "--filter-uid", stored.RunnerId]);
        }
        else
        {
            effectiveFilter = $"FullyQualifiedName={EscapeTestFilterValue(test.FullyQualifiedName)}";
            arguments.AddRange(["test", projectPath, "--no-restore", "--no-build", "--nologo", "--verbosity:minimal"]);
            AddConfigurationAndFramework(arguments, request.Configuration, request.TargetFramework);
            arguments.AddRange(["--filter", effectiveFilter]);
        }

        var process = await RunAsync(
            root,
            runId,
            arguments,
            request.ExecutionTimeout ?? TimeSpan.FromMilliseconds(_limits.TimeoutMilliseconds),
            cancellationToken);
        var selection = new TestSelection { Projects = [project] };
        var normalized = TestResultNormalizer.Normalize(project, process, selection.RelatedMutationIds);
        return new TargetedTestResult(
            test,
            effectiveFilter,
            ValidationAuthority.Exploratory,
            normalized.Outcome,
            normalized.Passed,
            normalized.Failed,
            normalized.Skipped,
            normalized.Output,
            normalized.Duration,
            process.TimedOut,
            process.StandardOutputTruncated || process.StandardErrorTruncated,
            []);
    }

    private async Task<ValidationToolResult> RunValidationAsync(
        string repositoryPath,
        RunId runId,
        DotNetValidationTargetRequest request,
        ValidationInvocationKind kind,
        IReadOnlyList<string> command,
        DiagnosticOrigin origin,
        CancellationToken cancellationToken)
    {
        var root = NormalizeRoot(repositoryPath);
        var target = ResolveTarget(root, request.TargetPath, requireProject: false);
        ValidateFramework(request.TargetFramework);
        var arguments = new List<string>(command);
        arguments.Insert(1, target);
        arguments.Add("--no-restore");
        arguments.Add("--nologo");
        arguments.Add("--verbosity:minimal");
        AddConfigurationAndFramework(arguments, request.Configuration, request.TargetFramework);
        arguments.Add("-property:GenerateFullPaths=true");

        var process = await RunAsync(
            root,
            runId,
            arguments,
            request.ExecutionTimeout ?? TimeSpan.FromMilliseconds(_limits.TimeoutMilliseconds),
            cancellationToken);
        var output = string.Concat(process.StandardOutput, Environment.NewLine, process.StandardError).Trim();

        // Normalize and retain exploratory diagnostics for later filtered queries.
        Diagnostic[] diagnostics = [.. _normalizer.Normalize(
            output,
            root,
            Path.GetFileNameWithoutExtension(target),
            request.TargetFramework ?? string.Empty,
            SemanticConfidenceLevel.None)];
        var invocationId = CreateIdentity(string.Join('|', runId.Value, kind, DateTimeOffset.UtcNow.Ticks, target));
        _diagnosticRuns[invocationId] = new DiagnosticRun(
            invocationId,
            runId,
            root,
            Path.GetRelativePath(root, target).Replace('\\', '/'),
            origin,
            diagnostics,
            DateTimeOffset.UtcNow);
        TrimIndexes();
        return new ValidationToolResult(
            invocationId,
            kind,
            ValidationAuthority.Exploratory,
            !process.TimedOut && process.ExitCode == 0,
            Path.GetRelativePath(root, target).Replace('\\', '/'),
            arguments,
            diagnostics,
            output,
            process.ExitCode ?? -1,
            process.Duration,
            process.TimedOut,
            process.StandardOutputTruncated || process.StandardErrorTruncated);
    }

    private async Task<NuGetQueryContext> CreateNuGetQueryContextAsync(
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Threadsmith", "nuget-health");
        Directory.CreateDirectory(directory);
        var configurationPath = Path.Combine(directory, $"{Guid.NewGuid():N}.config");
        var document = new XDocument(
            new XElement(
                "configuration",
                new XElement(
                    "packageSources",
                    new XElement("clear"),
                    _sources.Select(source => new XElement(
                        "add",
                        new XAttribute("key", source.Name),
                        new XAttribute("value", source.Source.AbsoluteUri))))));
        try
        {
            await File.WriteAllTextAsync(
                configurationPath,
                document.ToString(SaveOptions.DisableFormatting),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);

            // Resolve credentials into process environment variables, keeping them out of the config file.
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in _sources.Where(source => source.SecretReference is not null))
            {
                var secretReference = source.SecretReference ?? string.Empty;
                var resolutionRequest = new SecretResolutionRequest
                {
                    Reference = SecretReference.Parse(secretReference),
                    ComponentId = SecretResolutionRequest.CreateConfiguredComponentId(
                        "validation:nuget",
                        source.Name),
                    Purpose = "authenticate a trusted private NuGet advisory source",
                    MinimumTrust = SecretProviderTrust.UserOwned,
                };
                var resolution = await (_secretResolver
                    ?? throw new InvalidOperationException("NuGet credential resolver is unavailable."))
                    .ResolveAsync(resolutionRequest, cancellationToken);
                var secret = resolution.RequireValue(resolutionRequest);
                if (secret.Length == 0
                    || secret.Length > 16 * 1024
                    || secret.IndexOfAny(['\0', '\r', '\n', ';']) >= 0)
                {
                    throw new InvalidOperationException($"Credential for NuGet source '{source.Name}' is unavailable or invalid.");
                }

                environment[$"NuGetPackageSourceCredentials_{source.Name}"] =
                    $"Username={source.Username};Password={secret};ValidAuthenticationTypes=Basic";
            }

            return new NuGetQueryContext(configurationPath, environment);
        }
        catch
        {
            File.Delete(configurationPath);
            throw;
        }
    }

    private Task<ProcessExecutionResult> RunAsync(
        string root,
        RunId runId,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        return RunWithEnvironmentAsync(
            root,
            runId,
            arguments,
            timeout,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            cancellationToken);
    }

    private async Task<ProcessExecutionResult> RunWithEnvironmentAsync(
        string root,
        RunId runId,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string> environmentVariables,
        CancellationToken cancellationToken)
    {
        return await _processManager.RunAsync(
            new ProcessExecutionRequest
            {
                ToolInvocationId = new ToolInvocationId(Guid.NewGuid()),
                RunId = runId,
                FileName = "dotnet",
                Arguments = arguments,
                EnvironmentVariables = environmentVariables,
                WorkingDirectory = root,
                Timeout = timeout,
                MaximumOutputCharacters = _limits.MaximumOutputCharacters,
                Origin = ProcessRequestOrigin.Host,
            },
            cancellationToken);
    }

    private static IReadOnlyList<string> CreatePackageArguments(
        string project,
        string configurationPath,
        string category)
    {
        return
        [
            "list", project, "package", "--no-restore", "--format", "json",
            "--include-transitive", category, "--configfile", configurationPath,
        ];
    }

    private static IReadOnlyList<NuGetDependencyNode> ParseDependencies(JsonElement root, bool includeTransitive)
    {
        var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("project", out var project)
            && project.TryGetProperty("frameworks", out var frameworks))
        {
            foreach (var framework in frameworks.EnumerateObject())
            {
                if (framework.Value.TryGetProperty("dependencies", out var values))
                {
                    foreach (var dependency in values.EnumerateObject())
                    {
                        direct.Add($"{framework.Name}|{dependency.Name}");
                    }
                }
            }
        }

        var result = new List<NuGetDependencyNode>();
        if (!root.TryGetProperty("targets", out var targets))
        {
            return result;
        }

        // Project target libraries using the declared direct-dependency inventory.
        foreach (var target in targets.EnumerateObject())
        {
            foreach (var library in target.Value.EnumerateObject())
            {
                var separator = library.Name.LastIndexOf('/');
                if (separator <= 0)
                {
                    continue;
                }

                var id = library.Name[..separator];
                var version = library.Name[(separator + 1)..];
                if (id.Length > 256 || version.Length > 256 || target.Name.Length > 256)
                {
                    continue;
                }

                var isDirect = direct.Contains($"{target.Name}|{id}")
                    || direct.Any(item => item.EndsWith($"|{id}", StringComparison.OrdinalIgnoreCase));
                if (!includeTransitive && !isDirect)
                {
                    continue;
                }

                string[] children = library.Value.TryGetProperty("dependencies", out var childDependencies)
                    ? [.. childDependencies.EnumerateObject()
                        .Select(item => item.Name)
                        .Where(item => item.Length <= 256)
                        .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
                        .Take(50)]
                    : [];
                result.Add(new NuGetDependencyNode(id, version, "project.assets.json", isDirect, target.Name, children));
            }
        }

        return result.Distinct().ToArray();
    }

    private static IReadOnlyList<PackageAdvisory> ParseAdvisories(string json, int maximum)
    {
        using var document = JsonDocument.Parse(json);
        var advisories = new List<PackageAdvisory>();
        CollectAdvisories(document.RootElement, advisories, maximum);
        return advisories;
    }

    private static void CollectAdvisories(JsonElement element, List<PackageAdvisory> results, int maximum)
    {
        if (results.Count >= maximum)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            var id = ReadString(element, "id") ?? ReadString(element, "name") ?? string.Empty;
            var version = ReadString(element, "resolvedVersion") ?? ReadString(element, "resolved") ?? string.Empty;
            if (id.Length > 0 && element.TryGetProperty("vulnerabilities", out var vulnerabilities))
            {
                foreach (var vulnerability in vulnerabilities.EnumerateArray())
                {
                    results.Add(new PackageAdvisory(
                        id,
                        version,
                        PackageAdvisoryKind.Vulnerability,
                        ReadString(vulnerability, "severity") ?? "unknown",
                        ReadString(vulnerability, "advisoryUrl"),
                        "configured-source"));
                    if (results.Count >= maximum)
                    {
                        return;
                    }
                }
            }

            if (id.Length > 0 && element.TryGetProperty("deprecationReasons", out var deprecationReasons))
            {
                var severity = deprecationReasons.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", deprecationReasons.EnumerateArray().Select(reason => reason.GetString()))
                    : "deprecated";
                results.Add(new PackageAdvisory(
                    id,
                    version,
                    PackageAdvisoryKind.Deprecation,
                    severity,
                    ReadString(element, "alternativePackage"),
                    "configured-source"));
            }

            var latestVersion = ReadString(element, "latestVersion");
            if (id.Length > 0
                && latestVersion?.Equals(version, StringComparison.OrdinalIgnoreCase) == false)
            {
                results.Add(new PackageAdvisory(
                    id,
                    version,
                    PackageAdvisoryKind.Outdated,
                    $"latest:{latestVersion}",
                    null,
                    "configured-source"));
            }

            // Recurse after collecting advisory fields from the current package object.
            foreach (var property in element.EnumerateObject())
            {
                CollectAdvisories(property.Value, results, maximum);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                CollectAdvisories(child, results, maximum);
            }
        }
    }

    private static string? ReadString(JsonElement element, string name)
    {
        var result = element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        return result is { Length: <= 2048 } ? result : null;
    }

    private static bool IsValidSource(NuGetAdvisorySourceOptions source)
    {
        var hasUsername = !string.IsNullOrWhiteSpace(source.Username);
        var hasSecret = !string.IsNullOrWhiteSpace(source.SecretReference);
        return source.Name.Length is > 0 and <= 64
            && source.Name.All(character => char.IsAsciiLetterOrDigit(character)
                || character is '-' or '_')
            && source.Source.IsAbsoluteUri
            && source.Source.AbsoluteUri.Length <= 2048
            && source.Source.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(source.Source.UserInfo)
            && string.IsNullOrEmpty(source.Source.Query)
            && string.IsNullOrEmpty(source.Source.Fragment)
            && hasUsername == hasSecret
            && (!hasUsername
                || (source.Username?.Length <= 256
                    && source.Username.IndexOfAny(['\0', '\r', '\n', ';']) < 0
                    && source.SecretReference?.StartsWith("secrets:", StringComparison.OrdinalIgnoreCase) == true
                    && source.SecretReference.Length <= 256));
    }

    private static string NormalizeRoot(string repositoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException("Repository root does not exist.");
        }

        return root;
    }

    private static string ResolveTarget(string root, string requestedPath, bool requireProject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedPath);
        var target = Path.GetFullPath(requestedPath.Replace('/', Path.DirectorySeparatorChar), root);
        var relative = Path.GetRelativePath(root, target);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (relative.Equals("..", comparison)
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", comparison)
            || Path.IsPathRooted(relative)
            || !File.Exists(target))
        {
            throw new InvalidOperationException("The validation target must be an existing repository file.");
        }

        var extension = Path.GetExtension(target);
        var valid = extension.Equals(".sln", comparison)
            || extension.Equals(".slnx", comparison)
            || extension.EndsWith("proj", comparison);
        if (!valid || (requireProject && !extension.EndsWith("proj", comparison)))
        {
            throw new InvalidOperationException("The validation target must be a supported solution or project.");
        }

        ValidationPathGuard.EnsureNoReparsePointTraversal(root, target, relative, "Validation target");
        return target;
    }

    private static void ValidateTestFilters(TestDiscoveryRequest request)
    {
        if (request.Trait is { } trait)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(trait.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(trait.Value);
            if (trait.Name.Length > 128
                || trait.Name.Any(character => !char.IsAsciiLetterOrDigit(character)
                    && character is not '_' and not '.'))
            {
                throw new ArgumentException("Trait names contain only ASCII letters, digits, underscores, and periods.", nameof(request));
            }
        }

        if (new[] { request.Namespace, request.ClassName, request.MethodName, request.Trait?.Name, request.Trait?.Value }
            .Any(value => value is { Length: > 512 }))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Test discovery filters exceed host limits.");
        }
    }

    private static bool HasDiagnosticFilters(DiagnosticQuery query)
    {
        return query.InvocationId is not null
            || query.RunId is not null
            || query.Project is not null
            || query.File is not null
            || query.Code is not null
            || query.Severity is not null
            || query.Origin is not null
            || query.BaselineClass is not null;
    }

    private static void ValidateFramework(string? framework)
    {
        if (framework is not null && !TargetFrameworkRegex().IsMatch(framework))
        {
            throw new ArgumentException("Target framework is not a closed framework moniker.", nameof(framework));
        }
    }

    private static void AddConfigurationAndFramework(
        List<string> arguments,
        DotNetBuildConfiguration configuration,
        string? framework)
    {
        arguments.Add("--configuration");
        arguments.Add(configuration.ToString());
        if (!string.IsNullOrWhiteSpace(framework))
        {
            ValidateFramework(framework);
            arguments.Add("--framework");
            arguments.Add(framework);
        }
    }

    private TestProject ReadTestProject(string root, string projectPath)
    {
        if (new FileInfo(projectPath).Length > _limits.MaximumProjectXmlBytes)
        {
            throw new InvalidDataException("Test project metadata exceeds the inspection size limit.");
        }

        using var reader = XmlReader.Create(projectPath, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        });
        var document = XDocument.Load(reader, LoadOptions.None);
        string[] packages = [.. document.Descendants()
            .Where(element => element.Name.LocalName == "PackageReference")
            .Select(element => (string?)element.Attribute("Include") ?? string.Empty)];
        var mtp = packages.Any(package => package.StartsWith("Microsoft.Testing.Platform", StringComparison.OrdinalIgnoreCase))
            || document.Descendants().Any(element =>
                element.Name.LocalName is "UseMicrosoftTestingPlatformRunner" or "TestingPlatformDotnetTestSupport"
                && bool.TryParse(element.Value, out var enabled)
                && enabled);
        var xunit = packages.Any(package => package.StartsWith("xunit", StringComparison.OrdinalIgnoreCase));
        if (!mtp && !xunit)
        {
            throw new InvalidOperationException("The selected project is not a supported test project.");
        }

        return new TestProject
        {
            Name = Path.GetFileNameWithoutExtension(projectPath),
            FilePath = projectPath,
            Framework = mtp ? TestFramework.MicrosoftTestingPlatform : TestFramework.XUnit,
        };
    }

    private static DiscoveredTest CreateDiscoveredTest(string root, TestCase testCase)
    {
        var name = testCase.FullyQualifiedName;
        var parameterStart = name.IndexOf('(');
        var withoutParameters = parameterStart < 0 ? name : name[..parameterStart];
        var segments = withoutParameters.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var method = segments.Length > 0 ? segments[^1] : null;
        var className = segments.Length > 1 ? segments[^2] : null;
        var testNamespace = segments.Length > 2 ? string.Join('.', segments[..^2]) : null;
        var relativeProject = Path.GetRelativePath(root, testCase.ProjectPath).Replace('\\', '/');
        var repositoryIdentity = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var id = CreateIdentity($"{repositoryIdentity}|{relativeProject}|{testCase.Id}");
        return new DiscoveredTest(
            new DiscoveredTestId(id),
            name,
            relativeProject,
            testNamespace,
            className,
            method,
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static IEnumerable<DiscoveredTest> ApplyTestFilters(
        IEnumerable<DiscoveredTest> tests,
        TestDiscoveryRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Namespace))
        {
            tests = tests.Where(test => string.Equals(test.Namespace, request.Namespace, StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(request.ClassName))
        {
            tests = tests.Where(test => string.Equals(test.ClassName, request.ClassName, StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(request.MethodName))
        {
            tests = tests.Where(test => string.Equals(test.MethodName, request.MethodName, StringComparison.Ordinal));
        }

        if (request.Trait is { } trait)
        {
            tests = tests.Where(test => test.Traits.TryGetValue(trait.Name, out var value)
                && value.Equals(trait.Value, StringComparison.Ordinal));
        }

        return tests;
    }

    private static string FormatDiscoveryFilter(TestDiscoveryRequest request)
    {
        string[] parts =
        [
            .. new[]
            {
                (Name: "namespace", Value: request.Namespace),
                (Name: "class", Value: request.ClassName),
                (Name: "method", Value: request.MethodName),
                (Name: "trait", Value: request.Trait?.Name),
                (Name: "traitValue", request.Trait?.Value),
            }
                .Where(part => !string.IsNullOrWhiteSpace(part.Value))
                .Select(part => $"{part.Name}={part.Value}"),
        ];
        return parts.Length == 0 ? "all discovered tests in project" : string.Join(" AND ", parts);
    }

    private void TrimIndexes()
    {
        foreach (var key in _diagnosticRuns.Values
            .OrderByDescending(run => run.CreatedAt)
            .Skip(100)
            .Select(run => run.InvocationId))
        {
            _diagnosticRuns.TryRemove(key, out _);
        }

        foreach (var key in _discoveredTests.Keys.OrderBy(key => key, StringComparer.Ordinal).Skip(10000))
        {
            _discoveredTests.TryRemove(key, out _);
        }

        foreach (var key in _diagnosticContinuations
            .OrderByDescending(item => item.Value.CreatedAt)
            .Skip(1000)
            .Select(item => item.Key))
        {
            _diagnosticContinuations.TryRemove(key, out _);
        }
    }

    private static string EscapeTestFilterValue(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal)
            .Replace("&", "%26", StringComparison.Ordinal)
            .Replace("|", "%7C", StringComparison.Ordinal)
            .Replace("=", "%3D", StringComparison.Ordinal)
            .Replace("!", "%21", StringComparison.Ordinal)
            .Replace("~", "%7E", StringComparison.Ordinal);
    }

    private static string CreateIdentity(string value)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
    }

    private static bool RepositoryPathsEqual(string left, string right)
    {
        return left.Equals(
            right,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetFrameworkRegex();

    private sealed record DiagnosticRun(
        string InvocationId,
        RunId RunId,
        string RepositoryPath,
        string ScopePath,
        DiagnosticOrigin Origin,
        IReadOnlyList<Diagnostic> Diagnostics,
        DateTimeOffset CreatedAt);

    private sealed record DiagnosticContinuation(
        string RepositoryPath,
        DiagnosticQuery Query,
        int Offset,
        DateTimeOffset CreatedAt);

    private sealed record StoredDiscoveredTest(string RepositoryPath, DiscoveredTest Test, string RunnerId);

    private sealed class NuGetQueryContext : IDisposable
    {
        internal NuGetQueryContext(
            string configurationPath,
            Dictionary<string, string> environmentVariables)
        {
            ConfigurationPath = configurationPath;
            EnvironmentVariables = environmentVariables;
        }

        internal string ConfigurationPath { get; }

        internal Dictionary<string, string> EnvironmentVariables { get; }

        public void Dispose()
        {
            EnvironmentVariables.Clear();
            File.Delete(ConfigurationPath);
        }
    }
}
