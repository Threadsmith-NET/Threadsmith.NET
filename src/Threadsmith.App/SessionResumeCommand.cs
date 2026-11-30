namespace Threadsmith.App;

using System.Text;
using Threadsmith.Core;

/// <summary>Formats a shell-safe relaunch command from host-owned session and launcher identities.</summary>
internal static class SessionResumeCommand
{
    /// <summary>Returns a copyable command, or null when no matching session or safe path is available.</summary>
    internal static string? Create(
        SessionCatalogEntry? session,
        string repositoryPath,
        string? solutionPath,
        string? processPath,
        string assemblyPath,
        bool windows,
        string databasePath,
        string artifactDirectory)
    {
        if (session is null || session.RepositoryIdentity != RepositoryIdentity.Create(repositoryPath))
        {
            return null;
        }

        var executable = processPath ?? "dotnet";
        var arguments = new List<string> { executable };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            arguments.Add(assemblyPath);
        }

        arguments.AddRange(["--tui", "--repository", repositoryPath]);
        if (!string.IsNullOrWhiteSpace(solutionPath))
        {
            arguments.AddRange(["--solution", solutionPath]);
        }

        // Persistence remains process-owned after /open; a fresh launch must use these same stores.
        arguments.AddRange([
            "--resume", session.SessionId.Value.ToString("D"),
            "--resume-database", databasePath,
            "--resume-artifacts", artifactDirectory,
        ]);
        if (arguments.Any(argument => string.IsNullOrWhiteSpace(argument) || argument.Any(char.IsControl)))
        {
            // Do not emit terminal controls or a command whose visible text differs from its arguments.
            return null;
        }

        return (windows ? "& " : string.Empty) + string.Join(' ', arguments.Select(argument => Quote(argument, windows)));
    }

    private static string Quote(string value, bool windows)
    {
        if (!windows)
        {
            return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        }

        // PowerShell accepts all five single-quote delimiters, including smart quotes.
        // Double the original character so decoding preserves the exact path.
        var escaped = new StringBuilder(value.Length + 2);
        escaped.Append('\'');
        foreach (var character in value)
        {
            escaped.Append(character);
            if (character is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
            {
                escaped.Append(character);
            }
        }

        return escaped.Append('\'').ToString();
    }
}
