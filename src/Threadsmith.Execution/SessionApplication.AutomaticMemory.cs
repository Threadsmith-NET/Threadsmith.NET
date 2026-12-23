namespace Threadsmith.Execution;

using Microsoft.Extensions.Logging;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <content>Root-turn extraction admission and presentation freshness.</content>
public sealed partial class SessionApplication
{
    private readonly AutomaticMemoryWorker? _automaticMemoryWorker;
    private readonly AutomaticMemoryTurnTracker _automaticMemoryTurns = new();

    /// <summary>Checks freshness at presentation time. The frontend must also check its active repository and session.</summary>
    public bool IsAutomaticMemoryNotificationCurrent(AutomaticTurnSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (!_automaticMemoryTurns.IsCurrent(summary))
        {
            return false;
        }

        // A repository switch can retire its options snapshot while the UI is checking freshness.
        try
        {
            var options = _repositoryMemoryOptions?.Capture(summary.RepositoryIdentity).AutomaticMemory;
            return options is { Enabled: true, DisplayWhenIdle: true } && _automaticMemoryTurns.IsCurrent(summary);
        }
        catch (Exception exception)
        {
            _logger.LogDebug("Automatic memory notice was discarded: {FailureType}", exception.GetType().Name);
            return false;
        }
    }

    /// <summary>Discards outstanding notices when the frontend changes repository or session.</summary>
    public void InvalidateAutomaticMemoryNotifications()
    {
        _automaticMemoryTurns.Invalidate();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopRunsAsync(CancellationToken.None);
    }

    private void CaptureAutomaticMemoryRepository(RunRegistration registration, ToolInvocationContext? context)
    {
        if (_automaticMemoryWorker is null || context is null)
        {
            return;
        }

        // Never extract a mixed-repository turn or let an optional configuration read fail foreground work.
        try
        {
            var input = registration.AutomaticMemory;
            var repository = RepositoryIdentity.Create(context.RepositoryPath);
            if (input.RepositoryIdentity is null)
            {
                input.RepositoryIdentity = repository;
                input.Options = _repositoryMemoryOptions?.Capture(repository).AutomaticMemory;
            }
            else if (input.RepositoryIdentity != repository)
            {
                input.Rejected = true;
            }
        }
        catch (Exception exception)
        {
            registration.AutomaticMemory.Rejected = true;
            _logger.LogWarning("Automatic memory input capture failed: {FailureType}", exception.GetType().Name);
        }
    }

    private void CaptureAutomaticMemoryModel(RunRegistration registration, ModelStreamRequest request, ModelResolution? resolution)
    {
        if (_automaticMemoryWorker is null)
        {
            return;
        }

        // Capture the trusted dedicated profile, or the exact ordinary-profile compaction fallback.
        var input = registration.AutomaticMemory;
        input.ContainsSensitiveData |= request.ContainsSensitiveData || request.SelectionConstraints.ContainsSensitiveData;
        var previousMaximum = input.Constraints.MaximumCombinedCostPerMillionTokens;
        var currentMaximum = request.SelectionConstraints.MaximumCombinedCostPerMillionTokens;
        var maximum = previousMaximum is { } previous && currentMaximum is { } current
            ? Math.Min(previous, current)
            : previousMaximum ?? currentMaximum;
        input.Constraints = request.SelectionConstraints with
        {
            ContainsSensitiveData = input.ContainsSensitiveData,
            MaximumCombinedCostPerMillionTokens = maximum,
        };
        input.Profile = _activeTurnCompactionProfile;
        if (input.Profile is null && resolution is not null)
        {
            input.Profile = new ActiveTurnCompactionCandidateProfile
            {
                ProfileId = resolution.ProfileId,
                ContextWindowTokens = resolution.ContextWindow,
                OutputReserveTokens = resolution.EffectiveRequestOutputTokenReserve,
                MaximumOutputTokens = resolution.MaximumOutputTokens,
                EnforcesRequestOutputTokenLimit = resolution.EnforcesRequestOutputTokenLimit,
                ReasoningLevel = ReasoningLevel.None,
                SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
                Cost = resolution.Cost ?? new ModelCostMetadata { PricesAvailable = false },
                ProviderInstructions = request.ProviderInstructions,
            };
        }
    }

    private void CompleteAutomaticMemoryTurn(RunId runId, RunRegistration registration)
    {
        var input = registration.AutomaticMemory;
        _automaticMemoryTurns.Complete(registration.SessionId, runId, input.RepositoryIdentity);

        // This method runs once after successful root cleanup; child completion never calls it.
        if (_automaticMemoryWorker is null || input.Rejected
            || input.RepositoryIdentity is not { } repository || input.Options is not { Enabled: true } options
            || input.Profile is not { } profile || string.IsNullOrWhiteSpace(input.FinalResponse))
        {
            return;
        }

        _automaticMemoryWorker.TryEnqueue(new AutomaticMemoryTurnSnapshot
        {
            RepositoryIdentity = repository,
            SessionId = registration.SessionId,
            RunId = runId,
            CompletedUtc = input.CompletedUtc,
            UserRequest = input.OriginalRequest,
            Clarifications = input.Clarifications.ToArray(),
            FinalResponse = input.FinalResponse,
            Concepts = registration.MemoryConcepts.Take(MemoryConcepts.MaximumPerInput).ToArray(),
            Options = options,
            Profile = profile,
            SelectionConstraints = input.Constraints,
            ContainsSensitiveData = input.ContainsSensitiveData,
        });
    }

    private sealed class AutomaticMemoryInputState
    {
        public string OriginalRequest { get; set; } = string.Empty;

        public string FinalResponse { get; set; } = string.Empty;

        public DateTimeOffset CompletedUtc { get; set; }

        public string? RepositoryIdentity { get; set; }

        public AutomaticMemoryOptions? Options { get; set; }

        public ActiveTurnCompactionCandidateProfile? Profile { get; set; }

        public ModelSelectionConstraints Constraints { get; set; } = new();

        public bool ContainsSensitiveData { get; set; }

        public bool Rejected { get; set; }

        public List<string> Clarifications { get; } = [];
    }
}
