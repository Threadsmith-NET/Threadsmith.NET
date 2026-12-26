namespace Threadsmith.Context;

using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Mutable host-owned hint source used until the extension capability registry is available.</summary>
public sealed class InMemoryModelPreferenceSnapshotProvider : IModelPreferenceSnapshotProvider
{
    private readonly Lock _gate = new();
    private IReadOnlyList<ModelPreferenceHint> _hints = [];

    /// <summary>Replaces the active hint snapshot; the next assembly observes the change.</summary>
    public void Replace(IEnumerable<ModelPreferenceHint> hints)
    {
        ArgumentNullException.ThrowIfNull(hints);

        // Replace the hint set as one synchronized snapshot.
        lock (_gate)
        {
            _hints = hints.ToArray();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ModelPreferenceHint> Snapshot(WorkloadClass workloadClass)
    {
        // Return a detached hint list in stable priority order.
        lock (_gate)
        {
            return _hints
                .Where(hint => hint.WorkloadClass == workloadClass)
                .OrderByDescending(hint => hint.Priority)
                .ThenBy(hint => hint.Source, StringComparer.Ordinal)
                .ToArray();
        }
    }
}

/// <summary>Default host model resolver with inspectable advisory-hint outcomes.</summary>
public sealed class ModelResolver : IModelResolver
{
    private readonly ConfiguredModelCatalog _catalog;
    private readonly IModelPreferenceSnapshotProvider _hints;
    private readonly IModelSelectionPolicy _selectionPolicy;

    /// <summary>Initializes a new instance of the <see cref="ModelResolver"/> class.</summary>
    public ModelResolver(
        ConfiguredModelCatalog catalog,
        IModelPreferenceSnapshotProvider hints)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(hints);
        _catalog = catalog;
        _hints = hints;
        _selectionPolicy = new DefaultModelSelectionPolicy(catalog);
    }

    /// <inheritdoc />
    public int MaximumInputTokenBudget => _catalog.Profiles.Max(
        profile => checked(profile.ContextWindow - profile.EffectiveRequestOutputTokenReserve));

    /// <inheritdoc />
    public ModelResolution Resolve(
        WorkloadClass workloadClass,
        ModelCapabilitySet requiredCapabilities,
        ModelSelectionConstraints constraints,
        ModelProfileId? defaultModelProfileId = null)
    {
        // Validate selection inputs and create the shared policy request.
        ArgumentNullException.ThrowIfNull(requiredCapabilities);
        ArgumentNullException.ThrowIfNull(constraints);
        var request = new ModelSelectionRequest
        {
            WorkloadClass = workloadClass,
            RequiredCapabilities = requiredCapabilities,
            Constraints = constraints,
            PreferredProfileId = defaultModelProfileId,
        };
        var ignored = new List<ModelHintResolution>();
        var eligible = new List<ModelPreferenceHint>();

        // Admit advisory hints only when no default is pinned and the requested profile is compatible.
        foreach (var hint in _hints.Snapshot(workloadClass))
        {
            // A pinned default takes precedence over advisory hints.
            if (defaultModelProfileId is not null)
            {
                ignored.Add(new ModelHintResolution(
                    hint.Source,
                    hint.PreferredProfileId,
                    "Ignored because the user or session pinned a default model."));
                continue;
            }

            // Resolve the hinted profile and record missing catalog entries.
            ModelProfile profile;

            // Keep unknown hints out of the eligible set.
            try
            {
                profile = _catalog.Get(hint.PreferredProfileId);
            }
            catch (KeyNotFoundException)
            {
                ignored.Add(new ModelHintResolution(
                    hint.Source,
                    hint.PreferredProfileId,
                    "Ignored because the profile is not in the configured catalog."));
                continue;
            }

            // Check the hinted profile against the request requirements.
            var negotiation = ModelCapabilityNegotiator.Negotiate(profile, request);

            // Record incompatible hints without selecting them.
            if (!negotiation.IsCompatible)
            {
                ignored.Add(new ModelHintResolution(
                    hint.Source,
                    hint.PreferredProfileId,
                    "Ignored because " + string.Join("; ", negotiation.RejectionReasons) + "."));
                continue;
            }

            eligible.Add(hint);
        }

        // Resolve through the shared policy, then explain which eligible hints won or lost precedence.
        var selection = _selectionPolicy.Resolve(request, eligible);
        ModelHintResolution[] applied = [.. eligible
            .Where(hint => hint.PreferredProfileId == selection.ProfileId)
            .Take(1)
            .Select(hint =>
            {
                var reason = string.IsNullOrWhiteSpace(hint.Rationale)
                    ? "Applied as a compatible advisory preference."
                    : hint.Rationale;
                return new ModelHintResolution(hint.Source, hint.PreferredProfileId, reason);
            })];
        ignored.AddRange(eligible
            .Where(hint => hint.PreferredProfileId != selection.ProfileId)
            .Select(hint => new ModelHintResolution(
                hint.Source,
                hint.PreferredProfileId,
                "Ignored because a higher-precedence compatible choice won.")));

        // Project the selected profile into host-owned resolution facts.
        var selectedProfile = _catalog.Get(selection.ProfileId);
        return new ModelResolution(
            selection.ProfileId,
            selectedProfile.ContextWindow,
            selectedProfile.MaximumOutputTokens,
            applied,
            ignored,
            selection.Rationale,
            selectedProfile.EffectiveRequestOutputTokenReserve)
        {
            ModelId = selectedProfile.ModelId,
            DefaultReasoningLevel = selectedProfile.DefaultReasoningLevel,
            SupportsReasoningOff = selectedProfile.SupportsReasoningLevel(ReasoningLevel.None),
            Cost = selectedProfile.Cost,
            EnforcesRequestOutputTokenLimit = selectedProfile.EnforcesRequestOutputTokenLimit,
        };
    }
}
