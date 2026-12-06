namespace Threadsmith.DotNet;

using System.Text.RegularExpressions;

/// <summary>Recognizes property-only string operations without treating filesystem functions as pure.</summary>
internal static partial class MSBuildSourceExpression
{
    /// <summary>Returns whether expression evaluation can depend on untracked items, files, or functions.</summary>
    internal static bool HasOpaqueDependency(string expression)
    {
        if (expression.Contains("@(", StringComparison.Ordinal))
        {
            return true;
        }

        for (var remaining = expression.AsSpan(); !remaining.IsEmpty;)
        {
            var start = remaining.IndexOf("$(", StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            remaining = remaining[start..];
            var match = PureProperty().EnumerateMatches(remaining);
            if (!match.MoveNext())
            {
                return true;
            }

            remaining = remaining[match.Current.Length..];
        }

        return false;
    }

    // Deliberately admit only simple properties and string methods with literal
    // arguments. Static calls, nested expressions, item transforms and unfamiliar
    // methods still require authoritative graph evaluation. NonBacktracking keeps
    // classification bounded even for malformed repository-supplied expressions.
    [GeneratedRegex("^\\$\\([A-Za-z_][A-Za-z0-9_]*(?:\\.(?:StartsWith|EndsWith|Contains|Equals|Replace|ToLowerInvariant|ToUpperInvariant|Trim|TrimStart|TrimEnd)\\((?:[ ]*(?:'[^'$@()]*'|\"[^\"$@()]*\")[ ]*(?:,[ ]*(?:'[^'$@()]*'|\"[^\"$@()]*\")[ ]*)*)?\\))?\\)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PureProperty();
}
