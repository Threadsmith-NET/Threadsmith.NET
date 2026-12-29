namespace Threadsmith.Core;

/// <summary>Shared policy for opt-in execution wall-time budgets, where zero means unlimited.</summary>
public static class ExecutionWallTime
{
    private static readonly TimeSpan _maximumTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1d);
    private static readonly TimeSpan _minimumTimerDelay = TimeSpan.FromMilliseconds(1);

    /// <summary>Returns the shorter enabled duration, or zero when neither budget is enabled.</summary>
    public static TimeSpan Shortest(TimeSpan first, TimeSpan second)
    {
        if (first == TimeSpan.Zero)
        {
            return second;
        }

        return second == TimeSpan.Zero || first < second ? first : second;
    }

    /// <summary>Bounds a positive remaining duration to one runtime timer interval.</summary>
    public static TimeSpan GetTimerDelay(TimeSpan remaining)
    {
        return TimeSpan.FromTicks(Math.Clamp(remaining.Ticks, _minimumTimerDelay.Ticks, _maximumTimerDelay.Ticks));
    }
}
