namespace Threadsmith.Interaction.Coordination;

/// <summary>Captures a steering wakeup before the coordinator consumes completed pause state.</summary>
/// <param name="PendingTask">The next wakeup, retained even if it completes before wait registration.</param>
internal readonly record struct SteeringPauseWaitSnapshot(Task? PendingTask)
{
    /// <summary>Observes readiness before rendering so a completed phase cannot cause a busy loop.</summary>
    internal static SteeringPauseWaitSnapshot Capture(Task? pauseReady, Task? pauseRendered)
    {
        if (pauseReady is { IsCompleted: false })
        {
            return new(pauseReady);
        }

        return new(pauseRendered is { IsCompleted: false } ? pauseRendered : null);
    }
}
