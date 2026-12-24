namespace Threadsmith.App;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Persistence;

/// <summary>Reads and manages retained history in the captured repository database.</summary>
internal sealed class AutomaticMemoryHistory : IAutomaticMemoryHistoryOperations
{
    private readonly RepositoryBoundMemoryStore _store;
    private readonly IRepositoryMemoryOptionsProvider _options;
    private readonly ITextEmbeddingGenerator _embeddings;
    private readonly IOutputSanitizer _sanitizer;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="AutomaticMemoryHistory"/> class.</summary>
    internal AutomaticMemoryHistory(
        RepositoryBoundMemoryStore store,
        IRepositoryMemoryOptionsProvider options,
        ITextEmbeddingGenerator embeddings,
        IOutputSanitizer sanitizer,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _options = options;
        _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
        _sanitizer = sanitizer ?? throw new ArgumentNullException(nameof(sanitizer));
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
            cursor = null;
            page = await _store.ReadHistoryPageAsync(repositoryIdentity, cutoff, cursor, pageSize, cancellationToken);
        }

        return new AutomaticMemoryHistorySnapshot(options.Enabled, page.Entries) { Cursor = cursor, Newer = page.Newer, Older = page.Older };
    }

    /// <inheritdoc />
    public async Task ChangeAsync(string repositoryIdentity, AutomaticTurnSummary entry, string? replacement, CancellationToken cancellationToken = default)
    {
        // Capture the repository before inference and reject any selection from a different history.
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(repositoryIdentity, entry.RepositoryIdentity, StringComparison.Ordinal) || entry.Id.Value == Guid.Empty || entry.Revision <= 0)
        {
            throw new ArgumentException("Select a stored automatic memory from this repository.", nameof(entry));
        }

        var options = _options.Capture(repositoryIdentity).AutomaticMemory;
        var store = _store.CaptureAutomaticMemoryStore(repositoryIdentity);

        // Delete needs no inference. Editing requires a complete local embedding before persistence.
        bool changed;
        if (replacement is null)
        {
            changed = await store.ForgetSummaryAsync(repositoryIdentity, entry.Id, entry.Revision, cancellationToken);
        }
        else
        {
            var text = _sanitizer.Sanitize(replacement).ReplaceLineEndings("\n").Trim();
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            if (text.Length > AutomaticTurnSummary.MaximumTextCharacters)
            {
                throw new ArgumentException($"Automatic summaries must fit {AutomaticTurnSummary.MaximumTextCharacters} characters. Shorten the summary and retry.", nameof(replacement));
            }

            var model = _embeddings.Model;
            var embedding = await _embeddings.GenerateAsync(text, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var limit = Math.Min(options.MaximumSummaryTokens, model.MaxInputTokens);
            if (embedding.WasTruncated || embedding.InputTokenCount > limit)
            {
                throw new ArgumentException($"Automatic summaries must fit {limit} embedding tokens. Shorten the summary and retry.", nameof(replacement));
            }

            changed = await store.UpdateSummaryAsync(repositoryIdentity, entry.Id, entry.Revision, text, model, embedding, cancellationToken);
        }

        // Do not silently overwrite a newer correction or resurrect a forgotten summary.
        if (!changed)
        {
            throw new InvalidOperationException("This automatic memory changed or was removed. Reopen the memory browser to refresh and try again.");
        }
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
