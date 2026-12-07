namespace Threadsmith.CoreRuntime.Tests.Planning;

using Threadsmith.Core;
using Threadsmith.Execution;
using Xunit;

/// <summary>Tests committed domain event delivery boundaries.</summary>
public sealed class DomainEventStreamTests
{
    /// <summary>Subscribers see activated state, including when caller cancellation follows the commit claim.</summary>
    [Fact]
    public static async Task AsyncActivationFinishesBeforeDeliveryDespiteCallerCancellation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activated = false;
        var deliveries = 0;
        await using var subscription = events.Subscribe((_, _) =>
        {
            Assert.True(activated);
            Interlocked.Increment(ref deliveries);
            return Task.CompletedTask;
        });
        var item = new RunCompleted(SessionId.New(), clock.GetUtcNow(), RunId.New(), true);

        // Act: the callback models an accepted producer claim followed by archive activation.
        var publication = events.PublishCommittedBatchAsync(
            [item],
            async token =>
            {
                token.ThrowIfCancellationRequested();
                claimed.TrySetResult();
                await release.Task.WaitAsync(ct);
                activated = true;
                return true;
            },
            caller.Token);
        try
        {
            Assert.Same(claimed.Task, await Task.WhenAny(claimed.Task, publication).WaitAsync(ct));
            Assert.Equal(0, Volatile.Read(ref deliveries));
            await caller.CancelAsync();
        }
        finally
        {
            release.TrySetResult();
            await publication.WaitAsync(ct);
        }

        // Assert
        Assert.Equal(1, Volatile.Read(ref deliveries));
    }

    /// <summary>Rejection and activation failure both discard prepared deliveries without poisoning later batches.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task AsyncActivationFailureDoesNotExposePreparedEvents(bool throwOnActivation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var events = new DomainEventStream(timeProvider: clock);
        var deliveries = 0;
        await using var subscription = events.Subscribe((_, _) =>
        {
            Interlocked.Increment(ref deliveries);
            return Task.CompletedTask;
        });
        var item = new RunCompleted(SessionId.New(), clock.GetUtcNow(), RunId.New(), true);

        // Act
        var publication = events.PublishCommittedBatchAsync(
            [item, item],
            async token =>
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (throwOnActivation)
                {
                    throw new InvalidOperationException("Activation failed before commit.");
                }

                return false;
            },
            ct);
        if (throwOnActivation)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => publication.WaitAsync(ct));
        }
        else
        {
            await publication.WaitAsync(ct);
        }

        // Assert: completion includes the discarded deliveries, not just their enqueue acknowledgement.
        Assert.Equal(0, Volatile.Read(ref deliveries));
        await events.PublishCommittedBatchAsync([item], static () => true, ct);
        Assert.Equal(1, Volatile.Read(ref deliveries));
    }

    /// <summary>A blocked subscriber exceeds its delivery bound only when the clock advances.</summary>
    [Fact]
    public static async Task CommittedDeliveryExpiresAfterSubscriberEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        var bound = TimeSpan.FromSeconds(1);
        await using var events = new DomainEventStream(bound, clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = events.Subscribe(async (_, _) =>
        {
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(ct);
            }
            finally
            {
                left.TrySetResult();
            }
        });

        var committed = events.PublishCommittedBatchAsync([new RunCompleted(SessionId.New(), clock.GetUtcNow(), RunId.New(), true)], () => true, ct);
        try
        {
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, committed).WaitAsync(ct));

            // Expire delivery only after the subscriber has entered its blocked handler.
            clock.Advance(bound);
            var failure = await Assert.ThrowsAsync<CommittedDomainEventDeliveryException>(() => committed.WaitAsync(ct));
            Assert.IsType<TimeoutException>(failure.InnerException);
        }
        finally
        {
            release.TrySetResult();
            await left.Task.WaitAsync(ct);
        }
    }
}
