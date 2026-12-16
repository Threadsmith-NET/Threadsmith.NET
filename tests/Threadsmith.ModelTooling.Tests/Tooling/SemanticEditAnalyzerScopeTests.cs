namespace Threadsmith.ModelTooling.Tests.Tooling;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Xunit;

/// <summary>Verifies source-only analyzer coverage reconstructed from edited paths after graph refresh.</summary>
public static class SemanticEditAnalyzerScopeTests
{
    /// <summary>External writer endpoints do not block or enter active-repository compiler analysis.</summary>
    [Fact]
    public static async Task External_endpoints_do_not_block_repository_compiler_admission()
    {
        // Arrange the real scope admission without loading MSBuild or starting compiler work.
        await using var events = new DomainEventStream();
        await using var engine = new SemanticEngine(events, NullLogger<SemanticEngine>.Instance, TestPromptLoader.Instance);
        var repository = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "threadsmith-analyzer-scope", "repo"));
        var external = Path.GetFullPath("../External.cs", repository);
        var snapshot = new MutationEffectSnapshot(MutationSetId.New(), [], [new(external, null, "external")]);

        // External-only source edits have no semantic inputs in this workspace; mixed batches retain internal admission.
        Assert.False(engine.HasSemanticInputs(repository, snapshot));
        Assert.True(engine.HasSemanticInputs(repository, snapshot with { Endpoints = [.. snapshot.Endpoints, new("Internal.cs", null, "internal")] }));
    }

    /// <summary>A shared editor configuration must not become an analyzable source document in any project.</summary>
    [Fact]
    public static void Configuration_only_endpoints_have_no_source_analyzer_scope()
    {
        // Arrange a shared configuration indexed under two evaluated project instances.
        using var workspace = new AdhocWorkspace();
        var path = Path.Combine(Path.GetTempPath(), "threadsmith-analyzer-scope", ".editorconfig");
        var solution = workspace.CurrentSolution;
        foreach (var name in new[] { "First", "Second" })
        {
            var project = ProjectId.CreateNewId();
            solution = solution.AddProject(project, name, name, LanguageNames.CSharp)
                .AddAnalyzerConfigDocument(DocumentId.CreateNewId(project), ".editorconfig", SourceText.From("root = true"), filePath: path);
        }

        // Act through the scope builder used by the graph-refresh continuation.
        var documents = SemanticEngine.GetEditAnalyzerDocumentIds(solution, [path]).ToArray();

        // Assert the raw path index reproduces the problematic non-source IDs, but the scope excludes them.
        Assert.Equal(2, solution.GetDocumentIdsWithFilePath(path).Length);
        Assert.Empty(documents);
    }

    /// <summary>Mixed endpoint and carried coverage retains every linked source owner, but not additional inputs.</summary>
    [Fact]
    public static void Mixed_paths_preserve_linked_sources_and_exclude_non_source_documents()
    {
        // Arrange both source and non-source .cs inputs so selection cannot rely on the extension.
        using var workspace = new AdhocWorkspace();
        var root = Path.Combine(Path.GetTempPath(), "threadsmith-analyzer-scope");
        var sourcePath = Path.Combine(root, "Shared.cs");
        var additionalPath = Path.Combine(root, "Additional.cs");
        var configPath = Path.Combine(root, ".editorconfig");
        var solution = workspace.CurrentSolution;
        var expected = new HashSet<DocumentId>();
        foreach (var name in new[] { "First", "Second" })
        {
            var project = ProjectId.CreateNewId();
            var source = DocumentId.CreateNewId(project);
            expected.Add(source);
            solution = solution.AddProject(project, name, name, LanguageNames.CSharp)
                .AddDocument(source, "Shared.cs", SourceText.From("class Shared {}"), filePath: sourcePath)
                .AddAdditionalDocument(DocumentId.CreateNewId(project), "Additional.cs", SourceText.From("not source"), filePath: additionalPath)
                .AddAnalyzerConfigDocument(DocumentId.CreateNewId(project), ".editorconfig", SourceText.From("root = true"), filePath: configPath);
        }

        // Act with configuration endpoints plus carried source and additional-document paths.
        var documents = SemanticEngine.GetEditAnalyzerDocumentIds(solution, [configPath, sourcePath, additionalPath]).ToArray();

        // Assert both project instances remain covered, with no non-source document IDs.
        Assert.Equal(expected.Count, documents.Length);
        Assert.True(expected.SetEquals(documents));
        Assert.All(documents, id => Assert.NotNull(solution.GetDocument(id)));
    }

    /// <summary>Coverage is rebuilt against current graph identities and drops removed paths.</summary>
    [Fact]
    public static void Replacement_graph_uses_current_source_ids_and_ignores_removed_paths()
    {
        // Arrange replacement graphs with fresh IDs and one removed source path.
        using var workspace = new AdhocWorkspace();
        var project = ProjectId.CreateNewId();
        var originalId = DocumentId.CreateNewId(project);
        var removedId = DocumentId.CreateNewId(project);
        var replacementId = DocumentId.CreateNewId(project);
        var root = Path.Combine(Path.GetTempPath(), "threadsmith-analyzer-scope");
        var retainedPath = Path.Combine(root, "Retained.cs");
        var removedPath = Path.Combine(root, "Removed.cs");
        var original = workspace.CurrentSolution.AddProject(project, "Owner", "Owner", LanguageNames.CSharp)
            .AddDocument(originalId, "Retained.cs", SourceText.From("class Retained {}"), filePath: retainedPath)
            .AddDocument(removedId, "Removed.cs", SourceText.From("class Removed {}"), filePath: removedPath);
        var replacement = original.RemoveDocument(originalId).RemoveDocument(removedId)
            .AddDocument(replacementId, "Retained.cs", SourceText.From("class Retained {}"), filePath: retainedPath);

        // Act against the replacement, never reusing IDs from the retired graph.
        var documents = SemanticEngine.GetEditAnalyzerDocumentIds(replacement, [retainedPath, removedPath]).ToArray();

        // Assert only the surviving source's current identity is eligible.
        Assert.Equal(replacementId, Assert.Single(documents));
    }
}
