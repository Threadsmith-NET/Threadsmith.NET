namespace Threadsmith.Tools;

using System.Security.Cryptography;
using Threadsmith.Core;

/// <summary>Records the full-file SHA-256 each agent run last observed, so writes planned from a stale read can be rejected.</summary>
/// <remarks>
/// One tracker lives in a primary operation's <see cref="ToolOperationScope"/>. Delegated children share it under their own
/// run identities, and it is discarded when the operation ends. Callers compare observations with current disk bytes, so
/// changes by other agents, processes, or editors are detected without watching the filesystem.
/// </remarks>
public sealed class FileReadTracker : IAsyncDisposable
{
    private static readonly object _scopeKey = typeof(FileReadTracker);
    private readonly Lock _gate = new();
    private readonly StringComparer _pathComparer;
    private readonly Dictionary<RunId, Dictionary<string, string>> _observed = [];
    private readonly Dictionary<string, SemaphoreSlim> _writeGates;
    private bool _disposed;

    private FileReadTracker(StringComparer pathComparer)
    {
        _pathComparer = pathComparer;
        _writeGates = new(pathComparer);
    }

    /// <summary>Gets the tracker shared by the invocation's primary operation, or null when the invocation has no operation scope.</summary>
    public static FileReadTracker? For(ToolInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.OperationScope?.GetOrCreate(
            _scopeKey,
            () => new FileReadTracker(RepositoryPathPolicy.GetPathComparer(context.RepositoryPath)));
    }

    /// <summary>Computes the lowercase hexadecimal SHA-256 of a file's current bytes.</summary>
    /// <returns>The digest, or null when the file does not exist.</returns>
    public static async Task<string?> ComputeSha256Async(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Records the complete-file digest that an agent run has just observed or authored.</summary>
    public void RecordObserved(RunId runId, string path, string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_observed.TryGetValue(runId, out var files))
            {
                files = new(_pathComparer);
                _observed.Add(runId, files);
            }

            files[Path.GetFullPath(path)] = sha256.ToLowerInvariant();
        }
    }

    /// <summary>Gets the digest an agent run last observed for a file, or null when it has not read the file.</summary>
    public string? GetObserved(RunId runId, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_gate)
        {
            return _observed.TryGetValue(runId, out var files) && files.TryGetValue(Path.GetFullPath(path), out var sha256)
                ? sha256
                : null;
        }
    }

    /// <summary>Removes an agent run's observation, for example after it deleted or moved the file.</summary>
    public void Forget(RunId runId, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_gate)
        {
            if (_observed.TryGetValue(runId, out var files))
            {
                files.Remove(Path.GetFullPath(path));
            }
        }
    }

    /// <summary>Serializes tracked writes to one path so a digest check and its publication cannot interleave with another tracked write.</summary>
    /// <returns>A lease that releases the path when disposed.</returns>
    public async Task<IDisposable> AcquireWriteAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SemaphoreSlim gate;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var key = Path.GetFullPath(path);
            if (!_writeGates.TryGetValue(key, out var existing))
            {
                existing = new SemaphoreSlim(1, 1);
                _writeGates.Add(key, existing);
            }

            gate = existing;
        }

        await gate.WaitAsync(cancellationToken);
        return new WriteLease(gate);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // In-flight writers still own their gates; only stop recording and drop operation-local state.
        lock (_gate)
        {
            _disposed = true;
            _observed.Clear();
            _writeGates.Clear();
        }

        return ValueTask.CompletedTask;
    }

    private sealed class WriteLease : IDisposable
    {
        private SemaphoreSlim? _gate;

        public WriteLease(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
        }
    }
}
