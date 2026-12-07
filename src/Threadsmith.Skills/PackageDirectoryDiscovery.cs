namespace Threadsmith.Skills;

/// <summary>Shared bounded immediate-directory discovery without loading package assets.</summary>
internal static class PackageDirectoryDiscovery
{
    /// <summary>Bounds enumeration before sorting, including directories without manifests.</summary>
    internal static IReadOnlyList<string> Enumerate(string root, int maximumDirectories, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumDirectories);
        if (!Directory.Exists(root))
        {
            return [];
        }

        // Cap materialization before imposing deterministic order.
        var directories = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (directories.Count >= maximumDirectories)
            {
                throw new InvalidDataException("Package catalog exceeds its directory limit.");
            }

            directories.Add(directory);
        }

        directories.Sort(StringComparer.Ordinal);
        return directories;
    }
}
