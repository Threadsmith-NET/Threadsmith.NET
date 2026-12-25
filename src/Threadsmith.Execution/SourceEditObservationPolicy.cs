namespace Threadsmith.Execution;

using Threadsmith.Core;

/// <summary>Applies per-run file observations and formats named source-edit conflict recovery.</summary>
internal static class SourceEditObservationPolicy
{
    /// <summary>Rejects the entire proposal against the baseline captured after scope and path validation.</summary>
    internal static SourceEditReceipt? CheckBeforeStaging(
        ApplySourceEditCommand command,
        WorkspaceBaseline baseline,
        IReadOnlyCollection<string> paths,
        IPromptLoader prompts,
        bool allowsExternalEditPaths = false)
    {
        var observations = command.ObservedFileHashes;
        if (!command.RequireCurrentFileObservation && observations is not { Count: > 0 })
        {
            return null;
        }

        // Keep only the endpoint identities, not a second index of the entire workspace.
        var comparer = RepositoryPathPolicy.GetPathComparer(baseline.RepositoryPath);
        var endpoints = paths.ToHashSet(comparer);
        var current = baseline.Files.Where(file => endpoints.Contains(file.RelativePath))
            .ToDictionary(file => file.RelativePath, file => file.Sha256, comparer);
        if (FindStaleObservation(observations, current, paths) is { } stalePath)
        {
            return CreateRejection(prompts, command.EffectId, MutationSetId.New(), stalePath);
        }

        // Main agents retain their previous behavior for unread files.
        if (!command.RequireCurrentFileObservation)
        {
            return null;
        }

        // A destination or a semantic expansion is not an explicit existing source.
        foreach (var instruction in command.Instructions.Mutations)
        {
            var relativePath = instruction switch
            {
                ReplaceTextMutationProposal replace => replace.RelativePath,
                DeleteFileMutationProposal delete => delete.RelativePath,
                MoveFileMutationProposal move => move.RelativePath,
                _ => null,
            };
            if (relativePath is null)
            {
                continue;
            }

            var normalized = MutationMaterializer.NormalizeEndpoint(baseline.RepositoryPath, relativePath, allowsExternalEditPaths);
            if (current.ContainsKey(normalized) && observations?.ContainsKey(normalized) != true)
            {
                return CreateRejection(prompts, command.EffectId, MutationSetId.New(), normalized, missingRead: true);
            }
        }

        return null;
    }

    /// <summary>Finds an endpoint whose current identity differs from the requesting run's observation.</summary>
    internal static string? FindStaleObservation(
        IReadOnlyDictionary<string, string>? observedFileHashes,
        IReadOnlyDictionary<string, string> current,
        IEnumerable<string> endpoints)
    {
        if (observedFileHashes is null || observedFileHashes.Count == 0)
        {
            return null;
        }

        // Baseline promotion already captured these bytes; transaction preconditions check later disk changes.
        foreach (var relativePath in endpoints)
        {
            var normalized = relativePath.Replace('\\', '/');
            if (observedFileHashes.TryGetValue(normalized, out var observed)
                && (!current.TryGetValue(normalized, out var sha256)
                    || !string.Equals(sha256, observed, StringComparison.OrdinalIgnoreCase)))
            {
                return relativePath;
            }
        }

        return null;
    }

    /// <summary>Uses only a contained path from a verified workspace rejection, never raw error prose.</summary>
    internal static SourceEditReceipt CreateConflict(IPromptLoader prompts, string repositoryPath, Guid effectId, MutationSetId mutationSetId, ConflictReport report)
    {
        var path = report.Conflicts.Select(conflict => GetSafeRelativePath(repositoryPath, conflict.RelativePath))
            .FirstOrDefault(path => path is not null);
        return CreateRejection(prompts, effectId, mutationSetId, path);
    }

    /// <summary>Renders a verified rejection with the same target for the full and compact guidance.</summary>
    internal static SourceEditReceipt CreateRejection(IPromptLoader prompts, Guid effectId, MutationSetId mutationSetId, string? relativePath, bool missingRead = false)
    {
        var detail = prompts.Render(
            missingRead ? PromptFileNames.ToolSourceEditMissingRead : PromptFileNames.ToolSourceEditStaleRead,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RelativePath"] = relativePath ?? prompts.Get(PromptFileNames.ToolSourceEditTargetFallback),
            });
        var status = missingRead ? SourceEditStatus.NotApplied : SourceEditStatus.Conflict;
        return new(effectId, mutationSetId, status, [], detail) { RecoveryPath = relativePath };
    }

    private static string? GetSafeRelativePath(string repositoryPath, string reportedPath)
    {
        if (string.IsNullOrWhiteSpace(reportedPath) || reportedPath.Any(char.IsControl))
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(reportedPath.Replace('\\', '/'), repositoryPath);
            if (!RepositoryPathPolicy.TryNormalizeContainedPath(repositoryPath, fullPath, out _))
            {
                return null;
            }

            var relativePath = Path.GetRelativePath(repositoryPath, fullPath).Replace('\\', '/');
            return relativePath == "." ? null : relativePath;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
