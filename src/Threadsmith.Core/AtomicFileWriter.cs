namespace Threadsmith.Core;

/// <summary>Publishes bounded file content after revalidating its destination.</summary>
public static class AtomicFileWriter
{
    /// <summary>Writes through a sibling temporary file, preserving existing content on failure.</summary>
    public static Task WriteAsync(string destination, ReadOnlyMemory<byte> bytes, bool overwrite, Action validate, CancellationToken cancellationToken = default) =>
        WriteAsync(destination, bytes, overwrite, validate, verifyBeforePublish: null, cancellationToken);

    /// <summary>Writes through a sibling temporary file, running an optional asynchronous check immediately before publication.</summary>
    /// <param name="destination">Destination file path.</param>
    /// <param name="bytes">Exact content to publish.</param>
    /// <param name="overwrite">Whether an existing destination may be replaced.</param>
    /// <param name="validate">Destination authority check, repeated at each publication boundary.</param>
    /// <param name="verifyBeforePublish">Optional final precondition; throwing leaves the destination unchanged.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task WriteAsync(
        string destination,
        ReadOnlyMemory<byte> bytes,
        bool overwrite,
        Action validate,
        Func<CancellationToken, Task>? verifyBeforePublish,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validate);
        validate();
        var parent = Path.GetDirectoryName(destination) ?? throw new InvalidOperationException("The destination needs a parent folder.");
        Directory.CreateDirectory(parent);
        validate();

        // Stage and flush sibling content, retaining cleanup ownership until publication completes.
        var temporary = Path.Combine(parent, $".threadsmith-write-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            // Revalidate the destination immediately before publishing the completed temporary file.
            cancellationToken.ThrowIfCancellationRequested();
            validate();
            if (verifyBeforePublish is not null)
            {
                await verifyBeforePublish(cancellationToken);
            }

            File.Move(temporary, destination, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
