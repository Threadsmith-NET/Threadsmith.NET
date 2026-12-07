namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Interaction.Coordination;
using Xunit;

/// <summary>Exercises steering wakeups that complete between observation and wait registration.</summary>
public static class SteeringPauseWaitTests
{
    /// <summary>A late readiness completion stays in the captured wait set.</summary>
    [Fact]
    public static async Task ReadinessCompletingBeforeWaitRegistrationStillWakesTheLoop()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unrelated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = SteeringPauseWaitSnapshot.Capture(ready.Task, rendered.Task).PendingTask;
        Assert.Same(ready.Task, pending);
        ready.SetResult();

        Assert.Same(ready.Task, await Task.WhenAny(unrelated.Task, pending!).WaitAsync(TestContext.Current.CancellationToken));
        Assert.Same(rendered.Task, SteeringPauseWaitSnapshot.Capture(ready.Task, rendered.Task).PendingTask);
    }

    /// <summary>A late rendering completion stays in the captured wait set.</summary>
    [Fact]
    public static async Task RenderingCompletingBeforeWaitRegistrationStillWakesTheLoop()
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unrelated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = SteeringPauseWaitSnapshot.Capture(Task.CompletedTask, rendered.Task).PendingTask;
        Assert.Same(rendered.Task, pending);
        rendered.SetResult();

        Assert.Same(rendered.Task, await Task.WhenAny(unrelated.Task, pending!).WaitAsync(TestContext.Current.CancellationToken));
        Assert.Null(SteeringPauseWaitSnapshot.Capture(Task.CompletedTask, rendered.Task).PendingTask);
    }

    /// <summary>Rendering first still waits for readiness instead of spinning.</summary>
    [Fact]
    public static void RenderingFirstDoesNotSpinOnTheCompletedRenderingTask()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.Same(ready.Task, SteeringPauseWaitSnapshot.Capture(ready.Task, Task.CompletedTask).PendingTask);
        ready.SetResult();
        Assert.Null(SteeringPauseWaitSnapshot.Capture(ready.Task, Task.CompletedTask).PendingTask);
        Assert.Null(SteeringPauseWaitSnapshot.Capture(null, null).PendingTask);
    }
}
