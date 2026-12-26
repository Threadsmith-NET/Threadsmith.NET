namespace Threadsmith.Models;

using Threadsmith.Core;

/// <summary>Identifies one provider request for idempotent session usage accounting.</summary>
/// <param name="RunId">Run that owns the request.</param>
/// <param name="Stage">Stable host-owned request stage.</param>
/// <param name="Round">Zero-based request round within the stage.</param>
/// <param name="InvocationId">Host-generated identity for this provider invocation.</param>
public sealed record ModelRequestUsageId(RunId RunId, string Stage, int Round, Guid InvocationId);

/// <summary>Immutable cumulative provider-token usage for one session.</summary>
/// <param name="InputTokens">Cumulative provider-reported input tokens.</param>
/// <param name="OutputTokens">Cumulative provider-reported output tokens.</param>
/// <param name="IsEstimate">Whether any contributing request usage was estimated.</param>
/// <param name="HasUnknownUsage">Whether at least one provider request completed without usage metadata.</param>
/// <param name="HasObservation">Whether at least one provider request completion was observed.</param>
/// <param name="CachedInputTokens">Cumulative provider-reported cache-read input tokens.</param>
/// <param name="CacheWriteTokens">Cumulative provider-reported cache-write input tokens.</param>
/// <param name="HasCacheObservation">Whether at least one request supplied cache counters.</param>
public sealed record SessionUsageSnapshot(
    long InputTokens,
    long OutputTokens,
    bool IsEstimate,
    bool HasUnknownUsage = false,
    bool HasObservation = true,
    long CachedInputTokens = 0,
    long CacheWriteTokens = 0,
    bool HasCacheObservation = false)
{
    /// <summary>Gets cumulative reasoning tokens only when every contributing request reports its breakdown.</summary>
    public long? ReasoningTokens { get; init; }

    /// <summary>Gets cumulative reported charges only when every contributing request reports its charge.</summary>
    public decimal? ReportedCost { get; init; }

    /// <summary>Gets the latest observed request for this agent, independent of cumulative counters.</summary>
    public ModelRequestUsageSnapshot? LatestRequest { get; init; }

    /// <summary>Gets the overflow-safe combined token count.</summary>
    public long TotalTokens => InputTokens > long.MaxValue - OutputTokens
        ? long.MaxValue
        : InputTokens + OutputTokens;
}

/// <summary>Aggregates provider-neutral usage once per host-owned request identity.</summary>
public sealed class SessionUsageProjection
{
    private readonly int _maximumContextSnapshots;
    private readonly Lock _gate = new();
    private readonly Dictionary<SessionId, HashSet<RunId>> _children = [];
    private readonly Dictionary<(SessionId Session, RunId Run), AgentRequestStatus> _requests = [];
    private readonly Dictionary<SessionId, AgentRequestStatus> _rootRequests = [];
    private readonly Dictionary<(SessionId Session, RunId? Child), ModelRequestUsageSnapshot> _latestUsage = [];
    private readonly Dictionary<SessionId, UsageAggregate> _sessionTotals = [];
    private readonly Dictionary<(SessionId Session, RunId? Owner), UsageAggregate> _ownerTotals = [];

    /// <summary>Initializes a new instance of the <see cref="SessionUsageProjection"/> class with bounded transient request detail.</summary>
    public SessionUsageProjection(int maximumContextSnapshots = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumContextSnapshots);
        _maximumContextSnapshots = maximumContextSnapshots;
    }

    /// <summary>Publishes final preparation and composes the existing transport-submission observer.</summary>
    public ModelStreamRequest ObservePreparedRequest(SessionId sessionId, ModelRequestUsageId identity, ModelStreamRequest request, long? contextWindow)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(request);

        // Auxiliary usage is charged separately and must not replace the MAIN context map.
        if (identity.Stage == "active-turn-compaction")
        {
            return request;
        }

        // Capture additive prepared-request detail without charging usage.
        var estimate = request.WireEstimate;
        var snapshot = estimate?.Components.Count is > 0
            && estimate.StablePrefixComponentCount >= 0
            && estimate.StablePrefixComponentCount <= estimate.Components.Count
            && estimate.Components.Sum(item => item.Tokens) == estimate.WireInputTokens
            ? new ContextUsageSnapshot
            {
                RunId = identity.RunId,
                InvocationId = identity.InvocationId,
                Stage = identity.Stage,
                Round = identity.Round,
                ModelProfileId = request.ResolvedProfileId,
                CapturedAt = DateTimeOffset.UtcNow,
                InputTokens = estimate.WireInputTokens,
                ContextWindow = contextWindow,
                OutputReserve = estimate.OutputReserveTokens,
                StablePrefixTokens = estimate.Components.Take(estimate.StablePrefixComponentCount).Sum(item => item.Tokens),
                StablePrefixComponentCount = estimate.StablePrefixComponentCount,
                EstimationBasis = estimate.EstimationBasis,
                Components = estimate.Components,
                Memories = request.MemorySubmission?.Items.ToArray() ?? [],
            }
            : null;

        // Publish preparation now and mark dispatch only when this invocation starts transport.
        ObserveRequest(sessionId, identity.RunId, new AgentRequestStatus(request.ResolvedProfileId, request.ReasoningLevel, estimate?.WireInputTokens, contextWindow, System.Diagnostics.Stopwatch.GetTimestamp()) { ContextUsage = snapshot });
        return request with
        {
            SubmissionObserver = () =>
            {
                request.SubmissionObserver?.Invoke();
                lock (_gate)
                {
                    var status = GetRequestStatus(sessionId, IsChild(sessionId, identity.RunId) ? identity.RunId : null);

                    // Mark dispatch only for the invocation that owns this context snapshot.
                    if (status?.ContextUsage is { } current && current.InvocationId == identity.InvocationId)
                    {
                        ObserveRequest(sessionId, identity.RunId, status with { ContextUsage = current with { DispatchStarted = true } });
                    }
                }
            },
        };
    }

    /// <summary>Registers explicit child ownership before requests, including child compaction.</summary>
    public void RegisterChild(SessionId sessionId, RunId runId)
    {
        lock (_gate)
        {
            // Allocate child ownership only for the current session.
            if (!_children.TryGetValue(sessionId, out var children))
            {
                children = [];
                _children.Add(sessionId, children);
            }

            // Rebuild root totals when a previously observed run becomes child-owned.
            if (children.Add(runId)
                && _ownerTotals.ContainsKey((sessionId, runId))
                && _usage.TryGetValue(sessionId, out var requests))
            {
                _ownerTotals[(sessionId, null)] = Rebuild(requests, id => !IsChild(sessionId, id.RunId));
            }
        }
    }

    /// <summary>Records the latest actually prepared request without charging usage.</summary>
    public void ObserveRequest(SessionId sessionId, RunId runId, AgentRequestStatus status)
    {
        lock (_gate)
        {
            // Keep child request detail separate from the root request map.
            if (IsChild(sessionId, runId))
            {
                _requests[(sessionId, runId)] = status;
            }

            // Replace root preparation detail and enforce bounded snapshot retention.
            else
            {
                var addsDetail = status.ContextUsage is not null && _rootRequests.GetValueOrDefault(sessionId)?.ContextUsage is null;
                _rootRequests[sessionId] = status;

                // Remove the oldest detailed snapshots when the retention cap is exceeded.
                if (addsDetail && _rootRequests.Count > _maximumContextSnapshots)
                {
                    var detailed = _rootRequests.Where(pair => pair.Value.ContextUsage is not null).ToArray();

                    // Drop detail without removing the latest request status.
                    foreach (var expired in detailed.OrderBy(pair => pair.Value.Timestamp).Take(detailed.Length - _maximumContextSnapshots))
                    {
                        _rootRequests[expired.Key] = expired.Value with { ContextUsage = null };
                    }
                }
            }
        }
    }

    /// <summary>Gets the latest request for a child or across explicitly root-owned requests.</summary>
    public AgentRequestStatus? GetRequestStatus(SessionId sessionId, RunId? childRunId = null)
    {
        lock (_gate)
        {
            // Join only the captured invocation, not the latest completion or cumulative totals.
            var status = childRunId is { } child ? _requests.GetValueOrDefault((sessionId, child)) : _rootRequests.GetValueOrDefault(sessionId);

            // Return preparation unchanged when exact invocation usage is unavailable.
            if (status?.ContextUsage is not { } context
                || !_usage.TryGetValue(sessionId, out var requests)
                || !requests.TryGetValue(new(context.RunId, context.Stage, context.Round, context.InvocationId), out var usage))
            {
                return status;
            }

            // Reuse the same immutable observation on repeated reads.
            if (context.HasUsageObservation && context.ObservedInputTokens == usage?.InputTokens
                && context.UsageIsEstimate == (usage?.IsEstimate ?? false))
            {
                return status;
            }

            // Replace, never mutate, so open viewers keep their original observation.
            var updated = status with
            {
                ContextUsage = context with
                {
                    ObservedInputTokens = usage?.InputTokens,
                    UsageIsEstimate = usage?.IsEstimate ?? false,
                    HasUsageObservation = true,
                },
            };

            // Store the replacement under the same child ownership.
            if (childRunId is { } run)
            {
                _requests[(sessionId, run)] = updated;
            }

            // Store root request detail separately from child runs.
            else
            {
                _rootRequests[sessionId] = updated;
            }

            return updated;
        }
    }

    /// <summary>Releases transient child request context while preserving authoritative accounting.</summary>
    public void RetireRequestStatus(SessionId sessionId, RunId runId)
    {
        lock (_gate)
        {
            _requests.Remove((sessionId, runId));
        }
    }

    /// <summary>Gets root-only or exact child usage from the same deduplicated request observations.</summary>
    public SessionUsageSnapshot GetOwnerSnapshot(SessionId sessionId, RunId? childRunId = null)
    {
        lock (_gate)
        {
            var result = _ownerTotals.GetValueOrDefault((sessionId, childRunId))?.Snapshot()
                ?? new SessionUsageSnapshot(0, 0, false, HasObservation: false);
            return result with { LatestRequest = _latestUsage.GetValueOrDefault((sessionId, childRunId)) };
        }
    }

    /// <summary>Gets whether historical totals have no reconstructable agent ownership.</summary>
    public bool HasRestoredUsage(SessionId sessionId)
    {
        lock (_gate)
        {
            return _restored.ContainsKey(sessionId);
        }
    }

    /// <summary>Checks explicit child ownership, including retired requests.</summary>
    public bool IsChildRun(SessionId sessionId, RunId runId)
    {
        lock (_gate)
        {
            return IsChild(sessionId, runId);
        }
    }

    private readonly Dictionary<SessionId, SessionDurableUsage> _restored = [];
    private readonly Dictionary<SessionId, Dictionary<ModelRequestUsageId, ModelUsage?>> _usage = [];

    /// <summary>Records or replaces the normalized usage for one provider request.</summary>
    /// <param name="sessionId">Session that owns the request.</param>
    /// <param name="requestId">Stable request identity used for deduplication.</param>
    /// <param name="usage">Latest normalized provider usage for the request.</param>
    public void Observe(SessionId sessionId, ModelRequestUsageId requestId, ModelUsage usage)
    {
        // Require an explicit session identity before recording usage.
        if (sessionId == default)
        {
            throw new ArgumentException("The session id cannot be default.", nameof(sessionId));
        }

        ArgumentNullException.ThrowIfNull(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId.Stage);
        ArgumentNullException.ThrowIfNull(usage);

        // Require a complete host-owned request identity.
        if (requestId.RunId == default || requestId.Round < 0 || requestId.InvocationId == Guid.Empty)
        {
            throw new ArgumentException("The usage request identity is invalid.", nameof(requestId));
        }

        // Reject negative usage and charge counters.
        if (usage.InputTokens < 0
            || usage.OutputTokens < 0
            || usage.ReportedCost is < 0
            || usage.ReasoningTokens is < 0
            || usage.Cache?.CacheReadTokens is < 0
            || usage.Cache?.CacheWriteTokens is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(usage), "Token usage cannot be negative.");
        }

        // Reasoning must remain a subset of reported output tokens.
        if (usage.ReasoningTokens > usage.OutputTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(usage), "Reasoning tokens must be included in output tokens.");
        }

        lock (_gate)
        {
            // Allocate the session request ledger on its first usage observation.
            if (!_usage.TryGetValue(sessionId, out var requests))
            {
                requests = [];
                _usage.Add(sessionId, requests);
            }

            // Replace or add usage through the shared aggregation path.
            RecordUsage(sessionId, requests, requestId, usage);
        }
    }

    /// <summary>Records a completed provider request that returned no normalized usage metadata.</summary>
    /// <param name="sessionId">Session that owns the request.</param>
    /// <param name="requestId">Stable request identity used for deduplication.</param>
    public void ObserveMissing(SessionId sessionId, ModelRequestUsageId requestId)
    {
        // Require an explicit session identity for missing-usage completion.
        if (sessionId == default)
        {
            throw new ArgumentException("The session id cannot be default.", nameof(sessionId));
        }

        ArgumentNullException.ThrowIfNull(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId.Stage);

        // Require the same request identity used for ordinary usage observations.
        if (requestId.RunId == default || requestId.Round < 0 || requestId.InvocationId == Guid.Empty)
        {
            throw new ArgumentException("The usage request identity is invalid.", nameof(requestId));
        }

        // Record missing usage under the shared session lock.
        lock (_gate)
        {
            // Allocate the session ledger even when the provider supplied no counters.
            if (!_usage.TryGetValue(sessionId, out var requests))
            {
                requests = [];
                _usage.Add(sessionId, requests);
            }

            // Record absence explicitly instead of inventing token counters.
            RecordUsage(sessionId, requests, requestId, null);
        }
    }

    /// <summary>Restores one durable subtotal without fabricating provider request identities.</summary>
    public void Restore(SessionId sessionId, SessionDurableUsage usage)
    {
        // Reject an absent session before replacing its restored subtotal.
        if (sessionId == default)
        {
            throw new ArgumentException("The session id cannot be default.", nameof(sessionId));
        }

        ArgumentNullException.ThrowIfNull(usage);
        lock (_gate)
        {
            _restored[sessionId] = usage;
            _usage.Remove(sessionId);
            _sessionTotals.Remove(sessionId);

            // Remove per-owner totals that cannot be recovered from the durable subtotal.
            foreach (var key in _ownerTotals.Keys.Where(key => key.Session == sessionId).ToArray())
            {
                _ownerTotals.Remove(key);
            }

            // Discard transient ownership and request detail that cannot be restored from the subtotal.
            _children.Remove(sessionId);
            _rootRequests.Remove(sessionId);

            // Remove latest invocation observations from the previous in-memory state.
            foreach (var key in _latestUsage.Keys.Where(key => key.Session == sessionId).ToArray())
            {
                _latestUsage.Remove(key);
            }

            // Remove transient child request detail for this session.
            foreach (var key in _requests.Keys.Where(key => key.Session == sessionId).ToArray())
            {
                _requests.Remove(key);
            }
        }
    }

    /// <summary>Gets a detached durable usage record including inherited clone history.</summary>
    public SessionDurableUsage GetDurableSnapshot(SessionId sessionId)
    {
        // Capture the session's current cumulative usage.
        var snapshot = GetSnapshot(sessionId);

        // Combine current totals with inherited durable usage under the projection lock.
        lock (_gate)
        {
            _restored.TryGetValue(sessionId, out var restored);
            return new SessionDurableUsage(
                snapshot.InputTokens,
                snapshot.OutputTokens,
                snapshot.IsEstimate,
                snapshot.HasUnknownUsage,
                snapshot.HasObservation,
                restored?.InheritedInputTokens ?? 0,
                restored?.InheritedOutputTokens ?? 0);
        }
    }

    /// <summary>Gets a detached cumulative snapshot for one session.</summary>
    /// <param name="sessionId">Session whose usage is requested.</param>
    /// <returns>Cumulative usage, including whether any provider completion has been observed.</returns>
    public SessionUsageSnapshot GetSnapshot(SessionId sessionId)
    {
        // Require a session before reading cumulative usage.
        if (sessionId == default)
        {
            throw new ArgumentException("The session id cannot be default.", nameof(sessionId));
        }

        lock (_gate)
        {
            return _sessionTotals.GetValueOrDefault(sessionId)?.Snapshot()
                ?? (_restored.TryGetValue(sessionId, out var restored)
                    ? new SessionUsageSnapshot(restored.InputTokens, restored.OutputTokens, restored.IsEstimate, restored.HasUnknownUsage, restored.HasObservation)
                    : new SessionUsageSnapshot(0, 0, false, HasObservation: false));
        }
    }

    private void RecordUsage(SessionId sessionId, Dictionary<ModelRequestUsageId, ModelUsage?> requests, ModelRequestUsageId requestId, ModelUsage? usage)
    {
        // Record the latest observation and resolve its explicit owner.
        var replacing = requests.TryGetValue(requestId, out var previous);
        requests[requestId] = usage;
        var owner = IsChild(sessionId, requestId.RunId) ? requestId.RunId : (RunId?)null;
        _latestUsage[(sessionId, owner)] = new(requestId, usage);

        // Keep duplicate observations idempotent without rebuilding totals.
        if (replacing && Equals(previous, usage))
        {
            return;
        }

        // Rebuild affected totals when an existing observation changes.
        if (replacing)
        {
            _restored.TryGetValue(sessionId, out var restored);
            _sessionTotals[sessionId] = Rebuild(requests, _ => true, restored);
            _ownerTotals[(sessionId, requestId.RunId)] = Rebuild(requests, id => id.RunId == requestId.RunId);

            // Rebuild root totals only for a root-owned observation.
            if (owner is null)
            {
                _ownerTotals[(sessionId, null)] = Rebuild(requests, id => !IsChild(sessionId, id.RunId));
            }

            return;
        }

        // Increment session, exact-run and root totals only for a new request identity.
        if (!_sessionTotals.TryGetValue(sessionId, out var session))
        {
            _restored.TryGetValue(sessionId, out var restored);
            session = new UsageAggregate(restored);
            _sessionTotals.Add(sessionId, session);
        }

        session.Add(usage);
        var exactKey = (sessionId, (RunId?)requestId.RunId);

        // Allocate exact-run totals on the first observation for that run.
        if (!_ownerTotals.TryGetValue(exactKey, out var exact))
        {
            exact = new UsageAggregate();
            _ownerTotals.Add(exactKey, exact);
        }

        exact.Add(usage);

        // Charge root totals only when this request is not child-owned.
        if (owner is null)
        {
            var rootKey = (sessionId, (RunId?)null);

            // Allocate the root aggregate before adding this observation.
            if (!_ownerTotals.TryGetValue(rootKey, out var root))
            {
                root = new UsageAggregate();
                _ownerTotals.Add(rootKey, root);
            }

            root.Add(usage);
        }
    }

    private static UsageAggregate Rebuild(Dictionary<ModelRequestUsageId, ModelUsage?> requests, Func<ModelRequestUsageId, bool> matches, SessionDurableUsage? restored = null)
    {
        var total = new UsageAggregate(restored);

        // Rebuild only observations selected by the requested ownership predicate.
        foreach (var pair in requests)
        {
            // Add only requests that belong to this aggregate.
            if (matches(pair.Key))
            {
                total.Add(pair.Value);
            }
        }

        return total;
    }

    private sealed class UsageAggregate
    {
        private readonly bool _restored;
        private long _input;
        private long _output;
        private long _cacheRead;
        private long _cacheWrite;
        private bool _estimate;
        private bool _unknown;
        private bool _observed;
        private bool _cacheObserved;
        private int _requestCount;
        private long? _reasoning;
        private decimal? _cost;

        public UsageAggregate(SessionDurableUsage? restored = null)
        {
            // Seed durable counters without claiming missing charge or reasoning details.
            _restored = restored is not null;
            _input = restored?.InputTokens ?? 0;
            _output = restored?.OutputTokens ?? 0;
            _estimate = restored?.IsEstimate ?? false;
            _unknown = restored?.HasUnknownUsage ?? false;
            _observed = restored?.HasObservation ?? false;
            _reasoning = _restored ? null : 0;
            _cost = _restored ? null : 0;
        }

        public void Add(ModelUsage? usage)
        {
            // Track completion and retain cost or reasoning only when all reports support them.
            _requestCount++;
            _observed = true;
            _cost = _cost is { } total && usage?.ReportedCost is { } charge && total <= decimal.MaxValue - charge ? total + charge : null;
            _reasoning = _reasoning is { } accumulated && usage?.ReasoningTokens is { } reasoning
                ? SaturatingAdd(accumulated, reasoning) : null;

            // Preserve unknown usage rather than adding fabricated counters.
            if (usage is null)
            {
                _unknown = true;
                return;
            }

            // Add available token counters without inventing usage for missing reports.
            _input = SaturatingAdd(_input, usage.InputTokens);
            _output = SaturatingAdd(_output, usage.OutputTokens);
            _estimate |= usage.IsEstimate;

            // Add cache counters only when the provider explicitly reported them.
            if (usage.Cache?.Availability == CacheUsageAvailability.Reported)
            {
                _cacheObserved = true;
                _cacheRead = SaturatingAdd(_cacheRead, usage.Cache.CacheReadTokens ?? 0);
                _cacheWrite = SaturatingAdd(_cacheWrite, usage.Cache.CacheWriteTokens ?? 0);
            }
        }

        public SessionUsageSnapshot Snapshot() => new(_input, _output, _estimate, _unknown, _observed, _cacheRead, _cacheWrite, _cacheObserved)
        {
            ReportedCost = _requestCount > 0 && !_restored ? _cost : null,
            ReasoningTokens = _requestCount > 0 && !_restored ? _reasoning : null,
        };
    }

    private bool IsChild(SessionId sessionId, RunId runId)
    {
        return _children.TryGetValue(sessionId, out var children) && children.Contains(runId);
    }

    private static long SaturatingAdd(long current, long value)
    {
        // Saturate cumulative counters instead of allowing numeric wraparound.
        return current > long.MaxValue - value ? long.MaxValue : current + value;
    }
}
