namespace Threadsmith.DotNet;

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <content>Retains verified project state after an authoritative source-addition graph load.</content>
public sealed partial class SemanticEngine
{
    private readonly ConditionalWeakTable<MSBuildWorkspace, Dictionary<string, (long Length, DateTime LastWrite)>> _graphBinaryInputs = [];

    /// <summary>Reconciles only the admitted source batch; other differences require ordinary graph replacement.</summary>
    internal static async Task<Solution?> ReconcileSourceGraphAsync(
        Solution existing,
        Solution loaded,
        SemanticLoadRequest request,
        IReadOnlyList<SemanticDocumentRefresh> documents,
        IReadOnlySet<string>? verifiedBinaryPaths,
        CancellationToken cancellationToken)
    {
        var comparer = StringComparerForCurrentPlatform();
        var changes = documents.ToDictionary(document => document.Path, comparer);
        var existingByPath = existing.Projects.ToLookup(project => project.FilePath, comparer);
        var projectMap = new Dictionary<ProjectId, Project>();
        foreach (var project in loaded.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = existingByPath[project.FilePath].Where(candidate =>
                comparer.Equals(candidate.OutputFilePath, project.OutputFilePath)
                && candidate.Name == project.Name && candidate.Language == project.Language).ToArray();
            if (project.FilePath is null || matches.Length != 1 || projectMap.Values.Any(candidate => candidate.Id == matches[0].Id))
            {
                return null;
            }

            projectMap.Add(project.Id, matches[0]);
        }

        if (projectMap.Count != existing.ProjectIds.Count)
        {
            return null;
        }

        var replacement = existing;
        var matchedAdditions = new HashSet<string>(comparer);
        var matchedChanges = new HashSet<string>(comparer);
        var verifiedReferences = new HashSet<(PortableExecutableReference Previous, PortableExecutableReference Current)>();
        foreach (var project in loaded.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = projectMap[project.Id];
            if (project.ProjectReferences.Any(reference => !projectMap.ContainsKey(reference.ProjectId)))
            {
                return null;
            }

            foreach (var (prior, current) in previous.MetadataReferences.Zip(project.MetadataReferences))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (prior is PortableExecutableReference oldReference && current is PortableExecutableReference newReference
                    && !(oldReference.FilePath is { } file && comparer.Equals(file, newReference.FilePath) && verifiedBinaryPaths?.Contains(file) == true)
                    && verifiedReferences.Add((oldReference, newReference)) && oldReference.GetMetadataId() != newReference.GetMetadataId())
                {
                    using var oldMetadata = oldReference.GetMetadata();
                    using var newMetadata = newReference.GetMetadata();
                    if (oldMetadata is not AssemblyMetadata oldAssembly || newMetadata is not AssemblyMetadata newAssembly
                        || !oldAssembly.GetModules().Select(module => module.GetModuleVersionId()).SequenceEqual(newAssembly.GetModules().Select(module => module.GetModuleVersionId())))
                    {
                        return null;
                    }
                }
            }

            var info = ProjectInfo.Create(
                previous.Id,
                VersionStamp.Create(),
                project.Name,
                project.AssemblyName,
                project.Language,
                filePath: project.FilePath,
                outputFilePath: project.OutputFilePath,
                compilationOptions: project.CompilationOptions,
                parseOptions: project.ParseOptions,
                documents: project.Documents.Select(DocumentInfoForComparison),
                projectReferences: project.ProjectReferences.Select(reference => new ProjectReference(projectMap[reference.ProjectId].Id, reference.Aliases, reference.EmbedInteropTypes)),
                metadataReferences: project.MetadataReferences,
                analyzerReferences: project.AnalyzerReferences,
                additionalDocuments: project.AdditionalDocuments.Select(DocumentInfoForComparison))
                .WithAnalyzerConfigDocuments(project.AnalyzerConfigDocuments.Select(DocumentInfoForComparison));
            if (ApplyProjectCompilerOptions(replacement, previous, info, request) is not { } configured
                || ApplyProjectMembership(configured, previous, info, request, changes, matchedAdditions, cancellationToken) is not { } membership)
            {
                return null;
            }

            replacement = membership;
            var priorDocuments = previous.Documents.Cast<TextDocument>().Concat(previous.AdditionalDocuments).Concat(previous.AnalyzerConfigDocuments)
                .ToLookup(document => (document.GetType(), document.FilePath));
            foreach (var document in project.Documents.Cast<TextDocument>().Concat(project.AdditionalDocuments).Concat(project.AnalyzerConfigDocuments))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = await document.GetTextAsync(cancellationToken);
                if (document is Document && document.FilePath is { } path && changes.TryGetValue(path, out var change))
                {
                    if (!text.ContentEquals(SourceText.From(change.Text, System.Text.Encoding.UTF8)))
                    {
                        return null;
                    }

                    matchedChanges.Add(path);
                    foreach (var id in replacement.GetDocumentIdsWithFilePath(path))
                    {
                        replacement = replacement.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
                    }
                }
                else
                {
                    var prior = priorDocuments[(document.GetType(), document.FilePath)].ToArray();
                    if (prior.Length != 1 || !text.ContentEquals(await prior[0].GetTextAsync(cancellationToken)))
                    {
                        return null;
                    }
                }
            }
        }

        return matchedChanges.Count == changes.Count ? replacement : null;

        static DocumentInfo DocumentInfoForComparison(TextDocument document) => DocumentInfo.Create(
            document.Id,
            document.Name,
            document.Folders,
            document is Document source ? source.SourceCodeKind : SourceCodeKind.Regular,
            filePath: document.FilePath);
    }

    private async Task<SemanticLoadResult?> TryPublishSourceGraphAsync(
        MSBuildWorkspace loadedWorkspace,
        Solution loaded,
        SemanticLoadRequest request,
        IReadOnlyList<SemanticDocumentRefresh> documents,
        long ownership,
        bool hasWorkspaceFailures,
        CancellationToken cancellationToken)
    {
        Solution existing;
        IReadOnlySet<string> verifiedBinaryPaths;
        lock (_gate)
        {
            if (_solution is null || _projects.Count != _solution.ProjectIds.Count || _lastRequest != request
                || (hasWorkspaceFailures && !_preparationHasWorkspaceFailures)
                || _workspace is null || _workspace.Properties.Count != loadedWorkspace.Properties.Count
                || _workspace.Properties.Any(pair => !loadedWorkspace.Properties.TryGetValue(pair.Key, out var value) || value != pair.Value)
                || !_graphBinaryInputs.TryGetValue(_workspace, out var previousBinaries)
                || !_graphBinaryInputs.TryGetValue(loadedWorkspace, out var loadedBinaries)
                || previousBinaries.Count != loadedBinaries.Count
                || previousBinaries.Any(pair => !loadedBinaries.TryGetValue(pair.Key, out var current) || current != pair.Value))
            {
                return null;
            }

            existing = _solution;
            verifiedBinaryPaths = loadedBinaries.Keys.ToHashSet(StringComparerForCurrentPlatform());
        }

        Solution? replacement;
        try
        {
            replacement = await RunNonCooperativeAsync(
                token => ReconcileSourceGraphAsync(existing, loaded, request, documents, verifiedBinaryPaths, token),
                sourceSolution: existing,
                cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException)
        {
            _logger.LogDebug(exception, "Reference metadata could not be verified for source-addition graph reuse");
            return null;
        }

        if (replacement is null)
        {
            _logger.LogDebug("Source-addition graph configuration changed; replacing the semantic graph");
            return null;
        }

        _resolvedImportBaselines.TryGetValue(loadedWorkspace, out var inputs);

        // Source order and configuration changes outside the added file's owner also
        // belong in committed diagnostic coverage after graph reconciliation.
        var changedProjects = replacement.GetChanges(existing).GetProjectChanges()
            .Select(change => change.ProjectId).ToImmutableArray();
        var addition = new ProjectSourceAddition(
            ownership,
            existing,
            replacement,
            inputs,
            GetRefreshDocumentPaths(replacement.Projects.SelectMany(project => project.Documents), request, cancellationToken),
            changedProjects,
            GraphVerified: true);
        var result = await RefreshDocumentsCoreAsync([], addition, ownership, cancellationToken);
        _logger.LogDebug("Reconciled source-addition graph while retaining {RetainedProjectCount} project identities", replacement.ProjectIds.Count);
        return result;
    }

    private void CaptureGraphBinaryInputs(MSBuildWorkspace workspace, Solution solution, CancellationToken cancellationToken)
    {
        try
        {
            var inputs = new Dictionary<string, (long Length, DateTime LastWrite)>(StringComparerForCurrentPlatform());
            var analyzers = solution.Projects.SelectMany(project => project.AnalyzerReferences).Select(reference => reference.FullPath).ToArray();
            if (analyzers.Any(path => path is null))
            {
                return;
            }

            // Capture file metadata once per published graph. Reopening every unchanged
            // DLL can dominate refresh time on machines with real-time content scanning.
            var paths = analyzers.OfType<string>().Concat(solution.Projects.SelectMany(project => project.MetadataReferences)
                .OfType<PortableExecutableReference>().Select(reference => reference.FilePath).OfType<string>());
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (path is null || !Path.IsPathFullyQualified(path))
                {
                    return;
                }

                if (!inputs.ContainsKey(path))
                {
                    var file = new FileInfo(path);
                    inputs.Add(path, (file.Length, file.LastWriteTimeUtc));
                }
            }

            _graphBinaryInputs.AddOrUpdate(workspace, inputs);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Binary input identities could not be captured for source-addition graph reuse");
        }
    }
}
