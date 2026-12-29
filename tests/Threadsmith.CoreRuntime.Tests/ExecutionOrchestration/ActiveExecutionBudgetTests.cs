namespace Threadsmith.CoreRuntime.Tests.ExecutionOrchestration;

using Microsoft.Extensions.Time.Testing;
using Threadsmith.Core;
using Xunit;

/// <summary>Exercises execution deadline behavior using a controlled clock.</summary>
public sealed class ActiveExecutionBudgetTests
{
    /// <summary>Long allowances survive timer intervals and pause for human clarification without resetting.</summary>
    [Fact]
    public async Task LongAllowance_ExcludesClarificationTimeAndCancelsAtTheRemainingDeadline()
    {
        // Run across the first timer interval without reaching the actual deadline.
        var clock = new FakeTimeProvider();
        using var budget = new ActiveExecutionBudget(TimeSpan.FromDays(60), TestContext.Current.CancellationToken, clock);
        clock.Advance(TimeSpan.FromDays(50));
        Assert.False(budget.Token.IsCancellationRequested);

        // Wait longer than the remaining allowance while all active timers are paused.
        await UserInteractionScope.WaitAsync(
            _ =>
            {
                clock.Advance(TimeSpan.FromDays(90));
                Assert.False(budget.Token.IsCancellationRequested);
                return Task.FromResult(true);
            },
            budget.Token);

        // After resuming, only the ten days left in the original budget remain.
        clock.Advance(TimeSpan.FromDays(9));
        Assert.False(budget.Token.IsCancellationRequested);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.True(budget.Token.IsCancellationRequested);
    }

    /// <summary>Disabling the deadline does not disable caller cancellation.</summary>
    [Fact]
    public void UnlimitedAllowance_StillObservesCallerCancellation()
    {
        var clock = new FakeTimeProvider();
        using var caller = new CancellationTokenSource();
        using var budget = new ActiveExecutionBudget(Timeout.InfiniteTimeSpan, caller.Token, clock);

        clock.Advance(TimeSpan.FromDays(60));
        Assert.False(budget.Token.IsCancellationRequested);
        caller.Cancel();

        Assert.True(budget.Token.IsCancellationRequested);
    }
}
