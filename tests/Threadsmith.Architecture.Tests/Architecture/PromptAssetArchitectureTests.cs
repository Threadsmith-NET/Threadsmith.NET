namespace Threadsmith.Architecture.Tests.Architecture;

using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Threadsmith.Context;
using Threadsmith.Core;
using Xunit;

/// <summary>Guards the complete deployed-prompt catalog and governed literal sinks.</summary>
public static partial class PromptAssetArchitectureTests
{
    private static readonly HashSet<string> GovernedRendererTypes =
    [
        "AdvancedSemanticMarkdownRenderer",
        "CodeExploreMarkdownRenderer",
        "DelegateAgentsResultRenderer",
    ];

    private static readonly HashSet<string> GovernedModelTextBuilderMethods =
    [
    ];

    private static readonly IReadOnlyDictionary<string, HashSet<string>> GovernedStructuredTextProperties =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["AgentAssignment"] = ["Tasks"],
            ["CodeExploreAvailability"] = ["Reason", "RecommendedActions"],
            ["CodeExploreAnchorResolution"] = ["Reason"],
            ["CodeExploreAllocationFileSummary"] = ["OmissionReason"],
            ["CodeExploreArtifactContinuationTarget"] = ["Reason"],
            ["CodeExploreAssociatedArtifact"] = ["Omissions"],
            ["CodeExploreBackReference"] = ["Reason"],
            ["CodeExploreNextActionHint"] = ["Message"],
            ["CodeExploreSourceGuarantee"] = ["Message"],
            ["CodeExploreContinuationTarget"] = ["Reason"],
            ["CodeExploreNotShownTarget"] = ["Reason"],
            ["CodeExplorePresentation"] = ["ModelSummary", "NextActions"],
            ["CodeExploreCoverage"] = ["Omissions"],
            ["CodeExploreArtifactCoverage"] = ["Omissions"],
            ["CodeExploreBlastRadius"] = ["Omissions"],
            ["CodeExploreResult"] = ["Omissions"],
            ["CodeExploreFlowBoundary"] = ["Reason"],
            ["CodeExploreDispatchBranch"] = ["Omissions"],
            ["CodeExploreFlowEdge"] = ["Proof"],
            ["CodeExploreFlowPath"] = ["Reason"],
            ["CodeExploreFileRelevanceSummary"] = ["Reason"],
            ["CodeExploreDedupSummary"] = ["Reasons"],
            ["SemanticTraversalSummary"] = ["Omissions"],
            ["CSharpPatternSearchResult"] = ["Omissions"],
            ["GeneratedCodeResult"] = ["Omissions"],
            ["MalformedInvocationDiagnostic"] = ["SafeMessage"],
            ["MutationCorrectionContext"] = ["SafeReason"],
            ["SkillWorkflowCheckpoint"] = ["NextAction"],
            ["WebFetchResponse"] = ["TrustBoundary"],
            ["WebSearchResponse"] = ["TrustBoundary"],
        };

    private static readonly IReadOnlyDictionary<string, int[]> GovernedStructuredTextOrdinals =
        new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["CodeExploreAvailability"] = [1, 6],
            ["CodeExploreAnchorResolution"] = [6],
            ["CodeExploreAllocationFileSummary"] = [5],
            ["CodeExploreArtifactContinuationTarget"] = [5],
            ["CodeExploreAssociatedArtifact"] = [10],
            ["CodeExploreBackReference"] = [7],
            ["CodeExploreNextActionHint"] = [1],
            ["CodeExploreSourceGuarantee"] = [10],
            ["CodeExploreContinuationTarget"] = [9],
            ["CodeExploreNotShownTarget"] = [3],
            ["CodeExplorePresentation"] = [0, 3],
            ["CodeExploreCoverage"] = [4],
            ["CodeExploreArtifactCoverage"] = [12],
            ["CodeExploreBlastRadius"] = [9],
            ["CodeExploreResult"] = [5],
            ["CodeExploreFlowBoundary"] = [3],
            ["CodeExploreDispatchBranch"] = [5],
            ["CodeExploreFlowEdge"] = [8],
            ["CodeExploreFlowPath"] = [5],
            ["CodeExploreFileRelevanceSummary"] = [9],
            ["CodeExploreDedupSummary"] = [6],
            ["SemanticTraversalSummary"] = [7],
            ["CSharpPatternSearchResult"] = [4],
            ["GeneratedCodeResult"] = [4],
            ["MutationCorrectionContext"] = [3],
        };

    private static readonly IReadOnlyDictionary<string, HashSet<string>> GovernedLiteralExclusions =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["AdvancedSemanticMarkdownRenderer.AppendCodeBlock"] = ["csharp"],
            ["AdvancedSemanticMarkdownRenderer.FormatImpactLocation"] = [" — project "],
            ["AdvancedSemanticMarkdownRenderer.Pluralize"] = ["s"],
            ["AdvancedSemanticMarkdownRenderer.Render"] = ["host default"],
            ["CodeExploreMarkdownRenderer.AppendAssociatedArtifacts"] = ["artifact", "text"],
            ["CodeExploreMarkdownRenderer.AppendSourceCode"] = ["csharp", "generated", "linked"],
            ["CodeExploreMarkdownRenderer.AppendHeader"] = ["C# code"],
            ["CodeExploreMarkdownRenderer.FormatOptionalRange"] = [":L", "-L"],
            ["CodeExploreMarkdownRenderer.FormatRange"] = ["L", "-L"],
            ["CodeExploreMarkdownRenderer.PluralSuffix"] = ["s"],
            ["ContextAssembler.BuildStructuredMessages"] =
            [
                "<task_state>",
                "</task_state>",
                "\n<governed_state>",
                "</governed_state>",
                "\n<evidence_set>",
                "</evidence_set>",
                "\n<available_tools>",
                "</available_tools>",
                "\n<required_output>",
                "</required_output>",
            ],
            ["ContextAssembler.BuildModelInput"] =
            [
                "<system_policy>",
                "</system_policy>",
                "<conversation_instructions>",
                "</conversation_instructions>",
                "<task>",
                "</task>",
                "<current_turn untrusted=\"true\">",
                "</current_turn>",
                "<governed_state>",
                "</governed_state>",
                "<evidence_set>",
                "</evidence_set>",
                "<available_tools>",
                "</available_tools>",
                "<required_output>",
                "</required_output>",
            ],
            ["CorrectiveMessageFactory.CreateToolBatchFailureSummary"] =
            [
                "unknown",
                "unknown tool",
                "tool '",
            ],
            ["DelegateAgentsResultRenderer.RenderFinding"] = [" symbol="],
            ["MalformedInvocationException.CreateCompatibilityDiagnostic"] =
            [
                "The model emitted a malformed invocation.",
            ],
            ["SessionApplication.CreateReducedToolResultMessage"] = ["{\"isTruncated\":true}"],
        };

    private static readonly string[] PromptOwners =
    [
        "Threadsmith.Context",
        "Threadsmith.DotNet",
        "Threadsmith.Execution",
        "Threadsmith.Mcp",
        "Threadsmith.Models",
        "Threadsmith.Models.OpenAiCodex",
        "Threadsmith.Skills",
        "Threadsmith.Tools",
    ];

    private static readonly string[] GovernedSourceProjects =
    [
        .. PromptOwners,
        "Threadsmith.App",
    ];

    private static string RepositoryRoot => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    /// <summary>Constants, metadata, sources, deployment globs, and documentation form one exact catalog.</summary>
    [Fact]
    public static void PromptCatalog_IsAnExactSourceDeploymentDocumentationBijection()
    {
        // Establish the code-owned filename and metadata catalog.
        var constants = PromptFileNames.All.ToArray();
        var reflectedConstants = typeof(PromptFileNames)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => Assert.IsType<string>(field.GetRawConstantValue()))
            .ToArray();
        var definitions = PromptAssetCatalog.All.ToArray();
        Assert.Equal(constants.Length, constants.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(
            reflectedConstants.Order(StringComparer.Ordinal),
            constants.Order(StringComparer.Ordinal));
        Assert.Equal(
            constants.Order(StringComparer.Ordinal),
            definitions.Select(definition => definition.FileName).Order(StringComparer.Ordinal));

        // Match source assets to the catalog and validate each asset's token contract.
        var sourceFiles = PromptOwners
            .SelectMany(owner => Directory.GetFiles(
                Path.Combine(RepositoryRoot, "src", owner, "Prompts"),
                "*.md",
                SearchOption.TopDirectoryOnly))
            .ToArray();
        Assert.Equal(constants.Length, sourceFiles.Length);
        Assert.Equal(constants.Length, sourceFiles.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Verify each declared asset and its exact token set.
        foreach (var definition in definitions)
        {
            var path = Path.Combine(
                RepositoryRoot,
                "src",
                definition.Owner,
                "Prompts",
                definition.FileName);
            Assert.True(File.Exists(path), $"Missing source prompt asset: {definition.Owner}/Prompts/{definition.FileName}");
            var bytes = File.ReadAllBytes(path);
            Assert.InRange(bytes.Length, 0, DeployedPromptLoader.MaximumFileBytes);
            var tokens = PromptTokenRegex().Matches(File.ReadAllText(path))
                .Select(match => match.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
            Assert.Equal(
                definition.RequiredTokens.Concat(definition.OptionalTokens).Order(StringComparer.Ordinal),
                tokens.Order(StringComparer.Ordinal));
        }

        // Check that application deployment includes every prompt-owning project.
        var appProject = XDocument.Load(Path.Combine(
            RepositoryRoot,
            "src",
            "Threadsmith.App",
            "Threadsmith.App.csproj"));
        var deployedOwners = appProject.Descendants("ThreadsmithPromptAsset")
            .Select(element => element.Attribute("Include")?.Value)
            .OfType<string>()
            .Select(include => include.Split('\\', StringSplitOptions.RemoveEmptyEntries)[1])
            .ToArray();
        Assert.Equal(PromptOwners.Order(StringComparer.Ordinal), deployedOwners.Order(StringComparer.Ordinal));

        // Match both documentation catalogs to the declared filenames and tokens.
        var documented = File.ReadLines(Path.Combine(RepositoryRoot, "docs", "operations", "prompts.md"))
            .Select(line => PromptDocumentationRowRegex().Match(line))
            .Where(match => match.Success)
            .ToArray();
        Assert.Equal(constants.Length, documented.Length);
        Assert.Equal(
            constants.Order(StringComparer.Ordinal),
            documented.Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal));

        // Verify the owner, deployment path, and tokens in each documentation row.
        foreach (var row in documented)
        {
            var definition = PromptAssetCatalog.Get(row.Groups[1].Value);
            Assert.Equal(definition.Owner, row.Groups[2].Value);
            Assert.Equal("prompts/" + definition.FileName, row.Groups[3].Value);
            var documentedTokens = DocumentationTokenRegex().Matches(row.Groups[4].Value)
                .Select(match => match.Groups[1].Value)
                .ToArray();
            var declaredTokens = definition.RequiredTokens.Concat(definition.OptionalTokens).ToArray();
            Assert.Equal(
                declaredTokens.Order(StringComparer.Ordinal),
                documentedTokens.Order(StringComparer.Ordinal));
            Assert.Equal(declaredTokens.Length == 0, row.Groups[4].Value == "None");
        }

        // Verify the separate filename reference and its required and optional tokens.
        var referenceRows = File.ReadLines(Path.Combine(RepositoryRoot, "docs", "prompt-file-reference.md"))
            .Select(line => PromptReferenceRowRegex().Match(line))
            .Where(match => match.Success)
            .ToArray();
        Assert.Equal(constants.Order(StringComparer.Ordinal), referenceRows.Select(row => row.Groups[1].Value).Order(StringComparer.Ordinal));

        // Compare each reference row with its required and optional token sets.
        foreach (var row in referenceRows)
        {
            var definition = PromptAssetCatalog.Get(row.Groups[1].Value);
            var tokens = row.Groups[2].Value.Split("; optional:", 2, StringSplitOptions.TrimEntries);
            var required = DocumentationTokenRegex().Matches(tokens[0])
                .Select(token => token.Groups[1].Value)
                .Where(token => token != "None");
            Assert.Equal(
                definition.RequiredTokens.Order(StringComparer.Ordinal),
                required.Order(StringComparer.Ordinal));
            Assert.Equal(
                definition.OptionalTokens.Order(StringComparer.Ordinal),
                DocumentationTokenRegex().Matches(tokens.Length == 2 ? tokens[1] : string.Empty)
                    .Select(token => token.Groups[1].Value).Order(StringComparer.Ordinal));
        }
    }

    /// <summary>Governed model/tool/provider sinks cannot reintroduce meaningful direct string literals.</summary>
    [Fact]
    public static void GovernedPromptSinks_HaveNoMeaningfulDirectStringLiterals()
    {
        // Arrange source scanning and track violations and used exclusions.
        var cancellationToken = TestContext.Current.CancellationToken;
        var violations = new List<string>();
        var usedExclusions = new HashSet<string>(StringComparer.Ordinal);

        // Inspect each governed project source.
        foreach (var path in GovernedSourceProjects
            .Select(owner => Path.Combine(RepositoryRoot, "src", owner))
            .SelectMany(directory => SourceEncodingTests.EnumerateCSharpSources(directory, cancellationToken)))
        {
            var root = CSharpSyntaxTree.ParseText(
                File.ReadAllText(path),
                cancellationToken: cancellationToken).GetRoot(cancellationToken);

            // Check direct and structured object-initializer sinks.
            foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                // Skip assignments that do not name an initializer property.
                if (assignment.Left is not IdentifierNameSyntax identifier)
                {
                    continue;
                }

                // Classify the initializer property against the governed sink catalogs.
                var objectCreation = assignment.Ancestors().OfType<ObjectCreationExpressionSyntax>().FirstOrDefault();
                var typeName = objectCreation?.Type.ToString();
                var isDirectSink = (identifier.Identifier.ValueText == "Description"
                        && typeName is "ToolDefinition" or "ModelToolDefinition")
                    || (identifier.Identifier.ValueText == "Content"
                        && typeName is "ModelContentPart" or "ModelMessage" or "ModelProviderInstructions");
                var isStructuredSink = identifier.Identifier.ValueText == "CurrentTurnHostContext"
                    || (typeName is not null
                        && GovernedStructuredTextProperties.TryGetValue(typeName, out var properties)
                        && properties.Contains(identifier.Identifier.ValueText));

                // Report literal text in direct model-content fields.
                if (isDirectSink && ContainsMeaningfulLiteral(assignment.Right, assignment))
                {
                    AddViolationUnlessExcluded(
                        violations,
                        path,
                        assignment,
                        assignment.Right,
                        usedExclusions);
                }

                // Check structured text with its separate literal rules.
                if (isStructuredSink)
                {
                    AddStructuredViolationUnlessExcluded(
                        violations,
                        path,
                        assignment,
                        assignment.Right,
                        usedExclusions);
                }
            }

            // Check host-context assignments through member access.
            foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                // Check host-context text set through member access.
                if (assignment.Left is MemberAccessExpressionSyntax member
                    && member.Name.Identifier.ValueText == "CurrentTurnHostContext")
                {
                    AddStructuredViolationUnlessExcluded(
                        violations,
                        path,
                        assignment,
                        assignment.Right,
                        usedExclusions);
                }
            }

            // Check governed property defaults as well as object initializers.
            foreach (var property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            {
                var typeName = property.Ancestors().OfType<TypeDeclarationSyntax>()
                    .FirstOrDefault()?.Identifier.ValueText;

                // Check defaults for governed structured text properties.
                if (property.Initializer is not null
                    && typeName is not null
                    && GovernedStructuredTextProperties.TryGetValue(typeName, out var properties)
                    && properties.Contains(property.Identifier.ValueText))
                {
                    AddStructuredViolationUnlessExcluded(
                        violations,
                        path,
                        property,
                        property.Initializer.Value,
                        usedExclusions);
                }
            }

            // Inspect governed constructor arguments in explicit and target-typed creations.
            foreach (var creation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            {
                var typeName = creation.Type.ToString();

                // Skip creations that have no constructor arguments.
                if (creation.ArgumentList is not { } argumentList)
                {
                    continue;
                }

                // Inspect each governed constructor argument.
                foreach (var expression in EnumerateGovernedStructuredArguments(
                    typeName,
                    argumentList.Arguments))
                {
                    AddStructuredViolationUnlessExcluded(
                        violations,
                        path,
                        creation,
                        expression,
                        usedExclusions);
                }
            }

            // Resolve target-typed creations before checking their arguments.
            foreach (var creation in root.DescendantNodes().OfType<ImplicitObjectCreationExpressionSyntax>())
            {
                var typeName = GetImplicitObjectCreationTypeName(creation);

                // Skip target-typed creations whose type is unknown.
                if (typeName is null)
                {
                    continue;
                }

                // Inspect each governed argument after type resolution.
                foreach (var expression in EnumerateGovernedStructuredArguments(
                    typeName,
                    creation.ArgumentList.Arguments))
                {
                    AddStructuredViolationUnlessExcluded(
                        violations,
                        path,
                        creation,
                        expression,
                        usedExclusions);
                }
            }

            // Inspect message factories, prompt rendering, and model-visible builder calls.
            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                // Resolve the method name from the invocation syntax.
                var name = invocation.Expression switch
                {
                    IdentifierNameSyntax direct => direct.Identifier.ValueText,
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    _ => string.Empty,
                };
                var arguments = invocation.ArgumentList.Arguments;

                // Validate fact markers before normal invocation checks.
                if (IsStructuredFactMarker(invocation))
                {
                    // Reject misplaced markers or invalid marker content.
                    if (!IsWithinGovernedStructuredSink(invocation)
                        || arguments.Count != 1
                        || ContainsObviousModelDirectedAction(arguments[0].Expression))
                    {
                        AddViolation(violations, path, invocation);
                    }

                    continue;
                }

                // Check direct factory content before structured builder values.
                var governedContentArgument = GetGovernedContentArgument(name, arguments);

                // Report literal text passed to governed factory content.
                if (governedContentArgument is not null
                    && ContainsMeaningfulLiteral(governedContentArgument, invocation))
                {
                    AddViolationUnlessExcluded(
                        violations,
                        path,
                        invocation,
                        governedContentArgument,
                        usedExclusions);
                }

                // Check descriptions in tool-definition factories.
                if (name == "Create"
                    && invocation.Expression.ToString().StartsWith(
                        "ToolDefinitionFactory.Create",
                        StringComparison.Ordinal)
                    && arguments.Count > 1)
                {
                    AddViolationUnlessExcluded(
                        violations,
                        path,
                        invocation,
                        arguments[1].Expression,
                        usedExclusions);
                }

                // Check text added to omission collections.
                if (name is "Add" or "AddRange"
                    && invocation.Expression is MemberAccessExpressionSyntax collectionAccess
                    && collectionAccess.Expression is IdentifierNameSyntax collectionIdentifier
                    && collectionIdentifier.Identifier.ValueText.Contains(
                        "omission",
                        StringComparison.OrdinalIgnoreCase)
                    && arguments.Count > 0)
                {
                    // Inspect each value added to the omission collection.
                    foreach (var argument in arguments)
                    {
                        AddStructuredViolationUnlessExcluded(
                            violations,
                            path,
                            invocation,
                            argument.Expression,
                            usedExclusions);
                    }
                }

                // Require catalog filenames and inspect rendered token values.
                var promptFileArgument = GetPromptFileArgument(invocation, name, arguments);

                // Check prompt filenames and render-token values when present.
                if (promptFileArgument is not null)
                {
                    // Require a code-owned filename instead of prompt text.
                    if (ContainsMeaningfulLiteral(promptFileArgument, invocation))
                    {
                        AddViolation(violations, path, invocation);
                    }

                    // Resolve any token-value argument for the same rendering call.
                    var promptTokensArgument = GetPromptTokensArgument(name, arguments);

                    // Check token content when the call supplies tokens.
                    if (promptTokensArgument is not null)
                    {
                        // Inspect each model-visible token value.
                        foreach (var tokenValue in EnumeratePromptRenderTokenValues(
                            promptTokensArgument,
                            invocation))
                        {
                            AddStructuredViolationUnlessExcluded(
                                violations,
                                path,
                                invocation,
                                tokenValue,
                                usedExclusions);
                        }
                    }
                }

                // Check text appended by governed renderers and builders.
                if (name is "Append" or "AppendLine"
                    && (IsGovernedRenderer(invocation) || IsGovernedModelTextBuilder(invocation))
                    && arguments.Count > 0)
                {
                    AddStructuredViolationUnlessExcluded(
                        violations,
                        path,
                        invocation,
                        arguments[0].Expression,
                        usedExclusions);
                }

                // Check values added by governed renderers.
                if (name is "Add" or "AddRange"
                    && IsGovernedRenderer(invocation))
                {
                    // Inspect each value passed to the renderer collection.
                    foreach (var argument in arguments)
                    {
                        AddStructuredViolationUnlessExcluded(
                            violations,
                            path,
                            invocation,
                            argument.Expression,
                            usedExclusions);
                    }
                }
            }

            // Inspect renderer results and tool-result fallback expressions.
            foreach (var returnStatement in root.DescendantNodes().OfType<ReturnStatementSyntax>())
            {
                // Check returned expressions from governed renderers.
                if (returnStatement.Expression is not null && IsGovernedRenderer(returnStatement))
                {
                    AddRendererViolationUnlessExcluded(
                        violations,
                        path,
                        returnStatement,
                        returnStatement.Expression,
                        usedExclusions);
                }
            }

            // Check expression-bodied renderer results.
            foreach (var arrowExpression in root.DescendantNodes().OfType<ArrowExpressionClauseSyntax>())
            {
                // Apply renderer rules only to governed methods.
                if (IsGovernedRenderer(arrowExpression))
                {
                    AddRendererViolationUnlessExcluded(
                        violations,
                        path,
                        arrowExpression,
                        arrowExpression.Expression,
                        usedExclusions);
                }
            }

            // Check fallback chains that can supply model-visible result text.
            foreach (var coalesceExpression in root.DescendantNodes()
                .OfType<BinaryExpressionSyntax>()
                .Where(expression => expression.IsKind(SyntaxKind.CoalesceExpression)))
            {
                // Check fallback text that can reach a tool result.
                if (IsToolResultFallbackChain(coalesceExpression)
                    && ContainsMeaningfulLiteral(coalesceExpression, coalesceExpression))
                {
                    AddViolationUnlessExcluded(
                        violations,
                        path,
                        coalesceExpression,
                        coalesceExpression,
                        usedExclusions);
                }
            }
        }

        // Assert that all inspected sinks use the governed prompt path.
        Assert.True(
            violations.Count == 0,
            "Governed prompt sinks contain direct meaningful literals:" + Environment.NewLine
                + string.Join(Environment.NewLine, violations));

        // Reject stale exclusions as well as newly introduced literal violations.
        var declaredExclusions = GovernedLiteralExclusions
            .SelectMany(entry => entry.Value.Select(fragment => CreateExclusionKey(entry.Key, fragment)))
            .Order(StringComparer.Ordinal);
        Assert.Equal(declaredExclusions, usedExclusions.Order(StringComparer.Ordinal));
    }

    /// <summary>The structured-fact marker is limited to governed factual DTO fields.</summary>
    [Fact]
    public static void StructuredFactMarker_IsLimitedToGovernedFactualFields()
    {
        // Verify that a complete marked fact is allowed in a governed field.
        var markedFact = ParseObjectCreation(
            "new CodeExploreAvailability(Reason: ModelVisibleStructuredFact.Exact(\"The graph bound was reached.\"))");
        var markedFactInvocation = Assert.Single(
            markedFact.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            IsStructuredFactMarker);
        Assert.True(IsWithinGovernedStructuredSink(markedFactInvocation));
        Assert.False(ContainsObviousModelDirectedAction(
            Assert.Single(markedFactInvocation.ArgumentList.Arguments).Expression));
        Assert.Empty(EnumerateGovernedStructuredArguments(
                markedFact.Type.ToString(),
                Assert.IsType<ArgumentListSyntax>(markedFact.ArgumentList).Arguments)
            .SelectMany(expression => GetMeaningfulLiteralFragments(
                expression,
                markedFact,
                traverseInvocationArguments: true)));

        // Verify that the same unmarked fact remains a literal violation.
        var unmarkedFact = ParseObjectCreation(
            "new CodeExploreAvailability(Reason: \"The graph bound was reached.\")");
        Assert.NotEmpty(EnumerateGovernedStructuredArguments(
                unmarkedFact.Type.ToString(),
                Assert.IsType<ArgumentListSyntax>(unmarkedFact.ArgumentList).Arguments)
            .SelectMany(expression => GetMeaningfulLiteralFragments(
                expression,
                unmarkedFact,
                traverseInvocationArguments: true)));

        // Verify that the marker cannot authorize model-directed actions.
        var markedAction = ParseObjectCreation(
            "new CodeExploreAvailability(Reason: ModelVisibleStructuredFact.Exact(\"Retry with a smaller graph bound.\"))");
        var markedActionInvocation = Assert.Single(
            markedAction.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            IsStructuredFactMarker);
        Assert.True(IsWithinGovernedStructuredSink(markedActionInvocation));
        Assert.True(ContainsObviousModelDirectedAction(
            Assert.Single(markedActionInvocation.ArgumentList.Arguments).Expression));

        // Verify that action wording also fails without a marker.
        var unmarkedAction = ParseObjectCreation(
            "new CodeExploreAvailability(Reason: \"Retry with a smaller graph bound.\")");
        Assert.NotEmpty(EnumerateGovernedStructuredArguments(
                unmarkedAction.Type.ToString(),
                Assert.IsType<ArgumentListSyntax>(unmarkedAction.ArgumentList).Arguments)
            .SelectMany(expression => GetMeaningfulLiteralFragments(
                expression,
                unmarkedAction,
                traverseInvocationArguments: true)));

        // Reject markers outside a governed factual field.
        var markerInNonGovernedMember = ParseObjectCreation(
            "new CodeExploreAvailability(Available: ModelVisibleStructuredFact.Exact(\"not a governed field\"))");
        var nonGovernedInvocation = Assert.Single(
            markerInNonGovernedMember.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            IsStructuredFactMarker);
        Assert.False(IsWithinGovernedStructuredSink(nonGovernedInvocation));

        // Reject partial marking inside a larger text expression.
        var markerInConcatenation = ParseObjectCreation(
            "new CodeExploreAvailability(Reason: \"prefix \" + ModelVisibleStructuredFact.Exact(\"fact\"))");
        var concatenatedInvocation = Assert.Single(
            markerInConcatenation.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            IsStructuredFactMarker);
        Assert.False(IsWithinGovernedStructuredSink(concatenatedInvocation));

        // Reject marking hidden inside an unrelated wrapper call.
        var nestedMarker = ParseObjectCreation(
            "new CodeExploreAvailability(Reason: Wrap(ModelVisibleStructuredFact.Exact(\"fact\")))");
        var nestedInvocation = Assert.Single(
            nestedMarker.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            IsStructuredFactMarker);
        Assert.False(IsWithinGovernedStructuredSink(nestedInvocation));
    }

    private static ObjectCreationExpressionSyntax ParseObjectCreation(string source)
    {
        return Assert.IsType<ObjectCreationExpressionSyntax>(
            SyntaxFactory.ParseExpression(source));
    }

    private static void AddViolation(List<string> violations, string path, SyntaxNode node)
    {
        var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        violations.Add(Path.GetRelativePath(RepositoryRoot, path) + ":" + line);
    }

    private static void AddViolation(
        List<string> violations,
        string path,
        SyntaxNode node,
        IReadOnlyList<string> literalFragments)
    {
        // Record location, symbol, and escaped fragments for the failure message.
        var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var symbol = GetContainingSymbol(node);
        violations.Add(
            Path.GetRelativePath(RepositoryRoot, path)
                + ":"
                + line
                + (symbol is null ? string.Empty : " (" + symbol + ")")
                + " => "
                + string.Join(" | ", literalFragments.Select(fragment => fragment.ReplaceLineEndings("\\n"))));
    }

    private static void AddRendererViolationUnlessExcluded(
        List<string> violations,
        string path,
        SyntaxNode sink,
        ExpressionSyntax expression,
        HashSet<string> usedExclusions)
    {
        AddViolationUnlessExcluded(violations, path, sink, expression, usedExclusions);
    }

    private static void AddViolationUnlessExcluded(
        List<string> violations,
        string path,
        SyntaxNode sink,
        ExpressionSyntax expression,
        HashSet<string> usedExclusions)
    {
        // Ignore expressions with no meaningful literal fragments.
        var literalFragments = GetMeaningfulLiteralFragments(expression, sink)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Stop when the expression has no meaningful text.
        if (literalFragments.Length == 0)
        {
            return;
        }

        // Apply declared exclusions before reporting the sink.
        var symbol = GetContainingSymbol(sink);

        // Stop when every fragment has a declared exclusion.
        if (AreGovernedLiteralFragmentsExcluded(symbol, literalFragments, usedExclusions))
        {
            return;
        }

        // Retain unexcluded fragments for the final assertion.
        AddViolation(violations, path, sink, literalFragments);
    }

    private static void AddStructuredViolationUnlessExcluded(
        List<string> violations,
        string path,
        SyntaxNode sink,
        ExpressionSyntax expression,
        HashSet<string> usedExclusions)
    {
        // Include nested invocation arguments for structured text sinks.
        var literalFragments = GetMeaningfulLiteralFragments(
                expression,
                sink,
                traverseInvocationArguments: true)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Stop when the structured expression has no meaningful text.
        if (literalFragments.Length == 0)
        {
            return;
        }

        // Report structured literals unless every fragment is excluded.
        var symbol = GetContainingSymbol(sink);

        // Report any structured fragment without a declared exclusion.
        if (!AreGovernedLiteralFragmentsExcluded(symbol, literalFragments, usedExclusions))
        {
            AddViolation(violations, path, sink, literalFragments);
        }
    }

    private static bool AreGovernedLiteralFragmentsExcluded(
        string? symbol,
        IReadOnlyList<string> literalFragments,
        HashSet<string> usedExclusions)
    {
        // Require all fragments to match the containing symbol's exclusions.
        var areExcluded = symbol is not null
            && GovernedLiteralExclusions.TryGetValue(symbol, out var exclusions)
            && literalFragments.All(exclusions.Contains);

        // Track used exclusions so stale entries fail the catalog check.
        if (areExcluded && symbol is not null)
        {
            // Record each exclusion that matched the source.
            foreach (var fragment in literalFragments)
            {
                _ = usedExclusions.Add(CreateExclusionKey(symbol, fragment));
            }
        }

        return areExcluded;
    }

    private static string CreateExclusionKey(string symbol, string fragment)
    {
        return symbol + "\0" + fragment;
    }

    private static bool ContainsMeaningfulLiteral(ExpressionSyntax expression, SyntaxNode sink)
    {
        return GetMeaningfulLiteralFragments(expression, sink).Any();
    }

    private static IEnumerable<string> GetMeaningfulLiteralFragments(
        ExpressionSyntax expression,
        SyntaxNode sink,
        HashSet<string>? visitedLocals = null,
        bool traverseInvocationArguments = false)
    {
        // Follow supported text expressions without treating punctuation as prose.
        switch (expression)
        {
            // Inspect string literals for prose.
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):

                // Ignore literals that contain only punctuation or digits.
                if (literal.Token.ValueText.Any(char.IsLetter))
                {
                    yield return literal.Token.ValueText;
                }

                yield break;

            // Inspect static interpolation text without evaluating expressions.
            case InterpolatedStringExpressionSyntax interpolated:

                // Inspect each static interpolation fragment.
                foreach (var text in interpolated.Contents.OfType<InterpolatedStringTextSyntax>())
                {
                    // Keep only fragments that contain letters.
                    if (text.TextToken.ValueText.Any(char.IsLetter))
                    {
                        yield return text.TextToken.ValueText;
                    }
                }

                yield break;

            // Follow both sides of concatenation and fallback expressions.
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression)
                || binary.IsKind(SyntaxKind.CoalesceExpression):

                // Follow the left text operand.
                foreach (var fragment in GetMeaningfulLiteralFragments(
                    binary.Left,
                    sink,
                    visitedLocals,
                    traverseInvocationArguments))
                {
                    yield return fragment;
                }

                // Follow the right text operand.
                foreach (var fragment in GetMeaningfulLiteralFragments(
                    binary.Right,
                    sink,
                    visitedLocals,
                    traverseInvocationArguments))
                {
                    yield return fragment;
                }

                yield break;

            // Inspect either possible text result of a conditional.
            case ConditionalExpressionSyntax conditional:

                // Inspect text from the true branch.
                foreach (var fragment in GetMeaningfulLiteralFragments(
                    conditional.WhenTrue,
                    sink,
                    visitedLocals,
                    traverseInvocationArguments))
                {
                    yield return fragment;
                }

                // Inspect text from the false branch.
                foreach (var fragment in GetMeaningfulLiteralFragments(
                    conditional.WhenFalse,
                    sink,
                    visitedLocals,
                    traverseInvocationArguments))
                {
                    yield return fragment;
                }

                yield break;

            // Unwrap parentheses before checking text.
            case ParenthesizedExpressionSyntax parenthesized:

                // Inspect the enclosed expression.
                foreach (var fragment in GetMeaningfulLiteralFragments(
                    parenthesized.Expression,
                    sink,
                    visitedLocals,
                    traverseInvocationArguments))
                {
                    yield return fragment;
                }

                yield break;

            // Inspect text within collection elements.
            case CollectionExpressionSyntax collection:

                // Visit each expression element.
                foreach (var item in collection.Elements.OfType<ExpressionElementSyntax>())
                {
                    // Follow literal text in this element.
                    foreach (var fragment in GetMeaningfulLiteralFragments(
                        item.Expression,
                        sink,
                        visitedLocals,
                        traverseInvocationArguments))
                    {
                        yield return fragment;
                    }
                }

                yield break;

            // Follow content arguments with optional structured-argument traversal.
            case InvocationExpressionSyntax invocation:
                var invocationName = GetInvocationName(invocation);

                // Do not treat explicitly marked facts as direct literal text.
                if (traverseInvocationArguments && IsStructuredFactMarker(invocation))
                {
                    yield break;
                }

                // Resolve the content-bearing argument before considering wider traversal.
                var contentArgument = GetGovernedContentArgument(
                    invocationName,
                    invocation.ArgumentList.Arguments);
                contentArgument ??= invocationName == "PrefixLegacySection"
                    ? invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression
                    : null;

                // Follow the known model-content argument when present.
                if (contentArgument is not null)
                {
                    // Inspect literal text in the content argument.
                    foreach (var fragment in GetMeaningfulLiteralFragments(
                        contentArgument,
                        sink,
                        visitedLocals,
                        traverseInvocationArguments))
                    {
                        yield return fragment;
                    }
                }

                // Traverse all arguments only when structured-text rules require it.
                if (contentArgument is null && traverseInvocationArguments)
                {
                    // Visit each possible structured text argument.
                    foreach (var argument in invocation.ArgumentList.Arguments)
                    {
                        // Follow literal text within the argument.
                        foreach (var fragment in GetMeaningfulLiteralFragments(
                            argument.Expression,
                            sink,
                            visitedLocals,
                            traverseInvocationArguments))
                        {
                            yield return fragment;
                        }
                    }
                }

                yield break;

            // Resolve local names to their earlier text expressions.
            case IdentifierNameSyntax identifier:

                // Follow local initializers without revisiting the same identifier.
                visitedLocals ??= new HashSet<string>(StringComparer.Ordinal);

                // Stop if this local name was already inspected.
                if (!visitedLocals.Add(identifier.Identifier.ValueText))
                {
                    yield break;
                }

                // Find the earlier value for this local name.
                var initializer = FindLocalInitializer(identifier, sink);

                // Follow the value only when an initializer exists.
                if (initializer is not null)
                {
                    // Inspect literal text in the local initializer.
                    foreach (var fragment in GetMeaningfulLiteralFragments(
                        initializer,
                        sink,
                        visitedLocals,
                        traverseInvocationArguments))
                    {
                        yield return fragment;
                    }
                }

                yield break;
        }
    }

    private static ExpressionSyntax? FindLocalInitializer(IdentifierNameSyntax identifier, SyntaxNode sink)
    {
        // Limit local lookup to the containing method.
        var method = sink.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();

        // Stop when there is no containing method for local lookup.
        if (method is null)
        {
            return null;
        }

        // Select the nearest earlier initializer with the same local name.
        return method.DescendantNodes()
            .OfType<VariableDeclaratorSyntax>()
            .Where(variable => variable.SpanStart < identifier.SpanStart
                && variable.Identifier.ValueText == identifier.Identifier.ValueText)
            .OrderByDescending(variable => variable.SpanStart)
            .Select(variable => variable.Initializer?.Value)
            .FirstOrDefault(value => value is not null);
    }

    private static IEnumerable<ExpressionSyntax> EnumeratePromptRenderTokenValues(
        ExpressionSyntax expression,
        SyntaxNode sink,
        HashSet<string>? visitedLocals = null)
    {
        // Unwrap supported token containers without inspecting dictionary keys.
        switch (expression)
        {
            // Read token values from an explicit object initializer.
            case ObjectCreationExpressionSyntax { Initializer: { } objectInitializer }:

                // Follow each value in the initializer.
                foreach (var value in EnumeratePromptRenderTokenValues(objectInitializer, sink, visitedLocals))
                {
                    yield return value;
                }

                yield break;

            // Read token values from a target-typed initializer.
            case ImplicitObjectCreationExpressionSyntax { Initializer: { } implicitObjectInitializer }:

                // Follow each value in the initializer.
                foreach (var value in EnumeratePromptRenderTokenValues(implicitObjectInitializer, sink, visitedLocals))
                {
                    yield return value;
                }

                yield break;

            // Dictionary element initializers store values after their keys.
            case InitializerExpressionSyntax complexInitializer
                when complexInitializer.IsKind(SyntaxKind.ComplexElementInitializerExpression):

                // Skip the dictionary key and return only values.
                foreach (var value in complexInitializer.Expressions.Skip(1))
                {
                    yield return value;
                }

                yield break;

            // Follow assigned values and nested initializer elements.
            case InitializerExpressionSyntax generalInitializer:

                // Visit each nested initializer item.
                foreach (var item in generalInitializer.Expressions)
                {
                    // Return the assigned value without inspecting the key.
                    if (item is AssignmentExpressionSyntax assignment)
                    {
                        yield return assignment.Right;
                        continue;
                    }

                    // Follow nested initializer items.
                    foreach (var value in EnumeratePromptRenderTokenValues(item, sink, visitedLocals))
                    {
                        yield return value;
                    }
                }

                yield break;

            // Unwrap the token factory before following tuple values.
            case InvocationExpressionSyntax invocation when GetInvocationName(invocation) == "Tokens":

                // Visit each token-factory argument.
                foreach (var argument in invocation.ArgumentList.Arguments)
                {
                    // Unwrap token values inside the argument.
                    foreach (var value in EnumeratePromptRenderTokenValues(
                        argument.Expression,
                        sink,
                        visitedLocals))
                    {
                        yield return value;
                    }
                }

                yield break;

            // Return the value slot of a token tuple.
            case TupleExpressionSyntax tuple when tuple.Arguments.Count >= 2:
                yield return tuple.Arguments[1].Expression;
                yield break;

            // Read token values from collection expressions.
            case CollectionExpressionSyntax collection:

                // Visit each expression element.
                foreach (var item in collection.Elements.OfType<ExpressionElementSyntax>())
                {
                    // Follow token values in the element.
                    foreach (var value in EnumeratePromptRenderTokenValues(
                        item.Expression,
                        sink,
                        visitedLocals))
                    {
                        yield return value;
                    }
                }

                yield break;

            // Read token values from an explicit array initializer.
            case ArrayCreationExpressionSyntax { Initializer: { } arrayInitializer }:

                // Follow each array token value.
                foreach (var value in EnumeratePromptRenderTokenValues(arrayInitializer, sink, visitedLocals))
                {
                    yield return value;
                }

                yield break;

            // Read token values from an implicit array initializer.
            case ImplicitArrayCreationExpressionSyntax { Initializer: { } implicitArrayInitializer }:

                // Follow each array token value.
                foreach (var value in EnumeratePromptRenderTokenValues(implicitArrayInitializer, sink, visitedLocals))
                {
                    yield return value;
                }

                yield break;

            // Unwrap parentheses around token containers.
            case ParenthesizedExpressionSyntax parenthesized:

                // Inspect the enclosed token expression.
                foreach (var value in EnumeratePromptRenderTokenValues(
                    parenthesized.Expression,
                    sink,
                    visitedLocals))
                {
                    yield return value;
                }

                yield break;

            // Follow each local initializer once to prevent recursive cycles.
            case IdentifierNameSyntax identifier:
                visitedLocals ??= new HashSet<string>(StringComparer.Ordinal);

                // Stop if this token local was already inspected.
                if (!visitedLocals.Add(identifier.Identifier.ValueText))
                {
                    yield break;
                }

                // Find the earlier value for this token local.
                var initializer = FindLocalInitializer(identifier, sink);

                // Follow token values only when the local has an initializer.
                if (initializer is not null)
                {
                    // Inspect values in the local token container.
                    foreach (var value in EnumeratePromptRenderTokenValues(initializer, sink, visitedLocals))
                    {
                        yield return value;
                    }
                }

                yield break;
        }
    }

    private static ExpressionSyntax? GetGovernedContentArgument(
        string invocationName,
        SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        // Resolve positional content contracts for known message factories.
        var ordinal = invocationName switch
        {
            "CreateDeveloperCorrectionMessage" or "CreateMessage" or "CreateTextMessage"
                or "CreateToolResultMessage" => 2,
            "CreateToolBatchDiagnostic" => 3,
            "CreateJsonContentPart" or "CreateTextContentPart" => 0,
            _ => -1,
        };

        // Ignore factories without a governed content position.
        if (ordinal < 0)
        {
            return null;
        }

        // Prefer an explicit content argument over its positional slot.
        var named = arguments.FirstOrDefault(argument =>
            argument.NameColon?.Name.Identifier.ValueText == "content");
        return named?.Expression ?? (arguments.Count > ordinal ? arguments[ordinal].Expression : null);
    }

    private static IEnumerable<ExpressionSyntax> EnumerateGovernedStructuredArguments(
        string typeName,
        SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        // Resolve named structured-text arguments from the property catalog.
        if (GovernedStructuredTextProperties.TryGetValue(typeName, out var properties))
        {
            // Visit each named constructor argument.
            foreach (var argument in arguments.Where(argument => argument.NameColon is not null))
            {
                // Return only governed structured text fields.
                if (properties.Contains(argument.NameColon!.Name.Identifier.ValueText))
                {
                    yield return argument.Expression;
                }
            }
        }

        // Inspect positional slots only when the type has an ordinal contract.
        if (!GovernedStructuredTextOrdinals.TryGetValue(typeName, out var ordinals))
        {
            yield break;
        }

        // Named arguments were handled above and must not be counted again.
        foreach (var ordinal in ordinals.Where(index => arguments.Count > index))
        {
            var argument = arguments[ordinal];

            // Return positional arguments that were not handled as named fields.
            if (argument.NameColon is null)
            {
                yield return argument.Expression;
            }
        }
    }

    private static string? GetImplicitObjectCreationTypeName(ImplicitObjectCreationExpressionSyntax creation)
    {
        // Use the explicit variable type for declaration-based target typing.
        if (creation.Parent is EqualsValueClauseSyntax
            {
                Parent: VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax declaration,
                },
            })
        {
            return declaration.Type.ToString();
        }

        // Otherwise infer the type from the containing method return.
        var methodReturnType = creation.Ancestors().OfType<MethodDeclarationSyntax>()
            .FirstOrDefault()?.ReturnType;

        // Resolve a direct return type or its single generic argument.
        return methodReturnType switch
        {
            GenericNameSyntax generic when generic.TypeArgumentList.Arguments.Count == 1 =>
                generic.TypeArgumentList.Arguments[0].ToString(),
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            _ => null,
        };
    }

    private static bool IsStructuredFactMarker(InvocationExpressionSyntax invocation)
    {
        return GetInvocationName(invocation) == "Exact"
            && invocation.Expression.ToString().StartsWith(
                "ModelVisibleStructuredFact.Exact",
                StringComparison.Ordinal);
    }

    private static bool IsWithinGovernedStructuredSink(InvocationExpressionSyntax marker)
    {
        // Accept only a complete fact value at a recognized structured sink.
        foreach (var ancestor in marker.Ancestors())
        {
            // Accept complete facts in omission-collection calls.
            if (ancestor is InvocationExpressionSyntax invocation
                && GetInvocationName(invocation) is "Add" or "AddRange"
                && invocation.Expression is MemberAccessExpressionSyntax collectionAccess
                && collectionAccess.Expression is IdentifierNameSyntax collectionIdentifier
                && collectionIdentifier.Identifier.ValueText.Contains(
                    "omission",
                    StringComparison.OrdinalIgnoreCase)
                && invocation.ArgumentList.Arguments.Any(argument =>
                    IsCompleteStructuredFactValue(argument.Expression, marker)))
            {
                return true;
            }

            // Check explicit and target-typed constructor argument contracts.
            if (ancestor is ObjectCreationExpressionSyntax creation
                && creation.ArgumentList is { } argumentList
                && EnumerateGovernedStructuredArguments(
                        creation.Type.ToString(),
                        argumentList.Arguments)
                    .Any(expression => IsCompleteStructuredFactValue(expression, marker)))
            {
                return true;
            }

            // Accept complete facts in target-typed constructor fields.
            if (ancestor is ImplicitObjectCreationExpressionSyntax implicitCreation
                && GetImplicitObjectCreationTypeName(implicitCreation) is { } implicitType
                && EnumerateGovernedStructuredArguments(
                        implicitType,
                        implicitCreation.ArgumentList.Arguments)
                    .Any(expression => IsCompleteStructuredFactValue(expression, marker)))
            {
                return true;
            }

            // Resolve governed properties without accepting partial marking.
            if (ancestor is AssignmentExpressionSyntax assignment)
            {
                // Resolve the property name from the assignment target.
                var propertyName = assignment.Left switch
                {
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    _ => null,
                };

                // Require a complete fact in a recognized property.
                if (propertyName == "CurrentTurnHostContext"
                    || (propertyName is not null
                        && assignment.Ancestors().OfType<ObjectCreationExpressionSyntax>()
                            .FirstOrDefault() is { } assignedCreation
                        && GovernedStructuredTextProperties.TryGetValue(
                            assignedCreation.Type.ToString(),
                            out var properties)
                        && properties.Contains(propertyName)))
                {
                    return IsCompleteStructuredFactValue(assignment.Right, marker);
                }
            }

            // Do not let a marker escape its containing method.
            if (ancestor is MethodDeclarationSyntax)
            {
                break;
            }
        }

        return false;
    }

    private static bool IsCompleteStructuredFactValue(
        ExpressionSyntax expression,
        InvocationExpressionSyntax marker)
    {
        // Accept the exact marker before unwrapping supported containers.
        if (ReferenceEquals(expression, marker))
        {
            return true;
        }

        // Follow complete branch and collection values, not arbitrary nested calls.
        return expression switch
        {
            ParenthesizedExpressionSyntax parenthesized =>
                IsCompleteStructuredFactValue(parenthesized.Expression, marker),
            CastExpressionSyntax cast => IsCompleteStructuredFactValue(cast.Expression, marker),
            ConditionalExpressionSyntax conditional =>
                IsCompleteStructuredFactValue(conditional.WhenTrue, marker)
                    || IsCompleteStructuredFactValue(conditional.WhenFalse, marker),
            CollectionExpressionSyntax collection => collection.Elements
                .OfType<ExpressionElementSyntax>()
                .Any(element => IsCompleteStructuredFactValue(element.Expression, marker)),
            ArrayCreationExpressionSyntax { Initializer: { } initializer } =>
                initializer.Expressions.Any(item => IsCompleteStructuredFactValue(item, marker)),
            ImplicitArrayCreationExpressionSyntax { Initializer: { } initializer } =>
                initializer.Expressions.Any(item => IsCompleteStructuredFactValue(item, marker)),
            _ => false,
        };
    }

    private static bool ContainsObviousModelDirectedAction(ExpressionSyntax expression)
    {
        // Normalize meaningful fragments before checking directive wording.
        var fragments = GetMeaningfulLiteralFragments(expression, expression)
            .Select(fragment => fragment.Trim())
            .ToArray();

        // Reject obvious model actions even inside a fact marker.
        return fragments.Any(fragment =>
            fragment.StartsWith("Retry ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Use ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Provide ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Return ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Continue ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Increase ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Inspect ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Resolve ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Execute ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Publish ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Declare ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Replace ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Do not ", StringComparison.OrdinalIgnoreCase)
            || fragment.StartsWith("Rely ", StringComparison.OrdinalIgnoreCase)
            || fragment.Contains(" must ", StringComparison.OrdinalIgnoreCase)
            || fragment.Contains("cannot alter", StringComparison.OrdinalIgnoreCase));
    }

    private static ExpressionSyntax? GetPromptFileArgument(
        InvocationExpressionSyntax invocation,
        string invocationName,
        SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        // Recognize direct prompt-loader calls first.
        if (invocationName is "Get" or "Render"
            && invocation.Expression is MemberAccessExpressionSyntax loaderAccess
            && loaderAccess.Expression.ToString().Contains("prompt", StringComparison.OrdinalIgnoreCase))
        {
            return arguments.FirstOrDefault()?.Expression;
        }

        // Resolve filename slots for the remaining known helpers.
        var ordinal = invocationName switch
        {
            "GetPromptValue" or "RenderPrompt" => 0,
            "AppendPromptBlock" or "RenderWithPlatformLineEndings" => 1,
            "CreateDefinition" when arguments.Count > 2 => 2,
            _ => -1,
        };
        return ordinal >= 0 && arguments.Count > ordinal
            ? arguments[ordinal].Expression
            : null;
    }

    private static ExpressionSyntax? GetPromptTokensArgument(
        string invocationName,
        SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        // Resolve the token position for each rendering helper.
        var ordinal = invocationName switch
        {
            "Render" or "RenderPrompt" => 1,
            "AppendPromptBlock" or "RenderWithPlatformLineEndings" => 2,
            _ => -1,
        };
        return ordinal >= 0 && arguments.Count > ordinal
            ? arguments[ordinal].Expression
            : null;
    }

    private static string GetInvocationName(InvocationExpressionSyntax invocation)
    {
        // Resolve direct names and member-access method names.
        return invocation.Expression switch
        {
            IdentifierNameSyntax direct => direct.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            _ => string.Empty,
        };
    }

    private static bool IsGovernedRenderer(SyntaxNode node)
    {
        var type = node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        return type is not null && GovernedRendererTypes.Contains(type.Identifier.ValueText);
    }

    private static bool IsGovernedModelTextBuilder(SyntaxNode node)
    {
        return GetContainingSymbol(node) is { } symbol
            && GovernedModelTextBuilderMethods.Contains(symbol);
    }

    private static bool IsToolResultFallbackChain(BinaryExpressionSyntax expression)
    {
        // Identify the complete model-result fallback chain by its member names.
        var memberNames = expression.DescendantNodesAndSelf()
            .OfType<MemberAccessExpressionSyntax>()
            .Select(access => access.Name.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        return memberNames.Contains("ModelResultContent")
            && memberNames.Contains("ResultJson")
            && memberNames.Contains("Error");
    }

    private static string? GetContainingSymbol(SyntaxNode node)
    {
        var type = node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        var method = node.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        return type is null || method is null
            ? null
            : type.Identifier.ValueText + "." + method.Identifier.ValueText;
    }

    [GeneratedRegex(@"\{\{([A-Za-z][A-Za-z0-9]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PromptTokenRegex();

    [GeneratedRegex(
        @"^\| `([^`]+\.md)` \| `([^`]+)` \| `([^`]+)` \| [^|]* \| ([^|]+) \|$",
        RegexOptions.CultureInvariant)]
    private static partial Regex PromptDocumentationRowRegex();

    [GeneratedRegex(@"`([^`]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentationTokenRegex();

    [GeneratedRegex(
        @"^\| `([^`]+\.md)` \| `[^`]+` \| `[^`]+` \| ([^|]+) \| [^|]+ \|$",
        RegexOptions.CultureInvariant)]
    private static partial Regex PromptOperationsPurposeRowRegex();

    [GeneratedRegex(
        @"^\|\s*`([^`]+\.md)`\s*\|[^|]*\|([^|]*)\|\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex PromptReferenceRowRegex();

    [GeneratedRegex(
        "^\\| <a id=\"placeholder-([a-z0-9]+)\"></a>`([^`]+)` \\| [^|]+ \\|$",
        RegexOptions.CultureInvariant)]
    private static partial Regex PromptReferenceGlossaryRowRegex();

    [GeneratedRegex(@"^\| ([^|]+) \| (\d+) \| [^|]+ \|$", RegexOptions.CultureInvariant)]
    private static partial Regex PromptReferenceSummaryRowRegex();

    [GeneratedRegex(@"^\| \*\*Total\*\* \| \*\*(\d+)\*\* \| [^|]+ \|$", RegexOptions.CultureInvariant)]
    private static partial Regex PromptReferenceTotalRowRegex();
}
