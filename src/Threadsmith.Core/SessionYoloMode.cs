namespace Threadsmith.Core;

/// <summary>Owns a transient permission bypass that cannot change while a turn is active.</summary>
public sealed class SessionYoloMode
{
    private readonly Lock _gate = new();
    private bool _enabled;
    private int _activeTurns;

    /// <summary>Gets whether the current host session bypasses permission checks.</summary>
    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _enabled;
            }
        }
    }

    /// <summary>Changes the mode only when no turn holds a lease; never queues a change.</summary>
    public bool TrySetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_activeTurns != 0)
            {
                return false;
            }

            _enabled = enabled;
            return true;
        }
    }

    /// <summary>Toggles the mode only when idle, returning whether the request was accepted.</summary>
    public bool TryToggle()
    {
        lock (_gate)
        {
            if (_activeTurns != 0)
            {
                return false;
            }

            _enabled = !_enabled;
            return true;
        }
    }

    /// <summary>Freezes the current mode until the turn and its owned effects have finished.</summary>
    public IDisposable EnterTurn()
    {
        lock (_gate)
        {
            _activeTurns++;
            return new TurnLease(this);
        }
    }

    private sealed class TurnLease : IDisposable
    {
        private SessionYoloMode? _owner;

        internal TurnLease(SessionYoloMode owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null)
            {
                return;
            }

            lock (owner._gate)
            {
                owner._activeTurns--;
            }
        }
    }
}
