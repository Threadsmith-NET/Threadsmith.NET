namespace Threadsmith.Models;

using Threadsmith.Core;

/// <summary>Host-owned selected child model and reasoning rationale.</summary>
public sealed record AgentModelSelection(
    ModelProfileId ProfileId,
    ReasoningLevel ReasoningLevel,
    IReadOnlyList<string> Rationale)
{
    /// <summary>Provider model identifier used for advisory image estimates.</summary>
    public string? ModelId { get; init; }

    /// <summary>Selected profile context-window authority.</summary>
    public required int ContextWindowTokens { get; init; }

    /// <summary>Selected profile request output reserve.</summary>
    public required int OutputReserveTokens { get; init; }

    /// <summary>Selected profile hard output limit.</summary>
    public required int MaximumOutputTokens { get; init; }

    /// <summary>Gets the exact provider-owned instruction contribution for the selected profile.</summary>
    public ModelProviderInstructions? ProviderInstructions { get; init; }

    /// <summary>Frozen preference and effective request route for checkpoints and diagnostics.</summary>
    public AgentModelProvenance? Provenance { get; init; }

    /// <summary>Whether this selection must dispatch through the repository-excluding provider.</summary>
    public bool UsesTrustedCatalog => Provenance?.UsesTrustedCatalog == true;
}

/// <summary>Selects a configured model for one frozen child role and workload.</summary>
public sealed class AgentModelSelector
{
    private readonly ConfiguredModelCatalog _catalog;
    private readonly IModelProviderInstructionResolver? _providerInstructionResolver;
    private readonly IModelProviderInstructionResolver? _trustedProviderInstructionResolver;
    private readonly IModelSelectionPolicy _selection;
    private readonly IModelSelectionPolicy _trustedSelection;
    private readonly AgentRoleModelPolicy _roleModels;

    /// <summary>Initializes a new instance of the <see cref="AgentModelSelector"/> class.</summary>
    public AgentModelSelector(
        ConfiguredModelCatalog catalog,
        IModelSelectionPolicy selection,
        IModelProviderInstructionResolver? providerInstructionResolver = null,
        AgentRoleModelPolicy? roleModels = null,
        IModelProviderInstructionResolver? trustedProviderInstructionResolver = null)
    {
        // Validate required selection services.
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(selection);

        // Retain selection services and create the trusted catalog policy.
        _catalog = catalog;
        _selection = selection;
        _providerInstructionResolver = providerInstructionResolver;
        _roleModels = roleModels ?? new AgentRoleModelPolicy();
        _trustedProviderInstructionResolver = trustedProviderInstructionResolver;
        _trustedSelection = new DefaultModelSelectionPolicy(_roleModels.TrustedCatalog);
    }

    /// <summary>Selects a compatible configured model without allowing the child to switch it.</summary>
    public AgentModelSelection Select(AgentAssignment assignment, bool? requireToolCalls = null)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        // Use frozen provenance or derive the initial preference from the assignment.
        var preference = assignment.Policy.ModelSelection ?? CreatePreference(assignment);
        var request = CreateRequest(
            assignment.Role,
            assignment.Budget,
            assignment.Policy.Sensitivity,
            requireToolCalls ?? assignment.Policy.AllowedToolIds.Count > 0,
            preference.EffectiveProfileId == default ? null : preference.EffectiveProfileId);
        return Resolve(assignment.Role, preference, request);
    }

    /// <summary>Checks package requirements against the host-selected route without selecting a replacement.</summary>
    public void ValidatePackageCompatibility(AgentAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        // Skip package-specific requirements when no package is attached.
        if (assignment.Package is not { } package)
        {
            return;
        }

        // Read the package host-contract range.
        var requirements = package.Requirements;

        // Reject packages outside the supported host version range.
        if (SemanticVersionComparer.Instance.Compare(SkillRequirementSet.HostContractVersion, requirements.MinimumHostVersion) < 0
            || SemanticVersionComparer.Instance.Compare(SkillRequirementSet.HostContractVersion, requirements.MaximumHostVersion) > 0)
        {
            throw new InvalidOperationException("Agent package host version is incompatible.");
        }

        // Resolve the assigned profile and parse package workload requirements.
        var selected = Select(assignment);
        var catalog = selected.UsesTrustedCatalog ? _roleModels.TrustedCatalog : _catalog;
        var profile = catalog.Get(selected.ProfileId);
        var model = requirements.Model;
        var workloads = model.Workloads.Select(item => Enum.TryParse<WorkloadClass>(item, true, out var workload)
            && Enum.IsDefined(workload) ? workload : throw new InvalidOperationException("Unsupported agent workload requirement.")).ToArray();

        // Require the assigned route to satisfy every package constraint.
        if (profile.ContextWindow < model.MinimumContextWindow
            || (model.RequiresToolCalls && !profile.Capabilities.ToolCalls)
            || (model.RequiresStructuredOutput && !profile.Capabilities.StructuredOutput)
            || (model.AllowedProfiles.Count > 0 && !model.AllowedProfiles.Contains(profile.Id))
            || model.DeniedProfiles.Contains(profile.Id)
            || (workloads.Length > 0 && profile.IntendedWorkloadClasses.Count > 0
                && !workloads.Any(profile.IntendedWorkloadClasses.Contains)))
        {
            throw new InvalidOperationException("The assigned model does not satisfy agent package requirements.");
        }
    }

    /// <summary>Previews ordinary child routing using the same preference and compatibility policy as assignment admission.</summary>
    /// <remarks>Actual request capacity and sensitivity are rechecked before dispatch; incompatibility stops the request.</remarks>
    public AgentModelSelection Preview(
        AgentRole role,
        ModelProfileId parentProfileId,
        ReasoningLevel parentReasoning,
        AgentResourceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var preference = CreatePreference(role, parentProfileId, parentReasoning.ToString());
        return Resolve(role, preference, CreateRequest(
            role, budget, ConversationSensitivity.None, true, preference.EffectiveProfileId));
    }

    /// <summary>Freezes precedence and initial compatible selection before persisting an assignment.</summary>
    /// <remarks>Existing provenance is retained unchanged across restore and process configuration changes.</remarks>
    public AgentPolicySnapshot FreezePolicy(
        AgentAssignment assignment,
        ModelProfileId? applicationProfileId = null,
        ReasoningLevel? applicationReasoningLevel = null,
        bool inheritModelPreference = true,
        bool? requireToolCalls = null,
        bool inheritTrustedModelCatalog = false)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        // Preserve existing provenance after rechecking package compatibility.
        if (assignment.Policy.ModelSelection is not null)
        {
            ValidatePackageCompatibility(assignment);
            return assignment.Policy;
        }

        // Freeze preference precedence and the initial compatible route together.
        var preference = CreatePreference(
            assignment,
            applicationProfileId,
            applicationReasoningLevel,
            inheritModelPreference,
            inheritTrustedModelCatalog);
        var selected = Select(
            assignment with { Policy = assignment.Policy with { ModelSelection = preference } },
            requireToolCalls);
        var policy = assignment.Policy with
        {
            ModelProfileId = selected.ProfileId,
            ReasoningLevel = selected.ReasoningLevel.ToString(),
            ModelSelectionRationale = string.Join("; ", selected.Rationale),
            ModelSelection = selected.Provenance,
        };
        ValidatePackageCompatibility(assignment with { Policy = policy });
        return policy;
    }

    /// <summary>Checks the complete assembled request before every child call without changing the assigned model.</summary>
    /// <remarks>
    /// A changed profile requires the caller to rebuild provider instructions, output reserve, and wire estimates,
    /// then repeat this check. The caller retains deadline cancellation through provider enumeration.
    /// When <paramref name="useProfileOutputReserve"/> is true, each candidate supplies its own output reserve and provider instructions;
    /// the request's output ceiling is a provisional profile default. Selection constraints remain independent
    /// hard requirements and must not include the provisional wire estimate, which is checked separately.
    /// </remarks>
    public AgentModelSelection SelectForRequest(
        AgentAssignment assignment,
        ModelStreamRequest request,
        bool useProfileOutputReserve = false)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(request);

        // Reject requests that do not belong to the frozen child assignment.
        if (request.RunId != assignment.ChildRunId)
        {
            throw new InvalidOperationException("Child model request does not belong to the frozen assignment.");
        }

        // Stop expired assignments before model admission.
        if (assignment.Deadline <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException("Child model request deadline has expired.");
        }

        // Require frozen provenance and complete wire-capacity evidence.
        var preference = assignment.Policy.ModelSelection ?? Select(assignment).Provenance
            ?? throw new InvalidOperationException("Child model selection provenance is missing.");
        var estimate = request.WireEstimate
            ?? throw new InvalidOperationException("Child model request requires a complete wire-capacity estimate.");
        var wireTokens = estimate.TotalCapacityTokens;

        // Reject invalid capacity values before comparing candidate profiles.
        if (estimate.WireInputTokens < 0 || estimate.OutputReserveTokens < 0
            || (!useProfileOutputReserve && wireTokens > int.MaxValue)
            || request.MaximumOutputTokens is <= 0)
        {
            throw new InvalidOperationException("Child model request capacity is invalid or exceeds supported limits.");
        }

        // Combine actual request requirements with the frozen assignment constraints.
        var requirements = new ModelSelectionRequest
        {
            WorkloadClass = GetWorkload(assignment.Role),
            RequiredCapabilities = request.RequiredCapabilities with
            {
                Streaming = true,
                ToolCalls = request.RequiredCapabilities.ToolCalls || request.Tools.Count > 0,
            },
            Constraints = request.SelectionConstraints with
            {
                MinimumContextWindow = useProfileOutputReserve
                    ? request.SelectionConstraints.MinimumContextWindow
                    : Math.Max(request.SelectionConstraints.MinimumContextWindow, (int)wireTokens),
                ContainsSensitiveData = request.ContainsSensitiveData
                    || request.SelectionConstraints.ContainsSensitiveData
                    || assignment.Policy.Sensitivity == ConversationSensitivity.Sensitive,
            },
            PreferredProfileId = preference.EffectiveProfileId,
        };
        return Resolve(
            assignment.Role,
            preference,
            requirements,
            useProfileOutputReserve ? null : request.MaximumOutputTokens,
            useProfileOutputReserve ? GetProfileNeutralInputTokens(request, estimate) : null);
    }

    /// <summary>Returns whether the catalog can satisfy the model-callable Explorer contract.</summary>
    public bool CanSelectExplorer(
        AgentResourceBudget budget,
        ConversationSensitivity sensitivity,
        bool requireToolCalls = true)
    {
        return CanSelectRole(AgentRole.Explorer, budget, sensitivity, requireToolCalls);
    }

    /// <summary>Returns whether an ordinary role has a compatible model for its workload and tools.</summary>
    public bool CanSelectRole(
        AgentRole role,
        AgentResourceBudget budget,
        ConversationSensitivity sensitivity,
        bool requireToolCalls = true)
    {
        // Translate the role and resource budget into model requirements.
        ArgumentNullException.ThrowIfNull(budget);
        var request = CreateRequest(
            role,
            budget,
            sensitivity,
            requireToolCalls,
            preferredProfileId: null);

        // Evaluate compatibility against the catalog authorized for this role.
        var catalog = _roleModels.Get(role) is null ? _catalog : _roleModels.TrustedCatalog;
        return catalog.Profiles.Any(profile =>
            ModelCapabilityNegotiator.Negotiate(profile, request).IsCompatible);
    }

    private static ModelSelectionRequest CreateRequest(
        AgentRole role,
        AgentResourceBudget budget,
        ConversationSensitivity sensitivity,
        bool requireToolCalls,
        ModelProfileId? preferredProfileId)
    {
        // Construct the role's capabilities, resource constraints, and preferred identity.
        return new ModelSelectionRequest
        {
            WorkloadClass = GetWorkload(role),
            RequiredCapabilities = new ModelCapabilitySet
            {
                Streaming = true,
                ToolCalls = requireToolCalls,
                StructuredOutput = false,
            },
            Constraints = new ModelSelectionConstraints
            {
                MinimumContextWindow = budget.EnforceLimits
                    ? checked((int)Math.Min(budget.ModelTokens, int.MaxValue))
                    : 0,
                ContainsSensitiveData = sensitivity == ConversationSensitivity.Sensitive,
            },
            PreferredProfileId = preferredProfileId,
        };
    }

    private static WorkloadClass GetWorkload(AgentRole role)
    {
        // Map the frozen role to its host-owned workload class.
        return role switch
        {
            AgentRole.Explorer => WorkloadClass.General,
            AgentRole.Implementer => WorkloadClass.CodeEdit,
            AgentRole.SecurityReviewer or AgentRole.TestReviewer
                or AgentRole.PerformanceReviewer or AgentRole.ArchitectureReviewer or AgentRole.BugReviewer => WorkloadClass.Review,
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
    }

    private AgentModelProvenance CreatePreference(
        AgentAssignment assignment,
        ModelProfileId? applicationProfileId = null,
        ReasoningLevel? applicationReasoningLevel = null,
        bool inheritModelPreference = true,
        bool inheritTrustedModelCatalog = false)
    {
        return CreatePreference(
            assignment.Role,
            assignment.Policy.ModelProfileId,
            assignment.Policy.ReasoningLevel,
            applicationProfileId,
            applicationReasoningLevel,
            inheritModelPreference,
            inheritTrustedModelCatalog);
    }

    private AgentModelProvenance CreatePreference(
        AgentRole role,
        ModelProfileId inheritedProfileId,
        string inheritedReasoning,
        ModelProfileId? applicationProfileId = null,
        ReasoningLevel? applicationReasoningLevel = null,
        bool inheritModelPreference = true,
        bool inheritTrustedModelCatalog = false)
    {
        // Read role configuration before applying model-preference precedence.
        var route = _roleModels.Get(role);
        var source = AgentModelSelectionSource.Default;
        ModelProfileId? profileId = null;
        string? reasoning = null;

        // Give an explicit application pin the highest priority.
        if (applicationProfileId is { } pin)
        {
            source = AgentModelSelectionSource.ApplicationPin;
            profileId = pin;
            reasoning = applicationReasoningLevel?.ToString();
        }

        // Use trusted role configuration when no application pin is present.
        else if (route is not null)
        {
            source = AgentModelSelectionSource.RoleConfiguration;
            profileId = route.ProfileId;
            reasoning = route.ReasoningLevel.ToString();
        }

        // Inherit the parent route only when policy permits it.
        else if (inheritModelPreference && inheritedProfileId != default)
        {
            source = AgentModelSelectionSource.Inherited;
            profileId = inheritedProfileId;
            reasoning = inheritedReasoning;
        }

        // Bind the chosen preference to its permitted catalog and reasoning metadata.
        var trusted = source == AgentModelSelectionSource.RoleConfiguration
            || (source == AgentModelSelectionSource.Inherited && inheritTrustedModelCatalog);
        var catalog = trusted ? _roleModels.TrustedCatalog : _catalog;
        var profile = catalog.Profiles.FirstOrDefault(item => item.Id == profileId);

        // Reject explicit pins that are absent from the permitted catalog.
        if (applicationProfileId is not null && profile is null)
        {
            throw new InvalidOperationException("Application child model pin refers to a missing or disabled profile.");
        }

        // Capture provider and reasoning metadata without inventing a missing profile.
        var providerId = profile is null ? null : _roleModels.GetProviderId(profile, trusted);
        var parsedReasoning = profile is null ? ReasoningLevel.None : ParseReasoning(reasoning, profile);
        return new AgentModelProvenance
        {
            Source = source,
            ConfiguredProviderId = providerId,
            ConfiguredProfileId = profileId,
            ConfiguredReasoningLevel = profileId is null ? null : parsedReasoning.ToString(),
            EffectiveProviderId = providerId ?? string.Empty,
            EffectiveProfileId = profileId ?? default,
            EffectiveReasoningLevel = parsedReasoning.ToString(),
            UsesTrustedCatalog = trusted,
        };
    }

    private AgentModelSelection Resolve(
        AgentRole role,
        AgentModelProvenance preference,
        ModelSelectionRequest request,
        int? maximumOutputTokens = null,
        int? wireInputTokens = null)
    {
        // Require valid frozen selection authority.
        if (!Enum.IsDefined(preference.Source)
            || (preference.Source == AgentModelSelectionSource.RoleConfiguration && !preference.UsesTrustedCatalog))
        {
            throw new InvalidOperationException("Frozen child model selection authority is invalid.");
        }

        // Select the permitted catalog and locate the frozen route.
        var catalog = preference.UsesTrustedCatalog ? _roleModels.TrustedCatalog : _catalog;
        var preferred = catalog.Profiles.FirstOrDefault(item => item.Id == preference.EffectiveProfileId);

        // Reject provider-binding changes to the frozen profile.
        if (preferred is not null && !string.IsNullOrEmpty(preference.EffectiveProviderId)
            && !string.Equals(
                _roleModels.GetProviderId(preferred, preference.UsesTrustedCatalog),
                preference.EffectiveProviderId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Frozen child model provider binding has changed; create a new assignment.");
        }

        // Retain complete message/tool input while substituting only candidate-owned instructions and reserves.
        var candidates = catalog.Profiles.Where(profile =>
            (preference.EffectiveProfileId == default || profile.Id == preference.EffectiveProfileId)
            && (maximumOutputTokens is null || profile.MaximumOutputTokens >= maximumOutputTokens)
            && NegotiateRequest(profile, request, wireInputTokens, preference.UsesTrustedCatalog).IsCompatible).ToArray();

        // Stop when the assigned model cannot satisfy the complete request.
        if (candidates.Length == 0)
        {
            throw new InvalidOperationException(
                "The assigned child model is unavailable or cannot satisfy the complete request. Automatic model failover is disabled. "
                + (preferred is null ? "The assigned profile is missing or disabled."
                    : string.Join("; ", NegotiateRequest(preferred, request, wireInputTokens, preference.UsesTrustedCatalog).RejectionReasons)));
        }

        // Resolve within the compatible candidates without enabling automatic failover.
        var policy = candidates.Length != catalog.Profiles.Count
            ? new DefaultModelSelectionPolicy(new ConfiguredModelCatalog(candidates, enforceHttps: false))
            : preference.UsesTrustedCatalog ? _trustedSelection : _selection;
        var selected = policy.Resolve(request);
        var profile = catalog.Get(selected.ProfileId);

        // Recheck the selected route against actual input and output requirements.
        if (!NegotiateRequest(profile, request, wireInputTokens, preference.UsesTrustedCatalog).IsCompatible
            || (maximumOutputTokens is { } outputTokens && outputTokens > profile.MaximumOutputTokens))
        {
            throw new InvalidOperationException("Child model selection did not satisfy the actual request.");
        }

        // Keep the assigned route and reasoning; initial unassigned selection uses the host default.
        var reasoning = selected.ProfileId == preference.EffectiveProfileId
            ? ParseReasoning(preference.EffectiveReasoningLevel, profile)
            : profile.DefaultReasoningLevel;
        var provenance = preference with
        {
            EffectiveProviderId = _roleModels.GetProviderId(profile, preference.UsesTrustedCatalog),
            EffectiveProfileId = profile.Id,
            EffectiveReasoningLevel = reasoning.ToString(),
            FallbackReason = null,
        };
        return new AgentModelSelection(
            profile.Id,
            reasoning,
            [
                $"role={role}",
                $"source={provenance.Source}",
                $"reasoning={reasoning}",
                "Selected assigned model or initial host default; automatic failover is disabled.",
            ])
        {
            ModelId = profile.ModelId,
            ContextWindowTokens = profile.ContextWindow,
            OutputReserveTokens = profile.EffectiveRequestOutputTokenReserve,
            MaximumOutputTokens = profile.MaximumOutputTokens,
            ProviderInstructions = ResolveProviderInstructions(profile.Id, preference.UsesTrustedCatalog),
            Provenance = provenance,
        };
    }

    private ModelCapabilityNegotiationResult NegotiateRequest(
        ModelProfile profile,
        ModelSelectionRequest request,
        int? wireInputTokens,
        bool usesTrustedCatalog)
    {
        // Recalculate capacity with candidate-owned instructions and output reserve.
        if (wireInputTokens is { } inputTokens)
        {
            var instructions = ResolveProviderInstructions(profile.Id, usesTrustedCatalog);
            var capacity = (long)inputTokens + GetProviderInstructionContribution(instructions)
                + profile.EffectiveRequestOutputTokenReserve;

            // Reject capacities outside the supported integer range.
            if (capacity > int.MaxValue)
            {
                return new ModelCapabilityNegotiationResult(false, ["complete request capacity exceeds supported limits"]);
            }

            // Raise the minimum context requirement without changing other constraints.
            request = request with
            {
                Constraints = request.Constraints with
                {
                    MinimumContextWindow = Math.Max(request.Constraints.MinimumContextWindow, (int)capacity),
                },
            };
        }

        return ModelCapabilityNegotiator.Negotiate(profile, request);
    }

    private ModelProviderInstructions? ResolveProviderInstructions(ModelProfileId profileId, bool usesTrustedCatalog)
    {
        // Resolve instructions through the catalog authority of the selected profile.
        return (usesTrustedCatalog ? _trustedProviderInstructionResolver : _providerInstructionResolver)?.Resolve(profileId);
    }

    private static int GetProfileNeutralInputTokens(ModelStreamRequest request, ModelWireEstimate estimate)
    {
        // Isolate the original provider-instruction contribution.
        var providerEstimate = ModelWireEstimator.Estimate(
            [], default, 0, 0, request.ProviderInstructions);
        var contribution = GetProviderInstructionContribution(request.ProviderInstructions);

        // Reject estimates that cannot safely remove the provider-owned contribution.
        if (estimate.ProviderInstructionTokens != providerEstimate.ProviderInstructionTokens
            || estimate.WireInputTokens < contribution)
        {
            throw new InvalidOperationException("Child model request provider-instruction estimate is inconsistent.");
        }

        return estimate.WireInputTokens - contribution;
    }

    private static int GetProviderInstructionContribution(ModelProviderInstructions? instructions)
    {
        // An absent instruction block contributes no capacity.
        if (instructions is null)
        {
            return 0;
        }

        var withInstructions = ModelWireEstimator.Estimate([], default, 0, 0, instructions);
        var withoutInstructions = ModelWireEstimator.Estimate([], default, 0, 0);
        return withInstructions.WireInputTokens - withoutInstructions.WireInputTokens;
    }

    private static ReasoningLevel ParseReasoning(string? configured, ModelProfile profile)
    {
        // Use the profile default unless a valid reasoning override is supplied.
        var reasoning = string.IsNullOrWhiteSpace(configured)
            ? profile.DefaultReasoningLevel
            : ReasoningLevel.TryParse(configured, out var parsed)
                ? parsed
                : throw new InvalidDataException("Child reasoning level is invalid.");

        // Require the selected model to support the resolved reasoning level.
        if (!profile.SupportsReasoningLevel(reasoning))
        {
            throw new InvalidOperationException("Selected child model does not support the requested reasoning level.");
        }

        return reasoning;
    }
}
