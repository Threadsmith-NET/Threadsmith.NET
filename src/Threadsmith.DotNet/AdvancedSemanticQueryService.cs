namespace Threadsmith.DotNet;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Threadsmith.Core;

/// <summary>Runs bounded advanced C# queries against snapshots from the existing semantic workspace.</summary>
public sealed class AdvancedSemanticQueryService : IAdvancedSemanticQueryService, ICodeExploreService
{
    private const int NaturalLanguageNameSegmentBaseScore = 160;
    private const int NaturalLanguageNameSegmentConceptScore = 40;
    private const int NaturalLanguagePrimaryNameSegmentConceptScore = 20;
    private const int NaturalLanguageMaximumNameSegmentCoverageScore = 40;
    private const int NaturalLanguageRareNameSegmentScore = 120;
    private const int NaturalLanguageDefaultCoLocationBoost = 60;
    private const int NaturalLanguageToolIntentCoLocationBoost = 10;
    private const int NaturalLanguageCoLocationConceptBoost = 20;
    private const int NaturalLanguageDefaultGraphBoost = 260;
    private const int MaximumSourceClusterGapLines = 8;
    private const int ToolIntentMaximumSelectedPerType = 1;
    private const int ToolIntentMaximumSelectedPerFile = 3;
    private const int SurveyIntentMaximumSelectedPerType = 3;
    private const int SurveyIntentMaximumSelectedPerFile = 5;
    private const int MinimumDedupSourceCharacters = 256;
    private const int MaximumCodeExploreScaleProjects = 121;
    private const int MaximumCodeExploreScaleDocuments = 2_501;
    private const string NaturalLanguageAnchorSourceReason = "Stable symbol id declaration source.";
    private const string NaturalLanguageCompanionSourceReason = "Selected as relevant source context in an admitted natural-language file.";
    private const string AppSettingsArtifactStem = "appsettings";
    private const string GlobalNamespaceAlias = "global::";
    private const string CallHierarchyToolFamily = "call_hierarchy";
    private const string CodeExploreToolFamily = "code_explore";
    private const string CSharpPatternSearchToolFamily = "csharp_pattern_search";
    private const string FindImplementationsToolFamily = "find_implementations";
    private const string FindReferencesToolFamily = "find_references";
    private const string FindSymbolToolFamily = "find_symbol";
    private const string GeneratedCodeQueryToolFamily = "generated_code_query";
    private const string GeneratedCodeToolFamily = "generated_code";
    private const string SymbolImpactToolFamily = "symbol_impact";

    private static readonly HashSet<string> TestPathSegments = new(
        [
            "__tests__",
            "spec",
            "specs",
            "test",
            "testing",
            "testlib",
            "tests",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly string[] TestNameSuffixes =
    [
        "TestCase",
        "Tests",
        "Tester",
        "Test",
        "Specs",
        "Spec",
    ];

    private static readonly HashSet<string> TestNameTokens = new(
        [
            "spec",
            "specs",
            "test",
            "tests",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ArtifactFocusTerms = new(
        [
            "additionaldocument",
            "additionaldocuments",
            "additionalfile",
            "additionalfiles",
            "analyzerconfig",
            "artifact",
            "artifacts",
            "configuration",
            "configurations",
            "config",
            "prompt",
            "prompts",
            "resource",
            "resources",
            "schema",
            "schemas",
            "template",
            "templates",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ArtifactFocusQualifierTerms = new(
        ["artifact", "artifacts", "doc", "docs", "document", "documents", "documentation", "file", "files", "item", "items", "metadata"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ArtifactFocusContextTerms = new(
        ["additional", "analyzer", "markdown", "project", "text"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ArtifactFocusExtensions = new(
        [
            "config",
            "csproj",
            "editorconfig",
            "fsproj",
            "globalconfig",
            "gql",
            "graphql",
            "handlebars",
            "http",
            "json",
            "jsonc",
            "liquid",
            "markdown",
            "md",
            "mustache",
            "prompt",
            "prompty",
            "props",
            "rest",
            "resx",
            "ruleset",
            "schema",
            "scriban",
            "targets",
            "template",
            "tmpl",
            "txt",
            "vbproj",
            "xml",
            "yaml",
            "yml",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AmbiguousArtifactFocusExtensions = new(
        ["config", "json", "xml"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ConventionalJsonArtifactStems = new(
        ["global", "launchsettings", "package", "packages.lock"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ConventionalConfigArtifactStems = new(
        ["app", "nuget", "packages", "web"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> PromptContextTerms = new(
        ["prompt", "template", "message", "systemmessage", "markdown", "render", "completion"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ConfigurationContextTerms = new(
        ["configuration", "config", "options", "setting", "settings", "appsettings", "section", "getsection", "getvalue"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ProjectItemElementNames = new(
        ["AdditionalFiles", "AdditionalFile", "Content", "None", "EditorConfigFiles", "AnalyzerConfigFiles"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ProjectResourceElementNames = new(
        ["EmbeddedResource", "Resource"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> NaturalLanguageStopWords = new(
        ["a", "an", "and", "are", "as", "at", "be", "been", "being", "by", "can", "could", "did", "do", "does", "for", "from", "has", "have", "how", "i", "in", "into", "is", "it", "its", "me", "of", "on", "or", "please", "show", "that", "the", "their", "this", "through", "to", "was", "were", "what", "when", "where", "which", "who", "why", "with", "without"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> NaturalLanguageRetrievalStopWords = new(
        [
            "all", "also", "answer", "called", "class", "code", "describe", "done", "each", "every",
            "everywhere", "explain", "file", "files", "found", "function", "functions", "give", "just",
            "list", "made", "method", "methods", "more", "question", "some", "tell", "than", "then",
            "tool", "tools", "type", "types", "use", "used", "uses", "using", "work", "works",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ToolCapabilityIntentTerms = new(
        ["agentic", "capability", "capabilities", "compiler", "efficient", "efficiency", "explain", "semantic", "semantics", "tool", "tools", "workflow", "workflows"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ToolLifecycleIntentTerms = new(
        ["available", "availability", "bootstrap", "compose", "composition", "expose", "exposed", "register", "registered", "registration", "startup", "wire", "wired", "wiring"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ToolCompositionContextTerms = new(
        ["agentic", "capability", "capabilities", "semantic", "semantics", "tools", "workflow", "workflows"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SemanticToolIdentityTerms = new(
        [
            "call", "code", "csharp", "explore", "find", "generated", "hierarchy", "implementation",
            "implementations", "impact", "pattern", "query", "reference", "references", "search", "symbol",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> SemanticToolIdFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        [CallHierarchyToolFamily] = CallHierarchyToolFamily,
        [CodeExploreToolFamily] = CodeExploreToolFamily,
        [CSharpPatternSearchToolFamily] = CSharpPatternSearchToolFamily,
        [FindImplementationsToolFamily] = FindImplementationsToolFamily,
        [FindReferencesToolFamily] = FindReferencesToolFamily,
        [FindSymbolToolFamily] = FindSymbolToolFamily,
        [GeneratedCodeQueryToolFamily] = GeneratedCodeToolFamily,
        [SymbolImpactToolFamily] = SymbolImpactToolFamily,
    };

    private static readonly string[] ToolCapabilitySurveyFamilies =
    [
        CodeExploreToolFamily,
        FindSymbolToolFamily,
        FindReferencesToolFamily,
        FindImplementationsToolFamily,
        SymbolImpactToolFamily,
        CallHierarchyToolFamily,
    ];

    private static readonly string[] IndexedToolCapabilityFamilies =
    [
        .. ToolCapabilitySurveyFamilies,
        CSharpPatternSearchToolFamily,
        GeneratedCodeToolFamily,
    ];

    private readonly Lock _catalogGate = new();
    private readonly Dictionary<string, CodeExploreDeclarationCatalog> _codeExploreCatalogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SharedCodeExploreBuild<CodeExploreDeclarationCatalog>> _codeExploreCatalogBuilds = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, long> _latestCodeExploreCatalogGenerations = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _naturalLanguageGraphNeighbors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SharedCodeExploreBuild<IReadOnlyList<string>>> _naturalLanguageGraphBuilds = new(StringComparer.Ordinal);
    private readonly SemanticResourceLimits _resourceLimits;
    private readonly CodeExploreOptions _options;
    private readonly IPromptLoader _prompts;
    private readonly SemanticEngineRegistry _registry;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="AdvancedSemanticQueryService"/> class.</summary>
    public AdvancedSemanticQueryService(SemanticEngineRegistry registry, IPromptLoader prompts, CodeExploreOptions? options = null, SemanticResourceLimits? resourceLimits = null, TimeProvider? timeProvider = null)
    {
        // Validate dependencies before capturing query limits and shared services.
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(prompts);
        _options = (options ?? new CodeExploreOptions()).Resolve();
        _resourceLimits = resourceLimits ?? new();
        _resourceLimits.Validate();
        _registry = registry;
        _prompts = prompts;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<CallHierarchyResult> QueryCallHierarchyAsync(
        WorkspaceId workspaceId,
        CallHierarchyRequest request,
        CancellationToken cancellationToken = default)
    {
        // Bind graph traversal to one snapshot and one query deadline.
        ArgumentNullException.ThrowIfNull(request);
        ValidateSymbolId(request.SymbolId);
        ValidateLimits(request.Limits);
        var engine = _registry.GetEngine(workspaceId);
        using var timeout = new QueryTimeout(request.Limits.TimeoutMilliseconds, _timeProvider, cancellationToken);
        var snapshot = engine.CaptureAdvancedSnapshot();
        try
        {
            var preparedSolution = await engine.EnsurePreparedAsync(null, "call-hierarchy", requireSuccess: true, timeout.Token);
            snapshot = engine.CaptureAdvancedSnapshot(preparedSolution);
            return await engine.RunSnapshotQueryAsync<CallHierarchyResult>(
                snapshot.Solution,
                async token =>
                {
                    // Retain a bounded traversal frontier and deduplicate expanded symbols.
                    var nodes = new Dictionary<string, CallHierarchyNode>(StringComparer.Ordinal);
                    var edges = new List<CallHierarchyEdge>();
                    var pending = new Queue<(ISymbol Symbol, int Depth)>();
                    var expanded = new HashSet<string>(StringComparer.Ordinal);

                    var depthReached = false;
                    var nodeReached = false;
                    var edgeReached = false;
                    var timeReached = false;

                    // Traverse from the selected root while retaining partial results on timeout.
                    try
                    {
                        var root = await ResolveSymbolAsync(snapshot.Solution, request.SymbolId, token);
                        var projection = new SemanticSourceProjection(snapshot.Solution, token);
                        AddNode(nodes, root, 0, snapshot, projection);
                        pending.Enqueue((root, 0));

                        // Expand queued calls within the graph limits.
                        while (pending.Count > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            (var symbol, var depth) = pending.Dequeue();

                            var symbolId = CreateIdentity(symbol).Id;

                            // Skip symbols that were already expanded.
                            if (!expanded.Add(symbolId))
                            {
                                continue;
                            }

                            // Stop expansion beyond the requested depth.
                            if (depth > request.Limits.MaximumDepth)
                            {
                                depthReached = true;
                                continue;
                            }

                            // Collect only the call directions requested by the caller.
                            var discovered = new List<(ISymbol Caller, ISymbol Callee, Location? Site)>();

                            // Find source callers when incoming calls are requested.
                            if (request.Direction is CallHierarchyDirection.Incoming or CallHierarchyDirection.Both)
                            {
                                var callers = await SymbolFinder.FindCallersAsync(
                                    symbol,
                                    snapshot.Solution,
                                    token);
                                discovered.AddRange(callers.SelectMany(
                                    caller => caller.Locations.DefaultIfEmpty(),
                                    (caller, location) => (caller.CallingSymbol, symbol, location)));
                            }

                            // Find callees when outgoing calls are requested.
                            if (request.Direction is CallHierarchyDirection.Outgoing or CallHierarchyDirection.Both)
                            {
                                discovered.AddRange(await FindOutgoingAsync(symbol, snapshot.Solution, token));
                            }

                            // Admit edges in stable order without exceeding graph capacity.
                            foreach ((var caller, var callee, var site) in discovered
                                .OrderBy(item => CreateIdentity(item.Caller).Id, StringComparer.Ordinal)
                                .ThenBy(item => CreateIdentity(item.Callee).Id, StringComparer.Ordinal)
                                .ThenBy(item => item.Site?.SourceSpan.Start ?? -1))
                            {
                                // Stop before the graph exceeds its edge limit.
                                if (edges.Count >= request.Limits.MaximumEdges)
                                {
                                    edgeReached = true;
                                    break;
                                }

                                // Check both endpoints before retaining source or traversal work.
                                var callerId = CreateIdentity(caller).Id;
                                var calleeId = CreateIdentity(callee).Id;
                                var traversedEndpoint = callerId == symbolId ? callee : caller;
                                var traversedEndpointId = CreateIdentity(traversedEndpoint).Id;
                                var cycle = expanded.Contains(traversedEndpointId);
                                ISymbol[] endpoints = [caller, callee];
                                ISymbol[] missingEndpoints = [.. endpoints
                                    .Where(endpoint => !nodes.ContainsKey(CreateIdentity(endpoint).Id))
                                    .Distinct(SymbolEqualityComparer.Default)];

                                // Admit both endpoints only when node capacity is available.
                                if (nodes.Count + missingEndpoints.Length > request.Limits.MaximumNodes)
                                {
                                    nodeReached = true;
                                    break;
                                }

                                // Project call evidence and queue the next eligible endpoint.
                                var callSite = site is null
                                    ? null
                                    : await CreateLocationAsync(snapshot, projection, site, token);

                                // Retain each new endpoint in the graph.
                                foreach (var endpoint in missingEndpoints)
                                {
                                    AddNode(nodes, endpoint, depth + 1, snapshot, projection);
                                }

                                edges.Add(new CallHierarchyEdge(
                                    callerId,
                                    calleeId,
                                    ClassifyDispatch(callee),
                                    callSite,
                                    IsAmbiguousDispatch(callee),
                                    cycle));

                                // Queue new endpoints while traversal depth remains available.
                                if (depth < request.Limits.MaximumDepth && !expanded.Contains(traversedEndpointId))
                                {
                                    pending.Enqueue((traversedEndpoint, depth + 1));
                                }

                                // Record when further traversal would exceed the depth limit.
                                else if (depth >= request.Limits.MaximumDepth)
                                {
                                    depthReached = true;
                                }
                            }

                            // Stop traversal when graph capacity is exhausted.
                            if (edgeReached || nodeReached)
                            {
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                    {
                        timeReached = true;
                    }

                    // Publish only current evidence with all reached traversal bounds.
                    EnsureCurrent(engine, snapshot.Generation);
                    var omissions = BuildOmissions(depthReached, nodeReached, edgeReached, timeReached);
                    return new CallHierarchyResult(
                        snapshot.Generation,
                        snapshot.Confidence,
                        nodes.Values.OrderBy(node => node.Depth).ThenBy(node => node.Symbol.Id, StringComparer.Ordinal).ToArray(),
                        edges,
                        new SemanticTraversalSummary(
                            expanded.Count,
                            edges.Count,
                            omissions.Length == 0,
                            depthReached,
                            nodeReached,
                            edgeReached,
                            timeReached,
                            omissions));
                },
                timeout.Token,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            EnsureCurrent(engine, snapshot.Generation);
            return new CallHierarchyResult(snapshot.Generation, snapshot.Confidence, [], [], new SemanticTraversalSummary(0, 0, false, false, false, false, true, BuildOmissions(false, false, false, true)));
        }
    }

    /// <inheritdoc />
    public async Task<SymbolImpactResult> QuerySymbolImpactAsync(
        WorkspaceId workspaceId,
        SymbolImpactRequest request,
        CancellationToken cancellationToken = default)
    {
        // Bind impact evidence to one prepared snapshot and query deadline.
        ArgumentNullException.ThrowIfNull(request);
        ValidateSymbolId(request.SymbolId);
        ValidateLimits(request.Limits);
        var engine = _registry.GetEngine(workspaceId);
        using var timeout = new QueryTimeout(request.Limits.TimeoutMilliseconds, _timeProvider, cancellationToken);
        var snapshot = engine.CaptureAdvancedSnapshot();
        try
        {
            var preparedSolution = await engine.EnsurePreparedAsync(null, "symbol-impact", requireSuccess: true, timeout.Token);
            snapshot = engine.CaptureAdvancedSnapshot(preparedSolution);
            return await engine.RunSnapshotQueryAsync<SymbolImpactResult>(
                snapshot.Solution,
                async token =>
                {
                    // Retain distinct impact nodes and record incomplete traversal evidence.
                    var nodes = new Dictionary<string, ImpactNode>(StringComparer.Ordinal);
                    var edges = new List<ImpactEdge>();
                    var omissions = new List<string>();
                    var depthReached = false;
                    var nodeReached = false;
                    var edgeReached = false;
                    var timeReached = false;

                    // Resolve direct symbol evidence before expanding dependent projects.
                    try
                    {
                        var root = await ResolveSymbolAsync(snapshot.Solution, request.SymbolId, token);
                        var projection = new SemanticSourceProjection(snapshot.Solution, token);
                        var rootIdentity = CreateIdentity(root);
                        nodes.Add(rootIdentity.Id, new(rootIdentity.Id, rootIdentity.DisplayName, ImpactKind.RootSymbol, null, null));
                        var references = await SymbolFinder.FindReferencesAsync(root, snapshot.Solution, token);

                        // Add source references within the impact graph limits.
                        foreach (var reference in references.SelectMany(item => item.Locations))
                        {
                            var location = await CreateLocationAsync(snapshot, projection, reference.Location, token);
                            var referenceId = location is null
                                ? string.Empty
                                : $"reference:{location.FilePath}:{location.Range.StartLine}:{location.Range.StartColumn}";

                            // Stop when a reference cannot be projected or admitted.
                            if (location is null || !TryAddImpact(
                                nodes,
                                edges,
                                request.Limits,
                                rootIdentity.Id,
                                referenceId,
                                rootIdentity.DisplayName,
                                ImpactKind.Reference,
                                location,
                                location.ProjectName,
                                "Source references the selected symbol."))
                            {
                                UpdateImpactBounds(nodes, edges, request.Limits, ref nodeReached, ref edgeReached);
                                omissions.Add(ModelVisibleStructuredFact.Exact(
                                    "Reference results exceeded the graph bounds or could not be projected."));
                                break;
                            }
                        }

                        // Add implementations and overrides within the same graph bounds.
                        var implementations = await SymbolFinder.FindImplementationsAsync(
                            root,
                            snapshot.Solution,
                            cancellationToken: token);

                        // Retain each implementation until graph capacity is exhausted.
                        foreach (var implementation in implementations)
                        {
                            var identity = CreateIdentity(implementation);
                            var location = await FirstLocationAsync(snapshot, projection, implementation, token);

                            // Stop when this implementation exceeds the graph limits.
                            if (!TryAddImpact(
                                nodes,
                                edges,
                                request.Limits,
                                rootIdentity.Id,
                                identity.Id,
                                identity.DisplayName,
                                ImpactKind.Implementation,
                                location,
                                location?.ProjectName,
                                "Symbol implements or overrides the selected contract."))
                            {
                                UpdateImpactBounds(nodes, edges, request.Limits, ref nodeReached, ref edgeReached);
                                omissions.Add(ModelVisibleStructuredFact.Exact(
                                    "Implementation results exceeded the graph bounds."));
                                break;
                            }
                        }

                        // Add direct callers without inferring runtime invocation paths.
                        var callers = await SymbolFinder.FindCallersAsync(root, snapshot.Solution, token);

                        // Retain each direct caller until graph capacity is exhausted.
                        foreach (var caller in callers)
                        {
                            var identity = CreateIdentity(caller.CallingSymbol);
                            var location = await FirstLocationAsync(snapshot, projection, caller.CallingSymbol, token);

                            // Stop when this caller exceeds the graph limits.
                            if (!TryAddImpact(
                                nodes,
                                edges,
                                request.Limits,
                                rootIdentity.Id,
                                identity.Id,
                                identity.DisplayName,
                                ImpactKind.Caller,
                                location,
                                location?.ProjectName,
                                "Caller directly invokes the selected symbol."))
                            {
                                UpdateImpactBounds(nodes, edges, request.Limits, ref nodeReached, ref edgeReached);
                                omissions.Add(ModelVisibleStructuredFact.Exact(
                                    "Caller results exceeded the graph bounds."));
                                break;
                            }
                        }

                        // Expand direct symbol evidence through dependent projects within the traversal bounds.
                        var projectDepths = nodes.Values
                            .Select(node => node.ProjectName)
                            .Where(name => !string.IsNullOrWhiteSpace(name))
                            .Select(name => name ?? string.Empty)
                            .Distinct(StringComparer.Ordinal)
                            .ToDictionary(name => name, _ => 0, StringComparer.Ordinal);
                        var pendingProjects = new Queue<(string ProjectName, int Depth)>(projectDepths
                            .OrderBy(item => item.Key, StringComparer.Ordinal)
                            .Select(item => (item.Key, item.Value)));
                        var projectBoundsReached = false;

                        // Follow project dependencies within the remaining graph bounds.
                        while (pendingProjects.Count > 0 && !projectBoundsReached)
                        {
                            token.ThrowIfCancellationRequested();
                            (var impactedProject, var depth) = pendingProjects.Dequeue();
                            Project[] dependents = [.. snapshot.Solution.Projects
                                .Where(project => project.ProjectReferences.Any(reference =>
                                    string.Equals(snapshot.Solution.GetProject(reference.ProjectId)?.Name, impactedProject, StringComparison.Ordinal)))
                                .OrderBy(project => project.Name, StringComparer.Ordinal)];

                            // Record dependent projects omitted by the depth limit.
                            if (depth >= request.Limits.MaximumDepth)
                            {
                                depthReached |= dependents.Any(project => !projectDepths.ContainsKey(project.Name));
                                continue;
                            }

                            // Visit each dependent project only once.
                            foreach (var project in dependents.Where(project => !projectDepths.ContainsKey(project.Name)))
                            {
                                var kind = IsTestProject(project) ? ImpactKind.Test : ImpactKind.Project;
                                var id = $"project:{project.Id.Id:D}";
                                var reason = kind == ImpactKind.Test
                                    ? "Test project depends on an impacted project."
                                    : "Project depends on an impacted project.";

                                // Stop dependency expansion when graph capacity is exhausted.
                                if (!TryAddImpact(
                                    nodes,
                                    edges,
                                    request.Limits,
                                    rootIdentity.Id,
                                    id,
                                    project.Name,
                                    kind,
                                    null,
                                    project.Name,
                                    reason))
                                {
                                    UpdateImpactBounds(nodes, edges, request.Limits, ref nodeReached, ref edgeReached);
                                    omissions.Add(ModelVisibleStructuredFact.Exact(
                                        "Dependent project/test results exceeded the graph bounds."));
                                    projectBoundsReached = true;
                                    break;
                                }

                                var projectDepth = depth + 1;
                                projectDepths.Add(project.Name, projectDepth);
                                pendingProjects.Enqueue((project.Name, projectDepth));
                            }
                        }

                        // Classify generated and linked source separately from the symbol and project impacts.
                        foreach (var node in nodes.Values.Where(node => node.Location is { IsGenerated: true } or { IsLinked: true }).ToArray())
                        {
                            var location = node.Location
                                ?? throw new InvalidOperationException("A classified impact node requires a source location.");
                            var kind = location.IsGenerated ? ImpactKind.GeneratedDocument : ImpactKind.LinkedDocument;
                            var id = $"{kind}:{location.FilePath}";
                            var reason = location.IsGenerated
                                ? "Impacted symbol evidence is generated source."
                                : "Impacted symbol evidence is linked source.";

                            // Stop when the classified document exceeds graph capacity.
                            if (!TryAddImpact(
                                nodes,
                                edges,
                                request.Limits,
                                node.Id,
                                id,
                                Path.GetFileName(location.FilePath),
                                kind,
                                location,
                                location.ProjectName,
                                reason))
                            {
                                UpdateImpactBounds(nodes, edges, request.Limits, ref nodeReached, ref edgeReached);
                                omissions.Add(ModelVisibleStructuredFact.Exact(
                                    "Generated or linked document results exceeded the graph bounds."));
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                    {
                        timeReached = true;
                        omissions.Add(ModelVisibleStructuredFact.Exact("The traversal time limit was reached."));
                    }

                    // Report static-analysis limits before returning the current impact graph.
                    omissions.Add(ModelVisibleStructuredFact.Exact(
                        "Runtime reflection, dynamic dispatch, execution traces, and diagnostics outside the loaded semantic snapshot are not inferred."));
                    EnsureCurrent(engine, snapshot.Generation);

                    // Disclose dependent projects omitted by the depth bound.
                    if (depthReached)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact("The traversal depth limit was reached."));
                    }

                    return new SymbolImpactResult(
                        snapshot.Generation,
                        snapshot.Confidence,
                        nodes.Values.OrderBy(node => node.Kind).ThenBy(node => node.Id, StringComparer.Ordinal).ToArray(),
                        edges.OrderBy(edge => edge.Kind).ThenBy(edge => edge.ToId, StringComparer.Ordinal).ToArray(),
                        new SemanticTraversalSummary(
                            nodes.Count,
                            edges.Count,
                            !depthReached && !nodeReached && !edgeReached && !timeReached,
                            depthReached,
                            nodeReached,
                            edgeReached,
                            timeReached,
                            omissions.Distinct(StringComparer.Ordinal).ToArray()));
                },
                timeout.Token,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            EnsureCurrent(engine, snapshot.Generation);
            return new SymbolImpactResult(snapshot.Generation, snapshot.Confidence, [], [], new SemanticTraversalSummary(0, 0, false, false, false, false, true, BuildOmissions(false, false, false, true)));
        }
    }

    /// <inheritdoc />
    public async Task<CSharpPatternSearchResult> SearchCSharpPatternAsync(
        WorkspaceId workspaceId,
        CSharpPatternSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        // Validate the pattern and capture a bounded query snapshot.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Pattern);
        ValidatePattern(request);
        var engine = _registry.GetEngine(workspaceId);
        var snapshot = engine.CaptureAdvancedSnapshot();
        using var timeout = new QueryTimeout(request.TimeoutMilliseconds, _timeProvider, cancellationToken);
        try
        {
            return await engine.RunSnapshotQueryAsync<CSharpPatternSearchResult>(
                snapshot.Solution,
                async token =>
                {
                    var projection = new SemanticSourceProjection(snapshot.Solution, token);
                    var matches = new List<CSharpPatternMatch>();
                    var timeReached = false;
                    var normalizedScope = NormalizeScope(request.Path, snapshot.RepositoryPath);

                    // Search source documents in stable order and retain partial matches.
                    try
                    {
                        // Search projects in a stable order.
                        foreach (var project in snapshot.Solution.Projects.OrderBy(project => project.Name, StringComparer.Ordinal))
                        {
                            // Search each ordinary source document.
                            foreach (var document in project.Documents.OrderBy(document => document.FilePath, StringComparer.Ordinal))
                            {
                                token.ThrowIfCancellationRequested();

                                // Skip documents outside the requested scope.
                                if (!IsInScope(document.FilePath, normalizedScope))
                                {
                                    continue;
                                }

                                var root = await document.GetSyntaxRootAsync(token);

                                // Skip documents without an available syntax root.
                                if (root is null)
                                {
                                    continue;
                                }

                                // Test nodes of the requested syntax kind.
                                foreach (var node in root.DescendantNodesAndSelf().Where(node => IsPatternKind(node, request.Pattern.Kind)))
                                {
                                    // Skip nodes that do not meet the pattern constraints.
                                    if (!MatchesPattern(node, request.Pattern))
                                    {
                                        continue;
                                    }

                                    // Project the matched source and optional capture.
                                    var location = CreateDocumentLocation(
                                        document,
                                        node.SyntaxTree,
                                        node.Span,
                                        projection);
                                    CSharpPatternCapture[] captures = request.Pattern.Capture is null
                                        ? []
                                        : [new CSharpPatternCapture(request.Pattern.Capture, location.Range, BoundText(node.ToString(), 1024))];
                                    matches.Add(new CSharpPatternMatch(request.Pattern.Kind, location, captures));

                                    // Return bounded evidence when the match limit is reached.
                                    if (matches.Count >= request.MaximumMatches)
                                    {
                                        EnsureCurrent(engine, snapshot.Generation);
                                        return new(
                                            snapshot.Generation,
                                            snapshot.Confidence,
                                            matches,
                                            false,
                                            [ModelVisibleStructuredFact.Exact("The maximum match count was reached.")]);
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                    {
                        timeReached = true;
                    }

                    // Publish matches only while the captured generation is current.
                    EnsureCurrent(engine, snapshot.Generation);
                    return new(
                        snapshot.Generation,
                        snapshot.Confidence,
                        matches,
                        !timeReached,
                        timeReached ? [ModelVisibleStructuredFact.Exact("The query time limit was reached.")] : []);
                },
                timeout.Token,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            EnsureCurrent(engine, snapshot.Generation);
            return new CSharpPatternSearchResult(snapshot.Generation, snapshot.Confidence, [], false, [ModelVisibleStructuredFact.Exact("The query time limit was reached.")]);
        }
    }

    /// <inheritdoc />
    public async Task<GeneratedCodeResult> QueryGeneratedCodeAsync(
        WorkspaceId workspaceId,
        GeneratedCodeQuery request,
        CancellationToken cancellationToken = default)
    {
        // Prepare the requested scope before reading generated source.
        ArgumentNullException.ThrowIfNull(request);
        var engine = _registry.GetEngine(workspaceId);
        var preparedSolution = await engine.EnsurePreparedAsync(request.Path, "generated-code", requireSuccess: true, cancellationToken);
        var snapshot = engine.CaptureAdvancedSnapshot(preparedSolution);
        return await engine.RunSnapshotOperationAsync<GeneratedCodeResult>(
            snapshot.Solution,
            async token =>
            {
                // Capture scope and generated-document output state.
                var projection = new SemanticSourceProjection(snapshot.Solution, token);
                var normalizedScope = NormalizeScope(request.Path, snapshot.RepositoryPath);
                var ordinaryScope = normalizedScope is not null && snapshot.Solution.Projects.Any(project => IsInScope(project.FilePath, normalizedScope)
                    || project.Documents.Any(document => IsInScope(document.FilePath, normalizedScope)));
                var documents = new List<GeneratedDocumentInfo>();
                var truncated = false;

                // Inspect prepared projects in stable order.
                foreach (var project in snapshot.Solution.Projects.OrderBy(project => project.Name, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();

                    // Skip unprepared projects and projects outside the ordinary scope.
                    if (!snapshot.CompiledProjects.Contains(project.Id) || (ordinaryScope && !IsInScope(project.FilePath, normalizedScope)
                        && !project.Documents.Any(document => IsInScope(document.FilePath, normalizedScope))))
                    {
                        continue;
                    }

                    // Combine conventional and source-generator document candidates.
                    var projectFileScoped = normalizedScope is not null
                        && project.FilePath is not null
                        && Path.GetFullPath(project.FilePath).Equals(normalizedScope, PathComparison);
                    var candidates = new List<(Document Document, GeneratedCodeOrigin Origin, string? OriginName)>();
                    candidates.AddRange(project.Documents
                        .Where(document => IsGeneratedPath(document.FilePath ?? document.Name))
                        .Select(document => (document, GeneratedCodeOrigin.FileConvention, (string?)null)));
                    IEnumerable<Document> generated = await project.GetSourceGeneratedDocumentsAsync(token);
                    candidates.AddRange(generated.Select(document => (document, GeneratedCodeOrigin.SourceGenerator, (string?)document.Name)));

                    // Project each distinct generated document in stable order.
                    foreach ((var document, var origin, var originName) in candidates
                        .GroupBy(item => item.Document.Id)
                        .Select(group => group.OrderByDescending(item => item.Origin).First())
                        .OrderBy(item => item.Document.FilePath ?? item.Document.Name, StringComparer.Ordinal))
                    {
                        // Skip generated documents outside the requested file scope.
                        if (!projectFileScoped && !IsInScope(document.FilePath, normalizedScope))
                        {
                            continue;
                        }

                        // Stop before the generated-document count exceeds its limit.
                        if (documents.Count >= _resourceLimits.MaximumGeneratedDocuments)
                        {
                            truncated = true;
                            break;
                        }

                        var text = await document.GetTextAsync(token);
                        var content = request.IncludeContent ? text.ToString() : null;
                        var contentTruncated = content is { Length: var length } && length > _resourceLimits.MaximumGeneratedContentCharacters;

                        // Bound optional generated source content.
                        if (contentTruncated)
                        {
                            content = content?[.._resourceLimits.MaximumGeneratedContentCharacters];
                        }

                        var filePath = document.FilePath ?? document.Name;
                        documents.Add(new GeneratedDocumentInfo(
                            document.Id.Id.ToString("D"),
                            document.Name,
                            project.Name,
                            filePath,
                            projection.IsLinked(filePath),
                            origin,
                            originName,
                            content,
                            contentTruncated));
                    }

                    // Stop scanning projects when output capacity is exhausted.
                    if (truncated)
                    {
                        break;
                    }
                }

                // Return generated evidence only for the current snapshot.
                EnsureCurrent(engine, snapshot.Generation);
                return new(
                    snapshot.Generation,
                    snapshot.Confidence,
                    documents,
                    !truncated,
                    truncated ? [ModelVisibleStructuredFact.Exact("The maximum generated-document count was reached.")] : []);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CodeExploreResult> QueryCodeExploreAsync(
        WorkspaceId workspaceId,
        CodeExploreRequest request,
        ICodeExploreSourceReader sourceReader,
        ModelVisibleSourceFrontier? visibleSourceFrontier = null,
        CancellationToken cancellationToken = default)
    {
        // Validate the request and capture semantic readiness within the query deadline.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sourceReader);
        using var total = new ExplorationMeasurement(_timeProvider, "total");
        request = _options.ResolveRequest(request);
        ValidateCodeExploreRequest(request);
        using var timeout = new QueryTimeout(request.Limits.TimeoutMilliseconds, _timeProvider, cancellationToken);
        timeout.Token.ThrowIfCancellationRequested();
        var engine = _registry.FindEngine(workspaceId);
        var readiness = engine?.CaptureCodeExploreReadinessSnapshot()
            ?? new CodeExploreReadinessSnapshot(null, new HashSet<ProjectId>(), SemanticConfidenceLevel.None, null, null, 0, 0);

        // Report unavailable semantic state before starting candidate preparation.
        if (CreateInitialCodeExploreAvailability(readiness) is { } initialAvailability)
        {
            var unavailableScale = CreateUnknownCodeExploreRepositoryScale(
                request.AssociatedArtifactPathAnchors.Count);
            request = ApplyCodeExploreAdaptiveDefaults(request, unavailableScale, out var unavailableBudget);

            // Verify that the unavailable result still describes the current engine.
            if (engine is not null)
            {
                EnsureCurrent(engine, readiness.Generation);
            }

            return CreateUnavailableCodeExploreResult(
                readiness,
                request,
                InterpretCodeExploreQuery(request.Query),
                initialAvailability,
                unavailableBudget);
        }

        engine ??= _registry.GetEngine(workspaceId);

        // Prepare candidate projects against the captured solution and reject replacement during preparation.
        var admittedSolution = readiness.Solution;
        var admittedGeneration = readiness.Generation;
        IReadOnlySet<ProjectId> candidateProjects;
        try
        {
            using var preparation = new ExplorationMeasurement(_timeProvider, "preparation");
            candidateProjects = await PrepareCodeExploreCandidatesAsync(engine, readiness, request, sourceReader, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            readiness = engine.CaptureCodeExploreReadinessSnapshot();
            request = ApplyCodeExploreAdaptiveDefaults(request, CreateUnknownCodeExploreRepositoryScale(request.AssociatedArtifactPathAnchors.Count), out var timedOutBudget);
            return CreateUnavailableCodeExploreResult(readiness, request, InterpretCodeExploreQuery(request.Query), CreateInitialTimeoutCodeExploreAvailability(readiness), timedOutBudget);
        }

        readiness = engine.CaptureCodeExploreReadinessSnapshot();

        // Reject preparation that crossed a semantic generation change.
        if (!ReferenceEquals(admittedSolution, readiness.Solution) || !engine.IsCurrentGeneration(admittedGeneration))
        {
            throw new InvalidOperationException("The semantic solution changed during candidate preparation; retry code exploration.");
        }

        // Restrict exploration to the admitted candidate projects.
        var solution = readiness.Solution
            ?? throw new InvalidOperationException("Code exploration requires a captured semantic solution.");
        var repositoryPath = readiness.RepositoryPath
            ?? throw new InvalidOperationException("Code exploration requires an opened repository path.");
        var workspacePath = readiness.WorkspacePath
            ?? throw new InvalidOperationException("Code exploration requires an opened project or solution path.");
        var snapshot = new AdvancedSemanticSnapshot(
            RestrictCodeExploreSolution(solution, candidateProjects, readiness.CompiledProjects),
            readiness.CompiledProjects,
            readiness.Confidence,
            repositoryPath,
            workspacePath,
            readiness.SourceGeneration)
        { SourceSolution = solution };
        return await QueryCodeExploreSnapshotAsync(
            workspaceId,
            request,
            sourceReader,
            visibleSourceFrontier,
            readiness,
            snapshot,
            engine.RunSnapshotQueryAsync,
            generation => EnsureCurrent(engine, generation),
            timeout.Token,
            cancellationToken);
    }

    /// <summary>Runs discovery and projection against the admitted snapshot under its owner's queue and generation fence.</summary>
    internal async Task<CodeExploreResult> QueryCodeExploreSnapshotAsync(
        WorkspaceId workspaceId,
        CodeExploreRequest request,
        ICodeExploreSourceReader sourceReader,
        ModelVisibleSourceFrontier? visibleSourceFrontier,
        CodeExploreReadinessSnapshot readiness,
        AdvancedSemanticSnapshot snapshot,
        Func<Solution, Func<CancellationToken, Task<CodeExploreResult>>, CancellationToken, CancellationToken, Task<CodeExploreResult>> runQueryAsync,
        Action<long> ensureCurrent,
        CancellationToken timeout,
        CancellationToken cancellationToken)
    {
        // Interpret the query before measuring repository scale.
        var solution = snapshot.SourceSolution;
        var queryInterpretation = InterpretCodeExploreQuery(request.Query);
        CodeExploreRepositoryScale repositoryScale;

        // Measure scale within the admitted deadline.
        try
        {
            repositoryScale = CreateCodeExploreRepositoryScale(
                snapshot,
                sourceReader,
                declarationCatalogEntryCount: null,
                declarationCatalogComplete: null,
                associatedArtifactCandidateCount: request.AssociatedArtifactPathAnchors.Count,
                timeout);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            var timedOutScale = CreateUnknownCodeExploreRepositoryScale(
                request.AssociatedArtifactPathAnchors.Count);
            request = ApplyCodeExploreAdaptiveDefaults(request, timedOutScale, out var timedOutBudget);
            var timedOutAvailability = CreateInitialTimeoutCodeExploreAvailability(readiness);
            ensureCurrent(readiness.Generation);
            return CreateUnavailableCodeExploreResult(
                readiness,
                request,
                queryInterpretation,
                timedOutAvailability,
                timedOutBudget);
        }

        // Select the source envelope before discovery, retaining the same interpretation and budget for timeout fallback.
        request = ApplyCodeExploreAdaptiveDefaults(request, repositoryScale, out var adaptiveBudget);
        var fallbackInterpretation = queryInterpretation;
        var fallbackBudget = adaptiveBudget;
        Func<CodeExploreResult>? relationshipTimeout = null;
        try
        {
            NaturalLanguageCodeExploreDiscovery? preparedDiscovery = null;

            // Discover source anchors only when the request has no explicit anchors.
            if (BuildCodeExploreAnchors(request, queryInterpretation).Count == 0 && ShouldUseNaturalLanguageDiscovery(queryInterpretation))
            {
                using var discoveryTime = new ExplorationMeasurement(_timeProvider, "discovery");
                preparedDiscovery = await DiscoverNaturalLanguageCodeExploreAsync(
                    workspaceId, snapshot, new SemanticSourceProjection(snapshot.Solution, timeout), sourceReader, request, queryInterpretation, timeout);
            }

            return await runQueryAsync(
                solution,
                async token =>
                {
                    // Retain source captures and anchor-resolution output for this operation.
                    var captures = new CodeExploreSourceCaptures(sourceReader);
                    var operationInterpretation = fallbackInterpretation;
                    var operationBudget = fallbackBudget;
                    var anchors = BuildCodeExploreAnchors(request, operationInterpretation).ToList();
                    var requiredSymbolAnchors = anchors.Where(anchor => !IsCodeExplorePathAnchor(anchor))
                        .Select(anchor => (anchor.Kind, anchor.Value))
                        .ToHashSet();
                    var omittedNamedFiles = request.PathAnchors.Count + request.SymbolIds.Count + request.ExactSymbolAnchors.Count == 0
                        ? Math.Max(0, operationInterpretation.PathLikeSpans.Count - anchors.Count)
                        : 0;
                    var resolutions = new List<CodeExploreAnchorResolution>();
                    var candidates = new List<CodeExploreSectionCandidate>();
                    var omissions = new List<string>();

                    // Disclose project coverage omitted by candidate preparation.
                    if (snapshot.Solution.ProjectIds.Count < solution.ProjectIds.Count)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact("Code exploration used bounded candidate project coverage; other projects and their generated declarations were omitted."));
                    }

                    // Disclose named file requests omitted by the anchor limit.
                    if (omittedNamedFiles > 0)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact(
                            $"The maximumAnchors limit omitted {omittedNamedFiles} named C# file requests."));
                    }

                    // Retain allocation, relationship, and continuation state.
                    var continuations = new List<CodeExploreContinuationTarget>();
                    var skippedContinuations = new List<CodeExploreContinuationTarget>();
                    var allocationFiles = new List<CodeExploreAllocationFileSummary>();
                    var candidateSummaries = Array.Empty<CodeExploreCandidateSummary>();
                    IReadOnlyList<CodeExploreRankedCandidate> naturalLanguageSourceCompanions = [];
                    IReadOnlyDictionary<string, CodeExploreSelectedRelevance> selectedRelevance =
                        new Dictionary<string, CodeExploreSelectedRelevance>(StringComparer.Ordinal);
                    CodeExploreDiscoverySummary? discovery = null;
                    CodeExploreNaturalLanguageIntent? naturalLanguageIntent = null;
                    CodeExploreFlow? flow = null;
                    CodeExploreBlastRadius? blastRadius = null;
                    var alternativesCapped = false;
                    var timeReached = false;
                    SemanticSourceProjection? projection = null;

                    // Resolve explicit or discovered anchors before source allocation.
                    try
                    {
                        using var resolutionTime = new ExplorationMeasurement(_timeProvider, "anchors");
                        projection = new SemanticSourceProjection(snapshot.Solution, token);

                        // Merge prepared discovery evidence into the operation state.
                        if (preparedDiscovery is { } naturalLanguage)
                        {
                            anchors.AddRange(naturalLanguage.Anchors);
                            operationInterpretation = naturalLanguage.Interpretation;
                            discovery = naturalLanguage.Discovery;
                            naturalLanguageIntent = naturalLanguage.Intent;
                            candidateSummaries = naturalLanguage.Candidates;
                            naturalLanguageSourceCompanions = naturalLanguage.SourceCompanions;
                            selectedRelevance = naturalLanguage.SelectedRelevance;
                            omissions.AddRange(naturalLanguage.Omissions);
                        }

                        // Return discovery metadata when no source anchor was found.
                        if (anchors.Count == 0)
                        {
                            ensureCurrent(snapshot.Generation);
                            return CreateUnanchoredCodeExploreResult(
                                snapshot,
                                request,
                                operationInterpretation,
                                discovery,
                                candidateSummaries,
                                operationBudget);
                        }

                        // Resolve each anchor through its existing symbol or path route.
                        foreach (var anchor in anchors)
                        {
                            token.ThrowIfCancellationRequested();

                            // Resolve stable symbol identities before name matching.
                            if (anchor.Kind == CodeExploreAnchorKind.SymbolId)
                            {
                                var symbolIdResult = await ResolveCodeExploreSymbolIdAsync(
                                    snapshot,
                                    projection,
                                    sourceReader,
                                    request.PathAnchors,
                                    request.Limits.MaximumAlternatives,
                                    anchor,
                                    resolutions,
                                    candidates,
                                    token);
                                alternativesCapped |= symbolIdResult.AlternativesCapped;
                                continue;
                            }

                            // Resolve file anchors through the bounded source reader.
                            if (IsCodeExplorePathAnchor(anchor))
                            {
                                var pathResult = await ResolveCodeExplorePathAsync(
                                    snapshot,
                                    projection,
                                    captures,
                                    request.Limits.MaximumAlternatives,
                                    anchor,
                                    resolutions,
                                    candidates,
                                    token);
                                alternativesCapped |= pathResult.AlternativesCapped;
                                continue;
                            }

                            var result = await ResolveCodeExploreSymbolNameAsync(
                                snapshot,
                                projection,
                                sourceReader,
                                request,
                                anchor,
                                resolutions,
                                candidates,
                                token);
                            alternativesCapped |= result.AlternativesCapped;
                        }

                        // Do not infer exact symbol absence from partial project coverage.
                        if (snapshot.Solution.ProjectIds.Count < solution.ProjectIds.Count
                            && resolutions.Any(resolution => requiredSymbolAnchors.Contains((resolution.Kind, resolution.Input))
                                && resolution.Outcome == CodeExploreResolutionOutcome.NotFound))
                        {
                            throw new InvalidOperationException("Exact symbol absence cannot be established while semantic candidate projects are omitted; retry after preparation or supply an owning path.");
                        }

                        // A retained match cannot prove uniqueness: omitted ordinary or generated declarations may share its anchor.
                        if (snapshot.Solution.ProjectIds.Count < solution.ProjectIds.Count
                            && resolutions.Any(resolution => requiredSymbolAnchors.Contains((resolution.Kind, resolution.Input))
                                && resolution.Outcome == CodeExploreResolutionOutcome.Resolved))
                        {
                            throw new InvalidOperationException("Exact symbol ownership cannot be established while semantic candidate projects are omitted; retry after preparation.");
                        }

                        // Add relevant companion declarations after primary anchors.
                        for (var companionIndex = 0; companionIndex < naturalLanguageSourceCompanions.Count; companionIndex++)
                        {
                            await AddNaturalLanguageSourceCompanionAsync(
                                snapshot,
                                projection,
                                sourceReader,
                                naturalLanguageSourceCompanions[companionIndex],
                                anchors.Count + companionIndex + 1,
                                candidates,
                                token);
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                    {
                        timeReached = true;
                        omissions.Add(ModelVisibleStructuredFact.Exact(
                            "The code exploration time limit was reached during anchor resolution."));
                    }

                    // Reserve source capacity and compose relationship evidence before fitting returned sections.
                    var selectedSections = new List<CodeExploreFileSection>();
                    var selectedSourceFiles = new HashSet<string>(PathComparer);
                    var selectedArtifactOrigins = new List<CodeExploreSectionCandidate>();
                    CodeExploreArtifactProjection? artifactProjection = null;
                    var backReferences = new List<CodeExploreBackReference>();
                    var emissionRecords = new List<CodeExploreEmissionRecord>();
                    var dedupReasons = new HashSet<string>(StringComparer.Ordinal);
                    var dedupCandidateRanges = 0;
                    var coveredRanges = 0;
                    var suppressedRanges = 0;
                    var reEmittedRanges = 0;
                    var reclaimedCharacters = 0;
                    var usedForNewSourceCharacters = 0;
                    var seenSections = new HashSet<string>(StringComparer.Ordinal);

                    // Metadata must not exhaust a small source budget before the first excerpt is fitted.
                    var reservedCharacters = discovery is null
                        ? 0
                        : Math.Min(
                            Math.Max(0, request.Limits.MaximumSourceCharacters - CodeExploreSourceAllocationPlanner.MinimumAdmittedSourceCharacters),
                            EstimateReservedCodeExploreCharacters(operationInterpretation, discovery));
                    var availableSourceCharacters = Math.Max(0, request.Limits.MaximumSourceCharacters - reservedCharacters);
                    var remainingSourceCharacters = availableSourceCharacters;
                    var remainingSourceCharactersWithoutSuppression = availableSourceCharacters;
                    var outputBoundReached = false;

                    // Select the relationship mode from discovery or the explicit request.
                    var requestedMode = naturalLanguageIntent switch
                    {
                        CodeExploreNaturalLanguageIntent.Impact => CodeExploreMode.Impact,
                        CodeExploreNaturalLanguageIntent.Flow => CodeExploreMode.Flow,
                        _ => request.Mode,
                    };
                    var artifactsRequested = request.AssociatedArtifacts != CodeExploreAssociatedArtifactsMode.Disabled
                        && (request.AssociatedArtifactPathAnchors.Count > 0 || ShouldIncludeProjectArtifacts(request, operationInterpretation));
                    var omitUnrequestedTestSource = naturalLanguageIntent is not null && !HasTestFocus(operationInterpretation);
                    bool IncludeSource(CodeExploreSectionCandidate candidate) => !omitUnrequestedTestSource
                        || !IsTestSourceCandidate(candidate)
                        || IsExactSelectedSourceCandidate(candidate, selectedRelevance, operationInterpretation);

                    // Build relationship evidence only for an active initial source query.
                    if (!timeReached && projection is not null && !request.IsSourceContinuation)
                    {
                        try
                        {
                            // Prepare only the primary range. Do not debit or reorder the normal flow-spine allocation.
                            var primary = candidates.FirstOrDefault(IncludeSource);

                            // Verify primary source before retaining a relationship-timeout fallback.
                            if (primary is not null && availableSourceCharacters > 0 && request.Limits.MaximumFiles > 0
                                && resolutions.Any(resolution => resolution.SelectedSymbol is not null))
                            {
                                var allowance = Math.Min(availableSourceCharacters, request.Limits.MaximumPerFileSourceCharacters);
                                var verified = await ProjectCodeExploreSectionAsync(snapshot, projection, captures, primary, allowance, token);

                                // Retain fallback evidence only when verified source has a digest.
                                if (verified.SourceCharacters > 0 && verified.Section.Source.FileSha256 is { } digest)
                                {
                                    // Publish only frozen evidence: the queue can abandon non-cooperative relationship work.
                                    var resolved = resolutions.ToArray();
                                    var priorOmissions = omissions.ToArray();
                                    var capture = captures.GetCapture(primary.FilePath);
                                    Volatile.Write(ref relationshipTimeout, () => CreateRelationshipTimeoutResult(
                                        snapshot,
                                        sourceReader,
                                        capture,
                                        primary,
                                        verified,
                                        digest,
                                        resolved,
                                        priorOmissions,
                                        requestedMode,
                                        artifactsRequested,
                                        fallbackBudget));
                                }
                            }

                            using var relationshipTime = new ExplorationMeasurement(_timeProvider, "relationships");
                            var flowAnchors = await ResolveCodeExploreFlowAnchorsAsync(
                                snapshot,
                                projection,
                                sourceReader,
                                request,
                                resolutions,
                                token);

                            // Build flow evidence when the selected mode and anchors permit it.
                            if (ShouldBuildCodeExploreFlow(request, flowAnchors, naturalLanguageIntent))
                            {
                                flow = await BuildCodeExploreFlowAsync(
                                    snapshot,
                                    projection,
                                    sourceReader,
                                    request,
                                    flowAnchors,
                                    candidates,
                                    token);
                                omissions.AddRange(flow.Traversal.Omissions);
                            }

                            // Disclose the missing endpoint required for flow analysis.
                            else if (request.Mode == CodeExploreMode.Flow && flowAnchors.Count < 2)
                            {
                                omissions.Add(ModelVisibleStructuredFact.Exact(
                                    "Flow mode requires at least two resolved source-bearing symbol anchors."));
                            }

                            // Build bounded impact evidence when the selected mode requires it.
                            if (ShouldBuildCodeExploreBlastRadius(request, flowAnchors, naturalLanguageIntent))
                            {
                                blastRadius = await BuildCodeExploreBlastRadiusAsync(
                                    snapshot,
                                    solution,
                                    projection,
                                    sourceReader,
                                    request,
                                    flowAnchors,
                                    candidates,
                                    token);
                                blastRadius = blastRadius with
                                {
                                    SearchIncomplete = snapshot.Confidence < SemanticConfidenceLevel.FullSemantic
                                        || snapshot.Solution.ProjectIds.Count < solution.ProjectIds.Count
                                        || omittedNamedFiles > 0 || flowAnchors.Count < requiredSymbolAnchors.Count
                                        || resolutions.Any(resolution => resolution.Outcome != CodeExploreResolutionOutcome.Resolved),
                                };
                                omissions.AddRange(blastRadius.Omissions);
                            }

                            token.ThrowIfCancellationRequested();
                            Volatile.Write(ref relationshipTimeout, null);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                        {
                            // Preserve the verified fallback when relationship work times out.
                            if (relationshipTimeout is not null)
                            {
                                throw;
                            }

                            timeReached = true;
                            omissions.Add(ModelVisibleStructuredFact.Exact(
                                "The code exploration time limit was reached during relationship analysis; results are incomplete."));
                        }
                    }

                    // Project available source while the query remains active.
                    if (!timeReached && projection is not null)
                    {
                        // Disclose test source excluded from the requested subject.
                        if (omitUnrequestedTestSource
                            && candidates.Any(candidate => IsTestSourceCandidate(candidate)
                                && !IsExactSelectedSourceCandidate(candidate, selectedRelevance, operationInterpretation)))
                        {
                            omissions.Add(ModelVisibleStructuredFact.Exact(
                                "Unrequested test source was omitted; compact test dependencies remain available in blast-radius evidence."));
                        }

                        using var sourceTime = new ExplorationMeasurement(_timeProvider, "source");
                        await ProjectAvailableSourceAsync(IncludeSource, "source projection");
                    }

                    async Task ProjectAvailableSourceAsync(
                        Func<CodeExploreSectionCandidate, bool> predicate,
                        string phase)
                    {
                        // Skip projection when no semantic source projection is available.
                        if (projection is null)
                        {
                            return;
                        }

                        var activeProjection = projection;
                        try
                        {
                            // Rank unused source candidates before clustering and allocation.
                            var allOrderedCandidates = candidates
                                .Where(candidate => !seenSections.Contains(CreateSectionKey(candidate)))
                                .OrderByDescending(candidate => candidate.IsFlowSpine)
                                .ThenByDescending(candidate => candidate.Importance)
                                .ThenBy(candidate => IsExactSelectedSourceCandidate(
                                    candidate,
                                    selectedRelevance,
                                    operationInterpretation) ? 0 : 1)
                                .ThenBy(candidate => candidate.Priority)
                                .ThenBy(candidate => candidate.AllocationRank ?? int.MaxValue)
                                .ThenBy(candidate => candidate.FilePath, PathComparer)
                                .ThenBy(candidate => candidate.Location?.Range.StartLine ?? candidate.PreferredLine ?? 0)
                                .ThenBy(candidate => candidate.Identity?.Id ?? string.Empty, StringComparer.Ordinal)
                                .DistinctBy(CreateSectionKey, StringComparer.Ordinal)
                                .ToArray();
                            var eligibleCandidates = allOrderedCandidates
                                .Where(predicate)
                                .ToArray();
                            var broadContainerKeys = GetBroadContainerSourceCandidateKeys(
                                eligibleCandidates,
                                selectedRelevance,
                                operationInterpretation,
                                request.Limits.MaximumPerFileSourceCharacters);

                            // Replace oversized containers with focused continuation evidence.
                            foreach (var broadContainer in eligibleCandidates
                                .Where(candidate => broadContainerKeys.Contains(CreateSectionKey(candidate))))
                            {
                                _ = seenSections.Add(CreateSectionKey(broadContainer));
                                outputBoundReached = true;
                                skippedContinuations.Add(
                                    CreateSkippedCandidateContinuation(
                                        snapshot,
                                        broadContainer,
                                        GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceOversizedContainerReplaced)));
                                allocationFiles.Add(new CodeExploreAllocationFileSummary(
                                    ToRepositoryRelativePath(broadContainer.FilePath, snapshot.RepositoryPath),
                                    0,
                                    0,
                                    CodeExploreSourceCompleteness.Omitted,
                                    false,
                                    GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceOversizedContainerOmitted)));
                            }

                            // Cluster focused candidates after broad containers are removed.
                            var unclutteredCandidates = eligibleCandidates
                                .Where(candidate => !broadContainerKeys.Contains(CreateSectionKey(candidate)))
                                .ToArray();
                            var orderedCandidates = await ClusterNearbySourceCandidatesAsync(
                                unclutteredCandidates,
                                selectedRelevance,
                                operationInterpretation,
                                request.Limits.MaximumPerFileSourceCharacters,
                                token);

                            // Inspect each relevant section once before reserving output. Actual demand releases
                            // small, visible, and unavailable sections before file slots or source space are assigned.
                            var sourceAllocationCandidates = CreateSourceAllocationCandidates(
                                orderedCandidates,
                                selectedRelevance,
                                operationInterpretation);
                            var relevancePlan = CodeExploreSourceAllocationPlanner.Create(
                                sourceAllocationCandidates,
                                int.MaxValue,
                                int.MaxValue,
                                int.MaxValue);
                            var prepared = new Dictionary<string, ProjectedCodeExploreSection>(StringComparer.Ordinal);
                            var reemissionKeys = new HashSet<string>(StringComparer.Ordinal);

                            // Inspect each candidate once and reuse visible source where possible.
                            foreach (var candidate in orderedCandidates)
                            {
                                cancellationToken.ThrowIfCancellationRequested();

                                // Stop inspection when the query deadline is reached.
                                if (timeout.IsCancellationRequested)
                                {
                                    timeReached = true;
                                    break;
                                }

                                var key = CreateSectionKey(candidate);

                                // Skip source sections that were already inspected.
                                if (!seenSections.Add(key))
                                {
                                    continue;
                                }

                                // Retain a continuation when stronger evidence consumes the allocation.
                                if (!relevancePlan.Reservations.ContainsKey(CreateSourceAllocationKey(candidate)))
                                {
                                    outputBoundReached = true;
                                    skippedContinuations.Add(CreateSkippedCandidateContinuation(
                                        snapshot,
                                        candidate,
                                        GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceAllocationStrongerEvidence)));
                                    continue;
                                }

                                try
                                {
                                    dedupCandidateRanges++;
                                    var priorCovered = await TryCreateCodeExploreBackReferenceAsync(
                                        workspaceId, snapshot, captures, visibleSourceFrontier, candidate, token);

                                    // Reuse unchanged source already visible in the current request.
                                    if (priorCovered.BackReference is not null)
                                    {
                                        selectedArtifactOrigins.Add(candidate);
                                        coveredRanges++;
                                        suppressedRanges++;
                                        reclaimedCharacters += priorCovered.SourceCharacters;
                                        _ = ConsumeSourceCharacters(ref remainingSourceCharactersWithoutSuppression, priorCovered.SourceCharacters);
                                        backReferences.Add(priorCovered.BackReference);
                                        dedupReasons.Add("An unchanged complete source range already visible in the current request was replaced with a compact back-reference.");
                                        continue;
                                    }

                                    // Record why this source range must be emitted again.
                                    if (priorCovered.DisqualificationReason is { } reason)
                                    {
                                        dedupReasons.Add(reason);
                                        reemissionKeys.Add(key);
                                    }

                                    prepared[key] = await ProjectCodeExploreSectionAsync(
                                        snapshot, activeProjection, captures, candidate, request.Limits.MaximumPerFileSourceCharacters, token);
                                }
                                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                                {
                                    timeReached = true;
                                    break;
                                }
                            }

                            // Allocate file slots and source characters from inspected demand, excluding suppressed ranges.
                            var demandByFile = orderedCandidates
                                .GroupBy(CreateSourceAllocationKey, StringComparer.Ordinal)
                                .ToDictionary(
                                    group => group.Key,
                                    group => (int)Math.Min(int.MaxValue, group.Sum(candidate => (long)(prepared.GetValueOrDefault(CreateSectionKey(candidate))?.SourceCharacters ?? 0))),
                                    StringComparer.Ordinal);
                            var allocationPlan = CodeExploreSourceAllocationPlanner.Create(
                                sourceAllocationCandidates.Select(candidate => candidate with
                                {
                                    RequiredCharacters = demandByFile.GetValueOrDefault(candidate.StableKey),
                                }).ToArray(),
                                remainingSourceCharacters,
                                Math.Max(0, request.Limits.MaximumFiles - selectedSourceFiles.Count),
                                request.Limits.MaximumPerFileSourceCharacters);

                            // Fund primary declarations before spending any surplus on supporting excerpts.
                            var declarationPlan = selectedRelevance.Count == 0
                                ? null
                                : ReservePrimarySource(orderedCandidates, prepared, allocationPlan, token);
                            var remainingReservations = allocationPlan.Reservations.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                            var fittedSections = new Dictionary<string, ProjectedCodeExploreSection>(StringComparer.Ordinal);
                            var allowances = new Dictionary<string, int>(StringComparer.Ordinal);
                            var fileSpend = new Dictionary<string, int>(StringComparer.Ordinal);
                            var bearingFiles = new HashSet<string>(selectedSourceFiles, PathComparer);
                            var unspent = remainingSourceCharacters;

                            // Fit inspected sections to their reserved source allowances.
                            foreach (var candidate in orderedCandidates)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var key = CreateSectionKey(candidate);

                                // Skip candidates without inspected source.
                                if (!prepared.TryGetValue(key, out var inspected))
                                {
                                    continue;
                                }

                                var allocationKey = CreateSourceAllocationKey(candidate);
                                var available = remainingReservations.GetValueOrDefault(allocationKey);
                                var allowance = Math.Min(unspent, declarationPlan?.GetValueOrDefault(key, available) ?? available);
                                var fitted = inspected.SourceCharacters <= allowance
                                    ? inspected
                                    : FitPreparedSource(inspected, allowance, snapshot.Generation);
                                fittedSections[key] = fitted;
                                allowances[key] = allowance;
                                remainingReservations[allocationKey] = available - fitted.SourceCharacters;
                                fileSpend[allocationKey] = fileSpend.GetValueOrDefault(allocationKey) + fitted.SourceCharacters;
                                unspent -= fitted.SourceCharacters;

                                // Count only files that contribute fitted source.
                                if (fitted.SourceCharacters > 0)
                                {
                                    bearingFiles.Add(fitted.Section.FilePath);
                                }
                            }

                            // Whole-line fitting may leave slack or an empty file slot. Reconsider prepared
                            // sections in the same relevance order, retaining all stronger source already fitted.
                            foreach (var candidate in orderedCandidates)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var key = CreateSectionKey(candidate);

                                // Skip sections when no source space or prior fit remains.
                                if (unspent <= 0 || !fittedSections.TryGetValue(key, out var previous))
                                {
                                    continue;
                                }

                                var inspected = prepared[key];

                                // Keep complete fits and respect the remaining file slots.
                                if (previous.SourceCharacters >= inspected.SourceCharacters
                                    || (!bearingFiles.Contains(inspected.Section.FilePath) && bearingFiles.Count >= request.Limits.MaximumFiles))
                                {
                                    continue;
                                }

                                var allocationKey = CreateSourceAllocationKey(candidate);
                                var extra = Math.Min(unspent, request.Limits.MaximumPerFileSourceCharacters - fileSpend.GetValueOrDefault(allocationKey));
                                var allowance = previous.SourceCharacters + extra;
                                var fitted = inspected.SourceCharacters <= allowance
                                    ? inspected
                                    : FitPreparedSource(inspected, allowance, snapshot.Generation);
                                var additional = fitted.SourceCharacters - previous.SourceCharacters;

                                // Keep the prior fit when no complete source line can be added.
                                if (additional <= 0)
                                {
                                    continue;
                                }

                                fittedSections[key] = fitted;
                                allowances[key] = allowance;
                                fileSpend[allocationKey] = fileSpend.GetValueOrDefault(allocationKey) + additional;
                                unspent -= additional;
                                bearingFiles.Add(fitted.Section.FilePath);
                            }

                            // Deliver fitted sections and retain allocation evidence.
                            foreach (var candidate in orderedCandidates)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var key = CreateSectionKey(candidate);

                                // Skip candidates without fitted source.
                                if (!fittedSections.TryGetValue(key, out var projected))
                                {
                                    continue;
                                }

                                var sourceAllowance = allowances[key];
                                remainingSourceCharacters -= projected.SourceCharacters;
                                var unreclaimedSourceCharacters = ConsumeSourceCharacters(ref remainingSourceCharactersWithoutSuppression, projected.SourceCharacters);
                                usedForNewSourceCharacters += Math.Min(
                                    projected.SourceCharacters - unreclaimedSourceCharacters,
                                    Math.Max(0, reclaimedCharacters - usedForNewSourceCharacters));
                                selectedSections.Add(projected.Section);

                                // Record source ranges that contribute output.
                                if (projected.SourceCharacters > 0 && projected.Section.Source.NumberedLines.Count > 0)
                                {
                                    _ = selectedSourceFiles.Add(projected.Section.FilePath);

                                    // Count ranges emitted again after source reuse was rejected.
                                    if (reemissionKeys.Contains(key))
                                    {
                                        reEmittedRanges++;
                                    }

                                    // Retain digest-backed emission evidence for later reuse.
                                    if (projected.Section.Source.FileSha256 is not null)
                                    {
                                        emissionRecords.Add(new CodeExploreEmissionRecord(
                                            projected.Section.FilePath,
                                            projected.Section.Source.Range,
                                            projected.Section.Source.FileSha256,
                                            projected.Section.Source.RangeSha256,
                                            projected.SourceCharacters));
                                    }
                                }

                                // Use verified sections as associated-artifact origins.
                                if (CanUseProjectedSectionAsArtifactOrigin(projected))
                                {
                                    selectedArtifactOrigins.Add(candidate);
                                }

                                allocationFiles.Add(new CodeExploreAllocationFileSummary(
                                    projected.Section.FilePath,
                                    sourceAllowance,
                                    projected.SourceCharacters,
                                    projected.Section.Source.Completeness,
                                    IsUsefulCodeExploreSection(projected.Section),
                                    projected.Section.Source.OmittedRanges.Count > 0 ? projected.Section.Source.OmittedRanges[0] : default));
                                continuations.AddRange(projected.ContinuationTargets);

                                outputBoundReached |= projected.ContinuationTargets.Count > 0
                                    || projected.Section.Source.OmittedRanges.Any(IsOutputBoundOmission);
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                        {
                            timeReached = true;
                            omissions.Add(ModelVisibleStructuredFact.Exact(
                                $"The code exploration time limit was reached during {phase}."));
                        }
                    }

                    // Read associated artifacts only from admitted source origins.
                    if (!timeReached
                        && projection is not null
                        && request.AssociatedArtifacts != CodeExploreAssociatedArtifactsMode.Disabled
                        && sourceReader is ICodeExploreArtifactReader artifactReader
                        && selectedArtifactOrigins.Count > 0)
                    {
                        try
                        {
                            using var artifactTime = new ExplorationMeasurement(_timeProvider, "artifacts");
                            artifactProjection = await BuildAssociatedArtifactsAsync(
                                snapshot,
                                artifactReader,
                                request,
                                operationInterpretation,
                                selectedArtifactOrigins,
                                token);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                        {
                            artifactProjection = CreateTimedOutAssociatedArtifactProjection(
                                snapshot,
                                request,
                                selectedArtifactOrigins);
                        }
                    }

                    // Derive coverage and recovery metadata from the evidence actually retained for delivery.
                    using var assemblyTime = new ExplorationMeasurement(_timeProvider, "assembly");
                    var symbolResolutionComplete = !timeReached && omittedNamedFiles == 0
                        && resolutions.Count == anchors.Count
                        && resolutions.All(resolution => resolution.Outcome == CodeExploreResolutionOutcome.Resolved);
                    cancellationToken.ThrowIfCancellationRequested();
                    ensureCurrent(snapshot.Generation);
                    var hasUnloadedSource = selectedSections.Any(section => string.IsNullOrWhiteSpace(section.ProjectName));

                    // Disclose source coverage without full compilation evidence.
                    if (snapshot.Confidence < SemanticConfidenceLevel.FullSemantic || hasUnloadedSource)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact(
                            "Compiled-project coverage is partial; unloaded or uncompilable projects may be absent."));
                    }

                    // Disclose ambiguity alternatives omitted by request limits.
                    if (alternativesCapped)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact(
                            "One or more ambiguity alternative sets were capped by the request limits."));
                    }

                    // Disclose source omitted by output limits.
                    if (outputBoundReached)
                    {
                        omissions.Add(GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceSourceOutputBounds));
                    }

                    // Explain source replaced with visible-range back-references.
                    if (suppressedRanges > 0)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact(
                            "Unchanged source already visible in the current request was replaced with compact code_explore back-references."));
                    }

                    var missingSourceForResolvedAnchor = resolutions
                        .Where(resolution => resolution.Outcome == CodeExploreResolutionOutcome.Resolved)
                        .Any(resolution => !candidates.Any(candidate => candidate.AnchorKind == resolution.Kind
                            && string.Equals(candidate.Anchor, resolution.Input, StringComparison.Ordinal)));

                    // Disclose resolved anchors that have no source section.
                    if (missingSourceForResolvedAnchor)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact(
                            "One or more resolved anchors had no source-bearing declaration or path section."));
                    }

                    // Assemble coverage from retained source and resolution evidence.
                    var sourceComplete = !timeReached
                        && !missingSourceForResolvedAnchor
                        && selectedSections.All(section => section.Source.Completeness == CodeExploreSourceCompleteness.Complete)
                        && selectedSections.Sum(section => Math.Max(1, section.SemanticIdentities.Count))
                            + backReferences.Count
                            == candidates.Select(CreateSectionKey).Distinct(StringComparer.Ordinal).Count();
                    var sourceOmissions = selectedSections
                        .SelectMany(section => section.Source.OmittedRanges)
                        .Distinct(StringComparer.Ordinal);
                    flow = AttachCodeExploreSourceSections(flow, selectedSections);
                    var coverageOmissions = omissions
                        .Concat(sourceOmissions)
                        .Concat(resolutions
                            .Where(resolution => resolution.Outcome != CodeExploreResolutionOutcome.Resolved)
                            .Select(resolution => resolution.Reason))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    var coverage = new CodeExploreCoverage(
                        symbolResolutionComplete,
                        snapshot.Confidence == SemanticConfidenceLevel.FullSemantic && !hasUnloadedSource,
                        sourceComplete,
                        !timeReached && !outputBoundReached && !alternativesCapped && omittedNamedFiles == 0,
                        coverageOmissions);

                    // Account for source allocation and deduplicated visible ranges.
                    var spentSourceCharacters = availableSourceCharacters - remainingSourceCharacters;
                    var allocation = new CodeExploreAllocationSummary(
                        request.Limits.MaximumSourceCharacters,
                        reservedCharacters,
                        spentSourceCharacters,
                        CreateAllocationBudgetSource(operationBudget),
                        allocationFiles);
                    var deduplication = visibleSourceFrontier is null || dedupCandidateRanges == 0
                        ? null
                        : new CodeExploreDedupSummary(
                            dedupCandidateRanges,
                            coveredRanges,
                            suppressedRanges,
                            reEmittedRanges,
                            reclaimedCharacters,
                            usedForNewSourceCharacters,
                            dedupReasons.Order(StringComparer.Ordinal).ToArray());

                    // Build recovery targets from delivered source evidence.
                    var continuationTargets = CodeExploreContinuationPlanner.Create(
                        continuations.Concat(skippedContinuations),
                        emissionRecords,
                        backReferences,
                        snapshot.Generation,
                        _options.ContinuationMergeGapLines,
                        PathComparer);
                    operationBudget = UpdateAdaptiveBudgetScale(
                        operationBudget,
                        discovery,
                        artifactProjection?.Coverage);

                    // Derive evidence availability and presentation from the final recovery frontier.
                    var availability = CreateCodeExploreAvailability(
                        snapshot,
                        coverage,
                        resolutions,
                        selectedSections,
                        backReferences,
                        continuationTargets,
                        timeReached);
                    var presentation = CreateCodeExplorePresentation(
                        availability,
                        selectedSections,
                        backReferences,
                        continuationTargets,
                        coverageOmissions,
                        artifactProjection?.Coverage,
                        operationBudget.PresentationVerbosity);

                    // Summarize file relevance and assemble the completed exploration envelope.
                    var fileRelevance = CreateCodeExploreFileRelevanceSummaries(
                        candidateSummaries,
                        allocationFiles,
                        selectedSections,
                        backReferences,
                        continuationTargets,
                        operationInterpretation);
                    return new CodeExploreResult(
                        snapshot.Generation,
                        snapshot.Confidence,
                        resolutions,
                        selectedSections,
                        coverage,
                        coverageOmissions,
                        continuationTargets,
                        flow,
                        blastRadius,
                        operationInterpretation,
                        discovery,
                        candidateSummaries,
                        allocation,
                        backReferences,
                        deduplication,
                        emissionRecords,
                        artifactProjection?.Artifacts,
                        artifactProjection?.Coverage,
                        availability,
                        presentation,
                        operationBudget,
                        fileRelevance)
                    {
                        IsSourceContinuation = request.IsSourceContinuation,
                        RequestedMode = requestedMode,
                        ArtifactsRequested = artifactsRequested,
                    };
                },
                timeout,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            var partial = Volatile.Read(ref relationshipTimeout)?.Invoke();
            ensureCurrent(snapshot.Generation);
            cancellationToken.ThrowIfCancellationRequested();
            return partial ?? CreateUnavailableCodeExploreResult(readiness, request, fallbackInterpretation, CreateInitialTimeoutCodeExploreAvailability(readiness), fallbackBudget);
        }
    }

    /// <summary>Checks frontier ownership before considering range and digest evidence.</summary>
    internal static bool MatchesVisibleSource(ModelVisibleSourceEntry entry, WorkspaceId workspaceId, string repositoryPath, long generation, string relativePath, StringComparer comparer)
    {
        return entry.WorkspaceGeneration == generation && comparer.Equals(entry.FilePath, relativePath)
            && (entry.WorkspaceId is null || entry.WorkspaceId == workspaceId)
            && IsSameRepositoryPath(entry.RepositoryPath, repositoryPath, comparer);
    }

    /// <summary>Filters declarations in catalog order with policy decisions scoped to this pass.</summary>
    internal static CodeExploreDeclarationCatalogEntry[] GetAllowedCodeExploreCatalogEntries(
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> declarations,
        ICodeExploreSourceReader sourceReader,
        CancellationToken cancellationToken)
    {
        // Reuse both admissions and denials for interleaved declarations.
        var decisions = new Dictionary<string, bool>(PathComparer);
        var entries = new List<CodeExploreDeclarationCatalogEntry>();

        // Apply path-policy decisions to each declaration.
        foreach (var entry in declarations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Evaluate each source path once per pass.
            if (!decisions.TryGetValue(entry.FilePath, out var allowed))
            {
                allowed = sourceReader.IsPathAllowed(entry.FilePath);
                decisions.Add(entry.FilePath, allowed);
            }

            // Retain declarations from admitted paths.
            if (allowed)
            {
                entries.Add(entry);
            }
        }

        return [.. entries];
    }

    /// <summary>Discovers bounded syntax/path ownership without preparing compilations or generated documents.</summary>
    internal async Task<IReadOnlySet<ProjectId>> DiscoverCodeExploreCandidatesAsync(
        CodeExploreReadinessSnapshot readiness,
        CodeExploreRequest request,
        ICodeExploreSourceReader sourceReader,
        CancellationToken cancellationToken)
    {
        var solution = readiness.Solution ?? throw new InvalidOperationException("Code exploration requires a solution.");
        var repository = readiness.RepositoryPath ?? throw new InvalidOperationException("Code exploration requires a repository.");

        // Reuse complete compilation coverage without another scan.
        if (readiness.CompiledProjects.Count == solution.ProjectIds.Count)
        {
            return readiness.CompiledProjects;
        }

        // Interpret anchors and select symbol search terms.
        var interpretation = InterpretCodeExploreQuery(request.Query);
        var anchors = BuildCodeExploreAnchors(request, interpretation);
        var candidates = new HashSet<ProjectId>();
        string[] symbols = anchors.Count == 0
            ? [.. interpretation.ExactIdentifiers.Concat(interpretation.QualifiedNames).Distinct(StringComparer.Ordinal)]
            : [.. anchors.Where(anchor => !IsCodeExplorePathAnchor(anchor)).Select(anchor => anchor.Value)];

        // Find owners for admitted path anchors.
        foreach (var anchor in anchors.Where(IsCodeExplorePathAnchor))
        {
            string? path;
            try
            {
                path = NormalizeScope(anchor.Value, repository);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or UnauthorizedAccessException)
            {
                continue;
            }

            // Add owners of the exact admitted path.
            if (path is not null && sourceReader.IsPathAllowed(path))
            {
                candidates.UnionWith(FindDocumentsByPath(solution, path).Select(document => document.Project.Id));
            }

            // Match filenames when no directory is supplied.
            if (!anchor.Value.Contains('/') && !anchor.Value.Contains('\\'))
            {
                candidates.UnionWith(solution.Projects.Where(project => project.Documents.Any(document => document.FilePath is { } documentPath
                    && Path.GetFileName(documentPath).Equals(Path.GetFileName(path), PathComparison)
                    && sourceReader.IsPathAllowed(documentPath))).Select(project => project.Id));
            }
        }

        // Rank syntax owners for symbol or natural-language discovery.
        if (symbols.Length > 0 || anchors.Count == 0)
        {
            // Preserve executable subject matches before a term-heavy project can consume the shortlist.
            var subjects = anchors.Count == 0 && solution.ProjectIds.Count > request.Limits.MaximumAnchors
                ? GetExecutionSubjects(
                    interpretation,
                    ClassifyNaturalLanguageIntent(request, interpretation),
                    request.Query,
                    CodeExploreQueryIntentPolicy.Analyze(request.Query).ConsumedTerms)
                : [];
            var scores = new Dictionary<ProjectId, (bool Exact, bool Operation, int Score)>();
            var inspected = 0;
            var maximumDocuments = (int)Math.Clamp(_options.MaximumNaturalLanguageCandidateSummaries * 16L, 64, 4096);

            // Score projects within the document limit.
            foreach (var project in solution.Projects)
            {
                var score = 0;
                var exact = false;
                var operation = false;

                // Inspect names and execution subjects in ordinary documents.
                foreach (var document in project.Documents)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Stop at the document scan limit.
                    if (inspected++ >= maximumDocuments)
                    {
                        break;
                    }

                    // Skip documents without admitted physical paths.
                    if (document.FilePath is not { } path || !sourceReader.IsPathAllowed(path))
                    {
                        continue;
                    }

                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFileNameWithoutExtension(path) };
                    var root = await document.GetSyntaxRootAsync(cancellationToken);

                    // Inspect declarations when syntax is available.
                    if (root is not null)
                    {
                        var checkOperation = subjects.Length > 0 && !operation && !IsGeneratedPath(path)
                            && !IsTestProjectNameOrPath(project.Name, Path.GetRelativePath(repository, path));

                        // Collect names and detect the requested operation.
                        foreach (var declaration in EnumerateCodeExploreCatalogDeclarations(root))
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            // Prefer executable methods that match the subject.
                            if (checkOperation && !operation && declaration is MethodDeclarationSyntax method
                                && HasMethodBody(method))
                            {
                                operation = GetExecutionFocus(
                                    method.Identifier.ValueText,
                                    (method.Parent as TypeDeclarationSyntax)?.Identifier.ValueText,
                                    method.Modifiers.Any(SyntaxKind.PublicKeyword),
                                    subjects,
                                    interpretation) >= ExecutionFocus.Operation;
                            }

                            // Retain direct declaration names for project matching.
                            foreach (var token in declaration.ChildTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken)))
                            {
                                names.Add(token.ValueText);
                            }
                        }
                    }

                    // Give exact symbol names priority in project ranking.
                    if (symbols.Any(symbol => names.Contains(ExtractSymbolSearchTerm(LooksLikeDocumentationId(symbol) ? symbol[2..] : symbol))))
                    {
                        exact = true;
                        score += 1000;
                    }

                    var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    // Collect name terms for broader relevance scoring.
                    foreach (var name in names)
                    {
                        AddCodeExploreTerms(terms, new HashSet<string>(StringComparer.OrdinalIgnoreCase), name);
                    }

                    score += GetCodeExploreTermCoverage(terms.ToArray(), interpretation.Terms).Length;
                }

                // Retain projects with name or operation evidence.
                if (score > 0 || operation)
                {
                    scores[project.Id] = (subjects.Length > 0 && exact, operation, score);
                }

                // Stop project scanning at the document limit.
                if (inspected >= maximumDocuments)
                {
                    break;
                }
            }

            // Select strongest owners with stable ordering for equal scores.
            var declaredOrder = solution.ProjectIds.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
            candidates.UnionWith(scores
                .OrderByDescending(pair => pair.Value.Exact)
                .ThenByDescending(pair => pair.Value.Operation)
                .ThenByDescending(pair => pair.Value.Score)
                .ThenBy(pair => declaredOrder[pair.Key])
                .Take(Math.Max(1, request.Limits.MaximumAnchors))
                .Select(pair => pair.Key));

            // Generated declarations have no ordinary syntax candidate. Exact absence needs the remaining scope.
            if (anchors.Any(anchor => !IsCodeExplorePathAnchor(anchor))
                && scores.Count == 0)
            {
                candidates.UnionWith(solution.ProjectIds);
            }
        }

        // Reuse prepared projects when discovery finds no owner.
        if (candidates.Count == 0)
        {
            candidates.UnionWith(readiness.CompiledProjects);
        }

        // Include transitive prerequisites after selecting candidate owners.
        var graph = solution.GetProjectDependencyGraph();

        // Include each owner's transitive prerequisites.
        foreach (var id in candidates.ToArray())
        {
            candidates.UnionWith(graph.GetProjectsThatThisProjectTransitivelyDependsOn(id));
        }

        return candidates;
    }

    private CodeExploreAvailability? CreateInitialCodeExploreAvailability(
        CodeExploreReadinessSnapshot snapshot)
    {
        // Report missing workspace state before compilation readiness.
        if (snapshot.Solution is null || string.IsNullOrWhiteSpace(snapshot.RepositoryPath))
        {
            var status = snapshot.Confidence == SemanticConfidenceLevel.None
                ? CodeExploreAvailabilityStatus.SemanticWorkspaceUnavailable
                : CodeExploreAvailabilityStatus.SemanticReadinessBelowMinimum;
            var reason = snapshot.Confidence == SemanticConfidenceLevel.None
                ? _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityWorkspaceUnavailable)
                : _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityReadinessNoProjectState);
            return new CodeExploreAvailability(
                status,
                reason,
                true,
                snapshot.Confidence,
                SemanticConfidenceLevel.PartialCompilation,
                true,
                [new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.WaitForWorkspace,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionWaitForWorkspaceLoading))]);
        }

        // Require minimum semantic confidence for exploration.
        if (snapshot.Confidence < SemanticConfidenceLevel.PartialCompilation)
        {
            return new CodeExploreAvailability(
                CodeExploreAvailabilityStatus.SemanticReadinessBelowMinimum,
                _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityReadinessBelowMinimum),
                true,
                snapshot.Confidence,
                SemanticConfidenceLevel.PartialCompilation,
                true,
                [new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.WaitForWorkspace,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionWaitForWorkspacePartialCompilation))]);
        }

        // Report the absence of compiled project evidence.
        if (snapshot.CompiledProjects.Count == 0)
        {
            return new CodeExploreAvailability(
                CodeExploreAvailabilityStatus.NoCompiledProjects,
                _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityNoCompiledProjects),
                true,
                snapshot.Confidence,
                SemanticConfidenceLevel.PartialCompilation,
                true,
                [new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.OpenWorkspace,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionOpenWorkspaceNoCompiledProjects))]);
        }

        return null;
    }

    private CodeExploreAvailability CreateInitialTimeoutCodeExploreAvailability(
        CodeExploreReadinessSnapshot snapshot)
    {
        // Describe the timeout before source evidence could be projected.
        return new CodeExploreAvailability(
            CodeExploreAvailabilityStatus.TimedOutPartial,
            _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityTimedOutBeforeProjection),
            true,
            snapshot.Confidence,
            SemanticConfidenceLevel.PartialCompilation,
            true,
            [new CodeExploreNextActionHint(
                CodeExploreNextActionKind.RefineAnchor,
                _prompts.Get(PromptFileNames.ToolCodeExploreActionRefineAnchorPreProjectionTimeout))]);
    }

    private CodeExploreResult CreateUnavailableCodeExploreResult(
        CodeExploreReadinessSnapshot snapshot,
        CodeExploreRequest request,
        CodeExploreQueryInterpretation interpretation,
        CodeExploreAvailability availability,
        CodeExploreAdaptiveBudget adaptiveBudget)
    {
        // Record unavailable source coverage and the unused allocation budget.
        var coverage = new CodeExploreCoverage(
            false,
            false,
            false,
            true,
            [availability.Reason]);

        // Retain the requested source budget without allocating unavailable evidence.
        var allocation = new CodeExploreAllocationSummary(
            request.Limits.MaximumSourceCharacters,
            0,
            0,
            CreateAllocationBudgetSource(adaptiveBudget),
            []);
        var presentation = CreateCodeExplorePresentation(
            availability,
            [],
            [],
            [],
            coverage.Omissions,
            null,
            adaptiveBudget.PresentationVerbosity);

        // Return the captured readiness identity with no fabricated source sections.
        return new CodeExploreResult(
            snapshot.SourceGeneration,
            snapshot.Confidence,
            [],
            [],
            coverage,
            coverage.Omissions,
            [],
            QueryInterpretation: interpretation,
            Allocation: allocation,
            Availability: availability,
            Presentation: presentation,
            AdaptiveBudget: adaptiveBudget,
            FileRelevance: []);
    }

    private static CodeExploreRepositoryScale CreateUnknownCodeExploreRepositoryScale(
        int associatedArtifactCandidateCount)
    {
        // Preserve artifact demand without inventing unknown repository measurements.
        return new CodeExploreRepositoryScale(
            CodeExploreRepositoryScaleTier.Unknown,
            0,
            0,
            0,
            0,
            0,
            null,
            null,
            null,
            associatedArtifactCandidateCount);
    }

    private static CodeExploreRepositoryScale CreateCodeExploreRepositoryScale(
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreSourceReader sourceReader,
        int? declarationCatalogEntryCount,
        bool? declarationCatalogComplete,
        int associatedArtifactCandidateCount,
        CancellationToken cancellationToken)
    {
        // Count admitted projects and documents within fixed limits.
        var projectRecords = new List<CodeExploreScaleProject>();
        var inspectedProjects = 0;
        var inspectedDocuments = 0;

        // Measure projects until a scale scan limit is reached.
        foreach (var project in snapshot.Solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Stop at the project scan limit.
            if (inspectedProjects >= MaximumCodeExploreScaleProjects)
            {
                break;
            }

            inspectedProjects++;
            var record = CreatePolicyAdmittedScaleProject(
                project,
                sourceReader,
                ref inspectedDocuments,
                cancellationToken);

            // Retain projects with admitted metadata or source.
            if (record.ProjectFileAllowed || record.DocumentCount > 0)
            {
                projectRecords.Add(record);
            }

            // Stop project scanning at the document limit.
            if (inspectedDocuments >= MaximumCodeExploreScaleDocuments)
            {
                break;
            }
        }

        // Derive scale from admitted project records.
        var records = projectRecords.ToArray();
        var totalDocuments = records.Sum(record => record.DocumentCount);
        var compiledDocuments = records
            .Where(record => snapshot.CompiledProjects.Contains(record.Project.Id))
            .Sum(record => record.DocumentCount);
        var compiledProjectCount = records.Count(record => snapshot.CompiledProjects.Contains(record.Project.Id));
        var generatedDocuments = records.Sum(record => record.GeneratedDocumentCount);
        int? targetFrameworkCount = null;
        var tier = SelectCodeExploreRepositoryScaleTier(
            records.Length,
            totalDocuments,
            compiledDocuments,
            declarationCatalogEntryCount);
        return new CodeExploreRepositoryScale(
            tier,
            records.Length,
            compiledProjectCount,
            totalDocuments,
            compiledDocuments,
            generatedDocuments,
            targetFrameworkCount,
            declarationCatalogEntryCount,
            declarationCatalogComplete,
            associatedArtifactCandidateCount);
    }

    private static CodeExploreScaleProject CreatePolicyAdmittedScaleProject(
        Project project,
        ICodeExploreSourceReader sourceReader,
        ref int inspectedDocuments,
        CancellationToken cancellationToken)
    {
        // Count admitted source and conventional generated documents.
        var documentCount = 0;
        var generatedDocumentCount = 0;

        // Inspect documents within the shared scale scan limit.
        foreach (var document in project.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Stop before the document scan limit is exceeded.
            if (inspectedDocuments >= MaximumCodeExploreScaleDocuments)
            {
                break;
            }

            inspectedDocuments++;

            // Count only documents with admitted physical paths.
            if (document.FilePath is not { } path || !sourceReader.IsPathAllowed(path))
            {
                continue;
            }

            documentCount++;

            // Count generated filenames separately from ordinary source.
            if (IsGeneratedPath(document.FilePath ?? document.Name))
            {
                generatedDocumentCount++;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var projectFileAllowed = project.FilePath is { } projectPath && sourceReader.IsPathAllowed(projectPath);
        return new CodeExploreScaleProject(
            project,
            projectFileAllowed,
            documentCount,
            generatedDocumentCount);
    }

    private static CodeExploreRepositoryScaleTier SelectCodeExploreRepositoryScaleTier(
        int projectCount,
        int totalDocuments,
        int compiledDocuments,
        int? declarationCatalogEntryCount)
    {
        // Use the larger document observation to select the repository tier.
        var effectiveDocuments = Math.Max(totalDocuments, compiledDocuments);
        var declarations = declarationCatalogEntryCount ?? 0;

        // Keep scale unknown when no repository measurements are available.
        if (projectCount == 0 && effectiveDocuments == 0 && declarations == 0)
        {
            return CodeExploreRepositoryScaleTier.Unknown;
        }

        // Select the smallest measured repository envelope.
        if (projectCount <= 2 && effectiveDocuments <= 25 && declarations <= 800)
        {
            return CodeExploreRepositoryScaleTier.Tiny;
        }

        // Select the small repository envelope.
        if (projectCount <= 8 && effectiveDocuments <= 120 && declarations <= 4_000)
        {
            return CodeExploreRepositoryScaleTier.Small;
        }

        // Select the medium repository envelope.
        if (projectCount <= 30 && effectiveDocuments <= 600 && declarations <= 18_000)
        {
            return CodeExploreRepositoryScaleTier.Medium;
        }

        // Select the large envelope before the largest fallback tier.
        if (projectCount <= 120 && effectiveDocuments <= 2_500 && declarations <= 60_000)
        {
            return CodeExploreRepositoryScaleTier.Large;
        }

        return CodeExploreRepositoryScaleTier.VeryLarge;
    }

    private CodeExploreRequest ApplyCodeExploreAdaptiveDefaults(
        CodeExploreRequest request,
        CodeExploreRepositoryScale repositoryScale,
        out CodeExploreAdaptiveBudget adaptiveBudget)
    {
        // Select adaptive defaults only for requests that permit them.
        var envelope = _options.AdaptiveSizingEnabled && request.UseAdaptiveDefaults
            ? _options.GetTier(repositoryScale.Tier)
            : null;
        var originalLimits = request.Limits;
        var limits = envelope is not null
            ? originalLimits with
            {
                MaximumFiles = AdaptiveCap(originalLimits.MaximumFiles, envelope.MaximumFiles, _options.Limits.MaximumFiles),
                MaximumSourceCharacters = AdaptiveCap(originalLimits.MaximumSourceCharacters, envelope.MaximumSourceCharacters, _options.Limits.MaximumSourceCharacters),
                MaximumPerFileSourceCharacters = AdaptiveCap(originalLimits.MaximumPerFileSourceCharacters, envelope.MaximumPerFileSourceCharacters, _options.Limits.MaximumPerFileSourceCharacters),
            }
            : originalLimits;

        // Record the selected envelope and its effective limits.
        var budgetSource = envelope is not null
            ? $"repository scale {repositoryScale.Tier} configured adaptive defaults applied within request/model source limits"
            : $"repository scale {repositoryScale.Tier}; adaptation disabled, explicit request, or unknown scale; configured source limits retained";
        adaptiveBudget = new CodeExploreAdaptiveBudget(
            repositoryScale,
            limits.MaximumFiles,
            limits.MaximumSourceCharacters,
            limits.MaximumPerFileSourceCharacters,
            ResolveNaturalLanguageCandidateSummaryLimit(limits.MaximumSourceCharacters, 0, 0),
            envelope?.RecommendedFollowUpCount ?? 0,
            envelope?.PresentationVerbosity ?? CodeExplorePresentationVerbosity.Standard,
            budgetSource,
            AdaptiveDefaultsApplied: envelope is not null);
        return request with { Limits = limits, UseAdaptiveDefaults = request.UseAdaptiveDefaults };
    }

    private static int AdaptiveCap(int requested, int tier, int configured)
    {
        return configured == int.MaxValue ? requested : Math.Min(requested, tier);
    }

    private static CodeExploreAdaptiveBudget UpdateAdaptiveBudgetScale(
        CodeExploreAdaptiveBudget adaptiveBudget,
        CodeExploreDiscoverySummary? discovery,
        CodeExploreArtifactCoverage? artifactCoverage)
    {
        // Attach later discovery observations without changing the selected envelope.
        var current = adaptiveBudget.RepositoryScale;
        var updated = current with
        {
            DeclarationCatalogEntryCount = discovery?.CatalogEntryCount ?? current.DeclarationCatalogEntryCount,
            DeclarationCatalogComplete = discovery?.CatalogComplete ?? current.DeclarationCatalogComplete,
            AssociatedArtifactCandidateCount = artifactCoverage?.CandidateCount ?? current.AssociatedArtifactCandidateCount,
        };
        var budgetSource = discovery is null
            ? adaptiveBudget.BudgetSource
            : adaptiveBudget.BudgetSource + "; declaration-catalog observations attached after envelope selection";
        return adaptiveBudget with
        {
            RepositoryScale = updated,
            BudgetSource = budgetSource,
        };
    }

    private static string CreateAllocationBudgetSource(CodeExploreAdaptiveBudget adaptiveBudget)
    {
        return adaptiveBudget.BudgetSource
            + "; request.maximumSourceCharacters after reserved metadata, plus relevance-aware per-file allocation";
    }

    private static async Task<CodeExploreSectionCandidate[]> ClusterNearbySourceCandidatesAsync(
        IReadOnlyList<CodeExploreSectionCandidate> candidates,
        IReadOnlyDictionary<string, CodeExploreSelectedRelevance> selectedRelevance,
        CodeExploreQueryInterpretation queryInterpretation,
        int maximumPerFileSourceCharacters,
        CancellationToken cancellationToken)
    {
        var clustered = new List<CodeExploreSectionCandidate>();

        // Cluster source only within the same allocation file.
        foreach (var fileGroup in candidates.GroupBy(CreateSourceAllocationKey, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var eligible = fileGroup
                .Where(candidate => IsClusterableSourceCandidate(candidate)
                    && !IsExactSelectedSourceCandidate(candidate, selectedRelevance, queryInterpretation))
                .OrderBy(candidate => candidate.Span?.Start)
                .ToArray();
            clustered.AddRange(fileGroup.Where(candidate => !IsClusterableSourceCandidate(candidate)
                || IsExactSelectedSourceCandidate(candidate, selectedRelevance, queryInterpretation)));

            // Skip files without source that can be clustered.
            if (eligible.Length == 0)
            {
                continue;
            }

            var document = eligible[0].Document
                ?? throw new InvalidOperationException("Clustered source requires a loaded document.");
            var text = await document.GetTextAsync(cancellationToken);
            var current = eligible[0];

            // Merge nearby supporting ranges without absorbing primary anchors.
            foreach (var next in eligible.Skip(1))
            {
                // Keep natural-language anchors independently fundable even beside a large helper.
                var bothSupporting = current.Importance == CodeExploreSourceImportance.Supporting
                    && next.Importance == CodeExploreSourceImportance.Supporting;

                // Merge only ranges that fit the file allowance and cluster gap.
                if ((selectedRelevance.Count == 0 || bothSupporting)
                    && CanClusterSourceCandidates(current, next, text, maximumPerFileSourceCharacters))
                {
                    current = MergeSourceCandidates(current, next);
                    continue;
                }

                clustered.Add(current);
                current = next;
            }

            clustered.Add(current);
        }

        return
        [
            .. clustered
                .OrderByDescending(candidate => candidate.IsFlowSpine)
                .ThenByDescending(candidate => candidate.Importance)
                .ThenBy(candidate => IsExactSelectedSourceCandidate(
                    candidate,
                    selectedRelevance,
                    queryInterpretation) ? 0 : 1)
                .ThenBy(candidate => candidate.Priority)
                .ThenBy(candidate => candidate.AllocationRank ?? int.MaxValue)
                .ThenBy(candidate => candidate.FilePath, PathComparer)
                .ThenBy(candidate => candidate.Span?.Start ?? candidate.PreferredLine ?? 0)
                .ThenBy(candidate => candidate.Identity?.Id ?? string.Empty, StringComparer.Ordinal),
        ];
    }

    private static bool IsClusterableSourceCandidate(CodeExploreSectionCandidate candidate)
    {
        return candidate.Document is not null
            && candidate.Span is not null
            && candidate.Identity is not null
            && candidate.SelectionMode == CodeExplorePathSelectionMode.Auto
            && candidate.ExpectedFileSha256 is null
            && candidate.ExpectedWorkspaceGeneration is null;
    }

    private static bool CanClusterSourceCandidates(
        CodeExploreSectionCandidate current,
        CodeExploreSectionCandidate next,
        SourceText text,
        int maximumPerFileSourceCharacters)
    {
        // Require source spans from the same loaded document.
        if (current.Document?.Id != next.Document?.Id
            || current.Span is not { } currentSpan
            || next.Span is not { } nextSpan)
        {
            return false;
        }

        var union = TextSpan.FromBounds(
            Math.Min(currentSpan.Start, nextSpan.Start),
            Math.Max(currentSpan.End, nextSpan.End));

        // Reject a merged span larger than the file allowance.
        if (union.Length > maximumPerFileSourceCharacters)
        {
            return false;
        }

        // Require adjacent ranges to stay within the configured line gap.
        var currentEnd = Math.Max(currentSpan.End - 1, currentSpan.Start);
        var currentEndLine = text.Lines.GetLineFromPosition(Math.Min(currentEnd, text.Length)).LineNumber;
        var nextStartLine = text.Lines.GetLineFromPosition(Math.Min(nextSpan.Start, text.Length)).LineNumber;
        return nextStartLine - currentEndLine - 1 <= MaximumSourceClusterGapLines;
    }

    private static CodeExploreSectionCandidate MergeSourceCandidates(
        CodeExploreSectionCandidate current,
        CodeExploreSectionCandidate next)
    {
        // Combine source spans and distinct semantic identities.
        var currentSpan = current.Span
            ?? throw new InvalidOperationException("Clustered source requires a current source span.");
        var nextSpan = next.Span
            ?? throw new InvalidOperationException("Clustered source requires a next source span.");
        var identities = CreateSectionIdentities(current)
            .Concat(CreateSectionIdentities(next))
            .DistinctBy(identity => identity.Id, StringComparer.Ordinal)
            .ToArray();
        return current with
        {
            Span = TextSpan.FromBounds(
                Math.Min(currentSpan.Start, nextSpan.Start),
                Math.Max(currentSpan.End, nextSpan.End)),
            Identity = identities[0],
            Location = MergeClusteredLocations(current.Location, next.Location),
            AdditionalIdentities = identities.Skip(1).ToArray(),
            Priority = Math.Min(current.Priority, next.Priority),
            PreferredLine = MinNullable(current.PreferredLine, next.PreferredLine),
            EndLine = MaxNullable(current.EndLine, next.EndLine),
            AllocationRank = current.AllocationRank is { } currentRank
                ? next.AllocationRank is { } nextRank
                    ? Math.Min(currentRank, nextRank)
                    : currentRank
                : next.AllocationRank,
            Importance = MaxSourceImportance(current.Importance, next.Importance),
            IsFlowSpine = current.IsFlowSpine || next.IsFlowSpine,
            SelectionReason = "Nearby selected declarations were clustered into one exact contiguous source range.",
        };
    }

    private static CodeExploreSourceImportance MaxSourceImportance(
        CodeExploreSourceImportance left,
        CodeExploreSourceImportance right)
    {
        return (CodeExploreSourceImportance)Math.Max((int)left, (int)right);
    }

    private static CodeExploreLocation? MergeClusteredLocations(
        CodeExploreLocation? current,
        CodeExploreLocation? next)
    {
        // Use the next location when the current range is absent.
        if (current is null)
        {
            return next;
        }

        // Keep the current location when the next range is absent.
        if (next is null)
        {
            return current;
        }

        // Preserve the outermost source positions in the merged location.
        var startColumn = current.Range.StartLine <= next.Range.StartLine
            ? current.Range.StartColumn
            : next.Range.StartColumn;
        var endColumn = current.Range.EndLine >= next.Range.EndLine
            ? current.Range.EndColumn
            : next.Range.EndColumn;
        return current with
        {
            Range = new SourceRange(
                Math.Min(current.Range.StartLine, next.Range.StartLine),
                startColumn,
                Math.Max(current.Range.EndLine, next.Range.EndLine),
                endColumn),
        };
    }

    private static int? MinNullable(int? left, int? right)
    {
        return left is null ? right : right is null ? left : Math.Min(left.Value, right.Value);
    }

    private static int? MaxNullable(int? left, int? right)
    {
        return left is null ? right : right is null ? left : Math.Max(left.Value, right.Value);
    }

    private static IReadOnlySet<string> GetBroadContainerSourceCandidateKeys(
        IReadOnlyList<CodeExploreSectionCandidate> candidates,
        IReadOnlyDictionary<string, CodeExploreSelectedRelevance> selectedRelevance,
        CodeExploreQueryInterpretation queryInterpretation,
        int maximumPerFileSourceCharacters)
    {
        var suppressed = new HashSet<string>(StringComparer.Ordinal);

        // Replace broad type containers when focused members carry stronger evidence.
        foreach (var candidate in candidates)
        {
            // Preserve exact selections and skip non-container candidates.
            if (candidate.Span is not { } containerSpan
                || candidate.Identity is not { } identity
                || !IsTypeDeclarationKind(identity.Kind)
                || IsExactSelectedSourceCandidate(candidate, selectedRelevance, queryInterpretation))
            {
                continue;
            }

            var moreSpecificCandidates = candidates.Where(other =>
                !ReferenceEquals(other, candidate)
                && PathComparer.Equals(other.FilePath, candidate.FilePath)
                && other.Span is { } memberSpan
                && containerSpan.Contains(memberSpan)
                && containerSpan != memberSpan)
                .ToArray();
            var hasExactMember = moreSpecificCandidates.Any(other =>
                IsExactSelectedSourceCandidate(other, selectedRelevance, queryInterpretation));
            var isBroadCompanion = string.Equals(
                candidate.SelectionReason,
                NaturalLanguageCompanionSourceReason,
                StringComparison.Ordinal);
            var hasPrimaryMember = moreSpecificCandidates.Any(other => string.Equals(
                other.SelectionReason,
                NaturalLanguageAnchorSourceReason,
                StringComparison.Ordinal));

            // Suppress containers whose focused members should receive the source budget.
            if (hasExactMember
                || (isBroadCompanion && hasPrimaryMember)
                || (containerSpan.Length > maximumPerFileSourceCharacters
                    && moreSpecificCandidates.Length > 0))
            {
                _ = suppressed.Add(CreateSectionKey(candidate));
            }
        }

        return suppressed;
    }

    private static IReadOnlyList<CodeExploreSourceAllocationCandidate> CreateSourceAllocationCandidates(
        IReadOnlyList<CodeExploreSectionCandidate> candidates,
        IReadOnlyDictionary<string, CodeExploreSelectedRelevance> selectedRelevance,
        CodeExploreQueryInterpretation queryInterpretation)
    {
        // Derive file demand from candidate relevance and source importance.
        var files = candidates
            .GroupBy(CreateSourceAllocationKey, StringComparer.Ordinal)
            .Select(group =>
            {
                var fileCandidates = group.ToArray();
                var relevance = fileCandidates
                    .Select(candidate => candidate.Identity is null
                        ? null
                        : selectedRelevance.GetValueOrDefault(candidate.Identity.Id))
                    .Where(item => item is not null)
                    .Cast<CodeExploreSelectedRelevance>()
                    .OrderByDescending(item => item.Score)
                    .ToArray();

                // Use semantic relevance or the candidate-priority fallback score.
                var rawScore = relevance.Length > 0
                    ? relevance[0].Score + Math.Min(5, relevance.Skip(1).Sum(item => item.Score) / 100.0)
                    : fileCandidates.Max(candidate => candidate.Priority switch
                    {
                        <= 0 => 50,
                        1 => 10,
                        2 => 3,
                        _ => 1,
                    });
                var allocationRank = relevance
                    .Select(item => item.Rank)
                    .Concat(fileCandidates
                        .Select(candidate => candidate.AllocationRank)
                        .Where(rank => rank.HasValue)
                        .Select(rank => rank.GetValueOrDefault()))
                    .DefaultIfEmpty(fileCandidates.Min(candidate => Math.Max(1, candidate.Priority + 1)))
                    .Min();
                var isFlowSpine = fileCandidates.Any(candidate => candidate.IsFlowSpine);
                var isPinned = fileCandidates.Any(candidate => IsExactSelectedSourceCandidate(
                        candidate,
                        selectedRelevance,
                        queryInterpretation)
                    || candidate.Importance == CodeExploreSourceImportance.Pinned
                    || candidate.AnchorKind == CodeExploreAnchorKind.Path
                    || candidate.Priority == 0
                    || candidate.SelectionMode != CodeExplorePathSelectionMode.Auto);
                var isGenerated = fileCandidates.All(candidate =>
                    candidate.Location?.IsGenerated ?? IsGeneratedPath(candidate.FilePath));
                var isTest = fileCandidates.All(candidate => IsTestProjectNameOrPath(
                    candidate.Location?.ProjectName ?? string.Empty,
                    candidate.FilePath));
                var sourceWorth = isPinned
                    ? 1.0
                    : isGenerated
                    ? CodeExploreRelevancePolicy.GeneratedScoreMultiplier
                    : isTest
                        ? CodeExploreRelevancePolicy.TestScoreMultiplier
                        : 1.0;
                return new
                {
                    StableKey = group.Key,
                    RawScore = rawScore,
                    IsPinned = isPinned,
                    IsFlowSpine = isFlowSpine,
                    SourceWorth = sourceWorth,
                    AllocationRank = allocationRank,
                };
            })
            .ToArray();

        // Normalize file scores for the source-allocation planner.
        var maximumRawScore = files
            .Select(file => file.RawScore)
            .DefaultIfEmpty(1)
            .Max();
        return files
            .Select(file => new CodeExploreSourceAllocationCandidate(
                file.StableKey,
                (50 * file.RawScore / Math.Max(1, maximumRawScore)) * (file.IsFlowSpine ? 2 : 1),
                file.SourceWorth,
                file.IsPinned,
                file.IsFlowSpine,
                file.AllocationRank))
            .ToArray();
    }

    private static Dictionary<string, int> ReservePrimarySource(
        IReadOnlyList<CodeExploreSectionCandidate> ordered,
        IReadOnlyDictionary<string, ProjectedCodeExploreSection> prepared,
        CodeExploreSourceAllocationPlan filePlan,
        CancellationToken cancellationToken)
    {
        var reservations = new Dictionary<string, int>(StringComparer.Ordinal);

        // Reserve each file's budget for primary declarations before supporting source.
        foreach (var file in ordered.GroupBy(CreateSourceAllocationKey, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Skip files without an allocation reservation.
            if (!filePlan.Reservations.TryGetValue(file.Key, out var budget))
            {
                continue;
            }

            // Suppressed, unavailable and secondary ranges have no claim on the primary reservation.
            var primary = file.Where(candidate => candidate.Importance != CodeExploreSourceImportance.Supporting)
                .Select(candidate => (Key: CreateSectionKey(candidate), Candidate: candidate))
                .Where(item => prepared.GetValueOrDefault(item.Key)?.SourceCharacters > 0)
                .Select((item, index) => new CodeExploreSourceAllocationCandidate(
                    item.Key,
                    index == 0 ? 2 : 1,
                    1,
                    item.Candidate.Importance == CodeExploreSourceImportance.Pinned,
                    item.Candidate.IsFlowSpine,
                    index,
                    prepared[item.Key].SourceCharacters))
                .ToArray();

            // Keep normal allocation when primary ranges do not compete for space.
            if (primary.Length < 2 || primary.Sum(item => (long)item.RequiredCharacters) <= budget)
            {
                continue;
            }

            // Reuse demand-capped fairness. The ordinary slack pass reclaims partial-line leftovers.
            var plan = CodeExploreSourceAllocationPlanner.Create(primary, budget, primary.Length, budget);

            // Record the fair reservation for each candidate in this file.
            foreach (var candidate in file)
            {
                var key = CreateSectionKey(candidate);
                reservations[key] = plan.Reservations.GetValueOrDefault(key);
            }
        }

        return reservations;
    }

    private static bool IsExactSelectedSourceCandidate(
        CodeExploreSectionCandidate candidate,
        IReadOnlyDictionary<string, CodeExploreSelectedRelevance> selectedRelevance,
        CodeExploreQueryInterpretation queryInterpretation)
    {
        // Recognize exact semantic selections before testing interpreted anchors.
        if (CreateSectionIdentities(candidate).Any(identity =>
            selectedRelevance.TryGetValue(identity.Id, out var relevance)
            && HasExactCandidateReason(relevance.Reasons)))
        {
            return true;
        }

        // Match explicit symbol and path anchors in the query interpretation.
        return candidate.AnchorKind switch
        {
            CodeExploreAnchorKind.SymbolId => queryInterpretation.StableSymbolIds.Contains(
                candidate.Anchor,
                StringComparer.Ordinal),
            CodeExploreAnchorKind.Path => queryInterpretation.PathLikeSpans.Any(path =>
                PathComparer.Equals(path, candidate.Anchor)),
            _ => false,
        };
    }

    private static string CreateSourceAllocationKey(CodeExploreSectionCandidate candidate)
    {
        var normalized = candidate.FilePath.Replace('\\', '/');
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }

    private CodeExploreResult CreateRelationshipTimeoutResult(
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreSourceReader reader,
        CodeExploreSourceText? capture,
        CodeExploreSectionCandidate primary,
        ProjectedCodeExploreSection verified,
        string digest,
        CodeExploreAnchorResolution[] resolutions,
        string[] priorOmissions,
        CodeExploreMode requestedMode,
        bool artifactsRequested,
        CodeExploreAdaptiveBudget budget)
    {
        // Only publish the verified range under the same invocation's current authorization.
        var allowed = verified.IsSourceGenerated || (capture is not null
            && reader.IsPathAllowed(primary.FilePath) && reader.IsCaptureCurrent(capture));
        var section = verified.Section;
        CodeExploreFileSection[] sections = allowed ? [section] : [];
        var targets = allowed ? verified.ContinuationTargets : [];
        CodeExploreEmissionRecord[] emissions = allowed
            ? [new(section.FilePath, section.Source.Range, digest, section.Source.RangeSha256, verified.SourceCharacters)]
            : [];

        // No partial relationship counts have been committed. Supply a retry for the primary symbol.
        var omissions = priorOmissions.ToList();
        omissions.Add(ModelVisibleStructuredFact.Exact("The code exploration time limit was reached during relationship analysis; results are incomplete."));
        var reason = omissions[^1];

        // Include source omissions only when the verified primary range remains admitted.
        if (allowed)
        {
            omissions.AddRange(section.Source.OmittedRanges);
        }

        // Disclose source that no longer passes current verification.
        else
        {
            omissions.Add(ModelVisibleStructuredFact.Exact("The current primary source could not be verified and was omitted."));
        }

        var coverage = new CodeExploreCoverage(false, snapshot.Confidence == SemanticConfidenceLevel.FullSemantic, false, false, omissions);
        var retries = new List<CodeExploreContinuationTarget>();

        // Offer a symbol retry only when its primary source remains admitted.
        if (allowed && primary.Identity is { } identity)
        {
            AddBlastContinuation(retries, snapshot, identity.Id);
        }

        var impact = new CodeExploreBlastRadius([], 0, 0, 0, 0, 0, 0, 0, 0, [reason], retries)
        {
            UniqueCallers = 0,
            UniqueImplementations = 0,
            SearchIncomplete = true,
        };
        var flow = requestedMode == CodeExploreMode.Flow
            ? new CodeExploreFlow([], [], [], [], [], new SemanticTraversalSummary(0, 0, false, false, false, false, true, [reason]))
            : null;
        var availability = CreateCodeExploreAvailability(snapshot, coverage, resolutions, sections, [], targets, timeReached: true);
        return new CodeExploreResult(
            snapshot.Generation,
            snapshot.Confidence,
            resolutions,
            sections,
            coverage,
            omissions,
            targets,
            flow,
            impact,
            Emissions: emissions,
            Availability: availability,
            Presentation: CreateCodeExplorePresentation(availability, sections, [], targets, omissions, null, budget.PresentationVerbosity),
            AdaptiveBudget: budget)
        {
            RequestedMode = requestedMode,
            ArtifactsRequested = artifactsRequested,
        };
    }

    private CodeExploreAvailability CreateCodeExploreAvailability(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreCoverage coverage,
        IReadOnlyList<CodeExploreAnchorResolution> resolutions,
        IReadOnlyList<CodeExploreFileSection> sections,
        IReadOnlyList<CodeExploreBackReference> backReferences,
        IReadOnlyList<CodeExploreContinuationTarget> continuationTargets,
        bool timeReached)
    {
        // Determine whether retained source or reusable evidence is visible.
        var hasVisibleSource = sections.Any(section => section.Source.NumberedLines.Count > 0)
            || backReferences.Count > 0;

        // Report partial timeout evidence before other availability states.
        if (timeReached)
        {
            var reason = hasVisibleSource || resolutions.Count > 0 || continuationTargets.Count > 0
                ? _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityTimedOutWithEvidence)
                : _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityTimedOutWithoutEvidence);
            return new CodeExploreAvailability(
                CodeExploreAvailabilityStatus.TimedOutPartial,
                reason,
                true,
                snapshot.Confidence,
                SemanticConfidenceLevel.PartialCompilation,
                continuationTargets.Count == 0,
                CreateTimeoutAvailabilityActions(continuationTargets));
        }

        // Keep single-project coverage distinct from full-solution availability.
        if (IsProjectScopedCodeExploreSnapshot(snapshot))
        {
            var canRefineAnchor = !hasVisibleSource
                && resolutions.Count > 0
                && resolutions.All(resolution => resolution.Outcome == CodeExploreResolutionOutcome.NotFound);
            return CreateProjectScopedCodeExploreAvailability(
                snapshot,
                hasVisibleSource,
                canRefineAnchor);
        }

        // Report unmatched anchors when no visible source was retained.
        if (!hasVisibleSource
            && resolutions.Count > 0
            && resolutions.All(resolution => resolution.Outcome == CodeExploreResolutionOutcome.NotFound))
        {
            return new CodeExploreAvailability(
                CodeExploreAvailabilityStatus.NoMatchingDeclarations,
                _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityNoMatches),
                true,
                snapshot.Confidence,
                SemanticConfidenceLevel.PartialCompilation,
                true,
                [new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.RefineAnchor,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionRefineAnchorNoMatches))]);
        }

        // Distinguish policy restrictions from an ordinary absence of matches.
        if (!hasVisibleSource && HasPolicySourceOmission(resolutions, sections, coverage.Omissions))
        {
            return new CodeExploreAvailability(
                CodeExploreAvailabilityStatus.NoSourceAfterPolicy,
                _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityNoSourceAfterPolicy),
                false,
                snapshot.Confidence,
                SemanticConfidenceLevel.PartialCompilation,
                true,
                [new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.AskUser,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionAskForPolicySemantic))]);
        }

        return new CodeExploreAvailability(
            CodeExploreAvailabilityStatus.Available,
            _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityAvailable),
            false,
            snapshot.Confidence,
            SemanticConfidenceLevel.PartialCompilation,
            !coverage.SourceComplete,
            []);
    }

    private static bool IsProjectScopedCodeExploreSnapshot(AdvancedSemanticSnapshot snapshot)
    {
        return Path.GetExtension(snapshot.WorkspacePath).Equals(".csproj", StringComparison.OrdinalIgnoreCase);
    }

    private CodeExploreAvailability CreateProjectScopedCodeExploreAvailability(
        AdvancedSemanticSnapshot snapshot,
        bool hasVisibleSource,
        bool canRefineAnchor)
    {
        var actions = new List<CodeExploreNextActionHint>();

        // Prefer returned source when project-scoped evidence is available.
        if (hasVisibleSource)
        {
            actions.Add(new CodeExploreNextActionHint(
                CodeExploreNextActionKind.UseReturnedSource,
                _prompts.Get(PromptFileNames.ToolCodeExploreActionUseReturnedSourceProjectScoped)));
        }

        // Suggest a narrower anchor when no source matches were found.
        else if (canRefineAnchor)
        {
            actions.Add(new CodeExploreNextActionHint(
                CodeExploreNextActionKind.RefineAnchor,
                _prompts.Get(PromptFileNames.ToolCodeExploreActionRefineAnchorNoMatches)));
        }

        actions.Add(new CodeExploreNextActionHint(
            CodeExploreNextActionKind.UseGranularFallback,
            _prompts.Get(PromptFileNames.ToolCodeExploreActionUseGranularFallbackProjectScoped)));
        actions.Add(new CodeExploreNextActionHint(
            CodeExploreNextActionKind.OpenWorkspace,
            _prompts.Get(PromptFileNames.ToolCodeExploreActionOpenWorkspaceProjectScoped)));
        var reason = _prompts.Render(
            PromptFileNames.ToolCodeExploreAvailabilityProjectScopedPartial,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["WorkspaceFileName"] = Path.GetFileName(snapshot.WorkspacePath),
            });
        return new CodeExploreAvailability(
            CodeExploreAvailabilityStatus.ProjectScopedPartial,
            reason,
            true,
            snapshot.Confidence,
            SemanticConfidenceLevel.PartialCompilation,
            true,
            actions);
    }

    private IReadOnlyList<CodeExploreNextActionHint> CreateTimeoutAvailabilityActions(
        IReadOnlyList<CodeExploreContinuationTarget> continuationTargets)
    {
        // Prefer the first retained continuation after a partial timeout.
        if (continuationTargets.Count > 0)
        {
            var first = continuationTargets[0];
            return [new CodeExploreNextActionHint(
                CodeExploreNextActionKind.FollowContinuation,
                _prompts.Get(PromptFileNames.ToolCodeExploreActionFollowContinuationTimeout),
                first.FilePath,
                CreateContinuationRange(first),
                first.Anchor)];
        }

        return [new CodeExploreNextActionHint(
            CodeExploreNextActionKind.RefineAnchor,
            _prompts.Get(PromptFileNames.ToolCodeExploreActionRefineAnchorTimeoutWithoutContinuation))];
    }

    private static bool HasPolicySourceOmission(
        IReadOnlyList<CodeExploreAnchorResolution> resolutions,
        IReadOnlyList<CodeExploreFileSection> sections,
        IReadOnlyList<string> omissions)
    {
        return resolutions.Any(resolution => resolution.Outcome == CodeExploreResolutionOutcome.Omitted)
            || sections.Any(section => section.Source.Completeness is CodeExploreSourceCompleteness.Omitted or CodeExploreSourceCompleteness.Drifted)
            || omissions.Any(omission => omission.Contains("policy", StringComparison.OrdinalIgnoreCase)
                || omission.Contains("outside", StringComparison.OrdinalIgnoreCase)
                || omission.Contains("drift", StringComparison.OrdinalIgnoreCase)
                || omission.Contains("could not be read", StringComparison.OrdinalIgnoreCase));
    }

    private CodeExplorePresentation CreateCodeExplorePresentation(
        CodeExploreAvailability availability,
        IReadOnlyList<CodeExploreFileSection> sections,
        IReadOnlyList<CodeExploreBackReference> backReferences,
        IReadOnlyList<CodeExploreContinuationTarget> continuationTargets,
        IReadOnlyList<string> omissions,
        CodeExploreArtifactCoverage? artifactCoverage,
        CodeExplorePresentationVerbosity verbosity)
    {
        // Derive guarantees, omissions, and next actions from the retained evidence.
        var guarantees = CreateSourceGuarantees(sections, backReferences, verbosity);
        var notShownTargets = CreateNotShownTargets(continuationTargets, omissions, artifactCoverage, verbosity);
        var nextActions = CreatePresentationNextActions(availability, guarantees, continuationTargets, verbosity);

        // Summarize the same evidence used by the detailed presentation fields.
        var summary = CreatePresentationSummary(
            availability,
            guarantees,
            notShownTargets,
            continuationTargets,
            verbosity);

        // Publish one consistent presentation projection.
        return new CodeExplorePresentation(summary, guarantees, notShownTargets, nextActions);
    }

    private IReadOnlyList<CodeExploreSourceGuarantee> CreateSourceGuarantees(
        IReadOnlyList<CodeExploreFileSection> sections,
        IReadOnlyList<CodeExploreBackReference> backReferences,
        CodeExplorePresentationVerbosity verbosity)
    {
        var maximumGuarantees = _options.MaximumPresentationGuarantees;
        var guarantees = new List<CodeExploreSourceGuarantee>();

        // Describe current source guarantees in stable file order.
        foreach (var section in sections.OrderBy(section => section.FilePath, PathComparer).ThenBy(section => section.Source.Range.StartLine))
        {
            // Stop before the guarantee count exceeds its limit.
            if (guarantees.Count >= maximumGuarantees)
            {
                break;
            }

            var source = section.Source;
            var hasCurrentSource = source.NumberedLines.Count > 0 && source.FileSha256 is not null;

            // Classify the guarantee from source completeness and digest evidence.
            var kind = source.Completeness switch
            {
                CodeExploreSourceCompleteness.Complete when hasCurrentSource && source.RangeSha256 is not null => CodeExploreSourceGuaranteeKind.ReadEquivalent,
                CodeExploreSourceCompleteness.Partial when hasCurrentSource => CodeExploreSourceGuaranteeKind.Partial,
                CodeExploreSourceCompleteness.Drifted => CodeExploreSourceGuaranteeKind.Drifted,
                _ => CodeExploreSourceGuaranteeKind.Omitted,
            };
            var readEquivalent = kind == CodeExploreSourceGuaranteeKind.ReadEquivalent;

            // Select wording for the established guarantee kind.
            var promptFileName = kind switch
            {
                CodeExploreSourceGuaranteeKind.ReadEquivalent => PromptFileNames.ToolCodeExploreSourceGuaranteeReadEquivalent,
                CodeExploreSourceGuaranteeKind.Partial => PromptFileNames.ToolCodeExploreSourceGuaranteePartial,
                CodeExploreSourceGuaranteeKind.Drifted => PromptFileNames.ToolCodeExploreSourceGuaranteeDrifted,
                _ => PromptFileNames.ToolCodeExploreSourceGuaranteeOmitted,
            };
            var message = _prompts.Render(
                promptFileName,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["FilePath"] = section.FilePath,
                    ["SourceRange"] = FormatSourceRange(source.Range),
                });
            guarantees.Add(new CodeExploreSourceGuarantee(
                kind,
                section.FilePath,
                source.Range,
                hasCurrentSource,
                false,
                hasCurrentSource,
                readEquivalent,
                source.FileSha256,
                source.RangeSha256,
                section.SemanticIdentities.Select(identity => identity.Id).Take(_options.MarkdownMaximumSemanticIdentities).ToArray(),
                BoundPresentationText(message, _options.MaximumPresentationGuaranteeCharacters)));
        }

        // Add guarantees for unchanged source retained by back-reference.
        foreach (var reference in backReferences.OrderBy(reference => reference.FilePath, PathComparer).ThenBy(reference => reference.Range.StartLine))
        {
            // Keep reused-source guarantees within the same presentation limit.
            if (guarantees.Count >= maximumGuarantees)
            {
                break;
            }

            var message = _prompts.Render(
                PromptFileNames.ToolCodeExploreSourceGuaranteeBackReference,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["FilePath"] = reference.FilePath,
                    ["SourceRange"] = FormatSourceRange(reference.Range),
                    ["HolderId"] = reference.HolderId,
                    ["ToolCallId"] = reference.ToolCallId,
                });
            guarantees.Add(new CodeExploreSourceGuarantee(
                CodeExploreSourceGuaranteeKind.BackReference,
                reference.FilePath,
                reference.Range,
                true,
                false,
                true,
                true,
                reference.FileSha256,
                reference.RangeSha256,
                reference.SymbolIds.Take(_options.MarkdownMaximumSemanticIdentities).ToArray(),
                BoundPresentationText(message, _options.MaximumPresentationGuaranteeCharacters)));
        }

        return guarantees;
    }

    private IReadOnlyList<CodeExploreNotShownTarget> CreateNotShownTargets(
        IReadOnlyList<CodeExploreContinuationTarget> continuationTargets,
        IReadOnlyList<string> omissions,
        CodeExploreArtifactCoverage? artifactCoverage,
        CodeExplorePresentationVerbosity verbosity)
    {
        var maximumTargets = _options.MaximumPresentationNotShownTargets;
        var targets = new List<CodeExploreNotShownTarget>();

        // Show source continuations before other omissions.
        foreach (var continuation in continuationTargets)
        {
            // Keep source targets within the presentation limit.
            if (targets.Count >= maximumTargets)
            {
                break;
            }

            AddNotShownTarget(targets, new CodeExploreNotShownTarget(
                CodeExploreNotShownTargetKind.Source,
                continuation.FilePath,
                CreateContinuationRange(continuation),
                BoundPresentationText(continuation.Reason, _options.MaximumPresentationContinuationReasonCharacters),
                continuation.Anchor,
                continuation.ExpectedFileSha256,
                continuation.WorkspaceGeneration));
        }

        // Add artifact continuations after source targets.
        foreach (var continuation in artifactCoverage?.ContinuationTargets ?? [])
        {
            // Keep artifact targets within the presentation limit.
            if (targets.Count >= maximumTargets)
            {
                break;
            }

            AddNotShownTarget(targets, new CodeExploreNotShownTarget(
                CodeExploreNotShownTargetKind.Artifact,
                continuation.FilePath,
                CreateArtifactContinuationRange(continuation),
                BoundPresentationText(continuation.Reason, _options.MaximumPresentationContinuationReasonCharacters),
                continuation.FilePath,
                continuation.ExpectedFileSha256,
                continuation.WorkspaceGeneration));
        }

        var remainingSlots = Math.Max(0, maximumTargets - targets.Count);

        // Fill remaining slots with distinct general omissions.
        foreach (var omission in omissions.Distinct(StringComparer.Ordinal).Take(remainingSlots))
        {
            AddNotShownTarget(targets, new CodeExploreNotShownTarget(
                CodeExploreNotShownTargetKind.General,
                null,
                null,
                BoundPresentationText(omission, _options.MaximumPresentationOmissionCharacters)));
        }

        return targets;
    }

    private static void AddNotShownTarget(
        List<CodeExploreNotShownTarget> targets,
        CodeExploreNotShownTarget target)
    {
        var key = $"{target.Kind}:{target.FilePath}:{target.Range?.StartLine}:{target.Range?.EndLine}:{target.ContinuationAnchor}:{target.Reason}";

        // Retain each omitted target only once.
        if (!targets.Any(existing => string.Equals(
            $"{existing.Kind}:{existing.FilePath}:{existing.Range?.StartLine}:{existing.Range?.EndLine}:{existing.ContinuationAnchor}:{existing.Reason}",
            key,
            StringComparison.Ordinal)))
        {
            targets.Add(target);
        }
    }

    private static SourceRange? CreateContinuationRange(CodeExploreContinuationTarget continuation)
    {
        // A continuation needs a starting line to define its range.
        if (continuation.StartLine is not { } startLine)
        {
            return null;
        }

        return new SourceRange(startLine, 1, continuation.EndLine ?? startLine, 1);
    }

    private static SourceRange? CreateArtifactContinuationRange(CodeExploreArtifactContinuationTarget continuation)
    {
        // An artifact continuation needs a starting line to define its range.
        if (continuation.StartLine is not { } startLine)
        {
            return null;
        }

        return new SourceRange(startLine, 1, continuation.EndLine ?? startLine, 1);
    }

    private IReadOnlyList<CodeExploreNextActionHint> CreatePresentationNextActions(
        CodeExploreAvailability availability,
        IReadOnlyList<CodeExploreSourceGuarantee> guarantees,
        IReadOnlyList<CodeExploreContinuationTarget> continuationTargets,
        CodeExplorePresentationVerbosity verbosity)
    {
        var maximumActions = _options.MaximumPresentationNextActions;
        var actions = new List<CodeExploreNextActionHint>();

        // Keep availability-specific actions before source recovery hints.
        foreach (var action in availability.RecommendedActions)
        {
            AddPresentationAction(actions, action, maximumActions);
        }

        var returnedSource = guarantees.FirstOrDefault(guarantee => guarantee.Kind == CodeExploreSourceGuaranteeKind.ReadEquivalent);

        // Prefer verified returned source over another file read.
        if (returnedSource is not null)
        {
            AddPresentationAction(
                actions,
                new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.UseReturnedSource,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionUseReturnedSourceSourceGuarantee),
                    returnedSource.FilePath,
                    returnedSource.Range),
                maximumActions);
        }

        var backReference = guarantees.FirstOrDefault(guarantee => guarantee.Kind == CodeExploreSourceGuaranteeKind.BackReference);

        // Point to unchanged source already visible by reference.
        if (backReference is not null)
        {
            AddPresentationAction(
                actions,
                new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.UseBackReference,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionUseBackReferences),
                    backReference.FilePath,
                    backReference.Range),
                maximumActions);
        }

        // Offer the first focused source continuation.
        if (continuationTargets.Count > 0)
        {
            var continuation = continuationTargets[0];
            AddPresentationAction(
                actions,
                new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.FollowContinuation,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionFollowContinuationPartialSource),
                    continuation.FilePath,
                    CreateContinuationRange(continuation),
                    continuation.Anchor),
                maximumActions);
        }

        // Use a granular fallback when no direct action is available.
        if (actions.Count == 0 && availability.GranularFallbackMayHelp)
        {
            AddPresentationAction(
                actions,
                new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.UseGranularFallback,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionUseGranularFallbackSpecificGap)),
                maximumActions);
        }

        return actions;
    }

    private static void AddPresentationAction(
        List<CodeExploreNextActionHint> actions,
        CodeExploreNextActionHint action,
        int maximumActions)
    {
        // Stop adding actions at the presentation limit.
        if (actions.Count >= maximumActions)
        {
            return;
        }

        var key = $"{action.Kind}:{action.FilePath}:{action.Range?.StartLine}:{action.Range?.EndLine}:{action.ContinuationAnchor}";

        // Retain each action and continuation location only once.
        if (!actions.Any(existing => string.Equals(
            $"{existing.Kind}:{existing.FilePath}:{existing.Range?.StartLine}:{existing.Range?.EndLine}:{existing.ContinuationAnchor}",
            key,
            StringComparison.Ordinal)))
        {
            actions.Add(action);
        }
    }

    private string GetPromptValue(string promptFileName)
    {
        return _prompts.Get(promptFileName).TrimEnd('\r', '\n');
    }

    private string RenderPromptValue(
        string promptFileName,
        IReadOnlyDictionary<string, string> tokens)
    {
        return _prompts.Render(promptFileName, tokens).TrimEnd('\r', '\n');
    }

    private string CreatePresentationSummary(
        CodeExploreAvailability availability,
        IReadOnlyList<CodeExploreSourceGuarantee> guarantees,
        IReadOnlyList<CodeExploreNotShownTarget> notShownTargets,
        IReadOnlyList<CodeExploreContinuationTarget> continuationTargets,
        CodeExplorePresentationVerbosity verbosity)
    {
        var parts = new List<string>
        {
            RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceSummaryAvailability,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Status"] = availability.Status.ToString(),
                    ["Reason"] = availability.Reason,
                }),
        };
        var readEquivalentCount = guarantees.Count(guarantee => guarantee.Kind == CodeExploreSourceGuaranteeKind.ReadEquivalent);

        // Summarize source with complete read-equivalent guarantees.
        if (readEquivalentCount > 0)
        {
            parts.Add(RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceSummaryReadEquivalent,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Count"] = readEquivalentCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }));
        }

        var partialCount = guarantees.Count(guarantee => guarantee.Kind == CodeExploreSourceGuaranteeKind.Partial);

        // Summarize source returned only in part.
        if (partialCount > 0)
        {
            parts.Add(RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceSummaryPartial,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Count"] = partialCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }));
        }

        var backReferenceCount = guarantees.Count(guarantee => guarantee.Kind == CodeExploreSourceGuaranteeKind.BackReference);

        // Summarize unchanged source retained by reference.
        if (backReferenceCount > 0)
        {
            parts.Add(RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceSummaryBackReference,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Count"] = backReferenceCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }));
        }

        // Include the number of source continuations.
        if (continuationTargets.Count > 0)
        {
            parts.Add(RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceSummaryContinuationTargets,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Count"] = continuationTargets.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }));
        }

        // Include omitted-target counts outside compact mode.
        if (notShownTargets.Count > 0 && verbosity != CodeExplorePresentationVerbosity.Compact)
        {
            parts.Add(RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceSummaryNotShown,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Count"] = notShownTargets.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }));
        }

        var maximumCharacters = _options.MaximumPresentationSummaryCharacters;
        return BoundPresentationText(string.Join(' ', parts), maximumCharacters);
    }

    private IReadOnlyList<CodeExploreFileRelevanceSummary> CreateCodeExploreFileRelevanceSummaries(
        IReadOnlyList<CodeExploreCandidateSummary>? candidateSummaries,
        IReadOnlyList<CodeExploreAllocationFileSummary> allocationFiles,
        IReadOnlyList<CodeExploreFileSection> sections,
        IReadOnlyList<CodeExploreBackReference> backReferences,
        IReadOnlyList<CodeExploreContinuationTarget> continuationTargets,
        CodeExploreQueryInterpretation interpretation)
    {
        var candidatesByPath = new Dictionary<string, List<CodeExploreCandidateSummary>>(PathComparer);

        // Group candidate evidence by source path.
        foreach (var summary in candidateSummaries ?? [])
        {
            var path = GetCandidateSummaryPath(summary);

            // Skip summaries without source paths.
            if (path is null)
            {
                continue;
            }

            // Create a per-file candidate list on first use.
            if (!candidatesByPath.TryGetValue(path, out var summaries))
            {
                summaries = [];
                candidatesByPath.Add(path, summaries);
            }

            summaries.Add(summary);
        }

        // Combine source, allocation, and recovery evidence by file.
        var allocationByPath = allocationFiles
            .GroupBy(file => file.FilePath, PathComparer)
            .ToDictionary(
                group => group.Key,
                group => new CodeExploreAllocationFileSummary(
                    group.Key,
                    group.Sum(file => file.AllowedCharacters),
                    group.Sum(file => file.SpentCharacters),
                    group.Max(file => file.Completeness),
                    group.Any(file => file.UsefulSection),
                    group.Select(file => file.OmissionReason).FirstOrDefault(reason => reason is not null)),
                PathComparer);
        var sectionSourceCharacters = sections
            .GroupBy(section => section.FilePath, PathComparer)
            .ToDictionary(
                group => group.Key,
                group => group.Sum(section => section.Source.NumberedLines.Sum(line => line.Length)),
                PathComparer);
        var returnedSourcePaths = sections
            .Where(section => section.Source.NumberedLines.Count > 0)
            .Select(section => section.FilePath)
            .ToHashSet(PathComparer);
        var backReferencePaths = backReferences
            .Select(reference => reference.FilePath)
            .ToHashSet(PathComparer);
        var continuationPaths = continuationTargets
            .Select(target => target.FilePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path ?? string.Empty)
            .ToHashSet(PathComparer);
        var paths = candidatesByPath.Keys
            .Concat(allocationByPath.Keys)
            .Concat(sectionSourceCharacters.Keys)
            .Concat(backReferencePaths)
            .Concat(continuationPaths)
            .Distinct(PathComparer)
            .ToArray();
        var results = new List<CodeExploreFileRelevanceSummary>();

        // Summarize relevance and output for each observed path.
        foreach (var path in paths)
        {
            candidatesByPath.TryGetValue(path, out var summaries);
            summaries ??= [];
            allocationByPath.TryGetValue(path, out var allocation);
            sectionSourceCharacters.TryGetValue(path, out var spentFromSections);
            var reasons = summaries.Aggregate(
                CodeExploreSelectionReason.None,
                (current, summary) => current | summary.Reasons);
            var band = ResolveFileRelevanceBand(summaries, reasons);
            var allocated = allocation?.AllowedCharacters ?? 0;
            var spent = allocation?.SpentCharacters ?? spentFromSections;
            var sourceCliffed = allocation is { AllowedCharacters: 0, SpentCharacters: 0, OmissionReason: { } omissionReason }
                && omissionReason.Contains("cliffed by relevance-aware allocation", StringComparison.OrdinalIgnoreCase);
            var outputStatus = ResolveFileOutputStatus(
                path,
                allocation,
                spent,
                returnedSourcePaths,
                backReferencePaths,
                continuationPaths);
            results.Add(new CodeExploreFileRelevanceSummary(
                path,
                0,
                band,
                reasons,
                summaries.Count(summary => summary.Selected),
                CountFileQueryTermCoverage(path, interpretation),
                sourceCliffed,
                allocated,
                spent,
                CreateFileRelevanceReason(band, sourceCliffed),
                outputStatus));
        }

        return results
            .OrderBy(summary => summary.Band)
            .ThenByDescending(summary => summary.SelectedSymbolCount)
            .ThenByDescending(summary => summary.AllocatedCharacters)
            .ThenByDescending(summary => summary.SpentCharacters)
            .ThenByDescending(summary => summary.QueryTermCoverage)
            .ThenBy(summary => summary.FilePath, PathComparer)
            .Take(_options.MaximumFileRelevanceSummaries)
            .Select((summary, index) => summary with { Rank = index + 1 })
            .ToArray();
    }

    private static string? GetCandidateSummaryPath(CodeExploreCandidateSummary summary)
    {
        // Prefer the explicit candidate path over its location fallback.
        if (!string.IsNullOrWhiteSpace(summary.FilePath))
        {
            return summary.FilePath;
        }

        return string.IsNullOrWhiteSpace(summary.Location?.FilePath)
            ? null
            : summary.Location.FilePath;
    }

    private static CodeExploreFileRelevanceBand ResolveFileRelevanceBand(
        IReadOnlyList<CodeExploreCandidateSummary> summaries,
        CodeExploreSelectionReason reasons)
    {
        // Treat pinned and flow-spine evidence as primary source.
        if ((reasons & (CodeExploreSelectionReason.Pinned | CodeExploreSelectionReason.FlowSpine)) != 0)
        {
            return CodeExploreFileRelevanceBand.Primary;
        }

        // Prefer distinctive or qualified declarations over supporting matches.
        if (summaries.Any(summary => summary.Tier <= CodeExploreCandidateTier.DistinctiveIdentifier)
            || (reasons & CodeExploreSelectionReason.QualifiedName) != 0)
        {
            return CodeExploreFileRelevanceBand.Strong;
        }

        // Classify graph-connected and multi-term evidence as supporting source.
        if (summaries.Any(summary => summary.Tier <= CodeExploreCandidateTier.GraphConnected)
            || (reasons & (CodeExploreSelectionReason.MultiTerm | CodeExploreSelectionReason.CoLocated | CodeExploreSelectionReason.GraphConnected)) != 0)
        {
            return CodeExploreFileRelevanceBand.Supporting;
        }

        return CodeExploreFileRelevanceBand.Peripheral;
    }

    private static int CountFileQueryTermCoverage(string filePath, CodeExploreQueryInterpretation interpretation)
    {
        var fileTerms = CreateCanonicalCodeExploreTermSet([filePath]);
        var queryTerms = CreateCanonicalCodeExploreTermSet(
            interpretation.Terms.Concat(interpretation.ExactIdentifiers));
        return queryTerms.Count(fileTerms.Contains);
    }

    private static CodeExploreFileOutputStatus ResolveFileOutputStatus(
        string filePath,
        CodeExploreAllocationFileSummary? allocation,
        int spentCharacters,
        IReadOnlySet<string> returnedSourcePaths,
        IReadOnlySet<string> backReferencePaths,
        IReadOnlySet<string> continuationPaths)
    {
        // Report source delivery before reference-only evidence.
        if (spentCharacters > 0 || returnedSourcePaths.Contains(filePath))
        {
            return CodeExploreFileOutputStatus.SourceReturned;
        }

        // Distinguish reused source from newly emitted source.
        if (backReferencePaths.Contains(filePath))
        {
            return CodeExploreFileOutputStatus.BackReferenceOnly;
        }

        // Identify files retained only as follow-up targets.
        if (continuationPaths.Contains(filePath))
        {
            return CodeExploreFileOutputStatus.ContinuationOnly;
        }

        // Keep output status unknown without allocation evidence.
        if (allocation is null)
        {
            return CodeExploreFileOutputStatus.Unknown;
        }

        return allocation.Completeness is CodeExploreSourceCompleteness.Omitted or CodeExploreSourceCompleteness.Drifted
            ? CodeExploreFileOutputStatus.OmittedByPolicyOrSafety
            : CodeExploreFileOutputStatus.Unknown;
    }

    private static string CreateFileRelevanceReason(
        CodeExploreFileRelevanceBand band,
        bool sourceCliffed)
    {
        // Explain the relevance band before adding allocation detail.
        var baseReason = band switch
        {
            CodeExploreFileRelevanceBand.Primary => "Primary source allocation from pinned or flow-spine evidence.",
            CodeExploreFileRelevanceBand.Strong => "Strong source allocation from exact, qualified, or distinctive declaration evidence.",
            CodeExploreFileRelevanceBand.Supporting => "Supporting source allocation from multi-term, co-located, or graph-connected evidence.",
            _ => "Peripheral evidence retained primarily as a focused follow-up target.",
        };
        return sourceCliffed
            ? baseReason + " Source was not emitted because relevance-aware allocation preserved budget for stronger files."
            : baseReason;
    }

    private static string FormatSourceRange(SourceRange range)
    {
        return $"L{range.StartLine}-L{range.EndLine}";
    }

    private static string BoundPresentationText(string value, int maximumCharacters)
    {
        return BoundText(value.ReplaceLineEndings(" ").Trim(), maximumCharacters);
    }

    private static int ConsumeSourceCharacters(ref int remainingSourceCharacters, int sourceCharacters)
    {
        // Do not consume source capacity for an empty section.
        if (sourceCharacters <= 0)
        {
            return 0;
        }

        var consumed = Math.Min(Math.Max(remainingSourceCharacters, 0), sourceCharacters);
        remainingSourceCharacters = Math.Max(0, remainingSourceCharacters - sourceCharacters);
        return consumed;
    }

    private static bool CanUseProjectedSectionAsArtifactOrigin(ProjectedCodeExploreSection projected)
    {
        return projected.Section.Source.FileSha256 is not null
            && projected.Section.Source.Completeness is CodeExploreSourceCompleteness.Complete
                or CodeExploreSourceCompleteness.Partial;
    }

    private CodeExploreContinuationTarget CreateSkippedCandidateContinuation(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreSectionCandidate candidate,
        string reason)
    {
        // Capture the skipped candidate's path and available line range.
        var relativePath = ToRepositoryRelativePath(candidate.FilePath, snapshot.RepositoryPath);
        var range = candidate.Location?.Range;
        var startLine = range?.StartLine ?? candidate.PreferredLine;
        var endLine = candidate.EndLine ?? range?.EndLine;

        // Preserve an explicit selection mode or infer one from the retained range.
        var mode = candidate.SelectionMode != CodeExplorePathSelectionMode.Auto
            ? candidate.SelectionMode
            : startLine is null
                ? CodeExplorePathSelectionMode.WholeFile
                : endLine is null
                    ? CodeExplorePathSelectionMode.TailWindow
                    : CodeExplorePathSelectionMode.ExactLineRange;

        // Return a bounded retry target with its original identity checks.
        return new CodeExploreContinuationTarget(
            CodeExploreAnchorKind.Path,
            relativePath,
            relativePath,
            startLine,
            endLine,
            mode == CodeExplorePathSelectionMode.TailWindow,
            mode,
            candidate.ExpectedFileSha256,
            candidate.ExpectedWorkspaceGeneration ?? snapshot.Generation,
            RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceSkippedCandidateRetry,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Reason"] = reason,
                }));
    }

    private async Task<CodeExploreArtifactProjection> BuildAssociatedArtifactsAsync(
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreArtifactReader artifactReader,
        CodeExploreRequest request,
        CodeExploreQueryInterpretation queryInterpretation,
        IReadOnlyList<CodeExploreSectionCandidate> selectedSourceCandidates,
        CancellationToken cancellationToken)
    {
        var origins = selectedSourceCandidates
            .DistinctBy(CreateSectionKey)
            .Select(candidate => CreateArtifactOrigin(snapshot, candidate))
            .ToArray();
        var inspectedDirectories = new HashSet<string>(PathComparer);
        var candidates = new List<CodeExploreArtifactCandidate>();
        var logicalCandidates = new List<CodeExploreLogicalArtifactCandidate>();
        var candidateKeys = new HashSet<CodeExploreArtifactCandidateKey>(CodeExploreArtifactCandidateKeyComparer.Instance);
        var logicalCandidateKeys = new HashSet<string>(StringComparer.Ordinal);
        var omissions = new List<string>();
        var candidateAttempts = 0;
        var policyExcludedCandidates = 0;
        var candidateLimitReached = false;
        var exactNameLookups = new CodeExploreExactNameLookupState(
            Math.Min(_options.MaximumExactNameArtifactLiterals, request.Limits.MaximumAssociatedArtifactCandidates),
            Math.Min(_options.MaximumExactNameArtifactLookups, (int)Math.Min(int.MaxValue, (long)request.Limits.MaximumAssociatedArtifactCandidates * 2)));

        CodeExploreArtifactCandidateAdmission AddCandidate(CodeExploreArtifactCandidate candidate)
        {
            // Stop admission when discovery capacity is exhausted.
            if (!TryContinueArtifactCandidateDiscovery())
            {
                return CodeExploreArtifactCandidateAdmission.LimitReached;
            }

            var key = CreateArtifactCandidateKey(candidate);

            // Skip physical artifact candidates already considered.
            if (!candidateKeys.Add(key))
            {
                return CodeExploreArtifactCandidateAdmission.Duplicate;
            }

            candidateAttempts++;
            var probe = artifactReader.ProbeArtifactPath(candidate.FilePath);

            // Reject unsupported paths before reading artifact content.
            if (!probe.IsSupported)
            {
                policyExcludedCandidates++;
                omissions.Add(CreateArtifactCandidateRejectionOmission(snapshot, candidate, probe.RejectionReason));
                return CodeExploreArtifactCandidateAdmission.Rejected;
            }

            candidates.Add(candidate);
            return CodeExploreArtifactCandidateAdmission.Accepted;
        }

        CodeExploreArtifactCandidateAdmission AddLogicalCandidate(CodeExploreLogicalArtifactCandidate candidate)
        {
            // Apply the shared discovery limit to logical references.
            if (!TryContinueArtifactCandidateDiscovery())
            {
                return CodeExploreArtifactCandidateAdmission.LimitReached;
            }

            var key = CreateLogicalArtifactCandidateKey(candidate);

            // Skip logical artifact references already considered.
            if (!logicalCandidateKeys.Add(key))
            {
                return CodeExploreArtifactCandidateAdmission.Duplicate;
            }

            candidateAttempts++;
            logicalCandidates.Add(candidate);
            return CodeExploreArtifactCandidateAdmission.Accepted;
        }

        bool TryContinueArtifactCandidateDiscovery()
        {
            // Permit discovery only while candidate capacity remains.
            if (!candidateLimitReached
                && candidateAttempts < request.Limits.MaximumAssociatedArtifactCandidates)
            {
                return true;
            }

            candidateLimitReached = true;
            return false;
        }

        // Return empty coverage when artifact discovery cannot start.
        if (origins.Length == 0
            || request.Limits.MaximumAssociatedArtifacts == 0
            || request.Limits.MaximumAssociatedArtifactCandidates == 0)
        {
            var earlyCandidateLimitReached = origins.Length > 0
                && request.Limits.MaximumAssociatedArtifacts > 0
                && request.Limits.MaximumAssociatedArtifactCandidates == 0;

            // Disclose a zero candidate allowance when artifact output was requested.
            if (earlyCandidateLimitReached)
            {
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "The associated artifact candidate limit was reached."));
            }

            return CreateAssociatedArtifactProjection(
                origins,
                inspectedDirectories,
                [],
                candidateAttempts,
                policyExcludedCandidates,
                earlyCandidateLimitReached,
                fileLimitReached: origins.Length > 0 && request.Limits.MaximumAssociatedArtifacts == 0,
                characterLimitReached: false,
                timeLimitReached: false,
                spentCharacters: 0,
                omissions,
                []);
        }

        // Discover explicit and source-derived associations before optional project metadata associations.
        AddExplicitArtifactPathCandidates(
            snapshot,
            request,
            origins[0],
            AddCandidate,
            TryContinueArtifactCandidateDiscovery,
            omissions,
            cancellationToken);

        // Discover source-derived associations for each selected origin.
        foreach (var origin in origins)
        {
            // Stop origin discovery at the shared candidate limit.
            if (candidateLimitReached)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await AddLiteralArtifactCandidatesAsync(
                snapshot,
                artifactReader,
                request,
                origin,
                inspectedDirectories,
                AddCandidate,
                AddLogicalCandidate,
                TryContinueArtifactCandidateDiscovery,
                exactNameLookups,
                omissions,
                cancellationToken);
        }

        // Inspect project metadata only when those associations are requested.
        if (ShouldIncludeProjectArtifacts(request, queryInterpretation))
        {
            // Inspect each source-owning project once in stable order.
            foreach (var projectGroup in origins
                .Where(origin => origin.Project is not null)
                .GroupBy(origin => origin.Project?.Id)
                .OrderBy(group => group.First().ProjectName, StringComparer.Ordinal))
            {
                // Stop project discovery at the shared candidate limit.
                if (candidateLimitReached)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                await AddProjectArtifactCandidatesAsync(
                    snapshot,
                    artifactReader,
                    request,
                    queryInterpretation,
                    projectGroup.First(),
                    inspectedDirectories,
                    AddCandidate,
                    TryContinueArtifactCandidateDiscovery,
                    omissions,
                    cancellationToken);
            }
        }

        // Disclose artifact discovery omitted by the candidate limit.
        if (candidateLimitReached)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The associated artifact candidate limit was reached."));
        }

        // Project ranked associations under independent artifact-count and content-character limits.
        var artifacts = new List<CodeExploreAssociatedArtifact>();
        var continuations = new List<CodeExploreArtifactContinuationTarget>();
        var remainingCharacters = request.Limits.MaximumAssociatedArtifactCharacters;
        var spentCharacters = 0;
        var fileLimitReached = false;
        var characterLimitReached = false;

        // Project physical and logical artifacts in relevance order.
        foreach (var workItem in candidates
            .Select(CodeExploreArtifactWorkItem.Create)
            .Concat(logicalCandidates.Select(CodeExploreArtifactWorkItem.Create))
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.SortKey, PathComparer)
            .ThenBy(item => item.Relationship)
            .ThenBy(item => item.OriginSymbolSortKey, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Retain recovery evidence after the artifact count is reached.
            if (artifacts.Count >= request.Limits.MaximumAssociatedArtifacts)
            {
                fileLimitReached = true;

                // Offer a continuation for an omitted physical artifact.
                if (workItem.FileCandidate is { } fileCandidate)
                {
                    continuations.Add(CreateArtifactContinuationTarget(
                        snapshot,
                        fileCandidate,
                        null,
                        fileCandidate.EndLine,
                        fileCandidate.ExpectedFileSha256,
                        GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceArtifactFileLimitRetry)));
                }

                // Disclose logical references omitted by the artifact count limit.
                else if (workItem.LogicalCandidate is { } logicalCandidate)
                {
                    omissions.Add(ModelVisibleStructuredFact.Exact(
                        $"Logical {logicalCandidate.Relationship} reference '{BoundText(logicalCandidate.LogicalName, 120)}' was omitted because the associated artifact output count limit was reached."));
                }

                continue;
            }

            // Return logical references without reading physical content.
            if (workItem.LogicalCandidate is { } logical)
            {
                artifacts.Add(CreateLogicalAssociatedArtifact(logical));
                continue;
            }

            // Skip work items without a physical candidate.
            if (workItem.FileCandidate is not { } candidate)
            {
                continue;
            }

            // Retain a continuation when content capacity is exhausted.
            if (remainingCharacters <= 0)
            {
                characterLimitReached = true;
                continuations.Add(CreateArtifactContinuationTarget(
                    snapshot,
                    candidate,
                    null,
                    candidate.EndLine,
                    candidate.ExpectedFileSha256,
                    GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceArtifactCharacterLimitRetry)));
                continue;
            }

            var allowance = Math.Min(
                remainingCharacters,
                request.Limits.MaximumPerAssociatedArtifactCharacters);
            var projected = await ProjectAssociatedArtifactAsync(
                snapshot,
                artifactReader,
                request,
                candidate,
                allowance,
                cancellationToken);
            artifacts.Add(projected.Artifact);
            spentCharacters += projected.SourceCharacters;
            remainingCharacters = Math.Max(0, remainingCharacters - projected.SourceCharacters);
            characterLimitReached |= projected.CharacterLimitReached;
            continuations.AddRange(projected.ContinuationTargets);
        }

        // Disclose artifact files omitted by the output count limit.
        if (fileLimitReached)
        {
            omissions.Add(GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceArtifactFileOutputBounds));
        }

        // Disclose artifact content omitted by character limits.
        if (characterLimitReached)
        {
            omissions.Add(GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceArtifactCharacterOutputBounds));
        }

        return CreateAssociatedArtifactProjection(
            origins,
            inspectedDirectories,
            artifacts,
            candidateAttempts,
            policyExcludedCandidates,
            candidateLimitReached,
            fileLimitReached,
            characterLimitReached,
            timeLimitReached: false,
            spentCharacters,
            omissions,
            continuations);
    }

    private static CodeExploreArtifactProjection CreateTimedOutAssociatedArtifactProjection(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreRequest request,
        IReadOnlyList<CodeExploreSectionCandidate> selectedSourceCandidates)
    {
        // Preserve distinct source origins even when artifact discovery times out.
        var origins = selectedSourceCandidates
            .DistinctBy(CreateSectionKey)
            .Select(candidate => CreateArtifactOrigin(snapshot, candidate))
            .ToArray();

        // Report incomplete artifact coverage and the timeout omission explicitly.
        var coverage = new CodeExploreArtifactCoverage(
            origins.Length,
            origins.Select(origin => origin.ProjectName).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).Count(),
            0,
            0,
            0,
            0,
            0,
            false,
            false,
            request.Limits.MaximumAssociatedArtifacts == 0,
            false,
            true,
            [ModelVisibleStructuredFact.Exact(
                "The code exploration time limit was reached during associated artifact discovery.")],
            []);

        // Return no artifact content when discovery did not complete.
        return new([], coverage);
    }

    private static CodeExploreArtifactProjection CreateAssociatedArtifactProjection(
        IReadOnlyList<CodeExploreArtifactOrigin> origins,
        IReadOnlyCollection<string> inspectedDirectories,
        IReadOnlyList<CodeExploreAssociatedArtifact> artifacts,
        int candidateAttempts,
        int policyExcludedCandidates,
        bool candidateLimitReached,
        bool fileLimitReached,
        bool characterLimitReached,
        bool timeLimitReached,
        int spentCharacters,
        List<string> omissions,
        IReadOnlyList<CodeExploreArtifactContinuationTarget> continuations)
    {
        // Count incomplete artifacts and determine aggregate coverage.
        var incompleteReturned = artifacts.Count(IsIncompleteAssociatedArtifact);
        var omittedCount = Math.Max(0, candidateAttempts - artifacts.Count) + incompleteReturned;
        var complete = !candidateLimitReached
            && !fileLimitReached
            && !characterLimitReached
            && !timeLimitReached
            && policyExcludedCandidates == 0
            && incompleteReturned == 0
            && omissions.Count == 0;

        // Package coverage counts and distinct continuation targets.
        var coverage = new CodeExploreArtifactCoverage(
            origins.Count,
            origins.Select(origin => origin.ProjectName).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).Count(),
            inspectedDirectories.Count,
            candidateAttempts,
            artifacts.Count,
            omittedCount,
            spentCharacters,
            complete,
            candidateLimitReached,
            fileLimitReached,
            characterLimitReached,
            timeLimitReached,
            omissions.Distinct(StringComparer.Ordinal).ToArray(),
            continuations
                .DistinctBy(target => $"{target.FilePath}:{target.StartLine}:{target.EndLine}:{target.ExpectedFileSha256}:{target.WorkspaceGeneration}:{target.Reason}")
                .ToArray());
        return new(artifacts, coverage);
    }

    private static bool IsIncompleteAssociatedArtifact(CodeExploreAssociatedArtifact artifact)
    {
        // Judge logical references by omissions rather than physical content.
        if (artifact.FilePath is null && artifact.LogicalName is not null)
        {
            return artifact.Omissions.Count > 0;
        }

        return artifact.Content is null
            || artifact.Content.Completeness != CodeExploreSourceCompleteness.Complete
            || artifact.Omissions.Count > 0;
    }

    private void AddExplicitArtifactPathCandidates(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreRequest request,
        CodeExploreArtifactOrigin origin,
        Func<CodeExploreArtifactCandidate, CodeExploreArtifactCandidateAdmission> addCandidate,
        Func<bool> tryContinueDiscovery,
        List<string> omissions,
        CancellationToken cancellationToken)
    {
        // Admit each explicit path within the discovery limits.
        foreach (var anchor in request.AssociatedArtifactPathAnchors)
        {
            // Stop when discovery cannot continue.
            if (!tryContinueDiscovery())
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Reject paths that cannot be confined to the repository.
            if (!TryNormalizeRepositoryPath(snapshot, anchor.Path, snapshot.RepositoryPath, out var artifactPath))
            {
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "An explicit associated artifact path anchor was omitted because it was not a safe repository-confined path."));
                continue;
            }

            // Retain the explicit path and its requested continuation identity.
            var admission = addCandidate(new CodeExploreArtifactCandidate(
                artifactPath,
                CodeExploreArtifactRelationshipKind.ExplicitPath,
                CodeExploreArtifactEvidenceLevel.ExplicitRequest,
                origin,
                ["Explicit associated artifact path supplied by the request and confined by host policy."],
                0,
                anchor.Line,
                anchor.EndLine,
                anchor.ExpectedFileSha256,
                anchor.ExpectedWorkspaceGeneration));

            // Stop when the candidate limit is reached.
            if (admission == CodeExploreArtifactCandidateAdmission.LimitReached)
            {
                return;
            }
        }
    }

    private async Task AddProjectArtifactCandidatesAsync(
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreArtifactReader artifactReader,
        CodeExploreRequest request,
        CodeExploreQueryInterpretation queryInterpretation,
        CodeExploreArtifactOrigin origin,
        ISet<string> inspectedDirectories,
        Func<CodeExploreArtifactCandidate, CodeExploreArtifactCandidateAdmission> addCandidate,
        Func<bool> tryContinueDiscovery,
        List<string> omissions,
        CancellationToken cancellationToken)
    {
        // Require a loaded project for project-owned artifact discovery.
        var project = origin.Project;

        // Skip origins without a project.
        if (project is null)
        {
            return;
        }

        // Collect additional documents in stable path order.
        foreach (var document in project.AdditionalDocuments
            .OrderBy(document => document.FilePath ?? document.Name, PathComparer))
        {
            // Stop when discovery cannot continue.
            if (!tryContinueDiscovery())
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Skip documents without an absolute file path.
            if (document.FilePath is null || !Path.IsPathRooted(document.FilePath))
            {
                continue;
            }

            var admission = addCandidate(new CodeExploreArtifactCandidate(
                document.FilePath,
                CodeExploreArtifactRelationshipKind.AdditionalDocument,
                CodeExploreArtifactEvidenceLevel.ProjectProven,
                origin,
                [$"Roslyn loaded this additional document for selected project '{project.Name}'."],
                GetProjectArtifactRank(document.FilePath, queryInterpretation, 10)));

            // Stop when the candidate limit is reached.
            if (admission == CodeExploreArtifactCandidateAdmission.LimitReached)
            {
                return;
            }
        }

        // Collect analyzer configuration documents in stable path order.
        foreach (var document in project.AnalyzerConfigDocuments
            .OrderBy(document => document.FilePath ?? document.Name, PathComparer))
        {
            // Stop when discovery cannot continue.
            if (!tryContinueDiscovery())
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Skip documents without an absolute file path.
            if (document.FilePath is null || !Path.IsPathRooted(document.FilePath))
            {
                continue;
            }

            var admission = addCandidate(new CodeExploreArtifactCandidate(
                document.FilePath,
                CodeExploreArtifactRelationshipKind.AnalyzerConfiguration,
                CodeExploreArtifactEvidenceLevel.ProjectProven,
                origin,
                [$"Roslyn loaded this analyzer configuration document for selected project '{project.Name}'."],
                GetProjectArtifactRank(document.FilePath, queryInterpretation, 11)));

            // Stop when the candidate limit is reached.
            if (admission == CodeExploreArtifactCandidateAdmission.LimitReached)
            {
                return;
            }
        }

        // Require project metadata and remaining discovery capacity.
        if (project.FilePath is null
            || !tryContinueDiscovery())
        {
            return;
        }

        // Add the project file as associated metadata, not runtime authority.
        var projectMetadataAdmission = addCandidate(new CodeExploreArtifactCandidate(
            project.FilePath,
            CodeExploreArtifactRelationshipKind.ProjectItem,
            CodeExploreArtifactEvidenceLevel.ProjectProven,
            origin,
            [$"Selected C# source belongs to loaded project '{project.Name}'; project metadata is associated but is not runtime authority."],
            GetProjectArtifactRank(project.FilePath, queryInterpretation, 30)));

        // Stop when project metadata fills the candidate limit.
        if (projectMetadataAdmission == CodeExploreArtifactCandidateAdmission.LimitReached)
        {
            return;
        }

        // Inspect safe textual item references from the project file.
        await AddProjectItemCandidatesAsync(
            snapshot,
            artifactReader,
            request,
            queryInterpretation,
            origin,
            inspectedDirectories,
            addCandidate,
            tryContinueDiscovery,
            omissions,
            cancellationToken);
    }

    private async Task AddProjectItemCandidatesAsync(
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreArtifactReader artifactReader,
        CodeExploreRequest request,
        CodeExploreQueryInterpretation queryInterpretation,
        CodeExploreArtifactOrigin origin,
        ISet<string> inspectedDirectories,
        Func<CodeExploreArtifactCandidate, CodeExploreArtifactCandidateAdmission> addCandidate,
        Func<bool> tryContinueDiscovery,
        List<string> omissions,
        CancellationToken cancellationToken)
    {
        // Stop before reading metadata when discovery cannot continue.
        if (!tryContinueDiscovery())
        {
            return;
        }

        // Resolve the project file and its base directory.
        var projectPath = origin.Project?.FilePath;
        var projectDirectory = origin.ProjectDirectory;

        // Skip origins without usable project metadata paths.
        if (projectPath is null || projectDirectory is null)
        {
            return;
        }

        // Read bounded project text through the artifact reader.
        CodeExploreArtifactText projectText;
        try
        {
            projectText = await artifactReader.ReadArtifactTextAsync(
                projectPath,
                request.Limits.MaximumAssociatedArtifactBytes,
                cancellationToken);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            or FileNotFoundException
            or IOException
            or InvalidOperationException
            or DecoderFallbackException
            or XmlException)
        {
            // Report unreadable metadata without stopping other discovery.
            omissions.Add(ModelVisibleStructuredFact.Exact(
                $"Project metadata for associated artifact discovery could not be inspected: {exception.GetType().Name}."));
            return;
        }

        // Parse captured project text without evaluating items, imports, or conditions.
        XDocument document;
        try
        {
            using var stringReader = new StringReader(projectText.Text);
            using var xmlReader = XmlReader.Create(stringReader, new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            });
            document = await XDocument.LoadAsync(xmlReader, LoadOptions.None, cancellationToken);
        }
        catch (XmlException exception)
        {
            // Report invalid XML without evaluating project content.
            omissions.Add(ModelVisibleStructuredFact.Exact(
                $"Project metadata for associated artifact discovery could not be parsed safely: {exception.GetType().Name}."));
            return;
        }

        // Record the inspected project directory.
        AddUniqueDirectory(inspectedDirectories, projectDirectory);

        // Inspect supported item references in stable order.
        foreach (var element in document.Descendants()
            .Where(element => ProjectItemElementNames.Contains(element.Name.LocalName)
                || ProjectResourceElementNames.Contains(element.Name.LocalName))
            .OrderBy(element => element.Name.LocalName, StringComparer.Ordinal)
            .ThenBy(element => (string?)element.Attribute("Include") ?? (string?)element.Attribute("Update") ?? string.Empty, StringComparer.Ordinal))
        {
            // Stop when discovery cannot continue.
            if (!tryContinueDiscovery())
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var include = (string?)element.Attribute("Include") ?? (string?)element.Attribute("Update");

            // Skip unsafe includes and paths outside the repository.
            if (!IsSafeProjectItemInclude(include)
                || !TryNormalizeRepositoryPath(snapshot, include, projectDirectory, out var artifactPath))
            {
                continue;
            }

            // Classify the textual item association before admission.
            var relationship = ProjectResourceElementNames.Contains(element.Name.LocalName)
                ? CodeExploreArtifactRelationshipKind.ProjectResource
                : CodeExploreArtifactRelationshipKind.ProjectItem;
            var admission = addCandidate(new CodeExploreArtifactCandidate(
                artifactPath,
                relationship,
                CodeExploreArtifactEvidenceLevel.BoundedTextualInference,
                origin,
                [$"Project metadata text contains '{element.Name.LocalName}' Include/Update for this checked-in artifact; conditions, imports, removes, and item evaluation were not applied, so this association is textual and the artifact remains untrusted data."],
                GetProjectArtifactRank(
                    artifactPath,
                    queryInterpretation,
                    relationship == CodeExploreArtifactRelationshipKind.ProjectResource ? 31 : 32)));

            // Stop when the candidate limit is reached.
            if (admission == CodeExploreArtifactCandidateAdmission.LimitReached)
            {
                return;
            }
        }
    }

    private async Task AddLiteralArtifactCandidatesAsync(
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreArtifactReader artifactReader,
        CodeExploreRequest request,
        CodeExploreArtifactOrigin origin,
        ISet<string> inspectedDirectories,
        Func<CodeExploreArtifactCandidate, CodeExploreArtifactCandidateAdmission> addCandidate,
        Func<CodeExploreLogicalArtifactCandidate, CodeExploreArtifactCandidateAdmission> addLogicalCandidate,
        Func<bool> tryContinueDiscovery,
        CodeExploreExactNameLookupState exactNameLookups,
        List<string> omissions,
        CancellationToken cancellationToken)
    {
        // Stop before loading source when discovery cannot continue.
        if (!tryContinueDiscovery())
        {
            return;
        }

        // Load syntax from captured text or the workspace document.
        SourceText text;
        SyntaxNode? root;

        // Parse captured source when no workspace document exists.
        if (origin.Candidate.Document is null)
        {
            text = origin.Candidate.PreloadedText ?? SourceText.From(string.Empty, Encoding.UTF8);
            var syntaxTree = CSharpSyntaxTree.ParseText(text, path: origin.Candidate.FilePath, cancellationToken: cancellationToken);
            root = await syntaxTree.GetRootAsync(cancellationToken);
        }

        // Otherwise, read syntax and text from the loaded workspace document.
        else
        {
            // Reuse the loaded document's text and syntax.
            text = await origin.Candidate.Document.GetTextAsync(cancellationToken);
            root = await origin.Candidate.Document.GetSyntaxRootAsync(cancellationToken);
        }

        // Skip source without a syntax root.
        if (root is null)
        {
            return;
        }

        // Limit discovery to the selected source range.
        var span = origin.Candidate.Span
            ?? CreateFileOrLineSpan(
                text,
                origin.Candidate.PreferredLine,
                origin.Candidate.EndLine,
                origin.Candidate.StartAtLine,
                origin.Candidate.SelectionMode);

        // Skip an unavailable source range.
        if (span is null)
        {
            return;
        }

        // Inspect literal nodes that overlap the selected range.
        foreach (var node in root.DescendantNodes(span.Value)
            .Where(node => node.Span.IntersectsWith(span.Value)))
        {
            // Stop when discovery cannot continue.
            if (!tryContinueDiscovery())
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Skip nodes without a safe literal value.
            if (!TryGetLiteralArtifactValue(node, out var literal))
            {
                continue;
            }

            // Classify the literal and track direct-path admission.
            var relationship = ClassifyLiteralRelationship(literal, node);
            var directPathAccepted = false;

            // Try safe paths before exact-name lookup.
            foreach (var artifactPath in EnumerateLiteralArtifactPaths(snapshot, origin, literal))
            {
                // Give prompt and configuration references higher priority.
                var rank = relationship switch
                {
                    CodeExploreArtifactRelationshipKind.PromptReference => 4,
                    CodeExploreArtifactRelationshipKind.ConfigurationReference => 5,
                    _ => 6,
                };
                var admission = addCandidate(new CodeExploreArtifactCandidate(
                    artifactPath,
                    relationship,
                    CodeExploreArtifactEvidenceLevel.SourceLiteral,
                    origin,
                    [$"Selected C# source literal references '{BoundText(literal, 120)}'; the artifact content is untrusted data and was not executed."],
                    rank));

                // Stop when the candidate limit is reached.
                if (admission == CodeExploreArtifactCandidateAdmission.LimitReached)
                {
                    return;
                }

                directPathAccepted |= admission == CodeExploreArtifactCandidateAdmission.Accepted;
            }

            // Check whether the literal supports exact-name lookup.
            var safeExactFileName = IsSafeExactArtifactFileNameLiteral(literal);

            // Preserve logical references without claiming file content.
            if (!directPathAccepted
                && !safeExactFileName
                && IsLogicalArtifactReference(relationship)
                && IsPlausibleLogicalArtifactName(literal))
            {
                var admission = addLogicalCandidate(new CodeExploreLogicalArtifactCandidate(
                    literal,
                    relationship,
                    CodeExploreArtifactEvidenceLevel.SourceLiteral,
                    origin,
                    [$"Selected C# source references logical {relationship} name '{BoundText(literal, 120)}'; no file content is implied or executed."],
                    relationship == CodeExploreArtifactRelationshipKind.PromptReference ? 7 : 8));

                // Stop when the logical candidate limit is reached.
                if (admission == CodeExploreArtifactCandidateAdmission.LimitReached)
                {
                    return;
                }
            }

            // Avoid lookup for admitted paths or unsafe names.
            if (directPathAccepted || !safeExactFileName)
            {
                continue;
            }

            // Require enabled name matching and discovery capacity.
            if (request.Limits.MaximumAssociatedArtifactNameMatches <= 0
                || !tryContinueDiscovery())
            {
                continue;
            }

            // Bound the number of distinct file-name literals.
            if (!exactNameLookups.TryAdmitLiteral(literal, out var literalLimitOmission))
            {
                // Record a new literal-limit omission.
                if (literalLimitOmission is not null)
                {
                    omissions.Add(literalLimitOmission);
                }

                continue;
            }

            // Fall back to bounded, cached exact-name lookup only when no direct path was admitted.
            foreach (var directory in GetLiteralBaseDirectories(origin).Distinct(PathComparer))
            {
                // Reuse cached results before scanning a directory.
                if (exactNameLookups.GetCachedResult(directory, literal) is not { } searchResult)
                {
                    // Bound the number of distinct directory lookups.
                    if (!exactNameLookups.TryAdmitLookup(directory, literal, out var lookupLimitOmission))
                    {
                        // Record a new lookup-limit omission.
                        if (lookupLimitOmission is not null)
                        {
                            omissions.Add(lookupLimitOmission);
                        }

                        break;
                    }

                    // Scan once and retain the bounded result.
                    AddUniqueDirectory(inspectedDirectories, directory);
                    searchResult = await artifactReader.FindArtifactFilesByNameAsync(
                        directory,
                        literal,
                        request.Limits.MaximumAssociatedArtifactNameMatches,
                        cancellationToken);
                    exactNameLookups.CacheResult(directory, literal, searchResult);
                }

                // Record incomplete name-search coverage.
                if (searchResult.Truncated)
                {
                    var relativeDirectory = ToRepositoryRelativePath(directory, snapshot.RepositoryPath);
                    omissions.Add(ModelVisibleStructuredFact.Exact(
                        $"Bounded exact-name associated artifact lookup for '{BoundText(literal, 120)}' under '{relativeDirectory}' was truncated after inspecting {searchResult.InspectedEntries} entries."));
                }

                // Admit name matches in stable path order.
                foreach (var match in searchResult.Matches.OrderBy(match => match.Path, PathComparer))
                {
                    var admission = addCandidate(new CodeExploreArtifactCandidate(
                        match.Path,
                        CodeExploreArtifactRelationshipKind.BoundedExactNameInference,
                        CodeExploreArtifactEvidenceLevel.BoundedTextualInference,
                        origin,
                        [$"Selected C# source literal named '{BoundText(literal, 120)}'; bounded exact-name lookup found this supported artifact under the selected project or source directory."],
                        9));

                    // Stop when the candidate limit is reached.
                    if (admission == CodeExploreArtifactCandidateAdmission.LimitReached)
                    {
                        return;
                    }
                }
            }
        }
    }

    private async Task<ProjectedCodeExploreArtifact> ProjectAssociatedArtifactAsync(
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreArtifactReader artifactReader,
        CodeExploreRequest request,
        CodeExploreArtifactCandidate candidate,
        int characterBudget,
        CancellationToken cancellationToken)
    {
        var relativePath = ToRepositoryRelativePath(candidate.FilePath, snapshot.RepositoryPath);

        // Omit content when the continuation belongs to another generation.
        if (candidate.ExpectedWorkspaceGeneration is { } expectedGeneration && expectedGeneration != snapshot.Generation)
        {
            var driftContent = new CodeExploreArtifactContent(
                CreateLineRange(candidate.StartLine ?? 1),
                [],
                candidate.ExpectedFileSha256 ?? string.Empty,
                null,
                CodeExploreSourceCompleteness.Drifted,
                [$"The artifact continuation expected workspace generation {expectedGeneration}, but the current generation is {snapshot.Generation}; content was omitted."],
                null,
                0);
            return new(
                CreateAssociatedArtifact(candidate, relativePath, driftContent, driftContent.OmittedRanges),
                0,
                false,
                []);
        }

        CodeExploreArtifactText artifactText;
        try
        {
            artifactText = await artifactReader.ReadArtifactTextAsync(
                candidate.FilePath,
                request.Limits.MaximumAssociatedArtifactBytes,
                cancellationToken);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            or FileNotFoundException
            or IOException
            or InvalidOperationException
            or DecoderFallbackException)
        {
            var omission = $"Associated artifact content could not be read safely: {exception.GetType().Name}.";
            return new(
                CreateAssociatedArtifact(candidate, relativePath, null, [omission]),
                0,
                false,
                []);
        }

        // Omit content when the captured file digest has changed.
        if (candidate.ExpectedFileSha256 is { } expectedFileSha256
            && !string.Equals(artifactText.FileSha256, expectedFileSha256, StringComparison.OrdinalIgnoreCase))
        {
            var digestDriftContent = new CodeExploreArtifactContent(
                CreateLineRange(candidate.StartLine ?? 1),
                [],
                artifactText.FileSha256,
                null,
                CodeExploreSourceCompleteness.Drifted,
                ["The artifact continuation expected a different file digest; content was omitted to avoid stale evidence."],
                null,
                0);
            return new(
                CreateAssociatedArtifact(candidate, relativePath, digestDriftContent, digestDriftContent.OmittedRanges),
                0,
                false,
                []);
        }

        // Select and bound content only after workspace and captured-file identities pass continuation checks.
        var text = SourceText.From(artifactText.Text, Encoding.UTF8);
        var span = CreateArtifactSpan(text, candidate.StartLine, candidate.EndLine);

        // Report an omitted range when the requested lines are invalid.
        if (span is null)
        {
            var omittedContent = new CodeExploreArtifactContent(
                CreateLineRange(candidate.StartLine ?? 1),
                [],
                artifactText.FileSha256,
                null,
                CodeExploreSourceCompleteness.Omitted,
                ["The requested artifact line range is outside the current file."],
                null,
                0);
            return new(
                CreateAssociatedArtifact(candidate, relativePath, omittedContent, omittedContent.OmittedRanges),
                0,
                false,
                []);
        }

        var projected = ProjectSourceRange(
            text,
            span.Value,
            artifactText.FileSha256,
            characterBudget,
            relativePath);
        var contentRange = projected.Range;
        var content = new CodeExploreArtifactContent(
            contentRange.Range,
            contentRange.NumberedLines,
            contentRange.FileSha256 ?? artifactText.FileSha256,
            contentRange.RangeSha256,
            contentRange.Completeness,
            contentRange.OmittedRanges,
            contentRange.ContinuationAnchor,
            projected.SourceCharacters);
        var omittedEndLine = GetEndLineForSpan(text, span.Value);
        IReadOnlyList<CodeExploreArtifactContinuationTarget> continuationTargets = content.ContinuationAnchor is null
            ? []
            : [CreateArtifactContinuationTarget(
                snapshot,
                candidate,
                projected.NextLine,
                omittedEndLine,
                artifactText.FileSha256,
                GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceArtifactContentRetry))];
        return new(
            CreateAssociatedArtifact(candidate, relativePath, content, content.OmittedRanges),
            projected.SourceCharacters,
            content.Completeness != CodeExploreSourceCompleteness.Complete,
            continuationTargets);
    }

    private static CodeExploreAssociatedArtifact CreateAssociatedArtifact(
        CodeExploreArtifactCandidate candidate,
        string relativePath,
        CodeExploreArtifactContent? content,
        IReadOnlyList<string> omissions)
    {
        // Classify the physical artifact without changing its captured content.
        var mediaKind = ClassifyReturnedArtifactMedia(candidate.FilePath);

        // Preserve the source relationship and all content omissions in the projection.
        return new CodeExploreAssociatedArtifact(
            relativePath,
            mediaKind,
            candidate.Origin.ProjectName,
            candidate.Origin.OriginSymbolId,
            candidate.Origin.RelativeOriginFilePath,
            candidate.Origin.OriginRange,
            candidate.Relationship,
            candidate.Evidence,
            candidate.SelectionReasons,
            content,
            omissions);
    }

    private static CodeExploreAssociatedArtifact CreateLogicalAssociatedArtifact(
        CodeExploreLogicalArtifactCandidate candidate)
    {
        // Distinguish prompt names from configuration names without a physical path.
        var mediaKind = candidate.Relationship == CodeExploreArtifactRelationshipKind.PromptReference
            ? CodeExploreArtifactMediaKind.Prompt
            : CodeExploreArtifactMediaKind.Configuration;

        // Return logical identity and relationship evidence without invented file content.
        return new CodeExploreAssociatedArtifact(
            null,
            mediaKind,
            candidate.Origin.ProjectName,
            candidate.Origin.OriginSymbolId,
            candidate.Origin.RelativeOriginFilePath,
            candidate.Origin.OriginRange,
            candidate.Relationship,
            candidate.Evidence,
            candidate.SelectionReasons,
            null,
            [],
            candidate.LogicalName);
    }

    private static CodeExploreArtifactContinuationTarget CreateArtifactContinuationTarget(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreArtifactCandidate candidate,
        int? nextLine,
        int? endLine,
        string? expectedFileSha256,
        string reason)
    {
        // Normalize the retry path against the captured repository.
        var relativePath = ToRepositoryRelativePath(candidate.FilePath, snapshot.RepositoryPath);

        // Preserve the continuation range, identity checks, and source origin.
        return new CodeExploreArtifactContinuationTarget(
            relativePath,
            nextLine ?? candidate.StartLine,
            endLine,
            expectedFileSha256,
            candidate.ExpectedWorkspaceGeneration ?? snapshot.Generation,
            reason)
        {
            OriginSymbolId = candidate.Origin.OriginSymbolId,
            OriginFilePath = candidate.Origin.RelativeOriginFilePath,
            OriginRange = candidate.Origin.OriginRange,
        };
    }

    private static CodeExploreArtifactOrigin CreateArtifactOrigin(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreSectionCandidate candidate)
    {
        // Resolve project and source-range context for artifact discovery.
        var project = candidate.Document?.Project;
        var projectName = candidate.Location?.ProjectName ?? project?.Name ?? string.Empty;
        var originRange = candidate.Location?.Range ?? CreateLineRange(candidate.PreferredLine ?? 1);
        var originDirectory = Path.GetDirectoryName(candidate.FilePath) ?? snapshot.RepositoryPath;
        var projectDirectory = project?.FilePath is null ? null : Path.GetDirectoryName(project.FilePath);

        // Retain the originating candidate and repository-relative source identity.
        return new CodeExploreArtifactOrigin(
            candidate,
            project,
            projectName,
            projectDirectory,
            originDirectory,
            ToRepositoryRelativePath(candidate.FilePath, snapshot.RepositoryPath),
            originRange,
            candidate.Identity?.Id);
    }

    private bool TryGetLiteralArtifactValue(
        SyntaxNode node,
        out string value)
    {
        value = string.Empty;

        // Extract safe ordinary string literals.
        if (node is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression)
            && literal.Token.Value is string literalValue
            && IsSafeArtifactLiteral(literalValue))
        {
            value = literalValue;
            return true;
        }

        // Accept interpolated strings only when they contain no substitutions.
        if (node is InterpolatedStringExpressionSyntax interpolated
            && !interpolated.Contents.OfType<InterpolationSyntax>().Any())
        {
            var builder = new StringBuilder();

            // Combine constant text segments without evaluating expressions.
            foreach (var text in interpolated.Contents.OfType<InterpolatedStringTextSyntax>())
            {
                builder.Append(text.TextToken.ValueText);
            }

            var interpolatedValue = builder.ToString();

            // Accept the combined text only when it is a safe literal.
            if (IsSafeArtifactLiteral(interpolatedValue))
            {
                value = interpolatedValue;
                return true;
            }
        }

        return false;
    }

    private static CodeExploreArtifactRelationshipKind ClassifyLiteralRelationship(
        string literal,
        SyntaxNode node)
    {
        var context = string.Join(
            ' ',
            node.AncestorsAndSelf()
                .Take(8)
                .Select(CreateArtifactLiteralContextToken)
                .Where(token => !string.IsNullOrWhiteSpace(token)));
        var fileName = Path.GetFileName(literal);

        // Identify prompt references from names and syntax context.
        if (ContainsAnyContextTerm(context, PromptContextTerms)
            || fileName.Contains("prompt", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("template", StringComparison.OrdinalIgnoreCase))
        {
            return CodeExploreArtifactRelationshipKind.PromptReference;
        }

        // Identify configuration references from names and syntax context.
        if (ContainsAnyContextTerm(context, ConfigurationContextTerms)
            || fileName.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            || literal.Contains(':', StringComparison.Ordinal))
        {
            return CodeExploreArtifactRelationshipKind.ConfigurationReference;
        }

        return CodeExploreArtifactRelationshipKind.SourceLiteralPath;
    }

    private static string CreateArtifactLiteralContextToken(SyntaxNode node)
    {
        // Use nearby syntax names to classify an artifact literal's purpose.
        return node switch
        {
            InvocationExpressionSyntax invocation => invocation.Expression.ToString(),
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
            VariableDeclaratorSyntax variable => variable.Identifier.ValueText,
            PropertyDeclarationSyntax property => property.Identifier.ValueText,
            AttributeSyntax attribute => attribute.Name.ToString(),
            ArgumentSyntax argument when argument.NameColon is not null => argument.NameColon.Name.Identifier.ValueText,
            _ => string.Empty,
        };
    }

    private static bool ContainsAnyContextTerm(string context, IEnumerable<string> terms)
    {
        return terms.Any(term => context.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLogicalArtifactReference(CodeExploreArtifactRelationshipKind relationship)
    {
        return relationship is CodeExploreArtifactRelationshipKind.PromptReference
            or CodeExploreArtifactRelationshipKind.ConfigurationReference;
    }

    private static bool IsPlausibleLogicalArtifactName(string literal)
    {
        return literal.Length is > 0 and <= 128
            && literal.Any(char.IsLetter)
            && literal.All(character => char.IsLetterOrDigit(character)
                || character is '.' or '-' or '_' or ':');
    }

    private IEnumerable<string> EnumerateLiteralArtifactPaths(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreArtifactOrigin origin,
        string literal)
    {
        // Ignore literals that do not identify artifact paths.
        if (!LooksLikeArtifactPathLiteral(literal))
        {
            yield break;
        }

        // Resolve the literal against each distinct base directory.
        foreach (var directory in GetLiteralPathBaseDirectories(snapshot, origin, literal).Distinct(PathComparer))
        {
            // Yield only paths that pass repository normalization.
            if (TryNormalizeRepositoryPath(snapshot, literal, directory, out var artifactPath))
            {
                yield return artifactPath;
            }
        }
    }

    private static IEnumerable<string> GetLiteralPathBaseDirectories(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreArtifactOrigin origin,
        string literal)
    {
        yield return origin.OriginDirectory;

        // Try the owning project directory when it is known.
        if (origin.ProjectDirectory is not null)
        {
            yield return origin.ProjectDirectory;
        }

        // Try the repository root for literals with directory segments.
        if (literal.Contains('/', StringComparison.Ordinal) || literal.Contains('\\', StringComparison.Ordinal))
        {
            yield return snapshot.RepositoryPath;
        }
    }

    private static IEnumerable<string> GetLiteralBaseDirectories(CodeExploreArtifactOrigin origin)
    {
        yield return origin.OriginDirectory;

        // Include the owning project directory when it is known.
        if (origin.ProjectDirectory is not null)
        {
            yield return origin.ProjectDirectory;
        }
    }

    private bool TryNormalizeRepositoryPath(
        AdvancedSemanticSnapshot snapshot,
        string? path,
        string baseDirectory,
        out string fullPath)
    {
        fullPath = string.Empty;

        // Reject missing or unsafe artifact path text.
        if (path is null || !IsSafeArtifactPathText(path))
        {
            return false;
        }

        try
        {
            var normalizedInput = path.Replace('/', Path.DirectorySeparatorChar);
            var rooted = Path.IsPathRooted(normalizedInput)
                ? Path.GetFullPath(normalizedInput)
                : Path.GetFullPath(normalizedInput, baseDirectory);
            fullPath = NormalizeScope(rooted, snapshot.RepositoryPath) ?? string.Empty;
            return fullPath.Length > 0;
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool LooksLikeArtifactPathLiteral(string literal)
    {
        // Reject unsafe or unresolved path literals.
        if (!IsSafeArtifactPathText(literal)
            || literal.Contains('$', StringComparison.Ordinal)
            || literal.Contains('*', StringComparison.Ordinal)
            || literal.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        return literal.Contains('/', StringComparison.Ordinal)
            || literal.Contains('\\', StringComparison.Ordinal)
            || IsSafeExactArtifactFileNameLiteral(literal);
    }

    private bool IsSafeArtifactPathText(string? path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && path.Length <= _options.MaximumArtifactLiteralLength
            && !path.Any(char.IsControl)
            && !path.Contains("..", StringComparison.Ordinal)
            && !path.Contains("<", StringComparison.Ordinal)
            && !path.Contains(">", StringComparison.Ordinal)
            && !path.Contains("|", StringComparison.Ordinal)
            && !path.Contains('"', StringComparison.Ordinal)
            && !Uri.TryCreate(path, UriKind.Absolute, out _);
    }

    private bool IsSafeArtifactLiteral(string literal)
    {
        return !string.IsNullOrWhiteSpace(literal)
            && literal.Length <= _options.MaximumArtifactLiteralLength
            && !literal.Any(char.IsControl);
    }

    private bool IsSafeExactArtifactFileNameLiteral(string literal)
    {
        return IsSafeArtifactLiteral(literal)
            && !literal.Contains('/', StringComparison.Ordinal)
            && !literal.Contains('\\', StringComparison.Ordinal)
            && !literal.Contains(':', StringComparison.Ordinal)
            && literal.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && Path.GetExtension(literal).Length > 0
            && !literal.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsSafeProjectItemInclude(string? include)
    {
        return include is not null
            && IsSafeArtifactPathText(include)
            && !include.Contains('$', StringComparison.Ordinal)
            && !include.Contains('*', StringComparison.Ordinal)
            && !include.Contains('?', StringComparison.Ordinal);
    }

    private static bool ShouldIncludeProjectArtifacts(
        CodeExploreRequest request,
        CodeExploreQueryInterpretation queryInterpretation)
    {
        return request.AssociatedArtifacts == CodeExploreAssociatedArtifactsMode.Enabled
            || QueryContainsExplicitArtifactFileName(request.Query, queryInterpretation)
            || queryInterpretation.PathLikeSpans.Any(IsExplicitArtifactPathSpan)
            || QueryContainsStandaloneArtifactFocus(request.Query)
            || HasQualifiedArtifactFocus(queryInterpretation);
    }

    private static bool QueryContainsStandaloneArtifactFocus(string query)
    {
        return ExtractCodeExploreTokens(query).Any(token =>
            !token.Contains('.', StringComparison.Ordinal)
            && !token.Contains('/', StringComparison.Ordinal)
            && !token.Contains('\\', StringComparison.Ordinal)
            && ArtifactFocusTerms.Contains(token.Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal)));
    }

    private static bool QueryContainsExplicitArtifactFileName(
        string query,
        CodeExploreQueryInterpretation queryInterpretation)
    {
        var hasArtifactQualifier = queryInterpretation.Terms
            .Concat(queryInterpretation.ExactIdentifiers)
            .Any(ArtifactFocusQualifierTerms.Contains);
        return ExtractCodeExploreTokens(query)
            .Any(token => IsExplicitArtifactFileNameToken(token, hasArtifactQualifier));
    }

    private static bool IsExplicitArtifactFileNameToken(string token, bool hasArtifactQualifier)
    {
        var fileName = Path.GetFileName(token);

        // Accept conventional editor configuration names.
        if (fileName.Equals("editorconfig", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("globalconfig", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var extension = Path.GetExtension(fileName).TrimStart('.');

        // Reject names without a supported artifact extension.
        if (!fileName.Contains('.', StringComparison.Ordinal)
            || !ArtifactFocusExtensions.Contains(extension))
        {
            return false;
        }

        var nameSegments = fileName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var underscoreIsFileShape = token.Contains('_', StringComparison.Ordinal)
            && (nameSegments.Length <= 2 || !IsQualifiedIdentifierName(fileName));
        var hasFileShape = token.Contains('/', StringComparison.Ordinal)
            || token.Contains('\\', StringComparison.Ordinal)
            || token.Contains('-', StringComparison.Ordinal)
            || underscoreIsFileShape;
        return hasFileShape
            || hasArtifactQualifier
            || IsConventionalArtifactFileName(fileName, extension)
            || (nameSegments.Length == 2
                && !AmbiguousArtifactFocusExtensions.Contains(extension));
    }

    private static bool IsConventionalArtifactFileName(string fileName, string extension)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);

        // Recognize conventional JSON file names without broad JSON matching.
        if (extension.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            return stem.Equals(AppSettingsArtifactStem, StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith($"{AppSettingsArtifactStem}.", StringComparison.OrdinalIgnoreCase)
                || ConventionalJsonArtifactStems.Contains(stem);
        }

        return extension.Equals("config", StringComparison.OrdinalIgnoreCase)
            && ConventionalConfigArtifactStems.Contains(stem);
    }

    private static bool IsExplicitArtifactPathSpan(string pathSpan)
    {
        var fileName = Path.GetFileName(pathSpan);
        var extension = Path.GetExtension(fileName).TrimStart('.');
        return ArtifactFocusExtensions.Contains(extension)
            || ArtifactFocusExtensions.Contains(fileName.TrimStart('.'));
    }

    private static bool HasQualifiedArtifactFocus(CodeExploreQueryInterpretation queryInterpretation)
    {
        var terms = queryInterpretation.Terms
            .Concat(queryInterpretation.ExactIdentifiers)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Require an artifact qualifier before using broad context terms.
        if (!terms.Any(ArtifactFocusQualifierTerms.Contains))
        {
            return false;
        }

        return terms.Any(term => ArtifactFocusContextTerms.Contains(term)
            || ArtifactFocusExtensions.Contains(term.TrimStart('.')));
    }

    private static int GetProjectArtifactRank(
        string path,
        CodeExploreQueryInterpretation queryInterpretation,
        int defaultRank)
    {
        return QueryExplicitlyNamesArtifact(path, queryInterpretation) ? 1 : defaultRank;
    }

    private static bool QueryExplicitlyNamesArtifact(
        string path,
        CodeExploreQueryInterpretation queryInterpretation)
    {
        var fileName = Path.GetFileName(path);

        // Match explicit path anchors by their file name.
        if (queryInterpretation.PathLikeSpans.Any(span =>
            string.Equals(Path.GetFileName(span), fileName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var queryTerms = queryInterpretation.Terms
            .Concat(queryInterpretation.ExactIdentifiers)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fileNameTerms = fileName
            .TrimStart('.')
            .Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return fileNameTerms.Length > 0 && fileNameTerms.All(queryTerms.Contains);
    }

    private static void AddUniqueDirectory(ISet<string> directories, string directory)
    {
        // Add only absolute directory paths to the lookup set.
        if (Path.IsPathRooted(directory))
        {
            directories.Add(Path.GetFullPath(directory));
        }
    }

    private static int GetEndLineForSpan(SourceText text, TextSpan span)
    {
        var safeStart = Math.Min(span.Start, text.Length);
        var safeEnd = Math.Min(span.End, text.Length);
        var endPosition = Math.Max(safeEnd - 1, safeStart);
        return text.Lines.GetLineFromPosition(Math.Min(endPosition, text.Length)).LineNumber + 1;
    }

    private static TextSpan? CreateArtifactSpan(SourceText text, int? startLine, int? endLine)
    {
        // Select the whole artifact when no start line is supplied.
        if (startLine is null)
        {
            return new TextSpan(0, text.Length);
        }

        // Reject start lines outside the captured text.
        if (startLine.Value <= 0 || startLine.Value > text.Lines.Count)
        {
            return null;
        }

        var line = text.Lines[startLine.Value - 1];

        // Select one line when no end line is supplied.
        if (endLine is null)
        {
            return line.Span;
        }

        // Reject reversed or out-of-range end lines.
        if (endLine.Value < startLine.Value || endLine.Value > text.Lines.Count)
        {
            return null;
        }

        return TextSpan.FromBounds(line.Start, text.Lines[endLine.Value - 1].EndIncludingLineBreak);
    }

    private static CodeExploreArtifactMediaKind ClassifyReturnedArtifactMedia(string path)
    {
        var fileName = Path.GetFileName(path);
        var extension = Path.GetExtension(path);

        // Distinguish JSON configuration and schema content.
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jsonc", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
                ? CodeExploreArtifactMediaKind.Configuration
                : fileName.Contains("schema", StringComparison.OrdinalIgnoreCase)
                    ? CodeExploreArtifactMediaKind.Schema
                    : CodeExploreArtifactMediaKind.Json;
        }

        // Classify project and shared build files.
        if (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
        {
            return CodeExploreArtifactMediaKind.ProjectMetadata;
        }

        // Classify XML content that is not a build project.
        if (extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".resx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ruleset", StringComparison.OrdinalIgnoreCase))
        {
            return CodeExploreArtifactMediaKind.Xml;
        }

        // Distinguish prompt markdown from general documentation.
        if (extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                || fileName.Contains("template", StringComparison.OrdinalIgnoreCase)
                    ? CodeExploreArtifactMediaKind.Prompt
                    : CodeExploreArtifactMediaKind.Markdown;
        }

        // Classify explicit prompt and template formats.
        if (extension.Equals(".prompt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".prompty", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".tmpl", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".template", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".liquid", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".scriban", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mustache", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".handlebars", StringComparison.OrdinalIgnoreCase))
        {
            return CodeExploreArtifactMediaKind.Prompt;
        }

        // Classify conventional configuration files.
        if (fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals(".globalconfig", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".config", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase))
        {
            return CodeExploreArtifactMediaKind.Configuration;
        }

        // Classify schema-specific file extensions.
        if (extension.Equals(".schema", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".graphql", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".gql", StringComparison.OrdinalIgnoreCase))
        {
            return CodeExploreArtifactMediaKind.Schema;
        }

        return CodeExploreArtifactMediaKind.Text;
    }

    private static CodeExploreArtifactCandidateKey CreateArtifactCandidateKey(CodeExploreArtifactCandidate candidate)
    {
        return new CodeExploreArtifactCandidateKey(
            Path.GetFullPath(candidate.FilePath),
            candidate.Relationship,
            candidate.StartLine,
            candidate.EndLine,
            candidate.ExpectedFileSha256,
            candidate.ExpectedWorkspaceGeneration);
    }

    private static string CreateLogicalArtifactCandidateKey(CodeExploreLogicalArtifactCandidate candidate)
    {
        return string.Join(
            '|',
            "logical",
            candidate.Relationship,
            candidate.LogicalName,
            candidate.Origin.RelativeOriginFilePath,
            candidate.Origin.OriginRange.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture),
            candidate.Origin.OriginRange.EndLine.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string CreateArtifactCandidateRejectionOmission(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreArtifactCandidate candidate,
        string? rejectionReason)
    {
        var reason = rejectionReason ?? "path failed artifact policy.";
        var pathDisplay = TryCreateRejectedArtifactPathDisplay(snapshot, candidate.FilePath, reason);
        var candidateIdentity = pathDisplay is null
            ? $"Associated artifact candidate ({candidate.Relationship})"
            : $"Associated artifact candidate '{BoundText(pathDisplay, 160)}' ({candidate.Relationship})";
        return $"{candidateIdentity} was omitted: {reason}";
    }

    private static string? TryCreateRejectedArtifactPathDisplay(
        AdvancedSemanticSnapshot snapshot,
        string candidatePath,
        string rejectionReason)
    {
        // Do not expose paths rejected for sensitive content.
        if (rejectionReason.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || rejectionReason.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || rejectionReason.Contains("sensitivity", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.RepositoryPath));
            var fullPath = Path.GetFullPath(Path.IsPathRooted(candidatePath)
                ? candidatePath
                : Path.Combine(root, candidatePath));

            // Keep omission paths inside the repository boundary.
            if (!fullPath.Equals(root, PathComparison)
                && !fullPath.StartsWith(root + Path.DirectorySeparatorChar, PathComparison))
            {
                return null;
            }

            return Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        }
        catch (Exception exception) when (exception is ArgumentException
            or IOException
            or NotSupportedException
            or PathTooLongException
            or System.Security.SecurityException)
        {
            return null;
        }
    }

    private sealed record CodeExploreArtifactProjection(
        IReadOnlyList<CodeExploreAssociatedArtifact> Artifacts,
        CodeExploreArtifactCoverage Coverage);

    private sealed class CodeExploreExactNameLookupState
    {
        private readonly int _maximumLiterals;
        private readonly int _maximumLookups;
        private readonly HashSet<string> _literals = new(PathComparer);
        private readonly HashSet<string> _lookups = new(PathComparer);
        private readonly Dictionary<string, CodeExploreArtifactFileSearchResult> _results = new(PathComparer);
        private bool _literalLimitReported;
        private bool _lookupLimitReported;

        internal CodeExploreExactNameLookupState(int maximumLiterals, int maximumLookups)
        {
            _maximumLiterals = Math.Max(0, maximumLiterals);
            _maximumLookups = Math.Max(0, maximumLookups);
        }

        internal bool TryAdmitLiteral(string fileName, out string? omission)
        {
            omission = null;

            // Reuse literals already admitted to the budget.
            if (_literals.Contains(fileName))
            {
                return true;
            }

            // Bound the number of distinct file-name literals.
            if (_literals.Count >= _maximumLiterals)
            {
                // Report the literal limit only once.
                if (!_literalLimitReported)
                {
                    _literalLimitReported = true;
                    omission = $"Bounded exact-name associated artifact lookup skipped additional file-name literals after reaching the {_maximumLiterals}-literal query bound.";
                }

                return false;
            }

            _literals.Add(fileName);
            return true;
        }

        internal bool TryAdmitLookup(
            string directory,
            string fileName,
            out string? omission)
        {
            omission = null;
            var key = CreateLookupKey(directory, fileName);

            // Reuse directory lookups already admitted to the budget.
            if (_lookups.Contains(key))
            {
                return true;
            }

            // Bound the number of distinct directory lookups.
            if (_lookups.Count >= _maximumLookups)
            {
                // Report the lookup limit only once.
                if (!_lookupLimitReported)
                {
                    _lookupLimitReported = true;
                    omission = $"Bounded exact-name associated artifact lookup skipped additional directory scans after reaching the {_maximumLookups}-lookup query bound.";
                }

                return false;
            }

            _lookups.Add(key);
            return true;
        }

        internal CodeExploreArtifactFileSearchResult? GetCachedResult(
            string directory,
            string fileName)
        {
            return _results.GetValueOrDefault(CreateLookupKey(directory, fileName));
        }

        internal void CacheResult(
            string directory,
            string fileName,
            CodeExploreArtifactFileSearchResult result)
        {
            _results[CreateLookupKey(directory, fileName)] = result;
        }

        private static string CreateLookupKey(string directory, string fileName)
        {
            return string.Join('|', Path.GetFullPath(directory), fileName);
        }
    }

    private sealed record ProjectedCodeExploreArtifact(
        CodeExploreAssociatedArtifact Artifact,
        int SourceCharacters,
        bool CharacterLimitReached,
        IReadOnlyList<CodeExploreArtifactContinuationTarget> ContinuationTargets);

    private sealed record CodeExploreArtifactOrigin(
        CodeExploreSectionCandidate Candidate,
        Project? Project,
        string ProjectName,
        string? ProjectDirectory,
        string OriginDirectory,
        string RelativeOriginFilePath,
        SourceRange OriginRange,
        string? OriginSymbolId);

    private sealed record CodeExploreArtifactCandidate(
        string FilePath,
        CodeExploreArtifactRelationshipKind Relationship,
        CodeExploreArtifactEvidenceLevel Evidence,
        CodeExploreArtifactOrigin Origin,
        IReadOnlyList<string> SelectionReasons,
        int Rank,
        int? StartLine = null,
        int? EndLine = null,
        string? ExpectedFileSha256 = null,
        long? ExpectedWorkspaceGeneration = null);

    private readonly record struct CodeExploreArtifactCandidateKey(
        string FilePath,
        CodeExploreArtifactRelationshipKind Relationship,
        int? StartLine,
        int? EndLine,
        string? ExpectedFileSha256,
        long? ExpectedWorkspaceGeneration);

    private sealed class CodeExploreArtifactCandidateKeyComparer : IEqualityComparer<CodeExploreArtifactCandidateKey>
    {
        internal static CodeExploreArtifactCandidateKeyComparer Instance { get; } = new();

        public bool Equals(CodeExploreArtifactCandidateKey left, CodeExploreArtifactCandidateKey right)
        {
            return PathComparer.Equals(left.FilePath, right.FilePath)
                && left.Relationship == right.Relationship
                && left.StartLine == right.StartLine
                && left.EndLine == right.EndLine
                && StringComparer.OrdinalIgnoreCase.Equals(left.ExpectedFileSha256, right.ExpectedFileSha256)
                && left.ExpectedWorkspaceGeneration == right.ExpectedWorkspaceGeneration;
        }

        public int GetHashCode(CodeExploreArtifactCandidateKey candidate)
        {
            var hash = default(HashCode);
            hash.Add(candidate.FilePath, PathComparer);
            hash.Add(candidate.Relationship);
            hash.Add(candidate.StartLine);
            hash.Add(candidate.EndLine);
            hash.Add(candidate.ExpectedFileSha256, StringComparer.OrdinalIgnoreCase);
            hash.Add(candidate.ExpectedWorkspaceGeneration);
            return hash.ToHashCode();
        }
    }

    private sealed record CodeExploreLogicalArtifactCandidate(
        string LogicalName,
        CodeExploreArtifactRelationshipKind Relationship,
        CodeExploreArtifactEvidenceLevel Evidence,
        CodeExploreArtifactOrigin Origin,
        IReadOnlyList<string> SelectionReasons,
        int Rank);

    private sealed record CodeExploreArtifactWorkItem(
        CodeExploreArtifactCandidate? FileCandidate,
        CodeExploreLogicalArtifactCandidate? LogicalCandidate,
        int Rank,
        string SortKey,
        CodeExploreArtifactRelationshipKind Relationship,
        string OriginSymbolSortKey)
    {
        internal static CodeExploreArtifactWorkItem Create(CodeExploreArtifactCandidate candidate)
        {
            return new CodeExploreArtifactWorkItem(
                candidate,
                null,
                candidate.Rank,
                candidate.FilePath,
                candidate.Relationship,
                candidate.Origin.OriginSymbolId ?? string.Empty);
        }

        internal static CodeExploreArtifactWorkItem Create(CodeExploreLogicalArtifactCandidate candidate)
        {
            return new CodeExploreArtifactWorkItem(
                null,
                candidate,
                candidate.Rank,
                candidate.LogicalName,
                candidate.Relationship,
                candidate.Origin.OriginSymbolId ?? string.Empty);
        }
    }

    private sealed record CodeExploreAnchor(
        CodeExploreAnchorKind Kind,
        string Value,
        int? Line,
        int? EndLine,
        bool StartAtLine,
        CodeExplorePathSelectionMode SelectionMode,
        string? ExpectedFileSha256,
        long? ExpectedWorkspaceGeneration,
        int? AllocationRank);

    private sealed record CodeExploreSymbolResolution(bool AlternativesCapped);

    private sealed record CodeExploreSymbolGroup(
        SemanticSymbolIdentity Identity,
        IReadOnlyList<ISymbol> Symbols);

    private sealed record CodeExploreLocatedSymbolGroup(
        CodeExploreSymbolGroup Group,
        CodeExploreLocation Location);

    /// <summary>Shares only current bytes across one invocation's sequential source projections.</summary>
    private sealed class CodeExploreSourceCaptures : ICodeExploreSourceReader
    {
        private readonly ICodeExploreSourceReader _reader;
        private readonly Dictionary<string, CodeExploreSourceText> _files = new(PathComparer);

        internal CodeExploreSourceCaptures(ICodeExploreSourceReader reader)
        {
            _reader = reader;
        }

        /// <inheritdoc />
        public bool IsPathAllowed(string path) => _reader.IsPathAllowed(path);

        /// <inheritdoc />
        public bool IsCaptureCurrent(CodeExploreSourceText capture) => _reader.IsCaptureCurrent(capture);

        /// <inheritdoc />
        public async Task<CodeExploreSourceText> ReadTextAsync(string path, int maximumBytes, CancellationToken cancellationToken = default)
        {
            // All consumers use the same invocation-wide source byte ceiling.
            cancellationToken.ThrowIfCancellationRequested();

            // Capture each file once for consistent evidence within the query.
            if (!_files.TryGetValue(path, out var capture))
            {
                capture = await _reader.ReadTextAsync(path, maximumBytes, cancellationToken);
                _files.Add(path, capture);
                return capture;
            }

            // A prior read does not authorize a later range.
            if (!_reader.IsPathAllowed(path))
            {
                throw new UnauthorizedAccessException();
            }

            return capture;
        }

        internal CodeExploreSourceText? GetCapture(string path) => _files.GetValueOrDefault(path);
    }

    private sealed record CodeExploreSectionCandidate(
        Document? Document,
        string FilePath,
        TextSpan? Span,
        SemanticSymbolIdentity? Identity,
        CodeExploreLocation? Location,
        CodeExploreAnchorKind AnchorKind,
        string Anchor,
        string SelectionReason,
        int Priority,
        int? PreferredLine,
        int? EndLine,
        bool StartAtLine,
        CodeExplorePathSelectionMode SelectionMode,
        string? ExpectedFileSha256,
        long? ExpectedWorkspaceGeneration,
        int? AllocationRank,
        SourceText? PreloadedText,
        CodeExploreSourceImportance Importance = CodeExploreSourceImportance.Supporting,
        bool IsFlowSpine = false,
        bool IsSourceGenerated = false)
    {
        /// <summary>Gets additional declaration identities represented by a clustered source span.</summary>
        public IReadOnlyList<SemanticSymbolIdentity> AdditionalIdentities { get; init; } = [];
    }

    private enum CodeExploreSourceImportance
    {
        Supporting,
        ConnectedMethod,
        FlowSpine,
        Named,
        Pinned,
    }

    /// <summary>Owns synchronized cancellation for one shared catalog or graph build.</summary>
    private interface ISharedCodeExploreBuild
    {
        /// <summary>Cancels unfinished work without racing cancellation-source disposal.</summary>
        void Cancel();
    }

    private sealed class SharedCodeExploreBuild<T>(
        Guid workspaceId,
        long generation,
        CancellationTokenSource cancellation,
        Task<T> task) : ISharedCodeExploreBuild
    {
        private readonly Lock _cancellationGate = new();
        private bool _cancelInProgress;
        private bool _cancellationDisposed;
        private bool _disposeCancellationRequested;

        public Guid WorkspaceId { get; } = workspaceId;

        public long Generation { get; } = generation;

        public Task<T> Task { get; } = task;

        public int WaiterCount { get; set; }

        public void Cancel()
        {
            lock (_cancellationGate)
            {
                // Avoid repeated or overlapping cancellation requests.
                if (_cancellationDisposed || _cancelInProgress)
                {
                    return;
                }

                _cancelInProgress = true;
                try
                {
                    cancellation.Cancel();
                }
                finally
                {
                    _cancelInProgress = false;

                    // Complete disposal requested during cancellation.
                    if (_disposeCancellationRequested)
                    {
                        _cancellationDisposed = true;
                        cancellation.Dispose();
                    }
                }
            }
        }

        public void DisposeCancellation()
        {
            lock (_cancellationGate)
            {
                // Do not dispose the cancellation source twice.
                if (_cancellationDisposed)
                {
                    return;
                }

                // Defer disposal until an active cancellation request ends.
                if (_cancelInProgress)
                {
                    _disposeCancellationRequested = true;
                    return;
                }

                _cancellationDisposed = true;
                cancellation.Dispose();
            }
        }
    }

    private sealed record CodeExploreToolCapabilityDescriptor(
        string ToolTypeName,
        string Family,
        IReadOnlySet<string> RelatedContractTypeNames);

    private sealed record CodeExploreRankedCandidate(
        CodeExploreDeclarationCatalogEntry Entry,
        CodeExploreCandidateTier Tier,
        CodeExploreSelectionReason Reasons,
        int Score,
        int CoveredTermCount,
        string AmbiguityGroup,
        double GraphMass = 0,
        bool IsGraphSeed = false,
        bool IsFocusedNameMatch = false,
        ExecutionFocus Focus = ExecutionFocus.None);

    private enum ExecutionFocus
    {
        None,
        SupportingMethod,
        SubjectMethod,
        ConnectedMethod,
        Operation,
        EntryPoint,
    }

    private sealed record CodeExploreTermCoverage(
        string QueryTerm,
        string CanonicalTerm,
        double Strength);

    private sealed class DescendingGraphMassComparer(double maximumGraphMass) : IComparer<double>
    {
        private readonly double _tieThreshold = Math.Max(0, maximumGraphMass)
            * CodeExploreRelevancePolicy.GraphMassTieRatio;

        public int Compare(double left, double right)
        {
            return Math.Abs(left - right) <= _tieThreshold
                ? 0
                : right.CompareTo(left);
        }
    }

    private sealed record NaturalLanguageIntentAdjustment(
        int Score,
        CodeExploreSelectionReason Reasons,
        CodeExploreCandidateTier Tier);

    private sealed record CodeExploreScaleProject(
        Project Project,
        bool ProjectFileAllowed,
        int DocumentCount,
        int GeneratedDocumentCount);

    private sealed record NaturalLanguageCodeExploreDiscovery(
        IReadOnlyList<CodeExploreAnchor> Anchors,
        CodeExploreQueryInterpretation Interpretation,
        CodeExploreNaturalLanguageIntent Intent,
        CodeExploreDiscoverySummary Discovery,
        CodeExploreCandidateSummary[] Candidates,
        IReadOnlyList<CodeExploreRankedCandidate> SourceCompanions,
        IReadOnlyDictionary<string, CodeExploreSelectedRelevance> SelectedRelevance,
        IReadOnlyList<string> UnresolvedTerms,
        IReadOnlyList<string> Omissions);

    private readonly struct ExplorationMeasurement(TimeProvider clock, string phase) : IDisposable
    {
        private readonly long _start = clock.GetTimestamp();

        public void Dispose()
        {
            SemanticLoadMetrics.ExplorationDuration.Record(
                clock.GetElapsedTime(_start).TotalMilliseconds,
                new KeyValuePair<string, object?>("phase", phase));
        }
    }

    private sealed record CodeExploreSelectedRelevance(
        int Rank,
        int Score,
        double GraphMass,
        CodeExploreSelectionReason Reasons);

    private sealed record LocatedSemanticDocument(Document Document, bool IsSourceGenerated);

    private sealed record ProjectedCodeExploreSection(
        CodeExploreFileSection Section,
        int SourceCharacters,
        IReadOnlyList<CodeExploreContinuationTarget> ContinuationTargets,
        SourceText? Text = null,
        TextSpan? Span = null,
        bool IsSourceGenerated = false);

    private enum CodeExploreArtifactCandidateAdmission
    {
        Accepted,
        Rejected,
        Duplicate,
        LimitReached,
    }

    private enum CodeExploreNaturalLanguageIntent
    {
        Exact,
        Impact,
        Flow,
        ToolCapabilityExplanation,
        Survey,
    }

    private sealed record CodeExplorePriorCoverage(
        CodeExploreBackReference? BackReference,
        int SourceCharacters,
        string? DisqualificationReason);

    private sealed record CodeExploreFlowAnchor(
        SemanticSymbolIdentity Identity,
        ISymbol Symbol,
        CodeExploreLocation Location);

    private sealed record CodeExploreCallEvidence(
        ISymbol Caller,
        ISymbol Callee,
        Location? Site);

    private sealed record CodeExplorePathSearchResult(
        IReadOnlyList<CodeExploreCallEvidence> Edges,
        IReadOnlyList<CodeExploreCallEvidence> CycleEdges,
        bool IsComplete,
        bool DepthLimitReached,
        bool NodeLimitReached,
        bool EdgeLimitReached,
        string Reason);

    private sealed record CodeExplorePairPathCandidate(
        CodeExploreFlowAnchor From,
        CodeExploreFlowAnchor To,
        CodeExplorePathSearchResult Result);

    private sealed class CodeExploreFlowTraversalBudget
    {
        private readonly HashSet<string> _nodeIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _edgeKeys = new(StringComparer.Ordinal);

        internal bool TryAddNode(string nodeId, int maximumNodes)
        {
            // Accept nodes that already occupy a budget slot.
            if (_nodeIds.Contains(nodeId))
            {
                return true;
            }

            // Reject new nodes when the shared node budget is full.
            if (_nodeIds.Count >= maximumNodes)
            {
                return false;
            }

            _nodeIds.Add(nodeId);
            return true;
        }

        internal bool TryAddEdge(string edgeKey, int maximumEdges)
        {
            // Accept edges that already occupy a budget slot.
            if (_edgeKeys.Contains(edgeKey))
            {
                return true;
            }

            // Reject new edges when the shared edge budget is full.
            if (_edgeKeys.Count >= maximumEdges)
            {
                return false;
            }

            _edgeKeys.Add(edgeKey);
            return true;
        }

        internal bool HasEdgeCapacity(int maximumEdges)
        {
            return _edgeKeys.Count < maximumEdges;
        }
    }

    private sealed record CodeExploreFlowNodeDraft(
        ISymbol Symbol,
        CodeExploreFlowNodeRole Role,
        int Depth);

    private static async Task<IReadOnlyList<CodeExploreFlowAnchor>> ResolveCodeExploreFlowAnchorsAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRequest request,
        IReadOnlyList<CodeExploreAnchorResolution> resolutions,
        CancellationToken cancellationToken)
    {
        var anchors = new List<CodeExploreFlowAnchor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Create flow anchors only from successfully resolved symbols.
        foreach (var resolution in resolutions.Where(resolution => resolution.Outcome == CodeExploreResolutionOutcome.Resolved
            && resolution.SelectedSymbol is not null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selectedSymbol = resolution.SelectedSymbol
                ?? throw new InvalidOperationException("Resolved symbol metadata cannot be null.");
            var groups = await ResolveSymbolGroupsInSnapshotAsync(
                snapshot,
                selectedSymbol.Id,
                request.PathAnchors,
                cancellationToken);
            CodeExploreSymbolGroup? selectedGroup = null;
            CodeExploreLocation? selectedLocation = null;

            // Select a source location from the resolved declaration groups.
            foreach (var group in groups)
            {
                var location = await FirstCodeExploreGroupLocationAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    group,
                    cancellationToken);

                // Ignore declaration groups without an allowed location.
                if (location is null)
                {
                    continue;
                }

                selectedGroup ??= group;
                selectedLocation ??= location;

                // Prefer the group that matches the resolved location.
                if (CodeExploreLocationsEqual(location, resolution.SelectedLocation))
                {
                    selectedGroup = group;
                    selectedLocation = location;
                    break;
                }
            }

            var symbol = selectedGroup is { Symbols.Count: > 0 } ? selectedGroup.Symbols[0] : default;

            // Skip anchors without unique, usable symbol and location evidence.
            if (symbol is null || selectedLocation is null || !seen.Add(selectedSymbol.Id))
            {
                continue;
            }

            anchors.Add(new CodeExploreFlowAnchor(selectedSymbol, symbol, selectedLocation));
        }

        return anchors;
    }

    private static bool CodeExploreLocationsEqual(
        CodeExploreLocation left,
        CodeExploreLocation? right)
    {
        return right is not null
            && string.Equals(left.ProjectName, right.ProjectName, StringComparison.Ordinal)
            && string.Equals(left.TargetFramework, right.TargetFramework, StringComparison.Ordinal)
            && string.Equals(left.FilePath, right.FilePath, PathComparison)
            && left.Range.Equals(right.Range);
    }

    private static bool ShouldBuildCodeExploreFlow(
        CodeExploreRequest request,
        IReadOnlyList<CodeExploreFlowAnchor> anchors,
        CodeExploreNaturalLanguageIntent? naturalLanguageIntent)
    {
        // Require two anchors before searching for a connecting flow.
        if (anchors.Count < 2)
        {
            return false;
        }

        return request.Mode is CodeExploreMode.Survey or CodeExploreMode.Flow or CodeExploreMode.Impact
            || (request.Mode == CodeExploreMode.Auto
                && naturalLanguageIntent is not CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
                    and not CodeExploreNaturalLanguageIntent.Survey);
    }

    private static bool ShouldBuildCodeExploreBlastRadius(
        CodeExploreRequest request,
        IReadOnlyList<CodeExploreFlowAnchor> anchors,
        CodeExploreNaturalLanguageIntent? naturalLanguageIntent)
    {
        return anchors.Count > 0
            && (request.Mode is CodeExploreMode.Survey or CodeExploreMode.Flow or CodeExploreMode.Impact
                || (request.Mode == CodeExploreMode.Auto
                    && anchors.Count >= 2
                    && naturalLanguageIntent is not CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
                        and not CodeExploreNaturalLanguageIntent.Survey));
    }

    private static async Task<CodeExploreFlow> BuildCodeExploreFlowAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRequest request,
        IReadOnlyList<CodeExploreFlowAnchor> anchors,
        List<CodeExploreSectionCandidate> sourceCandidates,
        CancellationToken cancellationToken)
    {
        // Seed retained flow nodes and source identities from the ordered named anchors.
        var orderedAnchors = anchors
            .OrderBy(anchor => anchor.Identity.Id, StringComparer.Ordinal)
            .ToArray();
        var namedIds = orderedAnchors
            .Select(anchor => anchor.Identity.Id)
            .ToHashSet(StringComparer.Ordinal);
        var retainedAnchors = orderedAnchors
            .Take(request.Limits.MaximumFlowNodes)
            .ToArray();
        var nodeDrafts = retainedAnchors.ToDictionary(
            anchor => anchor.Identity.Id,
            anchor => new CodeExploreFlowNodeDraft(anchor.Symbol, CodeExploreFlowNodeRole.NamedAnchor, 0),
            StringComparer.Ordinal);
        var resultNodeIds = nodeDrafts.Keys.ToHashSet(StringComparer.Ordinal);
        var candidateSymbolsAdded = new HashSet<string>(
            sourceCandidates
                .Select(candidate => candidate.Identity?.Id)
                .Where(id => id is not null)
                .Select(id => id ?? string.Empty),
            StringComparer.Ordinal);
        var bridgeIds = new HashSet<string>(StringComparer.Ordinal);
        var boundaryCallerIds = new HashSet<string>(StringComparer.Ordinal);
        var searchBudget = new CodeExploreFlowTraversalBudget();

        // Reserve traversal capacity for the retained anchors.
        foreach (var anchor in retainedAnchors)
        {
            _ = searchBudget.TryAddNode(anchor.Identity.Id, request.Limits.MaximumFlowNodes);
        }

        // Track traversal evidence and the limits affecting the final flow projection.
        var pathSearchCache = new Dictionary<string, CodeExplorePathSearchResult>(StringComparer.Ordinal);
        var paths = new List<CodeExploreFlowPath>();
        var deferredIncompletePaths = new List<CodeExploreFlowPath>();
        var edgeOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var edges = new List<CodeExploreFlowEdge>();
        var dispatchBranches = new List<CodeExploreDispatchBranch>();
        var boundaries = new List<CodeExploreFlowBoundary>();
        var omissions = new List<string>();
        var depthReached = false;
        var nodeReached = orderedAnchors.Length > retainedAnchors.Length;
        var edgeReached = false;
        var pathLimitReached = false;
        var evidenceOmitted = false;

        // Report when even the resolved anchors exceed node capacity.
        if (nodeReached)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The flow node limit is smaller than the resolved anchor count; flow paths were omitted."));
        }

        // Search anchor connections when the initial nodes fit the budget.
        else
        {
            var completeCandidates = new List<CodeExplorePairPathCandidate>();
            var frontierCandidates = new List<CodeExplorePairPathCandidate>();
            var incompleteCandidates = new List<CodeExplorePairPathCandidate>();

            // Compare each distinct pair of ordered anchors.
            for (var fromIndex = 0; fromIndex < orderedAnchors.Length; fromIndex++)
            {
                // Search each later anchor in both directions.
                for (var toIndex = fromIndex + 1; toIndex < orderedAnchors.Length; toIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var forward = await FindCodeExploreFlowPathAsync(
                        snapshot,
                        orderedAnchors[fromIndex].Symbol,
                        orderedAnchors[toIndex].Symbol,
                        request.Limits,
                        searchBudget,
                        pathSearchCache,
                        cancellationToken);
                    var reverse = await FindCodeExploreFlowPathAsync(
                        snapshot,
                        orderedAnchors[toIndex].Symbol,
                        orderedAnchors[fromIndex].Symbol,
                        request.Limits,
                        searchBudget,
                        pathSearchCache,
                        cancellationToken);
                    depthReached |= forward.DepthLimitReached || reverse.DepthLimitReached;
                    nodeReached |= forward.NodeLimitReached || reverse.NodeLimitReached;
                    edgeReached |= forward.EdgeLimitReached || reverse.EdgeLimitReached;
                    var selected = SelectCodeExplorePairPathCandidate(
                        orderedAnchors[fromIndex],
                        orderedAnchors[toIndex],
                        forward,
                        reverse);

                    // Prefer complete connections between the anchor pair.
                    if (selected.Result.IsComplete)
                    {
                        completeCandidates.Add(selected);
                    }

                    // Keep useful partial call paths as frontier candidates.
                    else if (selected.Result.Edges.Count > 0)
                    {
                        frontierCandidates.Add(selected);
                    }

                    // Keep failed connections for the incomplete-path summary.
                    else
                    {
                        incompleteCandidates.Add(selected);
                    }
                }
            }

            // Admit complete paths before partial frontiers and evidence-free fallback paths.
            foreach (var candidate in completeCandidates.OrderBy(candidate => candidate.Result.Edges.Count)
                .ThenBy(candidate => candidate.Result.Edges.Sum(edge => DispatchSortRank(ClassifyDispatch(edge.Callee))))
                .ThenBy(candidate => candidate.From.Identity.Id, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.To.Identity.Id, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Stop complete-path output at the requested limit.
                if (paths.Count >= request.Limits.MaximumFlowPaths)
                {
                    pathLimitReached = true;
                    break;
                }

                _ = await TryAdmitPathAsync(candidate);
            }

            // Rank partial frontiers by length, dispatch, and anchor identity.
            foreach (var candidate in frontierCandidates.OrderBy(candidate => candidate.Result.Edges.Count)
                .ThenBy(candidate => candidate.Result.Edges.Sum(edge => DispatchSortRank(ClassifyDispatch(edge.Callee))))
                .ThenBy(candidate => candidate.From.Identity.Id, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.To.Identity.Id, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Stop frontier output at the requested path limit.
                if (paths.Count >= request.Limits.MaximumFlowPaths)
                {
                    pathLimitReached = true;
                    break;
                }

                _ = await TryAdmitPathAsync(candidate);
            }

            // Include incomplete paths only while output capacity remains.
            if (paths.Count < request.Limits.MaximumFlowPaths && !pathLimitReached)
            {
                // Fill remaining slots with deferred and incomplete paths.
                foreach (var path in deferredIncompletePaths
                    .Concat(incompleteCandidates
                        .OrderBy(candidate => candidate.From.Identity.Id, StringComparer.Ordinal)
                        .ThenBy(candidate => candidate.To.Identity.Id, StringComparer.Ordinal)
                        .Select(CreateIncompleteCodeExploreFlowPath)))
                {
                    // Stop incomplete-path output at the same path limit.
                    if (paths.Count >= request.Limits.MaximumFlowPaths)
                    {
                        pathLimitReached = true;
                        break;
                    }

                    paths.Add(path);
                }
            }

            pathLimitReached |= completeCandidates.Count > paths.Count(candidate => candidate.IsComplete);
        }

        // Disclose paths omitted by the selected-path limit.
        if (pathLimitReached)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The maximum selected flow-path count was reached."));
        }

        // Add dispatch alternatives only when a branch budget is available.
        if (request.Limits.MaximumDispatchBranches > 0)
        {
            var dispatchLimitReached = await AddDispatchBranchesAsync(
                snapshot,
                projection,
                sourceReader,
                request,
                edges,
                nodeDrafts,
                candidateSymbolsAdded,
                sourceCandidates,
                dispatchBranches,
                omissions,
                cancellationToken);
            nodeReached |= dispatchLimitReached;
        }

        var nodes = new List<CodeExploreFlowNode>();

        // Project retained nodes in stable depth and identity order.
        foreach (var item in nodeDrafts
            .OrderBy(item => item.Value.Depth)
            .ThenBy(item => item.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Stop node output at the requested limit.
            if (nodes.Count >= request.Limits.MaximumFlowNodes)
            {
                nodeReached = true;
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "The returned flow node limit was reached."));
                break;
            }

            var identity = CreateIdentity(item.Value.Symbol);
            var locations = await CreateCodeExploreLocationsAsync(
                snapshot,
                projection,
                sourceReader,
                item.Value.Symbol,
                cancellationToken);

            // Omit non-anchor symbols when their required source is unavailable.
            if (locations.Count == 0 && !item.Value.Role.Equals(CodeExploreFlowNodeRole.NamedAnchor) && HasSourceEvidence(item.Value.Symbol))
            {
                evidenceOmitted = true;
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "Flow symbols outside the invocation path policy were omitted."));
                continue;
            }

            nodes.Add(new CodeExploreFlowNode(
                identity,
                item.Value.Role,
                item.Value.Depth,
                null,
                namedIds.Contains(identity.Id),
                item.Value.Role == CodeExploreFlowNodeRole.Connector,
                locations));
        }

        omissions.Add(ModelVisibleStructuredFact.Exact(
            "Dynamic, reflection, dependency-injection, and runtime-only call targets are not inferred unless Roslyn exposes an unresolved call-site boundary in returned source."));
        var distinctOmissions = omissions
            .Concat(BuildOmissions(depthReached, nodeReached, edgeReached, false))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var hasIncompletePath = paths.Any(path => !path.IsComplete);
        var traversalComplete = !depthReached && !nodeReached && !edgeReached && !pathLimitReached && !evidenceOmitted && !hasIncompletePath;
        return new CodeExploreFlow(
            paths,
            nodes,
            edges,
            dispatchBranches,
            boundaries,
            new SemanticTraversalSummary(
                nodes.Count,
                edges.Count,
                traversalComplete,
                depthReached,
                nodeReached,
                edgeReached,
                false,
                distinctOmissions));

        async Task<bool> TryAdmitPathAsync(CodeExplorePairPathCandidate candidate)
        {
            var pathNodeIds = CreateFlowPathNodeIds(candidate.Result.Edges);
            var pathSymbols = candidate.Result.Edges
                .SelectMany(edge => new[] { edge.Caller, edge.Callee })
                .Distinct(SymbolEqualityComparer.Default)
                .ToArray();

            // Check source access for every symbol on the selected path.
            foreach (var symbol in pathSymbols)
            {
                // Reject a path when a symbol is outside the source policy.
                if (!await IsPolicyAllowedFlowSymbolAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    symbol,
                    cancellationToken))
                {
                    evidenceOmitted = true;
                    omissions.Add(ModelVisibleStructuredFact.Exact(
                        "A compiler-proven path was omitted because one or more connector symbols are outside the invocation path policy."));
                    deferredIncompletePaths.Add(new CodeExploreFlowPath(
                        candidate.From.Identity.Id,
                        candidate.To.Identity.Id,
                        [candidate.From.Identity.Id, candidate.To.Identity.Id],
                        [],
                        false,
                        ModelVisibleStructuredFact.Exact(
                            "The path crosses source outside the invocation path policy.")));
                    return false;
                }
            }

            var pathBridgeIds = pathNodeIds
                .Where(id => !namedIds.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            // Defer paths that need too many unnamed connector symbols.
            if (bridgeIds.Count + pathBridgeIds.Count(id => !bridgeIds.Contains(id)) > request.Limits.MaximumFlowBridgeSymbols)
            {
                nodeReached = true;
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "A compiler-proven path was omitted because the unnamed connector limit was reached."));
                deferredIncompletePaths.Add(new CodeExploreFlowPath(
                    candidate.From.Identity.Id,
                    candidate.To.Identity.Id,
                    [candidate.From.Identity.Id, candidate.To.Identity.Id],
                    [],
                    false,
                    ModelVisibleStructuredFact.Exact(
                        "The path requires more unnamed connector symbols than the request permits.")));
                return false;
            }

            var newPathNodeIds = pathNodeIds
                .Where(id => !resultNodeIds.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            // Defer paths whose nodes exceed the output budget.
            if (resultNodeIds.Count + newPathNodeIds.Length > request.Limits.MaximumFlowNodes)
            {
                nodeReached = true;
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "A compiler-proven path was omitted because the returned flow node limit was reached."));
                deferredIncompletePaths.Add(new CodeExploreFlowPath(
                    candidate.From.Identity.Id,
                    candidate.To.Identity.Id,
                    [candidate.From.Identity.Id, candidate.To.Identity.Id],
                    [],
                    false,
                    ModelVisibleStructuredFact.Exact(
                        "The path would exceed the returned flow node limit.")));
                return false;
            }

            var cycleEdges = candidate.Result.CycleEdges
                .Where(edge => pathNodeIds.Contains(CreateIdentity(edge.Caller).Id, StringComparer.Ordinal)
                    && pathNodeIds.Contains(CreateIdentity(edge.Callee).Id, StringComparer.Ordinal))
                .DistinctBy(CreateFlowEdgeKey)
                .ToArray();
            var newPathEdgeCount = candidate.Result.Edges
                .Concat(cycleEdges)
                .Select(CreateFlowEdgeKey)
                .Distinct(StringComparer.Ordinal)
                .Count(key => !edgeOrdinals.ContainsKey(key));

            // Defer paths whose edges exceed the output budget.
            if (edges.Count + newPathEdgeCount > request.Limits.MaximumFlowEdges)
            {
                edgeReached = true;
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "The returned flow edge limit was reached before a selected path could be emitted."));
                deferredIncompletePaths.Add(new CodeExploreFlowPath(
                    candidate.From.Identity.Id,
                    candidate.To.Identity.Id,
                    [candidate.From.Identity.Id, candidate.To.Identity.Id],
                    [],
                    false,
                    ModelVisibleStructuredFact.Exact(
                        "The flow edge limit was reached before this path could be emitted.")));
                return false;
            }

            // Commit path membership only after policy, connector, node, and edge admission succeeds.
            foreach (var id in pathBridgeIds)
            {
                bridgeIds.Add(id);
            }

            // Retain the new nodes admitted for this path.
            foreach (var id in newPathNodeIds)
            {
                resultNodeIds.Add(id);
            }

            var pathEdgeOrdinals = new List<int>();

            // Project each selected call edge and its source evidence.
            for (var edgeIndex = 0; edgeIndex < candidate.Result.Edges.Count; edgeIndex++)
            {
                var evidence = candidate.Result.Edges[edgeIndex];
                AddOrUpdateFlowNode(nodeDrafts, evidence.Caller, namedIds, edgeIndex);
                AddOrUpdateFlowNode(nodeDrafts, evidence.Callee, namedIds, edgeIndex + 1);
                await AddFlowSourceCandidateAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    evidence.Caller,
                    candidateSymbolsAdded,
                    sourceCandidates,
                    "Compiler-proven flow declaration source.",
                    3,
                    cancellationToken);
                await AddFlowSourceCandidateAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    evidence.Callee,
                    candidateSymbolsAdded,
                    sourceCandidates,
                    "Compiler-proven flow declaration source.",
                    3,
                    cancellationToken);
                await AddFlowCallSiteSourceCandidateAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    evidence.Caller,
                    evidence.Site,
                    sourceCandidates,
                    cancellationToken);
                await AddUnresolvedCallBoundariesAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    evidence.Caller,
                    boundaryCallerIds,
                    boundaries,
                    omissions,
                    request.Limits.MaximumFlowEdges,
                    cancellationToken);
                pathEdgeOrdinals.Add(await AddCodeExploreFlowEdgeAsync(evidence, false));
            }

            // Add cycle evidence linked to the selected path.
            foreach (var cycleEdge in cycleEdges)
            {
                AddOrUpdateFlowNode(nodeDrafts, cycleEdge.Caller, namedIds, IndexOfSymbolId(pathNodeIds, CreateIdentity(cycleEdge.Caller).Id));
                AddOrUpdateFlowNode(nodeDrafts, cycleEdge.Callee, namedIds, IndexOfSymbolId(pathNodeIds, CreateIdentity(cycleEdge.Callee).Id));
                await AddFlowCallSiteSourceCandidateAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    cycleEdge.Caller,
                    cycleEdge.Site,
                    sourceCandidates,
                    cancellationToken);
                _ = await AddCodeExploreFlowEdgeAsync(cycleEdge, true);
            }

            var pathReason = candidate.Result.IsComplete
                ? "Selected deterministic compiler-proven call path."
                : candidate.Result.Reason;
            paths.Add(new CodeExploreFlowPath(
                candidate.From.Identity.Id,
                candidate.To.Identity.Id,
                pathNodeIds,
                pathEdgeOrdinals,
                candidate.Result.IsComplete,
                ModelVisibleStructuredFact.Exact(pathReason)));
            return true;
        }

        async Task<int> AddCodeExploreFlowEdgeAsync(CodeExploreCallEvidence evidence, bool closesCycle)
        {
            var edgeKey = CreateFlowEdgeKey(evidence);

            // Reuse the ordinal of an edge already in the result.
            if (edgeOrdinals.TryGetValue(edgeKey, out var existingOrdinal))
            {
                return existingOrdinal;
            }

            var callerIdentity = CreateIdentity(evidence.Caller);
            var calleeIdentity = CreateIdentity(evidence.Callee);
            var callSite = await CreateCodeExploreLocationAsync(
                snapshot,
                projection,
                sourceReader,
                evidence.Site,
                cancellationToken);
            var dispatchKind = ClassifyDispatch(evidence.Callee);
            var isAmbiguousDispatch = IsAmbiguousDispatch(evidence.Callee);
            var proofKind = isAmbiguousDispatch
                ? CodeExploreEdgeProofKind.CompilerKnownDispatchBoundary
                : CodeExploreEdgeProofKind.CompilerProvenCall;
            var proof = closesCycle
                ? "The compiler resolved this call relationship and it closes a cycle among returned flow nodes."
                : isAmbiguousDispatch
                    ? "The compiler resolved this call site, but runtime dispatch may choose among compiler-known implementations."
                    : "The compiler resolved this call relationship from loaded source and symbols.";
            var ordinal = edges.Count;
            edgeOrdinals.Add(edgeKey, ordinal);
            edges.Add(new CodeExploreFlowEdge(
                ordinal,
                callerIdentity.Id,
                calleeIdentity.Id,
                dispatchKind,
                callSite,
                isAmbiguousDispatch,
                closesCycle,
                proofKind,
                ModelVisibleStructuredFact.Exact(proof)));
            AddFlowBoundary(boundaries, evidence.Callee, dispatchKind, callSite);
            return ordinal;
        }
    }

    private static async Task<CodeExplorePathSearchResult> FindCodeExploreFlowPathAsync(
        AdvancedSemanticSnapshot snapshot,
        ISymbol source,
        ISymbol target,
        CodeExploreLimits limits,
        CodeExploreFlowTraversalBudget traversalBudget,
        Dictionary<string, CodeExplorePathSearchResult> pathSearchCache,
        CancellationToken cancellationToken)
    {
        var sourceIdentity = CreateIdentity(source);
        var targetIdentity = CreateIdentity(target);
        var cacheKey = $"{sourceIdentity.Id}|{targetIdentity.Id}";

        // Reuse a completed search for the same anchor pair.
        if (pathSearchCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        // Resolve identical anchors without searching call edges.
        if (string.Equals(sourceIdentity.Id, targetIdentity.Id, StringComparison.Ordinal))
        {
            var sameSymbol = new CodeExplorePathSearchResult([], [], true, false, false, false, "The anchors resolve to the same semantic symbol.");
            pathSearchCache[cacheKey] = sameSymbol;
            return sameSymbol;
        }

        var pending = new Queue<ISymbol>();
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        var symbols = new Dictionary<string, ISymbol>(StringComparer.Ordinal)
        {
            [sourceIdentity.Id] = source,
        };
        var depths = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [sourceIdentity.Id] = 0,
        };
        var predecessors = new Dictionary<string, CodeExploreCallEvidence>(StringComparer.Ordinal);
        CodeExplorePathSearchResult? dispatchFrontier = null;
        var cycleEdges = new List<CodeExploreCallEvidence>();
        var cycleEdgeKeys = new HashSet<string>(StringComparer.Ordinal);
        var searchedEdges = 0;
        var depthReached = false;
        var nodeReached = false;
        var edgeReached = false;
        pending.Enqueue(source);

        // Search queued symbols until the destination or a bound is reached.
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Dequeue();
            var currentId = CreateIdentity(current).Id;

            // Expand each symbol only once.
            if (!expanded.Add(currentId))
            {
                continue;
            }

            // Stop expansion when the shared node budget is full.
            if (!traversalBudget.TryAddNode(currentId, limits.MaximumFlowNodes))
            {
                nodeReached = true;
                break;
            }

            var depth = depths[currentId];

            // Do not expand calls beyond the requested depth.
            if (depth >= limits.MaximumFlowDepth)
            {
                depthReached = true;
                continue;
            }

            var outgoing = await FindOutgoingAsync(current, snapshot.Solution, cancellationToken);

            // Search outgoing calls in stable destination and dispatch order.
            foreach (var evidence in outgoing
                .Select(item => new CodeExploreCallEvidence(item.Caller, item.Callee, item.Site))
                .OrderBy(item => string.Equals(CreateIdentity(item.Callee).Id, targetIdentity.Id, StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(item => DispatchSortRank(ClassifyDispatch(item.Callee)))
                .ThenBy(item => CreateIdentity(item.Callee).Id, StringComparer.Ordinal)
                .ThenBy(item => item.Site?.SourceTree?.FilePath ?? string.Empty, PathComparer)
                .ThenBy(item => item.Site?.SourceSpan.Start ?? -1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var edgeKey = CreateFlowEdgeKey(evidence);

                // Stop searching when edge capacity is exhausted.
                if (searchedEdges >= limits.MaximumFlowEdges
                    || !traversalBudget.TryAddEdge(edgeKey, limits.MaximumFlowEdges))
                {
                    edgeReached = true;
                    break;
                }

                searchedEdges++;
                var calleeIdentity = CreateIdentity(evidence.Callee);

                // Admit new callees within the shared node budget.
                if (!symbols.ContainsKey(calleeIdentity.Id))
                {
                    // Stop discovery before the node budget is exceeded.
                    if (symbols.Count >= limits.MaximumFlowNodes
                        || !traversalBudget.TryAddNode(calleeIdentity.Id, limits.MaximumFlowNodes))
                    {
                        nodeReached = true;
                        break;
                    }

                    symbols.Add(calleeIdentity.Id, evidence.Callee);
                }

                // Avoid searching a symbol that already has a known depth.
                if (depths.ContainsKey(calleeIdentity.Id))
                {
                    // Record edges that close a cycle in the search path.
                    if (IsCycleEdge(currentId, calleeIdentity.Id, sourceIdentity.Id, predecessors))
                    {
                        var cycleKey = CreateFlowEdgeKey(evidence);

                        // Retain each cycle edge once.
                        if (cycleEdgeKeys.Add(cycleKey))
                        {
                            cycleEdges.Add(evidence);
                        }
                    }

                    continue;
                }

                depths.Add(calleeIdentity.Id, depth + 1);
                predecessors.Add(calleeIdentity.Id, evidence);

                // Finish the search when the destination anchor is reached.
                if (string.Equals(calleeIdentity.Id, targetIdentity.Id, StringComparison.Ordinal))
                {
                    // Retain the proven path, then inspect remaining target edges for cycles within that path.
                    var pathEdges = ReconstructCodeExplorePath(sourceIdentity.Id, targetIdentity.Id, predecessors);
                    var pathNodeIds = CreateFlowPathNodeIds(pathEdges).ToHashSet(StringComparer.Ordinal);

                    // Inspect destination cycles only while edge capacity remains.
                    if (searchedEdges < limits.MaximumFlowEdges && traversalBudget.HasEdgeCapacity(limits.MaximumFlowEdges))
                    {
                        var targetOutgoing = await FindOutgoingAsync(evidence.Callee, snapshot.Solution, cancellationToken);

                        // Inspect destination calls in stable dispatch and source order.
                        foreach (var targetEvidence in targetOutgoing
                            .Select(item => new CodeExploreCallEvidence(item.Caller, item.Callee, item.Site))
                            .OrderBy(item => DispatchSortRank(ClassifyDispatch(item.Callee)))
                            .ThenBy(item => CreateIdentity(item.Callee).Id, StringComparer.Ordinal)
                            .ThenBy(item => item.Site?.SourceTree?.FilePath ?? string.Empty, PathComparer)
                            .ThenBy(item => item.Site?.SourceSpan.Start ?? -1))
                        {
                            var targetEdgeKey = CreateFlowEdgeKey(targetEvidence);

                            // Stop destination edge inspection at the shared edge limit.
                            if (searchedEdges >= limits.MaximumFlowEdges
                                || !traversalBudget.TryAddEdge(targetEdgeKey, limits.MaximumFlowEdges))
                            {
                                break;
                            }

                            searchedEdges++;
                            var targetCalleeId = CreateIdentity(targetEvidence.Callee).Id;

                            // Keep only outgoing edges that close a cycle on this path.
                            if (!pathNodeIds.Contains(targetCalleeId)
                                || !IsCycleEdge(calleeIdentity.Id, targetCalleeId, sourceIdentity.Id, predecessors))
                            {
                                continue;
                            }

                            var cycleKey = CreateFlowEdgeKey(targetEvidence);

                            // Retain each destination cycle edge only once.
                            if (cycleEdgeKeys.Add(cycleKey))
                            {
                                cycleEdges.Add(targetEvidence);
                            }
                        }
                    }

                    var found = new CodeExplorePathSearchResult(
                        pathEdges,
                        cycleEdges,
                        true,
                        depthReached,
                        nodeReached,
                        edgeReached,
                        "Compiler-proven path found.");
                    pathSearchCache[cacheKey] = found;
                    return found;
                }

                // Keep compiler-known implementation routes as dispatch frontiers.
                if (IsAmbiguousDispatch(evidence.Callee)
                    && await IsDispatchImplementationTargetAsync(evidence.Callee, target, snapshot.Solution, cancellationToken))
                {
                    var frontierPath = ReconstructCodeExplorePath(sourceIdentity.Id, calleeIdentity.Id, predecessors);

                    // Retain the shortest dispatch frontier found so far.
                    if (dispatchFrontier is null || frontierPath.Count < dispatchFrontier.Edges.Count)
                    {
                        dispatchFrontier = new CodeExplorePathSearchResult(
                            frontierPath,
                            cycleEdges,
                            false,
                            depthReached,
                            nodeReached,
                            edgeReached,
                            "The static path reaches a compiler-known dispatch boundary; the requested target is a possible implementation branch, not a proven runtime continuation.");
                    }
                }

                pending.Enqueue(evidence.Callee);
            }

            // End the search when node or edge capacity is exhausted.
            if (nodeReached || edgeReached)
            {
                break;
            }
        }

        // Return the best dispatch frontier with the final traversal bounds.
        if (dispatchFrontier is not null)
        {
            dispatchFrontier = dispatchFrontier with
            {
                DepthLimitReached = depthReached,
                NodeLimitReached = nodeReached,
                EdgeLimitReached = edgeReached,
            };
            pathSearchCache[cacheKey] = dispatchFrontier;
            return dispatchFrontier;
        }

        var reason = nodeReached || edgeReached || depthReached
            ? "No compiler-proven path was found before traversal limits were reached."
            : "No compiler-proven directed call path was found between the anchors in the loaded semantic snapshot.";
        var noPath = new CodeExplorePathSearchResult([], cycleEdges, false, depthReached, nodeReached, edgeReached, reason);
        pathSearchCache[cacheKey] = noPath;
        return noPath;
    }

    private static IReadOnlyList<CodeExploreCallEvidence> ReconstructCodeExplorePath(
        string sourceId,
        string targetId,
        IReadOnlyDictionary<string, CodeExploreCallEvidence> predecessors)
    {
        var edges = new List<CodeExploreCallEvidence>();
        var current = targetId;

        // Reconstruct call edges from the destination back to the source.
        while (!string.Equals(current, sourceId, StringComparison.Ordinal))
        {
            // Reject an incomplete predecessor chain.
            if (!predecessors.TryGetValue(current, out var evidence))
            {
                return [];
            }

            edges.Add(evidence);
            current = CreateIdentity(evidence.Caller).Id;
        }

        edges.Reverse();
        return edges;
    }

    private static bool IsCycleEdge(
        string callerId,
        string calleeId,
        string sourceId,
        IReadOnlyDictionary<string, CodeExploreCallEvidence> predecessors)
    {
        // Treat a self-call as a cycle.
        if (string.Equals(callerId, calleeId, StringComparison.Ordinal))
        {
            return true;
        }

        var current = callerId;

        // Follow caller predecessors toward the source anchor.
        while (!string.Equals(current, sourceId, StringComparison.Ordinal))
        {
            // Stop cycle detection when the predecessor chain is incomplete.
            if (!predecessors.TryGetValue(current, out var evidence))
            {
                return false;
            }

            current = CreateIdentity(evidence.Caller).Id;

            // Identify an edge back to an ancestor on the current path.
            if (string.Equals(current, calleeId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return string.Equals(sourceId, calleeId, StringComparison.Ordinal);
    }

    private static async Task<bool> IsDispatchImplementationTargetAsync(
        ISymbol dispatchRoot,
        ISymbol target,
        Solution solution,
        CancellationToken cancellationToken)
    {
        var targetId = CreateIdentity(target).Id;
        var implementations = await FindDispatchImplementationSymbolsAsync(dispatchRoot, solution, cancellationToken);
        return implementations.Any(implementation =>
            string.Equals(CreateIdentity(implementation).Id, targetId, StringComparison.Ordinal));
    }

    private static CodeExplorePairPathCandidate SelectCodeExplorePairPathCandidate(
        CodeExploreFlowAnchor first,
        CodeExploreFlowAnchor second,
        CodeExplorePathSearchResult forward,
        CodeExplorePathSearchResult reverse)
    {
        var forwardCandidate = new CodeExplorePairPathCandidate(first, second, forward);
        var reverseCandidate = new CodeExplorePairPathCandidate(second, first, reverse);
        return CompareCodeExplorePathCandidates(forwardCandidate, reverseCandidate) <= 0
            ? forwardCandidate
            : reverseCandidate;
    }

    private static int CompareCodeExplorePathCandidates(
        CodeExplorePairPathCandidate left,
        CodeExplorePairPathCandidate right)
    {
        var completeCompare = right.Result.IsComplete.CompareTo(left.Result.IsComplete);

        // Rank complete paths before incomplete paths.
        if (completeCompare != 0)
        {
            return completeCompare;
        }

        var evidenceCompare = (right.Result.Edges.Count > 0).CompareTo(left.Result.Edges.Count > 0);

        // Prefer candidates with call-edge evidence over empty results.
        if (evidenceCompare != 0)
        {
            return evidenceCompare;
        }

        var lengthCompare = left.Result.Edges.Count.CompareTo(right.Result.Edges.Count);

        // Prefer shorter paths when completeness and evidence are equal.
        if (lengthCompare != 0)
        {
            return lengthCompare;
        }

        var dispatchCompare = left.Result.Edges.Sum(edge => DispatchSortRank(ClassifyDispatch(edge.Callee)))
            .CompareTo(right.Result.Edges.Sum(edge => DispatchSortRank(ClassifyDispatch(edge.Callee))));

        // Prefer paths with lower dispatch ambiguity before identity ordering.
        if (dispatchCompare != 0)
        {
            return dispatchCompare;
        }

        var fromCompare = string.Compare(left.From.Identity.Id, right.From.Identity.Id, StringComparison.Ordinal);
        return fromCompare != 0
            ? fromCompare
            : string.Compare(left.To.Identity.Id, right.To.Identity.Id, StringComparison.Ordinal);
    }

    private static CodeExploreFlowPath CreateIncompleteCodeExploreFlowPath(CodeExplorePairPathCandidate candidate)
    {
        return new CodeExploreFlowPath(
            candidate.From.Identity.Id,
            candidate.To.Identity.Id,
            [candidate.From.Identity.Id, candidate.To.Identity.Id],
            [],
            false,
            candidate.Result.Reason);
    }

    private static int DispatchSortRank(CallDispatchKind kind)
    {
        // Rank statically known calls before runtime-dependent dispatch.
        return kind switch
        {
            CallDispatchKind.Direct => 0,
            CallDispatchKind.Static => 1,
            CallDispatchKind.Constructor => 2,
            CallDispatchKind.Extension => 3,
            CallDispatchKind.LocalFunction => 4,
            CallDispatchKind.Interface => 5,
            CallDispatchKind.Virtual => 6,
            CallDispatchKind.Delegate => 7,
            _ => 8,
        };
    }

    private static IReadOnlyList<string> CreateFlowPathNodeIds(IReadOnlyList<CodeExploreCallEvidence> edges)
    {
        // Return no path nodes when no call edges exist.
        if (edges.Count == 0)
        {
            return [];
        }

        var nodes = new List<string> { CreateIdentity(edges[0].Caller).Id };
        nodes.AddRange(edges.Select(edge => CreateIdentity(edge.Callee).Id));
        return nodes;
    }

    private static int IndexOfSymbolId(IReadOnlyList<string> symbolIds, string symbolId)
    {
        // Locate the symbol within the ordered path identities.
        for (var index = 0; index < symbolIds.Count; index++)
        {
            // Return the position of the matching semantic identity.
            if (string.Equals(symbolIds[index], symbolId, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return 0;
    }

    private static void AddOrUpdateFlowNode(
        Dictionary<string, CodeExploreFlowNodeDraft> nodes,
        ISymbol symbol,
        IReadOnlySet<string> namedIds,
        int depth)
    {
        var identity = CreateIdentity(symbol);
        var role = namedIds.Contains(identity.Id)
            ? CodeExploreFlowNodeRole.NamedAnchor
            : CodeExploreFlowNodeRole.Connector;

        // Merge existing nodes while preserving named anchors and minimum depth.
        if (nodes.TryGetValue(identity.Id, out var existing))
        {
            var effectiveRole = existing.Role == CodeExploreFlowNodeRole.NamedAnchor || role == CodeExploreFlowNodeRole.NamedAnchor
                ? CodeExploreFlowNodeRole.NamedAnchor
                : existing.Role;
            nodes[identity.Id] = existing with
            {
                Role = effectiveRole,
                Depth = Math.Min(existing.Depth, depth),
            };
            return;
        }

        nodes.Add(identity.Id, new CodeExploreFlowNodeDraft(symbol, role, depth));
    }

    private static async Task AddFlowSourceCandidateAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        ISymbol symbol,
        HashSet<string> candidateSymbolsAdded,
        List<CodeExploreSectionCandidate> sourceCandidates,
        string selectionReason,
        int priority,
        CancellationToken cancellationToken)
    {
        var identity = CreateIdentity(symbol);

        // Add source candidates for each symbol only once.
        if (!candidateSymbolsAdded.Add(identity.Id))
        {
            return;
        }

        var anchor = new CodeExploreAnchor(
            CodeExploreAnchorKind.SymbolId,
            identity.Id,
            null,
            null,
            false,
            CodeExplorePathSelectionMode.Auto,
            null,
            null,
            null);
        await AddSymbolSourceCandidatesAsync(
            snapshot,
            projection,
            sourceReader,
            symbol,
            anchor,
            selectionReason,
            CodeExploreSourceImportance.FlowSpine,
            priority,
            sourceCandidates,
            cancellationToken);
    }

    private static async Task AddFlowCallSiteSourceCandidateAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        ISymbol caller,
        Location? callSite,
        List<CodeExploreSectionCandidate> sourceCandidates,
        CancellationToken cancellationToken)
    {
        // Skip call sites without a source tree.
        if (callSite?.SourceTree is null)
        {
            return;
        }

        var filePath = callSite.SourceTree.FilePath;

        // Admit only absolute call-site paths allowed by the source policy.
        if (string.IsNullOrWhiteSpace(filePath)
            || !Path.IsPathRooted(filePath)
            || !sourceReader.IsPathAllowed(filePath))
        {
            return;
        }

        var document = snapshot.Solution.GetDocument(callSite.SourceTree);

        // Skip call sites whose document is not loaded.
        if (document is null)
        {
            return;
        }

        var text = await document.GetTextAsync(cancellationToken);
        var safeStart = Math.Min(callSite.SourceSpan.Start, text.Length);
        var safeEnd = Math.Min(callSite.SourceSpan.End, text.Length);
        var startLine = text.Lines.GetLineFromPosition(safeStart);
        var endLine = text.Lines.GetLineFromPosition(Math.Max(safeEnd - 1, safeStart));
        var span = TextSpan.FromBounds(startLine.Start, endLine.EndIncludingLineBreak);
        var identity = CreateIdentity(caller);
        var location = ToCodeExploreLocation(
            CreateDocumentLocation(document, callSite.SourceTree, span, projection),
            snapshot.RepositoryPath);
        sourceCandidates.Add(new CodeExploreSectionCandidate(
            document,
            document.FilePath ?? filePath,
            span,
            identity,
            location,
            CodeExploreAnchorKind.SymbolId,
            identity.Id,
            "Compiler-proven flow call-site source.",
            1,
            startLine.LineNumber + 1,
            endLine.LineNumber + 1,
            false,
            CodeExplorePathSelectionMode.ExactLineRange,
            null,
            null,
            null,
            null,
            CodeExploreSourceImportance.FlowSpine,
            true));
    }

    private static async Task<bool> IsPolicyAllowedFlowSymbolAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        ISymbol symbol,
        CancellationToken cancellationToken)
    {
        // Accept external symbols that do not require source evidence.
        if (!HasSourceEvidence(symbol))
        {
            return true;
        }

        var location = await FirstCodeExploreLocationAsync(
            snapshot,
            projection,
            sourceReader,
            symbol,
            cancellationToken);
        return location is not null;
    }

    private static bool HasSourceEvidence(ISymbol symbol)
    {
        return symbol.DeclaringSyntaxReferences.Length > 0
            || symbol.Locations.Any(location => location.IsInSource);
    }

    private static string CreateFlowEdgeKey(CodeExploreCallEvidence evidence)
    {
        var callerId = CreateIdentity(evidence.Caller).Id;
        var calleeId = CreateIdentity(evidence.Callee).Id;
        var path = evidence.Site?.SourceTree?.FilePath ?? string.Empty;
        var span = evidence.Site?.SourceSpan ?? default;
        return $"{callerId}|{calleeId}|{path}|{span.Start}|{span.End}";
    }

    private static void AddFlowBoundary(
        List<CodeExploreFlowBoundary> boundaries,
        ISymbol callee,
        CallDispatchKind dispatchKind,
        CodeExploreLocation? callSite)
    {
        // Classify dispatch forms that prevent a proven static continuation.
        var kind = dispatchKind switch
        {
            CallDispatchKind.Interface or CallDispatchKind.Virtual => CodeExploreFlowBoundaryKind.RuntimeDispatch,
            CallDispatchKind.Delegate => CodeExploreFlowBoundaryKind.Delegate,
            CallDispatchKind.Unknown => CodeExploreFlowBoundaryKind.Unknown,
            _ => (CodeExploreFlowBoundaryKind?)null,
        };

        // Ignore calls that do not establish a flow boundary.
        if (kind is null)
        {
            return;
        }

        var identity = CreateIdentity(callee);

        // Avoid duplicate boundaries for the same symbol and call site.
        if (boundaries.Any(boundary => boundary.Kind == kind.Value
            && string.Equals(boundary.SymbolId, identity.Id, StringComparison.Ordinal)
            && Equals(boundary.CallSite, callSite)))
        {
            return;
        }

        // Explain the static-analysis limit associated with this boundary.
        var reason = kind.Value switch
        {
            CodeExploreFlowBoundaryKind.RuntimeDispatch => "Runtime dispatch may choose implementations not proven by this selected path; compiler-known branches are returned separately when available.",
            CodeExploreFlowBoundaryKind.Delegate => "Delegate invocation targets are runtime values and are not invented by code_explore.",
            _ => "The compiler could not classify a safe static continuation for this call site.",
        };
        boundaries.Add(new CodeExploreFlowBoundary(
            kind.Value,
            identity.Id,
            callSite,
            reason,
            [identity.Id]));
    }

    private static async Task AddUnresolvedCallBoundariesAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        ISymbol caller,
        HashSet<string> visitedCallerIds,
        List<CodeExploreFlowBoundary> boundaries,
        List<string> omissions,
        int maximumBoundaries,
        CancellationToken cancellationToken)
    {
        var callerIdentity = CreateIdentity(caller);

        // Inspect unresolved calls for each caller only once.
        if (!visitedCallerIds.Add(callerIdentity.Id))
        {
            return;
        }

        // Inspect caller declarations in stable source order.
        foreach (var reference in caller.DeclaringSyntaxReferences
            .OrderBy(reference => reference.SyntaxTree.FilePath, PathComparer)
            .ThenBy(reference => reference.Span.Start))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var syntaxPath = reference.SyntaxTree.FilePath;

            // Read only absolute source paths allowed by the invocation policy.
            if (string.IsNullOrWhiteSpace(syntaxPath)
                || !Path.IsPathRooted(syntaxPath)
                || !sourceReader.IsPathAllowed(syntaxPath))
            {
                continue;
            }

            var declaration = await reference.GetSyntaxAsync(cancellationToken);
            var document = snapshot.Solution.GetDocument(declaration.SyntaxTree);

            // Skip declarations without a loaded source document.
            if (document is null)
            {
                continue;
            }

            var model = await document.GetSemanticModelAsync(cancellationToken)
                ?? throw new InvalidOperationException("The semantic model became unavailable.");
            var expressions = declaration.DescendantNodes()
                .OfType<ExpressionSyntax>()
                .Where(node => node is InvocationExpressionSyntax or ObjectCreationExpressionSyntax)
                .Where(node => BelongsToDeclaration(node, declaration));

            // Inspect unresolved invocation and construction expressions.
            foreach (var expression in expressions)
            {
                var info = model.GetSymbolInfo(expression, cancellationToken);

                // Leave resolved calls to the normal call graph path.
                if (info.Symbol is not null)
                {
                    continue;
                }

                var callSite = await CreateCodeExploreLocationAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    expression.GetLocation(),
                    cancellationToken);

                // Skip unresolved calls without an allowed source location.
                if (callSite is null)
                {
                    continue;
                }

                // Stop unresolved boundary output at the requested limit.
                if (boundaries.Count >= maximumBoundaries)
                {
                    omissions.Add(ModelVisibleStructuredFact.Exact(
                        "The flow boundary limit was reached; additional unresolved call-site boundaries were omitted."));
                    return;
                }

                var reason = info.CandidateSymbols.Length > 0
                    ? "The compiler reported candidate call targets at this call site; code_explore did not invent a compiler-proven edge."
                    : "The compiler did not resolve a static call target at this call site; code_explore stopped at an explicit boundary.";
                AddUnknownFlowBoundary(boundaries, callerIdentity.Id, callSite, reason);
            }
        }
    }

    private static void AddUnknownFlowBoundary(
        List<CodeExploreFlowBoundary> boundaries,
        string symbolId,
        CodeExploreLocation callSite,
        string reason)
    {
        // Keep each unknown call boundary only once.
        if (boundaries.Any(boundary => boundary.Kind == CodeExploreFlowBoundaryKind.Unknown
            && string.Equals(boundary.SymbolId, symbolId, StringComparison.Ordinal)
            && Equals(boundary.CallSite, callSite)))
        {
            return;
        }

        boundaries.Add(new CodeExploreFlowBoundary(
            CodeExploreFlowBoundaryKind.Unknown,
            symbolId,
            callSite,
            reason,
            [symbolId]));
    }

    private static async Task<bool> AddDispatchBranchesAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRequest request,
        IReadOnlyList<CodeExploreFlowEdge> edges,
        Dictionary<string, CodeExploreFlowNodeDraft> nodeDrafts,
        HashSet<string> candidateSymbolsAdded,
        List<CodeExploreSectionCandidate> sourceCandidates,
        List<CodeExploreDispatchBranch> dispatchBranches,
        List<string> omissions,
        CancellationToken cancellationToken)
    {
        var limitReached = false;
        var returnedTargets = 0;
        var branchRoots = edges
            .Where(edge => edge.DispatchKind is CallDispatchKind.Interface or CallDispatchKind.Virtual)
            .Select(edge => edge.CalleeSymbolId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Expand dispatch alternatives for each selected branch root.
        foreach (var rootId in branchRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Stop dispatch expansion when branch or target capacity is full.
            if (dispatchBranches.Count >= request.Limits.MaximumDispatchBranches
                || returnedTargets >= request.Limits.MaximumDispatchBranches)
            {
                omissions.Add(ModelVisibleStructuredFact.Exact(
                    "The dispatch-branch limit was reached."));
                return true;
            }

            var rootSymbol = nodeDrafts.TryGetValue(rootId, out var draft)
                ? draft.Symbol
                : await ResolveSymbolAsync(snapshot.Solution, rootId, cancellationToken);
            var implementations = await FindDispatchImplementationSymbolsAsync(
                rootSymbol,
                snapshot.Solution,
                cancellationToken);
            var targets = new List<CodeExploreDispatchTarget>();

            // Project each compiler-known dispatch implementation.
            foreach (var implementation in implementations)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Stop target output at the dispatch branch limit.
                if (returnedTargets >= request.Limits.MaximumDispatchBranches)
                {
                    limitReached = true;
                    break;
                }

                var identity = CreateIdentity(implementation);
                var location = await FirstCodeExploreLocationAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    implementation,
                    cancellationToken);

                // Omit implementations whose required source is unavailable.
                if (location is null && HasSourceEvidence(implementation))
                {
                    limitReached = true;
                    continue;
                }

                // Stop adding new dispatch nodes when node capacity is full.
                if (!nodeDrafts.ContainsKey(identity.Id) && nodeDrafts.Count >= request.Limits.MaximumFlowNodes)
                {
                    limitReached = true;
                    break;
                }

                targets.Add(new CodeExploreDispatchTarget(identity, location, null));
                returnedTargets++;

                // Update existing nodes without replacing named anchor roles.
                if (nodeDrafts.TryGetValue(identity.Id, out var existingDraft))
                {
                    nodeDrafts[identity.Id] = existingDraft with
                    {
                        Role = existingDraft.Role == CodeExploreFlowNodeRole.NamedAnchor
                            ? CodeExploreFlowNodeRole.NamedAnchor
                            : CodeExploreFlowNodeRole.DispatchBranch,
                        Depth = Math.Min(existingDraft.Depth, 1),
                    };
                }

                // Add newly discovered dispatch targets to the node drafts.
                else
                {
                    nodeDrafts.Add(identity.Id, new CodeExploreFlowNodeDraft(
                        implementation,
                        CodeExploreFlowNodeRole.DispatchBranch,
                        1));
                }

                await AddFlowSourceCandidateAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    implementation,
                    candidateSymbolsAdded,
                    sourceCandidates,
                    "Compiler-known dispatch branch source.",
                    4,
                    cancellationToken);
            }

            var rootEdge = edges.First(edge => string.Equals(edge.CalleeSymbolId, rootId, StringComparison.Ordinal));
            var branchOmission = implementations.Count > targets.Count
                ? $"{implementations.Count - targets.Count} compiler-known implementation or override branches were omitted by branch limits or path policy."
                : null;

            // Mark incomplete branch evidence in the traversal result.
            if (branchOmission is not null)
            {
                limitReached = true;
            }

            dispatchBranches.Add(new CodeExploreDispatchBranch(
                CreateIdentity(rootSymbol),
                rootEdge.CallSite,
                targets,
                targets.Count,
                implementations.Count,
                branchOmission is null ? [] : [ModelVisibleStructuredFact.Exact(branchOmission)]));
        }

        // Disclose dispatch targets omitted by any branch bound.
        if (limitReached)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "One or more compiler-known dispatch branches were omitted by branch, node, or path-policy limits."));
        }

        return limitReached;
    }

    private static async Task<IReadOnlyList<ISymbol>> FindDispatchImplementationSymbolsAsync(
        ISymbol rootSymbol,
        Solution solution,
        CancellationToken cancellationToken)
    {
        var implementations = new List<ISymbol>();
        var directImplementations = await SymbolFinder.FindImplementationsAsync(
            rootSymbol,
            solution,
            cancellationToken: cancellationToken);
        implementations.AddRange(directImplementations);

        // Include method-specific interface mappings and overrides.
        if (rootSymbol is IMethodSymbol method)
        {
            // Expand interface methods through their implementing types.
            if (method.ContainingType?.TypeKind == TypeKind.Interface)
            {
                var typeImplementations = await SymbolFinder.FindImplementationsAsync(
                    method.ContainingType,
                    solution,
                    cancellationToken: cancellationToken);

                // Resolve the interface member on each implementing type.
                foreach (var type in typeImplementations.OfType<INamedTypeSymbol>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var mapped = type.FindImplementationForInterfaceMember(method);

                    // Prefer the compiler's explicit interface member mapping.
                    if (mapped is not null)
                    {
                        implementations.Add(mapped);
                        continue;
                    }

                    implementations.AddRange(type.GetMembers(method.Name)
                        .OfType<IMethodSymbol>()
                        .Where(candidate => MethodSignaturesMatch(method, candidate)));
                }
            }

            // Expand overrides from both the requested method and its discovered implementations.
            var overrideRoots = implementations
                .OfType<IMethodSymbol>()
                .Append(method)
                .Where(candidate => candidate.IsVirtual || candidate.IsAbstract || candidate.IsOverride)
                .Distinct(SymbolEqualityComparer.Default)
                .OfType<IMethodSymbol>()
                .ToArray();

            // Include overrides of each candidate method root.
            foreach (var overrideRoot in overrideRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var overrides = await SymbolFinder.FindOverridesAsync(
                    overrideRoot,
                    solution,
                    cancellationToken: cancellationToken);
                implementations.AddRange(overrides);
            }
        }

        return implementations
            .Select(symbol => symbol.OriginalDefinition)
            .Distinct(SymbolEqualityComparer.Default)
            .OrderBy(symbol => CreateIdentity(symbol).Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool MethodSignaturesMatch(IMethodSymbol expected, IMethodSymbol candidate)
    {
        return string.Equals(expected.Name, candidate.Name, StringComparison.Ordinal)
            && expected.TypeParameters.Length == candidate.TypeParameters.Length
            && expected.Parameters.Length == candidate.Parameters.Length
            && expected.Parameters.Zip(candidate.Parameters).All(pair =>
                pair.First.RefKind == pair.Second.RefKind
                && string.Equals(
                    pair.First.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    pair.Second.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    StringComparison.Ordinal));
    }

    private async Task<CodeExploreBlastRadius> BuildCodeExploreBlastRadiusAsync(
        AdvancedSemanticSnapshot snapshot,
        Solution evaluatedSolution,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRequest request,
        IReadOnlyList<CodeExploreFlowAnchor> anchors,
        List<CodeExploreSectionCandidate> sourceCandidates,
        CancellationToken cancellationToken)
    {
        var items = new List<CodeExploreBlastRadiusItem>();
        var omissions = new List<string>();
        var continuations = new List<CodeExploreContinuationTarget>();
        var candidateSymbolsAdded = new HashSet<string>(
            sourceCandidates
                .Select(candidate => candidate.Identity?.Id)
                .Where(id => id is not null)
                .Select(id => id ?? string.Empty),
            StringComparer.Ordinal);
        var countedProjectIds = new HashSet<ProjectId>();
        var countedTestProjectIds = new HashSet<ProjectId>();
        var returnedProjectIds = new HashSet<ProjectId>();
        var returnedTestProjectIds = new HashSet<ProjectId>();
        var uniqueCallers = new HashSet<string>(StringComparer.Ordinal);
        var uniqueImplementations = new HashSet<string>(StringComparer.Ordinal);
        var totalCallers = 0;
        var totalImplementations = 0;
        var totalProjects = 0;
        var totalTests = 0;

        // Collect impact evidence for anchors in stable identity order.
        foreach (var anchor in anchors.OrderBy(anchor => anchor.Identity.Id, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var callers = (await SymbolFinder.FindCallersAsync(
                    anchor.Symbol,
                    snapshot.Solution,
                    cancellationToken))
                .Select(caller => caller.CallingSymbol)
                .Distinct(SymbolEqualityComparer.Default)
                .OrderBy(symbol => CreateIdentity(symbol).Id, StringComparer.Ordinal)
                .ToArray();

            // Count discovered identities before applying delivery caps to the per-anchor relationships.
            uniqueCallers.UnionWith(callers.Select(symbol => CreateIdentity(symbol).Id));
            totalCallers += callers.Length;

            // Add direct caller impacts for this anchor.
            foreach (var caller in callers)
            {
                // Keep a continuation when caller impact output is full.
                if (!await TryAddBlastSymbolItemAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    request,
                    anchor.Identity.Id,
                    caller,
                    ImpactKind.Caller,
                    "Caller directly invokes a primary code_explore anchor.",
                    items,
                    omissions,
                    candidateSymbolsAdded,
                    sourceCandidates,
                    cancellationToken))
                {
                    AddBlastContinuation(continuations, snapshot, anchor.Identity.Id);
                    break;
                }
            }

            var implementations = (await SymbolFinder.FindImplementationsAsync(
                    anchor.Symbol,
                    snapshot.Solution,
                    cancellationToken: cancellationToken))
                .Distinct(SymbolEqualityComparer.Default)
                .OrderBy(symbol => CreateIdentity(symbol).Id, StringComparer.Ordinal)
                .ToArray();
            uniqueImplementations.UnionWith(implementations.Select(symbol => CreateIdentity(symbol).Id));
            totalImplementations += implementations.Length;

            // Add compiler-known implementation impacts for this anchor.
            foreach (var implementation in implementations)
            {
                // Keep a continuation when implementation impact output is full.
                if (!await TryAddBlastSymbolItemAsync(
                    snapshot,
                    projection,
                    sourceReader,
                    request,
                    anchor.Identity.Id,
                    implementation,
                    ImpactKind.Implementation,
                    "Symbol implements or overrides a primary code_explore anchor.",
                    items,
                    omissions,
                    candidateSymbolsAdded,
                    sourceCandidates,
                    cancellationToken))
                {
                    AddBlastContinuation(continuations, snapshot, anchor.Identity.Id);
                    break;
                }
            }

            // Count dependent projects once across anchors, separately from bounded symbol delivery.
            var projects = FindDependentProjects(
                snapshot,
                evaluatedSolution,
                anchor.Symbol,
                request.Limits.MaximumFlowDepth,
                cancellationToken);

            // Count and project dependencies reached from this anchor.
            foreach (var project in projects)
            {
                var kind = IsTestProject(project) ? ImpactKind.Test : ImpactKind.Project;

                // Keep test project counts separate from other projects.
                if (kind == ImpactKind.Test)
                {
                    // Count each dependent test project only once.
                    if (!countedTestProjectIds.Add(project.Id))
                    {
                        continue;
                    }

                    totalTests++;
                }

                // Count non-test project dependencies separately.
                else
                {
                    // Count each ordinary dependent project only once.
                    if (!countedProjectIds.Add(project.Id))
                    {
                        continue;
                    }

                    totalProjects++;
                }

                var returnedIds = kind == ImpactKind.Test ? returnedTestProjectIds : returnedProjectIds;

                // Emit each impacted project only once across anchors.
                if (!returnedIds.Add(project.Id))
                {
                    continue;
                }

                // Keep a continuation when project impact output is full.
                if (items.Count >= request.Limits.MaximumBlastRadiusItems)
                {
                    AddBlastContinuation(continuations, snapshot, anchor.Identity.Id);
                    continue;
                }

                var reason = kind == ImpactKind.Test
                    ? "Test project directly or transitively depends on a project containing primary anchor evidence."
                    : "Project directly or transitively depends on a project containing primary anchor evidence.";
                items.Add(new CodeExploreBlastRadiusItem(
                    anchor.Identity.Id,
                    kind,
                    null,
                    null,
                    project.Name,
                    reason));
            }
        }

        // Disclose counted impacts omitted by the output limit.
        if (items.Count >= request.Limits.MaximumBlastRadiusItems
            && (totalCallers + totalImplementations + totalProjects + totalTests) > items.Count)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The compact blast-radius item limit was reached."));
        }

        omissions.Add(ModelVisibleStructuredFact.Exact(
            "Blast-radius evidence is compiler/project metadata only and is not exhaustive validation scope."));
        return new CodeExploreBlastRadius(
            items,
            items.Count(item => item.Kind == ImpactKind.Caller),
            totalCallers,
            items.Count(item => item.Kind == ImpactKind.Implementation),
            totalImplementations,
            items.Count(item => item.Kind == ImpactKind.Project),
            totalProjects,
            items.Count(item => item.Kind == ImpactKind.Test),
            totalTests,
            omissions.Distinct(StringComparer.Ordinal).ToArray(),
            continuations.DistinctBy(target => $"{target.Kind}:{target.Anchor}:{target.WorkspaceGeneration}:{target.Reason}").ToArray())
        {
            UniqueCallers = uniqueCallers.Count,
            UniqueImplementations = uniqueImplementations.Count,
        };
    }

    private static async Task<bool> TryAddBlastSymbolItemAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRequest request,
        string anchorSymbolId,
        ISymbol symbol,
        ImpactKind kind,
        string reason,
        List<CodeExploreBlastRadiusItem> items,
        List<string> omissions,
        HashSet<string> candidateSymbolsAdded,
        List<CodeExploreSectionCandidate> sourceCandidates,
        CancellationToken cancellationToken)
    {
        // Do not add impact items beyond the result limit.
        if (items.Count >= request.Limits.MaximumBlastRadiusItems)
        {
            return false;
        }

        var identity = CreateIdentity(symbol);
        var location = await FirstCodeExploreLocationAsync(
            snapshot,
            projection,
            sourceReader,
            symbol,
            cancellationToken);

        // Disclose source symbols omitted by the path policy.
        if (location is null && HasSourceEvidence(symbol))
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "Blast-radius symbols outside the invocation path policy were omitted."));
            return true;
        }

        items.Add(new CodeExploreBlastRadiusItem(
            anchorSymbolId,
            kind,
            identity,
            location,
            location?.ProjectName,
            reason));
        await AddFlowSourceCandidateAsync(
            snapshot,
            projection,
            sourceReader,
            symbol,
            candidateSymbolsAdded,
            sourceCandidates,
            "Compact blast-radius declaration source.",
            5,
            cancellationToken);
        return true;
    }

    private static IReadOnlyList<Project> FindDependentProjects(
        AdvancedSemanticSnapshot snapshot,
        Solution evaluatedSolution,
        ISymbol symbol,
        int maximumDepth,
        CancellationToken cancellationToken)
    {
        var rootProjectIds = new HashSet<ProjectId>();

        // Find root projects from the symbol's source locations.
        foreach (var location in symbol.Locations.Where(location => location.IsInSource))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Ignore source locations without a syntax tree.
            if (location.SourceTree is null)
            {
                continue;
            }

            var document = snapshot.Solution.GetDocument(location.SourceTree);

            // Add the owning project when the source document is loaded.
            if (document is not null)
            {
                rootProjectIds.Add(document.Project.Id);
            }
        }

        var projects = evaluatedSolution.Projects
            .OrderBy(project => project.Name, StringComparer.Ordinal)
            .ToArray();
        var seen = new HashSet<ProjectId>(rootProjectIds);
        var dependents = new List<Project>();
        var pending = new Queue<(ProjectId ProjectId, int Depth)>(rootProjectIds.Select(id => (id, 0)));

        // Expand dependent projects through the bounded queue.
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (var projectId, var depth) = pending.Dequeue();

            // Stop dependency expansion at the requested depth.
            if (depth >= maximumDepth)
            {
                continue;
            }

            // Follow direct project references from the current project.
            foreach (var project in projects.Where(project => project.ProjectReferences.Any(reference => reference.ProjectId == projectId)))
            {
                // Visit each dependent project only once.
                if (!seen.Add(project.Id))
                {
                    continue;
                }

                dependents.Add(project);
                pending.Enqueue((project.Id, depth + 1));
            }
        }

        return dependents
            .OrderBy(project => project.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private void AddBlastContinuation(
        List<CodeExploreContinuationTarget> continuations,
        AdvancedSemanticSnapshot snapshot,
        string symbolId)
    {
        // Retain a generation-bound symbol retry when impact output is full.
        continuations.Add(new CodeExploreContinuationTarget(
            CodeExploreAnchorKind.SymbolId,
            symbolId,
            null,
            null,
            null,
            false,
            null,
            null,
            snapshot.Generation,
            GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceBlastRadiusRetry)));
    }

    private static async Task<IReadOnlyList<CodeExploreLocation>> CreateCodeExploreLocationsAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        ISymbol symbol,
        CancellationToken cancellationToken)
    {
        var locations = new List<CodeExploreLocation>();

        // Project source locations in stable file and span order.
        foreach (var location in symbol.Locations
            .Where(location => location.IsInSource)
            .OrderBy(location => location.SourceTree?.FilePath ?? string.Empty, PathComparer)
            .ThenBy(location => location.SourceSpan.Start))
        {
            var projected = await CreateCodeExploreLocationAsync(
                snapshot,
                projection,
                sourceReader,
                location,
                cancellationToken);

            // Retain only locations admitted by source projection.
            if (projected is not null)
            {
                locations.Add(projected);
            }
        }

        return locations;
    }

    private static async Task<CodeExploreLocation?> CreateCodeExploreLocationAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        Location? location,
        CancellationToken cancellationToken)
    {
        // Preserve absent source locations without projection work.
        if (location is null)
        {
            return null;
        }

        var semanticLocation = await CreateLocationAsync(snapshot, projection, location, cancellationToken);

        // Return only projected locations allowed by the source policy.
        if (semanticLocation is null || !sourceReader.IsPathAllowed(semanticLocation.FilePath))
        {
            return null;
        }

        return ToCodeExploreLocation(semanticLocation, snapshot.RepositoryPath);
    }

    private static CodeExploreFlow? AttachCodeExploreSourceSections(
        CodeExploreFlow? flow,
        IReadOnlyList<CodeExploreFileSection> sections)
    {
        // Leave absent flow evidence unchanged.
        if (flow is null)
        {
            return null;
        }

        var sourceIndexes = new Dictionary<string, int>(StringComparer.Ordinal);

        // Index source sections before updating flow references.
        for (var index = 0; index < sections.Count; index++)
        {
            // Link every section identity to its first source section.
            foreach (var identity in sections[index].SemanticIdentities)
            {
                sourceIndexes.TryAdd(identity.Id, index);
            }
        }

        var nodes = flow.Nodes
            .Select(node => node with { SourceSectionIndex = FindSourceSectionIndex(sourceIndexes, node.Symbol.Id, node.SourceSectionIndex) })
            .ToArray();
        var branches = flow.DispatchBranches
            .Select(branch => branch with
            {
                Implementations = branch.Implementations
                    .Select(target => target with { SourceSectionIndex = FindSourceSectionIndex(sourceIndexes, target.Symbol.Id, target.SourceSectionIndex) })
                    .ToArray(),
            })
            .ToArray();
        return flow with
        {
            Nodes = nodes,
            DispatchBranches = branches,
        };
    }

    private static int? FindSourceSectionIndex(
        IReadOnlyDictionary<string, int> indexes,
        string symbolId,
        int? fallback)
    {
        return indexes.TryGetValue(symbolId, out var index) ? index : fallback;
    }

    private void ValidateCodeExploreRequest(CodeExploreRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query);
        ArgumentNullException.ThrowIfNull(request.Limits);

        // Bound query text before interpretation and semantic work.
        if (request.Query.Length > _options.MaximumQueryCharacters)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Code exploration queries are limited to 1,024 characters.");
        }

        // Reject unknown exploration modes.
        if (!Enum.IsDefined(request.Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Code exploration mode is not supported.");
        }

        // Reject unknown associated artifact modes.
        if (!Enum.IsDefined(request.AssociatedArtifacts))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Associated artifact mode is not supported.");
        }

        var limits = request.Limits;

        // Reject negative budgets and values outside host limits.
        if (limits.MaximumAnchors < 0
            || limits.MaximumAlternatives < 0
            || limits.MaximumFiles < 0
            || limits.MaximumSourceCharacters < 0
            || limits.MaximumPerFileSourceCharacters < 0
            || limits.MaximumFlowPaths < 0
            || limits.MaximumFlowBridgeSymbols < 0
            || limits.MaximumFlowDepth < 0
            || limits.MaximumFlowNodes < 0
            || limits.MaximumFlowEdges < 0
            || limits.MaximumDispatchBranches < 0
            || limits.MaximumBlastRadiusItems < 0
            || limits.MaximumAssociatedArtifacts < 0
            || limits.MaximumAssociatedArtifactCandidates < 0
            || limits.MaximumAssociatedArtifactCharacters < 0
            || limits.MaximumPerAssociatedArtifactCharacters < 0
            || limits.MaximumAssociatedArtifactBytes < 0
            || limits.MaximumAssociatedArtifactNameMatches < 0
            || limits.TimeoutMilliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Code exploration caps must be non-negative.");
        }

        var anchorCount = request.ExactSymbolAnchors.Count + request.SymbolIds.Count + request.PathAnchors.Count;

        // Reject requests with more exact anchors than the configured bound.
        if (anchorCount > limits.MaximumAnchors)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The request contains more exact anchors than the configured maximum.");
        }

        // Check every explicit symbol anchor before semantic resolution.
        foreach (var anchor in request.ExactSymbolAnchors.Concat(request.SymbolIds))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor, nameof(request));

            // Reject symbol anchors that exceed the host text limit.
            if (anchor.Length > _options.MaximumAnchorCharacters)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "Symbol anchors are limited to 2,048 characters.");
            }
        }

        // Validate each C# path anchor and its continuation cursor.
        foreach (var anchor in request.PathAnchors)
        {
            ArgumentNullException.ThrowIfNull(anchor);
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor.Path);
            var invalidPathMode = !Enum.IsDefined(anchor.SelectionMode);
            var missingRequiredLine = RequiresLine(anchor.SelectionMode) && anchor.Line is null;
            var missingRequiredEndLine = anchor.SelectionMode == CodeExplorePathSelectionMode.ExactLineRange && anchor.EndLine is null;

            // Require valid path selection modes and line ranges.
            if (anchor.Path.Length > _options.MaximumPathCharacters
                || anchor.Line is <= 0
                || anchor.EndLine is <= 0
                || anchor.EndLine < anchor.Line
                || invalidPathMode
                || missingRequiredLine
                || missingRequiredEndLine)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "Path anchors must be bounded and use valid positive one-based line ranges for their selection mode.");
            }

            var invalidExpectedDigest = anchor.ExpectedFileSha256 is { } expectedFileSha256
                && !IsSha256Hex(expectedFileSha256);

            // Reject invalid source continuation identities.
            if (anchor.ExpectedWorkspaceGeneration is < 0 || invalidExpectedDigest)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "Continuation cursor fields are outside host limits.");
            }
        }

        // Keep artifact anchors within the candidate budget.
        if (request.AssociatedArtifactPathAnchors.Count > request.Limits.MaximumAssociatedArtifactCandidates)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Associated artifact path anchor count must not exceed maximumAssociatedArtifactCandidates.");
        }

        // Validate each associated artifact anchor and continuation cursor.
        foreach (var anchor in request.AssociatedArtifactPathAnchors)
        {
            ArgumentNullException.ThrowIfNull(anchor);
            ArgumentException.ThrowIfNullOrWhiteSpace(anchor.Path);

            // Require bounded paths and positive ordered artifact line ranges.
            if (anchor.Path.Length > _options.MaximumPathCharacters
                || anchor.Line is <= 0
                || anchor.EndLine is <= 0
                || anchor.EndLine < anchor.Line
                || (anchor.EndLine is not null && anchor.Line is null))
            {
                throw new ArgumentOutOfRangeException(nameof(request), "Associated artifact path anchors must use bounded positive one-based line ranges.");
            }

            var invalidExpectedDigest = anchor.ExpectedFileSha256 is { } expectedFileSha256
                && !IsSha256Hex(expectedFileSha256);

            // Reject invalid artifact continuation identities.
            if (anchor.ExpectedWorkspaceGeneration is < 0 || invalidExpectedDigest)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "Associated artifact continuation cursor fields are outside host limits.");
            }
        }
    }

    private static IReadOnlyList<CodeExploreAnchor> BuildCodeExploreAnchors(
        CodeExploreRequest request,
        CodeExploreQueryInterpretation queryInterpretation)
    {
        var anchors = new List<CodeExploreAnchor>();
        anchors.AddRange(request.PathAnchors.Select(anchor => new CodeExploreAnchor(
            CodeExploreAnchorKind.Path,
            anchor.Path,
            anchor.Line,
            anchor.EndLine,
            anchor.StartAtLine,
            anchor.SelectionMode,
            anchor.ExpectedFileSha256,
            anchor.ExpectedWorkspaceGeneration,
            null)));
        anchors.AddRange(request.SymbolIds.Select(symbolId => new CodeExploreAnchor(
            CodeExploreAnchorKind.SymbolId,
            symbolId,
            null,
            null,
            false,
            CodeExplorePathSelectionMode.Auto,
            null,
            null,
            null)));
        anchors.AddRange(request.ExactSymbolAnchors.Select(anchor => new CodeExploreAnchor(
            CodeExploreAnchorKind.SymbolName,
            anchor,
            null,
            null,
            false,
            CodeExplorePathSelectionMode.Auto,
            null,
            null,
            null)));

        // Use caller-supplied anchors before inferring anchors from the query.
        if (anchors.Count > 0)
        {
            return anchors;
        }

        // Preserve queries that identify a C# path or an exact symbol.
        if (IsCSharpPathSpan(request.Query)
            || (IsExactSymbolAnchor(request.Query)
                && !MentionsKnownSemanticToolId(queryInterpretation)))
        {
            return [new CodeExploreAnchor(CodeExploreAnchorKind.Query, request.Query, null, null, false, CodeExplorePathSelectionMode.Auto, null, null, null)];
        }

        // Use explicit path spans before broad natural-language discovery.
        if (queryInterpretation.PathLikeSpans.Count > 0)
        {
            return queryInterpretation.PathLikeSpans
                .Take(request.Limits.MaximumAnchors)
                .Select(path => new CodeExploreAnchor(
                    CodeExploreAnchorKind.Path,
                    path,
                    null,
                    null,
                    false,
                    CodeExplorePathSelectionMode.WholeFile,
                    null,
                    null,
                    null))
                .ToArray();
        }

        return [];
    }

    private async Task<NaturalLanguageCodeExploreDiscovery> DiscoverNaturalLanguageCodeExploreAsync(
        WorkspaceId workspaceId,
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRequest request,
        CodeExploreQueryInterpretation interpretation,
        CancellationToken cancellationToken)
    {
        var catalog = await GetOrBuildCodeExploreCatalogAsync(
            workspaceId,
            snapshot,
            projection,
            cancellationToken);
        var allowedEntries = GetAllowedCodeExploreCatalogEntries(catalog.Entries, sourceReader, cancellationToken);

        // Relink tool capabilities after source policy filters catalog entries.
        if (allowedEntries.Length != catalog.Entries.Count)
        {
            allowedEntries = [.. LinkCodeExploreToolCapabilities(allowedEntries, cancellationToken)];
        }

        var candidateIndex = allowedEntries.Length == catalog.Entries.Count
            ? catalog.Index
            : CreateCodeExploreCandidateIndex(allowedEntries, cancellationToken);

        // Separate intent classification from retrieval vocabulary and relationship-term consumption.
        var intentInterpretation = RemoveRepositoryNameContextTerm(snapshot, interpretation);
        var intent = ClassifyNaturalLanguageIntent(request, intentInterpretation);
        var rankingInterpretation = ApplyNaturalLanguageRetrievalVocabularyPolicy(intentInterpretation);

        // Map discovery intent to the shared relationship analysis policy.
        var relationshipIntent = intent switch
        {
            CodeExploreNaturalLanguageIntent.Flow => CodeExploreRelationshipIntent.Flow,
            CodeExploreNaturalLanguageIntent.Impact => CodeExploreRelationshipIntent.Impact,
            _ => (CodeExploreRelationshipIntent?)null,
        };
        var relationshipAnalysis = CodeExploreQueryIntentPolicy.Analyze(request.Query, relationshipIntent);
        var nameSegmentEvidence = NaturalLanguageNameSegmentMatcher.Create(
            candidateIndex.NameSegments,
            allowedEntries
                .Select(entry => entry.Identity.Id)
                .ToHashSet(StringComparer.Ordinal),
            request.Query,
            relationshipAnalysis.ConsumedTerms,
            cancellationToken);

        // Report subjects absent from the loaded project's source scope.
        if (ShouldUseProjectScopeFallback(snapshot, allowedEntries, rankingInterpretation, nameSegmentEvidence, intent))
        {
            var scopeOmission = $"The requested subject was not found in the loaded project's source scope ({Path.GetFileName(snapshot.WorkspacePath)}).";
            return new NaturalLanguageCodeExploreDiscovery(
                [],
                rankingInterpretation with { UnresolvedTerms = rankingInterpretation.Terms },
                intent,
                new CodeExploreDiscoverySummary(
                    allowedEntries.Length,
                    0,
                    0,
                    catalog.IsComplete,
                    !catalog.IsComplete,
                    [],
                    "loaded project source scope"),
                [],
                [],
                new Dictionary<string, CodeExploreSelectedRelevance>(StringComparer.Ordinal),
                rankingInterpretation.Terms,
                [.. catalog.Omissions, scopeOmission]);
        }

        // Resolve tool-family evidence before retrieving indexed source candidates.
        var retrievalToolFamilies = GetNaturalLanguageRetrievalToolFamilies(
                intentInterpretation,
                intent)
            .Concat(GetMentionedCatalogToolFamilies(
                allowedEntries,
                rankingInterpretation,
                request.Query))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Retrieve candidate declarations within the allowed source scope.
        var retrievalEntries = GetIndexedCodeExploreCandidates(
            candidateIndex,
            allowedEntries,
            rankingInterpretation,
            nameSegmentEvidence,
            retrievalToolFamilies,
            cancellationToken);

        // Rank lexical evidence and refine candidate relevance with concepts.
        var ranked = RankNaturalLanguageCandidates(
            retrievalEntries,
            candidateIndex,
            rankingInterpretation,
            nameSegmentEvidence,
            retrievalToolFamilies,
            GetExecutionSubjects(rankingInterpretation, intent, request.Query, relationshipAnalysis.ConsumedTerms),
            intent,
            cancellationToken);
        ranked = ApplyNaturalLanguageConceptReranking(ranked, rankingInterpretation);

        // Corroborate relevance with semantic graph connectivity.
        ranked = await ApplyGraphConnectivityAsync(
            workspaceId,
            snapshot,
            ranked,
            allowedEntries,
            rankingInterpretation,
            intent,
            cancellationToken);

        // Prefer production candidates when the query has no test focus.
        if (!HasTestFocus(rankingInterpretation)
            && ranked.Count(candidate => !candidate.Entry.IsTest)
                >= CodeExploreRelevancePolicy.MinimumProductionCandidatesForTestExclusion)
        {
            ranked =
            [
                .. ranked.Where(candidate => !candidate.Entry.IsTest
                    || HasExactCandidateReason(candidate.Reasons)),
            ];
        }

        // Apply relevance thresholds and collapse duplicate semantic identities.
        ranked = ApplyNaturalLanguageFileRelevanceGate(
            ranked,
            rankingInterpretation,
            retrievalToolFamilies);
        ranked = ApplyNaturalLanguageRelativeFloor(ranked, retrievalToolFamilies);
        var rankedByIdentity = ranked
            .GroupBy(candidate => candidate.Entry.Identity.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();

        // Prepare selected-anchor state for pinned and inferred evidence.
        var anchors = new List<CodeExploreAnchor>();
        var summaries = new List<CodeExploreCandidateSummary>();
        var selectedIdentityIds = new HashSet<string>(StringComparer.Ordinal);

        // Preserve stable symbol identities as the first inferred anchors.
        foreach (var symbolId in rankingInterpretation.StableSymbolIds.Take(request.Limits.MaximumAnchors))
        {
            var allocationRank = anchors.Count + 1;
            anchors.Add(new CodeExploreAnchor(
                CodeExploreAnchorKind.SymbolId,
                symbolId,
                null,
                null,
                false,
                CodeExplorePathSelectionMode.Auto,
                null,
                null,
                allocationRank));
            selectedIdentityIds.Add(symbolId);
            summaries.Add(new CodeExploreCandidateSummary(
                null,
                null,
                null,
                CodeExploreCandidateTier.Pinned,
                CodeExploreSelectionReason.Pinned | CodeExploreSelectionReason.ExactIdentifier,
                summaries.Count + 1,
                true,
                "Natural-language query contained a stable semantic symbol id.",
                symbolId));
        }

        // Fill remaining anchor slots from distinct explicit C# paths.
        foreach (var path in rankingInterpretation.PathLikeSpans
            .Where(IsCSharpPathSpan)
            .Distinct(PathComparer)
            .Take(Math.Max(0, request.Limits.MaximumAnchors - anchors.Count)))
        {
            var allocationRank = anchors.Count + 1;
            anchors.Add(new CodeExploreAnchor(
                CodeExploreAnchorKind.Path,
                path,
                null,
                null,
                false,
                CodeExplorePathSelectionMode.WholeFile,
                null,
                null,
                allocationRank));
            summaries.Add(new CodeExploreCandidateSummary(
                null,
                null,
                path,
                CodeExploreCandidateTier.Pinned,
                CodeExploreSelectionReason.Pinned | CodeExploreSelectionReason.Path,
                summaries.Count + 1,
                true,
                "Natural-language query contained a repository-relative C# path span.",
                path));
        }

        // Allocate remaining anchors after pinned identities and paths, then choose supporting source companions.
        var symbolSlots = ResolveNaturalLanguageAnchorLimit(
            Math.Max(0, request.Limits.MaximumAnchors - anchors.Count),
            request.Limits.MaximumFiles,
            rankedByIdentity,
            intent);
        var omissions = new List<string>(catalog.Omissions);
        var selected = SelectNaturalLanguageCandidates(
            rankedByIdentity,
            selectedIdentityIds,
            symbolSlots,
            request.Limits.MaximumFiles,
            intentInterpretation,
            intent,
            retrievalToolFamilies,
            omissions);
        var sourceCompanions = SelectNaturalLanguageSourceCompanions(
            rankedByIdentity,
            selected,
            request.Limits,
            cancellationToken);

        // Convert ranked declarations into selected symbol anchors.
        foreach (var candidate in selected)
        {
            // Avoid selecting the same semantic identity more than once.
            if (!selectedIdentityIds.Add(candidate.Entry.Identity.Id))
            {
                continue;
            }

            anchors.Add(new CodeExploreAnchor(
                CodeExploreAnchorKind.SymbolId,
                candidate.Entry.Identity.Id,
                null,
                null,
                false,
                CodeExplorePathSelectionMode.Auto,
                null,
                null,
                anchors.Count + 1));
        }

        // Bound explanatory summaries independently of selected anchors, retaining original ranking positions.
        var selectedIds = selectedIdentityIds.ToHashSet(StringComparer.Ordinal);
        var pinnedSummaryCount = summaries.Count;
        var maximumCandidateSummaries = ResolveNaturalLanguageCandidateSummaryLimit(
            request.Limits.MaximumSourceCharacters,
            pinnedSummaryCount,
            selected.Length);
        var rankedCandidatesWithPositions = rankedByIdentity
            .Select((candidate, index) => new
            {
                Candidate = candidate,
                Rank = pinnedSummaryCount + index + 1,
                IsSelected = selectedIds.Contains(candidate.Entry.Identity.Id),
            })
            .ToArray();
        summaries.AddRange(rankedCandidatesWithPositions
            .Where(item => item.IsSelected)
            .Concat(rankedCandidatesWithPositions.Where(item => !item.IsSelected))
            .Take(maximumCandidateSummaries)
            .Select(item => CreateCandidateSummary(
                item.Candidate,
                item.Rank,
                item.IsSelected,
                intent)));
        var ambiguityGroups = CreateAmbiguityGroups(rankedByIdentity, selectedIds);
        var unresolvedTerms = rankingInterpretation.Terms
            .Where(term => !ranked.Any(candidate => CandidateCoversTerm(candidate.Entry, term)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var candidateLimitReached = rankedByIdentity.Length > maximumCandidateSummaries
            || pinnedSummaryCount > _options.MaximumNaturalLanguageCandidateSummaries;

        // Disclose candidate summaries omitted by the host count limit.
        if (candidateLimitReached)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "Natural-language candidate summaries were capped by the host result limit."));
        }

        // Explain the limited graph weight used for survey and tool intent.
        if (intent is CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation or CodeExploreNaturalLanguageIntent.Survey
            && rankedByIdentity.Any(candidate => candidate.Reasons.HasFlag(CodeExploreSelectionReason.GraphConnected)))
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "Natural-language graph connectivity was treated as low-weight corroboration for survey/tool intent; direct query-term and tool-contract evidence kept priority."));
        }

        // Disclose helper down-ranking for tool capability explanations.
        if (intent == CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
            && allowedEntries.Any(IsPrivateImplementationHelper))
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "Private/internal helper candidates were down-ranked for tool/capability explanation intent unless directly identified by the query."));
        }

        // Disclose when the query has no compiler-known declaration matches.
        if (ranked.Length == 0 && summaries.Count == 0)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "No compiler-known declarations matched the natural-language query terms."));
        }

        return new NaturalLanguageCodeExploreDiscovery(
            anchors,
            rankingInterpretation with { UnresolvedTerms = unresolvedTerms },
            intent,
            new CodeExploreDiscoverySummary(
                allowedEntries.Length,
                rankedByIdentity.Length + pinnedSummaryCount,
                anchors.Count,
                catalog.IsComplete,
                candidateLimitReached || !catalog.IsComplete,
                ambiguityGroups,
                "request.maximumAnchors, request.maximumFiles, and request.maximumSourceCharacters"),
            [.. summaries.Take(_options.MaximumNaturalLanguageCandidateSummaries)],
            sourceCompanions,
            selected
                .Concat(sourceCompanions)
                .Select((candidate, index) => new
                {
                    candidate.Entry.Identity.Id,
                    Relevance = new CodeExploreSelectedRelevance(
                        index + 1,
                        candidate.Score,
                        candidate.GraphMass,
                        candidate.Reasons),
                })
                .ToDictionary(item => item.Id, item => item.Relevance, StringComparer.Ordinal),
            unresolvedTerms,
            omissions);
    }

    private static int ResolveNaturalLanguageAnchorLimit(
        int availableSlots,
        int maximumFiles,
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        CodeExploreNaturalLanguageIntent intent)
    {
        // Use all available slots for exact queries.
        if (intent == CodeExploreNaturalLanguageIntent.Exact)
        {
            return availableSlots;
        }

        var exactCandidateCount = ranked.Count(candidate => HasExactCandidateReason(candidate.Reasons));
        var executionCount = intent == CodeExploreNaturalLanguageIntent.Flow
            ? ranked.Count(candidate => candidate.Focus >= ExecutionFocus.Operation)
            : 0;
        var configuredLimit = Math.Min(
            availableSlots,
            Math.Max(Math.Min(maximumFiles, ranked.Count), Math.Max(exactCandidateCount, executionCount)));

        // Reserve flow entry points without exceeding configured capacity.
        if (intent == CodeExploreNaturalLanguageIntent.Flow)
        {
            return Math.Min(
                configuredLimit,
                Math.Max(
                    Math.Min(CodeExploreRelevancePolicy.MaximumGraphEntryPoints, ranked.Count),
                    exactCandidateCount));
        }

        // Keep the configured selection limit for non-impact queries.
        if (intent != CodeExploreNaturalLanguageIntent.Impact)
        {
            return configuredLimit;
        }

        return Math.Min(
            configuredLimit,
            Math.Max(CodeExploreRelevancePolicy.MaximumGraphEntryPoints, exactCandidateCount));
    }

    private async Task<CodeExploreDeclarationCatalog> GetOrBuildCodeExploreCatalogAsync(
        WorkspaceId workspaceId,
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        CancellationToken cancellationToken)
    {
        var engine = _registry.GetEngine(workspaceId);
        EnsureCurrent(engine, snapshot.Generation);
        var key = CreateCodeExploreCatalogKey(workspaceId, snapshot);
        CodeExploreDeclarationCatalog? cachedCatalog = null;
        SharedCodeExploreBuild<CodeExploreDeclarationCatalog>? build = null;
        List<ISharedCodeExploreBuild> supersededBuilds = [];
        lock (_catalogGate)
        {
            ThrowIfSupersededCodeExploreGeneration(workspaceId.Value, snapshot.Generation);

            // Advance generation tracking and collect superseded shared work.
            if (!_latestCodeExploreCatalogGenerations.TryGetValue(workspaceId.Value, out var latestGeneration)
                || snapshot.Generation > latestGeneration)
            {
                _latestCodeExploreCatalogGenerations[workspaceId.Value] = snapshot.Generation;
                supersededBuilds.AddRange(RemoveSupersededCodeExploreBuilds(
                    workspaceId.Value,
                    snapshot.Generation));
            }

            // Prefer the completed catalog for this snapshot key.
            if (_codeExploreCatalogs.TryGetValue(key, out var existing))
            {
                cachedCatalog = existing;
            }

            // Join or create the shared build for an uncached catalog.
            else
            {
                // Start shared catalog work only when no build is registered.
                if (!_codeExploreCatalogBuilds.TryGetValue(key, out build))
                {
                    var buildCancellation = new CancellationTokenSource();
                    var buildTask = engine.RunSnapshotOperationAsync(
                        snapshot.SourceSolution,
                        token => BuildCodeExploreCatalogAsync(key, snapshot, new SemanticSourceProjection(snapshot.Solution, token), token),
                        buildCancellation.Token);
                    build = new SharedCodeExploreBuild<CodeExploreDeclarationCatalog>(
                        workspaceId.Value,
                        snapshot.Generation,
                        buildCancellation,
                        buildTask);
                    _codeExploreCatalogBuilds.Add(key, build);
                    _ = CompleteCodeExploreCatalogBuildAsync(key, build, engine);
                }

                build.WaiterCount++;
            }
        }

        // Cancel retired builds outside the catalog lock before returning cached or shared work.
        CancelSharedCodeExploreBuilds(supersededBuilds);

        // Return cached catalog evidence without waiting for a build.
        if (cachedCatalog is not null)
        {
            return cachedCatalog;
        }

        try
        {
            return await build!.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            ReleaseCodeExploreCatalogBuildWaiter(key, build!);
        }
    }

    private async Task CompleteCodeExploreCatalogBuildAsync(
        string key,
        SharedCodeExploreBuild<CodeExploreDeclarationCatalog> build,
        SemanticEngine engine)
    {
        CodeExploreDeclarationCatalog catalog;
        try
        {
#pragma warning disable VSTHRD003 // This service created and separately observes the shared single-flight task.
            catalog = await build.Task;
#pragma warning restore VSTHRD003
        }
        catch
        {
            lock (_catalogGate)
            {
                RemoveMatchingBuild(_codeExploreCatalogBuilds, key, build);
            }

            build.DisposeCancellation();
            return;
        }

        lock (_catalogGate)
        {
            RemoveMatchingBuild(_codeExploreCatalogBuilds, key, build);

            // Publish catalog results only while their workspace generation is current.
            if (engine.IsCurrentGeneration(build.Generation)
                && _latestCodeExploreCatalogGenerations.TryGetValue(build.WorkspaceId, out var latestGeneration)
                && latestGeneration == build.Generation)
            {
                // Discard earlier cached catalogs for this workspace.
                foreach (var staleKey in _codeExploreCatalogs.Keys
                    .Where(item => item.StartsWith(build.WorkspaceId.ToString("D"), StringComparison.Ordinal)
                        && !string.Equals(item, key, StringComparison.Ordinal))
                    .ToArray())
                {
                    _codeExploreCatalogs.Remove(staleKey);
                    RemoveNaturalLanguageGraphCache(staleKey);
                }

                _codeExploreCatalogs[key] = catalog;

                // Evict catalog and graph cache entries above the configured count.
                while (_codeExploreCatalogs.Count > _options.MaximumCodeExploreCatalogs)
                {
                    var firstKey = _codeExploreCatalogs.Keys.Order(StringComparer.Ordinal).First();
                    _codeExploreCatalogs.Remove(firstKey);
                    RemoveNaturalLanguageGraphCache(firstKey);
                }
            }
        }

        build.DisposeCancellation();
    }

    private IReadOnlyList<ISharedCodeExploreBuild> RemoveSupersededCodeExploreBuilds(
        Guid workspaceId,
        long generation)
    {
        var cancellations = new List<ISharedCodeExploreBuild>();

        // Remove catalog builds from older workspace generations.
        foreach (var item in _codeExploreCatalogBuilds
            .Where(item => item.Value.WorkspaceId == workspaceId
                && item.Value.Generation < generation)
            .ToArray())
        {
            _codeExploreCatalogBuilds.Remove(item.Key);
            cancellations.Add(item.Value);
        }

        // Remove graph builds from older workspace generations.
        foreach (var item in _naturalLanguageGraphBuilds
            .Where(item => item.Value.WorkspaceId == workspaceId
                && item.Value.Generation < generation)
            .ToArray())
        {
            _naturalLanguageGraphBuilds.Remove(item.Key);
            cancellations.Add(item.Value);
        }

        return cancellations;
    }

    private void ReleaseCodeExploreCatalogBuildWaiter(
        string key,
        SharedCodeExploreBuild<CodeExploreDeclarationCatalog> build)
    {
        var cancel = false;
        lock (_catalogGate)
        {
            // Release a waiter only from the currently registered build.
            if (_codeExploreCatalogBuilds.TryGetValue(key, out var current)
                && ReferenceEquals(current, build))
            {
                build.WaiterCount--;

                // Cancel unfinished work when its final waiter leaves.
                if (build.WaiterCount == 0 && !build.Task.IsCompleted)
                {
                    _codeExploreCatalogBuilds.Remove(key);
                    cancel = true;
                }
            }
        }

        // Cancel unobserved work after releasing the catalog gate.
        if (cancel)
        {
            build.Cancel();
        }
    }

    private static void CancelSharedCodeExploreBuilds(
        IEnumerable<ISharedCodeExploreBuild> builds)
    {
        // Cancel each superseded shared build only once.
        foreach (var build in builds.Distinct())
        {
            build.Cancel();
        }
    }

    private void ThrowIfSupersededCodeExploreGeneration(Guid workspaceId, long generation)
    {
        // Discard work from generations superseded by a newer catalog request.
        if (_latestCodeExploreCatalogGenerations.TryGetValue(workspaceId, out var latestGeneration)
            && generation < latestGeneration)
        {
            throw new InvalidOperationException(
                "The semantic workspace changed while code exploration was running; stale catalog work was discarded.");
        }
    }

    private static void RemoveMatchingBuild<T>(
        Dictionary<string, SharedCodeExploreBuild<T>> builds,
        string key,
        SharedCodeExploreBuild<T> build)
    {
        // Remove only the build instance still registered for this key.
        if (builds.TryGetValue(key, out var current) && ReferenceEquals(current, build))
        {
            builds.Remove(key);
        }
    }

    private void RemoveNaturalLanguageGraphCache(string catalogKey)
    {
        // Remove neighbor cache entries associated with the discarded catalog.
        foreach (var graphKey in _naturalLanguageGraphNeighbors.Keys
            .Where(item => item.StartsWith(catalogKey + ':', StringComparison.Ordinal))
            .ToArray())
        {
            _naturalLanguageGraphNeighbors.Remove(graphKey);
        }
    }

    private async Task<IReadOnlySet<ProjectId>> PrepareCodeExploreCandidatesAsync(
        SemanticEngine engine,
        CodeExploreReadinessSnapshot readiness,
        CodeExploreRequest request,
        ICodeExploreSourceReader sourceReader,
        CancellationToken cancellationToken)
    {
        var solution = readiness.Solution ?? throw new InvalidOperationException("Code exploration requires a solution.");

        // Exact identities need complete coverage to prove absence or distinguish collisions,
        // including generated declarations that ordinary syntax discovery cannot see.
        var anchors = BuildCodeExploreAnchors(request, InterpretCodeExploreQuery(request.Query));

        // Prepare all projects when symbol anchors require solution-wide resolution.
        if (anchors.Any(anchor => !IsCodeExplorePathAnchor(anchor)))
        {
            var required = solution.ProjectIds.ToHashSet();
            await engine.EnsureProjectsPreparedAsync(solution, required, "code-explore-exact", requireSuccess: true, cancellationToken);
            return required;
        }

        var candidates = await engine.RunSnapshotOperationAsync(
            solution,
            token => DiscoverCodeExploreCandidatesAsync(readiness, request, sourceReader, token),
            cancellationToken);
        await engine.EnsureProjectsPreparedAsync(solution, candidates, "code-explore", requireSuccess: true, cancellationToken);
        return candidates;
    }

    private static Solution RestrictCodeExploreSolution(Solution solution, IReadOnlySet<ProjectId> candidates, IReadOnlySet<ProjectId> prepared)
    {
        // Reuse the full solution when every project is prepared.
        if (prepared.Count == solution.ProjectIds.Count)
        {
            return solution;
        }

        // Remove projects outside the prepared candidate scope.
        foreach (var id in solution.ProjectIds.Where(id => !candidates.Contains(id) || !prepared.Contains(id)).ToArray())
        {
            solution = solution.RemoveProject(id);
        }

        return solution;
    }

    private async Task<CodeExploreDeclarationCatalog> BuildCodeExploreCatalogAsync(
        string key,
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        CancellationToken cancellationToken)
    {
        var entries = new List<CodeExploreDeclarationCatalogEntry>();
        var omissions = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var isComplete = true;

        // Build declaration evidence in stable project order.
        foreach (var project in snapshot.Solution.Projects
            .OrderBy(project => project.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var semanticModelCache = new Dictionary<DocumentId, SemanticModel>();
            var documents = await GetCodeExploreCatalogDocumentsAsync(project, cancellationToken);

            // Inspect ordinary and generated documents in this project.
            foreach ((var document, var isSourceGenerated) in documents)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Stop before reading more documents when catalog capacity is full.
                if (entries.Count >= _options.MaximumCodeExploreCatalogEntries)
                {
                    isComplete = false;
                    omissions.Add(ModelVisibleStructuredFact.Exact(
                        "The declaration catalog entry limit was reached; lower-ranked declarations may be absent."));
                    return CreateCodeExploreDeclarationCatalog(
                        key,
                        snapshot.Generation,
                        entries,
                        isComplete,
                        omissions,
                        cancellationToken);
                }

                // Skip documents that lack an absolute physical path.
                if (document.FilePath is not { } documentPath || !Path.IsPathRooted(documentPath))
                {
                    continue;
                }

                var root = await document.GetSyntaxRootAsync(cancellationToken);

                // Skip documents without a syntax root.
                if (root is null)
                {
                    continue;
                }

                var isGeneratedDocument = projection.IsGenerated(root.SyntaxTree, isSourceGenerated);

                // Reuse the semantic model for each document during this build.
                if (!semanticModelCache.TryGetValue(document.Id, out var model))
                {
                    model = await document.GetSemanticModelAsync(cancellationToken);

                    // Disclose documents omitted because no semantic model is available.
                    if (model is null)
                    {
                        omissions.Add(ModelVisibleStructuredFact.Exact(
                            "One loaded C# document was omitted from the declaration catalog because its semantic model was unavailable."));
                        continue;
                    }

                    semanticModelCache.Add(document.Id, model);
                }

                // Project each supported declaration into the catalog.
                foreach (var declaration in EnumerateCodeExploreCatalogDeclarations(root))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var symbol = model.GetDeclaredSymbol(declaration, cancellationToken);

                    // Skip syntax declarations without a compiler symbol.
                    if (symbol is null)
                    {
                        continue;
                    }

                    var location = CreateDocumentLocation(
                        document,
                        declaration.SyntaxTree,
                        declaration.Span,
                        projection,
                        isGeneratedDocument);
                    var entry = CreateCodeExploreCatalogEntry(
                        snapshot,
                        symbol,
                        declaration,
                        model,
                        location,
                        isGeneratedDocument);
                    var entryKey = $"{entry.Identity.Id}|{entry.FilePath}|{entry.Range.StartLine}|{entry.Range.StartColumn}|{entry.Range.EndLine}|{entry.Range.EndColumn}";

                    // Retain each declaration and source location once.
                    if (seen.Add(entryKey))
                    {
                        entries.Add(entry);

                        // Stop catalog construction when the entry limit is reached.
                        if (entries.Count >= _options.MaximumCodeExploreCatalogEntries)
                        {
                            isComplete = false;
                            omissions.Add(ModelVisibleStructuredFact.Exact(
                                "The declaration catalog entry limit was reached; lower-ranked declarations may be absent."));
                            return CreateCodeExploreDeclarationCatalog(
                                key,
                                snapshot.Generation,
                                entries,
                                isComplete,
                                omissions,
                                cancellationToken);
                        }
                    }
                }
            }
        }

        // Disclose catalogs built with incomplete semantic coverage.
        if (snapshot.Confidence < SemanticConfidenceLevel.FullSemantic)
        {
            isComplete = false;
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The declaration catalog was built from partial semantic coverage."));
        }

        return CreateCodeExploreDeclarationCatalog(
            key,
            snapshot.Generation,
            entries,
            isComplete,
            omissions,
            cancellationToken);
    }

    private static CodeExploreDeclarationCatalog CreateCodeExploreDeclarationCatalog(
        string key,
        long workspaceGeneration,
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> entries,
        bool isComplete,
        IReadOnlyList<string> omissions,
        CancellationToken cancellationToken)
    {
        var classifiedEntries = LinkCodeExploreToolCapabilities(entries, cancellationToken);
        var index = CreateCodeExploreCandidateIndex(classifiedEntries, cancellationToken);
        return new CodeExploreDeclarationCatalog(
            key,
            workspaceGeneration,
            classifiedEntries,
            index,
            isComplete,
            omissions);
    }

    private static CodeExploreCandidateIndex CreateCodeExploreCandidateIndex(
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        // Index exact declaration names before building broader retrieval channels.
        var exactNames = CreateCodeExplorePostings(
            entries,
            entry =>
            [
                NormalizeComparableName(entry.Name),
                NormalizeComparableName(entry.MetadataName),
                NormalizeComparableName(StripParameters(entry.DisplayName)),
            ],
            StringComparer.OrdinalIgnoreCase,
            cancellationToken);

        // Build name-term and general-term postings as separate retrieval channels.
        var nameTerms = CreateCodeExplorePostings(
            entries,
            entry => entry.NameTerms,
            StringComparer.OrdinalIgnoreCase,
            cancellationToken);
        var terms = CreateCodeExplorePostings(
            entries,
            entry => entry.Terms,
            StringComparer.OrdinalIgnoreCase,
            cancellationToken);

        // Combine identity, name, path, tool, and vocabulary indexes.
        var index = new CodeExploreCandidateIndex(
            CreateCodeExplorePostings(
                entries,
                entry => [entry.Identity.Id],
                StringComparer.Ordinal,
                cancellationToken),
            exactNames,
            nameTerms,
            CreateCodeExplorePostings(
                entries,
                entry => entry.QualifiedNames,
                StringComparer.OrdinalIgnoreCase,
                cancellationToken),
            terms,
            CreateCodeExplorePostings(
                entries,
                entry =>
                [
                    NormalizeCodeExploreIndexPath(entry.RelativeFilePath),
                    NormalizeCodeExploreIndexPath(Path.GetFileName(entry.RelativeFilePath)),
                ],
                StringComparer.OrdinalIgnoreCase,
                cancellationToken),
            CreateCodeExplorePostings(
                entries,
                GetCodeExploreToolFamilies,
                StringComparer.Ordinal,
                cancellationToken),
            CreateSortedVocabulary(exactNames.Keys, cancellationToken),
            CreateSortedVocabulary(nameTerms.Keys, cancellationToken),
            CreateSortedVocabulary(terms.Keys, cancellationToken),
            CreatePostingIdentityCounts(terms, cancellationToken),
            CreateNameIdentityCounts(entries, cancellationToken),
            NaturalLanguageNameSegmentMatcher.CreateIndex(
                entries
                    .Select(entry => new NaturalLanguageNameSegmentCandidate(entry.Identity.Id, entry.Name))
                    .ToArray(),
                cancellationToken));

        // Publish the completed retrieval index.
        return index;
    }

    private static IReadOnlyList<CodeExploreDeclarationCatalogEntry> LinkCodeExploreToolCapabilities(
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var baseEntries = entries
            .Select(entry => entry with
            {
                ToolCapability = RemoveLinkedCodeExploreToolCapability(entry.ToolCapability),
            })
            .ToArray();
        var descriptors = baseEntries
            .Where(entry => entry.ToolCapability.Role is CodeExploreToolCapabilityRole.ToolType
                or CodeExploreToolCapabilityRole.Definition)
            .Where(entry => entry.ToolCapability.ToolTypeName is not null)
            .GroupBy(entry => entry.ToolCapability.ToolTypeName!, StringComparer.Ordinal)
            .Select(group =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var declaredToolId = group
                    .Select(entry => entry.ToolCapability.DeclaredToolId)
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
                var familyTerms = declaredToolId is not null
                    ? CodeExploreToolCapabilityClassifier.CreateFamilyTerms(declaredToolId)
                    : group.Select(entry => entry.ToolCapability.FamilyTerms)
                        .FirstOrDefault(terms => terms.Count > 0) ?? [];
                return new CodeExploreToolCapabilityDescriptor(
                    group.Key,
                    CodeExploreToolCapabilityClassifier.CreateFamilyKey(familyTerms),
                    group.SelectMany(entry => entry.ToolCapability.RelatedContractTypeNames)
                        .Select(NormalizeComparableName)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase));
            })
            .OrderBy(descriptor => descriptor.ToolTypeName, StringComparer.Ordinal)
            .ToArray();

        // Rebuild family links from direct tool ownership, related contracts, and referenced tool types.
        var linked = new List<CodeExploreDeclarationCatalogEntry>(baseEntries.Length);

        // Link tool capabilities using each declaration's type context.
        foreach (var entry in baseEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var comparableTypeNames = new[]
            {
                NormalizeComparableName(entry.Name),
                NormalizeComparableName(entry.DisplayName),
                NormalizeComparableName(entry.FullyQualifiedName),
            };
            var directDescriptor = entry.ToolCapability.ToolTypeName is { } toolTypeName
                ? descriptors.FirstOrDefault(descriptor => descriptor.ToolTypeName.Equals(
                    toolTypeName,
                    StringComparison.Ordinal))
                : null;
            var contractDescriptors = IsTypeDeclarationKind(entry.Kind)
                ? descriptors.Where(descriptor => comparableTypeNames.Any(descriptor.RelatedContractTypeNames.Contains))
                : [];
            var referencedDescriptors = descriptors.Where(descriptor =>
                entry.ReferencedTypeNames.Any(reference =>
                    descriptor.ToolTypeName.Equals(reference, StringComparison.Ordinal)
                    || descriptor.ToolTypeName.EndsWith('.' + reference, StringComparison.Ordinal)));
            var matchedDescriptors = directDescriptor is null
                ? contractDescriptors.Concat(referencedDescriptors)
                : contractDescriptors.Concat(referencedDescriptors).Prepend(directDescriptor);
            var families = matchedDescriptors
                .Select(descriptor => descriptor.Family)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var role = entry.ToolCapability.Role == CodeExploreToolCapabilityRole.None
                && contractDescriptors.Any()
                ? CodeExploreToolCapabilityRole.DataContract
                : entry.ToolCapability.Role;
            linked.Add(entry with
            {
                ToolCapability = entry.ToolCapability with
                {
                    Role = role,
                    Families = families,
                },
            });
        }

        return linked;
    }

    private static CodeExploreToolCapabilityEvidence RemoveLinkedCodeExploreToolCapability(
        CodeExploreToolCapabilityEvidence evidence)
    {
        var role = evidence.Role == CodeExploreToolCapabilityRole.DataContract
            ? CodeExploreToolCapabilityRole.None
            : evidence.Role;
        return evidence with
        {
            Role = role,
            Families = [],
        };
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> CreateCodeExplorePostings(
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> entries,
        Func<CodeExploreDeclarationCatalogEntry, IEnumerable<string>> keySelector,
        StringComparer comparer,
        CancellationToken cancellationToken)
    {
        var postings = new Dictionary<string, List<CodeExploreDeclarationCatalogEntry>>(comparer);

        // Build retrieval postings from the catalog declarations.
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Index each distinct nonempty key for this declaration.
            foreach (var key in keySelector(entry)
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(comparer))
            {
                // Create a posting list when a key first appears.
                if (!postings.TryGetValue(key, out var values))
                {
                    values = [];
                    postings.Add(key, values);
                }

                values.Add(entry);
            }
        }

        var frozen = new Dictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>>(comparer);

        // Publish the completed posting lists in the result map.
        foreach (var posting in postings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            frozen.Add(posting.Key, posting.Value);
        }

        return frozen;
    }

    private static IReadOnlyList<string> CreateSortedVocabulary(
        IEnumerable<string> keys,
        CancellationToken cancellationToken)
    {
        var vocabulary = new List<string>();

        // Retain each vocabulary key with cancellation checks.
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            vocabulary.Add(key);
        }

        vocabulary.Sort(StringComparer.OrdinalIgnoreCase);
        cancellationToken.ThrowIfCancellationRequested();
        return vocabulary;
    }

    private static IReadOnlyDictionary<string, int> CreatePostingIdentityCounts(
        IReadOnlyDictionary<string, IReadOnlyList<CodeExploreDeclarationCatalogEntry>> postings,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Calculate distinct identity counts for every posting key.
        foreach (var posting in postings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identities = new HashSet<string>(StringComparer.Ordinal);

            // Count each semantic identity once within a posting.
            foreach (var entry in posting.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = identities.Add(entry.Identity.Id);
            }

            counts.Add(posting.Key, identities.Count);
        }

        return counts;
    }

    private static IReadOnlyDictionary<string, int> CreateNameIdentityCounts(
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var identitiesByName = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // Count distinct declaration identities by normalized name.
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = NormalizeComparableName(entry.Name);

            // Create an identity set for names first seen in the catalog.
            if (!identitiesByName.TryGetValue(name, out var identities))
            {
                identities = new HashSet<string>(StringComparer.Ordinal);
                identitiesByName.Add(name, identities);
            }

            _ = identities.Add(entry.Identity.Id);
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Store distinct identity counts for each normalized name.
        foreach (var entry in identitiesByName)
        {
            cancellationToken.ThrowIfCancellationRequested();
            counts.Add(entry.Key, entry.Value.Count);
        }

        return counts;
    }

    private static string NormalizeCodeExploreIndexPath(string value)
    {
        return value.Replace('\\', '/').Trim('/').ToLowerInvariant();
    }

    private static async Task<IReadOnlyList<(Document Document, bool IsSourceGenerated)>> GetCodeExploreCatalogDocumentsAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        // Load generated documents through the existing project boundary.
        IEnumerable<Document> generatedDocuments = await project.GetSourceGeneratedDocumentsAsync(cancellationToken);

        // Merge document kinds, prefer generated duplicates, and use stable path order.
        return
        [
            .. project.Documents
                .Select(document => (Document: document, IsSourceGenerated: false))
                .Concat(generatedDocuments.Select(document => (Document: document, IsSourceGenerated: true)))
                .GroupBy(item => item.Document.Id)
                .Select(group => group.OrderByDescending(item => item.IsSourceGenerated).First())
                .OrderBy(item => item.Document.FilePath ?? item.Document.Name, PathComparer),
        ];
    }

    private static CodeExploreDeclarationCatalogEntry CreateCodeExploreCatalogEntry(
        AdvancedSemanticSnapshot snapshot,
        ISymbol symbol,
        SyntaxNode declaration,
        SemanticModel semanticModel,
        SemanticSourceLocation location,
        bool isSourceGenerated)
    {
        // Capture symbol identity and source ownership from the semantic snapshot.
        var identity = CreateIdentity(symbol);
        var filePath = location.FilePath;
        var relativePath = ToRepositoryRelativePath(filePath, snapshot.RepositoryPath);
        var displayName = symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var fullyQualifiedName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var containingType = symbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var containingNamespace = symbol.ContainingNamespace is { IsGlobalNamespace: false } namespaceSymbol
            ? namespaceSymbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)
            : null;

        // Derive searchable names and declaration-kind evidence.
        var qualifiedNames = CreateCatalogQualifiedNames(symbol, identity, displayName, fullyQualifiedName, containingType, containingNamespace);
        var kindName = symbol is INamedTypeSymbol { IsRecord: true }
            ? "Record"
            : symbol is INamedTypeSymbol namedType ? namedType.TypeKind.ToString() : symbol.Kind.ToString();

        // Keep name, signature, and referenced-type retrieval evidence separate.
        var nameTerms = CreateCatalogNameTerms(symbol);
        var signatureTerms = CreateCatalogSignatureTerms(
            symbol,
            kindName,
            containingType,
            containingNamespace);
        var referencedTypeNames = CreateCatalogReferencedTypeNames(declaration);

        // Publish declaration metadata, retrieval terms, and tool capability evidence.
        return new CodeExploreDeclarationCatalogEntry(
            identity,
            symbol.Name,
            symbol.MetadataName,
            displayName,
            fullyQualifiedName,
            containingType,
            containingNamespace,
            kindName,
            symbol.DeclaredAccessibility,
            location.ProjectName,
            location.TargetFramework,
            filePath,
            relativePath,
            location.Range,
            location.IsGenerated || isSourceGenerated,
            location.IsLinked,
            IsTestProjectNameOrPath(location.ProjectName, relativePath),
            nameTerms,
            signatureTerms,
            nameTerms
                .Concat(signatureTerms)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CreateCatalogContextTerms(location.ProjectName, relativePath),
            referencedTypeNames,
            qualifiedNames)
        {
            HasMethodBody = declaration is MethodDeclarationSyntax method && HasMethodBody(method),
            ToolCapability = CodeExploreToolCapabilityClassifier.Classify(
                symbol,
                declaration,
                semanticModel),
        };
    }

    private static IEnumerable<SyntaxNode> EnumerateCodeExploreCatalogDeclarations(SyntaxNode root)
    {
        // Inspect descendant syntax for supported declarations.
        foreach (var node in root.DescendantNodes())
        {
            // Select syntax nodes that declare catalog symbols.
            switch (node)
            {
                case FieldDeclarationSyntax field:

                    // Expose each variable in an ordinary field declaration.
                    foreach (var variable in field.Declaration.Variables)
                    {
                        yield return variable;
                    }

                    break;
                case EventFieldDeclarationSyntax field:

                    // Expose each variable in an event field declaration.
                    foreach (var variable in field.Declaration.Variables)
                    {
                        yield return variable;
                    }

                    break;
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or EnumMemberDeclarationSyntax
                    or BaseMethodDeclarationSyntax or PropertyDeclarationSyntax or EventDeclarationSyntax
                    or IndexerDeclarationSyntax or OperatorDeclarationSyntax:
                    yield return node;
                    break;
            }
        }
    }

    private static IReadOnlyList<string> CreateCatalogQualifiedNames(
        ISymbol symbol,
        SemanticSymbolIdentity identity,
        string displayName,
        string fullyQualifiedName,
        string? containingType,
        string? containingNamespace)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            NormalizeComparableName(identity.Id),
            NormalizeComparableName(symbol.Name),
            NormalizeComparableName(symbol.MetadataName),
            NormalizeComparableName(displayName),
            NormalizeComparableName(fullyQualifiedName),
        };

        // Include the containing-type-qualified symbol name when available.
        if (!string.IsNullOrWhiteSpace(containingType))
        {
            names.Add(NormalizeComparableName($"{containingType}.{symbol.Name}"));
        }

        // Include the namespace-qualified metadata name when available.
        if (!string.IsNullOrWhiteSpace(containingNamespace))
        {
            names.Add(NormalizeComparableName($"{containingNamespace}.{symbol.MetadataName}"));
        }

        return names.Where(name => name.Length > 0).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> CreateCatalogNameTerms(ISymbol symbol)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCodeExploreTerms(terms, symbol.Name);
        AddCodeExploreTerms(terms, symbol.MetadataName);
        return terms.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> CreateCatalogSignatureTerms(
        ISymbol symbol,
        string kindName,
        string? containingType,
        string? containingNamespace)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCodeExploreTerms(terms, kindName);
        AddCodeExploreTerms(terms, symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
        AddCodeExploreTerms(terms, symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

        // Include containing-type terms as declaration context.
        if (!string.IsNullOrWhiteSpace(containingType))
        {
            AddCodeExploreTerms(terms, containingType);
        }

        // Include namespace terms when the declaration has a namespace.
        if (!string.IsNullOrWhiteSpace(containingNamespace))
        {
            AddCodeExploreTerms(terms, containingNamespace);
        }

        return terms.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> CreateCatalogContextTerms(
        string projectName,
        string relativePath)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCodeExploreTerms(terms, projectName);
        AddCodeExploreTerms(terms, relativePath);
        return terms.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> CreateCatalogReferencedTypeNames(
        SyntaxNode declaration)
    {
        // Select executable declaration roots for referenced-type evidence.
        IEnumerable<SyntaxNode> referenceRoots = declaration switch
        {
            BaseMethodDeclarationSyntax method => method.Body is not null
                ? [method.Body]
                : method.ExpressionBody is not null ? [method.ExpressionBody] : [],
            PropertyDeclarationSyntax property => property.Initializer is not null
                ? [property.Initializer]
                : property.ExpressionBody is not null ? [property.ExpressionBody] : [],
            VariableDeclaratorSyntax variable when variable.Initializer is not null => [variable.Initializer],
            _ => [],
        };
        var names = new HashSet<string>(StringComparer.Ordinal);

        // Collect type-name evidence from object construction syntax.
        foreach (var type in referenceRoots
            .SelectMany(root => root.DescendantNodesAndSelf())
            .OfType<ObjectCreationExpressionSyntax>()
            .Select(creation => creation.Type))
        {
            var name = type.DescendantNodesAndSelf()
                .OfType<SimpleNameSyntax>()
                .LastOrDefault()?.Identifier.ValueText;

            // Ignore construction types without a usable name.
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            names.Add(name);
        }

        return names.Order(StringComparer.Ordinal).ToArray();
    }

    private static CodeExploreQueryInterpretation RemoveRepositoryNameContextTerm(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreQueryInterpretation interpretation)
    {
        var repositoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(snapshot.RepositoryPath));
        var repositoryToken = NormalizeComparableName(repositoryName);

        // Remove repository-name noise only from sufficiently specific queries.
        if (repositoryToken.Length < 5
            || interpretation.Terms.Count <= 1
            || !interpretation.Terms.Contains(repositoryToken, StringComparer.OrdinalIgnoreCase))
        {
            return interpretation;
        }

        return interpretation with
        {
            Terms = interpretation.Terms
                .Where(term => !string.Equals(term, repositoryToken, StringComparison.OrdinalIgnoreCase))
                .ToArray(),
            IgnoredTerms = interpretation.IgnoredTerms
                .Append(repositoryToken)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
        };
    }

    private static CodeExploreQueryInterpretation ApplyNaturalLanguageRetrievalVocabularyPolicy(
        CodeExploreQueryInterpretation interpretation)
    {
        var ignoredRetrievalTerms = interpretation.Terms
            .Where(NaturalLanguageRetrievalStopWords.Contains)
            .ToArray();

        // Preserve interpretation when no retrieval terms need removal.
        if (ignoredRetrievalTerms.Length == 0)
        {
            return interpretation;
        }

        return interpretation with
        {
            Terms = interpretation.Terms
                .Where(term => !NaturalLanguageRetrievalStopWords.Contains(term))
                .ToArray(),
            IgnoredTerms = interpretation.IgnoredTerms
                .Concat(ignoredRetrievalTerms)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
        };
    }

    private CodeExploreRetrievedCandidate[] GetIndexedCodeExploreCandidates(
        CodeExploreCandidateIndex index,
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> allowedEntries,
        CodeExploreQueryInterpretation interpretation,
        NaturalLanguageNameSegmentEvidence nameSegmentEvidence,
        IReadOnlyList<string> toolCapabilityFamilies,
        CancellationToken cancellationToken)
    {
        var compositionEntries = new List<CodeExploreDeclarationCatalogEntry>();

        // Add tool composition context only when the query requests it.
        if (toolCapabilityFamilies.Count > 0 && HasToolCompositionContextIntent(interpretation))
        {
            // Include composition entries for the requested tool families.
            foreach (var entry in allowedEntries.Where(entry =>
                IsRequestedToolCompositionEntry(
                    entry,
                    interpretation,
                    toolCapabilityFamilies)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                compositionEntries.Add(entry);
            }
        }

        var paths = new List<CodeExplorePathRetrievalRequest>();

        // Retrieve declarations for each explicit C# path in the query.
        foreach (var path in interpretation.PathLikeSpans.Where(IsCSharpPathSpan))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matchedEntries = new List<CodeExploreDeclarationCatalogEntry>();

            // Collect declarations whose file paths match the explicit span.
            foreach (var entry in allowedEntries.Where(entry => PathSpanMatchesEntry(path, entry)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                matchedEntries.Add(entry);
            }

            paths.Add(new CodeExplorePathRetrievalRequest(
                NormalizeCodeExploreIndexPath(path),
                matchedEntries));
        }

        return CodeExploreCandidateRetriever.Retrieve(
            index,
            allowedEntries,
            new CodeExploreCandidateRetrievalRequest(
                interpretation.StableSymbolIds,
                interpretation.ExactIdentifiers
                    .Select(NormalizeComparableName)
                    .ToArray(),
                toolCapabilityFamilies,
                compositionEntries,
                interpretation.QualifiedNames,
                interpretation.Terms,
                nameSegmentEvidence.MatchesByIdentity.Keys.ToArray(),
                paths,
                interpretation.ExactIdentifiers
                    .Concat(interpretation.QualifiedNames)
                    .Select(NormalizeComparableName)
                    .ToArray()),
            _options,
            cancellationToken);
    }

    private static IEnumerable<string> GetCodeExploreToolFamilies(
        CodeExploreDeclarationCatalogEntry entry)
    {
        // Expose each indexed tool capability family for retrieval.
        foreach (var family in entry.ToolCapability.Families)
        {
            yield return family;
        }
    }

    private static CodeExploreRankedCandidate[] RankNaturalLanguageCandidates(
        IReadOnlyList<CodeExploreRetrievedCandidate> candidateEntries,
        CodeExploreCandidateIndex index,
        CodeExploreQueryInterpretation interpretation,
        NaturalLanguageNameSegmentEvidence nameSegmentEvidence,
        IReadOnlyList<string> requestedToolFamilies,
        IReadOnlyList<string> subjects,
        CodeExploreNaturalLanguageIntent intent,
        CancellationToken cancellationToken)
    {
        var usesSemanticToolProfile = UsesSemanticToolCapabilityProfile(interpretation, intent);
        var qualifiedMemberTerms = GetQualifiedMemberTerms(interpretation);
        var preliminary = new List<CodeExploreRankedCandidate>();

        // Rank each retrieved declaration against the interpreted query.
        foreach (var retrieved in candidateEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rank = RankNaturalLanguageCandidate(
                retrieved,
                interpretation,
                nameSegmentEvidence,
                subjects,
                intent,
                usesSemanticToolProfile,
                requestedToolFamilies,
                qualifiedMemberTerms,
                index.TermCounts,
                index.NameCounts,
                index.NameSegments.SegmentsByIdentity.Count);

            // Keep only candidates with usable query evidence.
            if (rank is not null)
            {
                preliminary.Add(rank);
            }
        }

        var productionCandidateCount = preliminary.Count(candidate => !candidate.Entry.IsTest);

        // Prefer production evidence unless the query asks for tests.
        if (!HasTestFocus(interpretation)
            && productionCandidateCount >= CodeExploreRelevancePolicy.MinimumProductionCandidatesForTestExclusion)
        {
            preliminary = [.. preliminary
                .Where(candidate => !candidate.Entry.IsTest
                    || HasExactCandidateReason(candidate.Reasons))];
        }

        // Add bounded same-file corroboration only after individual ranking and test exclusion.
        var fileConceptCounts = preliminary
            .GroupBy(candidate => candidate.Entry.FilePath, PathComparer)
            .ToDictionary(
                group => group.Key,
                group => group
                    .SelectMany(candidate => GetCodeExploreTermCoverage(
                        candidate.Entry.NameTerms,
                        interpretation.Terms))
                    .Select(coverage => coverage.CanonicalTerm)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count(),
                PathComparer);
        var maximumCoLocationBoost = intent == CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
            ? NaturalLanguageToolIntentCoLocationBoost
            : NaturalLanguageDefaultCoLocationBoost;
        return OrderNaturalLanguageCandidates(preliminary
            .Select(candidate => fileConceptCounts.GetValueOrDefault(candidate.Entry.FilePath) is var conceptCount
                && conceptCount > 1
                ? candidate with
                {
                    Reasons = candidate.Reasons | CodeExploreSelectionReason.CoLocated,
                    Score = candidate.Score + Math.Min(
                        maximumCoLocationBoost,
                        (conceptCount - 1) * NaturalLanguageCoLocationConceptBoost),
                }
                : candidate));
    }

    private static CodeExploreRankedCandidate[] OrderNaturalLanguageCandidates(
        IEnumerable<CodeExploreRankedCandidate> candidates)
    {
        // Keep pinned and exact evidence first, with stable source and identity ties.
        return
        [
            .. candidates
                .OrderByDescending(candidate => candidate.Reasons.HasFlag(CodeExploreSelectionReason.Pinned))
                .ThenByDescending(candidate => HasExactCandidateReason(candidate.Reasons))
                .ThenByDescending(candidate => candidate.Focus)
                .ThenByDescending(candidate => candidate.Score)
                .ThenByDescending(candidate => candidate.GraphMass)
                .ThenBy(candidate => candidate.Tier)
                .ThenBy(candidate => KindSortRank(candidate.Entry.Kind))
                .ThenBy(candidate => candidate.Entry.RelativeFilePath, PathComparer)
                .ThenBy(candidate => candidate.Entry.Range.StartLine)
                .ThenBy(candidate => candidate.Entry.Identity.Id, StringComparer.Ordinal),
        ];
    }

    private static CodeExploreRankedCandidate[] ApplyNaturalLanguageConceptReranking(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        CodeExploreQueryInterpretation interpretation)
    {
        var conceptGroups = interpretation.Terms
            .GroupBy(CanonicalCodeExploreTerm, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.ToArray())
            .ToArray();

        // Keep current ordering when the query has too few concept groups.
        if (conceptGroups.Length < 2)
        {
            return [.. ranked];
        }

        return OrderNaturalLanguageCandidates(ranked.Select(candidate =>
        {
            var conceptStrengths = conceptGroups
                .Select(group => group.Max(concept => Math.Max(
                    GetCatalogTermMatchStrength(candidate.Entry.NameTerms, concept),
                    GetDirectoryTermMatchStrength(candidate.Entry.RelativeFilePath, concept))))
                .Where(strength => strength > 0)
                .ToArray();
            var strongConceptCount = conceptStrengths.Count(CodeExploreRelevancePolicy.IsStrongConceptMatch);

            // Promote candidates supported by multiple strong query concepts.
            if (strongConceptCount >= 2)
            {
                return candidate with
                {
                    Tier = MinTier(candidate.Tier, CodeExploreCandidateTier.MultiTermStructural),
                    Reasons = candidate.Reasons | CodeExploreSelectionReason.MultiTerm,
                    Score = CodeExploreRelevancePolicy.ApplyMultiTermNameCorroboration(
                        candidate.Score,
                        conceptStrengths.Sum()),
                };
            }

            var hasDistinctiveExactMatch = interpretation.ExactIdentifiers
                .Select(NormalizeComparableName)
                .Any(identifier => IdentifierMatchesEntry(identifier, candidate.Entry));

            // Preserve candidates with distinctive exact-name evidence.
            if (hasDistinctiveExactMatch)
            {
                return candidate;
            }

            var hasCommonExactMatch = interpretation.Terms.Any(term =>
                string.Equals(
                    NormalizeComparableName(candidate.Entry.Name),
                    NormalizeComparableName(term),
                    StringComparison.OrdinalIgnoreCase));
            return candidate with
            {
                Score = CodeExploreRelevancePolicy.ApplySingleConceptDamping(
                    candidate.Score,
                    hasCommonExactMatch),
            };
        }));
    }

    private static double GetDirectoryTermMatchStrength(string relativeFilePath, string term)
    {
        var directory = Path.GetDirectoryName(relativeFilePath);

        // Do not score directory evidence when no directory is available.
        if (string.IsNullOrWhiteSpace(directory))
        {
            return 0;
        }

        var directoryTerms = directory
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeComparableName)
            .Where(segment => segment.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return GetCatalogTermMatchStrength(directoryTerms, term);
    }

    private static CodeExploreRankedCandidate[] ApplyNaturalLanguageRelativeFloor(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        IReadOnlyList<string> requestedToolFamilies)
    {
        // Keep small candidate sets intact for source backfill.
        if (ranked.Count <= CodeExploreRelevancePolicy.MinimumBackfillCandidateCount)
        {
            return [.. ranked];
        }

        var strongest = ranked.Max(candidate => candidate.Score);
        var relativeFloor = CodeExploreRelevancePolicy.CalculateRelativeScoreFloor(strongest);
        return
        [
            .. ranked
                .Select((candidate, index) => new { Candidate = candidate, Index = index })
                .Where(item => CodeExploreRelevancePolicy.ShouldRetainCandidate(
                    item.Index,
                    item.Candidate.Score,
                    relativeFloor,
                    IsProtectedNaturalLanguageCandidate(item.Candidate, requestedToolFamilies)))
                .Select(item => item.Candidate),
        ];
    }

    private static bool IsProtectedNaturalLanguageCandidate(
        CodeExploreRankedCandidate candidate,
        IReadOnlyList<string> requestedToolFamilies)
    {
        return HasExactCandidateReason(candidate.Reasons)
            || candidate.Focus >= ExecutionFocus.ConnectedMethod
            || ((IsSemanticToolDefinitionEntry(candidate.Entry)
                    || IsToolCompositionSurface(candidate.Entry))
                && requestedToolFamilies.Any(family =>
                    CandidateMatchesToolCapabilityFamily(candidate.Entry, family)));
    }

    private static CodeExploreRankedCandidate[] ApplyNaturalLanguageFileRelevanceGate(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        CodeExploreQueryInterpretation interpretation,
        IReadOnlyList<string> retrievalToolFamilies)
    {
        // Return no selected candidates when the ranking is empty.
        if (ranked.Count == 0)
        {
            return [];
        }

        var qualifiedMemberTerms = GetQualifiedMemberTerms(interpretation);
        var fileGroups = ranked
            .GroupBy(candidate => candidate.Entry.FilePath, PathComparer)
            .Select(group => new
            {
                Path = group.Key,
                Candidates = group.ToArray(),
                Best = group.First(),
                GraphMass = group.Sum(candidate => candidate.GraphMass),
                TermHits = CountNaturalLanguageFileTermHits(
                    group,
                    interpretation,
                    qualifiedMemberTerms),
                IsEntry = group.Any(candidate => candidate.IsGraphSeed),
                NamedPriority = group.Max(candidate => GetNaturalLanguageNamedPriority(
                    candidate,
                    interpretation,
                    retrievalToolFamilies)),
            })
            .ToArray();
        var maximumFileGraphMass = fileGroups
            .Select(group => group.GraphMass)
            .DefaultIfEmpty(0)
            .Max();
        var hasNamedFocus = fileGroups.Any(group => group.NamedPriority >= 3);
        var centralFiles = fileGroups
            .Where(group => group.GraphMass > 0 && group.TermHits >= 1)
            .OrderByDescending(group => group.GraphMass)
            .ThenByDescending(group => group.TermHits)
            .ThenBy(group => group.Path, PathComparer)
            .Take(CodeExploreRelevancePolicy.MaximumCentralGraphFiles)
            .Select(group => group.Path)
            .ToHashSet(PathComparer);
        var gatedFiles = maximumFileGraphMass <= 0
            ? fileGroups
            :
            [
                .. fileGroups.Where(group => group.NamedPriority > 0
                    || group.IsEntry
                    || centralFiles.Contains(group.Path)
                    || (!hasNamedFocus && group.TermHits >= 2)
                    || group.GraphMass
                        >= maximumFileGraphMass * CodeExploreRelevancePolicy.MinimumGraphMassRatio),
            ];
        var admittedFiles = gatedFiles.Length > 0 ? gatedFiles : [fileGroups[0]];
        return
        [
            .. admittedFiles
                .OrderByDescending(group => group.NamedPriority)
                .ThenByDescending(group => group.TermHits >= 2
                    && (group.IsEntry || centralFiles.Contains(group.Path)))
                .ThenBy(
                    group => group.GraphMass,
                    new DescendingGraphMassComparer(maximumFileGraphMass))
                .ThenByDescending(group => group.TermHits)
                .ThenBy(group => group.Best.Entry.IsTest)
                .ThenBy(group => group.Best.Entry.IsGenerated)
                .ThenByDescending(group => group.Best.Score)
                .ThenBy(group => group.Path, PathComparer)
                .SelectMany(group => group.Candidates),
        ];
    }

    private static int CountNaturalLanguageFileTermHits(
        IEnumerable<CodeExploreRankedCandidate> candidates,
        CodeExploreQueryInterpretation interpretation,
        IReadOnlySet<string> qualifiedMemberTerms)
    {
        // Capture file candidates and their exact qualified-name focus.
        var materialized = candidates.ToArray();
        var matchesQualifiedFocus = interpretation.QualifiedNames.Any(qualified =>
            materialized.Any(candidate => QualifiedNameMatchesEntry(qualified, candidate.Entry)));

        // Compare canonical query terms with candidate names and the file path.
        var candidateTerms = CreateCanonicalCodeExploreTermSet(
            materialized
                .Select(candidate => candidate.Entry.Name)
                .Prepend(materialized[0].Entry.RelativeFilePath));
        var queryTerms = interpretation.Terms
            .Where(term => matchesQualifiedFocus || !qualifiedMemberTerms.Contains(term))
            .ToArray();

        // Count distinct query terms supported by this file's evidence.
        return CreateCanonicalCodeExploreTermSet(queryTerms).Count(candidateTerms.Contains);
    }

    private static HashSet<string> GetQualifiedMemberTerms(
        CodeExploreQueryInterpretation interpretation)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Extract member terms from exact qualified identifiers.
        foreach (var identifier in interpretation.ExactIdentifiers)
        {
            var normalizedIdentifier = NormalizeComparableName(identifier);

            // Keep only identifiers that are members of qualified names.
            if (!interpretation.QualifiedNames.Any(qualified => qualified.EndsWith(
                "." + normalizedIdentifier,
                StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            AddCodeExploreTerms(terms, identifier);
        }

        return terms;
    }

    private async Task<CodeExploreRankedCandidate[]> ApplyGraphConnectivityAsync(
        WorkspaceId workspaceId,
        AdvancedSemanticSnapshot snapshot,
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> allowedEntries,
        CodeExploreQueryInterpretation interpretation,
        CodeExploreNaturalLanguageIntent intent,
        CancellationToken cancellationToken)
    {
        // Skip graph ranking when there are no candidates.
        if (ranked.Count == 0)
        {
            return [.. ranked];
        }

        var allowedById = allowedEntries
            .GroupBy(entry => entry.Identity.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var eligibleSeeds = ranked
            .Where(candidate => candidate.Tier <= CodeExploreCandidateTier.MultiTermStructural)
            .Select((candidate, rank) => new { Candidate = candidate, Rank = rank })
            .GroupBy(item => item.Candidate.Entry.Identity.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        var orderedSeeds = eligibleSeeds
            .Where(item => intent != CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
                || !IsPrivateImplementationHelper(item.Candidate.Entry)
                || HasExactCandidateReason(item.Candidate.Reasons))
            .OrderByDescending(item => HasExactCandidateReason(item.Candidate.Reasons))
            .ThenByDescending(item => item.Candidate.Focus >= ExecutionFocus.Operation)
            .ThenByDescending(item => IsNaturalLanguageGraphEntryCandidate(item.Candidate))
            .ThenBy(item => item.Candidate.IsFocusedNameMatch
                ? KindSortRank(item.Candidate.Entry.Kind)
                : 0)
            .ThenBy(item => item.Rank)
            .Select(item => item.Candidate);
        var seeds = PrioritizeDistinctOperations(orderedSeeds)
            .Take(Math.Min(CodeExploreRelevancePolicy.MaximumGraphEntryPoints, _options.MaximumNaturalLanguageGraphNodes))
            .ToArray();

        // Keep current rankings when no graph seeds qualify.
        if (seeds.Length == 0)
        {
            return [.. ranked];
        }

        var seedIds = seeds
            .Select(seed => seed.Entry.Identity.Id)
            .ToArray();
        var seedIdSet = seedIds.ToHashSet(StringComparer.Ordinal);
        var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var globallyDiscovered = seedIds.ToHashSet(StringComparer.Ordinal);
        var perRootNodeLimit = (int)Math.Ceiling(
            _options.MaximumNaturalLanguageGraphNodes / (double)seedIds.Length);
        var baseRootEdgeLimit = _options.MaximumNaturalLanguageGraphEdges / seedIds.Length;
        var extraRootEdges = _options.MaximumNaturalLanguageGraphEdges % seedIds.Length;
        var rootEdgeLimits = seedIds
            .Select((identity, index) => new
            {
                Identity = identity,
                Limit = baseRootEdgeLimit + (index < extraRootEdges ? 1 : 0),
            })
            .ToDictionary(item => item.Identity, item => item.Limit, StringComparer.Ordinal);
        var rootEdgeCounts = seedIds.ToDictionary(identity => identity, _ => 0, StringComparer.Ordinal);
        var frontiers = seedIds.ToDictionary(
            identity => identity,
            identity => new Queue<(string Identity, int Depth)>([(identity, 0)]),
            StringComparer.Ordinal);
        var discoveredByRoot = seedIds.ToDictionary(
            identity => identity,
            identity => new HashSet<string>(StringComparer.Ordinal) { identity },
            StringComparer.Ordinal);

        // Create an adjacency set for each graph seed.
        foreach (var seedId in seedIds)
        {
            adjacency.Add(seedId, new HashSet<string>(StringComparer.Ordinal));
        }

        // Expand roots round-robin with bounded concurrency and independent per-root admission shares.
        var remainingExpansionBudget = Math.Max(
            seedIds.Length,
            _options.MaximumNaturalLanguageGraphNodes);

        // Expand active root frontiers while shared search capacity remains.
        while (remainingExpansionBudget > 0
            && frontiers.Values.Any(frontier => frontier.Count > 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frontierItems = seedIds
                .Where(rootId => frontiers[rootId].Count > 0)
                .Select(rootId => new
                {
                    RootId = rootId,
                    Current = frontiers[rootId].Dequeue(),
                })
                .Where(item => item.Current.Depth < _options.MaximumNaturalLanguageGraphDepth)
                .Take(remainingExpansionBudget)
                .ToArray();
            remainingExpansionBudget -= frontierItems.Length;

            // Bound concurrent neighbor expansion by the configured chunk size.
            foreach (var chunk in frontierItems.Chunk(_options.MaximumNaturalLanguageGraphConcurrency))
            {
                var expanded = await Task.WhenAll(chunk.Select(async item => new
                {
                    item.RootId,
                    item.Current,
                    ConnectedIds = await GetNaturalLanguageConnectedSymbolIdsAsync(
                        workspaceId,
                        snapshot,
                        item.Current.Identity,
                        allowedById,
                        cancellationToken),
                }));

                // Apply completed neighbor expansions in the admitted batch.
                foreach (var item in expanded)
                {
                    var rootDiscovered = discoveredByRoot[item.RootId];

                    // Skip roots that already used their edge share.
                    if (rootEdgeCounts[item.RootId] >= rootEdgeLimits[item.RootId])
                    {
                        continue;
                    }

                    // Admit neighbors within both root and query budgets.
                    foreach (var connectedId in item.ConnectedIds)
                    {
                        // Keep each root within its independent node share.
                        if (!rootDiscovered.Contains(connectedId)
                            && rootDiscovered.Count >= perRootNodeLimit)
                        {
                            continue;
                        }

                        // Keep total discovered nodes within the query limit.
                        if (!globallyDiscovered.Contains(connectedId)
                            && globallyDiscovered.Count >= _options.MaximumNaturalLanguageGraphNodes)
                        {
                            continue;
                        }

                        // Charge the root budget only for new graph edges.
                        if (AddNaturalLanguageGraphEdge(adjacency, item.Current.Identity, connectedId))
                        {
                            rootEdgeCounts[item.RootId]++;
                        }

                        _ = globallyDiscovered.Add(connectedId);

                        // Queue newly discovered neighbors for this root.
                        if (rootDiscovered.Add(connectedId))
                        {
                            frontiers[item.RootId].Enqueue((connectedId, item.Current.Depth + 1));
                        }

                        // Stop this root when its edge share is exhausted.
                        if (rootEdgeCounts[item.RootId] >= rootEdgeLimits[item.RootId])
                        {
                            break;
                        }
                    }
                }
            }
        }

        // Rank the completed bounded graph before boosting existing candidates or admitting connected declarations.
        var graphMass = CalculateNaturalLanguageGraphMass(adjacency, seeds);
        var usageConnectedIds = adjacency
            .Where(item => item.Value.Count > 0)
            .Select(item => item.Key)
            .ToHashSet(StringComparer.Ordinal);
        var boosted = BoostGraphConnectedCandidates(
            ranked,
            graphMass,
            seedIdSet,
            usageConnectedIds,
            allowedById,
            interpretation);

        // Reserve only the strongest subject helper directly connected to an operation in each file.
        var operationNeighbors = seeds
            .Where(seed => seed.Focus >= ExecutionFocus.Operation)
            .SelectMany(seed => adjacency[seed.Entry.Identity.Id])
            .ToHashSet(StringComparer.Ordinal);

        // Keep current rankings when no operation neighbors were found.
        if (operationNeighbors.Count == 0)
        {
            return boosted;
        }

        var protectedFiles = new HashSet<string>(PathComparer);

        // Retain representative operation neighbors across distinct files.
        for (var index = 0; index < boosted.Length; index++)
        {
            var candidate = boosted[index];

            // Mark the first relevant operation neighbor from each file.
            if (candidate.Focus is ExecutionFocus.SubjectMethod or ExecutionFocus.SupportingMethod
                && operationNeighbors.Contains(candidate.Entry.Identity.Id)
                && protectedFiles.Add(candidate.Entry.FilePath))
            {
                boosted[index] = candidate with { Focus = ExecutionFocus.ConnectedMethod };
            }
        }

        return boosted;
    }

    private async Task<IReadOnlyList<string>> GetNaturalLanguageConnectedSymbolIdsAsync(
        WorkspaceId workspaceId,
        AdvancedSemanticSnapshot snapshot,
        string identity,
        IReadOnlyDictionary<string, CodeExploreDeclarationCatalogEntry[]> allowedById,
        CancellationToken cancellationToken)
    {
        var engine = _registry.GetEngine(workspaceId);
        EnsureCurrent(engine, snapshot.Generation);
        var catalogKey = CreateCodeExploreCatalogKey(workspaceId, snapshot);
        var cacheKey = $"{catalogKey}:{identity}";
        IReadOnlyList<string>? cachedResult = null;
        SharedCodeExploreBuild<IReadOnlyList<string>>? build = null;
        lock (_catalogGate)
        {
            ThrowIfSupersededCodeExploreGeneration(workspaceId.Value, snapshot.Generation);

            // Reuse completed neighbor evidence for this graph cache key.
            if (_naturalLanguageGraphNeighbors.TryGetValue(cacheKey, out var cached))
            {
                cachedResult = cached;
            }

            // Join or create shared work for uncached neighbors.
            else
            {
                // Start graph work only when no shared build is registered.
                if (!_naturalLanguageGraphBuilds.TryGetValue(cacheKey, out build))
                {
                    var buildCancellation = new CancellationTokenSource();
                    var buildTask = engine.RunSnapshotOperationAsync(
                        snapshot.SourceSolution,
                        token => BuildNaturalLanguageConnectedSymbolIdsAsync(snapshot, identity, token),
                        buildCancellation.Token);
                    build = new SharedCodeExploreBuild<IReadOnlyList<string>>(
                        workspaceId.Value,
                        snapshot.Generation,
                        buildCancellation,
                        buildTask);
                    _naturalLanguageGraphBuilds.Add(cacheKey, build);
                    _ = CompleteNaturalLanguageGraphBuildAsync(catalogKey, cacheKey, build, engine);
                }

                build.WaiterCount++;
            }
        }

        // Filter cached neighbors through the current allowed declaration set.
        if (cachedResult is not null)
        {
            return cachedResult.Where(allowedById.ContainsKey).ToArray();
        }

        IReadOnlyList<string> rawResult;
        try
        {
            rawResult = await build!.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            ReleaseNaturalLanguageGraphBuildWaiter(cacheKey, build!);
        }

        return rawResult.Where(allowedById.ContainsKey).ToArray();
    }

    private async Task CompleteNaturalLanguageGraphBuildAsync(
        string catalogKey,
        string cacheKey,
        SharedCodeExploreBuild<IReadOnlyList<string>> build,
        SemanticEngine engine)
    {
        IReadOnlyList<string> rawResult;
        try
        {
#pragma warning disable VSTHRD003 // This service created and separately observes the shared single-flight task.
            rawResult = await build.Task;
#pragma warning restore VSTHRD003
        }
        catch
        {
            lock (_catalogGate)
            {
                RemoveMatchingBuild(_naturalLanguageGraphBuilds, cacheKey, build);
            }

            build.DisposeCancellation();
            return;
        }

        lock (_catalogGate)
        {
            RemoveMatchingBuild(_naturalLanguageGraphBuilds, cacheKey, build);

            // Cache neighbors only while their generation and catalog are current.
            if (engine.IsCurrentGeneration(build.Generation)
                && _latestCodeExploreCatalogGenerations.TryGetValue(build.WorkspaceId, out var latestGeneration)
                && latestGeneration == build.Generation
                && _codeExploreCatalogs.ContainsKey(catalogKey))
            {
                _naturalLanguageGraphNeighbors[cacheKey] = rawResult;
            }
        }

        build.DisposeCancellation();
    }

    private void ReleaseNaturalLanguageGraphBuildWaiter(
        string key,
        SharedCodeExploreBuild<IReadOnlyList<string>> build)
    {
        var cancel = false;
        lock (_catalogGate)
        {
            // Release a waiter only from the registered graph build instance.
            if (_naturalLanguageGraphBuilds.TryGetValue(key, out var current)
                && ReferenceEquals(current, build))
            {
                build.WaiterCount--;

                // Cancel unfinished graph work when its final waiter leaves.
                if (build.WaiterCount == 0 && !build.Task.IsCompleted)
                {
                    _naturalLanguageGraphBuilds.Remove(key);
                    cancel = true;
                }
            }
        }

        // Cancel unobserved graph work after releasing the catalog gate.
        if (cancel)
        {
            build.Cancel();
        }
    }

    private async Task<IReadOnlyList<string>> BuildNaturalLanguageConnectedSymbolIdsAsync(
        AdvancedSemanticSnapshot snapshot,
        string identity,
        CancellationToken cancellationToken)
    {
        var groups = await ResolveSymbolGroupsInSnapshotAsync(
            snapshot,
            identity,
            [],
            cancellationToken);
        var connectedIds = new HashSet<string>(StringComparer.Ordinal);

        // Expand distinct resolved symbols in stable identity order.
        foreach (var symbol in groups.SelectMany(group => group.Symbols)
            .Distinct(SymbolEqualityComparer.Default)
            .OrderBy(symbol => CreateIdentity(symbol).Id, StringComparer.Ordinal))
        {
            // Collect compiler-known connections for this resolved symbol.
            foreach (var connected in await FindNaturalLanguageConnectedSymbolsAsync(
                snapshot,
                symbol,
                cancellationToken))
            {
                var connectedId = CreateIdentity(connected).Id;

                // Exclude the root identity from its own neighbor list.
                if (!string.Equals(identity, connectedId, StringComparison.Ordinal))
                {
                    _ = connectedIds.Add(connectedId);
                }
            }
        }

        var result = connectedIds.Order(StringComparer.Ordinal).ToArray();
        return result;
    }

    private static bool AddNaturalLanguageGraphEdge(
        Dictionary<string, HashSet<string>> adjacency,
        string left,
        string right)
    {
        // Create the left endpoint's neighbor set when first needed.
        if (!adjacency.TryGetValue(left, out var leftNeighbors))
        {
            leftNeighbors = new HashSet<string>(StringComparer.Ordinal);
            adjacency.Add(left, leftNeighbors);
        }

        // Create the right endpoint's neighbor set when first needed.
        if (!adjacency.TryGetValue(right, out var rightNeighbors))
        {
            rightNeighbors = new HashSet<string>(StringComparer.Ordinal);
            adjacency.Add(right, rightNeighbors);
        }

        var added = leftNeighbors.Add(right);
        _ = rightNeighbors.Add(left);
        return added;
    }

    private static IReadOnlyDictionary<string, double> CalculateNaturalLanguageGraphMass(
        IReadOnlyDictionary<string, HashSet<string>> adjacency,
        IReadOnlyList<CodeExploreRankedCandidate> seeds)
    {
        // Return no graph weights without adjacency or seed evidence.
        if (adjacency.Count == 0 || seeds.Count == 0)
        {
            return new Dictionary<string, double>(StringComparer.Ordinal);
        }

        var restartWeight = 1.0 / seeds.Count;
        var restart = seeds.ToDictionary(
            seed => seed.Entry.Identity.Id,
            _ => restartWeight,
            StringComparer.Ordinal);
        var mass = adjacency.Keys.ToDictionary(
            id => id,
            id => restart.GetValueOrDefault(id),
            StringComparer.Ordinal);

        // Run the fixed number of restart-weighted graph iterations.
        for (var iteration = 0; iteration < CodeExploreRelevancePolicy.GraphWalkIterations; iteration++)
        {
            var next = adjacency.Keys.ToDictionary(
                id => id,
                id => CodeExploreRelevancePolicy.GraphRestartProbability * restart.GetValueOrDefault(id),
                StringComparer.Ordinal);

            // Transfer current graph mass into the next iteration.
            foreach ((var id, var currentMass) in mass)
            {
                // Keep graph mass at nodes that have no neighbors.
                if (!adjacency.TryGetValue(id, out var neighbors) || neighbors.Count == 0)
                {
                    next[id] = next.GetValueOrDefault(id)
                        + ((1 - CodeExploreRelevancePolicy.GraphRestartProbability) * currentMass);

                    continue;
                }

                var contribution = (1 - CodeExploreRelevancePolicy.GraphRestartProbability)
                    * currentMass
                    / neighbors.Count;

                // Distribute this node's contribution across its neighbors.
                foreach (var neighbor in neighbors)
                {
                    next[neighbor] = next.GetValueOrDefault(neighbor) + contribution;
                }
            }

            mass = next;
        }

        return mass;
    }

    private async Task<IReadOnlyList<ISymbol>> FindNaturalLanguageConnectedSymbolsAsync(
        AdvancedSemanticSnapshot snapshot,
        ISymbol symbol,
        CancellationToken cancellationToken)
    {
        var connected = new List<ISymbol>();

        // Connect methods through calls and compiler-known implementations.
        if (symbol is IMethodSymbol method)
        {
            var outgoing = await FindOutgoingAsync(method, snapshot.Solution, cancellationToken);
            connected.AddRange(outgoing.Select(edge => edge.Callee.OriginalDefinition));
            var callers = await SymbolFinder.FindCallersAsync(
                method,
                snapshot.Solution,
                cancellationToken);
            connected.AddRange(callers.Select(caller => caller.CallingSymbol.OriginalDefinition));
            var implementations = await SymbolFinder.FindImplementationsAsync(
                method,
                snapshot.Solution,
                cancellationToken: cancellationToken);
            connected.AddRange(implementations.Select(item => item.OriginalDefinition));
            var overrides = await SymbolFinder.FindOverridesAsync(
                method,
                snapshot.Solution,
                cancellationToken: cancellationToken);
            connected.AddRange(overrides.Select(item => item.OriginalDefinition));
        }

        // Use implementation and reference evidence for non-method symbols.
        else
        {
            // Include compiler-known implementations of type symbols.
            if (symbol is INamedTypeSymbol)
            {
                var implementations = await SymbolFinder.FindImplementationsAsync(
                    symbol,
                    snapshot.Solution,
                    cancellationToken: cancellationToken);
                connected.AddRange(implementations.Select(item => item.OriginalDefinition));
            }

            var references = await SymbolFinder.FindReferencesAsync(
                symbol,
                snapshot.Solution,
                cancellationToken);

            // Inspect bounded source references in stable location order.
            foreach (var reference in references
                .SelectMany(item => item.Locations)
                .OrderBy(item => item.Document.FilePath, PathComparer)
                .ThenBy(item => item.Location.SourceSpan.Start)
                .Take(_options.MaximumNaturalLanguageGraphReferenceLocations))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var semanticModel = await reference.Document.GetSemanticModelAsync(cancellationToken);
                var referencingSymbol = semanticModel?.GetEnclosingSymbol(
                    reference.Location.SourceSpan.Start,
                    cancellationToken);

                // Retain the enclosing symbol when a reference can be resolved.
                if (referencingSymbol is not null)
                {
                    connected.Add(referencingSymbol.OriginalDefinition);
                }
            }
        }

        return
        [
            .. connected
                .Where(item => item.Locations.Any(location => location.IsInSource))
                .Distinct(SymbolEqualityComparer.Default)
                .OrderBy(item => CreateIdentity(item).Id, StringComparer.Ordinal),
        ];
    }

    private static CodeExploreRankedCandidate[] BoostGraphConnectedCandidates(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        IReadOnlyDictionary<string, double> graphMass,
        IReadOnlySet<string> seedIds,
        IReadOnlySet<string> usageConnectedIds,
        IReadOnlyDictionary<string, CodeExploreDeclarationCatalogEntry[]> allowedById,
        CodeExploreQueryInterpretation interpretation)
    {
        // Apply only non-graph ranking when graph mass is unavailable.
        if (graphMass.Count == 0)
        {
            return
            [
                .. ranked.Select(candidate => candidate with
                {
                    Score = IsWeakLowSignalCandidate(
                        candidate.Entry,
                        candidate.CoveredTermCount,
                        candidate.Reasons)
                        ? CodeExploreRelevancePolicy.ApplyIsolatedWeakKindPenalty(candidate.Score)
                        : candidate.Score,
                    IsGraphSeed = seedIds.Contains(candidate.Entry.Identity.Id),
                }),
            ];
        }

        var hasTestFocus = HasTestFocus(interpretation);
        var hasGeneratedFocus = HasGeneratedFocus(interpretation);
        var maximumConnectedMass = graphMass
            .Where(item => !seedIds.Contains(item.Key)
                && allowedById.ContainsKey(item.Key))
            .SelectMany(item => allowedById[item.Key].Select(entry =>
                CalculateDistributedNaturalLanguageGraphMass(
                    item.Value,
                    entry,
                    allowedById[item.Key],
                    hasTestFocus,
                    hasGeneratedFocus)))
            .DefaultIfEmpty(0)
            .Max();
        var expanded = ranked.Select(candidate =>
        {
            var identity = candidate.Entry.Identity.Id;
            var hasUsageEdge = usageConnectedIds.Contains(identity);
            var candidateGraphMass = CalculateDistributedNaturalLanguageGraphMass(
                graphMass.GetValueOrDefault(candidate.Entry.Identity.Id),
                candidate.Entry,
                allowedById.GetValueOrDefault(identity) ?? [candidate.Entry],
                hasTestFocus,
                hasGeneratedFocus);

            // Preserve seeds and candidates without positive connected graph mass.
            if (candidateGraphMass <= 0
                || seedIds.Contains(candidate.Entry.Identity.Id))
            {
                return candidate with
                {
                    Score = !hasUsageEdge && IsWeakLowSignalCandidate(
                        candidate.Entry,
                        candidate.CoveredTermCount,
                        candidate.Reasons)
                        ? CodeExploreRelevancePolicy.ApplyIsolatedWeakKindPenalty(candidate.Score)
                        : candidate.Score,
                    GraphMass = candidateGraphMass,
                    IsGraphSeed = seedIds.Contains(candidate.Entry.Identity.Id),
                };
            }

            var reasons = (candidate.Reasons | CodeExploreSelectionReason.GraphConnected) & ~CodeExploreSelectionReason.Peripheral;
            return candidate with
            {
                Tier = MinTier(candidate.Tier, CodeExploreCandidateTier.GraphConnected),
                Reasons = reasons,
                Score = candidate.Score + CodeExploreRelevancePolicy.CalculateGraphBoost(
                    candidateGraphMass,
                    maximumConnectedMass,
                    NaturalLanguageDefaultGraphBoost),
                GraphMass = candidateGraphMass,
            };
        }).ToList();
        var rankedIds = ranked
            .Select(candidate => candidate.Entry.Identity.Id)
            .ToHashSet(StringComparer.Ordinal);

        // Add connected identities not already present in the ranked list.
        foreach ((var identity, var rawMass) in graphMass
            .Where(item => !seedIds.Contains(item.Key) && !rankedIds.Contains(item.Key))
            .OrderByDescending(item => item.Value)
            .ThenBy(item => item.Key, StringComparer.Ordinal))
        {
            // Skip graph identities without positive mass or allowed declarations.
            if (maximumConnectedMass <= 0
                || !allowedById.TryGetValue(identity, out var entries))
            {
                continue;
            }

            // Distribute graph evidence among the identity's allowed declarations.
            foreach (var entry in entries)
            {
                var mass = CalculateDistributedNaturalLanguageGraphMass(
                    rawMass,
                    entry,
                    entries,
                    hasTestFocus,
                    hasGeneratedFocus);
                var graphScore = CodeExploreRelevancePolicy.CalculateGraphBoost(
                    mass,
                    maximumConnectedMass,
                    NaturalLanguageDefaultGraphBoost);
                expanded.Add(new CodeExploreRankedCandidate(
                    entry,
                    CodeExploreCandidateTier.GraphConnected,
                    CodeExploreSelectionReason.GraphConnected,
                    graphScore,
                    0,
                    CreateAmbiguityKey(entry),
                    mass));
            }
        }

        return OrderNaturalLanguageCandidates(expanded);
    }

    private static double CalculateDistributedNaturalLanguageGraphMass(
        double identityMass,
        CodeExploreDeclarationCatalogEntry entry,
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> identityEntries,
        bool hasTestFocus,
        bool hasGeneratedFocus)
    {
        // Do not distribute absent graph mass.
        if (identityMass <= 0)
        {
            return 0;
        }

        var entryWeight = CodeExploreRelevancePolicy.ApplyGraphClassificationMultiplier(
            1,
            entry.IsTest,
            entry.IsGenerated,
            hasTestFocus,
            hasGeneratedFocus);
        var totalWeight = identityEntries.Sum(candidate =>
            CodeExploreRelevancePolicy.ApplyGraphClassificationMultiplier(
                1,
                candidate.IsTest,
                candidate.IsGenerated,
                hasTestFocus,
                hasGeneratedFocus));
        return totalWeight <= 0 ? 0 : identityMass * entryWeight / totalWeight;
    }

    private static CodeExploreRankedCandidate[] SelectNaturalLanguageCandidates(
        IReadOnlyList<CodeExploreRankedCandidate> rankedByIdentity,
        IReadOnlySet<string> alreadySelectedIds,
        int maximumCandidates,
        int maximumFiles,
        CodeExploreQueryInterpretation interpretation,
        CodeExploreNaturalLanguageIntent intent,
        IReadOnlyList<string> requestedToolFamilies,
        List<string> omissions)
    {
        // Return no candidates when selection capacity is zero.
        if (maximumCandidates <= 0)
        {
            return [];
        }

        // Use relationship-aware selection for flow and impact queries.
        if (intent is CodeExploreNaturalLanguageIntent.Flow
            or CodeExploreNaturalLanguageIntent.Impact)
        {
            return SelectRelationshipNaturalLanguageCandidates(
                rankedByIdentity,
                alreadySelectedIds,
                maximumCandidates,
                interpretation,
                intent,
                requestedToolFamilies);
        }

        // Use direct ranking when the intent does not require diversity.
        if (!RequiresNaturalLanguageDiversity(intent))
        {
            return
            [
                .. rankedByIdentity
                    .Where(candidate => !alreadySelectedIds.Contains(candidate.Entry.Identity.Id))
                    .Take(maximumCandidates),
            ];
        }

        var selected = new List<CodeExploreRankedCandidate>();
        var selectedIds = alreadySelectedIds.ToHashSet(StringComparer.Ordinal);
        var fileCounts = new Dictionary<string, int>(PathComparer);
        var typeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var cappedCandidates = 0;
        var usesToolCapabilityProfile = UsesSemanticToolCapabilityProfile(interpretation, intent);
        var representedFiles = new HashSet<string>(PathComparer);

        // Preserve exact candidate evidence before applying broader diversity.
        foreach (var candidate in rankedByIdentity.Where(candidate => HasExactCandidateReason(candidate.Reasons)))
        {
            // Stop exact selection when the candidate budget is full.
            if (selected.Count >= maximumCandidates)
            {
                break;
            }

            // Do not select an exact identity more than once.
            if (selectedIds.Contains(candidate.Entry.Identity.Id))
            {
                continue;
            }

            TrackNaturalLanguageCandidate(candidate, fileCounts, typeCounts);
            AddNaturalLanguageCandidate(selected, selectedIds, candidate);
            _ = representedFiles.Add(candidate.Entry.FilePath);
        }

        ReserveToolCapabilityContextCandidates(
            rankedByIdentity,
            interpretation,
            requestedToolFamilies,
            maximumCandidates,
            selected,
            selectedIds,
            representedFiles,
            fileCounts,
            typeCounts);

        // Restore operation priority after grouping by file for behavioral questions without a route.
        var named = rankedByIdentity.Where(IsNamedNaturalLanguageCandidate);

        // Prefer distinct operations for survey queries with operation evidence.
        if (intent == CodeExploreNaturalLanguageIntent.Survey && rankedByIdentity.Any(candidate => candidate.Focus >= ExecutionFocus.Operation))
        {
            named = PrioritizeDistinctOperations(named.OrderByDescending(candidate => candidate.Focus));
        }

        // Admit named candidates in their selected priority order.
        foreach (var candidate in named)
        {
            // Stop named-candidate selection at the requested limit.
            if (selected.Count >= maximumCandidates)
            {
                break;
            }

            // Skip named candidates already present in the selection.
            if (selectedIds.Contains(candidate.Entry.Identity.Id))
            {
                continue;
            }

            // Reserve tool-family slots instead of adding weak helper matches.
            if (usesToolCapabilityProfile
                && !HasExactCandidateReason(candidate.Reasons)
                && (IsPrivateImplementationHelper(candidate.Entry)
                    || IsSemanticToolFamilySpecificEntry(candidate.Entry)
                    || requestedToolFamilies.Any(family =>
                        CandidateMatchesToolCapabilityFamily(candidate.Entry, family))))
            {
                continue;
            }

            // Apply diversity limits to candidates without exact evidence.
            if (!HasExactCandidateReason(candidate.Reasons)
                && !TryAdmitNaturalLanguageCandidate(candidate, intent, fileCounts, typeCounts))
            {
                cappedCandidates++;
                continue;
            }

            // Track exact matches that bypass ordinary diversity admission.
            if (HasExactCandidateReason(candidate.Reasons))
            {
                TrackNaturalLanguageCandidate(candidate, fileCounts, typeCounts);
            }

            AddNaturalLanguageCandidate(selected, selectedIds, candidate);
            _ = representedFiles.Add(candidate.Entry.FilePath);
        }

        // Reserve representative evidence for each requested tool family.
        foreach (var family in requestedToolFamilies)
        {
            // Stop before selecting families beyond candidate capacity.
            if (selected.Count >= maximumCandidates)
            {
                break;
            }

            var candidate = SelectToolCapabilityFamilyCandidate(
                rankedByIdentity,
                selectedIds,
                family,
                fileCounts,
                typeCounts);

            // Retain the selected family representative when available.
            if (candidate is not null)
            {
                AddNaturalLanguageCandidate(selected, selectedIds, candidate);
            }

            // Stop after a family representative fills the final slot.
            if (selected.Count >= maximumCandidates)
            {
                break;
            }
        }

        // Reserve survey breadth across files before filling remaining slots in ranked order.
        if (intent == CodeExploreNaturalLanguageIntent.Survey
            && selected.Count < maximumCandidates)
        {
            var maximumRepresentedFiles = Math.Min(maximumFiles, maximumCandidates);

            // Broaden the selection with evidence from distinct files.
            foreach (var candidate in rankedByIdentity)
            {
                // Stop when candidate or represented-file capacity is full.
                if (selected.Count >= maximumCandidates
                    || representedFiles.Count >= maximumRepresentedFiles)
                {
                    break;
                }

                // Admit only new identities and files within diversity limits.
                if (selectedIds.Contains(candidate.Entry.Identity.Id)
                    || representedFiles.Contains(candidate.Entry.FilePath)
                    || !TryAdmitNaturalLanguageCandidate(candidate, intent, fileCounts, typeCounts))
                {
                    continue;
                }

                AddNaturalLanguageCandidate(selected, selectedIds, candidate);
                _ = representedFiles.Add(candidate.Entry.FilePath);
            }
        }

        // Fill remaining slots from the ranked candidate list.
        foreach (var candidate in rankedByIdentity)
        {
            // Stop backfill when candidate capacity is full.
            if (selected.Count >= maximumCandidates)
            {
                break;
            }

            // Skip identities already retained by an earlier selection phase.
            if (selectedIds.Contains(candidate.Entry.Identity.Id))
            {
                continue;
            }

            // Exclude unsuitable helper evidence from tool capability backfill.
            if (usesToolCapabilityProfile
                && !HasExactCandidateReason(candidate.Reasons)
                && ShouldSkipToolCapabilityBackfill(candidate, requestedToolFamilies))
            {
                continue;
            }

            // Record backfill candidates excluded by diversity limits.
            if (!TryAdmitNaturalLanguageCandidate(candidate, intent, fileCounts, typeCounts))
            {
                cappedCandidates++;
                continue;
            }

            AddNaturalLanguageCandidate(selected, selectedIds, candidate);
            _ = representedFiles.Add(candidate.Entry.FilePath);
        }

        // Keep bounded leading candidates when diversity admission selected none.
        if (selected.Count == 0)
        {
            selected.AddRange(rankedByIdentity
                .Where(candidate => !alreadySelectedIds.Contains(candidate.Entry.Identity.Id))
                .Take(maximumCandidates));
        }

        // Disclose candidates excluded by diversity limits.
        if (cappedCandidates > 0)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                $"Natural-language diversity capped {cappedCandidates} same-file or same-type candidate(s) so one implementation cluster could not consume all selected anchors."));
        }

        return [.. selected];
    }

    private static void ReserveToolCapabilityContextCandidates(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        CodeExploreQueryInterpretation interpretation,
        IReadOnlyList<string> requestedToolFamilies,
        int maximumCandidates,
        List<CodeExploreRankedCandidate> selected,
        HashSet<string> selectedIds,
        HashSet<string> representedFiles,
        Dictionary<string, int> fileCounts,
        Dictionary<string, int> typeCounts)
    {
        // Skip capability context when no tool family was requested.
        if (requestedToolFamilies.Count == 0)
        {
            return;
        }

        var hasLifecycleIntent = HasToolLifecycleIntent(interpretation);
        var candidates = new[]
        {
            hasLifecycleIntent
                ? ranked.FirstOrDefault(candidate =>
                    !selectedIds.Contains(candidate.Entry.Identity.Id)
                    && (IsSemanticToolTypeEntry(candidate.Entry)
                        || IsSemanticToolDefinitionEntry(candidate.Entry))
                    && requestedToolFamilies.Any(family =>
                        CandidateMatchesToolCapabilityFamily(candidate.Entry, family)))
                : null,
            ranked.FirstOrDefault(candidate =>
                !selectedIds.Contains(candidate.Entry.Identity.Id)
                && !representedFiles.Contains(candidate.Entry.FilePath)
                && IsRequestedToolCompositionEntry(
                    candidate.Entry,
                    interpretation,
                    requestedToolFamilies)),
        };

        // Retain available capability context candidates within the selection limit.
        foreach (var candidate in candidates.OfType<CodeExploreRankedCandidate>())
        {
            // Skip duplicate representatives and respect selection capacity.
            if (selected.Count >= maximumCandidates || !selectedIds.Add(candidate.Entry.Identity.Id))
            {
                continue;
            }

            TrackNaturalLanguageCandidate(candidate, fileCounts, typeCounts);
            selected.Add(candidate);
            _ = representedFiles.Add(candidate.Entry.FilePath);
        }
    }

    private static IEnumerable<CodeExploreRankedCandidate> PrioritizeDistinctOperations(
        IEnumerable<CodeExploreRankedCandidate> ranked)
    {
        // Additional overloads must not displace a different operation along the requested route.
        var seen = new HashSet<(string Project, string? Owner, string Name)>();
        var overloads = new List<CodeExploreRankedCandidate>();

        // Separate distinct operations from repeated overload candidates.
        foreach (var candidate in ranked)
        {
            var entry = candidate.Entry;

            // Defer repeated overloads so distinct operations appear first.
            if (candidate.Focus >= ExecutionFocus.Operation
                && !HasExactCandidateReason(candidate.Reasons)
                && !seen.Add((entry.ProjectName, entry.ContainingType, entry.Name)))
            {
                overloads.Add(candidate);
                continue;
            }

            yield return candidate;
        }

        // Keep overloads available if no other method can fill the remaining slots.
        foreach (var overload in overloads)
        {
            yield return overload;
        }
    }

    private static CodeExploreRankedCandidate[] SelectRelationshipNaturalLanguageCandidates(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        IReadOnlySet<string> alreadySelectedIds,
        int maximumCandidates,
        CodeExploreQueryInterpretation interpretation,
        CodeExploreNaturalLanguageIntent intent,
        IReadOnlyList<string> requestedToolFamilies)
    {
        var selected = new List<CodeExploreRankedCandidate>();
        var selectedIds = alreadySelectedIds.ToHashSet(StringComparer.Ordinal);
        var representedFiles = new HashSet<string>(PathComparer);
        var fileCounts = new Dictionary<string, int>(PathComparer);
        var typeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Preserve explicit endpoints first. File diversity must not displace a second operation
        // in the same file, nor force unrelated term matches into a complete pair.
        if (intent == CodeExploreNaturalLanguageIntent.Flow && ranked.Any(candidate => candidate.Focus >= ExecutionFocus.Operation))
        {
            AddCandidates(ranked.Where(candidate => HasExactCandidateReason(candidate.Reasons)), false, maximumCandidates);
            AddCandidates(
                PrioritizeDistinctOperations(ranked.Where(candidate => candidate.Focus >= ExecutionFocus.Operation)
                    .OrderByDescending(candidate => candidate.Focus)),
                requireNewFile: false,
                maximumSelected: maximumCandidates);

            // Add compiler-related methods when fewer than two entry points exist.
            if (selected.Count < 2)
            {
                AddCandidates(
                    ranked.Where(candidate => candidate.Entry.HasMethodBody && HasCompilerRelationshipEvidence(candidate.Reasons)),
                    requireNewFile: false,
                    maximumSelected: Math.Min(2, maximumCandidates));
            }

            // Return once the relationship entry-point selection is sufficient.
            if (selected.Count >= 2 || selected.Count == maximumCandidates)
            {
                return [.. selected];
            }
        }

        var qualifiedMemberTerms = GetQualifiedMemberTerms(interpretation);

        // Prioritize named candidates for explicitly qualified subjects.
        if (interpretation.QualifiedNames.Count > 0)
        {
            AddCandidates(
                ranked.Where(IsNamedNaturalLanguageCandidate),
                requireNewFile: false,
                maximumSelected: maximumCandidates);
            AddCandidates(
                ranked.Where(candidate => HasCompilerRelationshipEvidence(candidate.Reasons)),
                requireNewFile: true,
                maximumSelected: maximumCandidates);

            // Keep the leading candidate if qualified-name selection found none.
            if (selected.Count == 0 && ranked.Count > 0)
            {
                AddCandidate(ranked[0]);
            }

            return [.. selected];
        }

        var fileGroups = ranked
            .GroupBy(candidate => candidate.Entry.FilePath, PathComparer)
            .Select(group => new
            {
                Path = group.Key,
                Candidates = group.ToArray(),
                Best = group.First(),
                TermHits = CountNaturalLanguageFileTermHits(
                    group,
                    interpretation,
                    qualifiedMemberTerms),
                GraphMass = group.Sum(candidate => candidate.GraphMass),
                IsEntry = group.Any(candidate => candidate.IsGraphSeed),
                IsNamed = group.Any(IsNamedNaturalLanguageCandidate),
            })
            .ToArray();
        var maximumFileGraphMass = fileGroups.Select(group => group.GraphMass).DefaultIfEmpty(0).Max();
        var centralFiles = fileGroups
            .Where(group => group.GraphMass > 0 && group.TermHits >= 1)
            .OrderByDescending(group => group.GraphMass)
            .ThenByDescending(group => group.TermHits)
            .ThenBy(group => group.Path, PathComparer)
            .Take(CodeExploreRelevancePolicy.MaximumCentralGraphFiles)
            .Select(group => group.Path)
            .ToHashSet(PathComparer);
        var gatedFiles = maximumFileGraphMass <= 0
            ? fileGroups
            :
            [
                .. fileGroups
                .Where(group => group.IsNamed
                    || group.IsEntry
                    || centralFiles.Contains(group.Path)
                    || group.TermHits >= 2
                    || group.GraphMass
                        >= maximumFileGraphMass * CodeExploreRelevancePolicy.MinimumGraphMassRatio),
            ];
        var admittedFiles = gatedFiles.Length >= CodeExploreRelevancePolicy.MinimumProductionCandidatesForTestExclusion
            ? gatedFiles
            : fileGroups;
        var orderedFiles = admittedFiles
            .OrderByDescending(group => group.IsNamed)
            .ThenByDescending(group => group.TermHits >= 2
                && (group.IsEntry || centralFiles.Contains(group.Path)))
            .ThenBy(
                group => group.GraphMass,
                new DescendingGraphMassComparer(maximumFileGraphMass))
            .ThenByDescending(group => group.TermHits)
            .ThenBy(group => group.Best.Entry.IsTest)
            .ThenBy(group => group.Best.Entry.IsGenerated)
            .ThenByDescending(group => group.Best.Score)
            .ThenByDescending(group => group.Candidates.Length)
            .ThenBy(group => group.Path, PathComparer)
            .ToArray();

        var fileDiversityReservation = Math.Min(
            Math.Max(0, maximumCandidates - 1),
            CodeExploreRelevancePolicy.MinimumBackfillCandidateCount);

        // Select representative evidence for each requested tool family.
        foreach (var family in requestedToolFamilies)
        {
            // Stop tool-family selection when candidate capacity is full.
            if (selected.Count >= maximumCandidates)
            {
                break;
            }

            var familyCandidate = ranked.FirstOrDefault(candidate =>
                !selectedIds.Contains(candidate.Entry.Identity.Id)
                && IsSemanticToolDefinitionEntry(candidate.Entry)
                && CandidateMatchesToolCapabilityFamily(candidate.Entry, family));

            // Retain and track an available tool-family representative.
            if (familyCandidate is not null)
            {
                TrackNaturalLanguageCandidate(familyCandidate, fileCounts, typeCounts);
                AddCandidate(familyCandidate);
            }
        }

        AddCandidates(
            ranked.Where(IsNamedNaturalLanguageCandidate),
            requireNewFile: false,
            maximumSelected: maximumCandidates - fileDiversityReservation);
        AddCandidates(
            orderedFiles.Select(group => group.Best),
            requireNewFile: true,
            maximumSelected: maximumCandidates);

        // Backfill sparse selections with evidence from new files.
        if (selected.Count < CodeExploreRelevancePolicy.MinimumBackfillCandidateCount)
        {
            AddCandidates(
                ranked,
                requireNewFile: true,
                maximumSelected: Math.Min(
                    maximumCandidates,
                    CodeExploreRelevancePolicy.MinimumBackfillCandidateCount));
        }

        return [.. selected];

        void AddCandidate(CodeExploreRankedCandidate candidate)
        {
            _ = selectedIds.Add(candidate.Entry.Identity.Id);
            selected.Add(candidate);
            _ = representedFiles.Add(candidate.Entry.FilePath);
        }

        void AddCandidates(
            IEnumerable<CodeExploreRankedCandidate> candidates,
            bool requireNewFile,
            int maximumSelected)
        {
            // Admit candidates in the supplied ranking order.
            foreach (var candidate in candidates)
            {
                // Stop this selection phase at its requested candidate count.
                if (selected.Count >= maximumSelected)
                {
                    break;
                }

                // Skip selected identities and files already represented when required.
                if (selectedIds.Contains(candidate.Entry.Identity.Id)
                    || (requireNewFile && representedFiles.Contains(candidate.Entry.FilePath)))
                {
                    continue;
                }

                // Skip candidates that exceed file or type diversity limits.
                if (!TryAdmitNaturalLanguageCandidate(
                    candidate,
                    intent,
                    fileCounts,
                    typeCounts))
                {
                    continue;
                }

                AddCandidate(candidate);
            }
        }
    }

    private static bool IsNamedNaturalLanguageCandidate(CodeExploreRankedCandidate candidate)
    {
        return HasExactCandidateReason(candidate.Reasons)
            || candidate.IsFocusedNameMatch;
    }

    private static bool HasCompilerRelationshipEvidence(CodeExploreSelectionReason reasons)
    {
        const CodeExploreSelectionReason relationshipReasons = CodeExploreSelectionReason.GraphConnected
            | CodeExploreSelectionReason.FlowSpine
            | CodeExploreSelectionReason.Implementation
            | CodeExploreSelectionReason.Caller;
        return (reasons & relationshipReasons) != 0;
    }

    private static bool IsNaturalLanguageGraphEntryCandidate(CodeExploreRankedCandidate candidate)
    {
        return IsNamedNaturalLanguageCandidate(candidate) || candidate.IsFocusedNameMatch;
    }

    private static int GetNaturalLanguageNamedPriority(
        CodeExploreRankedCandidate candidate,
        CodeExploreQueryInterpretation interpretation,
        IReadOnlyList<string> retrievalToolFamilies)
    {
        // Give exact candidate evidence the highest selection priority.
        if (HasExactCandidateReason(candidate.Reasons))
        {
            return 4;
        }

        // Rank focused name matches after exact evidence.
        if (candidate.IsFocusedNameMatch)
        {
            return 3;
        }

        // Prefer definitions that represent a requested tool family.
        if (IsSemanticToolDefinitionEntry(candidate.Entry)
            && retrievalToolFamilies.Any(family =>
                CandidateMatchesToolCapabilityFamily(candidate.Entry, family)))
        {
            return 2;
        }

        return retrievalToolFamilies.Count > 0
            && IsRequestedToolCompositionEntry(
                candidate.Entry,
                interpretation,
                retrievalToolFamilies)
                ? 1
                : 0;
    }

    private static CodeExploreRankedCandidate[] SelectNaturalLanguageSourceCompanions(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        IReadOnlyList<CodeExploreRankedCandidate> selected,
        CodeExploreLimits limits,
        CancellationToken cancellationToken)
    {
        // Return no companions when no primary candidate was selected.
        if (selected.Count == 0)
        {
            return [];
        }

        var selectedIds = selected
            .Select(candidate => candidate.Entry.Identity.Id)
            .ToHashSet(StringComparer.Ordinal);
        var selectedFiles = selected
            .Select(candidate => candidate.Entry.FilePath)
            .Distinct(PathComparer)
            .ToArray();
        var perFileCapacity = limits.MaximumPerFileSourceCharacters
            / CodeExploreSourceAllocationPlanner.MinimumAdmittedSourceCharacters;
        var totalCapacity = limits.MaximumSourceCharacters
            / CodeExploreSourceAllocationPlanner.MinimumAdmittedSourceCharacters;
        var maximumTotal = Math.Min(
            Math.Max(0, limits.MaximumFlowNodes - selected.Count),
            Math.Max(0, totalCapacity - selected.Count));

        // Return no companions when file or total capacity is unavailable.
        if (perFileCapacity <= 0 || maximumTotal <= 0)
        {
            return [];
        }

        var remainingByFile = selectedFiles.ToDictionary(
            path => path,
            path => Math.Max(
                0,
                perFileCapacity - selected.Count(candidate => PathComparer.Equals(candidate.Entry.FilePath, path))),
            PathComparer);
        var focusedExecution = selected.Any(candidate => candidate.Focus >= ExecutionFocus.Operation);
        var candidatesByFile = selectedFiles.ToDictionary(
            path => path,
            path => ranked
                .Where(candidate => PathComparer.Equals(candidate.Entry.FilePath, path)
                    && !selectedIds.Contains(candidate.Entry.Identity.Id)
                    && (!focusedExecution || candidate.Focus != ExecutionFocus.None
                        || HasExactCandidateReason(candidate.Reasons)
                        || (candidate.Entry.HasMethodBody && HasCompilerRelationshipEvidence(candidate.Reasons)))
                    && IsUsefulNaturalLanguageSourceCompanion(candidate))
                .OrderByDescending(candidate => candidate.Focus == ExecutionFocus.ConnectedMethod)
                .Take(remainingByFile[path])
                .ToArray(),
            PathComparer);
        var companions = new List<CodeExploreRankedCandidate>();
        var maximumPerFile = candidatesByFile.Values.Select(candidates => candidates.Length).DefaultIfEmpty(0).Max();

        // Admit companions round-robin across selected files within the shared source capacity.
        for (var index = 0; index < maximumPerFile && companions.Count < maximumTotal; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Distribute companion slots across selected files.
            foreach (var path in selectedFiles)
            {
                var fileCandidates = candidatesByFile[path];

                // Add the next companion when this file has one.
                if (index < fileCandidates.Length)
                {
                    companions.Add(fileCandidates[index]);
                }

                // Stop adding companions when total capacity is full.
                if (companions.Count >= maximumTotal)
                {
                    break;
                }
            }
        }

        return [.. companions];
    }

    private static bool IsUsefulNaturalLanguageSourceCompanion(CodeExploreRankedCandidate candidate)
    {
        return candidate.CoveredTermCount >= 2
            || HasExactCandidateReason(candidate.Reasons)
            || candidate.Reasons.HasFlag(CodeExploreSelectionReason.NameSegment)
            || (candidate.GraphMass > 0
                && candidate.Reasons.HasFlag(CodeExploreSelectionReason.GraphConnected));
    }

    private static bool ShouldSkipToolCapabilityBackfill(
        CodeExploreRankedCandidate candidate,
        IReadOnlyList<string> requestedFamilies)
    {
        // Skip weak private helper matches during capability backfill.
        if (IsPrivateImplementationHelper(candidate.Entry)
            && candidate.CoveredTermCount <= 1
            && !HasExactCandidateReason(candidate.Reasons))
        {
            return true;
        }

        var isUnrequestedToolSurface = IsSemanticToolFamilySpecificEntry(candidate.Entry)
            && !requestedFamilies.Any(family =>
                CandidateMatchesToolCapabilityFamily(candidate.Entry, family));
        var hasInsufficientDirectEvidence = candidate.CoveredTermCount < 2
            && (IsToolCapabilityContractCandidate(candidate.Entry)
                || IsSemanticToolContainingType(candidate.Entry));
        return isUnrequestedToolSurface || hasInsufficientDirectEvidence;
    }

    private static bool IsSemanticToolFamilySpecificEntry(CodeExploreDeclarationCatalogEntry entry)
    {
        return IsSemanticToolTypeEntry(entry)
            || IsSemanticToolDefinitionEntry(entry)
            || IsSemanticToolDataContractEntry(entry)
            || IsSemanticToolContainingType(entry)
            || IsSemanticToolDataContractContainingType(entry)
            || SemanticToolNameContainsKnownFamily(entry.Name)
            || SemanticToolNameContainsKnownFamily(entry.DisplayName)
            || (entry.ContainingType is { } containingType
                && SemanticToolNameContainsKnownFamily(containingType));
    }

    private static CodeExploreRankedCandidate? SelectToolCapabilityFamilyCandidate(
        IReadOnlyList<CodeExploreRankedCandidate> rankedCandidates,
        IReadOnlySet<string> selectedIds,
        string family,
        Dictionary<string, int> fileCounts,
        Dictionary<string, int> typeCounts)
    {
        // Do not add a family definition already present in the selection.
        if (rankedCandidates.Any(candidate =>
            selectedIds.Contains(candidate.Entry.Identity.Id)
            && IsSemanticToolDefinitionEntry(candidate.Entry)
            && CandidateMatchesToolCapabilityFamily(candidate.Entry, family)))
        {
            return null;
        }

        var familyCandidates = rankedCandidates
            .Where(candidate => !selectedIds.Contains(candidate.Entry.Identity.Id)
                && CandidateMatchesToolCapabilityFamily(candidate.Entry, family))
            .OrderBy(candidate => IsSemanticToolDefinitionEntry(candidate.Entry) ? 0 : 1)
            .ToArray();
        var definitionCandidate = familyCandidates.FirstOrDefault(candidate =>
            IsSemanticToolDefinitionEntry(candidate.Entry));

        // Prefer an admitted tool definition as the family representative.
        if (definitionCandidate is not null)
        {
            TrackNaturalLanguageCandidate(definitionCandidate, fileCounts, typeCounts);
            return definitionCandidate;
        }

        return familyCandidates.FirstOrDefault(candidate => TryAdmitNaturalLanguageCandidate(
            candidate,
            CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation,
            fileCounts,
            typeCounts));
    }

    private static IReadOnlyList<string> GetNaturalLanguageRetrievalToolFamilies(
        CodeExploreQueryInterpretation interpretation,
        CodeExploreNaturalLanguageIntent intent)
    {
        // Use tool-family selection only for capability explanations.
        if (intent != CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation)
        {
            return [];
        }

        var hasSemanticContext = interpretation.Terms.Any(term => term is "semantic" or "semantics" or "compiler")
            || MentionsKnownSemanticToolId(interpretation)
            || interpretation.ExactIdentifiers.Any(SemanticToolNameContainsKnownFamily)
            || HasAnyTermPair(interpretation, "code", "explore")
            || HasAnyTermPair(interpretation, "symbol", "lookup")
            || HasAnyTermPair(interpretation, "symbol", "declaration")
            || HasAnyTermPair(interpretation, "reference", "usage")
            || HasAnyTermPair(interpretation, "interface", "implementation")
            || HasAnyTermPair(interpretation, "implementation", "override")
            || HasAnyTermPair(interpretation, "blast", "radius")
            || HasAnyTermPair(interpretation, "call", "hierarchy");

        // Avoid semantic tool families when the query has no semantic context.
        if (!hasSemanticContext)
        {
            return [];
        }

        var families = new List<string>(GetMentionedToolCapabilityFamilies(interpretation));

        // Expand broad semantic-tool surveys beyond explicitly named families.
        if (ShouldExpandSemanticToolSurvey(interpretation))
        {
            // Include each standard semantic tool family in the survey.
            foreach (var family in ToolCapabilitySurveyFamilies)
            {
                AddMentionedToolCapabilityFamily(families, family, isMentioned: true);
            }
        }

        return families;
    }

    private static IReadOnlyList<string> GetMentionedCatalogToolFamilies(
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> entries,
        CodeExploreQueryInterpretation interpretation,
        string query)
    {
        // Normalize explicit identifiers and qualified owners before matching tools.
        var exactIdentifiers = interpretation.ExactIdentifiers
            .Select(NormalizeComparableName)
            .ToArray();
        var qualifiedOwners = interpretation.QualifiedNames
            .Select(qualified => qualified.LastIndexOf('.') is var separator && separator > 0
                ? qualified[..separator]
                : qualified)
            .ToArray();

        // Return distinct tool families supported by explicit query mentions.
        return entries
            .Where(entry => entry.ToolCapability.Families.Count > 0)
            .Where(entry => ToolCapabilityIsExplicitlyMentioned(
                entry,
                interpretation,
                exactIdentifiers,
                qualifiedOwners,
                query))
            .SelectMany(entry => entry.ToolCapability.Families)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool ToolCapabilityIsExplicitlyMentioned(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation,
        IReadOnlyList<string> exactIdentifiers,
        IReadOnlyList<string> qualifiedOwners,
        string query)
    {
        // Recognize explicit references to a declared tool ID.
        if (entry.ToolCapability.DeclaredToolId is { } declaredToolId
            && QueryContainsIdentifier(query, declaredToolId))
        {
            return true;
        }

        // Match standalone exact identifiers against declaration and tool names.
        if (exactIdentifiers.Any(identifier =>
            !IsQualifiedNameComponent(identifier, interpretation.QualifiedNames)
            && (IdentifierMatchesEntry(identifier, entry)
                || ToolCapabilityIdentityMatches(entry, identifier))))
        {
            return true;
        }

        return qualifiedOwners.Any(owner =>
            ToolCapabilityIdentityMatches(entry, owner));
    }

    private static bool ToolCapabilityIdentityMatches(
        CodeExploreDeclarationCatalogEntry entry,
        string identity)
    {
        var normalizedIdentity = NormalizeComparableName(identity);
        return (entry.ToolCapability.ToolTypeName is { } toolTypeName
                && QualifiedToolIdentityMatches(toolTypeName, normalizedIdentity))
            || entry.ToolCapability.RelatedContractTypeNames.Any(contractTypeName =>
                QualifiedToolIdentityMatches(contractTypeName, normalizedIdentity));
    }

    private static bool QualifiedToolIdentityMatches(string candidate, string identity)
    {
        var normalizedCandidate = NormalizeComparableName(candidate);
        return normalizedCandidate.Equals(identity, StringComparison.OrdinalIgnoreCase)
            || normalizedCandidate.EndsWith('.' + identity, StringComparison.OrdinalIgnoreCase);
    }

    private static bool QueryContainsIdentifier(string query, string identifier)
    {
        // Search for complete identifier occurrences in the query.
        for (var start = 0; start <= query.Length - identifier.Length; start++)
        {
            // Skip text spans that do not match the requested identifier.
            if (!query.AsSpan(start, identifier.Length).Equals(
                identifier.AsSpan(),
                StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hasLeadingBoundary = start == 0 || !IsIdentifierCharacter(query[start - 1]);
            var end = start + identifier.Length;
            var hasTrailingBoundary = end == query.Length || !IsIdentifierCharacter(query[end]);

            // Accept identifier matches only at both token boundaries.
            if (hasLeadingBoundary && hasTrailingBoundary)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIdentifierCharacter(char value)
    {
        return char.IsLetterOrDigit(value) || value == '_';
    }

    private static bool UsesSemanticToolCapabilityProfile(
        CodeExploreQueryInterpretation interpretation,
        CodeExploreNaturalLanguageIntent intent)
    {
        return intent == CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
            && (interpretation.Terms.Any(term => term is "semantic" or "semantics")
                || HasAnyTermPair(interpretation, "code", "explore")
                || CountMentionedToolCapabilityFamilies(interpretation) >= 2
                || MentionsKnownSemanticToolId(interpretation)
                || interpretation.ExactIdentifiers.Any(identifier =>
                    IsToolTypeName(identifier)
                    || SemanticToolNameContainsKnownFamily(identifier)));
    }

    private static bool RequiresNaturalLanguageDiversity(CodeExploreNaturalLanguageIntent intent)
    {
        return intent is CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
            or CodeExploreNaturalLanguageIntent.Survey;
    }

    private static bool TryAdmitNaturalLanguageCandidate(
        CodeExploreRankedCandidate candidate,
        CodeExploreNaturalLanguageIntent intent,
        Dictionary<string, int> fileCounts,
        Dictionary<string, int> typeCounts)
    {
        var maximumPerType = intent == CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
            ? ToolIntentMaximumSelectedPerType
            : SurveyIntentMaximumSelectedPerType;
        var maximumPerFile = intent == CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation
            ? ToolIntentMaximumSelectedPerFile
            : SurveyIntentMaximumSelectedPerFile;
        var typeKey = GetNaturalLanguageTypeClusterKey(candidate.Entry);

        // Keep each type and file within its diversity allowance.
        if (typeCounts.GetValueOrDefault(typeKey) >= maximumPerType
            || fileCounts.GetValueOrDefault(candidate.Entry.FilePath) >= maximumPerFile)
        {
            return false;
        }

        TrackNaturalLanguageCandidate(candidate, fileCounts, typeCounts);
        return true;
    }

    private static void TrackNaturalLanguageCandidate(
        CodeExploreRankedCandidate candidate,
        Dictionary<string, int> fileCounts,
        Dictionary<string, int> typeCounts)
    {
        var typeKey = GetNaturalLanguageTypeClusterKey(candidate.Entry);
        typeCounts[typeKey] = typeCounts.GetValueOrDefault(typeKey) + 1;
        fileCounts[candidate.Entry.FilePath] = fileCounts.GetValueOrDefault(candidate.Entry.FilePath) + 1;
    }

    private static void AddNaturalLanguageCandidate(
        List<CodeExploreRankedCandidate> selected,
        HashSet<string> selectedIds,
        CodeExploreRankedCandidate candidate)
    {
        selected.Add(candidate);
        selectedIds.Add(candidate.Entry.Identity.Id);
    }

    private static string GetNaturalLanguageTypeClusterKey(CodeExploreDeclarationCatalogEntry entry)
    {
        // Group members by their containing type when available.
        if (!string.IsNullOrWhiteSpace(entry.ContainingType))
        {
            return NormalizeComparableName(entry.ContainingType);
        }

        return IsTypeDeclarationKind(entry.Kind)
            ? NormalizeComparableName(entry.FullyQualifiedName)
            : entry.FilePath;
    }

    private static NaturalLanguageIntentAdjustment CalculateIntentRelevanceAdjustment(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation,
        CodeExploreNaturalLanguageIntent intent,
        bool usesSemanticToolProfile,
        int coveredTermCount,
        CodeExploreSelectionReason existingReasons)
    {
        var score = 0;
        var reasons = CodeExploreSelectionReason.None;
        var tier = CodeExploreCandidateTier.Peripheral;

        // Apply capability-specific ranking for tool explanation queries.
        if (intent == CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation)
        {
            // Reduce weak semantic-tool matches outside the semantic profile.
            if (!usesSemanticToolProfile
                && (IsSemanticToolTypeEntry(entry) || IsSemanticToolContainingType(entry))
                && coveredTermCount <= 1
                && !HasExactCandidateReason(existingReasons))
            {
                score -= 320;
            }

            // Promote semantic tool types when the query uses that profile.
            if (usesSemanticToolProfile && IsSemanticToolTypeEntry(entry))
            {
                score += 680;
                reasons |= CodeExploreSelectionReason.UserFocus | CodeExploreSelectionReason.MultiTerm;
                tier = MinTier(tier, CodeExploreCandidateTier.DistinctiveIdentifier);
            }

            // Promote tool definitions for semantic tool explanations.
            if (usesSemanticToolProfile && IsSemanticToolDefinitionEntry(entry))
            {
                score += 780;
                reasons |= CodeExploreSelectionReason.UserFocus | CodeExploreSelectionReason.MultiTerm;
                tier = MinTier(tier, CodeExploreCandidateTier.DistinctiveIdentifier);
            }

            // Promote composition entries that match the query's tool context.
            if (IsToolCompositionEntry(entry, interpretation))
            {
                score += 520;
                reasons |= CodeExploreSelectionReason.UserFocus | CodeExploreSelectionReason.MultiTerm;
                tier = MinTier(tier, CodeExploreCandidateTier.MultiTermStructural);
            }

            // Promote semantic service contracts under the semantic profile.
            if (usesSemanticToolProfile && IsSemanticServiceContractEntry(entry))
            {
                score += 380;
                reasons |= CodeExploreSelectionReason.UserFocus;
                tier = MinTier(tier, CodeExploreCandidateTier.MultiTermStructural);
            }

            // Add supporting weight for semantic tool data contracts.
            if (usesSemanticToolProfile && IsSemanticToolDataContractEntry(entry))
            {
                score += 180;
                reasons |= CodeExploreSelectionReason.UserFocus;
                tier = MinTier(tier, CodeExploreCandidateTier.MultiTermStructural);
            }

            // Prefer tool behavior over constructor-only evidence.
            if (IsToolConstructorEntry(entry))
            {
                score -= 170;
            }

            // Reduce weak private helper matches in capability explanations.
            if (IsPrivateImplementationHelper(entry)
                && coveredTermCount <= 1
                && !HasExactCandidateReason(existingReasons))
            {
                score -= 520;
            }
        }

        // Apply smaller helper penalties for general survey intent.
        else if (intent == CodeExploreNaturalLanguageIntent.Survey)
        {
            // Reduce weak private helper evidence in surveys.
            if (IsPrivateImplementationHelper(entry)
                && coveredTermCount <= 1
                && !HasExactCandidateReason(existingReasons))
            {
                score -= 180;
            }

            // Reduce weak constructor matches in survey results.
            if (IsToolConstructorEntry(entry) && coveredTermCount <= 1)
            {
                score -= 70;
            }
        }

        return new NaturalLanguageIntentAdjustment(score, reasons, tier);
    }

    private static bool HasExactCandidateReason(CodeExploreSelectionReason reasons)
    {
        return (reasons & (CodeExploreSelectionReason.Pinned
            | CodeExploreSelectionReason.Path
            | CodeExploreSelectionReason.QualifiedName
            | CodeExploreSelectionReason.ExactIdentifier)) != 0;
    }

    private static bool IsSemanticToolTypeEntry(CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.ToolCapability.Role == CodeExploreToolCapabilityRole.ToolType;
    }

    private static bool IsToolCapabilityContractCandidate(CodeExploreDeclarationCatalogEntry entry)
    {
        return IsSemanticToolTypeEntry(entry)
            || IsSemanticToolDefinitionEntry(entry)
            || IsSemanticServiceContractEntry(entry)
            || IsSemanticToolDataContractEntry(entry);
    }

    private static bool IsSemanticToolDefinitionEntry(CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.ToolCapability.Role == CodeExploreToolCapabilityRole.Definition;
    }

    private static bool IsSemanticServiceContractEntry(CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.Kind.Equals("Interface", StringComparison.OrdinalIgnoreCase)
            && IsToolServiceContractName(entry.Name);
    }

    private static bool IsSemanticToolDataContractEntry(CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.ToolCapability.Role == CodeExploreToolCapabilityRole.DataContract;
    }

    private static bool IsSemanticToolDataContractContainingType(CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.ContainingType is { } containingType
            && IsSemanticToolDataContractName(containingType);
    }

    private static bool IsSemanticToolDataContractName(string name)
    {
        return (name.EndsWith("Input", StringComparison.Ordinal)
            || name.EndsWith("Output", StringComparison.Ordinal)
            || name.EndsWith("Result", StringComparison.Ordinal)
            || name.EndsWith("Request", StringComparison.Ordinal))
            && SemanticToolNameContainsKnownFamily(name);
    }

    private static bool IsToolCompositionEntry(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation)
    {
        var hasDirectCompositionEvidence = IsToolCompositionEntry(entry)
            && (interpretation.Terms.Any(term => term is "semantic" or "semantics")
                || interpretation.Terms.Any(term => !ToolCapabilityIntentTerms.Contains(term)
                    && CatalogTermsCoverTerm(entry.Terms, term)));

        // Accept direct tool composition evidence without broader inference.
        if (hasDirectCompositionEvidence)
        {
            return true;
        }

        // Require both a composition surface and lifecycle intent for indirect evidence.
        if (!IsToolCompositionSurface(entry)
            || !HasToolLifecycleIntent(interpretation))
        {
            return false;
        }

        var matchedSubjectConcepts = interpretation.Terms
            .Where(term => !ToolCapabilityIntentTerms.Contains(term)
                && !ToolLifecycleIntentTerms.Contains(term)
                && CatalogTermsCoverTerm(entry.Terms, term))
            .Select(CanonicalCodeExploreTerm)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        return matchedSubjectConcepts >= 2;
    }

    private static bool HasToolLifecycleIntent(CodeExploreQueryInterpretation interpretation)
    {
        return interpretation.Terms.Any(ToolLifecycleIntentTerms.Contains);
    }

    private static bool HasToolCompositionContextIntent(CodeExploreQueryInterpretation interpretation)
    {
        return HasToolLifecycleIntent(interpretation)
            || interpretation.Terms.Any(ToolCompositionContextTerms.Contains);
    }

    private static bool IsRequestedToolCompositionEntry(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation,
        IReadOnlyList<string> requestedToolFamilies)
    {
        return IsToolCompositionSurface(entry)
            && HasToolCompositionContextIntent(interpretation)
            && requestedToolFamilies.Any(family =>
                entry.ToolCapability.Families.Contains(family, StringComparer.Ordinal));
    }

    private static bool IsToolCompositionEntry(CodeExploreDeclarationCatalogEntry entry)
    {
        // Exclude fields and enum members from composition surfaces.
        if (entry.Kind.Equals("Field", StringComparison.OrdinalIgnoreCase)
            || entry.Kind.Equals("EnumMember", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var declaration = NormalizeComparableName(string.Join(
            ' ',
            entry.Name,
            entry.DisplayName,
            entry.ContainingType ?? string.Empty));
        var hasRegistrationName = declaration.Contains("register", StringComparison.Ordinal)
            || declaration.Contains("capabilities", StringComparison.Ordinal)
            || declaration.Contains("capability", StringComparison.Ordinal)
            || declaration.Contains("createtools", StringComparison.Ordinal)
            || declaration.Contains("semantictool", StringComparison.Ordinal);
        return IsToolCompositionSurface(entry) && hasRegistrationName;
    }

    private static bool IsToolCompositionSurface(CodeExploreDeclarationCatalogEntry entry)
    {
        var compositionSurface = NormalizeComparableName(string.Join(
            ' ',
            entry.RelativeFilePath,
            entry.ContainingType ?? string.Empty));
        return compositionSurface.Contains("composition", StringComparison.Ordinal)
            || compositionSurface.Contains("registration", StringComparison.Ordinal)
            || compositionSurface.Contains("bootstrap", StringComparison.Ordinal)
            || compositionSurface.Contains("startup", StringComparison.Ordinal)
            || compositionSurface.Contains("host", StringComparison.Ordinal);
    }

    private static bool IsToolConstructorEntry(CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.Kind.Equals("Constructor", StringComparison.OrdinalIgnoreCase)
            && IsSemanticToolContainingType(entry);
    }

    private static bool IsPrivateImplementationHelper(CodeExploreDeclarationCatalogEntry entry)
    {
        // Do not classify externally visible declarations as private helpers.
        if (entry.DeclaredAccessibility is Accessibility.Public
            or Accessibility.Protected
            or Accessibility.ProtectedOrInternal)
        {
            return false;
        }

        return entry.Kind.Equals("Method", StringComparison.OrdinalIgnoreCase)
            || entry.Kind.Equals("Constructor", StringComparison.OrdinalIgnoreCase)
            || entry.Kind.Equals("LocalFunction", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSemanticToolContainingType(CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.ToolCapability.ToolTypeName is not null;
    }

    private static bool IsTypeDeclarationKind(string kind)
    {
        return kind.Equals("Class", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("Interface", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("Struct", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("Record", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("NamedType", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("Delegate", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("Enum", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SemanticToolNameContainsKnownFamily(string name)
    {
        return IndexedToolCapabilityFamilies.Any(family => ToolFamilyMatchesName(name, family));
    }

    private static bool CandidateMatchesToolCapabilityFamily(
        CodeExploreDeclarationCatalogEntry entry,
        string family)
    {
        return entry.ToolCapability.Families.Contains(family, StringComparer.Ordinal);
    }

    private static bool HasRequestedToolContractRoleTerm(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation,
        string family)
    {
        var familyConcepts = GetToolFamilyIdentityTerms(family)
            .Select(CanonicalCodeExploreTerm)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return GetCodeExploreTermCoverage(entry.NameTerms, interpretation.Terms)
            .Any(coverage => !familyConcepts.Contains(coverage.CanonicalTerm));
    }

    private static bool ToolFamilyMatchesName(string name, string family)
    {
        var terminalName = name
            .Split(['.', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? name;
        var comparableName = NormalizeComparableName(terminalName);
        var comparableFamily = NormalizeComparableName(string.Join('_', GetToolFamilyIdentityTerms(family)));
        return comparableFamily.Length > 0
            && (comparableName.Equals(comparableFamily, StringComparison.Ordinal)
                || comparableName.Equals(comparableFamily + "tool", StringComparison.Ordinal));
    }

    private static IReadOnlyList<string> GetToolFamilyIdentityTerms(string family)
    {
        return family
            .Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(term => term is not ("query" or "search"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsToolTypeName(string name)
    {
        var simpleName = name.Split(['.', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1];
        var genericArity = simpleName.IndexOf('`', StringComparison.Ordinal);

        // Remove generic arity before checking the tool type suffix.
        if (genericArity >= 0)
        {
            simpleName = simpleName[..genericArity];
        }

        return simpleName.EndsWith("Tool", StringComparison.Ordinal);
    }

    private static bool IsToolServiceContractName(string name)
    {
        // Match service role suffixes independently of tool subject terms.
        var comparable = NormalizeComparableName(name);
        var hasServiceShape = comparable.EndsWith("service", StringComparison.Ordinal)
            || comparable.EndsWith("resolver", StringComparison.Ordinal)
            || comparable.EndsWith("registry", StringComparison.Ordinal)
            || comparable.EndsWith("engine", StringComparison.Ordinal);

        // Require both a service role and a semantic or tool-related subject.
        return hasServiceShape
            && (comparable.Contains("semantic", StringComparison.Ordinal)
                || comparable.Contains("codeexplore", StringComparison.Ordinal)
                || comparable.Contains("tool", StringComparison.Ordinal)
                || comparable.Contains("capability", StringComparison.Ordinal));
    }

    private static string[] GetExecutionSubjects(
        CodeExploreQueryInterpretation interpretation,
        CodeExploreNaturalLanguageIntent intent,
        string query,
        IReadOnlySet<string> consumedTerms)
    {
        // Keep capability, qualified and impact queries on their own ranking policies.
        if (interpretation.QualifiedNames.Count > 0
            || (intent != CodeExploreNaturalLanguageIntent.Flow
                && !(intent == CodeExploreNaturalLanguageIntent.Survey && HasBehaviorFocus(interpretation))))
        {
            return [];
        }

        // Preserve ordered identifier boundaries even when individual words are retrieval stop words.
        var subjects = interpretation.ExactIdentifiers
            .Select(identifier => SplitIdentifierSegments(identifier).ToArray())
            .Where(parts => parts.Length > 1)
            .Select(parts => "." + string.Join('.', parts) + ".")
            .ToArray();

        // A named endpoint must not hide a prose subject before the behavior verb.
        var clause = ExtractCodeExploreTokens(query)
            .Select(word => word.ToLowerInvariant())
            .SkipWhile(word => word is not ("does" or "do"))
            .Skip(1)
            .SkipWhile(word => word is "a" or "an" or "the")
            .Take(6)
            .ToArray();
        var verb = Array.FindIndex(clause, word => consumedTerms.Contains(word)
            || word is "handle" or "process" or "execute" or "dispatch");
        return verb >= 2 && clause[verb] is not ("from" or "through" or "to")
            ? [.. subjects, "." + string.Join('.', clause[..verb]) + "."]
            : subjects;
    }

    private static bool HasMethodBody(MethodDeclarationSyntax method)
    {
        return method.Body is not null || method.ExpressionBody is not null;
    }

    private static ExecutionFocus GetExecutionFocus(
        string methodName,
        string? containingType,
        bool isPublic,
        IReadOnlyList<string> subjects,
        CodeExploreQueryInterpretation interpretation)
    {
        // A dispatch method on a named owner need not repeat the owner's name.
        var parts = SplitIdentifierSegments(methodName).ToArray();
        var name = "." + string.Join('.', parts) + ".";
        var verb = parts.FirstOrDefault()?.ToLowerInvariant();
        var dispatch = verb is "execute" or "handle" or "process" or "dispatch" or "run" or "invoke";

        // Use containing-type context when the operation name lacks a subject match.
        if (!subjects.Any(subject => name.Contains(subject, StringComparison.OrdinalIgnoreCase)))
        {
            // Require dispatch and owner context when the member name does not match.
            if (!dispatch || containingType is not { } owner)
            {
                return ExecutionFocus.None;
            }

            // An owner with one extra role (e.g. OrderLookupService) identifies the operation.
            // More distant matches (e.g. OrderLookupOutputOptions) are only supporting evidence.
            var ownerParts = SplitIdentifierSegments(owner[(owner.LastIndexOf('.') + 1)..]).ToArray();
            var typeName = "." + string.Join('.', ownerParts) + ".";
            var matched = false;

            // Compare matching subject names with the owner's role depth.
            foreach (var subject in subjects.Where(subject => typeName.Contains(subject, StringComparison.OrdinalIgnoreCase)))
            {
                // Treat closely named owners as operations or public entry points.
                if (ownerParts.Length <= subject.Count(character => character == '.'))
                {
                    return isPublic ? ExecutionFocus.EntryPoint : ExecutionFocus.Operation;
                }

                matched = true;
            }

            return matched ? ExecutionFocus.SupportingMethod : ExecutionFocus.None;
        }

        // Match the operation verb, not incidental words such as Entry or Result in a helper's suffix.
        if (!dispatch && (verb is null || !interpretation.Terms.Contains(verb, StringComparer.OrdinalIgnoreCase)))
        {
            // Prefer a helper acting on the subject (LoadOrderHistoryAsync) to a derivative
            // (CreateOrderHistoryResult). An existing operation edge is still required for a reservation.
            var action = name.EndsWith(".Async.", StringComparison.OrdinalIgnoreCase) ? name[..^"Async.".Length] : name;
            return subjects.Any(subject => action.EndsWith(subject, StringComparison.OrdinalIgnoreCase))
                ? ExecutionFocus.SubjectMethod
                : ExecutionFocus.SupportingMethod;
        }

        return isPublic ? ExecutionFocus.EntryPoint : ExecutionFocus.Operation;
    }

    private static CodeExploreRankedCandidate? RankNaturalLanguageCandidate(
        CodeExploreRetrievedCandidate retrieved,
        CodeExploreQueryInterpretation interpretation,
        NaturalLanguageNameSegmentEvidence nameSegmentEvidence,
        IReadOnlyList<string> subjects,
        CodeExploreNaturalLanguageIntent intent,
        bool usesSemanticToolProfile,
        IReadOnlyList<string> requestedToolFamilies,
        IReadOnlySet<string> qualifiedMemberTerms,
        IReadOnlyDictionary<string, int> termCounts,
        IReadOnlyDictionary<string, int> nameCounts,
        int catalogEntryCount)
    {
        var entry = retrieved.Entry;
        var reasons = retrieved.Reasons;
        var tier = retrieved.Tier;
        var score = retrieved.Score;

        // Score direct C# path evidence before broad text matching.
        foreach (var path in interpretation.PathLikeSpans.Where(IsCSharpPathSpan))
        {
            // Promote declarations located on an explicitly requested path.
            if (PathSpanMatchesEntry(path, entry))
            {
                reasons |= CodeExploreSelectionReason.Path;
                tier = MinTier(tier, CodeExploreCandidateTier.ExactQualified);
                score = Math.Max(score, 900);
            }
        }

        // Compare explicit qualified query names with this declaration.
        foreach (var qualified in interpretation.QualifiedNames)
        {
            // Promote exact qualified declaration names.
            if (QualifiedNameMatchesEntry(qualified, entry))
            {
                reasons |= CodeExploreSelectionReason.QualifiedName;
                tier = MinTier(tier, CodeExploreCandidateTier.ExactQualified);
                score = Math.Max(score, 850);
            }
        }

        // Score each distinct normalized exact identifier.
        foreach (var identifier in interpretation.ExactIdentifiers.Select(NormalizeComparableName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Do not match isolated parts of an unmatched qualified subject.
            if (IsQualifiedNameComponent(identifier, interpretation.QualifiedNames)
                && !interpretation.QualifiedNames.Any(qualified => QualifiedNameMatchesEntry(qualified, entry)))
            {
                continue;
            }

            // Score exact declaration-name matches before prefix evidence.
            if (IdentifierMatchesEntry(identifier, entry))
            {
                reasons |= CodeExploreSelectionReason.ExactIdentifier;
                var count = nameCounts.GetValueOrDefault(identifier);

                // Promote exact identifiers that identify few catalog symbols.
                if (count is > 0 and <= 5)
                {
                    tier = MinTier(tier, CodeExploreCandidateTier.DistinctiveIdentifier);
                    score = Math.Max(score, 700);
                }

                // Give common exact identifiers a lower score floor.
                else
                {
                    score = Math.Max(score, 220);
                }
            }

            // Use distinctive identifier prefixes when no exact name matches.
            else if (CalculateDistinctiveIdentifierPrefixScore(identifier, entry.Name) is var prefixScore
                && prefixScore > 0)
            {
                reasons |= CodeExploreSelectionReason.UserFocus;
                var prefixTier = prefixScore >= 500
                    ? CodeExploreCandidateTier.DistinctiveIdentifier
                    : CodeExploreCandidateTier.Peripheral;
                tier = MinTier(tier, prefixTier);
                score = Math.Max(score, prefixScore);
            }
        }

        // Qualify declaration-name evidence against query coverage and scoped member collisions.
        nameSegmentEvidence.MatchesByIdentity.TryGetValue(entry.Identity.Id, out var nameSegmentMatch);
        var matchesQualifiedFocus = interpretation.QualifiedNames.Any(qualified =>
            QualifiedNameMatchesEntry(qualified, entry));
        var hasScopedMemberCollision = !matchesQualifiedFocus
            && nameSegmentMatch?.MatchedConcepts.Any(qualifiedMemberTerms.Contains) == true;
        var isCompoundNameMatch = nameSegmentMatch?.MatchedConcepts.Count >= 2;
        var coversDeclarationName = nameSegmentMatch?.MatchedConcepts.Count
            == nameSegmentMatch?.DeclarationSegmentCount;
        var coversQuerySubject = nameSegmentMatch is not null
            && (nameSegmentMatch.MatchedConcepts.Count == nameSegmentEvidence.ConceptCount
                || (nameSegmentEvidence.PrimaryConceptCount >= 2
                    && nameSegmentMatch.MatchedPrimaryConceptCount
                        == nameSegmentEvidence.PrimaryConceptCount));
        var isFocusedNameMatch = isCompoundNameMatch
            && !hasScopedMemberCollision
            && coversDeclarationName
            && coversQuerySubject;

        // Promote strong multi-segment name matches.
        if (nameSegmentMatch?.IsStrong == true)
        {
            reasons |= CodeExploreSelectionReason.NameSegment | CodeExploreSelectionReason.MultiTerm;
            var nameSegmentTier = isFocusedNameMatch
                ? CodeExploreCandidateTier.DistinctiveIdentifier
                : CodeExploreCandidateTier.MultiTermStructural;
            tier = MinTier(tier, nameSegmentTier);
            var queryCoverageBaseScore = NaturalLanguageNameSegmentBaseScore
                * nameSegmentMatch.MatchedConcepts.Count
                / Math.Max(1, nameSegmentEvidence.ConceptCount);
            var matchedConceptScore = nameSegmentMatch.MatchedConcepts.Count
                * NaturalLanguageMaximumNameSegmentCoverageScore;
            var declarationCoverage = Math.Min(
                NaturalLanguageMaximumNameSegmentCoverageScore,
                matchedConceptScore / Math.Max(1, nameSegmentMatch.DeclarationSegmentCount));
            var nameSegmentScore = queryCoverageBaseScore
                + (nameSegmentMatch.MatchedConcepts.Count * NaturalLanguageNameSegmentConceptScore)
                + (nameSegmentMatch.MatchedPrimaryConceptCount * NaturalLanguagePrimaryNameSegmentConceptScore)
                + declarationCoverage;
            score = Math.Max(score, nameSegmentScore);
        }

        // Retain weaker support from a rare single name segment.
        else if (nameSegmentMatch?.IsRareSingleTerm == true)
        {
            reasons |= CodeExploreSelectionReason.NameSegment;
            score = Math.Max(score, NaturalLanguageRareNameSegmentScore);
        }

        var matchesRequestedTool = (IsSemanticToolTypeEntry(entry)
                || IsSemanticToolDefinitionEntry(entry))
            && requestedToolFamilies.Any(family =>
                CandidateMatchesToolCapabilityFamily(entry, family));

        // Promote declarations from the requested semantic tool family.
        if (matchesRequestedTool)
        {
            reasons |= CodeExploreSelectionReason.UserFocus | CodeExploreSelectionReason.MultiTerm;
            tier = MinTier(tier, CodeExploreCandidateTier.DistinctiveIdentifier);
            var toolFamilyScore = 650;

            // Prefer the tool definition over supporting tool declarations.
            if (IsSemanticToolDefinitionEntry(entry))
            {
                toolFamilyScore += 350;
            }

            score = Math.Max(score, toolFamilyScore);
        }

        var matchesRequestedToolContractRole = IsSemanticToolDataContractEntry(entry)
            && requestedToolFamilies.Any(family =>
                CandidateMatchesToolCapabilityFamily(entry, family)
                && HasRequestedToolContractRoleTerm(entry, interpretation, family));

        // Promote explicitly requested tool contract roles.
        if (matchesRequestedToolContractRole)
        {
            reasons |= CodeExploreSelectionReason.UserFocus | CodeExploreSelectionReason.MultiTerm;
            tier = MinTier(tier, CodeExploreCandidateTier.DistinctiveIdentifier);
            score = Math.Max(score, 600);
        }

        // Score name and signature coverage without counting the same concept in both channels.
        var coveredTerms = GetCodeExploreTermCoverage(entry.Terms, interpretation.Terms);
        var coveredNameTerms = GetCodeExploreTermCoverage(entry.NameTerms, interpretation.Terms);
        var coveredNameConcepts = coveredNameTerms
            .Select(coverage => coverage.CanonicalTerm)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var coveredSignatureTerms = GetCodeExploreTermCoverage(entry.SignatureTerms, interpretation.Terms)
            .Where(coverage => !coveredNameConcepts.Contains(coverage.CanonicalTerm))
            .ToArray();
        var uncommonTermCount = coveredTerms.Count(coverage =>
            !IsCommonCodeExploreTerm(coverage.QueryTerm, termCounts, catalogEntryCount));
        var textChannelScore = (int)Math.Round(
            (coveredNameTerms.Sum(coverage => coverage.Strength) * 60)
            + (coveredSignatureTerms.Sum(coverage => coverage.Strength) * 10),
            MidpointRounding.AwayFromZero);

        // Reward multiple matched terms when at least one is uncommon.
        if (coveredTerms.Length >= 2 && uncommonTermCount > 0)
        {
            reasons |= CodeExploreSelectionReason.MultiTerm;
            var averageCoverageStrength = coveredTerms.Average(coverage => coverage.Strength);
            textChannelScore += (int)Math.Round(
                (360 + (coveredTerms.Length * 70) + (uncommonTermCount * 50))
                * averageCoverageStrength,
                MidpointRounding.AwayFromZero);
        }

        // Give a smaller boost to one uncommon matched term.
        else if (coveredTerms.Length == 1 && uncommonTermCount == 1)
        {
            textChannelScore += (int)Math.Round(
                120 * coveredTerms[0].Strength,
                MidpointRounding.AwayFromZero);
        }

        score = Math.Max(score, textChannelScore);

        // Add bounded context support only after a direct term match.
        if (coveredTerms.Length > 0)
        {
            var contextTermStrength = GetCodeExploreTermCoverage(entry.ContextTerms, interpretation.Terms)
                .Sum(coverage => coverage.Strength);
            score += Math.Min(
                45,
                (int)Math.Round(contextTermStrength * 15, MidpointRounding.AwayFromZero));
        }

        // Boost candidates supported by containing-type evidence.
        if (HasContainingTypeCorroboration(entry, interpretation))
        {
            reasons |= CodeExploreSelectionReason.ContainingType;
            tier = MinTier(tier, CodeExploreCandidateTier.MultiTermStructural);
            score += 160;
        }

        // Record test classification independently of query focus.
        if (entry.IsTest)
        {
            reasons |= CodeExploreSelectionReason.Test;

            // Boost test declarations only when the query asks for tests.
            if (HasTestFocus(interpretation))
            {
                reasons |= CodeExploreSelectionReason.UserFocus;
                score += 140;
            }
        }

        // Classify generated evidence separately from ordinary source.
        if (entry.IsGenerated)
        {
            reasons |= CodeExploreSelectionReason.Generated;

            // Boost generated declarations only when the query asks for them.
            if (HasGeneratedFocus(interpretation))
            {
                reasons |= CodeExploreSelectionReason.UserFocus;
                score += 140;
            }
        }

        // Boost declaration kinds explicitly requested by the query.
        if (HasKindFocus(entry, interpretation))
        {
            reasons |= CodeExploreSelectionReason.UserFocus;
            score += 80;
        }

        // Preserve executable operations through score floors and bounded graph seeding.
        var focus = subjects.Count > 0 && entry.HasMethodBody && !entry.IsTest && !entry.IsGenerated
            ? GetExecutionFocus(entry.Name, entry.ContainingType, entry.DeclaredAccessibility == Accessibility.Public, subjects, interpretation)
            : ExecutionFocus.None;

        // Preserve executable operations with an explicit score floor.
        if (focus >= ExecutionFocus.Operation)
        {
            reasons |= CodeExploreSelectionReason.UserFocus;
            tier = MinTier(tier, CodeExploreCandidateTier.DistinctiveIdentifier);
            score = Math.Max(score, NaturalLanguageNameSegmentBaseScore);
        }

        // Apply kind, intent, and source-classification adjustments after collecting direct evidence.
        score += CalculateKindRelevanceAdjustment(entry, interpretation, coveredTerms.Length, reasons);
        var intentAdjustment = CalculateIntentRelevanceAdjustment(
            entry,
            interpretation,
            intent,
            usesSemanticToolProfile,
            coveredTerms.Length,
            reasons);
        score += intentAdjustment.Score;
        reasons |= intentAdjustment.Reasons;
        tier = MinTier(tier, intentAdjustment.Tier);
        score = CodeExploreRelevancePolicy.ApplyClassificationMultiplier(
            score,
            entry.IsTest,
            entry.IsGenerated,
            HasTestFocus(interpretation),
            HasGeneratedFocus(interpretation));

        // Exclude candidates without positive selection evidence.
        if (reasons == CodeExploreSelectionReason.None || score <= 0)
        {
            return null;
        }

        // Mark candidates retained only as peripheral evidence.
        if (tier == CodeExploreCandidateTier.Peripheral)
        {
            reasons |= CodeExploreSelectionReason.Peripheral;
        }

        return new CodeExploreRankedCandidate(
            entry,
            tier,
            reasons,
            score,
            coveredTerms.Length,
            CreateAmbiguityKey(entry),
            IsFocusedNameMatch: isFocusedNameMatch || matchesRequestedToolContractRole || focus >= ExecutionFocus.Operation,
            Focus: focus);
    }

    private static CodeExploreCandidateSummary CreateCandidateSummary(
        CodeExploreRankedCandidate candidate,
        int rank,
        bool selected,
        CodeExploreNaturalLanguageIntent intent)
    {
        // Project the candidate's source ownership without exposing compiler types.
        var location = new CodeExploreLocation(
            candidate.Entry.ProjectName,
            candidate.Entry.TargetFramework,
            candidate.Entry.RelativeFilePath,
            candidate.Entry.Range,
            candidate.Entry.IsGenerated,
            candidate.Entry.IsLinked);

        // Attach selection rank, reasons, and ambiguity to the candidate identity.
        return new CodeExploreCandidateSummary(
            candidate.Entry.Identity,
            location,
            candidate.Entry.RelativeFilePath,
            candidate.Tier,
            candidate.Reasons,
            rank,
            selected,
            CreateNaturalLanguageSelectionReason(candidate, selected, intent),
            candidate.AmbiguityGroup);
    }

    private CodeExploreResult CreateUnanchoredCodeExploreResult(
        AdvancedSemanticSnapshot snapshot,
        CodeExploreRequest request,
        CodeExploreQueryInterpretation interpretation,
        CodeExploreDiscoverySummary? discovery,
        IReadOnlyList<CodeExploreCandidateSummary> candidateSummaries,
        CodeExploreAdaptiveBudget adaptiveBudget)
    {
        // Distinguish project-scoped absence from a solution-wide missing subject.
        var projectScoped = IsProjectScopedCodeExploreSnapshot(snapshot);
        var reason = projectScoped
            ? GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceNaturalLanguageNotFoundProjectScope)
            : GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceNaturalLanguageNotFound);

        // Record the unresolved query and the semantic coverage available to it.
        var resolution = new CodeExploreAnchorResolution(
            request.Query,
            CodeExploreAnchorKind.Query,
            CodeExploreResolutionOutcome.NotFound,
            null,
            null,
            [],
            reason);
        var coverage = new CodeExploreCoverage(
            false,
            !projectScoped && snapshot.Confidence == SemanticConfidenceLevel.FullSemantic,
            false,
            true,
            [reason]);

        // Select availability guidance consistent with the loaded project scope.
        var availability = projectScoped
            ? CreateProjectScopedCodeExploreAvailability(
                snapshot,
                hasVisibleSource: false,
                canRefineAnchor: true)
            : new CodeExploreAvailability(
                CodeExploreAvailabilityStatus.NoMatchingDeclarations,
                _prompts.Get(PromptFileNames.ToolCodeExploreAvailabilityNoMatches),
                true,
                snapshot.Confidence,
                SemanticConfidenceLevel.PartialCompilation,
                true,
                [new CodeExploreNextActionHint(
                    CodeExploreNextActionKind.RefineAnchor,
                    _prompts.Get(PromptFileNames.ToolCodeExploreActionRefineAnchorNoMatches))]);

        // Keep the unused source allocation and no-match presentation explicit.
        var allocation = new CodeExploreAllocationSummary(
            request.Limits.MaximumSourceCharacters,
            0,
            0,
            CreateAllocationBudgetSource(adaptiveBudget),
            []);
        var presentation = CreateCodeExplorePresentation(
            availability,
            [],
            [],
            [],
            coverage.Omissions,
            null,
            adaptiveBudget.PresentationVerbosity);

        // Return discovery summaries without fabricating a resolved anchor.
        return new CodeExploreResult(
            snapshot.Generation,
            snapshot.Confidence,
            [resolution],
            [],
            coverage,
            [reason],
            [],
            QueryInterpretation: interpretation,
            Discovery: discovery,
            CandidateSummaries: candidateSummaries,
            Allocation: allocation,
            Availability: availability,
            Presentation: presentation,
            AdaptiveBudget: adaptiveBudget,
            FileRelevance: []);
    }

    private static CodeExploreQueryInterpretation InterpretCodeExploreQuery(string query)
    {
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var qualifiedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stableIds = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(PathComparer);
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Classify query tokens into anchors, names, and retrieval terms.
        foreach (var token in ExtractCodeExploreTokens(query))
        {
            // Preserve documentation IDs as stable semantic anchors.
            if (LooksLikeDocumentationId(token))
            {
                stableIds.Add(token);
                continue;
            }

            // Preserve normalized path spans before extracting name terms.
            if (NormalizeCodeExplorePathSpanToken(token) is { } normalizedPath)
            {
                paths.Add(normalizedPath);
                continue;
            }

            var normalizedToken = NormalizeComparableName(token);

            // Preserve qualified names for exact structural matching.
            if (IsQualifiedIdentifierName(normalizedToken))
            {
                qualifiedNames.Add(normalizedToken);
            }

            // Split compound tokens into searchable name parts.
            foreach (var part in token.Split(['.', ':', '/', '\\', '-', '+'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmedPart = TrimCodeExploreToken(part);

                // Separate common language words from retrieval terms.
                if (NaturalLanguageStopWords.Contains(trimmedPart))
                {
                    ignored.Add(trimmedPart.ToLowerInvariant());
                    continue;
                }

                // Preserve exact identifier tokens for precise declaration matching.
                if (IsCodeExploreExactIdentifier(trimmedPart))
                {
                    identifiers.Add(trimmedPart);
                }

                AddCodeExploreTerms(terms, ignored, trimmedPart);
            }
        }

        return new CodeExploreQueryInterpretation(
            identifiers.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            qualifiedNames.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            stableIds.Order(StringComparer.Ordinal).ToArray(),
            paths.Order(PathComparer).ToArray(),
            terms.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            ignored.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            []);
    }

    private static bool ShouldUseNaturalLanguageDiscovery(CodeExploreQueryInterpretation interpretation)
    {
        return interpretation.PathLikeSpans.Count > 0
            || interpretation.StableSymbolIds.Count > 0
            || interpretation.QualifiedNames.Count > 0
            || interpretation.ExactIdentifiers.Count > 0
            || interpretation.Terms.Count > 0;
    }

    private static bool ShouldUseProjectScopeFallback(
        AdvancedSemanticSnapshot snapshot,
        IReadOnlyList<CodeExploreDeclarationCatalogEntry> entries,
        CodeExploreQueryInterpretation interpretation,
        NaturalLanguageNameSegmentEvidence nameSegmentEvidence,
        CodeExploreNaturalLanguageIntent intent)
    {
        // Use the fallback only for project-scoped relationship queries.
        if (!IsProjectScopedCodeExploreSnapshot(snapshot)
            || intent is not (CodeExploreNaturalLanguageIntent.Impact or CodeExploreNaturalLanguageIntent.Flow))
        {
            return false;
        }

        // Check exact names before using broader project evidence.
        var exactIdentifierMatch = interpretation.ExactIdentifiers
            .Select(NormalizeComparableName)
            .Any(identifier => entries.Any(entry => IdentifierMatchesEntry(identifier, entry)));

        // Keep an exact declaration match instead of the fallback.
        if (exactIdentifierMatch)
        {
            return false;
        }

        // Require primary evidence when the query has primary concepts.
        if (nameSegmentEvidence.PrimaryConceptCount > 0)
        {
            return !nameSegmentEvidence.HasPrimaryEvidence;
        }

        // Use strong term evidence when no primary concept is available.
        return nameSegmentEvidence.CanEvaluateStrongQueryEvidence
            && !nameSegmentEvidence.HasStrongCoOccurrence;
    }

    private static CodeExploreNaturalLanguageIntent ClassifyNaturalLanguageIntent(
        CodeExploreRequest request,
        CodeExploreQueryInterpretation interpretation)
    {
        // Honor an explicit impact mode before query classification.
        if (request.Mode == CodeExploreMode.Impact)
        {
            return CodeExploreNaturalLanguageIntent.Impact;
        }

        // Honor an explicit flow mode before query classification.
        if (request.Mode == CodeExploreMode.Flow)
        {
            return CodeExploreNaturalLanguageIntent.Flow;
        }

        // Classify relationship terms without tool identity terms.
        var relationshipQuery = RemoveKnownSemanticToolIds(request.Query);
        var relationshipAnalysis = CodeExploreQueryIntentPolicy.Analyze(relationshipQuery);

        // Select flow traversal for a detected flow request.
        if (relationshipAnalysis.Intent == CodeExploreRelationshipIntent.Flow)
        {
            return CodeExploreNaturalLanguageIntent.Flow;
        }

        // Select impact traversal for a detected impact request.
        if (relationshipAnalysis.Intent == CodeExploreRelationshipIntent.Impact)
        {
            return CodeExploreNaturalLanguageIntent.Impact;
        }

        // Keep tool explanations separate from declaration lookup.
        if (HasToolCapabilityExplanationFocus(interpretation))
        {
            return CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation;
        }

        // Use exact discovery when the query supplies a precise anchor.
        if (interpretation.PathLikeSpans.Count > 0
            || interpretation.StableSymbolIds.Count > 0
            || interpretation.QualifiedNames.Count > 0)
        {
            return CodeExploreNaturalLanguageIntent.Exact;
        }

        // Survey declarations when no narrower intent applies.
        return CodeExploreNaturalLanguageIntent.Survey;
    }

    private static string RemoveKnownSemanticToolIds(string query)
    {
        // Start with the original query text.
        var result = query;

        // Remove each known tool identifier before intent analysis.
        foreach (var toolId in SemanticToolIdFamilies.Keys)
        {
            result = result.Replace(toolId, " ", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    private static bool HasToolCapabilityExplanationFocus(CodeExploreQueryInterpretation interpretation)
    {
        // Collect term and tool identity evidence.
        var termSet = interpretation.Terms.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exactSet = interpretation.ExactIdentifiers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var capabilityTermCount = termSet.Count(ToolCapabilityIntentTerms.Contains);
        var familyCount = CountMentionedToolCapabilityFamilies(interpretation);
        var hasKnownToolId = MentionsKnownSemanticToolId(interpretation);

        // Detect wording that asks for an explanation or workflow guidance.
        var hasExplanationVerb = termSet.Contains("explain")
            || termSet.Contains("help")
            || termSet.Contains("improve")
            || termSet.Contains("efficient")
            || termSet.Contains("efficiency")
            || termSet.Contains("workflow")
            || termSet.Contains("workflows")
            || termSet.Contains("capability")
            || termSet.Contains("capabilities")
            || termSet.Contains("agentic");

        // Require explicit tool context for broad capability terms.
        var hasExplicitToolCapabilityContext = termSet.Contains("tool")
            || termSet.Contains("tools")
            || termSet.Contains("capability")
            || termSet.Contains("capabilities")
            || termSet.Contains("agentic")
            || termSet.Contains("workflow")
            || termSet.Contains("workflows")
            || exactSet.Any(identifier => identifier.Contains("Tool", StringComparison.Ordinal));

        // Combine direct identity evidence with broader explanation evidence.
        var isDirectKnownToolLookup = hasKnownToolId
            && exactSet.Count > 0
            && termSet.All(SemanticToolIdentityTerms.Contains);
        return isDirectKnownToolLookup
            || (hasKnownToolId && familyCount >= 2)
            || (hasKnownToolId && hasExplanationVerb)
            || (hasExplicitToolCapabilityContext && familyCount >= 2)
            || (hasExplicitToolCapabilityContext && hasExplanationVerb)
            || (hasExplicitToolCapabilityContext && capabilityTermCount >= 2);
    }

    private static int CountMentionedToolCapabilityFamilies(CodeExploreQueryInterpretation interpretation)
    {
        return GetMentionedToolCapabilityFamilies(interpretation).Count;
    }

    private static IReadOnlyList<string> GetMentionedToolCapabilityFamilies(
        CodeExploreQueryInterpretation interpretation)
    {
        // Collect families named by exact tool identifiers.
        var families = new List<string>();
        var semanticToolIdFamilies = GetMentionedSemanticToolIdFamilies(interpretation);

        // Add each explicit family once.
        foreach (var family in semanticToolIdFamilies)
        {
            AddMentionedToolCapabilityFamily(families, family, isMentioned: true);
        }

        // Expand exact tool mentions only with strong related evidence.
        if (semanticToolIdFamilies.Count > 0)
        {
            AddStronglyMentionedToolCapabilityFamilies(families, interpretation);
            var hasExplicitCompilerToolFocus = interpretation.Terms.Any(term =>
                term is "compiler" or "diagnostic" or "diagnostics");
            AddMentionedToolCapabilityFamily(families, CSharpPatternSearchToolFamily, hasExplicitCompilerToolFocus);
            AddMentionedToolCapabilityFamily(families, GeneratedCodeToolFamily, hasExplicitCompilerToolFocus);
            return families;
        }

        // Infer tool families from descriptive query terms.
        var hasCodeExploreFamily = HasAnyTermPair(interpretation, "code", "explore")
            || interpretation.ExactIdentifiers.Any(identifier => identifier.Contains("code_explore", StringComparison.OrdinalIgnoreCase)
                || identifier.Contains("CodeExplore", StringComparison.Ordinal));
        AddMentionedToolCapabilityFamily(families, CodeExploreToolFamily, hasCodeExploreFamily);
        AddMentionedToolCapabilityFamily(families, FindSymbolToolFamily, interpretation.Terms.Any(term => term is "symbol" or "symbols" or "lookup" or "declaration" or "declarations"));
        AddMentionedToolCapabilityFamily(families, FindReferencesToolFamily, interpretation.Terms.Any(term => term is "reference" or "references" or "usage" or "usages"));
        AddMentionedToolCapabilityFamily(families, FindImplementationsToolFamily, interpretation.Terms.Any(term => term is "implementation" or "implementations" or "override" or "overrides" or "derived"));
        AddMentionedToolCapabilityFamily(families, SymbolImpactToolFamily, interpretation.Terms.Any(term => term is "impact" or "blast" or "radius" or "affected" or "dependent" or "dependents"));
        AddMentionedToolCapabilityFamily(families, CallHierarchyToolFamily, interpretation.Terms.Any(term => term is "call" or "calls" or "caller" or "callers" or "hierarchy" or "flow"));
        var hasCompilerToolFocus = interpretation.Terms.Any(term => term is "compiler" or "diagnostic" or "diagnostics");
        AddMentionedToolCapabilityFamily(families, CSharpPatternSearchToolFamily, hasCompilerToolFocus);
        AddMentionedToolCapabilityFamily(families, GeneratedCodeToolFamily, hasCompilerToolFocus);
        return families;
    }

    private static void AddStronglyMentionedToolCapabilityFamilies(
        List<string> families,
        CodeExploreQueryInterpretation interpretation)
    {
        // Require paired terms for broad family names.
        var hasSymbolFamily = HasAnyTermPair(interpretation, "symbol", "lookup")
            || HasAnyTermPair(interpretation, "symbol", "declaration");
        var hasImplementationFamily = HasAnyTermPair(interpretation, "interface", "implementation")
            || HasAnyTermPair(interpretation, "implementation", "override")
            || HasAnyTermPair(interpretation, "derived", "override");
        var hasImpactFamily = HasAnyTermPair(interpretation, "impact", "analysis")
            || HasAnyTermPair(interpretation, "blast", "radius");

        // Add families supported by the paired evidence.
        AddMentionedToolCapabilityFamily(
            families,
            CodeExploreToolFamily,
            HasAnyTermPair(interpretation, "code", "explore"));
        AddMentionedToolCapabilityFamily(
            families,
            FindSymbolToolFamily,
            hasSymbolFamily);
        AddMentionedToolCapabilityFamily(
            families,
            FindReferencesToolFamily,
            HasAnyTermPair(interpretation, "reference", "usage"));
        AddMentionedToolCapabilityFamily(
            families,
            FindImplementationsToolFamily,
            hasImplementationFamily);
        AddMentionedToolCapabilityFamily(
            families,
            SymbolImpactToolFamily,
            hasImpactFamily);
        AddMentionedToolCapabilityFamily(
            families,
            CallHierarchyToolFamily,
            HasAnyTermPair(interpretation, "call", "hierarchy"));
    }

    private static bool ShouldExpandSemanticToolSurvey(CodeExploreQueryInterpretation interpretation)
    {
        var hasSemanticFocus = interpretation.Terms.Any(term => term is "semantic" or "semantics");
        return hasSemanticFocus
            && !HasDistinctiveExactSymbolFocus(interpretation)
            && (!MentionsKnownSemanticToolId(interpretation)
                || interpretation.Terms.Contains("tools", StringComparer.OrdinalIgnoreCase));
    }

    private static bool HasDistinctiveExactSymbolFocus(CodeExploreQueryInterpretation interpretation)
    {
        return interpretation.ExactIdentifiers.Any(identifier =>
            !ToolCapabilityIntentTerms.Contains(identifier)
            && !SemanticToolIdFamilies.ContainsKey(identifier)
            && !SemanticToolNameContainsKnownFamily(identifier));
    }

    private static bool MentionsKnownSemanticToolId(CodeExploreQueryInterpretation interpretation)
    {
        return GetMentionedSemanticToolIdFamilies(interpretation).Count > 0;
    }

    private static IReadOnlyList<string> GetMentionedSemanticToolIdFamilies(
        CodeExploreQueryInterpretation interpretation)
    {
        return interpretation.ExactIdentifiers
            .Concat(interpretation.Terms)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(token => SemanticToolIdFamilies.GetValueOrDefault(token))
            .Where(static family => family is not null)
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static void AddMentionedToolCapabilityFamily(
        List<string> families,
        string family,
        bool isMentioned)
    {
        // Keep one entry for each mentioned family.
        if (isMentioned && !families.Contains(family, StringComparer.Ordinal))
        {
            families.Add(family);
        }
    }

    private static bool HasAnyTermPair(
        CodeExploreQueryInterpretation interpretation,
        string first,
        string second)
    {
        return HasCodeExploreTermConcept(interpretation, first)
            && HasCodeExploreTermConcept(interpretation, second);
    }

    private static bool HasCodeExploreTermConcept(
        CodeExploreQueryInterpretation interpretation,
        string expected)
    {
        var expectedVariants = CreateCodeExploreTermVariants(expected);
        return interpretation.Terms.Any(term => CreateCodeExploreTermVariants(term)
            .Any(variant => expectedVariants.Contains(variant, StringComparer.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> ExtractCodeExploreTokens(string query)
    {
        // Buffer unquoted token characters.
        var builder = new StringBuilder(query.Length);

        // Scan the query and preserve quoted path spans.
        for (var index = 0; index < query.Length; index++)
        {
            // Read the next character.
            var character = query[index];

            // Check whether a quote starts a path span.
            if (character is '"' or '\'' or '`')
            {
                // Find the matching quote.
                var closing = query.IndexOf(character, index + 1);

                // Preserve valid quoted paths as a single token.
                if (closing > index && NormalizeCodeExplorePathSpanToken(query[index..(closing + 1)]) is not null)
                {
                    // Emit buffered text before the quoted path.
                    if (builder.Length > 0)
                    {
                        yield return TrimCodeExploreToken(builder.ToString());
                        builder.Clear();
                    }

                    // Emit the path and skip its closing quote.
                    yield return query[index..(closing + 1)];
                    index = closing;
                    continue;
                }
            }

            // Retain characters that can form names or paths.
            if (char.IsLetterOrDigit(character) || character is '_' or '.' or ':' or '/' or '\\' or '-' or '`' or '+')
            {
                builder.Append(character);
                continue;
            }

            // Emit the buffered token at a separator.
            if (builder.Length > 0)
            {
                var token = TrimCodeExploreToken(builder.ToString());

                // Exclude tokens that contain only punctuation.
                if (token.Length > 0)
                {
                    yield return token;
                }

                builder.Clear();
            }
        }

        // Emit the final buffered token.
        if (builder.Length > 0)
        {
            var token = TrimCodeExploreToken(builder.ToString());

            // Exclude an empty token after trimming.
            if (token.Length > 0)
            {
                yield return token;
            }
        }
    }

    private static string TrimCodeExploreToken(string token)
    {
        return token.Trim(' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}', '<', '>', '"', '\'', '`');
    }

    private static bool IsCodeExploreExactIdentifier(string value)
    {
        return value.Length > 1
            && SyntaxFacts.IsValidIdentifier(value)
            && (value[1..].Any(char.IsUpper)
                || value.Any(char.IsDigit)
                || value.Contains('_', StringComparison.Ordinal));
    }

    private static bool IsQualifiedIdentifierName(string value)
    {
        var normalized = value.StartsWith(GlobalNamespaceAlias, StringComparison.Ordinal)
            ? value[GlobalNamespaceAlias.Length..]
            : value;
        return normalized.Contains('.')
            && normalized.Split('.', StringSplitOptions.RemoveEmptyEntries).All(part => SyntaxFacts.IsValidIdentifier(part));
    }

    private static string CreateCodeExploreCatalogKey(WorkspaceId workspaceId, AdvancedSemanticSnapshot snapshot)
    {
        var scope = string.Join(',', snapshot.Solution.ProjectIds.Select(id => id.Id.ToString("N")).Order(StringComparer.Ordinal));
        return $"{workspaceId.Value:D}:{snapshot.Generation}:{ComputeSha256(scope)}";
    }

    private static string NormalizeComparableName(string value)
    {
        var normalized = NormalizeSymbolAnchor(value)
            .Replace(GlobalNamespaceAlias, string.Empty, StringComparison.Ordinal)
            .Replace('+', '.')
            .Trim();
        return normalized.ToLowerInvariant();
    }

    private static void AddCodeExploreTerms(HashSet<string> terms, string value)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCodeExploreTerms(terms, ignored, value);
    }

    private static HashSet<string> CreateCanonicalCodeExploreTermSet(IEnumerable<string> values)
    {
        // Collect normalized literal terms.
        var literalTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Add terms from each supplied value.
        foreach (var value in values)
        {
            AddCodeExploreTerms(literalTerms, value);
        }

        // Merge equivalent terms into their canonical forms.
        return literalTerms
            .Select(CanonicalCodeExploreTerm)
            .Where(term => term.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void AddCodeExploreTerms(
        HashSet<string> terms,
        HashSet<string> ignored,
        string value)
    {
        // Split the text into words before splitting identifier segments.
        foreach (var part in SplitCodeExploreWords(value))
        {
            // Process each segment as a separate query term.
            foreach (var segment in SplitIdentifierSegments(part))
            {
                // Normalize the segment for case-insensitive matching.
                var term = segment.ToLowerInvariant();

                // Skip segments below the minimum term length.
                if (term.Length < CodeExploreTermNormalizer.MinimumTermLength)
                {
                    continue;
                }

                // Record stop words without adding discovery terms.
                if (NaturalLanguageStopWords.Contains(term))
                {
                    ignored.Add(term);
                    continue;
                }

                // Retain the useful normalized term.
                AddNormalizedCodeExploreTerm(terms, term);
            }
        }
    }

    private static void AddNormalizedCodeExploreTerm(HashSet<string> terms, string term)
    {
        terms.Add(term);
    }

    private static IReadOnlyList<string> CreateCodeExploreTermVariants(string term)
    {
        return CodeExploreTermNormalizer.CreateVariants(term);
    }

    private static IEnumerable<string> SplitCodeExploreWords(string value)
    {
        // Buffer word characters until a separator is found.
        var builder = new StringBuilder(value.Length);

        // Scan each character for word boundaries.
        foreach (var character in value)
        {
            // Keep letters, digits, and identifier separators together.
            if (char.IsLetterOrDigit(character) || character == '_')
            {
                builder.Append(character);
                continue;
            }

            // Emit the completed word at a separator.
            if (builder.Length > 0)
            {
                yield return builder.ToString();
                builder.Clear();
            }
        }

        // Emit the final word without a trailing separator.
        if (builder.Length > 0)
        {
            yield return builder.ToString();
        }
    }

    private static IEnumerable<string> SplitIdentifierSegments(string value)
    {
        // Split underscore-separated identifier parts.
        foreach (var part in value.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            // Skip empty identifier parts.
            if (part.Length == 0)
            {
                continue;
            }

            // Keep plural uppercase acronyms intact.
            if (part.Length > CodeExploreTermNormalizer.MinimumTermLength
                && part.EndsWith('s')
                && part[..^1].All(char.IsUpper))
            {
                yield return part;
                continue;
            }

            // Track the start of the current identifier segment.
            var start = 0;

            // Find case and digit transitions within this part.
            for (var index = 1; index < part.Length; index++)
            {
                // Compare adjacent characters for a word boundary.
                var previous = part[index - 1];
                var current = part[index];
                var next = index + 1 < part.Length ? part[index + 1] : '\0';
                var startsNewWord = (char.IsUpper(current) && (char.IsLower(previous) || (char.IsUpper(previous) && char.IsLower(next))))
                    || (char.IsDigit(current) && !char.IsDigit(previous))
                    || (!char.IsDigit(current) && char.IsDigit(previous));

                // Continue until a new segment starts.
                if (!startsNewWord)
                {
                    continue;
                }

                // Emit the segment before this boundary.
                if (index > start)
                {
                    yield return part[start..index];
                }

                // Start the next segment at the boundary.
                start = index;
            }

            // Emit the remaining identifier segment.
            if (start < part.Length)
            {
                yield return part[start..];
            }
        }
    }

    private static bool IsCSharpPathSpan(string value)
    {
        return !value.Any(char.IsWhiteSpace)
            && value.Contains(".cs", StringComparison.OrdinalIgnoreCase)
            && (value.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || value.Contains('/')
                || value.Contains('\\'));
    }

    private static string? NormalizeCodeExplorePathSpanToken(string value)
    {
        // Identify quoted paths and optional path labels.
        var quoted = value.Length > 2 && value[0] is '"' or '\'' or '`' && value[^1] == value[0];
        var token = TrimCodeExploreToken(value);
        var labelSeparator = token.IndexOf(':');

        // Remove supported labels before path matching.
        if (labelSeparator > 0)
        {
            // Read the text before the label separator.
            var label = token[..labelSeparator];

            // Accept only known path labels.
            if (label.Equals("path", StringComparison.OrdinalIgnoreCase)
                || label.Equals("file", StringComparison.OrdinalIgnoreCase)
                || label.Equals("source", StringComparison.OrdinalIgnoreCase))
            {
                token = token[(labelSeparator + 1)..];
            }
        }

        // Find the C# extension before checking line suffixes.
        var extensionIndex = token.LastIndexOf(".cs", StringComparison.OrdinalIgnoreCase);

        // Strip supported line suffixes after the extension.
        if (extensionIndex >= 0)
        {
            // Locate any text after the extension.
            var suffixStart = extensionIndex + ".cs".Length;

            // Check a nonempty suffix for a line reference.
            if (suffixStart < token.Length)
            {
                // Read the trailing line reference.
                var suffix = token[suffixStart..];

                // Remove a colon followed by a line number.
                if (suffix.StartsWith(":", StringComparison.Ordinal)
                    && suffix[1..].All(char.IsDigit))
                {
                    token = token[..suffixStart];
                }

                // Remove a fragment followed by a line number.
                else if (suffix.StartsWith("#L", StringComparison.OrdinalIgnoreCase)
                    && suffix[2..].All(char.IsDigit))
                {
                    token = token[..suffixStart];
                }
            }
        }

        // Return only a valid C# path span.
        return IsCSharpPathSpan(token) || (quoted && token.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            ? token
            : null;
    }

    private static bool CandidateCoversTerm(CodeExploreDeclarationCatalogEntry entry, string term)
    {
        return CatalogTermsCoverTerm(entry.Terms, term);
    }

    private static CodeExploreTermCoverage[] GetCodeExploreTermCoverage(
        IReadOnlyList<string> catalogTerms,
        IReadOnlyList<string> queryTerms)
    {
        // Keep the strongest match for each canonical query term.
        return
        [
            .. queryTerms
                .Select(term => new CodeExploreTermCoverage(
                    term,
                    CanonicalCodeExploreTerm(term),
                    GetCatalogTermMatchStrength(catalogTerms, term)))
                .Where(coverage => coverage.Strength > 0)
                .GroupBy(coverage => coverage.CanonicalTerm, StringComparer.OrdinalIgnoreCase)
                .Select(group => group
                    .OrderByDescending(coverage => coverage.Strength)
                    .ThenBy(coverage => coverage.QueryTerm, StringComparer.OrdinalIgnoreCase)
                    .First()),
        ];
    }

    private static bool CatalogTermsCoverTerm(IReadOnlyList<string> catalogTerms, string term)
    {
        return GetCatalogTermMatchStrength(catalogTerms, term) > 0;
    }

    private static double GetCatalogTermMatchStrength(
        IReadOnlyList<string> catalogTerms,
        string term)
    {
        return CodeExploreTermNormalizer.CreateWeightedVariants(term)
            .Select(variant => GetCatalogVariantMatchStrength(catalogTerms, variant))
            .DefaultIfEmpty(0)
            .Max();
    }

    private static double GetCatalogVariantMatchStrength(
        IReadOnlyList<string> catalogTerms,
        CodeExploreTermVariant variant)
    {
        // Assign the base strength for this normalization variant.
        var baseStrength = variant.Kind switch
        {
            CodeExploreTermVariantKind.Literal => 1.0,
            CodeExploreTermVariantKind.Stem => CodeExploreRelevancePolicy.StemMatchMultiplier,
            CodeExploreTermVariantKind.Alias => CodeExploreRelevancePolicy.AliasMatchMultiplier,
            _ => 0,
        };

        // Ignore unsupported variants.
        if (baseStrength == 0)
        {
            return 0;
        }

        // Preserve full strength for an exact catalog term.
        if (catalogTerms.Contains(variant.Value, StringComparer.OrdinalIgnoreCase))
        {
            return baseStrength;
        }

        // Reduce strength for a sufficiently long prefix match.
        return variant.Value.Length >= CodeExploreCandidateRetriever.MinimumPrefixTermLength
            && catalogTerms.Any(catalogTerm => catalogTerm.StartsWith(
                variant.Value,
                StringComparison.OrdinalIgnoreCase))
                    ? baseStrength * CodeExploreRelevancePolicy.PrefixCoverageMultiplier
                    : 0;
    }

    private static string CanonicalCodeExploreTerm(string term)
    {
        return CodeExploreTermNormalizer.TryCreateCanonicalTerm(term, out var canonicalTerm)
            ? canonicalTerm
            : term;
    }

    private static bool PathSpanMatchesEntry(string path, CodeExploreDeclarationCatalogEntry entry)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        var relative = entry.RelativeFilePath.Replace('\\', '/').Trim('/');
        return relative.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || relative.EndsWith('/' + normalized, StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(relative).Equals(normalized, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IdentifierMatchesEntry(string identifier, CodeExploreDeclarationCatalogEntry entry)
    {
        return string.Equals(NormalizeComparableName(entry.Name), identifier, StringComparison.OrdinalIgnoreCase)
            || string.Equals(NormalizeComparableName(entry.MetadataName), identifier, StringComparison.OrdinalIgnoreCase)
            || string.Equals(NormalizeComparableName(StripParameters(entry.DisplayName)), identifier, StringComparison.OrdinalIgnoreCase);
    }

    private static int CalculateDistinctiveIdentifierPrefixScore(string identifier, string declarationName)
    {
        // Normalize both names before prefix comparison.
        var identifierKey = CreateIdentifierSearchKey(identifier);
        var declarationKey = CreateIdentifierSearchKey(declarationName);

        // Reject short names and names without a longer matching prefix.
        if (identifierKey.Length < CodeExploreCandidateRetriever.MinimumFuzzyNameLength
            || declarationKey.Length <= identifierKey.Length
            || !declarationKey.StartsWith(identifierKey, StringComparison.Ordinal))
        {
            return 0;
        }

        // Give tool-style identifiers a stronger suffix match.
        return identifier.Contains('_', StringComparison.Ordinal)
            && declarationKey.Equals(identifierKey + "tool", StringComparison.Ordinal)
            ? 800
            : 150;
    }

    private static bool QualifiedNameMatchesEntry(
        string qualifiedName,
        CodeExploreDeclarationCatalogEntry entry)
    {
        return entry.QualifiedNames.Any(name =>
            string.Equals(name, qualifiedName, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith('.' + qualifiedName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsQualifiedNameComponent(
        string identifier,
        IReadOnlyList<string> qualifiedNames)
    {
        return qualifiedNames.Any(qualifiedName => qualifiedName
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Any(component => string.Equals(component, identifier, StringComparison.OrdinalIgnoreCase)));
    }

    private static string CreateIdentifierSearchKey(string value)
    {
        return string.Concat(value
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant));
    }

    private static bool IsCommonCodeExploreTerm(
        string term,
        IReadOnlyDictionary<string, int> termCounts,
        int catalogEntryCount)
    {
        var count = termCounts.GetValueOrDefault(term);
        var threshold = Math.Max(25, catalogEntryCount / 12);
        return count > threshold;
    }

    private static bool HasContainingTypeCorroboration(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation)
    {
        // Collect terms from declaration containers.
        var containerTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Add the containing type when present.
        if (!string.IsNullOrWhiteSpace(entry.ContainingType))
        {
            AddCodeExploreTerms(containerTerms, entry.ContainingType);
        }

        // Add namespace terms when present.
        if (!string.IsNullOrWhiteSpace(entry.ContainingNamespace))
        {
            AddCodeExploreTerms(containerTerms, entry.ContainingNamespace);
        }

        // Compare direct name concepts with additional container concepts.
        var directConcepts = interpretation.Terms
            .Where(term => CatalogTermsCoverTerm(entry.NameTerms, term))
            .Select(CanonicalCodeExploreTerm)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var containerTermArray = containerTerms.ToArray();
        var containerConcepts = interpretation.Terms
            .Where(term => CatalogTermsCoverTerm(containerTermArray, term))
            .Select(CanonicalCodeExploreTerm)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return directConcepts.Count > 0
            && containerConcepts.Except(directConcepts, StringComparer.OrdinalIgnoreCase).Any();
    }

    private static bool HasTestFocus(CodeExploreQueryInterpretation interpretation)
    {
        return interpretation.Terms.Any(term => term is "test" or "tests" or "testing")
            || interpretation.ExactIdentifiers.Any(identifier => identifier.Contains("Test", StringComparison.Ordinal));
    }

    private static bool HasGeneratedFocus(CodeExploreQueryInterpretation interpretation)
    {
        return interpretation.Terms.Any(term => term is "generated" or "generator" or "sourcegenerated");
    }

    private static bool HasKindFocus(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation)
    {
        // Match explicit kind terms to compatible declaration kinds.
        var kind = entry.Kind.ToLowerInvariant();
        return interpretation.Terms.Any(term => term switch
        {
            "class" or "type" => kind is "class" or "struct" or "record" or "interface" or "namedtype",
            "interface" => kind == "interface",
            "method" or "function" => kind is "method" or "constructor" or "localfunction",
            "property" => kind == "property",
            "field" => kind == "field",
            "enum" => kind == "enum",
            "delegate" => kind == "delegate",
            _ => false,
        });
    }

    private static int CalculateKindRelevanceAdjustment(
        CodeExploreDeclarationCatalogEntry entry,
        CodeExploreQueryInterpretation interpretation,
        int coveredTermCount,
        CodeExploreSelectionReason reasons)
    {
        // Collect kind and behavior focus for relevance scoring.
        var kind = entry.Kind.ToLowerInvariant();
        var behaviorFocused = HasBehaviorFocus(interpretation);
        var explicitKindFocus = HasKindFocus(entry, interpretation);

        // Weight declaration kinds according to query focus.
        var baseAdjustment = kind switch
        {
            "method" or "constructor" or "localfunction" => behaviorFocused ? 150 : 110,
            "class" or "record" or "struct" or "interface" or "namedtype" or "delegate" => 90,
            "property" or "event" => explicitKindFocus || coveredTermCount > 1 ? 35 : 5,
            "enum" => explicitKindFocus ? 60 : 20,
            "field" => explicitKindFocus || (reasons & CodeExploreSelectionReason.QualifiedName) != 0 ? 20 : -45,
            "enummember" => explicitKindFocus ? 10 : -70,
            _ => 0,
        };

        // Boost explicit qualified or pinned declarations.
        if ((reasons & (CodeExploreSelectionReason.QualifiedName | CodeExploreSelectionReason.Pinned)) != 0)
        {
            baseAdjustment += 60;
        }

        return baseAdjustment;
    }

    private static bool IsWeakLowSignalCandidate(
        CodeExploreDeclarationCatalogEntry entry,
        int coveredTermCount,
        CodeExploreSelectionReason reasons)
    {
        // Preserve candidates with explicit or corroborating evidence.
        if ((reasons & (CodeExploreSelectionReason.Pinned
            | CodeExploreSelectionReason.ExactIdentifier
            | CodeExploreSelectionReason.QualifiedName
            | CodeExploreSelectionReason.MultiTerm
            | CodeExploreSelectionReason.CoLocated
            | CodeExploreSelectionReason.GraphConnected)) != 0)
        {
            return false;
        }

        // Treat isolated low-signal member matches as weak evidence.
        var kind = entry.Kind.ToLowerInvariant();
        return coveredTermCount <= 1
            && (kind is "field" or "property" or "event" or "enummember");
    }

    private static bool HasBehaviorFocus(CodeExploreQueryInterpretation interpretation)
    {
        return interpretation.Terms.Any(term => term is "flow" or "call" or "caller" or "callee" or "dispatch" or "execute" or "execution" or "behavior" or "behaviour" or "implementation" or "handle" or "process");
    }

    private static CodeExploreCandidateTier MinTier(
        CodeExploreCandidateTier left,
        CodeExploreCandidateTier right)
    {
        return (int)left <= (int)right ? left : right;
    }

    private static int KindSortRank(string kind)
    {
        // Order declaration kinds from containers to lower-signal members.
        return kind.ToLowerInvariant() switch
        {
            "class" or "interface" or "struct" or "record" or "namedtype" => 0,
            "constructor" => 1,
            "method" or "localfunction" => 2,
            "property" => 3,
            "field" => 4,
            "enum" or "delegate" => 5,
            _ => 6,
        };
    }

    private IReadOnlyList<string> CreateAmbiguityGroups(
        IReadOnlyList<CodeExploreRankedCandidate> ranked,
        IReadOnlySet<string> selectedIds)
    {
        return ranked
            .GroupBy(candidate => candidate.AmbiguityGroup, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1 && group.Any(candidate => selectedIds.Contains(candidate.Entry.Identity.Id)))
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Take(_options.MaximumAmbiguityGroups)
            .Select(group => $"{group.Key}: {group.Count()} candidates")
            .ToArray();
    }

    private static string CreateAmbiguityKey(CodeExploreDeclarationCatalogEntry entry)
    {
        var container = entry.ContainingType ?? entry.ContainingNamespace ?? entry.ProjectName;
        return string.IsNullOrWhiteSpace(container)
            ? entry.Name
            : $"{container}.{entry.Name}";
    }

    private static string CreateNaturalLanguageSelectionReason(
        CodeExploreRankedCandidate candidate,
        bool selected,
        CodeExploreNaturalLanguageIntent intent)
    {
        // Choose the description prefix from selection state.
        var prefix = selected ? "Selected" : "Retained";

        // Explain explicit declaration matches first.
        if (HasExactCandidateReason(candidate.Reasons))
        {
            return $"{prefix} because the query explicitly identifies this declaration.";
        }

        // Explain each role in a tool capability result.
        if (intent == CodeExploreNaturalLanguageIntent.ToolCapabilityExplanation)
        {
            // Identify the model-facing tool definition.
            if (IsSemanticToolDefinitionEntry(candidate.Entry))
            {
                return $"{prefix} as a model-facing semantic tool definition.";
            }

            // Identify the public tool implementation.
            if (IsSemanticToolTypeEntry(candidate.Entry))
            {
                return $"{prefix} as a public semantic tool implementation.";
            }

            // Identify where the host composes tools.
            if (IsToolCompositionEntry(candidate.Entry))
            {
                return $"{prefix} to show where semantic tools are composed for agent use.";
            }

            // Identify the shared service contract.
            if (IsSemanticServiceContractEntry(candidate.Entry))
            {
                return $"{prefix} as a public semantic exploration service contract.";
            }
        }

        // Use the general evidence description for other candidates.
        return $"{prefix} because it {FormatSelectionReasons(candidate.Reasons)}.";
    }

    private static string FormatSelectionReasons(CodeExploreSelectionReason reasons)
    {
        // Collect the evidence descriptions in a stable order.
        var descriptions = new List<string>();

        // Describe verified declaration-name evidence.
        if (reasons.HasFlag(CodeExploreSelectionReason.NameSegment))
        {
            descriptions.Add(reasons.HasFlag(CodeExploreSelectionReason.MultiTerm)
                ? "matches multiple query concepts in its declaration name"
                : "matches a catalog-verified declaration-name segment");
        }

        // Describe broader multi-term evidence without a name segment.
        else if (reasons.HasFlag(CodeExploreSelectionReason.MultiTerm))
        {
            descriptions.Add("matches multiple query terms");
        }

        // Include supporting container evidence.
        if (reasons.HasFlag(CodeExploreSelectionReason.ContainingType))
        {
            descriptions.Add("is corroborated by its containing type");
        }

        // Include the requested focus when it matched.
        if (reasons.HasFlag(CodeExploreSelectionReason.UserFocus))
        {
            descriptions.Add("matches the requested focus");
        }

        // Include compiler-known relationship evidence.
        if (reasons.HasFlag(CodeExploreSelectionReason.GraphConnected))
        {
            descriptions.Add("is connected by compiler-known relationships");
        }

        // Use a general description only when no specific reason exists.
        return descriptions.Count == 0
            ? "matches the natural-language question"
            : string.Join(" and ", descriptions);
    }

    private int ResolveNaturalLanguageCandidateSummaryLimit(
        int maximumSourceCharacters,
        int pinnedSummaryCount,
        int selectedSummaryCount)
    {
        // Use the configured count when adaptive sizing is disabled.
        if (!_options.AdaptiveSizingEnabled || _options.MaximumNaturalLanguageCandidateSummaries == int.MaxValue)
        {
            return Math.Max(0, _options.MaximumNaturalLanguageCandidateSummaries - pinnedSummaryCount);
        }

        // Reserve pinned summaries before applying the adaptive count.
        var budgetedSummaries = Math.Max(1, maximumSourceCharacters / 512);
        var budgetedNonPinnedSummaries = Math.Max(
            0,
            Math.Min(_options.MaximumNaturalLanguageCandidateSummaries, budgetedSummaries) - pinnedSummaryCount);
        return Math.Min(
            Math.Max(selectedSummaryCount, budgetedNonPinnedSummaries),
            Math.Max(0, _options.MaximumNaturalLanguageCandidateSummaries - pinnedSummaryCount));
    }

    private int EstimateReservedCodeExploreCharacters(
        CodeExploreQueryInterpretation interpretation,
        CodeExploreDiscoverySummary? discovery)
    {
        var reserved = 256
            + (interpretation.Terms.Count * 16)
            + (interpretation.PathLikeSpans.Count * 48)
            + ((discovery?.SelectedCount ?? 0) * 64);
        return Math.Min(_options.MaximumMetadataReservationCharacters, reserved);
    }

    private static bool IsUsefulCodeExploreSection(CodeExploreFileSection section)
    {
        // Exclude sections without visible source lines.
        if (section.Source.NumberedLines.Count == 0)
        {
            return false;
        }

        return true;
    }

    private static bool IsTestProjectNameOrPath(string projectName, string relativePath)
    {
        // Normalize the path before checking directory names.
        var normalizedPath = relativePath.Replace('\\', '/');
        var pathSegments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Accept a test directory independently of the file name.
        if (pathSegments.Take(Math.Max(0, pathSegments.Length - 1)).Any(IsTestPathSegment))
        {
            return true;
        }

        // Check project and file names when directories are inconclusive.
        var fileStem = Path.GetFileNameWithoutExtension(normalizedPath);
        return IsTestName(projectName) || IsTestFileStem(fileStem);
    }

    private static bool IsTestPathSegment(string segment)
    {
        return TestPathSegments.Contains(segment) || HasPascalCaseTestSuffix(segment);
    }

    private static bool IsTestFileStem(string fileStem)
    {
        // Recognize conventional test file prefixes.
        if (fileStem.StartsWith("test_", StringComparison.OrdinalIgnoreCase)
            || fileStem.StartsWith("test.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return HasDelimitedTestToken(fileStem) || HasPascalCaseTestSuffix(fileStem);
    }

    private static bool IsTestName(string name)
    {
        return name
                .Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
                .Any(TestNameTokens.Contains)
            || HasPascalCaseTestSuffix(name);
    }

    private static bool HasDelimitedTestToken(string name)
    {
        return TestNameTokens.Any(token =>
            name.EndsWith('.' + token, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith('-' + token, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith('_' + token, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasPascalCaseTestSuffix(string name)
    {
        return TestNameSuffixes.Any(suffix =>
            name.Length > suffix.Length
            && name.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static bool IsTestSourceCandidate(CodeExploreSectionCandidate candidate)
    {
        return IsTestProjectNameOrPath(
            candidate.Location?.ProjectName ?? string.Empty,
            candidate.FilePath);
    }

    private async Task<CodeExploreSymbolResolution> ResolveCodeExploreSymbolIdAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        IReadOnlyList<CodeExplorePathAnchor> pathAnchors,
        int maximumAlternatives,
        CodeExploreAnchor anchor,
        List<CodeExploreAnchorResolution> resolutions,
        List<CodeExploreSectionCandidate> candidates,
        CancellationToken cancellationToken)
    {
        // Resolve the stable identity in the current snapshot.
        var groups = await ResolveSymbolGroupsInSnapshotAsync(snapshot, anchor.Value, pathAnchors, cancellationToken);

        // Report an identity that is not loaded.
        if (groups.Count == 0)
        {
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.NotFound,
                null,
                null,
                [],
                ModelVisibleStructuredFact.Exact(
                    "The stable symbol id is not loaded in the current semantic workspace.")));
            return new(false);
        }

        // Locate declarations allowed by the invocation policy.
        var locatedGroups = await LocateAllowedSymbolGroupsAsync(snapshot, projection, sourceReader, groups, cancellationToken);

        // Omit identities without allowed source evidence.
        if (locatedGroups.Count == 0)
        {
            resolutions.Add(CreatePolicyOmittedSymbolResolution(anchor));
            return new(false);
        }

        // Preserve ambiguity between allowed declarations.
        if (locatedGroups.Count > 1)
        {
            var alternativesCapped = locatedGroups.Count > maximumAlternatives;
            var alternatives = locatedGroups
                .Take(maximumAlternatives)
                .Select(group => new CodeExploreAlternative(group.Group.Identity, group.Location))
                .ToArray();
            var selected = locatedGroups[0];
            var reason = alternativesCapped
                ? GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceStableSymbolAmbiguousCapped)
                : GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceStableSymbolAmbiguous);
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.Ambiguous,
                selected.Group.Identity,
                selected.Location,
                alternatives,
                reason));
            return new(alternativesCapped);
        }

        // Record the single resolved identity and location.
        var resolved = locatedGroups[0];
        resolutions.Add(new CodeExploreAnchorResolution(
            anchor.Value,
            anchor.Kind,
            CodeExploreResolutionOutcome.Resolved,
            resolved.Group.Identity,
            resolved.Location,
            [],
            ModelVisibleStructuredFact.Exact("Stable symbol id resolved exactly.")));

        // Set source priority from the anchor.
        var sourceImportance = ResolveAnchorSourceImportance(anchor);

        // Add source for each resolved symbol.
        foreach (var symbol in resolved.Group.Symbols)
        {
            await AddSymbolSourceCandidatesAsync(
                snapshot,
                projection,
                sourceReader,
                symbol,
                anchor,
                NaturalLanguageAnchorSourceReason,
                sourceImportance,
                1,
                candidates,
                cancellationToken);
        }

        return new(false);
    }

    private async Task<CodeExploreSymbolResolution> ResolveCodeExploreSymbolNameAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRequest request,
        CodeExploreAnchor anchor,
        List<CodeExploreAnchorResolution> resolutions,
        List<CodeExploreSectionCandidate> candidates,
        CancellationToken cancellationToken)
    {
        // Find exact declarations before grouping their identities.
        var symbols = await FindExactCodeExploreSymbolsAsync(
            snapshot,
            anchor.Value,
            request.PathAnchors,
            cancellationToken);
        var groups = GroupSymbolsByIdentity(symbols);

        // Report an anchor with no matching declaration.
        if (groups.Count == 0)
        {
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.NotFound,
                null,
                null,
                [],
                ModelVisibleStructuredFact.Exact(
                    "No exact C# declaration matched the anchor in compiled projects.")));
            return new(false);
        }

        // Locate exact matches allowed by the invocation policy.
        var locatedGroups = await LocateAllowedSymbolGroupsAsync(snapshot, projection, sourceReader, groups, cancellationToken);

        // Omit matches without allowed source evidence.
        if (locatedGroups.Count == 0)
        {
            resolutions.Add(CreatePolicyOmittedSymbolResolution(anchor));
            return new(false);
        }

        // Bound alternatives and detect conflicting ownership.
        var alternativesCapped = locatedGroups.Count > request.Limits.MaximumAlternatives;
        var selected = locatedGroups[0];
        var alternatives = locatedGroups
            .Take(request.Limits.MaximumAlternatives)
            .Select(group => new CodeExploreAlternative(group.Group.Identity, group.Location))
            .ToArray();
        var allowedGroups = locatedGroups.Select(group => group.Group).ToArray();
        var hasStableIdentityCollision = HasStableIdentityCollision(allowedGroups);

        // Describe exact resolution or retained ambiguity.
        var outcome = locatedGroups.Count == 1
            ? CodeExploreResolutionOutcome.Resolved
            : CodeExploreResolutionOutcome.Ambiguous;
        var reason = locatedGroups.Count == 1
            ? "Exact symbol anchor resolved to one declaration identity."
            : hasStableIdentityCollision
                ? GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceExactSymbolOwnershipAmbiguous)
                : alternativesCapped
                    ? GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceExactSymbolAmbiguousCapped)
                    : GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceExactSymbolAmbiguous);
        resolutions.Add(new CodeExploreAnchorResolution(
            anchor.Value,
            anchor.Kind,
            outcome,
            selected.Group.Identity,
            selected.Location,
            alternatives,
            ModelVisibleStructuredFact.Exact(reason)));
        var sourceImportance = ResolveAnchorSourceImportance(anchor);

        // Withhold declaration source when the same stable identity has conflicting ownership.
        if (!hasStableIdentityCollision || locatedGroups.Count == 1)
        {
            // Add source only for admitted alternatives.
            foreach (var group in locatedGroups.Take(request.Limits.MaximumAlternatives))
            {
                // Include each symbol in this alternative.
                foreach (var symbol in group.Group.Symbols)
                {
                    await AddSymbolSourceCandidatesAsync(
                        snapshot,
                        projection,
                        sourceReader,
                        symbol,
                        anchor,
                        "Exact symbol declaration source.",
                        sourceImportance,
                        1,
                        candidates,
                        cancellationToken);
                }
            }
        }

        return new(alternativesCapped);
    }

    private async Task<CodeExploreSymbolResolution> ResolveCodeExplorePathAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        int maximumAlternatives,
        CodeExploreAnchor anchor,
        List<CodeExploreAnchorResolution> resolutions,
        List<CodeExploreSectionCandidate> candidates,
        CancellationToken cancellationToken)
    {
        string fullPath;
        try
        {
            fullPath = NormalizeScope(anchor.Value, snapshot.RepositoryPath)
                ?? throw new ArgumentException("A path anchor must be non-empty.", nameof(anchor));
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException
            or UnauthorizedAccessException)
        {
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.Omitted,
                null,
                null,
                [],
                ModelVisibleStructuredFact.Exact(
                    "The C# path anchor is invalid or outside the repository scope.")));
            return new(false);
        }

        // Retain a relative path for result metadata.
        var relativePath = ToRepositoryRelativePath(fullPath, snapshot.RepositoryPath);

        // Reject a continuation from another workspace generation.
        if (anchor.ExpectedWorkspaceGeneration is { } expectedGeneration && expectedGeneration != snapshot.Generation)
        {
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.Omitted,
                null,
                new CodeExploreLocation(string.Empty, string.Empty, relativePath, CreateLineRange(anchor.Line ?? 1), false, false),
                [],
                ModelVisibleStructuredFact.Exact(
                    $"The continuation expected workspace generation {expectedGeneration}, but the current generation is {snapshot.Generation}.")));
            return new(false);
        }

        // Accept only C# source paths.
        if (!fullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.Unsupported,
                null,
                new CodeExploreLocation(string.Empty, string.Empty, relativePath, CreateLineRange(anchor.Line ?? 1), false, false),
                [],
                ModelVisibleStructuredFact.Exact(
                    "Only C# source paths are supported by this code_explore foundation.")));
            return new(false);
        }

        // Prefer loaded documents, reading an allowed disk path only when no document is loaded.
        var documents = FindDocumentsByPath(snapshot.Solution, fullPath);
        CodeExploreSourceText? sourceText = null;

        // Read disk source only without a loaded document.
        if (documents.Count == 0 && sourceReader.IsPathAllowed(fullPath))
        {
            try
            {
                sourceText = await sourceReader.ReadTextAsync(
                    fullPath,
                    _options.MaximumCurrentSourceFileBytes,
                    cancellationToken);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A missing root path may still identify a loaded file by name.
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException
                or IOException
                or InvalidOperationException
                or DecoderFallbackException)
            {
                resolutions.Add(new CodeExploreAnchorResolution(
                    anchor.Value,
                    anchor.Kind,
                    CodeExploreResolutionOutcome.Omitted,
                    null,
                    new CodeExploreLocation(string.Empty, string.Empty, relativePath, CreateLineRange(anchor.Line ?? 1), false, false),
                    [],
                    ModelVisibleStructuredFact.Exact(
                        $"The confined C# path could not be read for code exploration: {exception.GetType().Name}.")));
                return new(false);
            }
        }

        // Resolve a missing bare filename only within allowed loaded paths, preserving ambiguity.
        var isBareFileName = !anchor.Value.Contains('/') && !anchor.Value.Contains('\\');

        // Resolve a bare name against allowed loaded paths.
        if (documents.Count == 0 && sourceText is null && isBareFileName)
        {
            var matchingPaths = snapshot.Solution.Projects
                .SelectMany(project => project.Documents)
                .Select(document => document.FilePath)
                .OfType<string>()
                .Where(path => Path.GetFileName(path).Equals(anchor.Value, PathComparison)
                    && sourceReader.IsPathAllowed(path))
                .Select(Path.GetFullPath)
                .Distinct(PathComparer)
                .Order(PathComparer)
                .ToArray();

            // Use the single allowed loaded path.
            if (matchingPaths.Length == 1)
            {
                fullPath = matchingPaths[0];
                relativePath = ToRepositoryRelativePath(fullPath, snapshot.RepositoryPath);
                documents = FindDocumentsByPath(snapshot.Solution, fullPath);
            }

            // Preserve ambiguity between matching file names.
            else if (matchingPaths.Length > 1)
            {
                var fileAlternatives = matchingPaths.Take(maximumAlternatives)
                    .Select(path => ToRepositoryRelativePath(path, snapshot.RepositoryPath))
                    .Select(path => new CodeExploreAlternative(
                        new SemanticSymbolIdentity($"path:{path}", path, "Path"),
                        new CodeExploreLocation(string.Empty, string.Empty, path, CreateLineRange(1), false, false)))
                    .ToArray();
                resolutions.Add(new CodeExploreAnchorResolution(
                    anchor.Value,
                    anchor.Kind,
                    CodeExploreResolutionOutcome.Ambiguous,
                    null,
                    null,
                    fileAlternatives,
                    ModelVisibleStructuredFact.Exact("Multiple loaded C# files have this name.")));
                return new(matchingPaths.Length > maximumAlternatives);
            }
        }

        // Omit source outside the invocation path policy.
        if (!sourceReader.IsPathAllowed(fullPath))
        {
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.Omitted,
                null,
                new CodeExploreLocation(string.Empty, string.Empty, relativePath, CreateLineRange(anchor.Line ?? 1), false, false),
                [],
                ModelVisibleStructuredFact.Exact(
                    "The confined C# path is outside the invocation path policy.")));
            return new(false);
        }

        // Return disk-only evidence without a loaded document.
        if (documents.Count == 0)
        {
            // Report a missing path when no disk source exists.
            if (sourceText is null)
            {
                resolutions.Add(new CodeExploreAnchorResolution(
                    anchor.Value,
                    anchor.Kind,
                    CodeExploreResolutionOutcome.NotFound,
                    null,
                    new CodeExploreLocation(string.Empty, string.Empty, relativePath, CreateLineRange(anchor.Line ?? 1), false, false),
                    [],
                    ModelVisibleStructuredFact.Exact(isBareFileName
                        ? "The filename was not found at the repository root or in the allowed loaded workspace. Other repository directories were not searched."
                        : "The confined C# path does not exist.")));
                return new(false);
            }

            var location = new CodeExploreLocation(
                string.Empty,
                string.Empty,
                relativePath,
                CreateLineRange(anchor.Line ?? 1),
                IsGeneratedPath(fullPath),
                false);
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.Resolved,
                null,
                location,
                [],
                ModelVisibleStructuredFact.Exact(
                    "The confined C# path exists but is not loaded in the semantic workspace; source is returned without symbol identity.")));
            candidates.Add(new CodeExploreSectionCandidate(
                null,
                fullPath,
                null,
                null,
                location,
                anchor.Kind,
                anchor.Value,
                "Pinned C# path source outside the loaded semantic workspace.",
                0,
                anchor.Line,
                anchor.EndLine,
                anchor.StartAtLine,
                EffectiveSelectionMode(anchor),
                anchor.ExpectedFileSha256,
                anchor.ExpectedWorkspaceGeneration,
                anchor.AllocationRank,
                SourceText.From(sourceText.Text, Encoding.UTF8),
                CodeExploreSourceImportance.Pinned));
            return new(false);
        }

        // Project loaded document candidates separately from the disk-only source path above.
        var pathCandidates = new List<CodeExploreSectionCandidate>();

        // Project each loaded document as a separate candidate.
        foreach (var document in documents)
        {
            var candidate = await CreatePathDocumentCandidateAsync(
                snapshot,
                projection,
                document,
                anchor,
                cancellationToken);

            // Keep documents that map to source evidence.
            if (candidate is not null)
            {
                pathCandidates.Add(candidate);
            }
        }

        // Report a line that has no loaded source candidate.
        if (pathCandidates.Count == 0)
        {
            resolutions.Add(new CodeExploreAnchorResolution(
                anchor.Value,
                anchor.Kind,
                CodeExploreResolutionOutcome.NotFound,
                null,
                null,
                [],
                ModelVisibleStructuredFact.Exact(
                    "The path line did not map to loaded C# source.")));
            return new(false);
        }

        // Select one candidate and bound linked alternatives.
        var selected = pathCandidates[0];
        var alternativesCapped = pathCandidates.Count - 1 > maximumAlternatives;
        var alternatives = pathCandidates
            .Skip(1)
            .Take(maximumAlternatives)
            .Select(candidate => new CodeExploreAlternative(
                candidate.Identity ?? new SemanticSymbolIdentity(
                    $"path:{candidate.Location?.FilePath ?? relativePath}:{candidate.Location?.ProjectName ?? string.Empty}",
                    candidate.Location?.FilePath ?? relativePath,
                    "Path"),
                candidate.Location))
            .ToArray();
        var reason = anchor.Line is null
            ? "Pinned C# path resolved in the loaded semantic workspace."
            : "Pinned C# path and line resolved in the loaded semantic workspace.";

        // Disclose linked alternatives omitted by the limit.
        if (alternativesCapped)
        {
            reason += " Additional linked path candidates were omitted by the maximumAlternatives limit.";
        }

        resolutions.Add(new CodeExploreAnchorResolution(
            anchor.Value,
            anchor.Kind,
            CodeExploreResolutionOutcome.Resolved,
            selected.Identity,
            selected.Location,
            alternatives,
            ModelVisibleStructuredFact.Exact(reason)));
        candidates.AddRange(pathCandidates.Take((int)Math.Min(int.MaxValue, (long)maximumAlternatives + 1)));
        return new(alternativesCapped);
    }

    private static async Task<IReadOnlyList<ISymbol>> FindExactCodeExploreSymbolsAsync(
        AdvancedSemanticSnapshot snapshot,
        string anchor,
        IReadOnlyList<CodeExplorePathAnchor> pathAnchors,
        CancellationToken cancellationToken)
    {
        // Try documentation identity resolution before name search.
        var direct = await ResolveDocumentationSymbolsAsync(snapshot, anchor, cancellationToken);

        // Filter direct matches by requested paths.
        if (direct.Count > 0)
        {
            return FilterSymbolsByPathAnchors(snapshot, direct, pathAnchors);
        }

        // Extract the simple declaration search name.
        var searchTerm = ExtractSymbolSearchTerm(anchor);

        // Skip anchors without a usable search name.
        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            return [];
        }

        // Collect exact declarations from compiled projects.
        var found = new List<ISymbol>();

        // Search projects in a stable order.
        foreach (var project in snapshot.Solution.Projects
            .Where(project => snapshot.CompiledProjects.Contains(project.Id))
            .OrderBy(project => project.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var declarations = await SymbolFinder.FindDeclarationsAsync(
                project,
                searchTerm,
                ignoreCase: false,
                SymbolFilter.TypeAndMember,
                cancellationToken);
            found.AddRange(declarations.Where(symbol => MatchesCodeExploreAnchor(symbol, anchor)));
        }

        var symbols = found
            .Distinct(SymbolEqualityComparer.Default)
            .OrderBy(symbol => CreateIdentity(symbol).Id, StringComparer.Ordinal)
            .ThenBy(symbol => symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), StringComparer.Ordinal)
            .ToArray();
        return FilterSymbolsByPathAnchors(snapshot, symbols, pathAnchors);
    }

    private static IReadOnlyList<ISymbol> FilterSymbolsByPathAnchors(
        AdvancedSemanticSnapshot snapshot,
        IReadOnlyList<ISymbol> symbols,
        IReadOnlyList<CodeExplorePathAnchor> pathAnchors)
    {
        // Keep all symbols when no path filter was supplied.
        if (pathAnchors.Count == 0)
        {
            return symbols;
        }

        return symbols
            .Where(symbol => SymbolMatchesAnyPathAnchor(snapshot, symbol, pathAnchors))
            .ToArray();
    }

    private static bool SymbolMatchesAnyPathAnchor(
        AdvancedSemanticSnapshot snapshot,
        ISymbol symbol,
        IReadOnlyList<CodeExplorePathAnchor> pathAnchors)
    {
        // Match each requested path and optional source line.
        foreach (var anchor in pathAnchors)
        {
            // Normalize this path and skip invalid anchors.
            string? fullPath;
            try
            {
                fullPath = NormalizeScope(anchor.Path, snapshot.RepositoryPath);
            }
            catch (Exception exception) when (exception is ArgumentException
                or NotSupportedException
                or PathTooLongException
                or UnauthorizedAccessException)
            {
                continue;
            }

            // Skip empty normalized paths.
            if (fullPath is null)
            {
                continue;
            }

            // Compare each declaration reference with the anchor.
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                var sourcePath = reference.SyntaxTree.FilePath;

                // Skip declarations outside the anchored file.
                if (string.IsNullOrWhiteSpace(sourcePath)
                    || !Path.GetFullPath(sourcePath).Equals(fullPath, PathComparison))
                {
                    continue;
                }

                // A path-only anchor needs no line comparison.
                if (anchor.Line is null)
                {
                    return true;
                }

                var lineSpan = reference.SyntaxTree.GetLineSpan(reference.Span);
                var startLine = lineSpan.StartLinePosition.Line + 1;
                var endLine = lineSpan.EndLinePosition.Line + 1;

                // Accept lines within the declaration range.
                if (anchor.Line >= startLine && anchor.Line <= endLine)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task<IReadOnlyList<CodeExploreSymbolGroup>> ResolveSymbolGroupsInSnapshotAsync(
        AdvancedSemanticSnapshot snapshot,
        string symbolId,
        IReadOnlyList<CodeExplorePathAnchor> pathAnchors,
        CancellationToken cancellationToken)
    {
        // Collect direct identity matches.
        var symbols = new List<ISymbol>();

        // Resolve this identity in each compiled project.
        foreach (var project in snapshot.Solution.Projects
            .Where(project => snapshot.CompiledProjects.Contains(project.Id))
            .OrderBy(project => project.Name, StringComparer.Ordinal))
        {
            var compilation = await project.GetCompilationAsync(cancellationToken);
            var symbol = compilation is null
                ? null
                : DocumentationCommentId.GetFirstSymbolForDeclarationId(symbolId, compilation);

            // Keep identities resolved by the compilation.
            if (symbol is not null)
            {
                symbols.Add(symbol);
            }
        }

        // Locate the name portion for fallback search.
        var separator = symbolId.IndexOf(':');

        // Try exact name search only without direct identity matches.
        if (symbols.Count == 0 && separator > 0)
        {
            var anchor = symbolId[(separator + 1)..];
            symbols.AddRange((await FindExactCodeExploreSymbolsAsync(snapshot, anchor, pathAnchors, cancellationToken))
                .Where(symbol => string.Equals(CreateIdentity(symbol).Id, symbolId, StringComparison.Ordinal)));
        }

        var filteredSymbols = FilterSymbolsByPathAnchors(snapshot, symbols, pathAnchors);
        return [.. GroupSymbolsByIdentity(filteredSymbols)
            .Where(group => string.Equals(group.Identity.Id, symbolId, StringComparison.Ordinal))];
    }

    private static async Task<IReadOnlyList<ISymbol>> ResolveDocumentationSymbolsAsync(
        AdvancedSemanticSnapshot snapshot,
        string anchor,
        CancellationToken cancellationToken)
    {
        // Skip anchors without documentation identity syntax.
        if (!LooksLikeDocumentationId(anchor))
        {
            return [];
        }

        // Collect direct documentation identity matches.
        var symbols = new List<ISymbol>();

        // Search compiled projects in a stable order.
        foreach (var project in snapshot.Solution.Projects
            .Where(project => snapshot.CompiledProjects.Contains(project.Id))
            .OrderBy(project => project.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var compilation = await project.GetCompilationAsync(cancellationToken);
            var symbol = compilation is null
                ? null
                : DocumentationCommentId.GetFirstSymbolForDeclarationId(anchor, compilation);

            // Keep a symbol resolved from the identity.
            if (symbol is not null)
            {
                symbols.Add(symbol);
            }
        }

        return symbols
            .Distinct(SymbolEqualityComparer.Default)
            .OrderBy(symbol => CreateIdentity(symbol).Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static CodeExploreAnchorResolution CreatePolicyOmittedSymbolResolution(CodeExploreAnchor anchor)
    {
        return new CodeExploreAnchorResolution(
            anchor.Value,
            anchor.Kind,
            CodeExploreResolutionOutcome.Omitted,
            null,
            null,
            [],
            ModelVisibleStructuredFact.Exact(
                "Resolved declaration evidence is outside the invocation path policy and was omitted."));
    }

    private static async Task<IReadOnlyList<CodeExploreLocatedSymbolGroup>> LocateAllowedSymbolGroupsAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        IReadOnlyList<CodeExploreSymbolGroup> groups,
        CancellationToken cancellationToken)
    {
        // Collect groups with allowed source locations.
        var locatedGroups = new List<CodeExploreLocatedSymbolGroup>();

        // Locate each group within the invocation policy.
        foreach (var group in groups)
        {
            var location = await FirstCodeExploreGroupLocationAsync(
                snapshot,
                projection,
                sourceReader,
                group,
                cancellationToken);

            // Retain groups with an allowed location.
            if (location is not null)
            {
                locatedGroups.Add(new CodeExploreLocatedSymbolGroup(group, location));
            }
        }

        return locatedGroups;
    }

    private static async Task AddSymbolSourceCandidatesAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        ISymbol symbol,
        CodeExploreAnchor anchor,
        string selectionReason,
        CodeExploreSourceImportance importance,
        int priority,
        List<CodeExploreSectionCandidate> candidates,
        CancellationToken cancellationToken)
    {
        // Retain the symbol identity for all source candidates.
        var identity = CreateIdentity(symbol);

        // Visit declaration references in source order.
        foreach (var reference in symbol.DeclaringSyntaxReferences
            .OrderBy(reference => reference.SyntaxTree.FilePath, PathComparer)
            .ThenBy(reference => reference.Span.Start))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var declaration = await reference.GetSyntaxAsync(cancellationToken);
            var locatedDocument = await FindDocumentForSyntaxTreeAsync(
                snapshot,
                declaration.SyntaxTree,
                cancellationToken);

            // Skip declarations without a loaded document.
            if (locatedDocument is null)
            {
                continue;
            }

            // Read the declaration path before policy checks.
            var syntaxPath = reference.SyntaxTree.FilePath;

            // Require an allowed physical path for ordinary source.
            if (!locatedDocument.IsSourceGenerated
                && (string.IsNullOrWhiteSpace(syntaxPath)
                    || !Path.IsPathRooted(syntaxPath)
                    || !sourceReader.IsPathAllowed(syntaxPath)))
            {
                continue;
            }

            // Project the declaration as a source candidate.
            var document = locatedDocument.Document;
            var location = ToCodeExploreLocation(
                CreateDocumentLocation(
                    document,
                    declaration.SyntaxTree,
                    declaration.Span,
                    projection,
                    locatedDocument.IsSourceGenerated),
                snapshot.RepositoryPath);
            candidates.Add(new CodeExploreSectionCandidate(
                document,
                document.FilePath ?? declaration.SyntaxTree.FilePath,
                declaration.Span,
                identity,
                location,
                anchor.Kind,
                anchor.Value,
                selectionReason,
                priority,
                null,
                null,
                false,
                CodeExplorePathSelectionMode.Auto,
                null,
                null,
                anchor.AllocationRank,
                null,
                importance,
                importance == CodeExploreSourceImportance.FlowSpine,
                locatedDocument.IsSourceGenerated));
        }

        // Avoid fallback locations when declaration references were available.
        if (symbol.DeclaringSyntaxReferences.Length > 0)
        {
            return;
        }

        // Fall back to source locations only when the symbol has no declaring syntax references.
        foreach (var location in symbol.Locations.Where(location => location.IsInSource))
        {
            // Require a source tree with an allowed physical path.
            if (location.SourceTree is null
                || string.IsNullOrWhiteSpace(location.SourceTree.FilePath)
                || !Path.IsPathRooted(location.SourceTree.FilePath)
                || !sourceReader.IsPathAllowed(location.SourceTree.FilePath))
            {
                continue;
            }

            // Resolve the fallback source location.
            var sourceLocation = await CreateLocationAsync(snapshot, projection, location, cancellationToken);

            // Skip locations that cannot be projected.
            if (sourceLocation is null)
            {
                continue;
            }

            var locatedDocument = await FindDocumentForSyntaxTreeAsync(
                snapshot,
                location.SourceTree,
                cancellationToken);
            candidates.Add(new CodeExploreSectionCandidate(
                locatedDocument?.Document,
                sourceLocation.FilePath,
                location.SourceSpan,
                identity,
                ToCodeExploreLocation(sourceLocation, snapshot.RepositoryPath),
                anchor.Kind,
                anchor.Value,
                selectionReason,
                priority,
                null,
                null,
                false,
                CodeExplorePathSelectionMode.Auto,
                null,
                null,
                anchor.AllocationRank,
                null,
                importance,
                importance == CodeExploreSourceImportance.FlowSpine,
                locatedDocument?.IsSourceGenerated == true));
        }
    }

    private static CodeExploreSourceImportance ResolveAnchorSourceImportance(CodeExploreAnchor anchor)
    {
        return anchor.AllocationRank.HasValue
            ? CodeExploreSourceImportance.Named
            : CodeExploreSourceImportance.Pinned;
    }

    private static async Task AddNaturalLanguageSourceCompanionAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreRankedCandidate companion,
        int allocationRank,
        List<CodeExploreSectionCandidate> candidates,
        CancellationToken cancellationToken)
    {
        // Set companion priority from its execution role.
        var importance = companion.Focus == ExecutionFocus.ConnectedMethod
            ? CodeExploreSourceImportance.ConnectedMethod
            : CodeExploreSourceImportance.Supporting;
        var groups = await ResolveSymbolGroupsInSnapshotAsync(
            snapshot,
            companion.Entry.Identity.Id,
            [],
            cancellationToken);
        var anchor = new CodeExploreAnchor(
            CodeExploreAnchorKind.SymbolId,
            companion.Entry.Identity.Id,
            null,
            null,
            false,
            CodeExplorePathSelectionMode.Auto,
            null,
            null,
            allocationRank);

        // Add each distinct source-bearing companion symbol.
        foreach (var symbol in groups
            .SelectMany(group => group.Symbols)
            .Where(HasSourceEvidence)
            .Distinct(SymbolEqualityComparer.Default)
            .OrderBy(symbol => CreateIdentity(symbol).Id, StringComparer.Ordinal))
        {
            await AddSymbolSourceCandidatesAsync(
                snapshot,
                projection,
                sourceReader,
                symbol,
                anchor,
                NaturalLanguageCompanionSourceReason,
                importance,
                1,
                candidates,
                cancellationToken);
        }
    }

    private static async Task<CodeExploreSectionCandidate?> CreatePathDocumentCandidateAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        Document document,
        CodeExploreAnchor anchor,
        CancellationToken cancellationToken)
    {
        // Load the document text and syntax for line selection.
        var text = await document.GetTextAsync(cancellationToken);
        var root = await document.GetSyntaxRootAsync(cancellationToken);

        // Skip documents without a syntax root.
        if (root is null)
        {
            return null;
        }

        // Start with the requested selection mode and full source span.
        var mode = EffectiveSelectionMode(anchor);
        var span = new TextSpan(0, text.Length);
        ISymbol? symbol = null;
        var selectionReason = mode == CodeExplorePathSelectionMode.WholeFile
            ? "Pinned C# path selected the whole file."
            : "Pinned C# path source.";

        // Refine the selected span for a line anchor.
        if (anchor.Line is { } line)
        {
            // Reject lines beyond the current file.
            if (line > text.Lines.Count)
            {
                return null;
            }

            // Select the smallest containing declaration when requested.
            if (mode == CodeExplorePathSelectionMode.ContainingDeclaration)
            {
                // Locate the declaration that contains this line.
                var declaration = FindContainingMember(root, text, line);

                // Use its span and optional compiled identity.
                if (declaration is not null)
                {
                    span = declaration.Span;

                    // Resolve an identity only for compiled projects.
                    if (snapshot.CompiledProjects.Contains(document.Project.Id))
                    {
                        var model = await document.GetSemanticModelAsync(cancellationToken);
                        symbol = model is null ? null : GetDeclaredSymbol(model, declaration, cancellationToken);
                    }

                    selectionReason = symbol is null
                        ? "Pinned C# path line selected a loaded declaration without compiled symbol identity."
                        : "Pinned C# path line selected the containing declaration.";
                }

                // Fall back to the exact line without a declaration.
                else
                {
                    span = text.Lines[line - 1].Span;
                    selectionReason = "Pinned C# path line selected a bounded source line because no containing declaration was found.";
                }
            }

            // Apply the explicit line or range selection mode.
            else
            {
                var selectedSpan = CreateFileOrLineSpan(text, line, anchor.EndLine, anchor.StartAtLine, mode);

                // Skip a selection outside the current source.
                if (selectedSpan is null)
                {
                    return null;
                }

                // Describe the selected line range.
                span = selectedSpan.Value;
                selectionReason = mode switch
                {
                    CodeExplorePathSelectionMode.SingleLine => "Pinned C# path selected one exact source line.",
                    CodeExplorePathSelectionMode.TailWindow => "Continuation path cursor selected source beginning at the requested line.",
                    CodeExplorePathSelectionMode.ExactLineRange => "Continuation path cursor selected an exact source line range.",
                    _ => selectionReason,
                };
            }
        }

        var location = ToCodeExploreLocation(
            CreateDocumentLocation(document, root.SyntaxTree, span, projection),
            snapshot.RepositoryPath);
        return new CodeExploreSectionCandidate(
            document,
            document.FilePath ?? root.SyntaxTree.FilePath,
            span,
            symbol is null ? null : CreateIdentity(symbol),
            location,
            anchor.Kind,
            anchor.Value,
            selectionReason,
            0,
            anchor.Line,
            anchor.EndLine,
            anchor.StartAtLine,
            EffectiveSelectionMode(anchor),
            anchor.ExpectedFileSha256,
            anchor.ExpectedWorkspaceGeneration,
            anchor.AllocationRank,
            null,
            CodeExploreSourceImportance.Pinned);
    }

    private async Task<CodeExplorePriorCoverage> TryCreateCodeExploreBackReferenceAsync(
        WorkspaceId workspaceId,
        AdvancedSemanticSnapshot snapshot,
        ICodeExploreSourceReader sourceReader,
        ModelVisibleSourceFrontier? visibleSourceFrontier,
        CodeExploreSectionCandidate candidate,
        CancellationToken cancellationToken)
    {
        // Suppression requires prior visible source coverage.
        if (visibleSourceFrontier is null || visibleSourceFrontier.Entries.Count == 0)
        {
            return new(null, 0, null);
        }

        // Normalize the path for coverage matching.
        var relativePath = ToRepositoryRelativePath(candidate.FilePath, snapshot.RepositoryPath);

        // Ignore coverage from another repository or workspace.
        if (!IsSameRepositoryPath(visibleSourceFrontier.RepositoryPath, snapshot.RepositoryPath, PathComparer)
            || (visibleSourceFrontier.WorkspaceId is not null && visibleSourceFrontier.WorkspaceId != workspaceId))
        {
            return new(null, 0, "Visible source coverage belonged to a different repository or workspace; source was not suppressed.");
        }

        // Keep source when the workspace generation changed.
        if (candidate.ExpectedWorkspaceGeneration is { } expectedGeneration && expectedGeneration != snapshot.Generation)
        {
            return new(null, 0, "The candidate expected a different workspace generation; source was not suppressed and ordinary continuation checks handled the candidate.");
        }

        // Exclude unrelated paths before loading even the candidate's semantic text.
        var eligible = visibleSourceFrontier.Entries.Where(entry =>
            MatchesVisibleSource(entry, workspaceId, snapshot.RepositoryPath, snapshot.Generation, relativePath, PathComparer));

        // Suppress only eligible ordinary source with an allowed path.
        if (candidate.IsSourceGenerated || !eligible.Any()
            || !Path.IsPathRooted(candidate.FilePath) || !sourceReader.IsPathAllowed(candidate.FilePath))
        {
            return new(null, 0, null);
        }

        var text = candidate.PreloadedText
            ?? (candidate.Document is null
                ? await ReadSourceTextFromFileAsync(sourceReader, candidate.FilePath, cancellationToken)
                : await candidate.Document.GetTextAsync(cancellationToken));
        var span = candidate.Span ?? CreateFileOrLineSpan(text, candidate.PreferredLine, candidate.EndLine, candidate.StartAtLine, candidate.SelectionMode);

        // Keep small or uncertain ranges as ordinary source.
        if (span is null || span.Value.Length < MinimumDedupSourceCharacters)
        {
            return new(null, 0, "The candidate range was too small or uncertain for code_explore source back-reference suppression.");
        }

        var safeStart = Math.Min(span.Value.Start, text.Length);
        var safeEnd = Math.Min(span.Value.End, text.Length);
        var startLineIndex = text.Lines.GetLineFromPosition(safeStart).LineNumber;
        var endPosition = Math.Max(safeEnd - 1, safeStart);
        var endLineIndex = text.Lines.GetLineFromPosition(Math.Min(endPosition, text.Length)).LineNumber;
        var range = new SourceRange(
            startLineIndex + 1,
            1,
            endLineIndex + 1,
            text.Lines[endLineIndex].ToString().Length + 1);

        // Only a covering entry can justify reading current bytes for suppression.
        var covering = eligible.Where(entry => ContainsRange(entry.Range, range)).ToArray();

        // Require prior coverage of the complete range.
        if (covering.Length == 0)
        {
            return new(null, 0, "No visible source entry covered the candidate range.");
        }

        // Verify current bytes before suppressing source.
        var fileIdentity = await VerifyCurrentFileIdentityAsync(sourceReader, candidate.FilePath, text, cancellationToken);

        // Keep source when freshness or the expected digest is uncertain.
        if (fileIdentity.DriftReason is not null || fileIdentity.FileSha256 is null
            || (candidate.ExpectedFileSha256 is { } expected && !string.Equals(expected, fileIdentity.FileSha256, StringComparison.OrdinalIgnoreCase)))
        {
            return new(null, 0, "Current file identity could not be proven; source was not suppressed and ordinary drift checks handled the candidate.");
        }

        // Choose a stable prior entry with the same file digest.
        var matching = covering
            .Where(entry => string.Equals(entry.FileSha256, fileIdentity.FileSha256, StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.HolderId, StringComparer.Ordinal)
            .ThenBy(entry => entry.ToolCallId, StringComparer.Ordinal)
            .FirstOrDefault();

        // Keep source without exact unchanged coverage.
        if (matching is null)
        {
            return new(null, 0, "No exact unchanged visible source coverage matched the candidate range; source was not suppressed.");
        }

        // Build a compact reference to the unchanged range.
        var backReference = new CodeExploreBackReference(
            matching.HolderId,
            matching.ToolCallId,
            relativePath,
            range,
            fileIdentity.FileSha256,
            ComputeLineRangeSha256(text, startLineIndex, endLineIndex),
            CreateSectionIdentities(candidate).Select(identity => identity.Id).ToArray(),
            RenderPromptValue(
                PromptFileNames.ToolCodeExploreGuidanceBackReferenceUsePriorSource,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["RelativePath"] = relativePath,
                    ["StartLine"] = range.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["EndLine"] = range.EndLine.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["ToolCallId"] = matching.ToolCallId,
                }));
        var candidateSourceCharacters = CountProjectedNumberedCharacters(text, startLineIndex, endLineIndex);

        // Use a reference only when it saves context.
        if (GetSerializedByteCount(backReference) >= candidateSourceCharacters)
        {
            return new(null, 0, "The compact back-reference would not save context compared with re-emitting source.");
        }

        return new(backReference, candidateSourceCharacters, null);
    }

    private static bool IsSameRepositoryPath(string left, string right, StringComparer comparer)
    {
        return comparer.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));
    }

    private static bool ContainsRange(SourceRange covering, SourceRange requested)
    {
        return covering.StartLine <= requested.StartLine
            && covering.EndLine >= requested.EndLine;
    }

    private static int GetSerializedByteCount(CodeExploreBackReference backReference)
    {
        return JsonSerializer.SerializeToUtf8Bytes(backReference).Length;
    }

    private static string ComputeLineRangeSha256(
        SourceText text,
        int startLineIndex,
        int endLineIndex)
    {
        var returnedSpan = TextSpan.FromBounds(
            text.Lines[startLineIndex].Start,
            text.Lines[endLineIndex].EndIncludingLineBreak);
        return ComputeSha256(text.GetSubText(returnedSpan).ToString());
    }

    private static int CountProjectedNumberedCharacters(
        SourceText text,
        int startLineIndex,
        int endLineIndex)
    {
        // Accumulate the numbered source size.
        var characters = 0;

        // Include each line and its number prefix.
        for (var index = startLineIndex; index <= endLineIndex; index++)
        {
            var numbered = $"{index + 1}: {text.Lines[index]}";
            characters += numbered.Length;

            // Include separators between projected lines.
            if (index > startLineIndex)
            {
                characters += Environment.NewLine.Length;
            }
        }

        return characters;
    }

    private async Task<ProjectedCodeExploreSection> ProjectCodeExploreSectionAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreSectionCandidate candidate,
        int sourceCharacterBudget,
        CancellationToken cancellationToken)
    {
        // Retain source metadata and continuation targets.
        var continuations = new List<CodeExploreContinuationTarget>();
        var relativePath = ToRepositoryRelativePath(candidate.FilePath, snapshot.RepositoryPath);
        var projectName = candidate.Location?.ProjectName ?? candidate.Document?.Project.Name ?? string.Empty;
        var targetFramework = candidate.Location?.TargetFramework
            ?? (candidate.Document is null ? string.Empty : projection.GetTargetFramework(candidate.Document.Project.Id));

        // Return drift metadata for a stale workspace generation.
        if (candidate.ExpectedWorkspaceGeneration is { } expectedGeneration && expectedGeneration != snapshot.Generation)
        {
            var source = new CodeExploreSourceRange(
                candidate.Location?.Range ?? CreateLineRange(candidate.PreferredLine ?? 1),
                [],
                null,
                null,
                CodeExploreSourceCompleteness.Drifted,
                [$"The continuation expected workspace generation {expectedGeneration}, but the current generation is {snapshot.Generation}; source was omitted."],
                null);
            var drifted = new CodeExploreFileSection(
                relativePath,
                projectName,
                targetFramework,
                CreateSectionIdentities(candidate),
                source,
                candidate.Location?.IsGenerated ?? IsGeneratedPath(candidate.FilePath),
                candidate.Location?.IsLinked ?? false,
                candidate.SelectionReason);
            return new(drifted, 0, []);
        }

        var isSourceGenerated = candidate.IsSourceGenerated;

        // Require an absolute path for ordinary source policy checks.
        if (!isSourceGenerated && !Path.IsPathRooted(candidate.FilePath))
        {
            var source = new CodeExploreSourceRange(
                candidate.Location?.Range ?? CreateLineRange(candidate.PreferredLine ?? 1),
                [],
                null,
                null,
                CodeExploreSourceCompleteness.Omitted,
                ["The source path is not repository-rooted and cannot be policy-verified; source was omitted before reading."],
                null);
            var omitted = new CodeExploreFileSection(
                relativePath,
                projectName,
                targetFramework,
                CreateSectionIdentities(candidate),
                source,
                candidate.Location?.IsGenerated ?? IsGeneratedPath(candidate.FilePath),
                candidate.Location?.IsLinked ?? false,
                candidate.SelectionReason);
            return new(omitted, 0, []);
        }

        // Enforce invocation policy before reading ordinary source.
        if (!isSourceGenerated && !sourceReader.IsPathAllowed(candidate.FilePath))
        {
            var source = new CodeExploreSourceRange(
                candidate.Location?.Range ?? CreateLineRange(candidate.PreferredLine ?? 1),
                [],
                null,
                null,
                CodeExploreSourceCompleteness.Omitted,
                ["The source path is outside the invocation path policy; source was omitted before reading current content."],
                null);
            var omitted = new CodeExploreFileSection(
                relativePath,
                projectName,
                targetFramework,
                CreateSectionIdentities(candidate),
                source,
                candidate.Location?.IsGenerated ?? IsGeneratedPath(candidate.FilePath),
                candidate.Location?.IsLinked ?? false,
                candidate.SelectionReason);
            return new(omitted, 0, []);
        }

        var text = candidate.PreloadedText
            ?? (candidate.Document is null
                ? await ReadSourceTextFromFileAsync(sourceReader, candidate.FilePath, cancellationToken)
                : await candidate.Document.GetTextAsync(cancellationToken));
        var span = candidate.Span ?? CreateFileOrLineSpan(text, candidate.PreferredLine, candidate.EndLine, candidate.StartAtLine, candidate.SelectionMode);

        // Report a line outside the current file.
        if (span is null)
        {
            var source = new CodeExploreSourceRange(
                CreateLineRange(candidate.PreferredLine ?? 1),
                [],
                null,
                null,
                CodeExploreSourceCompleteness.Omitted,
                ["The requested line is outside the current file."],
                null);
            var omitted = new CodeExploreFileSection(
                relativePath,
                projectName,
                targetFramework,
                CreateSectionIdentities(candidate),
                source,
                IsGeneratedPath(candidate.FilePath),
                candidate.Location?.IsLinked ?? false,
                candidate.SelectionReason);
            return new(omitted, 0, []);
        }

        // Verify captured source identity and any continuation digest before projecting numbered lines.
        var fileIdentity = isSourceGenerated
            ? (FileSha256: ComputeSha256(text.ToString()), DriftReason: (string?)null)
            : await VerifyCurrentFileIdentityAsync(
                sourceReader,
                candidate.FilePath,
                text,
                cancellationToken);

        // Check the continuation digest against the verified file.
        if (fileIdentity.DriftReason is null
            && candidate.ExpectedFileSha256 is { } expectedFileSha256
            && !string.Equals(fileIdentity.FileSha256, expectedFileSha256, StringComparison.OrdinalIgnoreCase))
        {
            fileIdentity = (fileIdentity.FileSha256, "The continuation expected a different file digest; source was omitted to avoid stale continuation evidence.");
        }

        // Return drift metadata without stale source text.
        if (fileIdentity.DriftReason is not null)
        {
            var source = new CodeExploreSourceRange(
                candidate.Location?.Range ?? CreateLineRange(candidate.PreferredLine ?? 1),
                [],
                fileIdentity.FileSha256,
                null,
                CodeExploreSourceCompleteness.Drifted,
                [fileIdentity.DriftReason],
                null);
            var drifted = new CodeExploreFileSection(
                relativePath,
                projectName,
                targetFramework,
                CreateSectionIdentities(candidate),
                source,
                IsGeneratedPath(candidate.FilePath),
                candidate.Location?.IsLinked ?? false,
                candidate.SelectionReason);
            return new(drifted, 0, []);
        }

        // Project verified source within the character budget.
        var projected = ProjectSourceRange(
            text,
            span.Value,
            fileIdentity.FileSha256,
            sourceCharacterBudget,
            isSourceGenerated ? null : relativePath);

        // Retain the next source line for partial results.
        if (projected.Range.ContinuationAnchor is not null)
        {
            continuations.Add(new CodeExploreContinuationTarget(
                CodeExploreAnchorKind.Path,
                relativePath,
                relativePath,
                projected.NextLine,
                GetSpanEndLine(text, span.Value),
                true,
                CodeExplorePathSelectionMode.ExactLineRange,
                projected.Range.FileSha256,
                snapshot.Generation,
                GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceSourceLineRangeRetry)));
        }

        var section = new CodeExploreFileSection(
            relativePath,
            projectName,
            targetFramework,
            CreateSectionIdentities(candidate),
            projected.Range,
            candidate.Location?.IsGenerated ?? IsGeneratedPath(candidate.FilePath),
            candidate.Location?.IsLinked ?? false,
            candidate.SelectionReason);
        return new(section, projected.SourceCharacters, continuations, text, span, isSourceGenerated);
    }

    private ProjectedCodeExploreSection FitPreparedSource(ProjectedCodeExploreSection prepared, int allowance, long generation)
    {
        // Preserve sections without prepared source to resize.
        if (prepared.Text is not { } text || prepared.Span is not { } span)
        {
            return prepared;
        }

        // Fit prepared source to the final allowance.
        var section = prepared.Section;
        var fitted = ProjectSourceRange(text, span, section.Source.FileSha256, allowance, prepared.IsSourceGenerated ? null : section.FilePath);
        var remainingLine = fitted.NextLine ?? (fitted.SourceCharacters == 0 ? section.Source.Range.StartLine : (int?)null);

        // Create a continuation for ordinary source that remains unread.
        IReadOnlyList<CodeExploreContinuationTarget> continuations = !prepared.IsSourceGenerated && remainingLine is { } line
            ? [new CodeExploreContinuationTarget(
                CodeExploreAnchorKind.Path,
                section.FilePath,
                section.FilePath,
                line,
                GetSpanEndLine(text, span),
                true,
                CodeExplorePathSelectionMode.ExactLineRange,
                section.Source.FileSha256,
                generation,
                GetPromptValue(PromptFileNames.ToolCodeExploreGuidanceSourceLineRangeRetry))]
            : [];
        return prepared with { Section = section with { Source = fitted.Range }, SourceCharacters = fitted.SourceCharacters, ContinuationTargets = continuations };
    }

    private static int GetSpanEndLine(SourceText text, TextSpan span)
    {
        var safeStart = Math.Min(span.Start, text.Length);
        var safeEnd = Math.Min(span.End, text.Length);
        var endPosition = Math.Max(safeEnd - 1, safeStart);
        return text.Lines.GetLineFromPosition(Math.Min(endPosition, text.Length)).LineNumber + 1;
    }

    private async Task<SourceText> ReadSourceTextFromFileAsync(
        ICodeExploreSourceReader sourceReader,
        string filePath,
        CancellationToken cancellationToken)
    {
        var content = await sourceReader.ReadTextAsync(
            filePath,
            _options.MaximumCurrentSourceFileBytes,
            cancellationToken);
        return SourceText.From(content.Text, Encoding.UTF8);
    }

    private static TextSpan? CreateFileOrLineSpan(
        SourceText text,
        int? preferredLine,
        int? endLine,
        bool startAtLine,
        CodeExplorePathSelectionMode selectionMode)
    {
        // Resolve automatic mode from the requested line behavior.
        var mode = selectionMode == CodeExplorePathSelectionMode.Auto
            ? preferredLine is null
                ? CodeExplorePathSelectionMode.WholeFile
                : startAtLine
                    ? CodeExplorePathSelectionMode.TailWindow
                    : CodeExplorePathSelectionMode.SingleLine
            : selectionMode;

        // Select full text when no line window is required.
        if (mode == CodeExplorePathSelectionMode.WholeFile)
        {
            return new TextSpan(0, text.Length);
        }

        // Reject an absent or out-of-range line.
        if (preferredLine is null || preferredLine.Value > text.Lines.Count)
        {
            return null;
        }

        // Build the span for the resolved selection mode.
        var line = text.Lines[preferredLine.Value - 1];
        return mode switch
        {
            CodeExplorePathSelectionMode.SingleLine => line.Span,
            CodeExplorePathSelectionMode.TailWindow => TextSpan.FromBounds(line.Start, text.Length),
            CodeExplorePathSelectionMode.ExactLineRange when endLine is { } end && end <= text.Lines.Count && end >= preferredLine.Value =>
                TextSpan.FromBounds(line.Start, text.Lines[end - 1].EndIncludingLineBreak),
            CodeExplorePathSelectionMode.ContainingDeclaration => line.Span,
            _ => null,
        };
    }

    private static CodeExplorePathSelectionMode EffectiveSelectionMode(CodeExploreAnchor anchor)
    {
        // Select the whole file when no line was supplied.
        if (anchor.Line is null)
        {
            return CodeExplorePathSelectionMode.WholeFile;
        }

        // Preserve an explicit selection mode.
        if (anchor.SelectionMode != CodeExplorePathSelectionMode.Auto)
        {
            return anchor.SelectionMode;
        }

        return anchor.StartAtLine
            ? CodeExplorePathSelectionMode.TailWindow
            : CodeExplorePathSelectionMode.ContainingDeclaration;
    }

    private async Task<(string? FileSha256, string? DriftReason)> VerifyCurrentFileIdentityAsync(
        ICodeExploreSourceReader sourceReader,
        string filePath,
        SourceText semanticText,
        CancellationToken cancellationToken)
    {
        // Retain semantic text for the final comparison.
        var semanticContent = semanticText.ToString();

        // Require an absolute path before policy checks.
        if (!Path.IsPathRooted(filePath))
        {
            return (null, "The source path is not repository-rooted and cannot be policy-verified; source was omitted before reading.");
        }

        // Enforce invocation policy before reading file bytes.
        if (!sourceReader.IsPathAllowed(filePath))
        {
            return (null, "The source path is outside the invocation path policy; source was omitted before reading current content.");
        }

        // Read a bounded current file capture for verification.
        CodeExploreSourceText current;
        try
        {
            current = await sourceReader.ReadTextAsync(
                filePath,
                _options.MaximumCurrentSourceFileBytes,
                cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return (null, "The source file is no longer present on disk; semantic source was omitted as stale.");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            or IOException
            or InvalidOperationException
            or DecoderFallbackException)
        {
            return (null, $"The current source file could not be read for identity verification: {exception.GetType().Name}.");
        }

        // Check capture freshness without reading the same file content again.
        if (!sourceReader.IsCaptureCurrent(current))
        {
            return (current.FileSha256, "The source capture is no longer current; source was omitted to avoid stale evidence.");
        }

        return string.Equals(current.Text, semanticContent, StringComparison.Ordinal)
            ? (current.FileSha256, null)
            : (current.FileSha256, "The current file content differs from the captured semantic span; source was omitted to avoid stale evidence.");
    }

    private (CodeExploreSourceRange Range, int SourceCharacters, int? NextLine) ProjectSourceRange(
        SourceText text,
        TextSpan span,
        string? fileSha256,
        int sourceCharacterBudget,
        string? relativePath)
    {
        // Return omission metadata when no source budget remains.
        if (sourceCharacterBudget <= 0)
        {
            var start = text.Lines.GetLineFromPosition(Math.Min(span.Start, text.Length)).LineNumber + 1;
            var end = text.Lines.GetLineFromPosition(Math.Max(Math.Min(span.End, text.Length) - 1, 0)).LineNumber + 1;
            return (new CodeExploreSourceRange(
                new SourceRange(start, 1, end, 1),
                [],
                fileSha256,
                null,
                CodeExploreSourceCompleteness.Omitted,
                [$"L{start}-L{end} omitted because the source-character budget was exhausted."],
                null),
                0,
                null);
        }

        var safeStart = Math.Min(span.Start, text.Length);
        var safeEnd = Math.Min(span.End, text.Length);
        var startLineIndex = text.Lines.GetLineFromPosition(safeStart).LineNumber;
        var endPosition = Math.Max(safeEnd - 1, safeStart);
        var endLineIndex = text.Lines.GetLineFromPosition(Math.Min(endPosition, text.Length)).LineNumber;
        var numberedLines = new List<string>();
        var usedCharacters = 0;
        var nextLine = (int?)null;

        // Admit complete numbered lines, retaining the first omitted line as the continuation position.
        for (var index = startLineIndex; index <= endLineIndex; index++)
        {
            var raw = text.Lines[index].ToString();
            var numbered = $"{index + 1}: {raw}";
            var additional = numbered.Length + (numberedLines.Count == 0 ? 0 : Environment.NewLine.Length);

            // Stop before a complete line exceeds the budget.
            if (usedCharacters + additional > sourceCharacterBudget)
            {
                nextLine = index + 1;
                break;
            }

            numberedLines.Add(numbered);
            usedCharacters += additional;
        }

        // Report the first line when no complete line fits.
        if (numberedLines.Count == 0)
        {
            var start = startLineIndex + 1;
            return (new CodeExploreSourceRange(
                new SourceRange(start, 1, endLineIndex + 1, 1),
                [],
                fileSha256,
                null,
                CodeExploreSourceCompleteness.Omitted,
                [RenderPromptValue(
                    PromptFileNames.ToolCodeExploreGuidanceFirstLineBudgetOmission,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["StartLine"] = start.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["EndLine"] = (endLineIndex + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    })],
                relativePath),
                0,
                start);
        }

        // Hash only the returned source lines and describe the remaining range independently.
        var returnedEndLineIndex = startLineIndex + numberedLines.Count - 1;
        var returnedSpan = TextSpan.FromBounds(
            text.Lines[startLineIndex].Start,
            text.Lines[returnedEndLineIndex].EndIncludingLineBreak);
        var rangeText = text.GetSubText(returnedSpan).ToString();
        var completeness = nextLine is null ? CodeExploreSourceCompleteness.Complete : CodeExploreSourceCompleteness.Partial;
        var omittedRanges = nextLine is null
            ? Array.Empty<string>()
            : [$"L{nextLine}-L{endLineIndex + 1} omitted by source-character limits."];
        var continuation = nextLine is null ? null : relativePath;
        return (new CodeExploreSourceRange(
            new SourceRange(
                startLineIndex + 1,
                1,
                returnedEndLineIndex + 1,
                text.Lines[returnedEndLineIndex].ToString().Length + 1),
            numberedLines,
            fileSha256,
            ComputeSha256(rangeText),
            completeness,
            omittedRanges,
            continuation),
            usedCharacters,
            nextLine);
    }

    private static IReadOnlyList<SemanticSymbolIdentity> CreateSectionIdentities(CodeExploreSectionCandidate candidate)
    {
        return candidate.Identity is null
            ? candidate.AdditionalIdentities
            : candidate.AdditionalIdentities
                .Prepend(candidate.Identity)
                .DistinctBy(identity => identity.Id, StringComparer.Ordinal)
                .ToArray();
    }

    private static IReadOnlyList<CodeExploreSymbolGroup> GroupSymbolsByIdentity(IEnumerable<ISymbol> symbols)
    {
        // Keep semantic identity and declaration ownership together when grouping symbols.
        return symbols
            .GroupBy(
                symbol => $"{CreateIdentity(symbol).Id}\u001f{CreateDeclarationOwnershipKey(symbol)}",
                StringComparer.Ordinal)
            .Select(group =>
            {
                // Deduplicate compiler symbols and choose a stable primary declaration.
                var groupedSymbols = group
                    .Distinct(SymbolEqualityComparer.Default)
                    .OrderBy(CreatePrimaryDeclarationPath, PathComparer)
                    .ThenBy(symbol => symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), StringComparer.Ordinal)
                    .ToArray();
                return new CodeExploreSymbolGroup(CreateIdentity(groupedSymbols[0]), groupedSymbols);
            })
            .OrderBy(group => group.Identity.Id, StringComparer.Ordinal)
            .ThenBy(group => CreateDeclarationOwnershipKey(group.Symbols[0]), StringComparer.Ordinal)
            .ToArray();
    }

    private static bool HasStableIdentityCollision(IReadOnlyList<CodeExploreSymbolGroup> groups)
    {
        return groups
            .GroupBy(group => group.Identity.Id, StringComparer.Ordinal)
            .Any(group => group.Count() > 1);
    }

    private static string CreateDeclarationOwnershipKey(ISymbol symbol)
    {
        // Build stable ownership evidence from declaration paths and spans.
        var declarations = symbol.DeclaringSyntaxReferences
            .Select(reference => new
            {
                Path = NormalizeOwnershipPath(reference.SyntaxTree.FilePath),
                reference.Span.Start,
                reference.Span.End,
            })
            .OrderBy(declaration => declaration.Path, PathComparer)
            .ThenBy(declaration => declaration.Start)
            .ThenBy(declaration => declaration.End)
            .Select(declaration => $"{declaration.Path}:{declaration.Start}:{declaration.End}")
            .ToArray();

        // Prefer source ownership when declaration references exist.
        if (declarations.Length > 0)
        {
            return string.Join("|", declarations);
        }

        return symbol.ContainingAssembly?.Identity.GetDisplayName()
            ?? symbol.ContainingModule?.Name
            ?? string.Empty;
    }

    private static string CreatePrimaryDeclarationPath(ISymbol symbol)
    {
        return symbol.DeclaringSyntaxReferences
            .Select(reference => NormalizeOwnershipPath(reference.SyntaxTree.FilePath))
            .Order(PathComparer)
            .DefaultIfEmpty(string.Empty)
            .First();
    }

    private static string NormalizeOwnershipPath(string path)
    {
        // Preserve an empty ownership path without normalization.
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : path;
    }

    private static async Task<CodeExploreLocation?> FirstCodeExploreGroupLocationAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        CodeExploreSymbolGroup group,
        CancellationToken cancellationToken)
    {
        // Find the first allowed source location in the group.
        foreach (var symbol in group.Symbols)
        {
            var location = await FirstCodeExploreLocationAsync(
                snapshot,
                projection,
                sourceReader,
                symbol,
                cancellationToken);

            // Stop when this symbol has an allowed source location.
            if (location is not null)
            {
                return location;
            }
        }

        return null;
    }

    private static async Task<CodeExploreLocation?> FirstCodeExploreLocationAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ICodeExploreSourceReader sourceReader,
        ISymbol symbol,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Order source locations before applying policy checks.
        var locations = symbol.Locations
            .Where(location => location.IsInSource && location.SourceTree is not null)
            .OrderBy(location => location.SourceTree?.FilePath ?? string.Empty, PathComparer)
            .ThenBy(location => location.SourceSpan.Start)
            .ToArray();

        // Find the first loaded location allowed by policy.
        foreach (var location in locations)
        {
            var locatedDocument = await FindDocumentForSyntaxTreeAsync(
                snapshot,
                location.SourceTree!,
                cancellationToken);

            // Skip locations without a loaded document.
            if (locatedDocument is null)
            {
                continue;
            }

            var path = location.SourceTree!.FilePath;

            // Require allowed physical paths for ordinary source.
            if (!locatedDocument.IsSourceGenerated
                && (string.IsNullOrWhiteSpace(path)
                    || !Path.IsPathRooted(path)
                    || !sourceReader.IsPathAllowed(path)))
            {
                continue;
            }

            var sourceLocation = CreateDocumentLocation(
                locatedDocument.Document,
                location.SourceTree,
                location.SourceSpan,
                projection,
                locatedDocument.IsSourceGenerated);
            return ToCodeExploreLocation(sourceLocation, snapshot.RepositoryPath);
        }

        return null;
    }

    private static CodeExploreLocation ToCodeExploreLocation(
        SemanticSourceLocation location,
        string repositoryPath)
    {
        return new(
            location.ProjectName,
            location.TargetFramework,
            ToRepositoryRelativePath(location.FilePath, repositoryPath),
            location.Range,
            location.IsGenerated,
            location.IsLinked);
    }

    private static IReadOnlyList<Document> FindDocumentsByPath(Solution solution, string fullPath)
    {
        return solution.Projects
            .OrderBy(project => project.Name, StringComparer.Ordinal)
            .SelectMany(project => project.Documents.OrderBy(document => document.FilePath ?? document.Name, PathComparer))
            .Where(document => document.FilePath is not null
                && Path.GetFullPath(document.FilePath).Equals(fullPath, PathComparison))
            .ToArray();
    }

    private static SyntaxNode? FindContainingMember(SyntaxNode root, SourceText text, int oneBasedLine)
    {
        // Find the smallest declaration span that contains this line.
        var line = text.Lines[oneBasedLine - 1];
        var member = root.DescendantNodes()
            .OfType<MemberDeclarationSyntax>()
            .Where(candidate => ContainsLine(text, candidate.Span, oneBasedLine))
            .OrderBy(candidate => candidate.Span.Length)
            .FirstOrDefault();

        // Keep a direct match or an empty source line.
        if (member is not null || string.IsNullOrWhiteSpace(line.ToString()))
        {
            return member;
        }

        return root.DescendantNodes()
            .OfType<MemberDeclarationSyntax>()
            .Where(candidate => ContainsLine(text, candidate.FullSpan, oneBasedLine))
            .OrderBy(candidate => candidate.FullSpan.Length)
            .FirstOrDefault();
    }

    private static bool ContainsLine(SourceText text, TextSpan span, int oneBasedLine)
    {
        // Empty spans cannot contain a source line.
        if (span.Length == 0)
        {
            return false;
        }

        var safeStart = Math.Min(span.Start, Math.Max(text.Length - 1, 0));
        var safeEnd = Math.Min(Math.Max(span.End - 1, span.Start), Math.Max(text.Length - 1, 0));
        var startLine = text.Lines.GetLineFromPosition(safeStart).LineNumber + 1;
        var endLine = text.Lines.GetLineFromPosition(safeEnd).LineNumber + 1;
        return oneBasedLine >= startLine && oneBasedLine <= endLine;
    }

    private static ISymbol? GetDeclaredSymbol(
        SemanticModel model,
        SyntaxNode declaration,
        CancellationToken cancellationToken)
    {
        // Resolve a field through its first variable declaration.
        if (declaration is FieldDeclarationSyntax field)
        {
            var variable = field.Declaration.Variables.FirstOrDefault();
            return variable is null ? null : model.GetDeclaredSymbol(variable, cancellationToken);
        }

        return model.GetDeclaredSymbol(declaration, cancellationToken);
    }

    private static bool MatchesCodeExploreAnchor(ISymbol symbol, string anchor)
    {
        // Preserve parameter signatures when the anchor supplies them.
        if (anchor.Contains('('))
        {
            var signatureAnchor = NormalizeSymbolAnchorPreservingParameters(anchor);
            return GetSymbolComparableNames(symbol)
                .Select(NormalizeSymbolAnchorPreservingParameters)
                .Any(name => MatchesQualifiedSymbolName(name, signatureAnchor));
        }

        // Match simpler anchors without parameter details.
        var normalizedAnchor = NormalizeSymbolAnchor(anchor);
        return GetSymbolComparableNames(symbol)
            .Select(NormalizeSymbolAnchor)
            .Any(name => MatchesQualifiedSymbolName(name, normalizedAnchor));
    }

    private static bool MatchesQualifiedSymbolName(string name, string anchor)
    {
        return string.Equals(name, anchor, StringComparison.Ordinal)
            || (StripParameters(anchor).Contains('.')
                && name.EndsWith('.' + anchor, StringComparison.Ordinal));
    }

    private static IEnumerable<string> GetSymbolComparableNames(ISymbol symbol)
    {
        // Read the compiler documentation identity.
        var identity = symbol.GetDocumentationCommentId();

        // Include the stable identity when available.
        if (!string.IsNullOrEmpty(identity))
        {
            yield return identity;
        }

        // Include simple and display names with optional parameters.
        yield return symbol.Name;
        yield return symbol.MetadataName;
        var errorDisplay = symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var fullyQualified = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        yield return errorDisplay;
        yield return StripParameters(errorDisplay);
        yield return fullyQualified;
        yield return StripParameters(fullyQualified);

        // Include method signatures with optional containing types.
        if (symbol is IMethodSymbol method)
        {
            var signature = CreateMethodSignature(method);
            yield return signature;

            // Qualify this method signature with its containing type.
            if (symbol.ContainingType is not null)
            {
                var containingType = symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
                var fullyQualifiedContainingType = symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                yield return $"{containingType}.{signature}";
                yield return $"{fullyQualifiedContainingType}.{signature}";
                yield return $"{containingType}.{method.Name}";
                yield return $"{fullyQualifiedContainingType}.{method.Name}";
            }
        }

        // Include type-qualified member names.
        if (symbol.ContainingType is not null)
        {
            var containingType = symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            var fullyQualifiedContainingType = symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            yield return $"{containingType}.{symbol.Name}";
            yield return $"{fullyQualifiedContainingType}.{symbol.Name}";
        }

        // Include namespace-qualified metadata names.
        if (symbol.ContainingNamespace is { IsGlobalNamespace: false } containingNamespace)
        {
            yield return $"{containingNamespace}.{symbol.MetadataName}";
        }
    }

    private static string CreateMethodSignature(IMethodSymbol method)
    {
        var parameters = string.Join(
            ",",
            method.Parameters.Select(CreateParameterSignature));
        return $"{method.Name}({parameters})";
    }

    private static string CreateParameterSignature(IParameterSymbol parameter)
    {
        // Preserve reference passing mode in the parameter signature.
        var refKind = parameter.RefKind switch
        {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In => "in ",
            RefKind.RefReadOnlyParameter => "ref readonly ",
            _ => string.Empty,
        };
        return refKind + parameter.Type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
    }

    private static string ExtractSymbolSearchTerm(string anchor)
    {
        // Documentation identities do not use simple-name search.
        if (LooksLikeDocumentationId(anchor))
        {
            return string.Empty;
        }

        // Extract the last qualified name component.
        var value = StripParameters(NormalizeSymbolAnchor(anchor));
        var lastDot = value.LastIndexOf('.');
        var term = lastDot < 0 ? value : value[(lastDot + 1)..];
        var genericTick = term.IndexOf('`');

        // Remove metadata generic arity before identifier validation.
        if (genericTick >= 0)
        {
            term = term[..genericTick];
        }

        return SyntaxFacts.IsValidIdentifier(term) ? term : string.Empty;
    }

    private static bool IsExactSymbolAnchor(string query)
    {
        return LooksLikeDocumentationId(query)
            || CSharpPatternConstraints.IsValidDottedIdentifierName(StripParameters(query));
    }

    private static bool IsCodeExplorePathAnchor(CodeExploreAnchor anchor)
    {
        return anchor.Kind != CodeExploreAnchorKind.SymbolId
            && (anchor.Kind == CodeExploreAnchorKind.Path || QueryLooksLikePath(anchor.Value));
    }

    private static bool QueryLooksLikePath(string query)
    {
        var trimmed = query.Trim();
        return !trimmed.Any(char.IsWhiteSpace)
            && (trimmed.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains('/')
                || trimmed.Contains('\\'));
    }

    private static bool LooksLikeDocumentationId(string value)
    {
        return value.Length > 2
            && value[1] == ':'
            && value[0] is 'T' or 'M' or 'P' or 'F' or 'E' or 'N';
    }

    private static string NormalizeSymbolAnchor(string value)
    {
        return StripParameters(NormalizeSymbolAnchorPreservingParameters(value));
    }

    private static string NormalizeSymbolAnchorPreservingParameters(string value)
    {
        // Normalize namespace and nested-type separators.
        var normalized = value.Trim().Replace(GlobalNamespaceAlias, string.Empty, StringComparison.Ordinal).Replace('+', '.');
        var builder = new StringBuilder(normalized.Length);
        var pendingWhitespace = false;

        // Normalize signature spaces without removing parameter details.
        foreach (var character in normalized)
        {
            // Delay whitespace until the next nonspace character.
            if (char.IsWhiteSpace(character))
            {
                pendingWhitespace = true;
                continue;
            }

            // Remove spaces immediately before signature punctuation.
            if (character is ',' or ')' or '(')
            {
                TrimTrailingSpace(builder);
                builder.Append(character);
                pendingWhitespace = false;
                continue;
            }

            // Insert a single space only where it is meaningful.
            if (pendingWhitespace
                && builder.Length > 0
                && builder[^1] is not '(' and not ',' and not '.')
            {
                builder.Append(' ');
            }

            builder.Append(character);
            pendingWhitespace = false;
        }

        // Remove any final separator space.
        TrimTrailingSpace(builder);
        return builder.ToString();
    }

    private static void TrimTrailingSpace(StringBuilder builder)
    {
        // Remove one trailing separator space.
        if (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
        }
    }

    private static string StripParameters(string value)
    {
        var parameters = value.IndexOf('(');
        return parameters < 0 ? value : value[..parameters];
    }

    private static string CreateSectionKey(CodeExploreSectionCandidate candidate)
    {
        // Prefer exact spans, then source ranges, then requested line cursors.
        var range = candidate.Location?.Range;
        var start = candidate.Span?.Start.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? range?.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? candidate.PreferredLine?.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? string.Empty;
        var end = candidate.Span?.End.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? range?.EndLine.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? candidate.EndLine?.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? string.Empty;

        // Include allocation ownership and expected content identity in the section key.
        return string.Join(
            '|',
            CreateSourceAllocationKey(candidate),
            candidate.Location?.ProjectName ?? string.Empty,
            candidate.Location?.TargetFramework ?? string.Empty,
            candidate.ExpectedFileSha256 ?? string.Empty,
            start,
            end);
    }

    private static bool IsOutputBoundOmission(string omission)
    {
        return omission.Contains("source-character budget", StringComparison.OrdinalIgnoreCase)
            || omission.Contains("source-character limits", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RequiresLine(CodeExplorePathSelectionMode mode)
    {
        return mode is CodeExplorePathSelectionMode.SingleLine
            or CodeExplorePathSelectionMode.TailWindow
            or CodeExplorePathSelectionMode.ExactLineRange;
    }

    private static bool IsSha256Hex(string value)
    {
        return value.Length == 64 && value.All(Uri.IsHexDigit);
    }

    private static SourceRange CreateLineRange(int line)
    {
        return new SourceRange(line, 1, line, 1);
    }

    private static string ToRepositoryRelativePath(string filePath, string repositoryPath)
    {
        // Preserve relative paths while normalizing separators.
        if (!Path.IsPathRooted(filePath))
        {
            return filePath.Replace('\\', '/');
        }

        // Normalize the path and repository root before containment checks.
        var fullPath = Path.GetFullPath(filePath);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));

        // Make repository-contained paths relative to the root.
        if (fullPath.Equals(root, PathComparison) || fullPath.StartsWith(root + Path.DirectorySeparatorChar, PathComparison))
        {
            return Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        }

        return filePath.Replace('\\', '/');
    }

    private static string ComputeSha256(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed class QueryTimeout : IDisposable
    {
        private readonly CancellationTokenSource _deadline;
        private readonly CancellationTokenSource _linked;

        internal QueryTimeout(int milliseconds, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var duration = milliseconds > 0 ? TimeSpan.FromMilliseconds(milliseconds) : Timeout.InfiniteTimeSpan;
            _deadline = new CancellationTokenSource(duration, timeProvider);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadline.Token);
        }

        internal CancellationToken Token => _linked.Token;

        internal bool IsCancellationRequested => _linked.IsCancellationRequested;

        public void Dispose()
        {
            _linked.Dispose();
            _deadline.Dispose();
        }
    }

    private void ValidateSymbolId(string symbolId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolId);

        // Enforce the host limit on identity length.
        if (symbolId.Length > _resourceLimits.MaximumSymbolIdCharacters)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolId), $"Symbol ids are limited to {_resourceLimits.MaximumSymbolIdCharacters} characters.");
        }
    }

    private void ValidateLimits(SemanticTraversalLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        // Keep traversal bounds within host limits.
        if (limits.MaximumDepth < 0 || limits.MaximumDepth > _resourceLimits.MaximumTraversalDepth
            || limits.MaximumNodes < 1 || limits.MaximumNodes > _resourceLimits.MaximumTraversalNodes
            || limits.MaximumEdges < 1 || limits.MaximumEdges > _resourceLimits.MaximumTraversalEdges
            || limits.TimeoutMilliseconds < 1 || limits.TimeoutMilliseconds > _resourceLimits.MaximumTraversalTimeoutMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), "Semantic traversal bounds are outside host limits.");
        }
    }

    private void ValidatePattern(CSharpPatternSearchRequest request)
    {
        // Resolve the default pattern version.
        var patternVersion = request.Pattern.Version ?? 1;

        // Reject unsupported pattern versions.
        if (patternVersion != 1)
        {
            throw new NotSupportedException($"C# pattern version {patternVersion} is not supported.");
        }

        // Bound pattern search work and elapsed time.
        if (request.MaximumMatches < 1 || request.MaximumMatches > _resourceLimits.MaximumPatternMatches
            || request.TimeoutMilliseconds < 1 || request.TimeoutMilliseconds > _resourceLimits.MaximumTraversalTimeoutMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Pattern-search bounds are outside host limits.");
        }

        // Normalize optional predicate collections.
        var requiredModifiers = request.Pattern.RequiredModifiers ?? [];
        var requiredAttributes = request.Pattern.RequiredAttributes ?? [];

        // Validate each requested modifier.
        foreach (var value in requiredModifiers)
        {
            // Reject unsupported modifiers.
            if (!CSharpPatternConstraints.AllowedModifiers.Contains(value))
            {
                throw new ArgumentException($"Unsupported C# modifier '{value}'.", nameof(request));
            }
        }

        // Validate all name and attribute predicates.
        foreach (var value in new[] { request.Pattern.Name, request.Pattern.ContainingType, request.Pattern.Capture }
            .Concat(requiredAttributes))
        {
            // Require bounded C# identifier names.
            if (value?.Length > _resourceLimits.MaximumPatternNameCharacters
                || (value is not null && !CSharpPatternConstraints.IsValidDottedIdentifierName(value)))
            {
                throw new ArgumentException("Pattern names must be bounded C# identifiers.", nameof(request));
            }
        }

        // Limit predicate collection sizes.
        if (requiredModifiers.Count > _resourceLimits.MaximumPatternPredicateValues
            || requiredAttributes.Count > _resourceLimits.MaximumPatternPredicateValues)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Pattern predicate counts exceed host limits.");
        }
    }

    private static async Task<ISymbol> ResolveSymbolAsync(Solution solution, string symbolId, CancellationToken cancellationToken)
    {
        // Search project compilations for the requested identity.
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync(cancellationToken);
            var symbol = compilation is null ? null : DocumentationCommentId.GetFirstSymbolForDeclarationId(symbolId, compilation);

            // Return the first loaded symbol with this identity.
            if (symbol is not null)
            {
                return symbol;
            }
        }

        throw new KeyNotFoundException($"Semantic symbol '{symbolId}' is not loaded.");
    }

    private static async Task<IReadOnlyList<(ISymbol Caller, ISymbol Callee, Location? Site)>> FindOutgoingAsync(
        ISymbol symbol,
        Solution solution,
        CancellationToken cancellationToken)
    {
        // Collect compiler-resolved outgoing calls.
        var calls = new List<(ISymbol Caller, ISymbol Callee, Location? Site)>();

        // Inspect each declaration of the source symbol.
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            var declaration = await reference.GetSyntaxAsync(cancellationToken);
            var document = solution.GetDocument(declaration.SyntaxTree);

            // Skip declarations without a loaded document.
            if (document is null)
            {
                continue;
            }

            var model = await document.GetSemanticModelAsync(cancellationToken)
                ?? throw new InvalidOperationException("The semantic model became unavailable.");
            var expressions = declaration.DescendantNodes()
                .OfType<ExpressionSyntax>()
                .Where(node => node is InvocationExpressionSyntax or ObjectCreationExpressionSyntax)
                .Where(node => BelongsToDeclaration(node, declaration));

            // Resolve each invocation or construction in this declaration.
            foreach (var expression in expressions)
            {
                var info = model.GetSymbolInfo(expression, cancellationToken);
                var target = info.Symbol;

                // Record original method definitions.
                if (target is IMethodSymbol method)
                {
                    calls.Add((symbol, method.OriginalDefinition, expression.GetLocation()));
                }

                // Record original property definitions.
                else if (target is IPropertySymbol property)
                {
                    calls.Add((symbol, property.OriginalDefinition, expression.GetLocation()));
                }
            }
        }

        return calls;
    }

    private static bool BelongsToDeclaration(SyntaxNode node, SyntaxNode declaration)
    {
        var containingCallable = node.Ancestors().FirstOrDefault(ancestor => ancestor is
            BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax
            or AnonymousFunctionExpressionSyntax);
        return ReferenceEquals(containingCallable, declaration);
    }

    private static void AddNode(
        Dictionary<string, CallHierarchyNode> nodes,
        ISymbol symbol,
        int depth,
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection)
    {
        var identity = CreateIdentity(symbol);
        var locations = symbol.Locations.Where(location => location.IsInSource)
            .Select(location => CreateLocation(snapshot, projection, location))
            .Where(location => location is not null)
            .Select(location => location ?? throw new InvalidOperationException("Projected location cannot be null."))
            .ToArray();
        nodes[identity.Id] = new CallHierarchyNode(identity, locations, depth);
    }

    private static SemanticSymbolIdentity CreateIdentity(ISymbol symbol)
    {
        var id = symbol.GetDocumentationCommentId()
            ?? $"{symbol.Kind}:{symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
        return new(id, symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), symbol.Kind.ToString());
    }

    private static CallDispatchKind ClassifyDispatch(ISymbol symbol)
    {
        // Distinguish constructor calls from ordinary methods.
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor })
        {
            return CallDispatchKind.Constructor;
        }

        // Classify local function calls.
        if (symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction })
        {
            return CallDispatchKind.LocalFunction;
        }

        // Classify delegate invocation separately.
        if (symbol is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke })
        {
            return CallDispatchKind.Delegate;
        }

        // Preserve extension method dispatch identity.
        if (symbol is IMethodSymbol { IsExtensionMethod: true })
        {
            return CallDispatchKind.Extension;
        }

        // Classify calls through interface members.
        if (symbol.ContainingType?.TypeKind == TypeKind.Interface)
        {
            return CallDispatchKind.Interface;
        }

        // Classify members that use virtual dispatch.
        if (symbol.IsVirtual || symbol.IsAbstract || symbol.IsOverride)
        {
            return CallDispatchKind.Virtual;
        }

        return symbol.IsStatic ? CallDispatchKind.Static : CallDispatchKind.Direct;
    }

    private static bool IsAmbiguousDispatch(ISymbol symbol)
    {
        return ClassifyDispatch(symbol) is CallDispatchKind.Interface or CallDispatchKind.Virtual
            or CallDispatchKind.Delegate or CallDispatchKind.Unknown;
    }

    private static async Task<SemanticSourceLocation?> FirstLocationAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        ISymbol symbol,
        CancellationToken cancellationToken)
    {
        var location = symbol.Locations.FirstOrDefault(item => item.IsInSource);
        return location is null ? null : await CreateLocationAsync(snapshot, projection, location, cancellationToken);
    }

    private static async Task<SemanticSourceLocation?> CreateLocationAsync(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        Location location,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Project only locations with a source tree.
        if (!location.IsInSource || location.SourceTree is null)
        {
            return null;
        }

        var locatedDocument = await FindDocumentForSyntaxTreeAsync(
            snapshot,
            location.SourceTree,
            cancellationToken);
        return locatedDocument is null
            ? null
            : CreateDocumentLocation(
                locatedDocument.Document,
                location.SourceTree,
                location.SourceSpan,
                projection,
                locatedDocument.IsSourceGenerated);
    }

    private static async Task<LocatedSemanticDocument?> FindDocumentForSyntaxTreeAsync(
        AdvancedSemanticSnapshot snapshot,
        SyntaxTree syntaxTree,
        CancellationToken cancellationToken)
    {
        // Prefer a document already indexed by the solution.
        var document = snapshot.Solution.GetDocument(syntaxTree);

        // Return its generated-source classification.
        if (document is not null)
        {
            return new LocatedSemanticDocument(document, document is SourceGeneratedDocument);
        }

        // Search generated source only when ordinary lookup fails.
        foreach (var project in snapshot.Solution.Projects
            .Where(project => snapshot.CompiledProjects.Contains(project.Id))
            .OrderBy(project => project.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<Document> generatedDocuments = await project.GetSourceGeneratedDocumentsAsync(cancellationToken);

            // Search generated documents in stable path order.
            foreach (var generatedDocument in generatedDocuments.OrderBy(item => item.FilePath ?? item.Name, PathComparer))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var root = await generatedDocument.GetSyntaxRootAsync(cancellationToken);

                // Skip generated documents without syntax.
                if (root is null)
                {
                    continue;
                }

                // Match the exact immutable syntax tree.
                if (ReferenceEquals(root.SyntaxTree, syntaxTree))
                {
                    return new LocatedSemanticDocument(generatedDocument, true);
                }
            }
        }

        return null;
    }

    private static SemanticSourceLocation? CreateLocation(
        AdvancedSemanticSnapshot snapshot,
        SemanticSourceProjection projection,
        Location location)
    {
        // Ignore metadata locations and missing source trees.
        if (!location.IsInSource || location.SourceTree is null)
        {
            return null;
        }

        // Resolve the loaded document for this source tree.
        var document = snapshot.Solution.GetDocument(location.SourceTree);

        // Skip locations without a loaded document.
        if (document is null)
        {
            return null;
        }

        return CreateDocumentLocation(document, location.SourceTree, location.SourceSpan, projection);
    }

    private static SemanticSourceLocation CreateDocumentLocation(
        Document document,
        SyntaxTree syntaxTree,
        TextSpan span,
        SemanticSourceProjection projection,
        bool? isSourceGenerated = null)
    {
        // Convert compiler line coordinates to the host's one-based source range.
        var lineSpan = syntaxTree.GetLineSpan(span);
        var filePath = document.FilePath ?? document.Name;
        var range = new SourceRange(
            lineSpan.StartLinePosition.Line + 1,
            lineSpan.StartLinePosition.Character + 1,
            lineSpan.EndLinePosition.Line + 1,
            lineSpan.EndLinePosition.Character + 1);

        // Add generated and linked classification from the shared source projection.
        var isGenerated = projection.IsGenerated(syntaxTree, isSourceGenerated == true);
        return new(
            document.Project.Name,
            projection.GetTargetFramework(document.Project.Id),
            filePath,
            range,
            isGenerated,
            projection.IsLinked(filePath));
    }

    private static bool TryAddImpact(
        Dictionary<string, ImpactNode> nodes,
        List<ImpactEdge> edges,
        SemanticTraversalLimits limits,
        string fromId,
        string id,
        string displayName,
        ImpactKind kind,
        SemanticSourceLocation? location,
        string? projectName,
        string reason)
    {
        // Reject additions that exceed either traversal bound.
        if ((!nodes.ContainsKey(id) && nodes.Count >= limits.MaximumNodes) || edges.Count >= limits.MaximumEdges)
        {
            return false;
        }

        nodes.TryAdd(id, new ImpactNode(id, displayName, kind, location, projectName));
        edges.Add(new ImpactEdge(fromId, id, kind, reason));
        return true;
    }

    private static void UpdateImpactBounds(
        IReadOnlyDictionary<string, ImpactNode> nodes,
        IReadOnlyCollection<ImpactEdge> edges,
        SemanticTraversalLimits limits,
        ref bool nodeReached,
        ref bool edgeReached)
    {
        nodeReached |= nodes.Count >= limits.MaximumNodes;
        edgeReached |= edges.Count >= limits.MaximumEdges;
    }

    private static bool IsTestProject(Project project)
    {
        return project.Name.Contains("Test", StringComparison.OrdinalIgnoreCase)
            || project.MetadataReferences.Any(reference => reference.Display?.Contains("xunit", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static bool IsPatternKind(SyntaxNode node, CSharpPatternKind kind)
    {
        // Map each pattern kind to its C# syntax shape.
        return kind switch
        {
            CSharpPatternKind.Declaration => node is MemberDeclarationSyntax,
            CSharpPatternKind.TypeDeclaration => node is TypeDeclarationSyntax,
            CSharpPatternKind.MethodDeclaration => node is MethodDeclarationSyntax,
            CSharpPatternKind.PropertyDeclaration => node is PropertyDeclarationSyntax,
            CSharpPatternKind.FieldDeclaration => node is FieldDeclarationSyntax,
            CSharpPatternKind.Attribute => node is AttributeSyntax,
            CSharpPatternKind.Invocation => node is InvocationExpressionSyntax,
            CSharpPatternKind.ObjectCreation => node is ObjectCreationExpressionSyntax,
            CSharpPatternKind.MemberAccess => node is MemberAccessExpressionSyntax,
            _ => false,
        };
    }

    private static bool MatchesPattern(SyntaxNode node, CSharpPattern pattern)
    {
        // Read the syntax name before applying predicates.
        var name = GetSimpleName(node);

        // Reject a different syntax name.
        if (pattern.Name is not null && !string.Equals(pattern.Name, name, StringComparison.Ordinal))
        {
            return false;
        }

        // Apply the containing-type predicate when supplied.
        if (pattern.ContainingType is not null)
        {
            var containing = node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;

            // Reject a different containing type.
            if (!string.Equals(pattern.ContainingType, containing, StringComparison.Ordinal))
            {
                return false;
            }
        }

        // Collect modifiers for the requested predicate.
        var modifiers = GetModifiers(node);
        var requiredModifiers = pattern.RequiredModifiers ?? [];

        // Require every requested modifier.
        if (requiredModifiers.Any(required => !modifiers.Any(token => token.ValueText == required)))
        {
            return false;
        }

        // Match attributes after the other predicates.
        var attributes = GetAttributes(node);
        var requiredAttributes = pattern.RequiredAttributes ?? [];
        return requiredAttributes.All(required => attributes.Any(actual => AttributeNamesEqual(required, actual)));
    }

    private static string? GetSimpleName(SyntaxNode node)
    {
        // Extract the comparable name for each supported syntax shape.
        return node switch
        {
            BaseTypeDeclarationSyntax declaration => declaration.Identifier.ValueText,
            MethodDeclarationSyntax declaration => declaration.Identifier.ValueText,
            PropertyDeclarationSyntax declaration => declaration.Identifier.ValueText,
            VariableDeclaratorSyntax declaration => declaration.Identifier.ValueText,
            FieldDeclarationSyntax declaration => declaration.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText,
            AttributeSyntax attribute => attribute.Name.ToString().Split('.').Last(),
            InvocationExpressionSyntax invocation => GetExpressionName(invocation.Expression),
            ObjectCreationExpressionSyntax creation => creation.Type.ToString().Split('.').Last(),
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            _ => null,
        };
    }

    private static string? GetExpressionName(ExpressionSyntax expression)
    {
        // Read the invoked name without its receiver.
        return expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            _ => null,
        };
    }

    private static SyntaxTokenList GetModifiers(SyntaxNode node)
    {
        // Read modifiers only from supported declarations.
        return node switch
        {
            MemberDeclarationSyntax member => member.Modifiers,
            LocalFunctionStatementSyntax local => local.Modifiers,
            _ => default,
        };
    }

    private static IReadOnlyList<string> GetAttributes(SyntaxNode node)
    {
        // Read attribute lists from members and parameters.
        var lists = node switch
        {
            MemberDeclarationSyntax member => member.AttributeLists,
            ParameterSyntax parameter => parameter.AttributeLists,
            _ => default,
        };
        return lists.SelectMany(list => list.Attributes).Select(attribute => attribute.Name.ToString().Split('.').Last()).ToArray();
    }

    private static bool AttributeNamesEqual(string expected, string actual)
    {
        static string TrimSuffix(string value) => value.EndsWith("Attribute", StringComparison.Ordinal)
            ? value[..^"Attribute".Length]
            : value;
        return string.Equals(TrimSuffix(expected), TrimSuffix(actual), StringComparison.Ordinal);
    }

    private static string? NormalizeScope(string? path, string repositoryPath)
    {
        // Keep an absent scope unrestricted.
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // Normalize the scope relative to the repository.
        var fullPath = Path.GetFullPath(path, repositoryPath);

        // Reject a scope outside the repository root.
        if (!fullPath.Equals(repositoryPath, PathComparison)
            && !fullPath.StartsWith(repositoryPath + Path.DirectorySeparatorChar, PathComparison))
        {
            throw new UnauthorizedAccessException("Semantic query scope escapes the repository root.");
        }

        return fullPath;
    }

    private static bool IsInScope(string? filePath, string? scope)
    {
        // Accept any path when no scope was supplied.
        if (scope is null)
        {
            return true;
        }

        return filePath is not null && (filePath.Equals(scope, PathComparison)
            || filePath.StartsWith(scope + Path.DirectorySeparatorChar, PathComparison));
    }

    private static bool IsGeneratedPath(string path)
    {
        return CodeExploreGeneratedSourceClassifier.IsGeneratedPath(path);
    }

    private static string BoundText(string value, int maximum)
    {
        return value.Length <= maximum ? value : value[..maximum];
    }

    private static string[] BuildOmissions(bool depth, bool nodes, bool edges, bool time)
    {
        // Collect the reached traversal limits.
        var omissions = new List<string>();

        // Disclose the depth limit.
        if (depth)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The traversal depth limit was reached."));
        }

        // Disclose the node limit.
        if (nodes)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The traversal node limit was reached."));
        }

        // Disclose the edge limit.
        if (edges)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The traversal edge limit was reached."));
        }

        // Disclose the elapsed-time limit.
        if (time)
        {
            omissions.Add(ModelVisibleStructuredFact.Exact(
                "The traversal time limit was reached."));
        }

        omissions.Add(ModelVisibleStructuredFact.Exact(
            "Dynamic, reflection, and runtime-only call targets are not resolved."));
        return [.. omissions];
    }

    private static void EnsureCurrent(SemanticEngine engine, long generation)
    {
        // Reject results from a replaced semantic generation.
        if (!engine.IsCurrentGeneration(generation))
        {
            throw new InvalidOperationException("The semantic workspace changed while the query was running; stale results were discarded.");
        }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}

/// <summary>Caches stable source-projection metadata for one semantic query.</summary>
internal sealed class SemanticSourceProjection
{
    private readonly ConcurrentDictionary<SyntaxTree, bool> _generatedDocuments = new();
    private readonly IReadOnlyDictionary<ProjectId, string> _targetFrameworks;
    private readonly IReadOnlyDictionary<string, int> _documentPathCounts;

    /// <summary>Initializes a new instance of the <see cref="SemanticSourceProjection"/> class.</summary>
    internal SemanticSourceProjection(Solution solution, CancellationToken cancellationToken)
    {
        // Collect framework and linked-path metadata.
        var targetFrameworks = new Dictionary<ProjectId, string>();
        var documentPathCounts = new Dictionary<string, int>(PathComparer);

        // Capture each project's framework and loaded paths.
        foreach (var project in solution.Projects.OrderBy(project => project.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            targetFrameworks[project.Id] = ReadTargetFramework(project.FilePath);

            // Count physical source paths across projects.
            foreach (var document in project.Documents)
            {
                // Ignore documents without a physical path.
                if (document.FilePath is { } filePath)
                {
                    documentPathCounts[filePath] = documentPathCounts.GetValueOrDefault(filePath) + 1;
                }
            }
        }

        // Retain the captured metadata for this query.
        _targetFrameworks = targetFrameworks;
        _documentPathCounts = documentPathCounts;
    }

    /// <summary>Gets the captured target framework for a project.</summary>
    internal string GetTargetFramework(ProjectId projectId)
    {
        return _targetFrameworks.GetValueOrDefault(projectId, string.Empty);
    }

    /// <summary>Returns whether a source path was loaded by more than one project.</summary>
    internal bool IsLinked(string filePath)
    {
        return _documentPathCounts.GetValueOrDefault(filePath) > 1;
    }

    /// <summary>Classifies one document once for this immutable query projection.</summary>
    internal bool IsGenerated(SyntaxTree syntaxTree, bool isSourceGenerated)
    {
        // Use the compiler's generated-document classification.
        if (isSourceGenerated)
        {
            return true;
        }

        return _generatedDocuments.GetOrAdd(
            syntaxTree,
            tree => CodeExploreGeneratedSourceClassifier.IsGeneratedPath(tree.FilePath)
                || CodeExploreGeneratedSourceClassifier.HasGeneratedHeader(tree.GetRoot()));
    }

    private static string ReadTargetFramework(string? projectFilePath)
    {
        // Return no framework when the project file is unavailable.
        if (projectFilePath is null || !File.Exists(projectFilePath))
        {
            return string.Empty;
        }

        var document = XDocument.Load(projectFilePath, LoadOptions.None);
        return document.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "TargetFramework")?.Value.Trim()
            ?? document.Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "TargetFrameworks")?.Value
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim()
            ?? string.Empty;
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}

/// <summary>Compiler-readiness state captured before deciding whether code_explore can return source.</summary>
internal sealed record CodeExploreReadinessSnapshot(
    Solution? Solution,
    IReadOnlySet<ProjectId> CompiledProjects,
    SemanticConfidenceLevel Confidence,
    string? RepositoryPath,
    string? WorkspacePath,
    long Generation,
    long SourceGeneration);

/// <summary>Immutable compiler-aware state captured for one advanced query.</summary>
internal sealed record AdvancedSemanticSnapshot(
    Solution Solution,
    IReadOnlySet<ProjectId> CompiledProjects,
    SemanticConfidenceLevel Confidence,
    string RepositoryPath,
    string WorkspacePath,
    long Generation)
{
    /// <summary>Original immutable input admitted before restricting analysis to candidate projects.</summary>
    internal Solution SourceSolution { get; init; } = Solution;
}
