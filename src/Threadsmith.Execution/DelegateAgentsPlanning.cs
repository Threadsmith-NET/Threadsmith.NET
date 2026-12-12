namespace Threadsmith.Execution;

using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <summary>Builds one immutable Plan 91 delegation from validated model-facing input.</summary>
public sealed class DelegateAgentsPlanFactory
{
    private const string ContextPolicyVersion = "agent-context/2";
    private const string InheritToolPolicyVersion = "delegate-agents-inherit/2";
    private const string ReadOnlyToolPolicyVersion = "delegate-agents-read-only/3";
    private readonly DelegateAgentsOptions _options;
    private readonly SessionModelPreferences _preferences;
    private readonly IPromptLoader _prompts;
    private readonly IConversationToolSnapshotStore _toolSnapshots;
    private readonly ITransactionalWorkspaceResolver _workspaces;
    private readonly AgentModelSelector? _models;
    private readonly IAgentCatalog? _agents;
    private readonly IToolRegistry? _registry;

    /// <summary>Initializes a new instance of the <see cref="DelegateAgentsPlanFactory"/> class.</summary>
    public DelegateAgentsPlanFactory(
        ITransactionalWorkspaceResolver workspaces,
        SessionModelPreferences preferences,
        IConversationToolSnapshotStore toolSnapshots,
        IPromptLoader prompts,
        DelegateAgentsOptions? options = null,
        AgentModelSelector? models = null,
        IAgentCatalog? agents = null,
        IToolRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(workspaces);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(toolSnapshots);
        ArgumentNullException.ThrowIfNull(prompts);
        _options = options ?? new DelegateAgentsOptions();
        _options.Validate();
        _workspaces = workspaces;
        _preferences = preferences;
        _prompts = prompts;
        _toolSnapshots = toolSnapshots;
        _models = models;
        _agents = agents;
        _registry = registry;
    }

    /// <summary>Metadata-only catalog view for synchronous request advertisement.</summary>
    internal IReadOnlyList<AgentCatalogCandidate> AgentSnapshot => _agents?.Snapshot ?? [];

    /// <summary>Resolves every ordinary model selection before admitting any child to the scheduler.</summary>
    public async Task<DelegationPlan> CreateResolvedAsync(
        DelegateAgentsInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        return (await PrepareResolvedAsync(input, context, cancellationToken)).Plan;
    }

    /// <summary>Captures executable registrations outside the durable scheduler plan.</summary>
    public async Task<PreparedDelegationExecution> PrepareResolvedAsync(
        DelegateAgentsInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(input, context);
        var catalog = _agents ?? throw new InvalidOperationException("Agent package catalog is unavailable.");
        var packages = new Dictionary<string, AgentVerifiedSnapshot>(StringComparer.Ordinal);
        foreach (var request in input.Agents)
        {
            if (!packages.ContainsKey(request.AgentId))
            {
                packages.Add(request.AgentId, await catalog.ResolveAsync(new AgentId(request.AgentId), cancellationToken));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var captures = new Dictionary<AgentAssignmentId, CapturedAgentTools>();
        var plan = CreateCore(input, context, packages, captures);
        return new PreparedDelegationExecution(plan, captures);
    }

    /// <summary>Freezes a fork/join plan with baseline or read-only live-workspace provenance.</summary>
    public DelegationPlan Create(DelegateAgentsInput input, ToolExecutionContext context)
    {
        ValidateRequest(input, context);
        if (input.Agents.Any(request => !AgentRoleNames.TryParse(request.AgentId, out _)))
        {
            throw new InvalidOperationException("Host-owned assignments require a known host role.");
        }

        return CreateCore(input, context, null);
    }

    private DelegationPlan CreateCore(
        DelegateAgentsInput input,
        ToolExecutionContext context,
        IReadOnlyDictionary<string, AgentVerifiedSnapshot>? packages,
        IDictionary<AgentAssignmentId, CapturedAgentTools>? captures = null)
    {
        var workspaceId = ValidateRequest(input, context);
        WorkspaceBaseline? baseline;
        try
        {
            baseline = _workspaces.GetWorkspace(workspaceId).Baseline;
        }
        catch (KeyNotFoundException) when (input.Agents.All(agent => agent.ToolAccess == DelegateAgentToolAccess.ReadOnly))
        {
            var snapshotId = context.Invocation.ModelVisibleToolSnapshotId
                ?? throw new InvalidOperationException("Read-only delegation requires the parent request's workspace context.");
            var captured = _toolSnapshots.ResolveContext(snapshotId, context.SessionId, context.RunId);
            if (captured?.WorkspaceId != workspaceId
                || !PathsEqual(captured.RepositoryPath, context.Invocation.RepositoryPath))
            {
                throw new InvalidOperationException("Read-only delegation workspace context does not match the parent request.");
            }

            baseline = null;
        }

        return CreatePlan(input, context, workspaceId, baseline, packages, captures);
    }

    private WorkspaceId ValidateRequest(DelegateAgentsInput input, ToolExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Invocation.RequestedBy, "model", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Subagents require a model-requested delegate_agents tool call.");
        }

        DelegateAgentsInputValidator.Validate(input, _options);
        if (context.Invocation.IntelligenceRun is { } intelligence)
        {
            if (context.Invocation.IsChildAgent
                || intelligence.Operation != RepositoryIntelligenceOperation.Onboard
                || !intelligence.IsCoverageReviewActive
                || intelligence.CancellationToken.IsCancellationRequested)
            {
                throw new UnauthorizedAccessException("Intelligence investigators are available only during final onboarding coverage.");
            }

            if (input.Agents.Count > 2 || input.Agents.Any(request =>
                request.AgentId != "explorer" || request.ToolAccess != DelegateAgentToolAccess.ReadOnly))
            {
                throw new ArgumentException("Onboarding accepts at most two read-only Explorer investigators per call.", nameof(input));
            }

            if (input.Agents.Any(request => (long)request.Task.Length + CombineContext(input.SharedContext, request.Context).Length > 8_192))
            {
                throw new ArgumentException("Each onboarding investigator needs a task and brief totaling at most 8192 characters.", nameof(input));
            }
        }

        return context.Invocation.WorkspaceId
            ?? throw new InvalidOperationException("Agent delegation requires an opened workspace.");
    }

    private DelegationPlan CreatePlan(
        DelegateAgentsInput input,
        ToolExecutionContext context,
        WorkspaceId workspaceId,
        WorkspaceBaseline? baseline,
        IReadOnlyDictionary<string, AgentVerifiedSnapshot>? packages,
        IDictionary<AgentAssignmentId, CapturedAgentTools>? captures)
    {
        if (baseline is not null && (baseline.WorkspaceId != workspaceId
            || !PathsEqual(baseline.RepositoryPath, context.Invocation.RepositoryPath)))
        {
            throw new InvalidOperationException("Agent delegation workspace context does not match the active baseline.");
        }

        // Freeze one acceptance time and preference snapshot for every assignment in the plan.
        var acceptedAt = DateTimeOffset.UtcNow;
        var preference = _preferences.Capture();
        AgentAssignment[] assignments = [.. input.Agents.Select(request => CreateAssignment(
            request,
            input.SharedContext,
            context,
            preference,
            acceptedAt,
            packages?.GetValueOrDefault(request.AgentId),
            captures))];
        var plan = new DelegationPlan
        {
            DelegationId = DelegationId.New(),
            Provenance = new DelegationProvenance
            {
                SessionId = context.SessionId,
                ParentRunId = context.RunId,
                ToolInvocationId = context.ToolInvocationId,
                RepositoryIdentity = context.Invocation.RepositoryPath,
                BaselineIdentity = baseline is null ? null : WorkspaceBaselineIdentity.Create(baseline),
                WorkspaceId = workspaceId,
            },
            Assignments = assignments,
            AssignmentLimits = _options.CreateAssignmentLimits(),
            ParentBudget = SumBudgets(assignments),
            AcceptedAt = acceptedAt,
        };
        DelegationPlanValidator.Validate(plan);
        return plan;
    }

    private AgentAssignment CreateAssignment(
        DelegateAgentRequest request,
        string? sharedContext,
        ToolExecutionContext context,
        SessionModelPreferenceSnapshot preference,
        DateTimeOffset acceptedAt,
        AgentVerifiedSnapshot? package,
        IDictionary<AgentAssignmentId, CapturedAgentTools>? captures)
    {
        var captured = ResolveRegistrations(request.ToolAccess, context, package);
        var definitions = captured.Registrations.Select(item => item.Tool.Definition).ToArray();
        var inherit = request.ToolAccess == DelegateAgentToolAccess.Inherit;
        var allowedNetworkToolIds = definitions
            .Where(definition => inherit || definition.ReadOnlySubagentNetworkAvailable)
            .Select(definition => definition.Id)
            .ToArray();
        var assignment = new AgentAssignment
        {
            AssignmentId = AgentAssignmentId.New(),
            ChildRunId = RunId.New(),
            Role = request.Role,
            AgentId = package?.Identity.AgentId,
            Package = package,
            Mode = inherit ? AgentRunMode.SharedWorkspace
                : request.Role is AgentRole.Explorer or AgentRole.Implementer
                    ? AgentRunMode.ReadOnlyBaseline
                    : AgentRunMode.ReadOnlyReview,
            Objective = request.Task.Trim(),
            Tasks = [_prompts.Get(context.Invocation.IntelligenceRun is null
                ? PromptFileNames.ContextChildAgentStructuredFindingsTask
                : PromptFileNames.ContextChildAgentIntelligenceInvestigation)],
            InitialContext = CombineContext(sharedContext, request.Context),
            OutputSchema = DelegateAgentsContract.ResponseSchema,
            StoppingCondition = "Stop after the assigned question is answered or the bounded evidence surface is exhausted.",
            Deadline = _options.EffectiveChildBudget.CreateDeadline(acceptedAt),
            Scope = CreateScope(context.Invocation),
            Policy = new AgentPolicySnapshot
            {
                AllowedToolIds = definitions.Select(definition => definition.Id).ToArray(),
                AllowedNetworkToolIds = allowedNetworkToolIds,
                TrustCeiling = !inherit && context.Invocation.TrustLevel > RepositoryTrustLevel.TrustedBuild
                    ? RepositoryTrustLevel.TrustedBuild
                    : context.Invocation.TrustLevel,
                AllowNetwork = inherit || allowedNetworkToolIds.Length > 0,
                AllowProcesses = inherit && definitions.Any(definition =>
                    definition.Category is ToolCategory.ProcessExecution or ToolCategory.CodeExecution),
                ProhibitedPaths = context.Invocation.ProhibitedPaths.ToArray(),
                Sensitivity = context.Invocation.Sensitivity,
                ResultLimits = _options.ResultLimits,
                ModelProfileId = context.Invocation.ModelProfileId ?? preference.ProfileId ?? default,
                ReasoningLevel = context.Invocation.ModelReasoningLevel ?? preference.Reasoning.ToString(),
                ModelSelectionRationale = context.Invocation.ModelProfileId is null && preference.ProfileId is null
                    ? "Select a compatible profile for the child role."
                    : "Prefer the frozen parent profile, subject to role configuration and request compatibility.",
                IncludeParentEvidence = context.Invocation.IntelligenceRun is null,
                ContextPolicyVersion = context.Invocation.IntelligenceRun is null
                    ? ContextPolicyVersion : "agent-context/onboarding-brief/1",
                ToolPolicyVersion = request.ToolAccess == DelegateAgentToolAccess.ReadOnly
                    ? ReadOnlyToolPolicyVersion
                    : InheritToolPolicyVersion,
            },
            Budget = _options.EffectiveChildBudget,
        };

        captures?.Add(assignment.AssignmentId, captured);

        // Freeze model routing only after the assignment's tool and trust ceilings are established.
        if (_models is null)
        {
            if (package is not null)
            {
                throw new InvalidOperationException("Agent package compatibility requires a host model selector.");
            }

            return assignment;
        }

        assignment = assignment with
        {
            Policy = _models.FreezePolicy(assignment, inheritTrustedModelCatalog: context.Invocation.ModelUsesTrustedCatalog),
        };
        return assignment;
    }

    private static string CombineContext(string? sharedContext, string? context)
    {
        var shared = sharedContext?.Trim() ?? string.Empty;
        var individual = context?.Trim() ?? string.Empty;
        return shared.Length == 0 ? individual
            : individual.Length == 0 ? shared
            : $"{shared}\n\n{individual}";
    }

    private CapturedAgentTools ResolveRegistrations(
        DelegateAgentToolAccess access,
        ToolExecutionContext context,
        AgentVerifiedSnapshot? package)
    {
        var snapshotId = context.Invocation.ModelVisibleToolSnapshotId
            ?? throw new InvalidOperationException(
                "Agent delegation requires the exact parent model-visible tool snapshot.");
        var registrations = _toolSnapshots.Resolve(snapshotId, context.SessionId, context.RunId).ToList();
        var requiredNativeIds = new List<string>();
        var childContext = context.Invocation with
        {
            IsChildAgent = true,
            ChildAssignmentMode = access == DelegateAgentToolAccess.Inherit ? AgentRunMode.SharedWorkspace : AgentRunMode.ReadOnlyBaseline,
            ChildDeclaredToolIds = package is null ? [] : package.Requirements.RequiredTools.Concat(package.Requirements.OptionalTools).ToArray(),
            RequiredSkillToolIds = [],
            TrustLevel = access == DelegateAgentToolAccess.ReadOnly && context.Invocation.TrustLevel > RepositoryTrustLevel.TrustedBuild
                ? RepositoryTrustLevel.TrustedBuild : context.Invocation.TrustLevel,
        };
        if (package is not null && (childContext.TrustLevel < package.Requirements.MinimumTrust
            || (context.Invocation.SecurityPolicy is { } security && security.MaximumTrust < package.Requirements.MinimumTrust)))
        {
            throw new UnauthorizedAccessException($"Agent '{package.Identity.AgentId.Value}' requires {package.Requirements.MinimumTrust} repository trust.");
        }

        // Only absent, explicitly required native helpers can bypass ordinary catalog enablement.
        foreach (var toolId in package?.Requirements.RequiredTools ?? [])
        {
            if (registrations.Any(item => item.Tool.Definition.Id.Equals(toolId, StringComparison.OrdinalIgnoreCase))
                || AgentToolPolicy.IsPrivilegedTool(toolId)
                || _registry is null)
            {
                continue;
            }

            if (RequiredNativeToolResolver.TryResolve(_registry, toolId, childContext) is { } registration)
            {
                registrations.Add(registration);
                requiredNativeIds.Add(toolId);
            }
        }

        ToolRegistration[] admitted =
        [
            .. registrations

                // Each child gets its own evidence reader bound to its evidence ownership.
                .Where(registration => registration.Implementation is not ChildAgentEvidenceTool)
                .Where(registration => AgentToolPolicy.IsDeclared(registration.Tool.Definition.Id, package?.Requirements)
                    && ConversationToolAvailability.IsAdvertised(registration.Tool.Definition, childContext)
                    && (registration.Implementation is not IRepositoryFeatureTool feature || feature.CaptureAvailability(childContext.RepositoryPath).Ready)
                    && (package is null
                        || !package.Requirements.ToolContractVersions.TryGetValue(registration.Tool.Definition.Id, out var minimumVersion)
                        || SemanticVersionComparer.Instance.Compare(registration.Tool.Definition.Version, minimumVersion) >= 0))
                .OrderBy(registration => registration.Tool.Definition.Id, StringComparer.Ordinal),
        ];
        if (package is not null)
        {
            var unmet = package.Requirements.RequiredTools.Except(admitted.Select(item => item.Tool.Definition.Id), StringComparer.OrdinalIgnoreCase).ToArray();
            if (unmet.Length > 0)
            {
                throw new UnauthorizedAccessException($"Agent '{package.Identity.AgentId.Value}' has unavailable required tools: {string.Join(", ", unmet)}.");
            }
        }

        return new CapturedAgentTools([.. admitted], [.. requiredNativeIds], _registry);
    }

    private static AgentAssignmentScope CreateScope(ToolInvocationContext context)
    {
        var repositoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.RepositoryPath));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var roots = context.ApprovedRoots.Count == 0 ? ["."] : context.ApprovedRoots;
        if (context.PolicyBinding?.YoloMode.IsEnabled == true && !context.IsChildAgent)
        {
            roots = ["."];
        }

        // Freeze the current parent's authority without rewriting earlier assignment scopes.
        string[] directories =
        [
            .. roots.Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root, repositoryRoot)))
                .Select(root => root.Equals(repositoryRoot, comparison)
                    ? string.Empty
                    : root.StartsWith(repositoryRoot + Path.DirectorySeparatorChar, comparison)
                        ? Path.GetRelativePath(repositoryRoot, root).Replace('\\', '/')
                        : throw new UnauthorizedAccessException("A parent approved root escapes the repository."))
                .Where(root => root.Length > 0)
                .Distinct(comparison == StringComparison.OrdinalIgnoreCase
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal),
        ];
        return new AgentAssignmentScope
        {
            Directories = directories,
            IsOwnershipProven = true,
        };
    }

    private static AgentResourceBudget SumBudgets(IReadOnlyList<AgentAssignment> assignments)
    {
        return AgentResourceBudget.Aggregate(assignments.Select(item => item.Budget).ToArray());
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }
}
