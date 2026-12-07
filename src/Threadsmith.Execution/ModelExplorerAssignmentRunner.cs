namespace Threadsmith.Execution;

using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <summary>Creates one parent-request-fenced Explorer runner for a delegation tool invocation.</summary>
public interface IExplorerAssignmentRunnerFactory
{
    /// <summary>Creates a runner with the parent's exact visible registration identities.</summary>
    IAgentAssignmentRunner Create(ToolExecutionContext parentContext);

    /// <summary>Creates the same runner with assignment-local tool captures from admission.</summary>
    IAgentAssignmentRunner Create(ToolExecutionContext parentContext, PreparedDelegationExecution prepared)
        => Create(parentContext);
}

/// <summary>Composes model-backed Explorer runners from shared host authorities.</summary>
public sealed class ModelExplorerAssignmentRunnerFactory : IExplorerAssignmentRunnerFactory
{
    private readonly AgentFindingAdmission _admission;
    private readonly AgentContextAssembler _contexts;
    private readonly IEvidenceStore _evidence;
    private readonly IChildAgentInstructionProvider _instructions;
    private readonly IModelProvider _models;
    private readonly IModelProvider? _trustedModels;
    private readonly ActiveTurnCompactionCandidateProfile? _compactionProfile;
    private readonly DelegateAgentsOptions _options;
    private readonly IPromptLoader _prompts;
    private readonly IOutputSanitizer _sanitizer;
    private readonly AgentModelSelector _selection;
    private readonly SessionUsageProjection? _sessionUsage;
    private readonly AgentDisplayStream? _display;
    private readonly IConversationToolSnapshotStore _snapshots;
    private readonly IToolInvocationPipeline _tools;
    private readonly ExecutionLimits _executionLimits;
    private readonly IAgentCatalog? _agents;

    /// <summary>Initializes a new instance of the <see cref="ModelExplorerAssignmentRunnerFactory"/> class.</summary>
    public ModelExplorerAssignmentRunnerFactory(
        AgentContextAssembler contexts,
        AgentFindingAdmission admission,
        AgentModelSelector selection,
        IModelProvider models,
        IToolInvocationPipeline tools,
        IEvidenceStore evidence,
        IChildAgentInstructionProvider instructions,
        IConversationToolSnapshotStore snapshots,
        IOutputSanitizer sanitizer,
        DelegateAgentsOptions options,
        IPromptLoader prompts,
        SessionUsageProjection? sessionUsage = null,
        IModelProvider? trustedModels = null,
        ActiveTurnCompactionCandidateProfile? compactionProfile = null,
        AgentDisplayStream? display = null,
        ExecutionLimits? executionLimits = null,
        IAgentCatalog? agents = null)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(instructions);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(prompts);
        _contexts = contexts;
        _admission = admission;
        _selection = selection;
        _models = models;
        _trustedModels = trustedModels;
        _compactionProfile = compactionProfile;
        _tools = tools;
        _evidence = evidence;
        _instructions = instructions;
        _snapshots = snapshots;
        _sanitizer = sanitizer;
        _options = options;
        _prompts = prompts;
        _sessionUsage = sessionUsage;
        _display = display;
        _executionLimits = executionLimits ?? new ExecutionLimits();
        _agents = agents;
    }

    /// <inheritdoc />
    public IAgentAssignmentRunner Create(ToolExecutionContext parentContext)
    {
        ArgumentNullException.ThrowIfNull(parentContext);
        var snapshotId = parentContext.Invocation.ModelVisibleToolSnapshotId
            ?? throw new InvalidOperationException(
                "Agent delegation requires the exact parent model-visible tool snapshot.");
        var registrations = _snapshots.Resolve(
            snapshotId,
            parentContext.SessionId,
            parentContext.RunId);
        return CreateCore(parentContext, registrations, _options);
    }

    /// <inheritdoc />
    public IAgentAssignmentRunner Create(ToolExecutionContext parentContext, PreparedDelegationExecution prepared)
    {
        ArgumentNullException.ThrowIfNull(parentContext);
        ArgumentNullException.ThrowIfNull(prepared);
        if (prepared.Plan.Provenance.SessionId != parentContext.SessionId
            || prepared.Plan.Provenance.ParentRunId != parentContext.RunId
            || prepared.Plan.Provenance.ToolInvocationId != parentContext.ToolInvocationId)
        {
            throw new UnauthorizedAccessException("Prepared delegation does not belong to this invocation.");
        }

        return CreateCore(parentContext, [], _options, prepared);
    }

    /// <summary>Uses the narrowed snapshot supplied only by the host archeology orchestrator.</summary>
    internal IAgentAssignmentRunner CreateArcheology(ToolExecutionContext context, IReadOnlyList<ToolRegistration> registrations, DelegateAgentsOptions options)
    {
        if (context.Invocation.IsChildAgent || context.Invocation.IntelligenceRun?.Operation != RepositoryIntelligenceOperation.Archeology)
        {
            throw new UnauthorizedAccessException("A host-owned archeology scope is required.");
        }

        return CreateCore(context, registrations, options);
    }

    private IAgentAssignmentRunner CreateCore(
        ToolExecutionContext parentContext,
        IReadOnlyList<ToolRegistration> registrations,
        DelegateAgentsOptions options,
        PreparedDelegationExecution? prepared = null)
    {
        var execution = new ModelExplorerAssignmentRunner(
            _contexts,
            _admission,
            _selection,
            _models,
            _tools,
            _evidence,
            _instructions,
            _sanitizer,
            options,
            parentContext,
            registrations,
            _prompts,
            _sessionUsage,
            _trustedModels,
            _compactionProfile,
            _display,
            _snapshots,
            _executionLimits,
            _agents,
            prepared);
        return new AgentRoleRunnerRegistry(
            Enum.GetValues<AgentRole>().Select(role => new ModelAgentRoleRunner(role, execution)),
            execution);
    }
}

/// <summary>Runs role-specific children through shared model, tool, and evidence services.</summary>
public sealed class ModelExplorerAssignmentRunner : IAgentAssignmentRunner, IAgentOutcomeJoiner
{
    private readonly AgentFindingAdmission _admission;
    private readonly AgentContextAssembler _contexts;
    private readonly IChildAgentInstructionProvider _instructions;
    private readonly ChildAgentModelLoop _loop;
    private readonly ToolExecutionContext _parentContext;
    private readonly AgentModelSelector _selection;
    private readonly IAgentCatalog? _agents;

    /// <summary>Initializes a new instance of the <see cref="ModelExplorerAssignmentRunner"/> class.</summary>
    public ModelExplorerAssignmentRunner(
        AgentContextAssembler contexts,
        AgentFindingAdmission admission,
        AgentModelSelector selection,
        IModelProvider models,
        IToolInvocationPipeline tools,
        IEvidenceStore evidence,
        IChildAgentInstructionProvider instructions,
        IOutputSanitizer sanitizer,
        DelegateAgentsOptions options,
        ToolExecutionContext parentContext,
        IReadOnlyList<ToolRegistration> registrations,
        IPromptLoader prompts,
        SessionUsageProjection? sessionUsage = null,
        IModelProvider? trustedModels = null,
        ActiveTurnCompactionCandidateProfile? compactionProfile = null,
        AgentDisplayStream? display = null,
        IConversationToolSnapshotStore? snapshots = null,
        ExecutionLimits? executionLimits = null,
        IAgentCatalog? agents = null,
        PreparedDelegationExecution? prepared = null)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(instructions);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(parentContext);
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(prompts);
        _contexts = contexts;
        _admission = admission;
        _selection = selection;
        _instructions = instructions;
        _parentContext = parentContext;
        _agents = agents;
        _loop = new ChildAgentModelLoop(
            models,
            tools,
            evidence,
            sanitizer,
            options,
            registrations,
            prompts,
            sessionUsage,
            selection,
            trustedModels,
            compactionProfile,
            display,
            snapshots,
            executionLimits,
            agents,
            prepared);
    }

    /// <inheritdoc />
    public async Task<AgentRunOutcome> RunAsync(
        DelegationPlan plan,
        AgentAssignment assignment,
        CancellationToken cancellationToken = default)
    {
        var frozen = plan.Assignments.SingleOrDefault(
            candidate => candidate.AssignmentId == assignment.AssignmentId);
        if (frozen is null
            || frozen.ChildRunId != assignment.ChildRunId
            || frozen.Role != assignment.Role
            || !Enum.IsDefined(frozen.Role)
            || frozen.Mode != assignment.Mode
            || frozen.Mode == AgentRunMode.IsolatedWorktreeMutation)
        {
            throw new UnauthorizedAccessException("The assignment is not owned by this delegation.");
        }

        // Queued assignments retain their original bytes and must still be authorized when admitted.
        if (frozen.Package is { } package)
        {
            if (_agents is null || frozen.AgentId != package.Identity.AgentId)
            {
                throw new UnauthorizedAccessException("The selected agent package has no matching host catalog authority.");
            }

            await _agents.RevalidateAsync(package, cancellationToken);
        }

        // Select from the frozen assignment before assembling context and narrowing parent authority.
        var model = _selection.Select(frozen);
        var effective = frozen with
        {
            Policy = frozen.Policy with
            {
                ModelProfileId = model.ProfileId,
                ReasoningLevel = model.ReasoningLevel.ToString(),
                ModelSelectionRationale = string.Join("; ", model.Rationale),
                ModelSelection = model.Provenance,
            },
        };
        var context = await _contexts.AssembleAsync(plan, frozen, cancellationToken);
        var childToolContext = AgentToolPolicy.Scope(
            _parentContext.Invocation,
            plan,
            frozen,
            plan.Provenance.RepositoryIdentity,
            [ChildAgentEvidenceTool.ToolId]) with
        {
            ModelContextWindowTokens = model.ContextWindowTokens,
            ModelRequestOutputReserveTokens = model.OutputReserveTokens,
            ModelEffectiveInputBudgetTokens = model.ContextWindowTokens
                - model.OutputReserveTokens,
            VisibleSourceFrontier = null,
        };
        var instructions = await _instructions.GetAsync(
            plan,
            effective,
            _parentContext.Invocation,
            cancellationToken);
        var result = await _loop.RunAsync(
            plan,
            effective,
            context,
            instructions,
            childToolContext,
            model,
            cancellationToken);
        return new AgentRunOutcome
        {
            AssignmentId = frozen.AssignmentId,
            ChildRunId = frozen.ChildRunId,
            Role = frozen.Role,
            AgentId = frozen.AgentId,
            Generation = plan.Provenance.Generation,
            Status = AgentRunStatus.Completed,
            Usage = result.Usage,
            Reason = $"{frozen.Role} response collected",
            ModelProfileId = result.Model.ProfileId,
            ModelSelection = result.Model.Provenance,
            Response = result.Response,
            DeliveredEvidenceIds = result.DeliveredEvidenceIds,
        };
    }

    /// <inheritdoc />
    public async Task<bool> JoinAsync(
        DelegationPlan plan,
        IReadOnlyList<AgentRunOutcome> outcomes,
        Func<bool> tryCommit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(outcomes);
        ArgumentNullException.ThrowIfNull(tryCommit);
        var requests = new List<AgentFindingAdmissionRequest>();
        foreach (var outcome in outcomes)
        {
            if (outcome.Status != AgentRunStatus.Completed
                || outcome.Findings is not { Findings.Count: > 0 } findings)
            {
                continue;
            }

            var assignment = plan.Assignments.Single(candidate =>
                candidate.AssignmentId == outcome.AssignmentId
                && candidate.ChildRunId == outcome.ChildRunId);
            requests.Add(new AgentFindingAdmissionRequest(
                assignment,
                findings,
                outcome.ModelProfileId,
                outcome.DeliveredEvidenceIds.ToHashSet()));
        }

        // Natural responses need only disposition commitment; structured findings require evidence admission.
        if (requests.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return tryCommit();
        }

        return await _admission.TryAdmitAsync(
            plan,
            requests,
            tryCommit,
            cancellationToken);
    }
}
