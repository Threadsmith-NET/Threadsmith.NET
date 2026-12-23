namespace Threadsmith.Execution;

using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Applies the shared managed policy and audit boundary to one prepared model request.</summary>
internal sealed record ModelRequestHookBoundary(
    SessionId SessionId,
    RunId RunId,
    string? RepositoryIdentity,
    Guid OperationId,
    int Generation,
    string Stage,
    WorkloadClass WorkloadClass,
    bool ContainsSensitiveData,
    int ToolCount)
{
    /// <summary>Checks managed policy before provider I/O.</summary>
    public async Task BeforeAsync(IHookCoordinator? hooks, CancellationToken cancellationToken)
    {
        // No coordinator means that this host has no managed hooks.
        if (hooks is null)
        {
            return;
        }

        // Disclose metadata only. The coordinator owns handler policy and audit storage.
        var decision = await hooks.InvokeAsync(
            HookPoint.BeforeModelRequest,
            SessionId,
            RunId,
            RepositoryIdentity,
            OperationId,
            Generation,
            new Dictionary<string, string>
            {
                ["stage"] = Stage,
                ["workload"] = WorkloadClass.ToString(),
                ["containsSensitiveData"] = ContainsSensitiveData.ToString(),
                ["toolCount"] = ToolCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            cancellationToken: cancellationToken);
        if (decision.Decision == HookDecisionKind.Block)
        {
            throw new UnauthorizedAccessException("A trusted managed lifecycle policy blocked the model request.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (decision.Decision == HookDecisionKind.Cancelled)
        {
            throw new OperationCanceledException("The managed model request boundary was cancelled.", cancellationToken);
        }
    }

    /// <summary>Records the terminal result independently of foreground status and cancellation.</summary>
    public async Task AfterAsync(IHookCoordinator? hooks, bool modelSucceeded, bool usageReported)
    {
        // No coordinator means that this host has no managed hooks.
        if (hooks is null)
        {
            return;
        }

        // Keep the same captured identity for success, denial, failure, and cancellation.
        _ = await hooks.InvokeAsync(
            HookPoint.AfterModelRequest,
            SessionId,
            RunId,
            RepositoryIdentity,
            OperationId,
            Generation,
            new Dictionary<string, string>
            {
                ["stage"] = Stage,
                ["succeeded"] = modelSucceeded.ToString(),
                ["usageReported"] = usageReported.ToString(),
            },
            cancellationToken: CancellationToken.None);
    }
}
