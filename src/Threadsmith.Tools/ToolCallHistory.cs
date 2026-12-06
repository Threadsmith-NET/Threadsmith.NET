namespace Threadsmith.Tools;

using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Tracks identical model tool calls across an execution and within one pending response batch.</summary>
public sealed class ToolCallHistory
{
    private readonly HashSet<(string ToolName, string ArgumentsJson)>? _currentBatchCalls;
    private readonly HashSet<(string ToolName, string ArgumentsJson)> _invalidCalls;
    private readonly HashSet<(string ToolName, string ArgumentsJson)> _calls;
    private readonly Dictionary<(string ToolName, string ArgumentsJson), int> _counts;

    /// <summary>Initializes a new instance of the <see cref="ToolCallHistory"/> class with an empty execution history.</summary>
    public ToolCallHistory()
    {
        _invalidCalls = [];
        _calls = [];
        _counts = [];
    }

    /// <summary>Initializes a new instance of the <see cref="ToolCallHistory"/> class for batch validation from accepted calls.</summary>
    public ToolCallHistory(ToolCallHistory accepted)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        _invalidCalls = [.. accepted._invalidCalls];
        _calls = [.. accepted._calls];
        _counts = new(accepted._counts);
        _currentBatchCalls = [];
    }

    /// <summary>Records a call, returning false if its name and arguments have already been recorded.</summary>
    /// <remarks>Callers retain their existing argument normalization policy.</remarks>
    public bool TryAdd(string toolName, string argumentsJson)
        => TryAdd(toolName, argumentsJson, out _);

    /// <summary>Tracks a request with the default exact-call allowance when no advertised definition is available.</summary>
    public bool TryAdd(string toolName, string argumentsJson, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolCallRejection? rejection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(argumentsJson);
        return TryRecord(toolName, argumentsJson, ToolDefinition.DefaultNumberOfExactToolInvocationsPerTurn, out rejection);
    }

    /// <summary>Applies host-owned reuse metadata while always rejecting identical siblings in the current batch.</summary>
    public bool TryAdd(ToolDefinition definition, string argumentsJson)
        => TryAdd(definition, argumentsJson, out _);

    /// <summary>Records an admitted call and returns the shared reason and accepted count when admission fails.</summary>
    public bool TryAdd(ToolDefinition definition, string argumentsJson, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolCallRejection? rejection)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(argumentsJson);
        return TryRecord(definition.Id, NormalizeArguments(definition, argumentsJson), definition.NumberOfExactToolInvocationsPerTurn, out rejection);
    }

    /// <summary>Prevents unchanged invalid arguments from using a tool's repeat allowance.</summary>
    public void ObserveResult(ToolDefinition definition, string argumentsJson, ToolInvocationResult result)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(argumentsJson);
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Succeeded && result.ErrorClassification == ToolErrorClassification.InvalidArguments)
        {
            _invalidCalls.Add((definition.Id.ToUpperInvariant(), NormalizeArguments(definition, argumentsJson)));
        }
    }

    /// <summary>Reports whether a tool has an accepted call in this execution's history.</summary>
    public bool ContainsTool(string toolName)
    {
        return _calls.Any(call => string.Equals(call.ToolName, toolName, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeArguments(ToolDefinition definition, string argumentsJson)
    {
        if (definition.ConceptsAreHints)
        {
            try
            {
                if (JsonNode.Parse(argumentsJson) is JsonObject arguments)
                {
                    foreach (var key in arguments.Select(pair => pair.Key).Where(key => string.Equals(key, "concepts", StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        arguments.Remove(key);
                    }

                    argumentsJson = arguments.ToJsonString();
                }
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException)
            {
                // Ordinary input validation owns malformed JSON and duplicate properties.
                // Preserve the original arguments when hint normalization cannot complete.
            }
        }

        return argumentsJson;
    }

    private bool TryRecord(string toolName, string argumentsJson, int limit, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolCallRejection? rejection)
    {
        rejection = null;
        var call = (toolName.ToUpperInvariant(), argumentsJson);
        if (!TrackCurrentBatch(call))
        {
            rejection = new ToolCallRejection(true, _counts.GetValueOrDefault(call, _calls.Contains(call) ? 1 : 0));
            return false;
        }

        var count = _counts.GetValueOrDefault(call, _calls.Contains(call) ? 1 : 0);
        if (_invalidCalls.Contains(call) || count >= Math.Max(1, limit))
        {
            rejection = new ToolCallRejection(false, count);
            return false;
        }

        _calls.Add(call);
        if (limit > 0)
        {
            _counts[call] = count + 1;
        }

        return true;
    }

    private bool TrackCurrentBatch((string ToolName, string ArgumentsJson) call)
    {
        return _currentBatchCalls?.Add(call) ?? true;
    }
}
