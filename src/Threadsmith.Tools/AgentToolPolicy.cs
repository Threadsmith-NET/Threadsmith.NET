namespace Threadsmith.Tools;

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Threadsmith.Core;

/// <summary>Creates child tool contexts that inherit parent inspection access and scope mutation authority.</summary>
public static class AgentToolPolicy
{
    /// <summary>Inherits inspection locations and applies child tool, trust, network, mutation, and requester ceilings.</summary>
    /// <remarks>Host-provided request-local tools are admitted independently of the inherited catalog,
    /// but remain subject to explicit denials and the parent's immutable security ceiling.</remarks>
    public static ToolInvocationContext Scope(
        ToolInvocationContext parent,
        DelegationPlan plan,
        AgentAssignment assignment,
        string repositoryPath,
        IReadOnlyList<string>? requestLocalToolIds = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        var frozenAssignment = plan.Assignments.SingleOrDefault(
            item => item.AssignmentId == assignment.AssignmentId);
        if (frozenAssignment is null
            || frozenAssignment.ChildRunId != assignment.ChildRunId
            || frozenAssignment.Role != assignment.Role
            || frozenAssignment.Mode != assignment.Mode)
        {
            throw new UnauthorizedAccessException("The assignment does not belong to this delegation.");
        }

        // Derive tool, trust, and network ceilings from the frozen assignment and parent authority.
        var trust = parent.TrustLevel < frozenAssignment.Policy.TrustCeiling
            ? parent.TrustLevel
            : frozenAssignment.Policy.TrustCeiling;
        string[] parentAllowed = parent.AllowedToolIds.Count == 0
            ? [.. frozenAssignment.Policy.AllowedToolIds]
            : [.. parent.AllowedToolIds.Intersect(
                frozenAssignment.Policy.AllowedToolIds,
                StringComparer.OrdinalIgnoreCase)];
        parentAllowed = [.. parentAllowed.Where(id => IsDeclared(id, frozenAssignment.Package?.Requirements))];
        var denyAllTools = parent.DenyAllTools
            || frozenAssignment.Policy.AllowedToolIds.Count == 0
            || parentAllowed.Length == 0;
        string[] denied =
        [
            .. parent.DeniedToolIds
                .Concat(frozenAssignment.Policy.DeniedToolIds)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        string[] allowed =
        [
            .. parentAllowed.Concat((requestLocalToolIds ?? []).Where(toolId =>
                !denyAllTools
                && !denied.Contains(toolId, StringComparer.OrdinalIgnoreCase)
                && (parent.SecurityPolicy?.AllowsTool(toolId) ?? true)))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        string[] allowedNetworkToolIds = frozenAssignment.Policy.AllowNetwork
            ? [.. frozenAssignment.Policy.AllowedNetworkToolIds.Intersect(parentAllowed, StringComparer.OrdinalIgnoreCase)]
            : [];
        if (parent.AllowedNetworkToolIds is { } parentNetworkToolIds)
        {
            allowedNetworkToolIds =
            [
                .. allowedNetworkToolIds.Intersect(parentNetworkToolIds, StringComparer.OrdinalIgnoreCase),
            ];
        }

        // YOLO removes the parent's permission ceiling, never the frozen child assignment scope.
        var caseContext = new RepositoryPathCaseContext(repositoryPath);
        var mutationRoots = IntersectApprovedRoots(
            parent.PolicyBinding?.YoloMode.IsEnabled == true && !parent.IsChildAgent ? ["."] : parent.ApprovedRoots,
            frozenAssignment.Scope.Files.Concat(frozenAssignment.Scope.Directories),
            repositoryPath,
            caseContext);
        if (mutationRoots.Length == 0)
        {
            throw new UnauthorizedAccessException(
                "The assignment scope does not intersect the parent approved roots.");
        }

        return parent with
        {
            SecurityPolicy = DerivePolicy(),
            IsChildAgent = true,
            ChildAssignmentMode = frozenAssignment.Mode,
            ChildDeclaredToolIds = frozenAssignment.Package is { } package
                ? package.Requirements.RequiredTools.Concat(package.Requirements.OptionalTools).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : [],
            ChildMutationRoots = mutationRoots,
            AllowDirectWrites = parent.AllowDirectWrites && frozenAssignment.Mode == AgentRunMode.SharedWorkspace,
            RepositoryPath = Path.GetFullPath(repositoryPath),
            TrustLevel = trust,
            ApprovedRoots = parent.ApprovedRoots.Select(root =>
                Path.GetRelativePath(parent.RepositoryPath, Path.GetFullPath(root, parent.RepositoryPath))).ToArray(),
            AllowedToolIds = allowed,
            DenyAllTools = denyAllTools,
            DeniedToolIds = denied,
            ProhibitedPaths = parent.ProhibitedPaths
                .Concat(frozenAssignment.Policy.ProhibitedPaths)
                .Distinct(StringComparer.Ordinal)
                .ToArray(),
            AllowedExecutables = parent.AllowedExecutables,
            AllowedNetworkHosts = frozenAssignment.Policy.AllowNetwork ? parent.AllowedNetworkHosts : [],
            AllowedNetworkToolIds = allowedNetworkToolIds,
            RequiredSkillToolIds = [],
            ModelVisibleToolSnapshotId = null,
            ModelContextWindowTokens = null,
            ModelRequestOutputReserveTokens = null,
            ModelEffectiveInputBudgetTokens = null,
            VisibleSourceFrontier = null,
            RequestedBy = $"agent:{plan.DelegationId.Value:D}:{frozenAssignment.AssignmentId.Value:D}",
            ActivityOrigin = parent.ActivityOrigin ?? $"agent:{plan.DelegationId.Value:D}:{frozenAssignment.AssignmentId.Value:D}",
        };

        EffectiveSessionPolicy? DerivePolicy()
        {
            if (parent.SecurityPolicy is not { } policy)
            {
                return null;
            }

            // Rebase inherited policy locations into the child repository, narrowing only mutation roots.
            parent.PolicyBinding?.Validate(policy);
            var childRoot = Path.GetFullPath(repositoryPath);
            var scope = mutationRoots.Select(root => Path.GetFullPath(root, childRoot)).ToArray();
            ImmutableArray<string> NarrowRoots(ImmutableArray<string> roots) =>
            [
                .. RepositoryPathPolicy.IntersectRoots(
                    roots.Select(root => RepositoryPathPolicy.TryNormalizeContainedPath(policy.RepositoryPath, root, out var contained, caseContext: caseContext)
                        ? Path.GetFullPath(Path.GetRelativePath(policy.RepositoryPath, contained), childRoot) : root),
                    scope,
                    caseContext),
            ];
            return policy with
            {
                ParentFingerprint = policy.Fingerprint,
                MaximumTrust = trust < policy.MaximumTrust ? trust : policy.MaximumTrust,
                Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    policy.Fingerprint + ":" + plan.DelegationId.Value + ":" + frozenAssignment.AssignmentId.Value))),
                RepositoryPath = childRoot,
                AllowedTools = denyAllTools ? [] : policy.AllowedTools.IsDefault
                    ? [.. allowed] : [.. policy.AllowedTools.Intersect(allowed, StringComparer.OrdinalIgnoreCase)],
                DeniedTools = [.. policy.DeniedTools.Concat(denied).Distinct(StringComparer.OrdinalIgnoreCase)],
                ProhibitedPaths = [.. policy.ProhibitedPaths.Concat(frozenAssignment.Policy.ProhibitedPaths).Distinct(StringComparer.Ordinal)],
                WriteFolders = parent.AllowDirectWrites && frozenAssignment.Mode == AgentRunMode.SharedWorkspace ? NarrowRoots(policy.WriteFolders) : [],
                ReadFolders = [.. policy.ReadFolders.Select(root =>
                    RepositoryPathPolicy.TryNormalizeContainedPath(policy.RepositoryPath, root, out var contained, caseContext: caseContext)
                        ? Path.GetFullPath(Path.GetRelativePath(policy.RepositoryPath, contained), childRoot) : root)],
                EditableRoots = frozenAssignment.Mode is AgentRunMode.ReadOnlyBaseline or AgentRunMode.ReadOnlyReview ? [] : NarrowRoots(policy.EditableRoots),
                MutationRoots = frozenAssignment.Mode is AgentRunMode.ReadOnlyBaseline or AgentRunMode.ReadOnlyReview ? [] : NarrowRoots(policy.MutationRoots),
                NetworkHostRestriction = frozenAssignment.Policy.AllowNetwork ? policy.NetworkHostRestriction : [],
                AllowedNetworkHosts = frozenAssignment.Policy.AllowNetwork ? policy.AllowedNetworkHosts : [],
            };
        }
    }

    /// <summary>Applies child restrictions equally to tool exposure and direct dispatch.</summary>
    internal static bool IsAllowed(ToolDefinition definition, ToolInvocationContext context)
    {
        if (!context.IsChildAgent)
        {
            return true;
        }

        if (!definition.SubagentAvailable
            || definition.Id.Equals("delegate_agents", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var sharedWorkspace = context.ChildAssignmentMode == AgentRunMode.SharedWorkspace;
        if (IsPrivilegedTool(definition.Id)
            && (!sharedWorkspace || !context.ChildDeclaredToolIds.Contains(definition.Id, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (definition.Category == ToolCategory.Workflow
            && (definition.Id.Equals("inspect_skill", StringComparison.OrdinalIgnoreCase)
                || definition.Id.Equals("invoke_skill", StringComparison.OrdinalIgnoreCase)))
        {
            return definition.SideEffect == ToolSideEffect.ReadOnly && definition.RequiredApproval == ApprovalLevel.None;
        }

        return sharedWorkspace
            || (definition.Category is not ToolCategory.Workflow
                and not ToolCategory.ProcessExecution
                and not ToolCategory.CodeExecution
                && (definition.Category is not (ToolCategory.ExternalSearch or ToolCategory.ExternalService)
                    || definition.ReadOnlySubagentNetworkAvailable)
                && definition.SideEffect == ToolSideEffect.ReadOnly
                && definition.RequiredApproval == ApprovalLevel.None);
    }

    /// <summary>Package declarations narrow the caller surface without supplying absent tools.</summary>
    internal static bool IsDeclared(string toolId, SkillRequirementSet? requirements)
    {
        return requirements is null
            || (!IsPrivilegedTool(toolId) && requirements.InheritAvailableTools)
            || requirements.RequiredTools.Contains(toolId, StringComparer.OrdinalIgnoreCase)
            || requirements.OptionalTools.Contains(toolId, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Named declarations are required even when ordinary tools are inherited.</summary>
    internal static bool IsPrivilegedTool(string toolId)
    {
        return toolId.Equals("write_file", StringComparison.OrdinalIgnoreCase)
            || toolId.Equals("edit_source", StringComparison.OrdinalIgnoreCase)
            || toolId.Equals("run_process", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks mutation endpoints without narrowing the child's inspection authority.</summary>
    internal static void ValidateMutationPath(string path, ToolInvocationContext context)
    {
        if (!context.IsChildAgent)
        {
            return;
        }

        var scope = new MutationPathScope(
            context.RepositoryPath,
            context.ChildAssignmentMode == AgentRunMode.SharedWorkspace ? [.. context.ChildMutationRoots] : []);
        MutationPathScopePolicy.ValidatePaths(scope, context.RepositoryPath, [path]);
    }

    private static string[] IntersectApprovedRoots(
        IReadOnlyList<string> parentRoots,
        IEnumerable<string> childRoots,
        string repositoryPath,
        RepositoryPathCaseContext caseContext)
    {
        var repositoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        return [.. RepositoryPathPolicy.IntersectRoots(
                parentRoots.Select(root => NormalizeRoot(root, repositoryRoot, caseContext)),
                childRoots.DefaultIfEmpty(".").Select(root => NormalizeRoot(root, repositoryRoot, caseContext)),
                caseContext)
            .Select(root => Path.GetRelativePath(repositoryRoot, root).Replace('\\', '/'))];
    }

    private static string NormalizeRoot(string root, string repositoryRoot, RepositoryPathCaseContext caseContext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root, repositoryRoot));
        if (!RepositoryPathPolicy.TryNormalizeContainedPath(repositoryRoot, normalized, out var contained, caseContext: caseContext))
        {
            throw new UnauthorizedAccessException("An approved root escapes the repository.");
        }

        return contained;
    }
}

/// <summary>Thread-safe hierarchical usage ledger that rejects budget exhaustion without sibling borrowing.</summary>
public sealed class AgentBudgetLedger
{
    private readonly AgentResourceBudget _budget;
    private readonly Lock _gate = new();
    private AgentResourceUsage _usage = new();
    private int _modelTurns;

    /// <summary>Initializes a new instance of the <see cref="AgentBudgetLedger"/> class.</summary>
    public AgentBudgetLedger(AgentResourceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        _budget = budget;
    }

    /// <summary>Gets an immutable current usage snapshot.</summary>
    public AgentResourceUsage Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _usage;
            }
        }
    }

    /// <summary>Reserves a model turn shared by the child loop and its inline procedures.</summary>
    public void ReserveModelTurn()
    {
        lock (_gate)
        {
            if (_budget.EnforceLimits && _budget.ModelTurns > 0 && _modelTurns >= _budget.ModelTurns)
            {
                throw new InvalidOperationException("The child model-turn budget is exhausted.");
            }

            _modelTurns = checked(_modelTurns + 1);
        }
    }

    /// <summary>Charges one usage delta atomically or rejects the operation before oversubscription.</summary>
    public void Charge(AgentResourceUsage delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (delta.ModelTokens < 0
            || delta.ToolCalls < 0
            || delta.EvidenceItems < 0
            || delta.Files < 0
            || delta.Bytes < 0
            || delta.Mutations < 0
            || delta.Processes < 0
            || delta.Builds < 0
            || delta.Tests < 0
            || delta.Corrections < 0
            || delta.WallTime < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(delta),
                "Resource usage deltas cannot be negative.");
        }

        lock (_gate)
        {
            var next = new AgentResourceUsage
            {
                ModelTokens = checked(_usage.ModelTokens + delta.ModelTokens),
                ToolCalls = checked(_usage.ToolCalls + delta.ToolCalls),
                EvidenceItems = checked(_usage.EvidenceItems + delta.EvidenceItems),
                Files = checked(_usage.Files + delta.Files),
                Bytes = checked(_usage.Bytes + delta.Bytes),
                Mutations = checked(_usage.Mutations + delta.Mutations),
                Processes = checked(_usage.Processes + delta.Processes),
                Builds = checked(_usage.Builds + delta.Builds),
                Tests = checked(_usage.Tests + delta.Tests),
                Corrections = checked(_usage.Corrections + delta.Corrections),
                WallTime = _usage.WallTime + delta.WallTime,
            };
            if (_budget.EnforceLimits
                && (next.ModelTokens > _budget.ModelTokens
                    || next.ToolCalls > _budget.ToolCalls
                    || next.EvidenceItems > _budget.EvidenceItems
                    || next.Files > _budget.Files
                    || next.Bytes > _budget.Bytes
                    || next.Mutations > _budget.Mutations
                    || next.Processes > _budget.Processes
                    || next.Builds > _budget.Builds
                    || next.Tests > _budget.Tests
                    || next.Corrections > _budget.Corrections
                    || next.WallTime > _budget.WallTime))
            {
                throw new InvalidOperationException("The child resource budget is exhausted.");
            }

            _usage = next;
        }
    }
}
