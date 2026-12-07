namespace Threadsmith.Interaction.Coordination;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Runs;

/// <summary>Manages skill verification and availability through existing shared command authority.</summary>
public sealed partial class InteractionCoordinator
{
    private async Task<T?> RunCancellableSkillOperationAsync<T>(
        Func<CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(execute);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var activeInput = _surface.BeginActiveRunInput(_timeProvider);
        var activeInputTask = activeInput?.ReadAsync(operation.Token);
        try
        {
            if (activeInput is not null && !_surface.Surface.Capabilities.SupportsRetainedRunHints)
            {
                await _surface.WriteAsync(
                    "ESC-ESC to cancel\n",
                    PresentationTextRole.Status,
                    operation.Token);
            }

            // Race operation completion against active-run cancellation input.
            var operationTask = execute(operation.Token);
            while (!operationTask.IsCompleted && activeInputTask is not null)
            {
                var completed = await Task.WhenAny(operationTask, activeInputTask);
                if (completed == operationTask)
                {
                    break;
                }

                var signal = await activeInputTask;
                if (signal == ActiveRunInputSignal.CancellationRequested)
                {
                    await operation.CancelAsync();
                    break;
                }

                activeInputTask = activeInput!.ReadAsync(operation.Token);
            }

            // Observe the operation after input arbitration and distinguish local cancellation.
            try
            {
                return await operationTask;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await _surface.WriteAsync(
                    "Skill command cancelled.\n",
                    PresentationTextRole.Status,
                    CancellationToken.None);
                return null;
            }
        }
        finally
        {
            await DisposeActiveRunInputAsync(activeInput, activeInputTask);
        }
    }

    private async Task ManageSkillsAsync(InteractionController controller, CancellationToken cancellationToken)
    {
        var catalog = await controller.ListSkillsAsync(new SkillCatalogQuery { MaximumResults = int.MaxValue }, cancellationToken);
        if (catalog.Count == 0)
        {
            await _surface.WriteAsync("No skills are available. Use /skills refresh to rediscover packages.\n", PresentationTextRole.Status, cancellationToken);
            return;
        }

        var candidates = catalog
            .OrderBy(SkillFormat, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Provenance.Scope == SkillScope.Maintained ? -1 : (int)candidate.Provenance.Scope)
            .ThenBy(candidate => candidate.Metadata.DisplayName, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Metadata.Version, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Provenance.Source, StringComparer.Ordinal);
        await ManagePackagesAsync(
            "Skills",
            candidates,
            SkillToggleOption,
            FindCurrentAsync,
            (candidate, enabled, token) => enabled is { } desired
                ? controller.SetSkillEnabledAsync(SkillActionSelector(candidate), desired, token)
                : controller.VerifySkillAsync(SkillActionSelector(candidate), token),
            cancellationToken);

        async Task<SkillCatalogCandidate?> FindCurrentAsync(SkillCatalogCandidate expected, CancellationToken token)
        {
            var matches = await controller.ListSkillsAsync(
                new SkillCatalogQuery { SkillId = expected.Metadata.SkillId, Scope = expected.Provenance.Scope, MaximumResults = int.MaxValue }, token);
            return matches.SingleOrDefault(candidate => candidate.Identity == expected.Identity
                && candidate.Provenance.Source == expected.Provenance.Source
                && candidate.Provenance.PackageRoot == expected.Provenance.PackageRoot);
        }
    }

    private static InteractionToggleOption SkillToggleOption(string id, SkillCatalogCandidate candidate)
    {
        var format = SkillFormat(candidate);
        var scope = candidate.Provenance.Scope.ToString();
        var name = candidate.Metadata.DisplayName == candidate.Metadata.SkillId.Value
            ? candidate.Metadata.DisplayName
            : $"{candidate.Metadata.DisplayName} ({candidate.Metadata.SkillId.Value})";
        return new InteractionToggleOption(
            id,
            $"{name}@{candidate.Metadata.Version} [{candidate.Verification}] {(candidate.Enabled ? "enabled" : "disabled")}",
            $"{format} / {scope}",
            candidate.Enabled,
            Reason: $"{candidate.Metadata.Description}\n{candidate.VerificationReason}\nSource: {candidate.Provenance.Source}\nSelector: {SkillActionSelector(candidate)}\nDigest: {candidate.Identity.Digest.Value}")
        {
            GroupPath = [format, scope],
            Actions = [new("verify", "Verify")],
        };
    }

    private static string SkillFormat(SkillCatalogCandidate candidate)
    {
        return candidate.Provenance.Source.StartsWith("claude:", StringComparison.Ordinal)
            && candidate.Metadata.SkillId.Value.StartsWith("claude.", StringComparison.Ordinal)
            ? "Claude"
            : "Native";
    }

    private static string SkillActionSelector(SkillCatalogCandidate candidate)
    {
        var selector = $"{candidate.Provenance.Scope}:{candidate.Metadata.SkillId.Value}@{candidate.Metadata.Version}";

        // Claude discovery has no exact digest until the first explicit activation/verification.
        return SkillFormat(candidate) == "Claude" && candidate.Identity.Digest.Value.All(character => character == '0')
            ? selector
            : $"{selector}+{candidate.Identity.Digest.Value}";
    }
}
