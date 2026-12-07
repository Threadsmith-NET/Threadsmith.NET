namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using Xunit;

/// <summary>Observes a test barrier and the operation that must reach it.</summary>
internal static class DelegationTestProgress
{
    /// <summary>Surfaces an early terminal result instead of waiting for an unreachable signal.</summary>
    internal static async Task WaitAsync(Task signal, Task operation, CancellationToken cancellationToken)
    {
#pragma warning disable VSTHRD003 // The caller owns both tasks and awaits the same operation after releasing its barrier.
        var completed = await Task.WhenAny(signal, operation).WaitAsync(cancellationToken);
        await completed;
#pragma warning restore VSTHRD003
        Assert.True(signal.IsCompletedSuccessfully, "Delegation ended before reaching the expected test barrier.");
    }
}
