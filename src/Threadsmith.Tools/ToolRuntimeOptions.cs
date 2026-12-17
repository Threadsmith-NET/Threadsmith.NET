namespace Threadsmith.Tools;

using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Threadsmith.Core;

/// <summary>Overrides the declared runtime limits of built-in and dynamically registered tools.</summary>
public sealed record ToolRuntimeOptions
{
    /// <summary>Limits for tool activity text and diagnostic summaries.</summary>
    public ToolPresentationLimits Presentation { get; init; } = new();

    /// <summary>Optional limits applied to every tool before tool-specific overrides.</summary>
    public ToolRuntimeOverride Defaults { get; init; } = new();

    /// <summary>Overrides identified by registered tool ID; a list preserves IDs containing configuration separators.</summary>
    public List<ToolRuntimeToolOverride> ByTool { get; init; } = [];
}

/// <summary>Optional runtime overrides; omitted values retain the normalized tool defaults.</summary>
public record ToolRuntimeOverride
{
    /// <summary>Whole-operation execution timeout in milliseconds; -1 is unlimited unless a mandatory ceiling applies.</summary>
    public int? TimeoutMilliseconds { get; init; }

    /// <summary>Maximum serialized result bytes.</summary>
    public int? MaximumOutputBytes { get; init; }

    /// <summary>Maximum concurrent invocations per built-in tool or shared external source.</summary>
    public int? MaximumSourceConcurrency { get; init; }

    /// <summary>Rejects invalid overrides before tool registration.</summary>
    public void Validate()
    {
        if (TimeoutMilliseconds is <= 0 and not -1)
        {
            throw new ArgumentOutOfRangeException(nameof(TimeoutMilliseconds));
        }

        if (MaximumOutputBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumOutputBytes));
        }

        if (MaximumSourceConcurrency is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumSourceConcurrency));
        }
    }
}

/// <summary>Runtime overrides for one registered tool, including colon-qualified MCP IDs.</summary>
public sealed record ToolRuntimeToolOverride : ToolRuntimeOverride
{
    /// <summary>Maximum total exact invocations per turn; omitted retains the declaration and zero permits one.</summary>
    public int? NumberOfExactToolInvocationsPerTurn { get; init; }

    /// <summary>The exact registered tool identifier, compared without case.</summary>
    public required string ToolId { get; init; }
}

/// <summary>Applies immutable configuration while preserving registration identity and tool behavior.</summary>
internal sealed class ToolRuntimePolicy
{
    private const int _minimumDefaultOutputBytes = 1024 * 1024;

    /// <summary>Applies the captured session ceiling after trusted registration overrides.</summary>
    internal static ITool ApplyCeiling(ITool tool, EffectiveSessionPolicy? policy)
    {
        if (policy is null)
        {
            return tool;
        }

        int Limit(string name, int fallback) => policy.ResourceLimits.GetValueOrDefault(
            "tools:runtime:byTool:" + tool.Definition.Id + ":" + name,
            policy.ResourceLimits.GetValueOrDefault("tools:runtime:defaults:" + name, fallback));
        var timeout = tool.Definition.Timeout;
        if (policy.ToolTimeouts is { } timeouts)
        {
            var declared = ConfiguredTool.Unwrap(tool).Definition;
            timeout = timeouts.Clamp(tool.Definition.Id, timeouts.Select(tool.Definition.Id, declared.Timeout, tool.Definition.ConfiguredTimeout));
        }
        else
        {
            // Older captured policies have no separate timeout provenance; retain their ceiling.
            var milliseconds = Limit("timeoutMilliseconds", -1);
            if (milliseconds != -1 && (timeout == Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds > milliseconds))
            {
                timeout = TimeSpan.FromMilliseconds(milliseconds);
            }
        }

        var definition = tool.Definition with
        {
            Timeout = timeout,
            NumberOfExactToolInvocationsPerTurn = Math.Min(
                tool.Definition.NumberOfExactToolInvocationsPerTurn,
                policy.ResourceLimits.GetValueOrDefault("tools:runtime:byTool:" + tool.Definition.Id + ":NumberOfExactToolInvocationsPerTurn", int.MaxValue)),
            MaximumOutputBytes = Math.Min(tool.Definition.MaximumOutputBytes, Limit("maximumOutputBytes", int.MaxValue)),
            Scheduling = tool.Definition.Scheduling with
            {
                MaximumSourceConcurrency = Math.Min(tool.Definition.Scheduling.MaximumSourceConcurrency, Limit("maximumSourceConcurrency", int.MaxValue)),
            },
        };
        return new ConfiguredTool(ConfiguredTool.Unwrap(tool), definition);
    }

    /// <summary>Applies tool-specific host constraints before mandatory ceilings, without changing the registered tool.</summary>
    internal static ITool ResolveInvocation(ITool tool, ToolInvocationContext context)
    {
        var implementation = ConfiguredTool.Unwrap(tool);
        if (implementation is not IToolTimeoutPolicy resolver)
        {
            return tool;
        }

        var timeout = resolver.ResolveTimeout(context, tool.Definition.Timeout);
        if (context.SecurityPolicy is { } policy)
        {
            timeout = policy.ToolTimeouts is { } timeouts ? timeouts.Clamp(tool.Definition.Id, timeout)
                : timeout == Timeout.InfiniteTimeSpan || (tool.Definition.Timeout != Timeout.InfiniteTimeSpan && timeout > tool.Definition.Timeout)
                    ? tool.Definition.Timeout : timeout;
        }

        return new ConfiguredTool(implementation, tool.Definition with { Timeout = timeout });
    }

    private readonly FrozenDictionary<string, TimeSpan> _configuredTimeouts;
    private readonly ToolRuntimeOverride _defaults;
    private readonly FrozenDictionary<string, ToolRuntimeToolOverride> _byTool;
    private readonly ConditionalWeakTable<ITool, ITool> _configured = [];

    /// <summary>Initializes a new instance of the <see cref="ToolRuntimePolicy"/> class.</summary>
    internal ToolRuntimePolicy(ToolRuntimeOptions options, IReadOnlyDictionary<string, TimeSpan>? configuredTimeouts = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Defaults);
        ArgumentNullException.ThrowIfNull(options.ByTool);
        options.Presentation.Validate();
        _configuredTimeouts = (configuredTimeouts ?? new Dictionary<string, TimeSpan>()).ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var configured in _configuredTimeouts.Values)
        {
            if (configured != Timeout.InfiniteTimeSpan && (configured <= TimeSpan.Zero || configured.TotalMilliseconds > uint.MaxValue - 1L))
            {
                throw new ArgumentOutOfRangeException(nameof(configuredTimeouts));
            }
        }

        _defaults = options.Defaults;
        _defaults.Validate();
        foreach (var value in options.ByTool)
        {
            ArgumentNullException.ThrowIfNull(value);
            ArgumentException.ThrowIfNullOrWhiteSpace(value.ToolId);
            value.Validate();
            ArgumentOutOfRangeException.ThrowIfNegative(value.NumberOfExactToolInvocationsPerTurn ?? 0, nameof(options));
        }

        _byTool = options.ByTool.ToDictionary(value => value.ToolId, value => value, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Returns a stable configured registration for a tool instance.</summary>
    internal ITool Apply(ITool tool)
    {
        return _configured.GetValue(ConfiguredTool.Unwrap(tool), CreateConfiguredTool);
    }

    private ITool CreateConfiguredTool(ITool tool)
    {
        _byTool.TryGetValue(tool.Definition.Id, out var specific);
        var configuredTimeout = _configuredTimeouts.TryGetValue(tool.Definition.Id, out var configured) ? configured : tool.Definition.ConfiguredTimeout;
        var timeout = specific?.TimeoutMilliseconds is { } specificMilliseconds
            ? TimeSpan.FromMilliseconds(specificMilliseconds)
            : configuredTimeout ?? (_defaults.TimeoutMilliseconds is { } defaultMilliseconds
                ? TimeSpan.FromMilliseconds(defaultMilliseconds) : (TimeSpan?)null);

        // Raise only the declaration fallback; explicit overrides and later policy ceilings may remain smaller.
        var output = specific?.MaximumOutputBytes ?? _defaults.MaximumOutputBytes
            ?? Math.Max(tool.Definition.MaximumOutputBytes, _minimumDefaultOutputBytes);
        var concurrency = specific?.MaximumSourceConcurrency ?? _defaults.MaximumSourceConcurrency;
        var exactInvocations = specific?.NumberOfExactToolInvocationsPerTurn;
        if (timeout is null && output == tool.Definition.MaximumOutputBytes && concurrency is null && exactInvocations is null)
        {
            return tool;
        }

        var definition = tool.Definition with
        {
            Timeout = timeout ?? tool.Definition.Timeout,
            ConfiguredTimeout = configuredTimeout,
            NumberOfExactToolInvocationsPerTurn = exactInvocations ?? tool.Definition.NumberOfExactToolInvocationsPerTurn,
            MaximumOutputBytes = output,
            Scheduling = tool.Definition.Scheduling with
            {
                MaximumSourceConcurrency = concurrency ?? tool.Definition.Scheduling.MaximumSourceConcurrency,
            },
        };
        return new ConfiguredTool(tool, definition);
    }
}

/// <summary>Forwards execution unchanged while exposing the host-configured runtime contract.</summary>
internal sealed class ConfiguredTool : ITool
{
    private readonly Lock _definitionGate = new();
    private ToolDefinition _sourceDefinition;
    private ToolDefinition _definition;

    /// <summary>Initializes a new instance of the <see cref="ConfiguredTool"/> class.</summary>
    internal ConfiguredTool(ITool inner, ToolDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(definition);
        Inner = inner;
        _sourceDefinition = inner.Definition;
        _definition = definition;
    }

    /// <inheritdoc />
    public ToolDefinition Definition
    {
        get
        {
            lock (_definitionGate)
            {
                var source = Inner.Definition;

                // Refresh changing capability metadata while retaining the wrapper's configured runtime limits.
                if (!ReferenceEquals(source, _sourceDefinition))
                {
                    _definition = source with
                    {
                        Timeout = _definition.Timeout,
                        NumberOfExactToolInvocationsPerTurn = _definition.NumberOfExactToolInvocationsPerTurn,
                        MaximumOutputBytes = _definition.MaximumOutputBytes,
                        Scheduling = source.Scheduling with
                        {
                            MaximumSourceConcurrency = _definition.Scheduling.MaximumSourceConcurrency,
                        },
                    };
                    _sourceDefinition = source;
                }

                return _definition;
            }
        }
    }

    private ITool Inner { get; }

    /// <inheritdoc />
    public object DeserializeInput(string argumentsJson)
    {
        return Inner.DeserializeInput(argumentsJson);
    }

    /// <inheritdoc />
    public string? GetActivityDetail(object input)
    {
        return Inner.GetActivityDetail(input);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetResourcePaths(object input, ToolInvocationContext context)
    {
        return Inner.GetResourcePaths(input, context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSecretReferences(object input)
    {
        return Inner.GetSecretReferences(input);
    }

    /// <inheritdoc />
    public string? GetExecutable(object input)
    {
        return Inner.GetExecutable(input);
    }

    /// <inheritdoc />
    public string? GetExecutable(object input, ToolInvocationContext context)
    {
        return Inner.GetExecutable(input, context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetNetworkHosts(object input)
    {
        return Inner.GetNetworkHosts(input);
    }

    /// <inheritdoc />
    public IReadOnlyList<ToolResourceClaim> GetSchedulingClaims(object input, ToolInvocationContext context)
    {
        return Inner.GetSchedulingClaims(input, context);
    }

    /// <inheritdoc />
    public Task<ToolExecutionEnvelope> ExecuteAsync(object input, ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        return Inner.ExecuteAsync(input, context, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ToolExecutionEnvelope> ExecuteExternalWriteAsync(object input, ToolExecutionContext context, Action markDispatched, CancellationToken cancellationToken = default)
    {
        return Inner.ExecuteExternalWriteAsync(input, context, markDispatched, cancellationToken);
    }

    /// <summary>Returns the implementation that owns tool-specific policy and output behavior.</summary>
    internal static ITool Unwrap(ITool tool)
    {
        return tool is ConfiguredTool configured ? configured.Inner : tool;
    }
}

/// <summary>Configurable presentation bounds applied after output sanitization.</summary>
public sealed record ToolPresentationLimits
{
    /// <summary>Maximum compact tool activity characters.</summary>
    public int MaximumActivityDetailCharacters { get; init; } = 240;

    /// <summary>Maximum transient activity-detail characters.</summary>
    public int MaximumTransientActivityDetailCharacters { get; init; } = 8192;

    /// <summary>Maximum preflight diagnostic characters.</summary>
    public int MaximumPreflightReasonCharacters { get; init; } = 512;

    /// <summary>Rejects nonpositive presentation bounds.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumActivityDetailCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumTransientActivityDetailCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumPreflightReasonCharacters);
    }
}
