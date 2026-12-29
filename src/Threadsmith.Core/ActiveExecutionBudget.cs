namespace Threadsmith.Core;

/// <summary>Bounds automated execution without charging time spent waiting for a person.</summary>
public sealed class ActiveExecutionBudget : IDisposable
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _cancellation;
    private readonly ITimer? _timer;
    private readonly UserInteractionScope? _interaction;
    private TimeSpan _remaining;
    private long _started;
    private int _pauseCount;
    private bool _expiring;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="ActiveExecutionBudget"/> class.</summary>
    public ActiveExecutionBudget(TimeSpan allowance, CancellationToken cancellationToken, TimeProvider? timeProvider = null)
    {
        if (allowance != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(allowance, TimeSpan.Zero);
        }

        // Untimed work only inherits caller cancellation; it owns no timer or pause scope.
        _clock = timeProvider ?? TimeProvider.System;
        _remaining = allowance;
        _started = _clock.GetTimestamp();
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (allowance != Timeout.InfiniteTimeSpan)
        {
            _timer = _clock.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _interaction = new UserInteractionScope(Pause, ResumeAsync);
            Schedule(allowance);
        }
    }

    /// <summary>Cancellation from the caller or exhausted active allowance.</summary>
    public CancellationToken Token => _cancellation.Token;

    /// <summary>Remaining automated allowance, without resetting the original budget.</summary>
    public TimeSpan Remaining
    {
        get
        {
            lock (_gate)
            {
                return GetRemaining(_remaining);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _interaction?.Dispose();
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            if (!_expiring)
            {
                _cancellation.Dispose();
            }
        }
    }

    private TimeSpan GetRemaining(TimeSpan allowance) => _pauseCount != 0 || allowance == Timeout.InfiniteTimeSpan
        ? allowance
        : TimeSpan.FromTicks(Math.Max(0, (allowance - _clock.GetElapsedTime(_started)).Ticks));

    private void Pause()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_pauseCount == 0)
            {
                _remaining = GetRemaining(_remaining);
                _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            _pauseCount++;
        }
    }

    private Task ResumeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_disposed && --_pauseCount == 0)
            {
                _started = _clock.GetTimestamp();
                Schedule(_remaining);
            }
        }

        return Task.CompletedTask;
    }

    private void Schedule(TimeSpan remaining) => _timer?.Change(
        remaining == TimeSpan.Zero ? TimeSpan.Zero : ExecutionWallTime.GetTimerDelay(remaining),
        Timeout.InfiniteTimeSpan);

    private void OnTimer()
    {
        // Recheck state: a callback can represent an earlier slice or race with a pause.
        lock (_gate)
        {
            if (_disposed || _pauseCount != 0 || _cancellation.IsCancellationRequested || _expiring)
            {
                return;
            }

            var remaining = GetRemaining(_remaining);
            if (remaining > TimeSpan.Zero)
            {
                Schedule(remaining);
                return;
            }

            _expiring = true;
        }

        // Notify consumers outside the lock; disposal must not race with cancellation.
        try
        {
            _cancellation.Cancel();
        }
        finally
        {
            lock (_gate)
            {
                _expiring = false;
                if (_disposed)
                {
                    _cancellation.Dispose();
                }
            }
        }
    }
}
