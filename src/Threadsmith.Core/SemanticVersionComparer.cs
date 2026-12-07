namespace Threadsmith.Core;

/// <summary>Shared package version ordering used only after strict version validation.</summary>
public sealed class SemanticVersionComparer : IComparer<string>
{
    /// <summary>Gets the shared stateless comparer.</summary>
    public static SemanticVersionComparer Instance { get; } = new();

    /// <inheritdoc />
    public int Compare(string? left, string? right)
    {
        // Resolve reference equality and null ordering before parsing version components.
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return -1;
        }

        if (right is null)
        {
            return 1;
        }

        // Compare numeric major/minor/patch components before considering prerelease status.
        var leftParts = ParseCore(left);
        var rightParts = ParseCore(right);
        for (var index = 0; index < 3; index++)
        {
            var result = leftParts[index].CompareTo(rightParts[index]);
            if (result != 0)
            {
                return result;
            }
        }

        // Preserve native package ordering for equal cores and prerelease labels.
        var leftPrerelease = left.Contains('-', StringComparison.Ordinal);
        var rightPrerelease = right.Contains('-', StringComparison.Ordinal);
        if (leftPrerelease != rightPrerelease)
        {
            return leftPrerelease ? -1 : 1;
        }

        return string.CompareOrdinal(leftPrerelease ? left.Split('-', 2)[1] : string.Empty, rightPrerelease ? right.Split('-', 2)[1] : string.Empty);
    }

    private static int[] ParseCore(string version)
    {
        var core = version.Split('-', 2)[0];
        if (!Version.TryParse(core, out var parsed) || parsed.Revision >= 0)
        {
            throw new ArgumentException("Expected a major.minor or major.minor.patch version.", nameof(version));
        }

        return [parsed.Major, parsed.Minor, Math.Max(0, parsed.Build)];
    }
}
