namespace Threadsmith.Tools;

using System.Text;
using System.Text.Json;
using Threadsmith.Core;

/// <summary>Inspects NuGet dependency and advisory health without restoring or mutating packages.</summary>
public sealed class NuGetHealthTool : Tool<NuGetDependencyHealthRequest, NuGetDependencyHealthResult>
{
    private readonly NativeValidationModelProjection _projection;
    private readonly ToolDefinition _definition;
    private readonly INativeValidationToolService _service;

    /// <summary>Initializes a new instance of the <see cref="NuGetHealthTool"/> class.</summary>
    public NuGetHealthTool(INativeValidationToolService service, IPromptLoader promptLoader, ValidationResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        _projection = new NativeValidationModelProjection(limits);
        _definition = NativeValidationToolDefinitions.Create<NuGetDependencyHealthRequest, NuGetDependencyHealthResult>(
            "nuget_health",
            promptLoader,
            PromptFileNames.ToolNugetHealthDescription,
            RepositoryTrustLevel.TrustedBuild,
            executable: true);
        _service = service;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<NuGetDependencyHealthResult>> ExecuteAsync(
        NuGetDependencyHealthRequest input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var result = await _service.InspectPackagesAsync(
            context.Invocation.RepositoryPath,
            context.RunId,
            input with { ExecutionTimeout = context.ExecutionTimeout is null ? null : context.GetRemainingExecutionTimeout(Definition.Timeout) },
            cancellationToken);
        return new(
            result,
            result.Sources.Select(source => new ToolProvenanceSource("nuget", source, input.ProjectPath)).ToArray(),
            result.IsTruncated,
            ModelResultContent: _projection.Create(result));
    }

    /// <inheritdoc />
    protected override void ValidateInput(NuGetDependencyHealthRequest input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.ProjectPath);
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        NuGetDependencyHealthRequest input,
        ToolInvocationContext context)
    {
        var directory = Path.GetDirectoryName(input.ProjectPath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
        return [input.ProjectPath, Path.Combine(directory, "obj", "project.assets.json")];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(NuGetDependencyHealthRequest input)
    {
        return input.SourceMode == PackageHealthSourceMode.ConfiguredSources ? "dotnet" : null;
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetSecretReferences(NuGetDependencyHealthRequest input)
    {
        return input.SourceMode == PackageHealthSourceMode.ConfiguredSources
            ? _service.ConfiguredSecretReferences
            : [];
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetNetworkHosts(NuGetDependencyHealthRequest input)
    {
        return input.SourceMode == PackageHealthSourceMode.ConfiguredSources
            ? _service.ConfiguredNetworkHosts
            : [];
    }
}

/// <summary>Runs a typed exploratory .NET build.</summary>
public sealed class DotNetBuildTool : NativeValidationTargetTool<BuildToolRequest>
{
    /// <summary>Initializes a new instance of the <see cref="DotNetBuildTool"/> class.</summary>
    public DotNetBuildTool(INativeValidationToolService service, IPromptLoader promptLoader, ValidationResourceLimits? limits = null)
        : base(
            service,
            NativeValidationToolDefinitions.Create<BuildToolRequest, ValidationToolResult>(
                "dotnet_build",
                promptLoader,
                PromptFileNames.ToolDotnetBuildDescription,
                RepositoryTrustLevel.TrustedBuild,
                executable: true),
            limits)
    {
    }

    /// <inheritdoc />
    protected override Task<ValidationToolResult> RunAsync(
        string repositoryPath,
        RunId runId,
        BuildToolRequest input,
        CancellationToken cancellationToken)
    {
        return Service.BuildAsync(repositoryPath, runId, input, cancellationToken);
    }
}

/// <summary>Runs analyzers through a typed exploratory build.</summary>
public sealed class DotNetAnalyzerTool : NativeValidationTargetTool<AnalyzerToolRequest>
{
    /// <summary>Initializes a new instance of the <see cref="DotNetAnalyzerTool"/> class.</summary>
    public DotNetAnalyzerTool(INativeValidationToolService service, IPromptLoader promptLoader, ValidationResourceLimits? limits = null)
        : base(
            service,
            NativeValidationToolDefinitions.Create<AnalyzerToolRequest, ValidationToolResult>(
                "dotnet_analyzers",
                promptLoader,
                PromptFileNames.ToolDotnetAnalyzersDescription,
                RepositoryTrustLevel.TrustedBuild,
                executable: true),
            limits)
    {
    }

    /// <inheritdoc />
    protected override Task<ValidationToolResult> RunAsync(
        string repositoryPath,
        RunId runId,
        AnalyzerToolRequest input,
        CancellationToken cancellationToken)
    {
        return Service.AnalyzeAsync(repositoryPath, runId, input, cancellationToken);
    }
}

/// <summary>Checks formatter drift without writing repository files.</summary>
public sealed class DotNetFormatCheckTool : Tool<FormatCheckRequest, ValidationToolResult>
{
    private readonly NativeValidationModelProjection _projection;
    private readonly ToolDefinition _definition;
    private readonly INativeValidationToolService _service;

    /// <summary>Initializes a new instance of the <see cref="DotNetFormatCheckTool"/> class.</summary>
    public DotNetFormatCheckTool(INativeValidationToolService service, IPromptLoader promptLoader, ValidationResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        _projection = new NativeValidationModelProjection(limits);
        _definition = NativeValidationToolDefinitions.Create<FormatCheckRequest, ValidationToolResult>(
            "dotnet_format_check",
            promptLoader,
            PromptFileNames.ToolDotnetFormatCheckDescription,
            RepositoryTrustLevel.TrustedBuild,
            executable: true);
        _service = service;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<ValidationToolResult>> ExecuteAsync(
        FormatCheckRequest input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var result = await ConversationReceiptChecks.ObserveAsync(
            context,
            Definition.Id,
            input.TargetPath,
            "format --verify-no-changes",
            token => _service.CheckFormatAsync(
            context.Invocation.RepositoryPath,
            context.RunId,
            input with { ExecutionTimeout = context.ExecutionTimeout is null ? null : context.GetRemainingExecutionTimeout(Definition.Timeout) },
            token),
            cancellationToken);
        return new(
            result,
            [new ToolProvenanceSource("validation", result.InvocationId, result.EffectiveScope)],
            result.IsTruncated,
            ModelResultContent: _projection.Create(result));
    }

    /// <inheritdoc />
    protected override void ValidateInput(FormatCheckRequest input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.TargetPath);
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        FormatCheckRequest input,
        ToolInvocationContext context)
    {
        return [input.TargetPath];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(FormatCheckRequest input)
    {
        return "dotnet";
    }
}

/// <summary>Flat model-facing diagnostic filters.</summary>
public sealed record DiagnosticQueryInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Optional exact invocation identity.</summary>
    public string? InvocationId { get; init; }

    /// <summary>Optional owning run identity.</summary>
    public Guid? RunId { get; init; }

    /// <summary>Exact applied edit identity from automatic feedback; reads retained advisory evidence without a build.</summary>
    public Guid? EditEffectId { get; init; }

    /// <summary>Exact semantic revision from that feedback; prevents pages from mixing snapshots.</summary>
    public long? EditRevision { get; init; }

    /// <summary>Zero-based offset into filtered edit diagnostics; use the returned nextDiagnosticOffset.</summary>
    public int DiagnosticOffset { get; init; }

    /// <summary>Optional exact project.</summary>
    public string? Project { get; init; }

    /// <summary>Optional repository-relative file.</summary>
    public string? File { get; init; }

    /// <summary>Optional exact diagnostic code.</summary>
    public string? Code { get; init; }

    /// <summary>Optional severity.</summary>
    public DiagnosticSeverity? Severity { get; init; }

    /// <summary>Optional origin.</summary>
    public DiagnosticOrigin? Origin { get; init; }

    /// <summary>Optional baseline classification.</summary>
    public DiagnosticClassification? BaselineClass { get; init; }

    /// <summary>Optional opaque host-issued token for the next page.</summary>
    public string? ContinuationToken { get; init; }
}

/// <summary>Queries normalized exploratory diagnostics.</summary>
public sealed class DiagnosticQueryTool : Tool<DiagnosticQueryInput, DiagnosticQueryResult>
{
    private readonly NativeValidationModelProjection _projection;
    private readonly ToolDefinition _definition;
    private readonly INativeValidationToolService _service;
    private readonly ISourceEditAnalyzer? _editAnalyzer;

    /// <summary>Initializes a new instance of the <see cref="DiagnosticQueryTool"/> class.</summary>
    public DiagnosticQueryTool(INativeValidationToolService service, IPromptLoader promptLoader, ValidationResourceLimits? limits = null, ISourceEditAnalyzer? editAnalyzer = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        _projection = new NativeValidationModelProjection(limits);
        _definition = NativeValidationToolDefinitions.Create<DiagnosticQueryInput, DiagnosticQueryResult>(
            "diagnostic_query",
            promptLoader,
            PromptFileNames.ToolDiagnosticQueryDescription,
            RepositoryTrustLevel.TrustedRead,
            executable: false);
        _service = service;
        _editAnalyzer = editAnalyzer;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<DiagnosticQueryResult>> ExecuteAsync(
        DiagnosticQueryInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (input.EditEffectId is { } effectId)
        {
            ValidateInput(input);
            return QueryEditDiagnostics(input, context, effectId, cancellationToken);
        }

        var query = new DiagnosticQuery
        {
            InvocationId = input.InvocationId,
            RunId = input.RunId is { } runId ? new RunId(runId) : null,
            Project = input.Project,
            File = input.File,
            Code = input.Code,
            Severity = input.Severity,
            Origin = input.Origin,
            BaselineClass = input.BaselineClass,
            ContinuationToken = input.ContinuationToken,
        };
        var result = await _service.QueryDiagnosticsAsync(
            context.Invocation.RepositoryPath,
            query,
            cancellationToken);
        DiagnosticQueryItem[] allowed = [.. result.Items.Where(item => IsAllowed(item, context.Invocation))];
        var omitted = allowed.Length != result.Items.Count;
        result = result with
        {
            Items = allowed,
            Total = omitted ? allowed.Length : result.Total,
        };
        var isTruncated = result.ContinuationToken is not null || omitted;
        return new(
            result,
            [new ToolProvenanceSource("diagnostic-index", input.InvocationId ?? "current")],
            isTruncated,
            ModelResultContent: _projection.Create(result, isTruncated));
    }

    /// <inheritdoc />
    protected override void ValidateInput(DiagnosticQueryInput input)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(input.DiagnosticOffset);
        if (input.EditEffectId is { } effectId)
        {
            if (effectId == Guid.Empty || input.EditRevision is null or < 0
                || input.InvocationId is not null || input.ContinuationToken is not null || input.BaselineClass is not null)
            {
                throw new ToolArgumentValidationException("Edit diagnostic queries require an exact editEffectId and editRevision; native invocation, baseline and continuation selectors cannot be combined with them.");
            }
        }
        else if (input.EditRevision is not null || input.DiagnosticOffset != 0)
        {
            throw new ToolArgumentValidationException("Edit revision and diagnostic offset require editEffectId.");
        }

        if (input.ContinuationToken is { Length: > 128 })
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Diagnostic continuation token exceeds the host limit.");
        }

        if (new[] { input.InvocationId, input.Project, input.File, input.Code }
            .Any(value => value is { Length: > 1024 }))
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Diagnostic query text exceeds host limits.");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        DiagnosticQueryInput input,
        ToolInvocationContext context)
    {
        return input.File is null ? [] : [input.File];
    }

    private static bool IsAllowed(DiagnosticQueryItem item, ToolInvocationContext context)
    {
        try
        {
            _ = ToolPathRules.NormalizeAndValidate(item.ScopePath, context);
            if (item.Diagnostic.File is not null)
            {
                _ = ToolPathRules.NormalizeAndValidate(item.Diagnostic.File, context);
            }

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private ToolExecution<DiagnosticQueryResult> QueryEditDiagnostics(
        DiagnosticQueryInput input,
        ToolExecutionContext context,
        Guid effectId,
        CancellationToken cancellationToken)
    {
        if (context.Invocation.IsChildAgent || context.Invocation.WorkspaceId is not { } workspaceId || _editAnalyzer is null)
        {
            throw new ToolArgumentValidationException("Retained edit diagnostics require the owning parent session and semantic workspace.");
        }

        var analysis = _editAnalyzer.GetLatestAnalysis(context.SessionId, input.RunId is { } run ? new RunId(run) : context.RunId, workspaceId, effectId)
            ?? throw new ToolArgumentValidationException("The requested edit diagnostics are no longer retained for this session, run and workspace.");
        if (analysis.EffectId != effectId || analysis.Revision != input.EditRevision)
        {
            throw new ToolArgumentValidationException("The requested edit revision is no longer current; review the latest feedback before paging its diagnostics.");
        }

        var pathAccess = new Dictionary<string, bool>(StringComparer.Ordinal);
        var filterFile = input.File?.Replace('\\', '/');
        bool Matches(SourceEditDiagnostic item)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((input.Project is not null && !string.Equals(item.Project, input.Project, StringComparison.OrdinalIgnoreCase))
                || (filterFile is not null && !string.Equals(item.File?.Replace('\\', '/'), filterFile, StringComparison.Ordinal))
                || (input.Code is not null && !string.Equals(item.Code, input.Code, StringComparison.Ordinal))
                || (input.Severity is { } severity && item.Severity != severity)
                || (input.Origin is { } origin && item.Producer != (origin == DiagnosticOrigin.Compiler ? "compiler" : "analyzer")))
            {
                return false;
            }

            if (item.File is null)
            {
                return true;
            }

            if (pathAccess.TryGetValue(item.File, out var allowed))
            {
                return allowed;
            }

            try
            {
                _ = ToolPathRules.NormalizeAndValidate(item.File, context.Invocation);
                allowed = true;
            }
            catch (UnauthorizedAccessException)
            {
                allowed = false;
            }

            pathAccess.Add(item.File, allowed);
            return allowed;
        }

        var matches = analysis.Diagnostics.Where(Matches);
        var total = matches.Count();
        var page = SourceEditAnalysisProjection.Bound(analysis with { Diagnostics = matches.Skip(input.DiagnosticOffset).Take(64).ToArray() }, prioritize: false);
        var next = input.DiagnosticOffset + page.Analysis.Diagnostics.Count;
        var result = new DiagnosticQueryResult([], total, null)
        {
            EditAnalysis = page.Analysis,
            DiagnosticOffset = input.DiagnosticOffset,
            NextDiagnosticOffset = next < total ? next : null,
            DiagnosticTextTruncated = page.TextTruncated,
            OmittedScopeDetailCount = page.OmittedScopeDetailCount,
        };
        var truncated = next < total || page.TextTruncated || page.OmittedScopeDetailCount > 0;
        return new(result, [new ToolProvenanceSource("source-edit-analysis", effectId.ToString("D"))], truncated, ModelResultContent: _projection.Create(result, truncated));
    }
}

/// <summary>Discovers stable test identities in one supported project.</summary>
public sealed class TestDiscoveryTool : Tool<TestDiscoveryRequest, TestDiscoveryResult>
{
    private readonly NativeValidationModelProjection _projection;
    private readonly ToolDefinition _definition;
    private readonly INativeValidationToolService _service;

    /// <summary>Initializes a new instance of the <see cref="TestDiscoveryTool"/> class.</summary>
    public TestDiscoveryTool(INativeValidationToolService service, IPromptLoader promptLoader, ValidationResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        _projection = new NativeValidationModelProjection(limits);
        _definition = NativeValidationToolDefinitions.Create<TestDiscoveryRequest, TestDiscoveryResult>(
            "test_discover",
            promptLoader,
            PromptFileNames.ToolTestDiscoverDescription,
            RepositoryTrustLevel.TrustedBuild,
            executable: true);
        _service = service;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<TestDiscoveryResult>> ExecuteAsync(
        TestDiscoveryRequest input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var result = await _service.DiscoverTestsAsync(
            context.Invocation.RepositoryPath,
            context.RunId,
            input with { ExecutionTimeout = context.ExecutionTimeout is null ? null : context.GetRemainingExecutionTimeout(Definition.Timeout) },
            cancellationToken);
        return new(
            result,
            [new ToolProvenanceSource("test-discovery", input.ProjectPath, result.DiscoveryId)],
            result.IsTruncated,
            ModelResultContent: _projection.Create(result));
    }

    /// <inheritdoc />
    protected override void ValidateInput(TestDiscoveryRequest input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.ProjectPath);
        if (input.Trait is { } trait)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(trait.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(trait.Value);
            if (trait.Name.Length > 128
                || trait.Name.Any(character => !char.IsAsciiLetterOrDigit(character)
                    && character is not '_' and not '.'))
            {
                throw new ArgumentException("Trait names contain only ASCII letters, digits, underscores, and periods.", nameof(input));
            }
        }

        var oversized = new[] { input.Namespace, input.ClassName, input.MethodName, input.Trait?.Name, input.Trait?.Value }
            .FirstOrDefault(value => value is { Length: > 512 });
        if (oversized is not null)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Test discovery filters exceed host limits.");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        TestDiscoveryRequest input,
        ToolInvocationContext context)
    {
        return [input.ProjectPath];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(TestDiscoveryRequest input)
    {
        return "dotnet";
    }
}

/// <summary>Flat model-facing request for one host-issued test identity.</summary>
public sealed record TargetedTestInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Host-issued discovery identity.</summary>
    public required string TestId { get; init; }

    /// <summary>Closed build configuration.</summary>
    public DotNetBuildConfiguration Configuration { get; init; }

    /// <summary>Optional validated target framework.</summary>
    public string? TargetFramework { get; init; }
}

/// <summary>Runs exactly one previously discovered stable test identity.</summary>
public sealed class TargetedTestTool : Tool<TargetedTestInput, TargetedTestResult>
{
    private readonly NativeValidationModelProjection _projection;
    private readonly ToolDefinition _definition;
    private readonly INativeValidationToolService _service;

    /// <summary>Initializes a new instance of the <see cref="TargetedTestTool"/> class.</summary>
    public TargetedTestTool(INativeValidationToolService service, IPromptLoader promptLoader, ValidationResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        _projection = new NativeValidationModelProjection(limits);
        _definition = NativeValidationToolDefinitions.Create<TargetedTestInput, TargetedTestResult>(
            "test_run_targeted",
            promptLoader,
            PromptFileNames.ToolTestRunTargetedDescription,
            RepositoryTrustLevel.TrustedBuild,
            executable: true);
        _service = service;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<TargetedTestResult>> ExecuteAsync(
        TargetedTestInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var request = CreateRequest(input);
        var result = await ConversationReceiptChecks.ObserveAsync(
            context,
            Definition.Id,
            request.TestId.Value,
            JsonSerializer.Serialize(request),
            token => _service.RunTargetedTestAsync(
            context.Invocation.RepositoryPath,
            context.RunId,
            request with { ExecutionTimeout = context.ExecutionTimeout is null ? null : context.GetRemainingExecutionTimeout(Definition.Timeout) },
            token),
            cancellationToken);
        return new(
            result,
            [new ToolProvenanceSource("test", result.Test.Id.Value, result.EffectiveFilter)],
            result.IsTruncated,
            ModelResultContent: _projection.Create(result));
    }

    /// <inheritdoc />
    protected override void ValidateInput(TargetedTestInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.TestId);
        if (input.TestId.Length > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Test identity exceeds the host limit.");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        TargetedTestInput input,
        ToolInvocationContext context)
    {
        return [_service.ResolveTestProjectPath(context.RepositoryPath, CreateRequest(input).TestId)];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(TargetedTestInput input)
    {
        return "dotnet";
    }

    private static TargetedTestRequest CreateRequest(TargetedTestInput input)
    {
        return new TargetedTestRequest
        {
            TestId = new DiscoveredTestId(input.TestId),
            Configuration = input.Configuration,
            TargetFramework = input.TargetFramework,
        };
    }
}

/// <summary>Common adapter for closed target-based validation tools.</summary>
public abstract class NativeValidationTargetTool<TRequest> : Tool<TRequest, ValidationToolResult>
    where TRequest : DotNetValidationTargetRequest
{
    private readonly NativeValidationModelProjection _projection;
    private readonly ToolDefinition _definition;

    /// <summary>Initializes a new instance of the <see cref="NativeValidationTargetTool{TRequest}"/> class.</summary>
    protected NativeValidationTargetTool(INativeValidationToolService service, ToolDefinition definition, ValidationResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        _projection = new NativeValidationModelProjection(limits);
        ArgumentNullException.ThrowIfNull(definition);
        Service = service;
        _definition = definition;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <summary>Gets the reusable validation facade.</summary>
    protected INativeValidationToolService Service { get; }

    /// <inheritdoc />
    public override async Task<ToolExecution<ValidationToolResult>> ExecuteAsync(
        TRequest input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var result = await ConversationReceiptChecks.ObserveAsync(
            context,
            Definition.Id,
            input.TargetPath,
            JsonSerializer.Serialize(input),
            token => RunAsync(
            context.Invocation.RepositoryPath,
            context.RunId,
            input with { ExecutionTimeout = context.ExecutionTimeout is null ? null : context.GetRemainingExecutionTimeout(Definition.Timeout) },
            token),
            cancellationToken);
        return new(
            result,
            [new ToolProvenanceSource("validation", result.InvocationId, result.EffectiveScope)],
            result.IsTruncated,
            ModelResultContent: _projection.Create(result));
    }

    /// <inheritdoc />
    protected override void ValidateInput(TRequest input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.TargetPath);
        if (input.TargetFramework is { Length: > 64 })
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Target framework exceeds the host limit.");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        TRequest input,
        ToolInvocationContext context)
    {
        return [input.TargetPath];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(TRequest input)
    {
        return "dotnet";
    }

    /// <summary>Dispatches the specific closed operation.</summary>
    protected abstract Task<ValidationToolResult> RunAsync(
        string repositoryPath,
        RunId runId,
        TRequest input,
        CancellationToken cancellationToken);
}

/// <summary>Creates common Plan-42 tool definitions.</summary>
internal static class NativeValidationToolDefinitions
{
    /// <summary>Creates a bounded native validation tool definition.</summary>
    internal static ToolDefinition Create<TInput, TOutput>(
        string id,
        IPromptLoader promptLoader,
        string promptFileName,
        RepositoryTrustLevel trust,
        bool executable)
    {
        ArgumentNullException.ThrowIfNull(promptLoader);
        return ToolDefinitionFactory.Create<TInput, TOutput>(
            id,
            () => promptLoader.Get(promptFileName),
            executable ? ToolCategory.ProcessExecution : ToolCategory.RepositoryInspection,
            trust,
            ApprovalLevel.None,
            executable ? ToolSideEffect.ExecutesCode : ToolSideEffect.ReadOnly,
            executable ? TimeSpan.FromMilliseconds(new ValidationResourceLimits().TimeoutMilliseconds) : TimeSpan.FromSeconds(10),
            1024 * 1024) with
        {
            // Source changes can require the same validation request again.
            NumberOfExactToolInvocationsPerTurn = int.MaxValue,
        };
    }
}

/// <summary>Creates bounded model-facing projections while retaining audit-rich native results host-side.</summary>
internal sealed class NativeValidationModelProjection
{
    private readonly ValidationResourceLimits _limits;

    /// <summary>Initializes a new instance of the <see cref="NativeValidationModelProjection"/> class.</summary>
    internal NativeValidationModelProjection(ValidationResourceLimits? limits)
    {
        _limits = limits ?? new();
        _limits.Validate();
    }

    private static readonly JsonSerializerOptions ModelJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Projects package health for model consumption.</summary>
    internal string Create(NuGetDependencyHealthResult result)
    {
        var bounds = new TextBounds();
        var dependencies = result.Dependencies
            .Take(_limits.MaximumModelDependencies)
            .Select(dependency => new
            {
                id = bounds.Bound(dependency.Id, _limits.MaximumModelNameCharacters),
                version = bounds.Bound(dependency.ResolvedVersion, _limits.MaximumModelIdentifierCharacters),
                direct = dependency.IsDirect,
                framework = bounds.Bound(dependency.TargetFramework, _limits.MaximumModelIdentifierCharacters),
            })
            .ToArray();
        var advisories = result.Advisories
            .Take(_limits.MaximumModelAdvisories)
            .Select(advisory => new
            {
                package = bounds.Bound(advisory.PackageId, _limits.MaximumModelNameCharacters),
                version = bounds.Bound(advisory.ResolvedVersion, _limits.MaximumModelIdentifierCharacters),
                kind = advisory.Kind.ToString(),
                severity = bounds.Bound(advisory.Severity, _limits.MaximumModelLabelCharacters),
                url = bounds.BoundNullable(advisory.AdvisoryUrl, _limits.MaximumModelMessageCharacters),
            })
            .ToArray();
        return JsonSerializer.Serialize(
            new
            {
                authority = result.Authority.ToString(),
                complete = result.IsComplete,
                offline = result.IsOffline,
                stale = result.IsStale,
                dependencies,
                omittedDependencies = result.Dependencies.Count - dependencies.Length,
                advisories,
                omittedAdvisories = result.Advisories.Count - advisories.Length,
                omissions = result.Omissions.Take(_limits.MaximumModelOmissions).Select(omission => bounds.Bound(omission, _limits.MaximumModelSummaryCharacters)).ToArray(),
                omittedOmissions = Math.Max(0, result.Omissions.Count - _limits.MaximumModelOmissions),
                truncated = bounds.IsTruncated || result.IsTruncated || dependencies.Length != result.Dependencies.Count
                    || advisories.Length != result.Advisories.Count || result.Omissions.Count > _limits.MaximumModelOmissions,
            },
            ModelJsonOptions);
    }

    /// <summary>Projects build, analyzer, or formatting evidence for model consumption.</summary>
    internal string Create(ValidationToolResult result)
    {
        var bounds = new TextBounds();
        var diagnostics = result.Diagnostics
            .Take(_limits.MaximumModelDiagnostics)
            .Select(diagnostic => CreateDiagnostic(diagnostic, bounds))
            .ToArray();
        return JsonSerializer.Serialize(
            new
            {
                success = result.Succeeded,
                timedOut = result.TimedOut,
                diagnostics,
                omittedDiagnostics = result.Diagnostics.Count - diagnostics.Length,
                output = result.Succeeded ? null : bounds.Bound(result.Output, _limits.MaximumModelOutputCharacters),
                truncated = bounds.IsTruncated || result.IsTruncated || diagnostics.Length != result.Diagnostics.Count,
            },
            ModelJsonOptions);
    }

    /// <summary>Projects one diagnostic page without repeated run provenance.</summary>
    internal string Create(DiagnosticQueryResult result, bool isTruncated)
    {
        if (result.EditAnalysis is { } editAnalysis)
        {
            var projected = SourceEditAnalysisProjection.Create(new SourceEditFeedbackPage(
                editAnalysis, result.Total - editAnalysis.Diagnostics.Count, result.OmittedScopeDetailCount ?? 0, result.DiagnosticTextTruncated ?? false));
            projected["TotalMatchingDiagnostics"] = result.Total;
            projected["DiagnosticOffset"] = result.DiagnosticOffset;
            projected["NextDiagnosticOffset"] = result.NextDiagnosticOffset;
            return projected.ToJsonString();
        }

        var bounds = new TextBounds();
        return JsonSerializer.Serialize(
            new
            {
                total = result.Total,
                diagnostics = result.Items.Select(item => CreateDiagnostic(item.Diagnostic, bounds)).ToArray(),
                continuationToken = result.ContinuationToken,
                truncated = bounds.IsTruncated || isTruncated,
            },
            ModelJsonOptions);
    }

    /// <summary>Projects stable discovered test identities for model consumption.</summary>
    internal string Create(TestDiscoveryResult result)
    {
        var bounds = new TextBounds();
        var tests = result.Tests
            .Take(_limits.MaximumModelTests)
            .Select(test => new
            {
                id = bounds.Bound(test.Id.Value, _limits.MaximumModelIdentifierCharacters),
                name = bounds.Bound(test.FullyQualifiedName, _limits.MaximumModelPathCharacters),
                project = bounds.Bound(test.ProjectPath, _limits.MaximumModelPathCharacters),
            })
            .ToArray();
        return JsonSerializer.Serialize(
            new
            {
                tests,
                truncated = bounds.IsTruncated || result.IsTruncated || tests.Length != result.Tests.Count,
                omittedTests = result.Tests.Count - tests.Length,
            },
            ModelJsonOptions);
    }

    /// <summary>Projects targeted test outcome while omitting successful raw output.</summary>
    internal string Create(TargetedTestResult result)
    {
        var bounds = new TextBounds();
        return JsonSerializer.Serialize(
            new
            {
                test = new
                {
                    id = bounds.Bound(result.Test.Id.Value, _limits.MaximumModelIdentifierCharacters),
                    name = bounds.Bound(result.Test.FullyQualifiedName, _limits.MaximumModelPathCharacters),
                    project = bounds.Bound(result.Test.ProjectPath, _limits.MaximumModelPathCharacters),
                },
                outcome = result.Outcome.ToString(),
                passed = result.Passed,
                failed = result.Failed,
                skipped = result.Skipped,
                timedOut = result.TimedOut,
                output = result.Outcome == TestOutcome.Passed ? null : bounds.Bound(result.Output, _limits.MaximumModelOutputCharacters),
                attachments = result.Attachments.Take(_limits.MaximumModelAttachments).Select(attachment => bounds.Bound(attachment, _limits.MaximumModelPathCharacters)).ToArray(),
                truncated = bounds.IsTruncated || result.IsTruncated || result.Attachments.Count > _limits.MaximumModelAttachments,
            },
            ModelJsonOptions);
    }

    private object CreateDiagnostic(Diagnostic diagnostic, TextBounds bounds)
    {
        return new
        {
            code = bounds.Bound(diagnostic.Code, _limits.MaximumModelIdentifierCharacters),
            severity = diagnostic.Severity.ToString(),
            project = bounds.Bound(diagnostic.Project, _limits.MaximumModelSummaryCharacters),
            framework = bounds.Bound(diagnostic.TargetFramework, _limits.MaximumModelIdentifierCharacters),
            file = bounds.BoundNullable(diagnostic.File, _limits.MaximumModelPathCharacters),
            range = diagnostic.Range,
            message = bounds.Bound(diagnostic.Message, _limits.MaximumModelMessageCharacters),
            classification = diagnostic.Classification.ToString(),
        };
    }

    /// <summary>Tracks text clipping for one projection without sharing mutable state across calls.</summary>
    private sealed class TextBounds
    {
        internal bool IsTruncated { get; private set; }

        internal string Bound(string value, int maximumCharacters)
        {
            ArgumentNullException.ThrowIfNull(value);
            var builder = new StringBuilder(Math.Min(value.Length, maximumCharacters));
            foreach (var rune in value.EnumerateRunes())
            {
                if (rune.Utf16SequenceLength > maximumCharacters - builder.Length)
                {
                    IsTruncated = true;
                    break;
                }

                builder.Append(rune.ToString());
            }

            return builder.ToString();
        }

        internal string? BoundNullable(string? value, int maximumCharacters)
        {
            return value is null ? null : Bound(value, maximumCharacters);
        }
    }
}
