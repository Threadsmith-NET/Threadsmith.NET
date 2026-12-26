namespace Threadsmith.Execution;

using Threadsmith.Context;
using Threadsmith.Models;

/// <summary>Separates optional summary economics from hard request admission and retention limits.</summary>
internal readonly record struct ActiveTurnPressure(
    int InputTokens,
    int TargetTokens,
    bool HasContextPressure,
    bool IsRequired,
    int MinimumSavingsTokens)
{
    /// <summary>Execution-budget pressure can require compaction even below the context trigger.</summary>
    public bool UnderPressure => HasContextPressure || IsRequired;

    /// <summary>Keep provider framing and replay in both estimates, discounting images only for optional pressure.</summary>
    public static ActiveTurnPressure AssessPrepared(
        ActiveTurnCompactionPolicy policy,
        int inputBudget,
        ModelWireEstimate estimate,
        IReadOnlyList<ModelMessage> messages,
        string? modelId,
        int? lastActivationTokens,
        bool retentionPressure,
        bool budgetPressure,
        ChildAgentCompactionOptions? child = null)
        => Assess(
            policy,
            inputBudget,
            estimate.WireInputTokens,
            ModelWireEstimator.EstimatePressureInputTokens(estimate.WireInputTokens, messages, modelId),
            lastActivationTokens,
            retentionPressure,
            budgetPressure,
            child);

    /// <summary>Rearm above the ordinary trigger only if the last replacement left little headroom.</summary>
    public static ActiveTurnPressure Assess(
        ActiveTurnCompactionPolicy policy,
        int inputBudget,
        int wireInputTokens,
        int pressureInputTokens,
        int? lastActivationTokens,
        bool retentionPressure,
        bool budgetPressure,
        ChildAgentCompactionOptions? child = null)
    {
        // Children can independently disable either trigger or supply an earlier absolute threshold.
        var percent = child?.TriggerPercent ?? policy.PressureTargetPercent;
        var target = percent > 0 ? Math.Max(1, (long)inputBudget * percent / 100) : int.MaxValue;

        // Apply the child token limit when it is set.
        if (child is { TriggerTokens: > 0 })
        {
            target = Math.Min(target, child.TriggerTokens);
        }

        // Apply hysteresis to proactive pressure only. Hard limits always take precedence.
        if (lastActivationTokens is { } previous && policy.RecompactionGrowthPercent > 0)
        {
            var growth = (((long)inputBudget * policy.RecompactionGrowthPercent) + 99) / 100;
            target = Math.Max(target, Math.Min(inputBudget, previous + growth));
        }

        // Allocation pressure must also be able to release many small exchanges.
        var forced = wireInputTokens > inputBudget || retentionPressure;
        var required = forced || budgetPressure;
        var minimum = required ? 1 : Math.Max(1, child?.MinimumSavingsTokens ?? policy.MinimumSavingsTokens);
        return new(pressureInputTokens, (int)target, forced || pressureInputTokens >= target, required, minimum);
    }

    /// <summary>Do not spend a model call on too little newly eligible activity.</summary>
    public bool CanSummarize(IReadOnlyList<ActiveTurnContinuationGroup> prefix, string? modelId)
    {
        // Allow required compaction without an optional savings threshold.
        if (IsRequired)
        {
            return true;
        }

        // Count only the new content, not repeated rewrites of the prior checkpoint.
        long available = 0;

        // Add the pressure estimate for each eligible group.
        foreach (var group in prefix)
        {
            available += ModelWireEstimator.EstimatePressureInputTokens(group.EstimatedTokens, group.Messages, modelId);

            // Stop when the available content meets the savings limit.
            if (available >= MinimumSavingsTokens)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Optional replacements must save both real wire capacity and estimated context pressure.</summary>
    public bool Accepts(int wireSavings, int afterPressureTokens)
        => wireSavings >= MinimumSavingsTokens && (IsRequired || InputTokens - afterPressureTokens >= MinimumSavingsTokens);
}
