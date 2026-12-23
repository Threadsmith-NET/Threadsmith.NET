namespace Threadsmith.App;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Persistence;

/// <summary>Reads retained history and clears confirmed history in the captured repository database.</summary>
internal sealed class AutomaticMemoryHistory : IAutomaticMemoryHistoryOperations
{
    private readonly RepositoryBoundMemoryStore _store;
    private readonly IRepositoryMemoryOptionsProvider _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="AutomaticMemoryHistory"/> class.</summary>
    internal AutomaticMemoryHistory(
        RepositoryBoundMemoryStore store,
        IRepositoryMemoryOptionsProvider options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Invalidates pending notices before a confirmed clear starts.</summary>
    internal event Action? Clearing;

    /// <inheritdoc />
    public async Task<AutomaticMemoryHistorySnapshot> LoadAsync(string repositoryIdentity, AutomaticHistoryCursor? cursor, CancellationToken cancellationToken = default)
    {
        // Capture configuration and the physical store before the first asynchronous boundary.
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        cancellationToken.ThrowIfCancellationRequested();
        var options = _options.Capture(repositoryIdentity).AutomaticMemory;
        options.Validate();
        var cutoff = options.Cutoff(_timeProvider.GetUtcNow());

        // Disabled extraction does not prevent access to retained history.
        const int pageSize = 32;
        var page = await _store.ReadHistoryPageAsync(repositoryIdentity, cutoff, cursor, pageSize, cancellationToken);
        if (cursor?.MemoryId is not null && page.Entries.Count == 0)
        {
            // A clear or advancing retention cutoff can invalidate a previously available boundary.
            page = await _store.ReadHistoryPageAsync(repositoryIdentity, cutoff, null, pageSize, cancellationToken);
        }

        return new AutomaticMemoryHistorySnapshot(options.Enabled, page.Entries) { Newer = page.Newer, Older = page.Older };
    }

    /// <inheritdoc />
    public Task ClearAsync(string repositoryIdentity, bool confirmed, CancellationToken cancellationToken = default)
    {
        // Require explicit confirmation before selecting any database for deletion.
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        cancellationToken.ThrowIfCancellationRequested();
        if (!confirmed)
        {
            throw new InvalidOperationException("Clearing automatic memory history requires confirmation.");
        }

        // Fence admission by repository identity, then keep the source store across a switch.
        _ = _options.Capture(repositoryIdentity);
        var store = _store.CaptureAutomaticMemoryStore(repositoryIdentity);
        Clearing?.Invoke();
        return store.DeleteBeforeAsync(repositoryIdentity, null, cancellationToken);
    }
}
