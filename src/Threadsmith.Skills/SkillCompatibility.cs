namespace Threadsmith.Skills;

using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <summary>Resolves skill requirements against current host, tool, model, trust, and phase facts.</summary>
public sealed class SkillCompatibilityEvaluator : ISkillCompatibilityEvaluator
{
    private static readonly HashSet<RunPhase> EligiblePhases =
    [
        RunPhase.Intake,
        RunPhase.EvidenceCollection,
        RunPhase.Completion,
    ];

    private readonly ConfiguredModelCatalog _models;
    private readonly IModelSelectionPolicy _selection;
    private readonly ConfiguredModelCatalog? _trustedModels;
    private readonly IModelSelectionPolicy? _trustedSelection;
    private readonly ToolRegistry _tools;
    private readonly string _hostVersion;

    /// <summary>Initializes a new instance of the <see cref="SkillCompatibilityEvaluator"/> class.</summary>
    public SkillCompatibilityEvaluator(
        ToolRegistry tools,
        ConfiguredModelCatalog models,
        string hostVersion,
        IModelSelectionPolicy? selection = null,
        ConfiguredModelCatalog? trustedModels = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostVersion);

        // Capture ordinary and trusted model-selection dependencies without mixing their catalogs.
        _tools = tools;
        _models = models;
        _hostVersion = hostVersion;
        _selection = selection ?? new DefaultModelSelectionPolicy(models);
        _trustedModels = trustedModels;
        _trustedSelection = trustedModels is null ? null : new DefaultModelSelectionPolicy(trustedModels);
    }

    /// <inheritdoc />
    public SkillCompatibilityResult Evaluate(
        SkillCatalogCandidate candidate,
        SkillInvocationRequest request)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(request);

        // Choose the catalog and selection policy matching the request's recorded trust boundary.
        var models = request.ModelUsesTrustedCatalog
            ? _trustedModels ?? throw new InvalidOperationException("The trusted model catalog is unavailable.")
            : _models;
        var selection = request.ModelUsesTrustedCatalog
            ? _trustedSelection ?? throw new InvalidOperationException("The trusted model selection policy is unavailable.")
            : _selection;

        // Accumulate package enablement and invocation-phase denials without stopping at the first one.
        var denials = new List<string>();
        if (!candidate.Enabled)
        {
            denials.Add("package-not-enabled");
        }

        if (!EligiblePhases.Contains(request.Phase))
        {
            denials.Add("phase-ineligible");
        }

        // Check repository trust and host-version compatibility against the package requirements.
        var requirements = candidate.Metadata.Requirements;
        if (request.Trust < requirements.MinimumTrust)
        {
            denials.Add("insufficient-repository-trust");
        }

        if (SemanticVersionComparer.Instance.Compare(
                _hostVersion,
                requirements.MinimumHostVersion) < 0
            || SemanticVersionComparer.Instance.Compare(
                _hostVersion,
                requirements.MaximumHostVersion) > 0)
        {
            denials.Add("host-version-incompatible");
        }

        // Validate required-tool registration and contract versions without expanding tool access.
        IReadOnlyDictionary<string, ToolDefinition> definitions = _tools.GetDefinitions(request.SessionId, request.RunId)
            .ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var registered = _tools.AllDefinitions.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var availableRequired = new List<string>();
        foreach (var toolId in requirements.RequiredTools)
        {
            if (!registered.TryGetValue(toolId, out var definition))
            {
                denials.Add($"required-tool-unavailable:{toolId}");
                continue;
            }

            if (requirements.ToolContractVersions.TryGetValue(toolId, out var minimumVersion)
                && SemanticVersionComparer.Instance.Compare(definition.Version, minimumVersion) < 0)
            {
                denials.Add($"tool-contract-incompatible:{toolId}");
                continue;
            }

            availableRequired.Add(toolId);
        }

        // Report optional tools absent from the currently exposed session/run definitions.
        string[] unavailableOptional =
        [
            .. requirements.OptionalTools
                .Except(requirements.RequiredTools, StringComparer.OrdinalIgnoreCase)
                .Where(tool => !definitions.ContainsKey(tool))
                .OrderBy(item => item, StringComparer.Ordinal),
        ];

        // Filter model profiles, then preserve host selection preference for model-backed steps.
        ModelProfile[] compatibleModels =
        [
            .. models.Profiles
                .Where(profile => MeetsModelRequirements(
                    profile,
                    requirements.Model,
                    request.Sensitivity))
                .OrderBy(profile => profile.Name, StringComparer.Ordinal),
        ];
        var requiresModel = RequiresModel(candidate);
        if (requiresModel && compatibleModels.Length == 0)
        {
            denials.Add("no-compatible-model");
        }
        else if (requiresModel)
        {
            compatibleModels = OrderByHostSelection(
                compatibleModels,
                requirements.Model,
                request.Sensitivity,
                selection);
        }

        // Keep compatibility denials and discovered tool/model availability in one result.
        return new SkillCompatibilityResult
        {
            IsCompatible = denials.Count == 0,
            DenialReasons = denials,
            AvailableRequiredTools = availableRequired,
            InheritedTools = requirements.InheritAvailableTools ? definitions.Keys.ToArray() : [],
            UnavailableOptionalTools = unavailableOptional,
            CompatibleModels = compatibleModels.Select(item => item.Id).ToArray(),
        };
    }

    /// <summary>Caps a package budget at the already-authoritative host ceiling.</summary>
    public static SkillBudget CapBudget(SkillBudget package, SkillBudget host)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(host);
        return new SkillBudget
        {
            ContentTokens = Math.Min(package.ContentTokens, host.ContentTokens),
            WorkflowSteps = Math.Min(package.WorkflowSteps, host.WorkflowSteps),
            ModelTurns = Math.Min(package.ModelTurns, host.ModelTurns),
            ToolCalls = Math.Min(package.ToolCalls, host.ToolCalls),
            Mutations = Math.Min(package.Mutations, host.Mutations),
            ValidationAttempts = Math.Min(package.ValidationAttempts, host.ValidationAttempts),
            WallTime = package.WallTime < host.WallTime ? package.WallTime : host.WallTime,
        };
    }

    /// <summary>Whether the workflow contains a model-backed procedure.</summary>
    internal static bool RequiresModel(SkillCatalogCandidate candidate)
    {
        return candidate.Metadata.Workflow.Steps.Any(step => step.Kind is SkillWorkflowStepKind.InvokeProcedure
            or SkillWorkflowStepKind.CollectEvidence or SkillWorkflowStepKind.Summarize);
    }

    private static ModelProfile[] OrderByHostSelection(
        IReadOnlyList<ModelProfile> compatible,
        SkillModelRequirements requirements,
        ConversationSensitivity sensitivity,
        IModelSelectionPolicy selectionPolicy)
    {
        // Ask ordinary host policy to choose using the declared workload and capability constraints.
        var workload = ParseWorkloads(requirements).FirstOrDefault(WorkloadClass.General);
        var selection = selectionPolicy.Resolve(
            new ModelSelectionRequest
            {
                WorkloadClass = workload,
                RequiredCapabilities = new ModelCapabilitySet
                {
                    Streaming = true,
                    ToolCalls = requirements.RequiresToolCalls,
                    StructuredOutput = requirements.RequiresStructuredOutput,
                },
                Constraints = new ModelSelectionConstraints
                {
                    MinimumContextWindow = requirements.MinimumContextWindow,
                    ContainsSensitiveData = sensitivity == ConversationSensitivity.Sensitive,
                },
                PreferredProfileId = (requirements.AllowedProfiles.Count > 0 ? requirements.AllowedProfiles[0] : default) is { } preferred
                    && preferred != default
                        ? preferred
                        : null,
            });

        // Rank the host-preferred profile first without admitting profiles excluded by earlier filtering.
        return
        [
            .. compatible.OrderBy(
                profile => profile.Id == selection.ProfileId ? 0 : 1),
        ];
    }

    private static bool MeetsModelRequirements(
        ModelProfile profile,
        SkillModelRequirements requirements,
        ConversationSensitivity sensitivity)
    {
        // Enforce hard capability, profile, and sensitivity constraints before workload matching.
        if (profile.ContextWindow < requirements.MinimumContextWindow
            || (requirements.RequiresToolCalls && !profile.Capabilities.ToolCalls)
            || (requirements.RequiresStructuredOutput && !profile.Capabilities.StructuredOutput)
            || (requirements.AllowedProfiles.Count > 0
                && !requirements.AllowedProfiles.Contains(profile.Id))
            || requirements.DeniedProfiles.Contains(profile.Id)
            || (sensitivity == ConversationSensitivity.Sensitive
                && profile.SensitiveDataPolicy != ModelSensitiveDataPolicy.Allowed))
        {
            return false;
        }

        // Reject unknown workload names before matching the profile's intended workloads.
        var workloads = ParseWorkloads(requirements);
        if (workloads.Length != requirements.Workloads.Count)
        {
            return false;
        }

        return workloads.Length == 0
            || profile.IntendedWorkloadClasses.Count == 0
            || workloads.Any(profile.IntendedWorkloadClasses.Contains);
    }

    private static WorkloadClass[] ParseWorkloads(SkillModelRequirements requirements)
    {
        return
        [
            .. requirements.Workloads
                .Select(item => Enum.TryParse(item, ignoreCase: true, out WorkloadClass parsed)
                    ? parsed
                    : (WorkloadClass?)null)
                .Where(item => item is not null)
                .Select(item => item ?? WorkloadClass.General),
        ];
    }
}
