namespace Threadsmith.Context;

using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <summary>Thread-safe in-memory evidence store with boundary-applied invalidation.</summary>
public sealed partial class EvidenceStore : IEvidenceStore
{
    private readonly IDomainEventStream _events;
    private readonly Lock _gate = new();
    private readonly Dictionary<(SessionId SessionId, EvidenceId EvidenceId), Evidence> _items = [];
    private readonly Dictionary<SessionId, HashSet<EvidenceId>> _sessionItems = [];
    private readonly Dictionary<(SessionId SessionId, RunId? RunId), HashSet<EvidenceId>> _runItems = [];

    // Case-insensitive candidate lookup is a superset; supersession still uses the repository comparer.
    private readonly Dictionary<SessionId, Dictionary<string, HashSet<EvidenceId>>> _dependencies = [];
    private readonly Queue<(SessionId SessionId, Invalidation Change)> _invalidations = new();
    private readonly Dictionary<SessionId, InvalidationWatermarks> _invalidationWatermarks = [];
    private readonly IOutputSanitizer _sanitizer;
    private readonly EvidenceRetentionOptions _retention;
    private readonly Dictionary<(SessionId SessionId, EvidenceId EvidenceId), (long Bytes, long Access)> _residentUsage = [];
    private long _residentBytes;
    private long _accessSequence;
    private int _invalidationEntries;
    private long _invalidationBytes;
    private long _invalidationSequence;
    private DateTimeOffset _latestInvalidationAt = DateTimeOffset.MinValue;
    private Invalidation? _overflowInvalidation;

    /// <summary>Initializes a new instance of the <see cref="EvidenceStore"/> class.</summary>
    public EvidenceStore(
        IDomainEventStream events,
        IOutputSanitizer sanitizer,
        EvidenceRetentionOptions? retention = null,
        IEvidenceArchiveStore? archive = null,
        Microsoft.Extensions.Logging.ILogger<EvidenceStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(sanitizer);
        _events = events;
        _sanitizer = sanitizer;
        _archive = archive;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<EvidenceStore>.Instance;
        _retention = retention ?? new EvidenceRetentionOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_retention.MaximumItems, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_retention.MaximumBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_retention.MaximumAdmissionItems, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_retention.MaximumAdmissionBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_retention.MaximumInvalidationEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_retention.MaximumInvalidationBytes, 1);
    }

    /// <inheritdoc />
    public Task AddAsync(Evidence evidence, CancellationToken cancellationToken = default)
    {
        return AddBatchAsync([evidence], cancellationToken);
    }

    /// <inheritdoc />
    public async Task AddBatchAsync(
        IReadOnlyList<Evidence> evidence,
        CancellationToken cancellationToken = default)
    {
        if (!await TryAddBatchAsync(evidence, static () => true, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The evidence batch commit was rejected.");
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryAddBatchAsync(
        IReadOnlyList<Evidence> evidence,
        Func<bool> tryCommit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(tryCommit);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAdmissionFits(evidence);
        if (evidence.Select(item => (item.SessionId, item.EvidenceId)).Distinct().Count()
            != evidence.Count)
        {
            throw new InvalidDataException("An evidence batch contains duplicate identities.");
        }

        IDomainEvent[] events =
        [
            .. evidence.Select(item => (IDomainEvent)new EvidenceAdded(
                item.SessionId,
                DateTimeOffset.UtcNow,
                item.EvidenceId,
                item.Kind.ToString())),
        ];
        var commitState = 0;
        async Task<bool> TryCommitBatchAsync(CancellationToken commitToken)
        {
            await _archiveGate.WaitAsync(commitToken);
            Guid? stage = null;
            var accepted = false;
            Exception? stagingFailure = null;
            try
            {
                // A queued acquisition can win the race with cancellation; do not prepare abandoned inputs.
                commitToken.ThrowIfCancellationRequested();

                // Waiting producers still own their inputs; the store prepares only one bounded batch.
                Evidence[] prepared = [.. evidence.Select(Prepare)];
                EnsureAdmissionFits(prepared);
                var pathComparers = prepared.Select(item => item.Provenance.RepositoryPath)
                    .OfType<string>().Distinct(StringComparer.Ordinal)
                    .ToDictionary(root => root, RepositoryPathPolicy.GetPathComparer, StringComparer.Ordinal);
                var observations = prepared.Select(item => PrepareObservations(item, pathComparers)).ToArray();
                var invalidationPaths = prepared.Select(item => PrepareInvalidationPaths(item, pathComparers)).ToArray();
                if (_archive is not null && !_archiveUnavailable)
                {
                    try
                    {
                        stage = await _archive.StageEvidenceAsync(prepared.Select(ToArchiveWrite).ToArray(), commitToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // A storage failure must not reject a tool result already completed by its producer.
                        stagingFailure = exception;
                    }
                }

                commitToken.ThrowIfCancellationRequested();
                if (Interlocked.CompareExchange(ref commitState, 3, 0) != 0)
                {
                    return false;
                }

                if (!tryCommit())
                {
                    Volatile.Write(ref commitState, 2);
                    return false;
                }

                accepted = true;
                if (stagingFailure is not null)
                {
                    DisableArchive(stagingFailure);
                }

                // The caller has claimed the batch. Finish this bounded state transition even if
                // its cancellation token is cancelled now; never leave half a committed batch visible.
                await CommitPreparedAsync(prepared, observations, invalidationPaths, stage, CancellationToken.None);
                Volatile.Write(ref commitState, 1);
                return true;
            }
            finally
            {
                if (!accepted && stage is { } unused && _archive is not null)
                {
                    try
                    {
                        await _archive.DiscardEvidenceStageAsync(unused, CancellationToken.None);
                    }
                    catch (Exception exception)
                    {
                        // Invisible abandoned stages remain owned by the existing retention worker.
                        _logger.LogWarning("Evidence stage cleanup unavailable ({FailureType}).", exception.GetType().Name);
                    }
                }

                _archiveGate.Release();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var publication = _events.PublishCommittedBatchAsync(
            events,
            TryCommitBatchAsync,
            cancellationToken);
        try
        {
            try
            {
                await publication.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (Interlocked.CompareExchange(ref commitState, 2, 0) == 0)
                {
                    throw;
                }

                await publication;
            }
        }
        catch (CommittedDomainEventDeliveryException) when (Volatile.Read(ref commitState) == 1)
        {
            // Producer state is authoritative after commit; observer delivery cannot roll it back.
        }

        return Volatile.Read(ref commitState) == 1;
    }

    /// <inheritdoc />
    public IReadOnlyList<Evidence> Snapshot(SessionId sessionId)
    {
        lock (_gate)
        {
            return SnapshotCore(sessionId, _sessionItems.GetValueOrDefault(sessionId) ?? []);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<Evidence> SnapshotForRun(SessionId sessionId, RunId runId, bool includeRunNeutral = true)
    {
        lock (_gate)
        {
            IEnumerable<EvidenceId> identities = _runItems.GetValueOrDefault((sessionId, runId)) ?? [];
            if (includeRunNeutral && _runItems.TryGetValue((sessionId, null), out var neutral))
            {
                identities = identities.Concat(neutral);
            }

            return SnapshotCore(sessionId, identities);
        }
    }

    /// <inheritdoc />
    public Evidence? Find(SessionId sessionId, EvidenceId evidenceId) => FindResident(sessionId, evidenceId);

    /// <inheritdoc />
    public void CopySession(SessionId sourceSessionId, SessionId destinationSessionId)
    {
        if (_archive is not null)
        {
            throw new InvalidOperationException("Archive-backed session copy requires CopySessionAsync.");
        }

        CopyResidentSession(sourceSessionId, destinationSessionId);
    }

    /// <inheritdoc />
    public async Task ReleaseRunAsync(SessionId sessionId, RunId runId, CancellationToken cancellationToken = default)
    {
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
            {
                foreach (var identity in (_runItems.GetValueOrDefault((sessionId, runId)) ?? []).ToArray())
                {
                    RemoveResident((sessionId, identity));
                }
            }
        }
        finally
        {
            _archiveGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task ReleaseSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
    {
        // Lifecycle owners must stop producers before releasing their observation watermarks.
        await ApplyInvalidationsAsync(sessionId, cancellationToken);
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
            {
                foreach (var identity in (_sessionItems.GetValueOrDefault(sessionId) ?? []).ToArray())
                {
                    RemoveResident((sessionId, identity));
                }

                if (_invalidationWatermarks.Remove(sessionId, out var watermarks))
                {
                    _invalidationEntries -= watermarks.Count;
                    _invalidationBytes -= watermarks.Bytes;
                }
            }
        }
        finally
        {
            _archiveGate.Release();
        }
    }

    /// <summary>Releases all resident state after host producers and lifecycle subscribers have drained; archive associations remain intact.</summary>
    public async Task ReleaseAllAsync(CancellationToken cancellationToken = default)
    {
        SessionId[] sessions;
        lock (_gate)
        {
            sessions = [.. _sessionItems.Keys.Concat(_invalidationWatermarks.Keys).Distinct()];
        }

        foreach (var session in sessions)
        {
            await ReleaseSessionAsync(session, cancellationToken);
        }
    }

    /// <inheritdoc />
    public void QueueInvalidation(SessionId sessionId, string key, string reason)
    {
        QueueInvalidation(sessionId, key, reason, DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public void QueueInvalidation(SessionId sessionId, string key, string reason, DateTimeOffset changedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var pathKey = 2L * (key.Length + (long)reason.Length) > _retention.MaximumInvalidationBytes
            ? null
            : NormalizeInvalidationPath(key);
        var overflow = false;
        lock (_gate)
        {
            _latestInvalidationAt = changedAt > _latestInvalidationAt ? changedAt : _latestInvalidationAt;
            if (pathKey is not null)
            {
                var change = new Invalidation(key, reason, changedAt, ++_invalidationSequence);
                _invalidations.Enqueue((sessionId, change));
                _invalidationEntries++;
                _invalidationBytes += EstimateInvalidationBytes(key, change);
                if (!_invalidationWatermarks.TryGetValue(sessionId, out var watermarks))
                {
                    watermarks = new();
                    _invalidationWatermarks.Add(sessionId, watermarks);
                }

                var previousCount = watermarks.Count;
                var previousBytes = watermarks.Bytes;
                watermarks.Record(change, pathKey);
                _invalidationEntries += watermarks.Count - previousCount;
                _invalidationBytes += watermarks.Bytes - previousBytes;
            }

            if (pathKey is null || _invalidationEntries > _retention.MaximumInvalidationEntries
                || _invalidationBytes > _retention.MaximumInvalidationBytes)
            {
                FoldInvalidations();
                overflow = true;
            }
        }

        if (overflow)
        {
            _logger.LogWarning("Evidence invalidation history exceeded retention limits; older source evidence requires a fresh read.");
        }
    }

    /// <inheritdoc />
    public async Task<int> ApplyInvalidationsAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        await _archiveGate.WaitAsync(cancellationToken);
        try
        {
            Invalidation[] changes;
            lock (_gate)
            {
                changes = [.. _invalidations.Where(item => item.SessionId == sessionId).Select(item => item.Change)];
            }

            if (changes.Length == 0)
            {
                return 0;
            }

            // Update archived freshness first, counting displaced records separately from residents.
            var staleCount = 0;
            if (_archive is not null && !_archiveUnavailable)
            {
                try
                {
                    EvidenceArchiveCursor? cursor = null;
                    while (true)
                    {
                        var page = await _archive.QueryEvidenceAsync(new(sessionId, AllRuns: true), cursor, cancellationToken);
                        if (page.Count == 0)
                        {
                            break;
                        }

                        foreach (var record in page)
                        {
                            var original = DecodeMetadata(record);
                            if (original is null)
                            {
                                continue;
                            }

                            var updated = ApplyChanges(original, changes);
                            if (!ReferenceEquals(original, updated))
                            {
                                await _archive.UpdateEvidenceMetadataAsync(sessionId, record.EvidenceId, EncodeMetadata(updated), cancellationToken);
                                lock (_gate)
                                {
                                    if (!_items.ContainsKey((sessionId, record.EvidenceId)))
                                    {
                                        staleCount++;
                                    }
                                }
                            }
                        }

                        cursor = page[^1].Continuation;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    DisableArchive(exception);
                }
            }

            // Reconcile residents against the captured changes before retiring their queued entries.
            lock (_gate)
            {
                foreach (var identity in _sessionItems.GetValueOrDefault(sessionId) ?? [])
                {
                    var original = _items[(sessionId, identity)];
                    var updated = ApplyChanges(original, changes);
                    if (!ReferenceEquals(original, updated))
                    {
                        Store(updated);
                        staleCount++;
                    }
                }

                // Leave invalidations queued during I/O for the next application boundary.
                var appliedSequence = changes[^1].Sequence;
                var pendingCount = _invalidations.Count;
                for (var index = 0; index < pendingCount; index++)
                {
                    var pending = _invalidations.Dequeue();
                    if (pending.SessionId == sessionId && pending.Change.Sequence <= appliedSequence)
                    {
                        _invalidationEntries--;
                        _invalidationBytes -= EstimateInvalidationBytes(pending.Change.Key, pending.Change);
                    }
                    else
                    {
                        _invalidations.Enqueue(pending);
                    }
                }

                TrimResident();
            }

            return staleCount;
        }
        finally
        {
            _archiveGate.Release();
        }
    }

    private void CopyResidentSession(SessionId sourceSessionId, SessionId destinationSessionId)
    {
        if (sourceSessionId == default || destinationSessionId == default)
        {
            throw new ArgumentException("Session copy requires non-default identities.");
        }

        lock (_gate)
        {
            foreach (var evidence in SnapshotCore(sourceSessionId, _sessionItems.GetValueOrDefault(sourceSessionId) ?? []))
            {
                Store(evidence with { SessionId = destinationSessionId });
            }

            TrimResident();
        }
    }

    private static Evidence ApplyChanges(Evidence item, IReadOnlyList<Invalidation> changes)
    {
        if (!item.IsStale)
        {
            foreach (var change in changes)
            {
                if (Invalidates(item, change))
                {
                    return item with { IsStale = true, StaleReason = change.Reason };
                }
            }
        }

        return item;
    }

    private Evidence? FindResident(SessionId sessionId, EvidenceId evidenceId)
    {
        lock (_gate)
        {
            var key = (sessionId, evidenceId);
            if (!_items.TryGetValue(key, out var evidence))
            {
                return null;
            }

            _residentUsage[key] = (_residentUsage[key].Bytes, ++_accessSequence);
            return Detach(evidence);
        }
    }

    private static Evidence Detach(Evidence evidence) => evidence with
    {
        FileDependencies = evidence.FileDependencies.ToArray(),
        InvalidationKeys = evidence.InvalidationKeys.ToArray(),
        Images = evidence.Images.ToArray(),
    };

    // The caller holds _gate; only indexed, selected items are copied.
    private Evidence[] SnapshotCore(SessionId sessionId, IEnumerable<EvidenceId> identities)
    {
        return
        [
            .. identities.Select(identity => _items[(sessionId, identity)])
                .OrderBy(item => item.CollectedAt)
                .ThenBy(item => item.EvidenceId.Value)
                .Select(Detach),
        ];
    }

    private static bool Invalidates(Evidence evidence, Invalidation change)
    {
        var dependencies = SourceEvidence.Dependencies(evidence);
        if (evidence.InvalidationKeys.Contains(change.Key, StringComparer.OrdinalIgnoreCase)
            && ObserveKeyAt(evidence, change.Key) <= change.ChangedAt)
        {
            return true;
        }

        var root = evidence.Provenance.RepositoryPath;
        var normalized = root is null ? change.Key.Replace('\\', '/').TrimEnd('/') : SourceEvidence.NormalizePath(root, change.Key);
        var comparer = root is null ? DefaultPathComparer() : RepositoryPathPolicy.GetPathComparer(root);
        foreach (var dependency in dependencies)
        {
            if ((dependency.ObservedAt ?? evidence.CollectedAt) > change.ChangedAt)
            {
                continue;
            }

            var path = root is null ? dependency.Path.Replace('\\', '/') : SourceEvidence.NormalizePath(root, dependency.Path);
            if (comparer.Equals(path, normalized)
                || (path.Length > normalized.Length && path[normalized.Length] == '/' && comparer.Equals(path[..normalized.Length], normalized)))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTimeOffset ObserveKeyAt(Evidence evidence, string key)
    {
        var observed = evidence.SemanticObservedAt ?? evidence.CollectedAt;
        if (key.Equals("repository", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var file in evidence.FileDependencies)
            {
                if (file.ObservedAt is { } at && at < observed)
                {
                    observed = at;
                }
            }
        }

        return observed;
    }

    private static Dictionary<string, DateTimeOffset>? PrepareInvalidationPaths(
        Evidence evidence, Dictionary<string, StringComparer> pathComparers)
    {
        if (evidence.IsStale || (evidence.SemanticObservedAt is null && !evidence.FileDependencies.Any(file => file.ObservedAt is not null)))
        {
            return null;
        }

        var root = evidence.Provenance.RepositoryPath;
        var paths = new Dictionary<string, DateTimeOffset>(root is null ? DefaultPathComparer() : pathComparers[root]);

        // Retain the earliest observation for each file and ancestor so directory changes also match.
        foreach (var dependency in SourceEvidence.Dependencies(evidence))
        {
            var observedAt = dependency.ObservedAt ?? evidence.CollectedAt;
            var path = root is null ? NormalizeInvalidationPath(dependency.Path) : SourceEvidence.NormalizePath(root, dependency.Path);
            while (true)
            {
                RecordEarliest(path);
                if (root is not null)
                {
                    RecordEarliest(NormalizeInvalidationPath(Path.GetFullPath(path, root)));
                }

                var separator = path.LastIndexOf('/');
                if (separator <= 0)
                {
                    break;
                }

                path = path[..separator];
            }

            void RecordEarliest(string candidate)
            {
                if (!paths.TryGetValue(candidate, out var earlier) || observedAt < earlier)
                {
                    paths[candidate] = observedAt;
                }
            }
        }

        return paths;
    }

    private static string NormalizeInvalidationPath(string key)
    {
        var path = key.Replace('\\', '/');
        if (Path.IsPathFullyQualified(path))
        {
            return Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
        }

        // Relative keys must not be resolved against the process working directory.
        var segments = new List<string>();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".." && segments.Count != 0 && segments[^1] != "..")
            {
                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment != ".")
            {
                segments.Add(segment);
            }
        }

        return segments.Count == 0 ? "." : string.Join('/', segments);
    }

    private static (Dictionary<string, FileObservation>? ByPath, bool Conflicting) PrepareObservations(
        Evidence item, Dictionary<string, StringComparer> pathComparers)
    {
        var root = item.Provenance.RepositoryPath;
        Dictionary<string, FileObservation>? byPath = null;
        var conflicting = false;
        foreach (var dependency in item.FileDependencies)
        {
            if (dependency.Sha256 is not { } digest)
            {
                continue;
            }

            var path = root is null ? dependency.Path.Replace('\\', '/') : dependency.Path;
            var at = dependency.ObservedAt ?? item.CollectedAt;
            byPath ??= new(root is null ? DefaultPathComparer() : pathComparers[root]);
            if (!byPath.TryGetValue(path, out var previous))
            {
                byPath.Add(path, new(digest, at, at));
            }
            else if (string.Equals(previous.Digest, digest, StringComparison.OrdinalIgnoreCase))
            {
                byPath[path] = new(digest, at < previous.Earliest ? at : previous.Earliest, at > previous.Latest ? at : previous.Latest);
            }
            else
            {
                conflicting = true;
                if (at >= previous.Latest)
                {
                    byPath[path] = new(digest, at, at);
                }
            }
        }

        return (root is null ? null : byPath, conflicting);
    }

    private static StringComparer DefaultPathComparer() => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private Evidence ReconcileObservations(Evidence incoming, Dictionary<string, FileObservation>? byPath)
    {
        if (byPath is null || !_dependencies.TryGetValue(incoming.SessionId, out var paths))
        {
            return incoming;
        }

        HashSet<EvidenceId> affected = [];
        foreach (var path in byPath.Keys)
        {
            if (paths.TryGetValue(path, out var identities))
            {
                affected.UnionWith(identities);
            }
        }

        foreach (var identity in affected)
        {
            var previous = _items[(incoming.SessionId, identity)];
            var reconciled = ReconcilePair(incoming, previous, byPath);
            incoming = reconciled.Incoming;
            if (!ReferenceEquals(previous, reconciled.Previous))
            {
                Store(reconciled.Previous);
            }
        }

        return incoming;
    }

    private sealed class InvalidationWatermarks
    {
        private readonly Dictionary<string, Invalidation> _keys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Invalidation> _paths = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Invalidation> _caseInsensitivePaths = new(StringComparer.OrdinalIgnoreCase);

        public int Count => _keys.Count + _paths.Count + _caseInsensitivePaths.Count;

        public long Bytes { get; private set; }

        public void Record(Invalidation change, string path)
        {
            RecordLatest(_keys, change.Key, change);
            RecordLatest(_paths, path, change);
            RecordLatest(_caseInsensitivePaths, path, change);
        }

        public Invalidation? FindMatch(Evidence evidence, Dictionary<string, DateTimeOffset> paths)
        {
            foreach (var key in evidence.InvalidationKeys)
            {
                if (_keys.TryGetValue(key, out var change) && ObserveKeyAt(evidence, key) <= change.ChangedAt)
                {
                    return change;
                }
            }

            var pathIndex = paths.Comparer == StringComparer.OrdinalIgnoreCase ? _caseInsensitivePaths : _paths;
            foreach (var (path, observedAt) in paths)
            {
                if (pathIndex.TryGetValue(path, out var change) && observedAt <= change.ChangedAt)
                {
                    return change;
                }
            }

            return null;
        }

        private void RecordLatest(Dictionary<string, Invalidation> index, string key, Invalidation change)
        {
            var exists = index.TryGetValue(key, out var previous);
            if (!exists || previous.ChangedAt <= change.ChangedAt)
            {
                Bytes += EstimateInvalidationBytes(key, change)
                    - (exists ? EstimateInvalidationBytes(key, previous) : 0);
                index[key] = change;
            }
        }
    }

    private readonly record struct Invalidation(string Key, string Reason, DateTimeOffset ChangedAt, long Sequence);

    private readonly record struct FileObservation(string Digest, DateTimeOffset Earliest, DateTimeOffset Latest);

    // Called only under _gate so retained history and the live dependency index change atomically.
    private void Store(Evidence evidence)
    {
        evidence = ApplyOverflowInvalidation(evidence);
        var key = (evidence.SessionId, evidence.EvidenceId);
        _items.TryGetValue(key, out var previous);
        if (previous is not null && previous.RunId != evidence.RunId
            && _runItems.TryGetValue((previous.SessionId, previous.RunId), out var previousRun))
        {
            previousRun.Remove(previous.EvidenceId);
            if (previousRun.Count == 0)
            {
                _runItems.Remove((previous.SessionId, previous.RunId));
            }
        }

        if (!_sessionItems.TryGetValue(evidence.SessionId, out var sessionItems))
        {
            sessionItems = [];
            _sessionItems.Add(evidence.SessionId, sessionItems);
        }

        sessionItems.Add(evidence.EvidenceId);
        if (!_runItems.TryGetValue((evidence.SessionId, evidence.RunId), out var runItems))
        {
            runItems = [];
            _runItems.Add((evidence.SessionId, evidence.RunId), runItems);
        }

        runItems.Add(evidence.EvidenceId);

        // Remove the previous live dependency memberships before indexing the replacement.
        if (_dependencies.TryGetValue(evidence.SessionId, out var paths)
            && previous?.IsStale == false)
        {
            foreach (var dependency in previous.FileDependencies)
            {
                if (paths.TryGetValue(dependency.Path, out var identities))
                {
                    identities.Remove(previous.EvidenceId);
                    if (identities.Count == 0)
                    {
                        paths.Remove(dependency.Path);
                    }
                }
            }
        }

        // Replace payload accounting and retain dependency memberships only for fresh evidence.
        _residentBytes -= _residentUsage.GetValueOrDefault(key).Bytes;
        var bytes = EstimateResidentBytes(evidence);
        _residentUsage[key] = (bytes, ++_accessSequence);
        _residentBytes += bytes;
        _items[key] = evidence;
        if (!evidence.IsStale && evidence.FileDependencies.Count > 0)
        {
            if (paths is null)
            {
                paths = new Dictionary<string, HashSet<EvidenceId>>(StringComparer.OrdinalIgnoreCase);
                _dependencies.Add(evidence.SessionId, paths);
            }

            foreach (var dependency in evidence.FileDependencies)
            {
                if (!paths.TryGetValue(dependency.Path, out var identities))
                {
                    identities = [];
                    paths.Add(dependency.Path, identities);
                }

                identities.Add(evidence.EvidenceId);
            }
        }
    }

    // Count UTF-16 strings plus fixed record, collection, and index allowances. Shared strings
    // are counted for each owner. This is deterministic policy accounting, not heap measurement.
    private static long EstimateResidentBytes(Evidence evidence)
    {
        static long Text(string? value) => value is null ? 0 : 32L + (2L * value.Length);

        var source = evidence.Provenance;
        var bytes = 1024L + Text(evidence.Content) + Text(evidence.StaleReason)
            + Text(source.RepositoryPath) + Text(source.SourcePath) + Text(source.RepositoryRevision)
            + Text(source.Source) + Text(source.BaselineIdentity);
        foreach (var dependency in evidence.FileDependencies)
        {
            bytes += 256L + Text(dependency.Path) + Text(dependency.Sha256);
        }

        foreach (var key in evidence.InvalidationKeys)
        {
            bytes += 128L + Text(key);
        }

        foreach (var image in evidence.Images)
        {
            bytes += 256L + Text(image.Id) + Text(image.ContentHash) + Text(image.MediaType)
                + Text(image.Source) + Text(image.ResponseId);
        }

        return bytes;
    }

    private void EnsureAdmissionFits(IReadOnlyList<Evidence> evidence)
    {
        if (evidence.Count > _retention.MaximumAdmissionItems)
        {
            throw new InvalidDataException("The evidence batch exceeds the admission item limit.");
        }

        long bytes = 0;
        foreach (var item in evidence)
        {
            ArgumentNullException.ThrowIfNull(item);
            bytes += EstimateResidentBytes(item);
            if (bytes > _retention.MaximumAdmissionBytes)
            {
                throw new InvalidDataException("The evidence batch exceeds the admission byte limit.");
            }
        }
    }

    // The caller holds _gate. There is no retained descriptor or usage entry after removal.
    private void TrimResident()
    {
        if (_items.Count <= _retention.MaximumItems && _residentBytes <= _retention.MaximumBytes)
        {
            return;
        }

        var victims = _items.OrderByDescending(pair => _residentUsage[pair.Key].Bytes > _retention.MaximumBytes)
            .ThenByDescending(pair => pair.Value.IsStale)
            .ThenBy(pair => _residentUsage[pair.Key].Access)
            .ThenBy(pair => pair.Key.SessionId.Value)
            .ThenBy(pair => pair.Key.EvidenceId.Value)
            .Select(pair => pair.Key).ToArray();
        foreach (var key in victims)
        {
            if (_items.Count <= _retention.MaximumItems && _residentBytes <= _retention.MaximumBytes)
            {
                break;
            }

            RemoveResident(key);
        }
    }

    private void RemoveResident((SessionId SessionId, EvidenceId EvidenceId) key)
    {
        if (!_items.Remove(key, out var evidence))
        {
            return;
        }

        _residentBytes -= _residentUsage[key].Bytes;
        _residentUsage.Remove(key);
        var session = _sessionItems[key.SessionId];
        session.Remove(key.EvidenceId);
        if (session.Count == 0)
        {
            _sessionItems.Remove(key.SessionId);
        }

        var runKey = (key.SessionId, evidence.RunId);
        var run = _runItems[runKey];
        run.Remove(key.EvidenceId);
        if (run.Count == 0)
        {
            _runItems.Remove(runKey);
        }

        if (_dependencies.TryGetValue(key.SessionId, out var paths))
        {
            foreach (var dependency in evidence.FileDependencies)
            {
                if (paths.TryGetValue(dependency.Path, out var identities))
                {
                    identities.Remove(key.EvidenceId);
                    if (identities.Count == 0)
                    {
                        paths.Remove(dependency.Path);
                    }
                }
            }

            if (paths.Count == 0)
            {
                _dependencies.Remove(key.SessionId);
            }
        }
    }

    private Evidence Prepare(Evidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.Content);
        ArgumentNullException.ThrowIfNull(evidence.Provenance);
        return evidence with
        {
            Content = JsonOutputSanitizer.SanitizeJsonOrText(evidence.Content, _sanitizer),
            FileDependencies = evidence.FileDependencies.Select(dependency => evidence.Provenance.RepositoryPath is { } root
                ? dependency with { Path = SourceEvidence.NormalizePath(root, dependency.Path) } : dependency).ToArray(),
            InvalidationKeys = evidence.InvalidationKeys.ToArray(),
            Images = evidence.Images.ToArray(),
        };
    }
}
