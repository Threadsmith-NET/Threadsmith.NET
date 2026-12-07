namespace Threadsmith.Skills;

using Threadsmith.Core;

/// <summary>Shared inert package inventory checks for native skills and agents.</summary>
internal static class PackageAssetInventory
{
    /// <summary>Rejects undeclared files and links before traversing each bounded directory.</summary>
    internal static void Validate(string root, IReadOnlyList<SkillAssetMetadata> assets, string manifestName, CancellationToken cancellationToken)
    {
        var declared = assets.Select(asset => asset.Path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;

        // Walk explicitly so directory links cannot escape confinement or create recursive cycles.
        while (pending.TryPop(out var directory))
        {
            ScopedFilePaths.RejectLinks(directory, root, allowMissing: false);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++entries > 4096)
                {
                    throw new InvalidDataException("Package inventory exceeds its entry limit.");
                }

                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException("Package contains a link or reparse point.");
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                    continue;
                }

                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if (!declared.Contains(relative) && !relative.Equals(manifestName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Package contains undeclared file '{relative}'.");
                }
            }
        }
    }
}
