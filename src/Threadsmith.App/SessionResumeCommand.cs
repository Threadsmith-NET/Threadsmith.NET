namespace Threadsmith.App;

using System.Text;
using Threadsmith.Core;

/// <summary>Shell dialects supported by resume-command quoting.</summary>
internal enum ResumeShell
{
    Unknown,
    Cmd,
    PowerShell,
    Posix,
}

/// <summary>Formats a relaunch command for the selected shell dialect.</summary>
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
        => Create(session, repositoryPath, solutionPath, processPath, assemblyPath, windows ? ResumeShell.PowerShell : ResumeShell.Posix, databasePath, artifactDirectory);

    /// <summary>Returns a command in the requested dialect, or null when literal quoting is unsafe.</summary>
    internal static string? Create(
        SessionCatalogEntry? session,
        string repositoryPath,
        string? solutionPath,
        string? processPath,
        string assemblyPath,
        ResumeShell shell,
        string databasePath,
        string artifactDirectory)
    {
        // Emit a resume command only for a session belonging to this repository.
        if (session is null || session.RepositoryIdentity != RepositoryIdentity.Create(repositoryPath))
        {
            return null;
        }

        // Build the executable and repository/solution arguments for the relaunch.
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

        // Require a supported shell dialect before choosing its literal quoting strategy.
        if (shell == ResumeShell.Unknown)
        {
            return null;
        }

        if (shell == ResumeShell.Cmd)
        {
            // cmd expands % and (with delayed expansion) ! even inside quotes.
            // Reject unverified metacharacters and trailing slashes that alter native argv parsing.
            if (arguments.Any(argument => argument.EndsWith('\\') || argument.IndexOfAny(['"', '%', '!', '^']) >= 0))
            {
                return null;
            }

            return string.Join(' ', arguments.Select(argument => "\"" + argument + "\""));
        }

        // Use literal single-quote escaping for PowerShell and POSIX shell arguments.
        return (shell == ResumeShell.PowerShell ? "& " : string.Empty)
            + string.Join(' ', arguments.Select(argument => Quote(argument, shell)));
    }

    private static string Quote(string value, ResumeShell shell)
    {
        // POSIX quoting escapes embedded apostrophes by temporarily leaving the quoted string.
        if (shell != ResumeShell.PowerShell)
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
