namespace Threadsmith.Execution;

using Threadsmith.Core;

/// <summary>Prevents completed background work from reviving a notice after a newer turn starts.</summary>
internal sealed class AutomaticMemoryTurnTracker
{
    private readonly Lock _gate = new();
    private TurnState? _latest;

    /// <summary>Invalidates every earlier notice at root-turn admission.</summary>
    public void Begin(SessionId session, RunId run)
    {
        lock (_gate)
        {
            _latest = new TurnState(session, run, null, false);
        }
    }

    /// <summary>Marks only the latest admitted root turn as complete.</summary>
    public void Complete(SessionId session, RunId run, string? repository)
    {
        lock (_gate)
        {
            if (_latest is { } latest && latest.Session == session && latest.Run == run)
            {
                _latest = latest with { Repository = repository, Completed = true };
            }
        }
    }

    /// <summary>Checks all original identities without consulting mutable execution registrations.</summary>
    public bool IsCurrent(AutomaticTurnSummary summary)
    {
        lock (_gate)
        {
            return _latest is { Completed: true } latest
                && latest.Session.Value.ToString("D") == summary.SessionId
                && latest.Run.Value.ToString("D") == summary.TurnId
                && latest.Repository == summary.RepositoryIdentity;
        }
    }

    /// <summary>Discards notices on a repository or session switch.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _latest = null;
        }
    }

    private sealed record TurnState(SessionId Session, RunId Run, string? Repository, bool Completed);
}
