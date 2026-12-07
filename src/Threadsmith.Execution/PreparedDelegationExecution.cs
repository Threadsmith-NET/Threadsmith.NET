namespace Threadsmith.Execution;

using System.Collections.Immutable;
using Threadsmith.Core;
using Threadsmith.Tools;

/// <summary>Invocation-local tool captures accompanying a durable delegation plan; never persisted.</summary>
public sealed class PreparedDelegationExecution
{
    private readonly ImmutableDictionary<AgentAssignmentId, CapturedAgentTools> _tools;

    /// <summary>Initializes a new instance of the <see cref="PreparedDelegationExecution"/> class.</summary>
    internal PreparedDelegationExecution(DelegationPlan plan, IDictionary<AgentAssignmentId, CapturedAgentTools> tools)
    {
        Plan = plan;
        _tools = tools.ToImmutableDictionary();
    }

    /// <summary>The existing scheduler and checkpoint contract, without executable tool objects.</summary>
    public DelegationPlan Plan { get; }

    /// <summary>Resolves only captures bound to this plan and child run.</summary>
    internal CapturedAgentTools GetTools(DelegationPlan plan, AgentAssignment assignment)
    {
        if (!ReferenceEquals(plan, Plan)
            || !plan.Assignments.Any(item => item.AssignmentId == assignment.AssignmentId && item.ChildRunId == assignment.ChildRunId)
            || !_tools.TryGetValue(assignment.AssignmentId, out var capture))
        {
            throw new UnauthorizedAccessException("Tool captures do not belong to this delegation assignment.");
        }

        return capture;
    }
}

/// <summary>Exact admitted registrations and the limited native enablement exception for one child.</summary>
internal sealed record CapturedAgentTools(
    ImmutableArray<ToolRegistration> Registrations,
    ImmutableArray<string> RequiredNativeToolIds,
    IToolRegistry? Registry)
{
    /// <summary>Checks live identity and required availability without replacing captured tools.</summary>
    internal void Revalidate(AgentAssignment assignment, ToolInvocationContext context)
    {
        // Never substitute a current registration for a stale captured implementation.
        foreach (var registration in Registrations)
        {
            if (Registry is not null
                && !ToolRegistrationIdentity.Matches(Registry.GetRegistration(registration.Tool.Definition.Id, context), registration))
            {
                throw new UnauthorizedAccessException("An admitted agent tool registration changed before execution.");
            }
        }

        // Required tools must remain usable before any model work, not merely fail on dispatch.
        foreach (var toolId in assignment.Package?.Requirements.RequiredTools ?? [])
        {
            var registration = Registrations.FirstOrDefault(item => item.Tool.Definition.Id.Equals(toolId, StringComparison.OrdinalIgnoreCase));
            if (registration is null
                || !ConversationToolAvailability.IsAdvertised(registration.Tool.Definition, context)
                || (registration.Implementation is IRepositoryFeatureTool feature && !feature.CaptureAvailability(context.RepositoryPath).Ready))
            {
                throw new UnauthorizedAccessException($"Required agent tool '{toolId}' is no longer available.");
            }
        }
    }
}
