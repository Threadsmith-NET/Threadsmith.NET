namespace Threadsmith.Core;

/// <summary>Applies invocation-local mutation ceilings in addition to ordinary repository policy.</summary>
public static class MutationPathScopePolicy
{
    /// <summary>Rejects endpoints outside the frozen scope or traversing links, without narrowing parent or inspection access.</summary>
    public static void ValidatePaths(MutationPathScope? scope, string repositoryPath, IEnumerable<string> paths)
    {
        if (scope is null)
        {
            return;
        }

        // Bind scope to its original repository before resolving either roots or endpoints.
        var repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        var caseContext = new RepositoryPathCaseContext(repository);
        if (!RepositoryPathPolicy.GetPathComparer(repository).Equals(repository, Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope.RepositoryPath)))
            || scope.AllowedRoots.IsDefaultOrEmpty)
        {
            throw new UnauthorizedAccessException("The operation has no mutation authority in this repository.");
        }

        var roots = scope.AllowedRoots.Select(root => Path.GetFullPath(root, repository)).ToArray();
        if (roots.Any(root => !RepositoryPathPolicy.ContainsPath(repository, root, caseContext: caseContext)))
        {
            throw new UnauthorizedAccessException("An assignment mutation root escapes its repository.");
        }

        // Check every materialized endpoint; never silently prune a rename or half of a move.
        foreach (var path in paths)
        {
            var destination = Path.GetFullPath(path, repository);
            if (!roots.Any(root => RepositoryPathPolicy.ContainsPath(root, destination, caseContext: caseContext)))
            {
                throw new UnauthorizedAccessException("The operation is outside the child assignment mutation scope.");
            }

            // A lexical child root cannot authorize a link that publishes into another assignment.
            ScopedFilePaths.RejectLinks(destination, repository, allowMissing: true, caseContext);
        }
    }
}
