namespace Threadsmith.Interaction.Coordination;

using System.Globalization;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;

/// <content>Coordinates package management using one retained dialog and command-owned policy.</content>
public sealed partial class InteractionCoordinator
{
    private async Task HandleAgentPackageCommandAsync(
        InteractionController controller,
        string verb,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        if (arguments.Length != (verb == "manage" ? 1 : 2))
        {
            await _surface.WriteAsync("Usage: /agents manage | /agents {verify|enable|disable} <agentId>\n", PresentationTextRole.Warning, cancellationToken);
            return;
        }

        // Preserve case-sensitive package selectors, including selectors named after management verbs.
        try
        {
            if (verb == "manage")
            {
                await ManageAgentsAsync(controller, cancellationToken);
                return;
            }

            var agentId = new AgentId(arguments[1]);
            var candidate = verb == "verify"
                ? await controller.VerifyAgentAsync(agentId, null, cancellationToken)
                : await controller.SetAgentEnabledAsync(agentId, verb == "enable", null, cancellationToken);
            await _surface.WriteAsync($"{candidate.AgentId.Value}: [{candidate.Verification}] {(candidate.Enabled ? "enabled" : "disabled")}. {candidate.Reason}\n", PresentationTextRole.Status, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            await _surface.WriteAsync(exception.Message + Environment.NewLine, PresentationTextRole.Warning, cancellationToken);
        }
    }

    private async Task ManageAgentsAsync(InteractionController controller, CancellationToken cancellationToken)
    {
        var catalog = await controller.ListAgentsAsync(cancellationToken: cancellationToken);
        if (catalog.Count == 0)
        {
            await _surface.WriteAsync("No agents are available. Add an agent package and reopen Agents.\n", PresentationTextRole.Status, cancellationToken);
            return;
        }

        await ManagePackagesAsync(
            "Agents",
            catalog.OrderBy(candidate => candidate.Provenance.Scope == SkillScope.Maintained ? -1 : (int)candidate.Provenance.Scope)
                .ThenBy(candidate => candidate.AgentId.Value, StringComparer.Ordinal),
            AgentToggleOption,
            FindCurrentAsync,
            (candidate, enabled, token) => enabled is { } desired
                ? controller.SetAgentEnabledAsync(candidate.AgentId, desired, candidate, token)
                : controller.VerifyAgentAsync(candidate.AgentId, candidate, token),
            cancellationToken);

        async Task<AgentCatalogCandidate?> FindCurrentAsync(AgentCatalogCandidate expected, CancellationToken token)
        {
            var current = await controller.ListAgentsAsync(expected.AgentId, token);
            return current.SingleOrDefault(candidate => candidate.Identity == expected.Identity
                && candidate.AgentId == expected.AgentId && candidate.Provenance.Scope == expected.Provenance.Scope
                && candidate.Provenance.Source == expected.Provenance.Source && candidate.Provenance.PackageRoot == expected.Provenance.PackageRoot);
        }
    }

    private async Task ManagePackagesAsync<T>(
        string title,
        IEnumerable<T> catalog,
        Func<string, T, InteractionToggleOption> option,
        Func<T, CancellationToken, Task<T?>> findCurrentAsync,
        Func<T, bool?, CancellationToken, Task<T>> executeAsync,
        CancellationToken cancellationToken)
        where T : class
    {
        var candidates = catalog.Select((candidate, index) => (Id: index.ToString(CultureInfo.InvariantCulture), Candidate: candidate))
            .ToDictionary(item => item.Id, item => item.Candidate, StringComparer.Ordinal);
        var request = new InteractionToggleRequest($"{title} - checked means enabled", candidates.Select(item => option(item.Key, item.Value)).ToArray())
        {
            AllowGroupActions = true,
        };
        if (_surface.Surface is IInteractionActionToggleSurface actions)
        {
            await actions.SelectActionTogglesAsync(
                request,
                (id, enabled, token) => ApplyAsync(id, enabled, token),
                (id, action, token) => action == "verify"
                    ? ApplyAsync(id, null, token)
                    : Task.FromResult(new InteractionToggleResult(option(id, candidates[id]).Enabled, "Unknown package action.")),
                cancellationToken);
            return;
        }

        // Use the same sequential fallback for frontends without retained action toggles.
        while (!cancellationToken.IsCancellationRequested)
        {
            var entries = candidates.Select(item => option(item.Key, item.Value)).ToArray();
            var selected = await _surface.SelectAsync($"{title} - choose a package:", [.. entries.Select(item => $"{item.Group}: {item.Label}"), "Back"], cancellationToken);
            if (selected < 0 || selected >= entries.Length)
            {
                return;
            }

            var entry = entries[selected];
            if (entry.Locked)
            {
                await _surface.WriteAsync(entry.Reason + Environment.NewLine, PresentationTextRole.Status, cancellationToken);
                continue;
            }

            var action = await _surface.SelectAsync(entry.Label, ["Verify", entry.Enabled ? "Disable" : "Enable", "Back"], cancellationToken);
            if (action is 0 or 1)
            {
                var result = await ApplyAsync(entry.Id, action == 0 ? null : !entry.Enabled, cancellationToken);
                await _surface.WriteAsync(result.Reason + Environment.NewLine, PresentationTextRole.Status, cancellationToken);
            }
        }

        async Task<InteractionToggleResult> ApplyAsync(string id, bool? enabled, CancellationToken token)
        {
            var expected = candidates[id];
            var current = expected;
            string? failure = null;
            try
            {
                current = await findCurrentAsync(expected, token);
                if (current is null)
                {
                    return Changed(option(id, expected));
                }

                current = await executeAsync(current, enabled, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                failure = "Package action cancelled; showing current state.";
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure = "Package action failed; showing current state. See package details.";
            }

            // Reconcile using dialog lifetime, not a cancelled per-item operation token.
            if (failure is not null)
            {
                using var refresh = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                refresh.CancelAfter(TimeSpan.FromSeconds(5));
                current = await findCurrentAsync(expected, refresh.Token);
            }

            if (current is null)
            {
                return Changed(option(id, expected));
            }

            candidates[id] = current;
            var updated = option(id, current);
            return new InteractionToggleResult(updated.Enabled, failure ?? $"{updated.Label}. {updated.Reason}") { UpdatedOption = updated };
        }

        InteractionToggleResult Changed(InteractionToggleOption previous)
        {
            var reason = $"The package catalog changed; close and reopen {title}.";
            return new InteractionToggleResult(false, reason)
            {
                UpdatedOption = previous with { Label = previous.Label + " [catalog changed]", Enabled = false, Locked = true, Reason = reason, Actions = [] },
            };
        }
    }

    private static InteractionToggleOption AgentToggleOption(string id, AgentCatalogCandidate candidate)
    {
        var source = candidate.Provenance.Scope == SkillScope.Maintained ? "Application" : candidate.Provenance.Scope.ToString();
        return new InteractionToggleOption(
            id,
            $"{candidate.DisplayName} ({candidate.AgentId.Value}) [{candidate.Verification}] {(candidate.Enabled ? "enabled" : "disabled")}",
            source,
            candidate.Enabled,
            Locked: !candidate.Selectable,
            Reason: $"{candidate.Description}\n{candidate.Reason}\nSource: {candidate.Provenance.Source}\nPath: {candidate.Provenance.PackageRoot}\nVersion: {candidate.Identity?.Version}\nDigest: {candidate.Identity?.Digest.Value}")
        {
            GroupPath = [source],
            Actions = candidate.Selectable ? [new("verify", "Verify")] : [],
        };
    }
}
