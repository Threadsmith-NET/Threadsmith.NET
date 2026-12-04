namespace Threadsmith.Tools;

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Threadsmith.Core;

/// <summary>Empty input for the current date/time tool.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record DateTimeInput;

/// <summary>Current UTC and local clock values with timezone metadata.</summary>
public sealed record DateTimeOutput(
    string UtcNow,
    string LocalNow,
    string TimeZoneId,
    string OffsetFromUtc);

/// <summary>Returns the current UTC and host-local date/time.</summary>
public sealed class DateTimeTool : Tool<DateTimeInput, DateTimeOutput>
{
    private readonly ToolDefinition _definition;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="DateTimeTool"/> class.</summary>
    public DateTimeTool(IPromptLoader promptLoader, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(promptLoader);
        _definition = ToolDefinitionFactory
            .Create<DateTimeInput, DateTimeOutput>(
                "datetime",
                () => promptLoader.Get(PromptFileNames.ToolDatetimeDescription),
                ToolCategory.SystemInformation,
                RepositoryTrustLevel.UntrustedInspection,
                ApprovalLevel.None,
                ToolSideEffect.ReadOnly,
                TimeSpan.FromSeconds(2),
                8 * 1024) with
        {
            DisplayName = "Date/Time",
        };
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override Task<ToolExecution<DateTimeOutput>> ExecuteAsync(
        DateTimeInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var utcNow = _timeProvider.GetUtcNow();
        var timezone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(utcNow, timezone);
        var output = new DateTimeOutput(
            utcNow.ToString("O"),
            localNow.ToString("O"),
            timezone.Id,
            localNow.Offset.ToString("c"));
        return Task.FromResult(new ToolExecution<DateTimeOutput>(output, []));
    }

    /// <inheritdoc />
    protected override void ValidateInput(DateTimeInput input)
    {
    }
}

/// <summary>Supported C# script input forms.</summary>
public enum ScriptKind
{
    /// <summary>A C# expression whose value is returned.</summary>
    Expression,

    /// <summary>A C# statement sequence whose final return value is returned.</summary>
    Statement,
}

/// <summary>Input for bounded isolated C# script execution.</summary>
public sealed record CSharpScriptInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>C# expression or statement sequence.</summary>
    public string? Code { get; init; }

    /// <summary>Readable repository-contained .csx source; exclusive with Code.</summary>
    public string? ScriptPath { get; init; }

    /// <summary>Input form: <c>expression</c> or <c>statement</c>.</summary>
    public string Kind { get; init; } = "expression";
}

/// <summary>Bounded C# script outcome.</summary>
public sealed record CSharpScriptOutput(
    bool Success,
    string? Output,
    string? Error,
    int ExecutionMs,
    bool IsTruncated)
{
    /// <summary>Gets the saved session script, including failed worker executions.</summary>
    public string? ScriptPath { get; init; }

    /// <summary>Indicates that a worker deadline expired before a confirmed result.</summary>
    public bool TimedOut { get; init; }
}

/// <summary>Executes C# in a fresh isolated worker process.</summary>
public interface ICSharpScriptEngine
{
    /// <summary>Executes one expression or statement sequence.</summary>
    Task<CSharpScriptOutput> ExecuteAsync(
        string code,
        ScriptKind kind,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>Tracked-process adapter for the Roslyn scripting worker.</summary>
public sealed class CSharpScriptEngine : ICSharpScriptEngine, IAsyncDisposable
{
    private readonly IProcessManager _processManager;
    private readonly IToolConfig _toolConfig;
    private readonly string _workerPath;
    private readonly string _dotnetHostPath;
    private readonly int _maximumWriteBytes;
    private readonly ScriptWorkerPool<ScriptWorkerProcess>? _workerPool;
    private static readonly JsonSerializerOptions OutputJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Initializes a new instance of the <see cref="CSharpScriptEngine"/> class.</summary>
    public CSharpScriptEngine(
        IProcessManager processManager,
        IToolConfig toolConfig,
        string workerPath,
        int maximumWriteBytes = 1024 * 1024,
        ScriptWorkerOptions? workerOptions = null,
        TimeProvider? timeProvider = null,
        string? dotnetHostPath = null)
    {
        ArgumentNullException.ThrowIfNull(processManager);
        ArgumentNullException.ThrowIfNull(toolConfig);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerPath);
        _processManager = processManager;
        _toolConfig = toolConfig;
        _workerPath = Path.GetFullPath(workerPath);
        _dotnetHostPath = dotnetHostPath is null ? "dotnet" : Path.GetFullPath(dotnetHostPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumWriteBytes);
        _maximumWriteBytes = maximumWriteBytes;
        var options = workerOptions ?? new ScriptWorkerOptions
        {
            NumberOfWarmWorkersInPool = toolConfig.Get("csharp_script", "NumberOfWarmWorkersInPool", 1),
            WorkerCreationTimeOut = toolConfig.Get("csharp_script", "WorkerCreationTimeOut", 3000),
        };
        options.Validate();
        if (options.NumberOfWarmWorkersInPool > 0)
        {
            _workerPool = new ScriptWorkerPool<ScriptWorkerProcess>(options, CreateWarmWorkerAsync, timeProvider ?? TimeProvider.System);
        }
    }

    /// <summary>Schedules startup warming without blocking application composition.</summary>
    public void StartWarming() => _workerPool?.Start();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _workerPool?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <inheritdoc />
    public async Task<CSharpScriptOutput> ExecuteAsync(
        string code,
        ScriptKind kind,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(context);
        var timeoutMilliseconds = _toolConfig.Get("csharp_script", "timeout_ms", PermissionConfiguration.ToolsConfigCsharpScriptSettings.DefaultTimeoutMilliseconds);
        var maximumOutputBytes = _toolConfig.Get("csharp_script", "max_output_bytes", 65536);
        var maximumCodeCharacters = _toolConfig.Get("csharp_script", "max_code_characters", 65536);
        var maximumAssemblyNameCharacters = _toolConfig.Get("csharp_script", "max_assembly_name_characters", 128);
        var maximumAssemblySettingCharacters = _toolConfig.Get("csharp_script", "max_assembly_setting_characters", 4096);
        var policy = context.Invocation.SecurityPolicy;
        if (policy is not null)
        {
            context.Invocation.PolicyBinding?.Validate(policy);
            timeoutMilliseconds = policy.ResourceLimits["tools:config:csharp_script:timeout_ms"];
            maximumOutputBytes = policy.ResourceLimits["tools:config:csharp_script:max_output_bytes"];
            maximumCodeCharacters = policy.ResourceLimits["tools:config:csharp_script:max_code_characters"];
            maximumAssemblyNameCharacters = policy.ResourceLimits["tools:config:csharp_script:max_assembly_name_characters"];
            maximumAssemblySettingCharacters = policy.ResourceLimits["tools:config:csharp_script:max_assembly_setting_characters"];
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumOutputBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumOutputBytes, (int.MaxValue - 4096) / 6);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCodeCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumAssemblyNameCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumAssemblySettingCharacters);
        IReadOnlyList<string> allowedAssemblies;
        if (policy is not null)
        {
            allowedAssemblies = policy.ScriptAssemblies;
        }
        else
        {
            var configured = _toolConfig.Get<string?>("csharp_script", "allowed_assemblies", null);
            if (configured?.Length > maximumAssemblySettingCharacters)
            {
                throw new InvalidOperationException("csharp_script input exceeds its configured limits.");
            }

            var action = _toolConfig.Get(
                "csharp_script",
                "assembly_config_action",
                PermissionConfiguration.ToolsConfigCsharpScriptSettings.DefaultAssemblyConfigAction);
            allowedAssemblies = PermissionConfiguration.ToolsConfigCsharpScriptSettings.ResolveAllowedAssemblies(
                configured?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                action);
        }

        if (string.Join(',', allowedAssemblies).Length > maximumAssemblySettingCharacters || code.Length > maximumCodeCharacters)
        {
            throw new InvalidOperationException("csharp_script input exceeds its configured limits.");
        }

        if (!File.Exists(_workerPath))
        {
            throw new FileNotFoundException("The C# scripting worker is unavailable.", _workerPath);
        }

        // Retain the admitted script in the scoped scratchpad before acquiring a worker.
        var scope = ScriptFilePolicy.CreateScope(context.Invocation, _maximumWriteBytes);
        var scriptPath = ScopedFilePaths.ValidateWrite($"script-{context.ToolInvocationId.Value:N}-{Guid.NewGuid():N}.csx", scope);
        var scriptBytes = System.Text.Encoding.UTF8.GetBytes(code);
        if (scriptBytes.Length > _maximumWriteBytes)
        {
            throw new ToolArgumentValidationException("The script exceeds the configured file-write byte limit.");
        }

        await AtomicFileWriter.WriteAsync(scriptPath, scriptBytes, false, () => ScopedFilePaths.ValidateWrite(scriptPath, scope), cancellationToken);

        // Acquire worker ownership before deriving the remaining execution allowance and dispatch request.
        await using var worker = _workerPool is null ? null : await _workerPool.RentAsync(cancellationToken);
        var executionTimeout = context.GetRemainingExecutionTimeout(TimeSpan.FromMilliseconds(timeoutMilliseconds));
        timeoutMilliseconds = executionTimeout == Timeout.InfiniteTimeSpan ? -1 : checked((int)Math.Ceiling(executionTimeout.TotalMilliseconds));
        var workerRequest = new ScriptWorkerRequest
        {
            Available = context.Invocation.ScriptHandlers?.Keys.ToArray() ?? [],
            Code = code,
            FileScope = scope,
            TimeoutMilliseconds = timeoutMilliseconds,
            Kind = kind.ToString(),
            MaximumOutputBytes = maximumOutputBytes,
            MaximumCodeCharacters = maximumCodeCharacters,
            MaximumAssemblyNameCharacters = maximumAssemblyNameCharacters,
            AllowedAssemblies = allowedAssemblies,
        };
        var requestJson = JsonSerializer.Serialize(workerRequest);
        var launch = CreateLaunchRequest();
        var scriptDispatched = false;
        var result = await _processManager.RunAsync(
            launch with
            {
                ToolInvocationId = context.ToolInvocationId,
                RunId = context.RunId,
                ScriptWorker = worker,
                MarkScriptDispatched = () =>
                {
                    scriptDispatched = true;
                    context.MarkScriptDispatched?.Invoke();
                },
                ScriptHandlers = context.Invocation.ScriptHandlers ?? new Dictionary<string, Func<string, CancellationToken, Task<ScriptToolReply>>>(),
                WorkingDirectory = scope.ScratchpadPath,
                EnvironmentVariables = ScriptFilePolicy.TemporaryEnvironment(scope.ScratchpadPath, scope.RepositoryPath),
                Timeout = TimeSpan.FromMilliseconds(timeoutMilliseconds),
                MaximumOutputCharacters = checked((maximumOutputBytes * 6) + 4096),
                StandardInput = requestJson,
                Origin = ProcessRequestOrigin.Host,
            },
            cancellationToken);

        // Distinguish unconfirmed process outcomes from a usable worker result before decoding it.
        if (result.TimedOut)
        {
            var error = scriptDispatched
                ? $"Script execution exceeded {timeoutMilliseconds} ms and the worker was terminated."
                : "The worker timed out before the script was dispatched.";
            return new CSharpScriptOutput(
                false,
                null,
                error,
                (int)Math.Min(result.Duration.TotalMilliseconds, int.MaxValue),
                false)
            { ScriptPath = scriptPath, TimedOut = true };
        }

        if (result.ExitCode != 0 || result.StandardOutputTruncated || result.StandardOutput.Length == 0)
        {
            var error = string.IsNullOrWhiteSpace(result.StandardError)
                ? $"The C# scripting worker exited with code {result.ExitCode} without a usable final result."
                : result.StandardError;
            return new CSharpScriptOutput(
                false,
                null,
                error,
                (int)Math.Min(result.Duration.TotalMilliseconds, int.MaxValue),
                result.StandardOutputTruncated || result.StandardErrorTruncated)
            { ScriptPath = scriptPath };
        }

        try
        {
            var output = JsonSerializer.Deserialize<CSharpScriptOutput>(
                result.StandardOutput,
                OutputJsonOptions)
                ?? throw new InvalidOperationException("The C# scripting worker returned an empty result.");
            return output with { ScriptPath = scriptPath };
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The C# scripting worker returned malformed output.", exception);
        }
    }

    private Task<ScriptWorkerProcess> CreateWarmWorkerAsync(CancellationToken cancellationToken)
    {
        var request = CreateLaunchRequest();
        return ScriptWorkerProcess.CreateAsync(request with { Arguments = [.. request.Arguments, "--warm"] }, cancellationToken);
    }

    private ProcessExecutionRequest CreateLaunchRequest()
    {
        var launchAppHost = !string.Equals(Path.GetExtension(_workerPath), ".dll", StringComparison.OrdinalIgnoreCase);
        var entryAssemblyPath = Assembly.GetEntryAssembly()?.Location
            ?? throw new InvalidOperationException("The host entry assembly path is unavailable.");
        return new ProcessExecutionRequest
        {
            ToolInvocationId = default,
            RunId = default,
            FileName = launchAppHost ? _workerPath : _dotnetHostPath,
            Arguments = launchAppHost ? [] :
            [
                "exec",
                "--runtimeconfig",
                Path.ChangeExtension(entryAssemblyPath, ".runtimeconfig.json"),
                "--depsfile",
                Path.ChangeExtension(entryAssemblyPath, ".deps.json"),
                _workerPath,
            ],
            WorkingDirectory = AppContext.BaseDirectory,
            StandardInput = string.Empty,
            Timeout = Timeout.InfiniteTimeSpan,
            Origin = ProcessRequestOrigin.Host,
        };
    }

    private sealed record ScriptWorkerRequest
    {
        public required IReadOnlyList<string> Available { get; init; }

        public required string Code { get; init; }

        public required string Kind { get; init; }

        public int MaximumOutputBytes { get; init; }

        public required ScriptFileScope FileScope { get; init; }

        public int TimeoutMilliseconds { get; init; }

        public int MaximumCodeCharacters { get; init; } = 65536;

        public int MaximumAssemblyNameCharacters { get; init; } = 128;

        public required IReadOnlyList<string> AllowedAssemblies { get; init; }
    }
}

/// <summary>Runs a bounded C# expression or statement sequence in an isolated worker.</summary>
public sealed class CSharpScriptTool : Tool<CSharpScriptInput, CSharpScriptOutput>
{
    private readonly int _maximumCodeCharacters;
    private readonly int _maximumWriteBytes;
    private readonly ToolDefinition _definition;
    private readonly ICSharpScriptEngine _engine;

    /// <summary>Initializes a new instance of the <see cref="CSharpScriptTool"/> class.</summary>
    public CSharpScriptTool(ICSharpScriptEngine engine, IPromptLoader promptLoader, int maximumCodeCharacters = 65536, int maximumWriteBytes = 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(promptLoader);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCodeCharacters);
        _maximumCodeCharacters = maximumCodeCharacters;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumWriteBytes);
        _maximumWriteBytes = maximumWriteBytes;
        _definition = ToolDefinitionFactory.WithStringEnum(
            ToolDefinitionFactory.Create<CSharpScriptInput, CSharpScriptOutput>(
                "csharp_script",
                () => promptLoader.Render(PromptFileNames.ToolCsharpScriptDescription, new Dictionary<string, string> { ["CSharpScriptingReferencePath"] = ScriptFilePolicy.ReferencePath }),
                ToolCategory.CodeExecution,
                RepositoryTrustLevel.FullyTrustedAutomation,
                ApprovalLevel.None,
                ToolSideEffect.ExecutesCode,
                TimeSpan.FromMilliseconds(PermissionConfiguration.ToolsConfigCsharpScriptSettings.DefaultTimeoutMilliseconds),
                7 * 1024 * 1024) with
            {
                DisplayName = "C# Script",
                EnabledByDefault = false,
                Idempotency = ToolIdempotency.NonIdempotent,
            },
            "kind",
            "expression",
            "expression",
            "statement");
        _definition = ToolDefinitionFactory.WithPropertyDescriptions(
            _definition,
            ("code", "Inline source. Supply exactly one non-null, nonblank source: code or scriptPath."),
            ("scriptPath", "Repository-contained .csx file. Exclusive with code. Bare names select the active scratchpad; paths with directories select from the repository root."));
        _engine = engine;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<CSharpScriptOutput>> ExecuteAsync(
        CSharpScriptInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var source = context.PreparedScriptSource ?? await PrepareSourceAsync(input, context, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Invocation.SecurityPolicy is { } policy)
        {
            context.Invocation.PolicyBinding?.Validate(policy);
        }

        var kind = Enum.Parse<ScriptKind>(input.Kind, ignoreCase: true);
        var output = await _engine.ExecuteAsync(source.Code, kind, context, cancellationToken);

        var sources = new List<ToolProvenanceSource>();
        if (source.SourcePath is { } original)
        {
            sources.Add(new ToolProvenanceSource("file", original));
        }

        if (output.ScriptPath is { } path)
        {
            sources.Add(new ToolProvenanceSource("file", path));
        }

        var failure = output.Success
            ? null
            : new ToolExecutionFailure(
                output.TimedOut ? ToolErrorClassification.Timeout : ToolErrorClassification.ExecutionFailure,
                string.IsNullOrWhiteSpace(output.Error) ? "C# script execution failed." : output.Error);
        return new ToolExecution<CSharpScriptOutput>(output, sources, output.IsTruncated, Failure: failure);
    }

    /// <summary>Captures one immutable source after tool admission.</summary>
    internal async Task<PreparedCSharpScriptSource> PrepareSourceAsync(
        CSharpScriptInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        ValidateInput(input);
        cancellationToken.ThrowIfCancellationRequested();
        var scope = ScriptFilePolicy.CreateScope(context.Invocation, _maximumWriteBytes);
        var maximumCharacters = context.Invocation.SecurityPolicy is { } policy
            ? policy.ResourceLimits["tools:config:csharp_script:max_code_characters"] : _maximumCodeCharacters;
        var source = input.Code is { } code
            ? new PreparedCSharpScriptSource(code, null)
            : await ScriptFilePolicy.ReadSourceAsync(input.ScriptPath ?? throw new ToolArgumentValidationException("scriptPath is required."), context.Invocation, scope, maximumCharacters, cancellationToken);
        if (source.Code.Length > maximumCharacters)
        {
            throw new ToolArgumentValidationException($"code is limited to {maximumCharacters} characters.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(source.Code);
        return source;
    }

    /// <inheritdoc />
    protected override void ValidateInput(CSharpScriptInput input)
    {
        if ((input.Code is null) == (input.ScriptPath is null))
        {
            throw new ToolArgumentValidationException("Supply exactly one of code or scriptPath.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(input.Code ?? input.ScriptPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Kind);
        if (input.Code?.Length > _maximumCodeCharacters)
        {
            throw new ToolArgumentValidationException($"code is limited to {_maximumCodeCharacters} characters.");
        }

        if (!Enum.TryParse(input.Kind, ignoreCase: true, out ScriptKind kind)
            || !Enum.IsDefined(kind))
        {
            throw new ToolArgumentValidationException("kind must be 'expression' or 'statement'.");
        }
    }

    /// <inheritdoc />
    protected override string? GetExecutable(CSharpScriptInput input)
    {
        return "dotnet";
    }
}
