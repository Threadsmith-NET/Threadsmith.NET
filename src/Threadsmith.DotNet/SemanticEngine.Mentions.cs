namespace Threadsmith.DotNet;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Threadsmith.Core;

/// <content>Projects source declarations from existing semantic coverage for repository mentions.</content>
public sealed partial class SemanticEngine
{
    private const SymbolDisplayMiscellaneousOptions _mentionDisplayOptions = SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
        | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
        | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier;

    private static readonly SymbolDisplayFormat _mentionTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: _mentionDisplayOptions);

    private static readonly SymbolDisplayFormat _mentionMethodFormat = _mentionTypeFormat.WithMemberOptions(
        SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeExplicitInterface)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    private readonly Guid _mentionEngineId = Guid.NewGuid();
    private readonly MentionProjectionCache _mentionProjections = new();

    /// <summary>Reads source and progressive coverage metadata under the existing state lock.</summary>
    internal (Guid Engine, long Solution, long Generation) GetMentionVersion()
    {
        lock (_gate)
        {
            return _disposed == 0 && _solution is not null && _initialPublication.Task.IsCompletedSuccessfully && _compiledProjects.Count > 0
                ? (_mentionEngineId, _solutionGeneration, _generation)
                : default;
        }
    }

    /// <summary>Uses only current coverage and the existing bounded snapshot operation lifetime.</summary>
    internal Task<ImmutableArray<MentionType>> GetMentionTypesAsync(
        string repositoryPath,
        ImmutableHashSet<string> files,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Single-worker configurations have no spare compiler capacity for optional projection.
        if (files.Count == 0 || _resourceLimits.CompilationWorkers == 1)
        {
            return Task.FromResult(ImmutableArray<MentionType>.Empty);
        }

        // Capture immutable compiler state and copy mutable coverage under its owner lock.
        var repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        ImmutableHashSet<ProjectId> compiled;
        SemanticPreparationReceipt receipt;
        lock (_gate)
        {
            if (_disposed != 0 || _solution is null || !_initialPublication.Task.IsCompletedSuccessfully || _lastRequest is null || _compiledProjects.Count == 0
                || !StringComparerForCurrentPlatform().Equals(
                    repository,
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(_lastRequest.RepositoryPath))))
            {
                return Task.FromResult(ImmutableArray<MentionType>.Empty);
            }

            compiled = [.. _compiledProjects];
            receipt = new(_solution, _solutionGeneration);
        }

        // Queue projection without demanding compilation or holding the state lock.
        return RunPreparedQueryOperationAsync(
            receipt,
            token => _mentionProjections.GetAsync(
                receipt.Generation,
                repository,
                files,
                compiled,
                (missing, inner) => ProjectMentionTypesAsync(receipt.Solution, missing, repository, files, inner),
                token),
            background: true,
            queryDeadline: CancellationToken.None,
            cancellationToken);
    }

    /// <summary>Maps an immutable compiler snapshot to host-owned mention records.</summary>
    internal static async Task<ImmutableArray<MentionType>> ProjectMentionTypesAsync(
        Solution solution,
        IReadOnlySet<ProjectId> compiledProjects,
        string repositoryPath,
        IReadOnlySet<string> files,
        CancellationToken cancellationToken)
    {
        // Admit only ordinary source documents from projects with published compilation coverage.
        var result = ImmutableArray.CreateBuilder<MentionType>();
        foreach (var id in compiledProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (solution.GetProject(id) is not { } project)
            {
                continue;
            }

            var sources = new Dictionary<string, string>(StringComparerForCurrentPlatform());
            foreach (var document in project.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (document.FilePath is not { } path || !IsPathWithinRoot(path, repositoryPath))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(repositoryPath, path).Replace('\\', '/');
                if (relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && files.Contains(relative))
                {
                    sources[Path.GetFullPath(path)] = relative;
                }
            }

            if (sources.Count == 0 || await project.GetCompilationAsync(cancellationToken) is not { } compilation)
            {
                continue;
            }

            // Walk this assembly only. Nested types are distinct entries; dependencies are not traversed.
            var pending = new Stack<INamespaceOrTypeSymbol>();
            pending.Push(compilation.Assembly.GlobalNamespace);
            while (pending.TryPop(out var container))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (container is INamespaceSymbol space)
                {
                    foreach (var child in space.GetNamespaceMembers())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        pending.Push(child);
                    }
                }

                foreach (var child in container.GetTypeMembers())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pending.Push(child);
                }

                if (container is not INamedTypeSymbol type || type.IsImplicitlyDeclared
                    || GetMentionSourcePath(type, sources, cancellationToken) is not { } typePath)
                {
                    continue;
                }

                var methods = ProjectMentionMethods(type, sources, cancellationToken);
                result.Add(new(type.Name, type.ToDisplayString(_mentionTypeFormat), typePath, project.Name, methods));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return result.ToImmutable();
    }

    private static ImmutableArray<MentionMethod> ProjectMentionMethods(
        INamedTypeSymbol type,
        IReadOnlyDictionary<string, string> sources,
        CancellationToken cancellationToken)
    {
        // GetMembers includes all partial declarations, but does not include inherited or local methods.
        var methods = new HashSet<MentionMethod>();
        foreach (var member in type.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member is not IMethodSymbol method || method.IsImplicitlyDeclared
                || method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation))
            {
                continue;
            }

            // Roslyn can expose a partial method through its definition even when only its body is admitted.
            if (GetMentionSourcePath(method, sources, cancellationToken) is null
                && (method.PartialImplementationPart is not { } implementation
                    || GetMentionSourcePath(implementation, sources, cancellationToken) is null))
            {
                continue;
            }

            methods.Add(new(method.Name, method.ToDisplayString(_mentionMethodFormat)));
        }

        return
        [
            .. methods.OrderBy(method => method.Name, StringComparer.Ordinal)
                .ThenBy(method => method.Signature, StringComparer.Ordinal),
        ];
    }

    private static string? GetMentionSourcePath(
        ISymbol symbol,
        IReadOnlyDictionary<string, string> sources,
        CancellationToken cancellationToken)
    {
        // Choose one stable admitted path without reading syntax or retaining compiler symbols.
        string? selected = null;
        foreach (var declaration in symbol.DeclaringSyntaxReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = declaration.SyntaxTree.FilePath;
            if (!string.IsNullOrEmpty(path) && sources.TryGetValue(Path.GetFullPath(path), out var relative)
                && (selected is null || StringComparer.Ordinal.Compare(relative, selected) < 0))
            {
                selected = relative;
            }
        }

        return selected;
    }
}
