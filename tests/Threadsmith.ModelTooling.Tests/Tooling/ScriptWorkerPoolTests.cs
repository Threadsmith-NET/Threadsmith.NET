namespace Threadsmith.ModelTooling.Tests.Tooling;

using Threadsmith.Tools;
using Xunit;

/// <summary>Checks worker recovery, acquisition deadlines, and shutdown ownership without real processes.</summary>
public static class ScriptWorkerPoolTests
{
    /// <summary>A failed prewarm recovers independently of when its next caller arrives.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static async Task TimedOutPrewarmRecoversBeforeOrDuringAcquisition(bool rentBeforeRecovery)
    {
        // Arrange: the first creation expires; the next succeeds without any caller triggering recovery.
        var ct = TestContext.Current.CancellationToken;
        var clock = new ObservedTimeProvider();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<Worker>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new Worker();
        var attempts = 0;
        await using var pool = new ScriptWorkerPool<Worker>(
            new ScriptWorkerOptions(),
            async token =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt == 2)
                {
                    replacementCreated.SetResult();
                    return replacement;
                }

                firstStarted.TrySetResult();
                return await pending.Task.WaitAsync(token);
            },
            clock);

        // Act: observe the creation deadline and retry timer before advancing either one.
        pool.Start();
        await firstStarted.Task.WaitAsync(ct);
        clock.Advance(TimeSpan.FromMilliseconds(3000));
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(100), ct);
        var renting = rentBeforeRecovery ? pool.RentAsync(ct) : null;
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await replacementCreated.Task.WaitAsync(ct);
        renting ??= pool.RentAsync(ct);

        // Assert: neither an existing waiter nor a later caller receives the stale startup error.
        await using var rented = await renting.WaitAsync(ct);
        Assert.Same(replacement, rented);
        Assert.Equal(0, replacement.Disposals);
    }

    /// <summary>Repeated failures neither spin nor reset a waiting caller's deadline.</summary>
    [Fact]
    public static async Task PersistentFailureBacksOffAndAcquisitionKeepsItsOwnDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ObservedTimeProvider();
        var failure = new InvalidOperationException("Compiler preparation failed.");
        var attempts = 0;
        await using var pool = new ScriptWorkerPool<Worker>(
            new ScriptWorkerOptions(),
            _ =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromException<Worker>(failure);
            },
            clock);

        var renting = pool.RentAsync(ct);
        foreach (var delay in new[] { 100, 200, 400, 800, 1000 })
        {
            await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(delay), ct);
            Assert.False(renting.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(delay));
        }

        // The backoff stays capped while this caller's original three-second deadline still applies.
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(1000), ct);
        Assert.Equal(6, Volatile.Read(ref attempts));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => renting.WaitAsync(ct));
        Assert.Contains("No fresh scripting worker", error.Message, StringComparison.Ordinal);
        Assert.Same(failure, error.InnerException);
    }

    /// <summary>Disposal joins recovery and releases callers even while a retry is delayed.</summary>
    [Fact]
    public static async Task ShutdownCancelsBackoffAndWaitingRenters()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ObservedTimeProvider();
        var attempts = 0;
        await using var pool = new ScriptWorkerPool<Worker>(
            new ScriptWorkerOptions(),
            _ =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromException<Worker>(new InvalidOperationException("Compiler preparation failed."));
            },
            clock);
        pool.Start();
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(100), ct);
        var renting = pool.RentAsync(ct);

        await pool.DisposeAsync().AsTask().WaitAsync(ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renting.WaitAsync(ct));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    /// <summary>A worker finishing after shutdown is disposed rather than published.</summary>
    [Fact]
    public static async Task ShutdownDisposesWorkerReturnedByInFlightCreation()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ObservedTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = new TaskCompletionSource<Worker>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Worker();
        await using var pool = new ScriptWorkerPool<Worker>(
            new ScriptWorkerOptions(),
            _ =>
            {
                started.SetResult();
                return creation.Task.WaitAsync(ct); // Force successful completion after shutdown has taken ownership.
            },
            clock);
        pool.Start();
        await started.Task.WaitAsync(ct);

        var disposing = pool.DisposeAsync().AsTask();
        try
        {
            Assert.False(disposing.IsCompleted);
        }
        finally
        {
            creation.TrySetResult(worker);
            await disposing.WaitAsync(ct);
        }

        Assert.Equal(1, worker.Disposals);
    }

    private sealed class Worker : IAsyncDisposable
    {
        internal int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }
}
