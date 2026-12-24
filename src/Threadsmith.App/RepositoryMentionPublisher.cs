namespace Threadsmith.App;

using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Threadsmith.Tools;

/// <summary>Identifies repository authority, source and progressive compilation coverage.</summary>
internal readonly record struct MentionVersion(
    SessionId Session,
    WorkspaceId Workspace,
    Guid Binding,
    long PolicyGeneration,
    string Root,
    (Guid Engine, long Solution, long Generation) Semantic)
{
    /// <summary>Progressive coverage alone does not invalidate the admitted source inventory.</summary>
    internal bool SameInventory(MentionVersion other)
    {
        return this with { Semantic = (Semantic.Engine, Semantic.Solution, other.Semantic.Generation) } == other;
    }
}

/// <summary>Owns the interactive session's single immutable mention publication.</summary>
internal sealed class RepositoryMentionPublisher
{
    private readonly Func<MentionVersion?> _version;
    private readonly Func<MentionVersion, CancellationToken, IEnumerable<string>> _files;
    private readonly Func<MentionVersion, ImmutableArray<string>, CancellationToken, Task<ImmutableArray<MentionType>>> _types;
    private readonly ILogger _logger;
    private Publication? _published;
    private Activity? _activity;

    /// <summary>Initializes a new instance of the <see cref="RepositoryMentionPublisher"/> class.</summary>
    internal RepositoryMentionPublisher(
        Func<MentionVersion?> version,
        Func<MentionVersion, CancellationToken, IEnumerable<string>> files,
        Func<MentionVersion, ImmutableArray<string>, CancellationToken, Task<ImmutableArray<MentionType>>> types,
        ILogger logger)
    {
        _version = version;
        _files = files;
        _types = types;
        _logger = logger;
    }

    /// <summary>Gets the last observed activity without consulting the workspace on a redraw.</summary>
    internal MentionCatalogStatus Status => Volatile.Read(ref _activity)?.Status ?? MentionCatalogStatus.None;

    /// <summary>Binds the interactive catalog to live session, policy and workspace ownership.</summary>
    internal static RepositoryMentionPublisher Create(
        HostCompositionInputs host,
        SessionLifecycleApplication lifecycle,
        IScratchpadSessionCapabilityProvider scratchpad,
        SemanticEngineRegistry engines)
    {
        // Check only in-memory generation metadata on the input path.
        MentionVersion? ReadVersion()
        {
            if (lifecycle.ActiveSession is not { } active || host.Projections.GetRepositoryBinding(active.SessionId) is not { } state || state.Workspace == default)
            {
                return null;
            }

            try
            {
                var policy = host.PolicyBinding.Current;
                return new(active.SessionId, state.Workspace, policy.BindingId, policy.Generation, state.Root, engines.GetMentionVersion(state.Workspace));
            }
            catch (UnauthorizedAccessException)
            {
                // Authority is deliberately unavailable while switching repositories.
                return null;
            }
        }

        // Capture the same read authority as a repository listing, never its output cap or file metadata.
        IEnumerable<string> ReadFiles(MentionVersion version, CancellationToken token)
        {
            if (host.Projections.GetRepositoryBinding(version.Session) is not { } state || state.Workspace != version.Workspace
                || !RepositoryPathPolicy.GetPathComparer(state.Root).Equals(
                    Path.TrimEndingDirectorySeparator(state.Root), Path.TrimEndingDirectorySeparator(host.PolicyBinding.Current.RepositoryPath)))
            {
                return [];
            }

            var context = ApplicationComposition.CreateToolInvocationContext(host, state.Workspace, state.Root, state.Trust, scratchpad);
            return ReadVersion() is { } current && current.SameInventory(version)
                ? ListFilesTool.EnumerateMentionPaths(context, token)
                : [];
        }

        // The registry only projects existing published coverage; it never opens a solution here.
        return new(
            ReadVersion,
            ReadFiles,
            (version, files, token) => engines.GetMentionTypesAsync(
                version.Workspace,
                version.Root,
                files.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    .ToImmutableHashSet(RepositoryPathPolicy.GetPathComparer(version.Root)),
                token),
            host.LoggerFactory.CreateLogger<RepositoryMentionPublisher>());
    }

    /// <summary>Returns no selection authority for an obsolete publication.</summary>
    internal RepositoryMentionCatalog? Read()
    {
        var current = Volatile.Read(ref _published);
        return current is not null && current.Version == _version() ? current.Catalog : null;
    }

    /// <summary>Coalesces progressive preparation changes, which need not raise confidence events.</summary>
    internal async Task RunAsync(Action published, CancellationToken cancellationToken)
    {
        // The shared file observer is nonrecursive. Reconcile names infrequently instead of
        // reserving a native watcher for every directory, even in files-only repositories.
        var lastInventory = TimeProvider.System.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var reconcile = TimeProvider.System.GetElapsedTime(lastInventory) >= TimeSpan.FromMinutes(1);
                await RefreshAsync(reconcile, published, cancellationToken);
                if (reconcile)
                {
                    lastInventory = TimeProvider.System.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal interactive shutdown.
        }
        finally
        {
            Volatile.Write(ref _published, null);
            Volatile.Write(ref _activity, null);
        }
    }

    /// <summary>Refreshes changed coverage without forcing a new inventory.</summary>
    internal Task RefreshAsync(CancellationToken cancellationToken)
    {
        return RefreshAsync(false, null, cancellationToken);
    }

    /// <summary>Publishes only changed inventories or coverage and rejects obsolete deliveries.</summary>
    internal async Task RefreshAsync(bool reconcile, Action? published, CancellationToken cancellationToken)
    {
        // When only compilation coverage advances, reuse the already admitted repository paths.
        cancellationToken.ThrowIfCancellationRequested();
        var previous = Volatile.Read(ref _published);
        if (_version() is not { } version)
        {
            Volatile.Write(ref _activity, null);
            Volatile.Write(ref _published, null);
            return;
        }

        if (!reconcile && previous?.Version == version)
        {
            return;
        }

        // Keep activity independent of the snapshot so a no-op reconciliation preserves selection.
        var refreshing = previous is not null && previous.Version.Workspace == version.Workspace && previous.Version.Binding == version.Binding;
        var activity = new Activity(refreshing ? MentionCatalogStatus.Refreshing : MentionCatalogStatus.Building);
        Volatile.Write(ref _activity, activity);
        var outcome = MentionCatalogStatus.UpToDate;
        var files = ImmutableArray<string>.Empty;
        try
        {
            files = !reconcile && previous?.Version.SameInventory(version) == true
                ? previous.Catalog.Files
                : [.. _files(version, cancellationToken)];
            cancellationToken.ThrowIfCancellationRequested();
            if (_version() is not { } latest || !version.SameInventory(latest))
            {
                outcome = MentionCatalogStatus.None;
                return;
            }

            // Publish names first so a slow or unavailable compiler never blocks file completion.
            version = latest;
            var names = previous;
            if (names is null || names.Version != version || !names.Catalog.Files.SequenceEqual(files, StringComparer.Ordinal))
            {
                names = new Publication(version, new(files, []));
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _published, names, previous), previous))
                {
                    return;
                }

                published?.Invoke();
            }

            // Retry transient compiler unavailability on reconciliation, not on every timer tick.
            if (version.Semantic == default || files.IsEmpty || !names.Catalog.Types.IsEmpty)
            {
                return;
            }

            var types = await _types(version, files, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (version != _version())
            {
                outcome = MentionCatalogStatus.None;
                return;
            }

            if (!types.IsEmpty && ReferenceEquals(Interlocked.CompareExchange(ref _published, new(version, new(files, types)), names), names))
            {
                published?.Invoke();
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A failed optional projection must not break conversation input or spin on a failing snapshot.
            outcome = MentionCatalogStatus.Degraded;
            if (version == _version())
            {
                Interlocked.CompareExchange(ref _published, new(version, new(files, [])), previous);
                _logger.LogWarning("Repository mention completion degraded: {ErrorType}", exception.GetType().Name);
            }
        }
        finally
        {
            // A delayed completion must not stop a newer refresh's spinner.
            Interlocked.CompareExchange(ref _activity, cancellationToken.IsCancellationRequested ? null : new Activity(outcome), activity);
        }
    }

    private sealed record Activity(MentionCatalogStatus Status);

    private sealed record Publication(MentionVersion Version, RepositoryMentionCatalog Catalog);
}
