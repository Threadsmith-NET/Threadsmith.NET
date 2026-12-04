namespace Threadsmith.Persistence;

using Microsoft.Data.Sqlite;
using Threadsmith.Core;

/// <summary>Rebinds explicit memories to the active repository database with an identity fence per operation.</summary>
public sealed class RepositoryBoundMemoryStore : IManagedRepositoryMemoryStore, IRepositoryMemoryTermResolver, IRepositoryStorageBindingSource, IDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly SqliteEventStore? _retentionOwner;
    private readonly SemaphoreSlim _bindGate = new(1, 1);
    private readonly Binding _initialBinding;
    private Binding _binding;

    /// <summary>Initializes a new instance of the <see cref="RepositoryBoundMemoryStore"/> class.</summary>
    /// <remarks>The initial database is initialized by the composition root before constructing the router.</remarks>
    public RepositoryBoundMemoryStore(string initialConnectionString, string initialRepositoryRoot, TimeProvider? timeProvider = null, SqliteEventStore? retentionOwner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initialConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(initialRepositoryRoot);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _retentionOwner = retentionOwner;
        _initialBinding = new Binding(
            RepositoryIdentity.Create(initialRepositoryRoot),
            Path.GetFullPath(initialRepositoryRoot),
            Path.GetFullPath(new SqliteConnectionStringBuilder(initialConnectionString).DataSource),
            initialConnectionString,
            new SqliteManagedRepositoryMemoryStore(initialConnectionString, _timeProvider),
            null);
        _binding = _initialBinding;
    }

    /// <summary>Most recent verified backup location for the currently bound repository, when a migration occurred.</summary>
    public string? MigrationBackupPath => Volatile.Read(ref _binding).BackupPath;

    /// <inheritdoc />
    public RepositoryStorageBinding CaptureBinding(string? repositoryIdentity = null)
    {
        var binding = repositoryIdentity is null ? Volatile.Read(ref _binding) : GetBinding(repositoryIdentity);
        return new RepositoryStorageBinding(binding.RepositoryIdentity, binding.ConnectionString);
    }

    /// <summary>Initializes the host-selected repository database, then atomically publishes the new binding.</summary>
    public Task BindRepositoryAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        return BindRepositoryAsync(repositoryRoot, 20, cancellationToken);
    }

    /// <summary>Uses the repository effective capacity during any pending manual-memory migration.</summary>
    public Task BindRepositoryAsync(string repositoryRoot, int maximumMemoryCount, CancellationToken cancellationToken = default)
    {
        return BindRepositoryAsync(repositoryRoot, new RepositoryMemoryOptions { MaxNumberOfRepoMemories = maximumMemoryCount }, cancellationToken);
    }

    /// <summary>Applies both ownership capacities before publishing a repository binding.</summary>
    public async Task BindRepositoryAsync(string repositoryRoot, RepositoryMemoryOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var identity = RepositoryIdentity.Create(repositoryRoot);
        await _bindGate.WaitAsync(cancellationToken);
        try
        {
            // Reuse a known binding only after applying the newly effective capacities.
            var current = Volatile.Read(ref _binding);
            var existing = current.RepositoryIdentity == identity ? current : _initialBinding.RepositoryIdentity == identity ? _initialBinding : null;
            if (existing is not null)
            {
                await existing.Store.EnforceCapacityAsync(identity, options, cancellationToken);
                Volatile.Write(ref _binding, existing);
                return;
            }

            var directory = Path.Combine(Path.GetFullPath(repositoryRoot), ".threadsmith");
            var path = Path.Combine(directory, "threadsmith.db");
            if ((Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            {
                throw new InvalidOperationException("Repository memory database must not be redirected through a linked path.");
            }

            // Initialize and migrate the admitted database before exposing it to routed operations.
            Directory.CreateDirectory(directory);
            var connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
            await new SqliteEventStore(connectionString).InitializeAsync(cancellationToken);
            var migrations = new MigrationRunner(connectionString, DefaultMigrations.ForRepositoryMemoryCapacity(options.MaxNumberOfRepoMemories));
            var previousVersion = await migrations.ReadCurrentVersionAsync(cancellationToken);
            var store = new SqliteManagedRepositoryMemoryStore(connectionString, _timeProvider, _initialBinding.Store);
            await migrations.RunAsync(cancellationToken);
            if (previousVersion >= 10)
            {
                await store.EnforceCapacityAsync(identity, options, cancellationToken);
            }

            // Version 10 and every pending successor commit as one migration transaction; a
            // later capacity reduction is separately transactional before publication.
            Volatile.Write(ref _binding, new Binding(
                identity,
                Path.GetFullPath(repositoryRoot),
                path,
                connectionString,
                store,
                migrations.LastBackupPath));
        }
        finally
        {
            _bindGate.Release();
        }
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryEntry?> GetEntryAsync(string repositoryIdentity, RepositoryMemoryId id, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).GetEntryAsync(repositoryIdentity, id, cancellationToken);
    }

    /// <inheritdoc />
    public Task<long?> GetRevisionAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).GetRevisionAsync(repositoryIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(string repositoryIdentity, IReadOnlyList<string> lexicalTerms, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).GetSnapshotAsync(repositoryIdentity, lexicalTerms, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(
        string repositoryIdentity, IReadOnlyList<string> lexicalTerms, RepositoryMemoryLexicalOptions lexicalOptions, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).GetSnapshotAsync(repositoryIdentity, lexicalTerms, lexicalOptions, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryReadSnapshot> GetSnapshotAsync(
        string repositoryIdentity, IReadOnlyList<string> lexicalTerms, RepositoryMemoryLexicalOptions lexicalOptions, RepositoryMemoryOwnership? ownership, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).GetSnapshotAsync(repositoryIdentity, lexicalTerms, lexicalOptions, ownership, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryIntelligenceState> GetIntelligenceStateAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).GetIntelligenceStateAsync(repositoryIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public Task RecordIntelligenceChangesAsync(string repositoryIdentity, IReadOnlyList<string> paths, bool observationGap, string? fault = null, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).RecordIntelligenceChangesAsync(repositoryIdentity, paths, observationGap, fault, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryIntelligenceChangePage> ReadIntelligenceChangesAsync(string repositoryIdentity, long checkpoint, string? afterPath, int maximumBytes, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).ReadIntelligenceChangesAsync(repositoryIdentity, checkpoint, afterPath, maximumBytes, cancellationToken);
    }

    /// <inheritdoc />
    public Task<long> GetIntelligenceCheckpointAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).GetIntelligenceCheckpointAsync(repositoryIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public Task ResetIntelligenceAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).ResetIntelligenceAsync(repositoryIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public Task ClearIntelligenceFaultAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).ClearIntelligenceFaultAsync(repositoryIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public IManagedRepositoryMemoryStore ForCollection(RepositoryMemoryCollection collection)
    {
        return GetStore(collection.Baseline.RepositoryIdentity).ForCollection(collection);
    }

    /// <inheritdoc />
    public Task CommitCollectionAsync(RepositoryMemoryCollection collection, RepositoryMemoryOptions options, CancellationToken cancellationToken = default)
    {
        return GetStore(collection.Baseline.RepositoryIdentity).CommitCollectionAsync(collection, options, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryIntelligenceCheckpoint?> ReadOnboardingCheckpointAsync(string repositoryIdentity, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).ReadOnboardingCheckpointAsync(repositoryIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public Task SaveOnboardingCheckpointAsync(RepositoryIntelligenceCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        return GetStore(checkpoint.RepositoryIdentity).SaveOnboardingCheckpointAsync(checkpoint, cancellationToken);
    }

    /// <inheritdoc />
    public Task ReconcileIntelligenceObservationAsync(
        string repositoryIdentity, long checkpoint, IReadOnlyList<RepositoryMemorySupport> observations, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).ReconcileIntelligenceObservationAsync(repositoryIdentity, checkpoint, observations, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryWriteResult> AddAsync(
        string repositoryIdentity,
        RepositoryMemoryWrite write,
        TextEmbeddingModelDescriptor model,
        TextEmbeddingResult embedding,
        RepositoryMemoryOptions options,
        CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).AddAsync(repositoryIdentity, write, model, embedding, options, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryWriteResult> UpdateAsync(
        string repositoryIdentity,
        RepositoryMemoryId id,
        long expectedRevision,
        RepositoryMemoryWrite write,
        TextEmbeddingModelDescriptor? model,
        TextEmbeddingResult? embedding,
        RepositoryMemoryOptions options,
        CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).UpdateAsync(repositoryIdentity, id, expectedRevision, write, model, embedding, options, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryMemoryEntry?> RemoveAsync(string repositoryIdentity, RepositoryMemoryId id, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).RemoveAsync(repositoryIdentity, id, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RepositoryMemoryId>> EnforceCapacityAsync(string repositoryIdentity, RepositoryMemoryOptions options, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).EnforceCapacityAsync(repositoryIdentity, options, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> AttachEmbeddingAsync(
        string repositoryIdentity,
        RepositoryMemoryId id,
        long expectedRevision,
        string expectedContentHash,
        TextEmbeddingModelDescriptor model,
        TextEmbeddingResult embedding,
        CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).AttachEmbeddingAsync(repositoryIdentity, id, expectedRevision, expectedContentHash, model, embedding, cancellationToken);
    }

    /// <inheritdoc />
    public async Task RecordInclusionsAsync(string repositoryIdentity, RunId runId, IReadOnlyList<RepositoryMemoryInclusion> inclusions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inclusions);
        var binding = GetBinding(repositoryIdentity);
        if (_retentionOwner is not null && inclusions.Count > 0)
        {
            await _retentionOwner.RegisterMemoryInclusionStoreAsync(runId, binding.RepositoryRoot, binding.DatabasePath, cancellationToken);
        }

        await binding.Store.RecordInclusionsAsync(repositoryIdentity, runId, inclusions, cancellationToken);
    }

    /// <inheritdoc />
    public Task PruneInclusionsAsync(string repositoryIdentity, RunId runId, CancellationToken cancellationToken = default)
    {
        return GetStore(repositoryIdentity).PruneInclusionsAsync(repositoryIdentity, runId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<MemoryTermResolution> ResolveTermsAsync(
        RepositoryMemoryVocabularySnapshot snapshot, IReadOnlyList<string> queries, int maximumDistance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _ = GetBinding(snapshot.RepositoryIdentity);

        // Native lookup uses detached data, not the bound database. The initial store owns
        // bounded replaceable vocabularies across repository bindings and is disposed with this router.
        return _initialBinding.Store.ResolveTermsAsync(snapshot, queries, maximumDistance, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _initialBinding.Store.Dispose();
        _bindGate.Dispose();
    }

    private SqliteManagedRepositoryMemoryStore GetStore(string repositoryIdentity)
    {
        return GetBinding(repositoryIdentity).Store;
    }

    private Binding GetBinding(string repositoryIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryIdentity);
        var binding = Volatile.Read(ref _binding);
        if (binding.RepositoryIdentity != repositoryIdentity)
        {
            throw new InvalidOperationException("Memory operation belongs to a repository that is no longer bound.");
        }

        return binding;
    }

    private sealed record Binding(string RepositoryIdentity, string RepositoryRoot, string DatabasePath, string ConnectionString, SqliteManagedRepositoryMemoryStore Store, string? BackupPath);
}
