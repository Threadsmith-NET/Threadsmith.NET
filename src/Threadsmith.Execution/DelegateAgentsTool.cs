namespace Threadsmith.Execution;

using System.Text.Json;
using System.Text.Json.Nodes;
using Threadsmith.Core;
using Threadsmith.Tools;

/// <summary>Runs role-directed children and returns their responses from an ordinary model tool call.</summary>
public sealed class DelegateAgentsTool : Tool<DelegateAgentsInput, DelegateAgentsResult>
{
    private const string OutputSchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["delegationId", "status", "children", "steering", "disagreements", "omissions"],
          "properties": {
            "delegationId": { "type": "string", "format": "uuid" },
            "status": { "type": "string", "enum": ["Completed", "Partial", "Failed", "Cancelled"] },
            "children": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["assignmentId", "agentId", "role", "toolAccess", "status", "summary", "findings", "omissions", "usage"],
                "properties": {
                  "assignmentId": { "type": "string", "format": "uuid" },
                  "agentId": { "type": "string", "minLength": 1 },
                  "role": { "type": "string", "enum": ["Explorer", "Implementer", "SecurityReviewer", "TestReviewer", "PerformanceReviewer", "ArchitectureReviewer", "BugReviewer"] },
                  "toolAccess": { "type": "string", "enum": ["readOnly", "inherit"] },
                  "status": { "type": "string", "enum": ["Completed", "Failed", "Cancelled", "Discarded"] },
                  "summary": { "type": "string" },
                  "findings": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["title", "filePath", "symbol", "evidence", "confidence", "uncertainty"],
                      "properties": {
                        "title": { "type": "string" },
                        "filePath": { "anyOf": [{ "type": "string" }, { "type": "null" }] },
                        "symbol": { "anyOf": [{ "type": "string" }, { "type": "null" }] },
                        "evidence": { "type": "string" },
                        "confidence": { "type": "string", "enum": ["High", "Medium", "Low"] },
                        "uncertainty": { "anyOf": [{ "type": "string" }, { "type": "null" }] },
                        "category": { "type": "string" },
                        "severity": { "type": "string", "enum": ["info", "warning", "blocking"] },
                        "line": { "type": "integer", "minimum": 1 },
                        "recommendation": { "type": "string" },
                        "consequence": { "type": "string" }
                      }
                    }
                  },
                  "modelSelection": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["providerId", "profileId", "reasoningLevel", "source", "configuredProviderId", "configuredProfileId", "configuredReasoningLevel", "fallbackReason"],
                    "properties": {
                      "providerId": { "type": "string" },
                      "profileId": { "type": "string", "format": "uuid" },
                      "reasoningLevel": { "type": "string" },
                      "source": { "type": "string" },
                      "configuredProviderId": { "type": ["string", "null"] },
                      "configuredProfileId": { "type": ["string", "null"] },
                      "configuredReasoningLevel": { "type": ["string", "null"] },
                      "fallbackReason": { "type": ["string", "null"] }
                    }
                  },
                  "implementation": { "type": "object" },
                  "omissions": { "type": "array", "items": { "type": "string" } },
                  "usage": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["modelTokens", "toolCalls"],
                    "properties": {
                      "modelTokens": { "type": "integer", "minimum": 0 },
                      "toolCalls": { "type": "integer", "minimum": 0 }
                    }
                  }
                }
              }
            },
            "steering": {
              "type": "object",
              "additionalProperties": false,
              "required": ["submitted", "delivered", "undelivered"],
              "properties": {
                "submitted": { "type": "integer", "minimum": 0 },
                "delivered": { "type": "integer", "minimum": 0 },
                "undelivered": { "type": "integer", "minimum": 0 }
              }
            },
            "disagreements": { "type": "array", "items": { "type": "string" } },
            "omissions": { "type": "array", "items": { "type": "string" } }
          }
        }
        """;

    private readonly IDelegationCoordinator _coordinator;
    private readonly ToolDefinition _definition;
    private readonly DelegateAgentsOptions _options;
    private readonly DelegateAgentsPlanFactory _plans;
    private readonly DelegateAgentsResultProjector _projector;
    private readonly DelegateAgentsResultRenderer _renderer;
    private readonly IExplorerAssignmentRunnerFactory _runners;
    private readonly RunSteeringCoordinator? _steering;

    /// <summary>Initializes a new instance of the <see cref="DelegateAgentsTool"/> class.</summary>
    public DelegateAgentsTool(
        DelegateAgentsPlanFactory plans,
        IExplorerAssignmentRunnerFactory runners,
        IDelegationCoordinator coordinator,
        DelegateAgentsOptions options,
        IPromptLoader prompts,
        RunSteeringCoordinator? steering = null)
        : this(
            plans,
            runners,
            coordinator,
            options,
            prompts,
            steering,
            new DelegateAgentsProjectionLimits(options.EffectiveStructuredResultBytes()))
    {
    }

    /// <summary>Initializes a new instance of the <see cref="DelegateAgentsTool"/> class under explicit structured-result bounds.</summary>
    internal DelegateAgentsTool(
        DelegateAgentsPlanFactory plans,
        IExplorerAssignmentRunnerFactory runners,
        IDelegationCoordinator coordinator,
        DelegateAgentsOptions options,
        IPromptLoader prompts,
        RunSteeringCoordinator? steering,
        DelegateAgentsProjectionLimits projectionLimits)
    {
        ArgumentNullException.ThrowIfNull(plans);
        ArgumentNullException.ThrowIfNull(runners);
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(projectionLimits);
        options.Validate();
        _plans = plans;
        _runners = runners;
        _coordinator = coordinator;
        _options = options;
        _steering = steering;
        _projector = new DelegateAgentsResultProjector(options, projectionLimits, prompts);
        _renderer = new DelegateAgentsResultRenderer(prompts);
        _definition = CreateDefinition(options, prompts);
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<DelegateAgentsResult>> ExecuteAsync(
        DelegateAgentsInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prepared = await _plans.PrepareResolvedAsync(input, context, cancellationToken);
        var plan = prepared.Plan;
        var runner = _runners.Create(context, prepared);
        _steering?.RegisterDelegation(
            context.SessionId,
            context.RunId,
            plan.DelegationId,
            plan.Assignments.Select(assignment => assignment.ChildRunId).ToArray());
        try
        {
            var checkpoint = await _coordinator.StartAsync(plan, runner, cancellationToken);
            if (_steering is not null)
            {
                await _steering.PauseDelegationAtJoinBoundaryAsync(
                    context.SessionId,
                    context.RunId,
                    plan.DelegationId,
                    cancellationToken);
            }

            // Project joined outcomes after the steering boundary, then render the delivered result.
            var projection = _projector.Project(plan, checkpoint);
            var result = _steering is null
                ? projection.Result
                : projection.Result with
                {
                    Steering = _steering.GetDelegationSummary(
                        context.SessionId,
                        context.RunId,
                        plan.DelegationId),
                };
            var modelContent = _renderer.Render(result);
            return new ToolExecution<DelegateAgentsResult>(
                result,
                [new ToolProvenanceSource("delegation", result.DelegationId)],
                projection.IsTruncated,
                modelContent);
        }
        finally
        {
            _steering?.CompleteDelegation(
                context.SessionId,
                context.RunId,
                plan.DelegationId);
        }
    }

    /// <inheritdoc />
    protected override void ValidateInput(DelegateAgentsInput input)
    {
        DelegateAgentsInputValidator.Validate(input, _options);
    }

    /// <inheritdoc />
    protected override string DescribeActivity(DelegateAgentsInput input)
    {
        return $"{input.Agents.Count} assignment(s): {string.Join(", ", input.Agents.Select(agent => agent.AgentId).Distinct(StringComparer.Ordinal))}";
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        DelegateAgentsInput input,
        ToolInvocationContext context)
    {
        return [context.RepositoryPath];
    }

    private ToolDefinition CreateDefinition(DelegateAgentsOptions options, IPromptLoader prompts)
    {
        var inputSchema = CreateInputSchema(options);
        return new ToolDefinition
        {
            Id = DelegateAgentsContract.ToolId,
            DisplayName = "Delegate agents",
            Source = "Built-in",
            EnabledByDefault = true,
            Version = "1.1.0",
            Description = RenderDescription(options, prompts),
            DescriptionResolver = () => RenderDescription(options, prompts),
            Category = ToolCategory.Workflow,
            InputSchema = new ToolSchema(nameof(DelegateAgentsInput), 1, inputSchema),
            OutputSchema = new ToolSchema(nameof(DelegateAgentsResult), 1, OutputSchemaJson),
            RequiredTrust = RepositoryTrustLevel.TrustedRead,
            RequiredApproval = ApprovalLevel.None,
            SideEffect = ToolSideEffect.ReadOnly,
            Idempotency = ToolIdempotency.NonIdempotent,
            SupportsCancellation = true,

            // Assignment deadlines and caller cancellation already control the delegation lifetime.
            Timeout = Timeout.InfiniteTimeSpan,
            MaximumOutputBytes = options.EffectiveToolOutputBytes(),
            SubagentAvailable = false,
            RequiresWorkspace = true,
            PreferStrictArguments = true,
            Scheduling = new ToolSchedulingDescriptor
            {
                ConcurrencyMode = ToolConcurrencyMode.ExclusiveSession,
                ClaimResolverId = "delegate-agents-session-v1",

                // The agent scheduler owns worker capacity; an orchestration lease must not block nested joins.
                MaximumSourceConcurrency = int.MaxValue,
            },
        };
    }

    private string RenderDescription(DelegateAgentsOptions options, IPromptLoader prompts)
    {
        var metadata = _plans.AgentSnapshot.Where(candidate => candidate.Selectable && candidate.Enabled)
            .OrderBy(candidate => candidate.AgentId.Value, StringComparer.Ordinal)
            .Select(candidate => new
            {
                agentId = candidate.AgentId.Value,
                description = BoundedText.Truncate(candidate.Description, 192, out _),
            });
        return prompts.Render(
            PromptFileNames.ToolDelegateAgentsDescription,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AgentCountDescription"] = options.FormatAgentCountDescription(),
                ["AgentCatalog"] = JsonSerializer.Serialize(metadata),
            });
    }

    private static string CreateInputSchema(DelegateAgentsOptions options)
    {
        var task = new JsonObject
        {
            ["type"] = "string",
            ["minLength"] = 1,
            ["description"] = "The task or question for this child.",
        };
        var context = new JsonObject
        {
            ["type"] = CreateStringArray("string", "null"),
            ["description"] = "Optional context unique to this child, appended after sharedContext. Put common files, evidence, constraints, and response instructions in sharedContext once. Each child needs non-empty sharedContext or context.",
        };
        var agents = new JsonObject
        {
            ["type"] = "array",
            ["minItems"] = 1,
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = CreateStringArray("task", "toolAccess"),
                ["properties"] = new JsonObject
                {
                    ["role"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["minLength"] = 1,
                        ["maxLength"] = 128,
                        ["description"] = "Exact case-sensitive package ID from the advertised agent catalog.",
                        ["default"] = "explorer",
                    },
                    ["task"] = task,
                    ["context"] = context,
                    ["toolAccess"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = CreateStringArray("readOnly", "inherit"),
                    },
                },
            },
        };
        AddPositiveInteger(agents, "maxItems", options.EffectiveLimit(options.MaximumAgents));
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = CreateStringArray("agents"),
            ["properties"] = new JsonObject
            {
                ["sharedContext"] = new JsonObject
                {
                    ["type"] = CreateStringArray("string", "null"),
                    ["description"] = "Optional common context supplied once to all children before their individual context: target identity, evidence IDs, source-access instructions, requirements, constraints, and common response instructions. The host includes it in every assignment as untrusted task data. Each child needs non-empty sharedContext or context.",
                },
                ["agents"] = agents,
            },
        };
        return schema.ToJsonString();
    }

    private static void AddPositiveInteger(JsonObject schema, string name, int value)
    {
        if (value > 0)
        {
            schema[name] = value;
        }
    }

    private static JsonArray CreateStringArray(params string[] values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(value);
        }

        return array;
    }
}
