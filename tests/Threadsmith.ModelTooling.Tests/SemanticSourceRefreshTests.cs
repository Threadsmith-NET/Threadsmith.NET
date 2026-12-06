namespace Threadsmith.ModelTooling.Tests;

using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Xunit;

/// <summary>Exercises refresh decisions using in-memory project data without loading or building a solution.</summary>
public static class SemanticSourceRefreshTests
{
    /// <summary>A graph reload may supply fresh IDs without invalidating unrelated project state.</summary>
    [Fact]
    public static async Task Source_addition_retains_project_and_unchanged_document_identities()
    {
        using var originalWorkspace = new AdhocWorkspace();
        using var loadedWorkspace = new AdhocWorkspace();
        var original = CreateSolution(originalWorkspace, includeAddition: false);
        var loaded = CreateSolution(loadedWorkspace, includeAddition: true);
        var owner = original.Projects.Single(project => project.Name == "Owner");
        var consumer = original.Projects.Single(project => project.Name == "Consumer");

        var result = await SemanticEngine.ReconcileSourceGraphAsync(original, loaded, Request(), [Addition()], null, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(original.ProjectIds, result.ProjectIds);
        Assert.Equal(owner.Id, Assert.Single(result.GetDocumentIdsWithFilePath(Addition().Path)).ProjectId);
        Assert.Same(await consumer.Documents.Single().GetTextAsync(TestContext.Current.CancellationToken), await result.GetDocument(consumer.DocumentIds.Single())!.GetTextAsync(TestContext.Current.CancellationToken));
        Assert.Same(await owner.Documents.Single().GetTextAsync(TestContext.Current.CancellationToken), await result.GetDocument(owner.DocumentIds.Single())!.GetTextAsync(TestContext.Current.CancellationToken));
        Assert.Equal(owner.Id, Assert.Single(result.GetChanges(original).GetProjectChanges()).ProjectId);
        Assert.Equal(owner.Id, Assert.Single(result.GetProject(consumer.Id)!.ProjectReferences).ProjectId);
    }

    /// <summary>Evidence outside the admitted source batch cannot silently reuse the old graph.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static async Task Unadmitted_document_or_reference_change_requires_graph_replacement(bool changeDocument)
    {
        using var originalWorkspace = new AdhocWorkspace();
        using var loadedWorkspace = new AdhocWorkspace();
        var original = CreateSolution(originalWorkspace, includeAddition: false);
        var loaded = CreateSolution(loadedWorkspace, includeAddition: true);
        var consumer = loaded.Projects.Single(project => project.Name == "Consumer");
        loaded = changeDocument
            ? loaded.WithDocumentText(consumer.DocumentIds.Single(), SourceText.From("class UnexpectedChange {}"))
            : loaded.WithProjectReferences(consumer.Id, []);

        var result = await SemanticEngine.ReconcileSourceGraphAsync(original, loaded, Request(), [Addition()], null, TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    /// <summary>Ignored generated files are still authoritative compiler inputs.</summary>
    [Fact]
    public static async Task Changed_generated_input_requires_graph_replacement()
    {
        using var originalWorkspace = new AdhocWorkspace();
        using var loadedWorkspace = new AdhocWorkspace();
        var original = CreateSolution(originalWorkspace, includeAddition: false);
        var loaded = CreateSolution(loadedWorkspace, includeAddition: true);
        var originalOwner = original.Projects.Single(project => project.Name == "Owner");
        var loadedOwner = loaded.Projects.Single(project => project.Name == "Owner");
        var generated = Path.Combine(Root, "Owner", "obj", "Generated.g.cs");
        original = original.AddDocument(DocumentId.CreateNewId(originalOwner.Id), "Generated.g.cs", SourceText.From("class Before {}"), filePath: generated);
        loaded = loaded.AddDocument(DocumentId.CreateNewId(loadedOwner.Id), "Generated.g.cs", SourceText.From("class After {}"), filePath: generated);

        Assert.Null(await SemanticEngine.ReconcileSourceGraphAsync(original, loaded, Request(), [Addition()], null, TestContext.Current.CancellationToken));
    }

    /// <summary>Verified option changes in a non-owner remain observable to dependent analysis.</summary>
    [Fact]
    public static async Task Verified_option_changes_are_published_with_source_membership()
    {
        using var originalWorkspace = new AdhocWorkspace();
        using var loadedWorkspace = new AdhocWorkspace();
        var original = CreateSolution(originalWorkspace, includeAddition: false);
        var loaded = CreateSolution(loadedWorkspace, includeAddition: true);
        var consumer = loaded.Projects.Single(project => project.Name == "Consumer");
        loaded = loaded.WithProjectParseOptions(consumer.Id, new CSharpParseOptions(preprocessorSymbols: ["SOURCE_ADDED"]));

        var result = await SemanticEngine.ReconcileSourceGraphAsync(original, loaded, Request(), [Addition()], null, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Contains("SOURCE_ADDED", Assert.IsType<CSharpParseOptions>(result.Projects.Single(project => project.Name == "Consumer").ParseOptions).PreprocessorSymbolNames);
        Assert.Equal(2, result.GetChanges(original).GetProjectChanges().Count());
    }

    /// <summary>Fresh reference objects may share an image, but a replacement DLL at the same path cannot reuse old state.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task Reference_module_identity_controls_reuse(bool replaceBinary)
    {
        using var originalWorkspace = new AdhocWorkspace();
        using var loadedWorkspace = new AdhocWorkspace();
        var original = CreateSolution(originalWorkspace, includeAddition: false);
        var loaded = CreateSolution(loadedWorkspace, includeAddition: true);
        var originalOwner = original.Projects.Single(project => project.Name == "Owner");
        var loadedOwner = loaded.Projects.Single(project => project.Name == "Owner");
        var module = Guid.NewGuid();
        original = original.AddMetadataReference(originalOwner.Id, Reference(module));
        loaded = loaded.AddMetadataReference(loadedOwner.Id, Reference(replaceBinary ? Guid.NewGuid() : module));

        var result = await SemanticEngine.ReconcileSourceGraphAsync(original, loaded, Request(), [Addition()], null, TestContext.Current.CancellationToken);

        Assert.Equal(replaceBinary, result is null);
    }

    /// <summary>Existence checks need no content access and preserve policy rejection.</summary>
    [Fact]
    public static void Existence_capture_records_external_metadata_and_rechecks_changed_state()
    {
        var external = Path.Combine(Path.GetTempPath(), "packages", "native.dll");
        var reads = 0;
        var before = SemanticEngine.CaptureImportExistsStates(
            [external, external],
            _ => false,
            _ =>
            {
                reads++;
                return false;
            },
            TestContext.Current.CancellationToken);
        var after = SemanticEngine.CaptureImportExistsStates([external], _ => false, _ => true, TestContext.Current.CancellationToken);

        Assert.Single(before);
        Assert.Equal(1, reads);
        Assert.False(before[external]);
        Assert.True(after[external]);
        Assert.Throws<InvalidOperationException>(() => SemanticEngine.CaptureImportExistsStates(
            [external], _ => true, _ => false, TestContext.Current.CancellationToken));
    }

    /// <summary>Only known pure string calls avoid conservative graph evaluation.</summary>
    [Fact]
    public static void Pure_string_properties_do_not_hide_untracked_dependencies()
    {
        Assert.False(MSBuildSourceExpression.HasOpaqueDependency("$(MSBuildProjectName.StartsWith('Spike.')) and $(MSBuildProjectName.EndsWith('.Tests'))"));
        Assert.False(MSBuildSourceExpression.HasOpaqueDependency("$(Name.Replace('.', '_'))-$(Configuration)-$(Name.ToLowerInvariant())"));
        Assert.True(MSBuildSourceExpression.HasOpaqueDependency("$([System.IO.File]::ReadAllText('source.cs'))"));
        Assert.True(MSBuildSourceExpression.HasOpaqueDependency("$(Name.StartsWith('$([System.IO.File]::ReadAllText(x))'))"));
        Assert.True(MSBuildSourceExpression.HasOpaqueDependency("@(Compile->Count())"));
        Assert.True(MSBuildSourceExpression.HasOpaqueDependency("$(Name.UnknownMethod())"));
        Assert.True(MSBuildSourceExpression.HasOpaqueDependency("$(Name.StartsWith('unfinished')"));
    }

    private static string Root => Path.Combine(Path.GetTempPath(), "threadsmith-in-memory-source-refresh");

    private static SemanticLoadRequest Request() => new(SessionId.New(), WorkspaceId.New(), Root, Path.Combine(Root, "Test.sln"), RepositoryTrustLevel.TrustedBuild);

    private static SemanticDocumentRefresh Addition() => new(Path.Combine(Root, "Owner", "Added.cs"), "class Added {}", "unused-by-graph-reconciliation");

    private static PortableExecutableReference Reference(Guid module)
    {
        // Minimal metadata only: no compiler invocation, framework assembly reads, or disk files.
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Dependency.dll"), metadata.GetOrAddGuid(module), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Dependency"), new Version(1, 0), default, default, default, default);
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
        return MetadataReference.CreateFromImage(image.ToImmutableArray(), filePath: Path.Combine(Root, "Dependency.dll"));
    }

    private static Solution CreateSolution(AdhocWorkspace workspace, bool includeAddition)
    {
        var solution = workspace.CurrentSolution;
        var owner = ProjectId.CreateNewId();
        var consumer = ProjectId.CreateNewId();
        foreach (var (id, name) in new[] { (owner, "Owner"), (consumer, "Consumer") })
        {
            solution = solution.AddProject(ProjectInfo.Create(
                id,
                VersionStamp.Create(),
                name,
                name,
                LanguageNames.CSharp,
                filePath: Path.Combine(Root, name, name + ".csproj"),
                outputFilePath: Path.Combine(Root, name, name + ".dll"),
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                parseOptions: new CSharpParseOptions()));
            solution = solution.AddDocument(DocumentId.CreateNewId(id), "Existing.cs", SourceText.From("class Existing {}"), filePath: Path.Combine(Root, name, "Existing.cs"));
        }

        solution = solution.AddProjectReference(consumer, new ProjectReference(owner));
        return includeAddition
            ? solution.AddDocument(DocumentId.CreateNewId(owner), "Added.cs", SourceText.From(Addition().Text), filePath: Addition().Path)
            : solution;
    }
}
