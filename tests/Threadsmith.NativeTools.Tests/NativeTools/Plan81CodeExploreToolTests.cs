namespace Threadsmith.NativeTools.Tests.NativeTools;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Threadsmith.Tools;
using Xunit;

/// <summary>Verifies Plan-81 exact code exploration source, bounds, policy, and tool-adapter contracts.</summary>
public sealed class Plan81CodeExploreToolTests
{
    /// <summary>The adapter bounds oversized code-explore metadata to the selected model budget.</summary>
    [Fact]
    public async Task CodeExploreTool_MetadataExceedsModelBudget_IsTrimmedConsistently()
    {
        // Arrange: isolate the oversized service result in a temporary repository.
        var repositoryPath = Path.Combine(Path.GetTempPath(), $"threadsmith-plan83-adapter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryPath);
        try
        {
            var identity = new SemanticSymbolIdentity("M:Example.Large.Item", "Example.Large.Item", "Method");
            var location = new CodeExploreLocation(
                "Example",
                "net10.0",
                "src/Example.cs",
                new SourceRange(1, 1, 1, 10),
                false,
                false);
            var fileSections = Enumerable.Range(0, 8)
                .Select(index => new CodeExploreFileSection(
                    $"src/Example{index}.cs",
                    "Example",
                    "net10.0",
                    [identity],
                    new CodeExploreSourceRange(
                        new SourceRange(1, 1, 1, 10),
                        [$"1: {new string('x', 400)}"],
                        new string('a', 64),
                        new string('b', 64),
                        CodeExploreSourceCompleteness.Complete,
                        [],
                        null),
                    false,
                    false,
                    "large test section"))
                .ToArray();

            // Supply candidate metadata that competes with source for the output budget.
            var summaries = Enumerable.Range(0, 80)
                .Select(index => new CodeExploreCandidateSummary(
                    identity,
                    location,
                    location.FilePath,
                    CodeExploreCandidateTier.MultiTermStructural,
                    CodeExploreSelectionReason.MultiTerm,
                    index + 1,
                    index < 8,
                    new string('r', 200),
                    $"group-{index}"))
                .ToArray();

            // Include source references and allocation records that trimming must repair.
            var result = new CodeExploreResult(
                1,
                SemanticConfidenceLevel.FullSemantic,
                [new CodeExploreAnchorResolution("Example", CodeExploreAnchorKind.SymbolName, CodeExploreResolutionOutcome.Resolved, identity, location, [], "resolved")],
                fileSections,
                new CodeExploreCoverage(true, true, true, true, []),
                [],
                [],
                Flow: new CodeExploreFlow(
                    [],
                    [new CodeExploreFlowNode(identity, CodeExploreFlowNodeRole.NamedAnchor, 0, 7, true, false, [location])],
                    [],
                    [new CodeExploreDispatchBranch(identity, null, [new CodeExploreDispatchTarget(identity, location, 7)], 1, 1, [])],
                    [],
                    new SemanticTraversalSummary(1, 0, true, false, false, false, false, [])),
                QueryInterpretation: new CodeExploreQueryInterpretation([], [], [], [], ["large"], [], []),
                Discovery: new CodeExploreDiscoverySummary(80, 80, 8, true, false, [], "test"),
                CandidateSummaries: summaries,
                Allocation: new CodeExploreAllocationSummary(
                    50_000,
                    0,
                    fileSections.Sum(section => section.Source.NumberedLines.Sum(line => line.Length)),
                    "test",
                    fileSections.Select(section => new CodeExploreAllocationFileSummary(
                        section.FilePath,
                        16_384,
                        section.Source.NumberedLines.Sum(line => line.Length),
                        section.Source.Completeness,
                        true,
                        null)).ToArray()));

            // Apply a small model budget to the oversized service result at the tool boundary.
            var context = new ToolExecutionContext(
                ToolInvocationId.New(),
                SessionId.New(),
                RunId.New(),
                new ToolInvocationContext
                {
                    RepositoryPath = repositoryPath,
                    WorkspaceId = WorkspaceId.New(),
                    TrustLevel = RepositoryTrustLevel.TrustedBuild,
                    ApprovedRoots = ["."],
                    RequestedBy = "plan-83-tests",
                    ModelEffectiveInputBudgetTokens = 600,
                });

            // Act: apply the model budget through the public tool boundary.
            var execution = await new CodeExploreTool(
                new StubCodeExploreService(result),
                TestPromptLoader.Instance).ExecuteAsync(
                new CodeExploreRequest { Query = "large" },
                context,
                TestContext.Current.CancellationToken);

            // Assert: the serialized result fits and reports omitted evidence.
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(execution.Value);
            Assert.InRange(jsonBytes.Length, 0, 600 * 3);
            Assert.Contains(execution.Value.Omissions, omission => omission.Contains("effective output budget", StringComparison.Ordinal));

            // Check that trimming also repairs source references and allocation metadata.
            var retainedSectionCount = execution.Value.FileSections.Count;
            Assert.All(execution.Value.Flow?.Nodes ?? [], node =>
                Assert.True(node.SourceSectionIndex is null || node.SourceSectionIndex < retainedSectionCount));
            Assert.All(execution.Value.Flow?.DispatchBranches ?? [], branch =>
                Assert.All(branch.Implementations, target =>
                    Assert.True(target.SourceSectionIndex is null || target.SourceSectionIndex < retainedSectionCount)));
            Assert.All(execution.Value.Allocation?.Files ?? [], file =>
                Assert.Contains(execution.Value.FileSections, section => section.FilePath == file.FilePath));
        }
        finally
        {
            Directory.Delete(repositoryPath, recursive: true);
        }
    }

    /// <summary>An opened but not-yet-loaded workspace returns actionable availability instead of throwing.</summary>
    [Fact]
    public async Task CodeExplore_UnloadedWorkspace_ReturnsAvailabilityInsteadOfThrowing()
    {
        // Arrange: create a registry without loading its workspace.
        var repositoryPath = Path.Combine(Path.GetTempPath(), $"threadsmith-plan81-unavailable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryPath);
        await using var events = new DomainEventStream();
        await using var registry = new SemanticEngineRegistry(events, NullLoggerFactory.Instance, TestPromptLoader.Instance, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        try
        {
            var workspaceId = WorkspaceId.New();
            var service = new AdvancedSemanticQueryService(registry, TestPromptLoader.Instance, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var reader = new TestCodeExploreSourceReader(new ToolInvocationContext
            {
                RepositoryPath = repositoryPath,
                WorkspaceId = workspaceId,
                TrustLevel = RepositoryTrustLevel.TrustedBuild,
                ApprovedRoots = ["."],
                RequestedBy = "plan-81-tests",
            });

            // Act: request source before semantic data is available.
            var result = await service.QueryCodeExploreAsync(
                workspaceId,
                new CodeExploreRequest { Query = "Example.Worker", Limits = CreateWideLimits() },
                reader,
                cancellationToken: TestContext.Current.CancellationToken);

            // Assert: return availability guidance without probing source paths.
            Assert.Equal(CodeExploreAvailabilityStatus.SemanticWorkspaceUnavailable, result.Availability?.Status);
            Assert.Equal(SemanticConfidenceLevel.None, result.Confidence);
            Assert.Empty(result.FileSections);
            Assert.Contains(
                result.Availability?.RecommendedActions ?? [],
                action => action.Kind == CodeExploreNextActionKind.WaitForWorkspace);
            Assert.Equal(0, reader.IsPathAllowedCallCount);
        }
        finally
        {
            Directory.Delete(repositoryPath, recursive: true);
        }
    }

    /// <summary>The tool adapter fails closed for null-location symbol metadata returned across the service boundary.</summary>
    [Fact]
    public async Task CodeExploreTool_NullLocationSymbolMetadata_IsOmittedByPolicyAdapter()
    {
        // Arrange: supply symbol metadata without an authorized source location.
        var repositoryPath = Path.Combine(Path.GetTempPath(), $"threadsmith-plan81-adapter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryPath);
        try
        {
            var identity = new SemanticSymbolIdentity("M:Secret.SecretType.Hidden", "Secret.SecretType.Hidden", "Method");
            var service = new StubCodeExploreService(new CodeExploreResult(
                1,
                SemanticConfidenceLevel.FullSemantic,
                [
                    new CodeExploreAnchorResolution(
                        "SecretType",
                        CodeExploreAnchorKind.SymbolName,
                        CodeExploreResolutionOutcome.Resolved,
                        identity,
                        null,
                        [new CodeExploreAlternative(identity, null)],
                        "stubbed null-location metadata"),
                ],
                [],
                new CodeExploreCoverage(true, true, true, true, []),
                [],
                []));
            var context = new ToolExecutionContext(
                ToolInvocationId.New(),
                SessionId.New(),
                RunId.New(),
                new ToolInvocationContext
                {
                    RepositoryPath = repositoryPath,
                    WorkspaceId = WorkspaceId.New(),
                    TrustLevel = RepositoryTrustLevel.TrustedBuild,
                    ApprovedRoots = ["."],
                    RequestedBy = "plan-81-tests",
                });

            // Act: apply the adapter policy to the service result.
            var execution = await new CodeExploreTool(service, TestPromptLoader.Instance).ExecuteAsync(
                new CodeExploreRequest
                {
                    Query = "SecretType",
                    ExactSymbolAnchors = ["SecretType"],
                },
                context,
                TestContext.Current.CancellationToken);

            // Assert: omit the symbol and its unlocated alternatives.
            var resolution = Assert.Single(execution.Value.ResolvedAnchors);
            Assert.Equal(CodeExploreResolutionOutcome.Omitted, resolution.Outcome);
            Assert.Null(resolution.SelectedSymbol);
            Assert.Empty(resolution.Alternatives);
            Assert.True(execution.IsTruncated);
        }
        finally
        {
            Directory.Delete(repositoryPath, recursive: true);
        }
    }

    private static CodeExploreLimits CreateWideLimits()
    {
        return CreateLimits();
    }

    private static CodeExploreLimits CreateLimits(
        int maximumAlternatives = 20,
        int maximumFiles = 8,
        int maximumSourceCharacters = 50_000,
        int maximumPerFileSourceCharacters = 16_384)
    {
        // Keep source limits explicit for the exploration fixture.
        return new CodeExploreLimits
        {
            MaximumAlternatives = maximumAlternatives,
            MaximumFiles = maximumFiles,
            MaximumSourceCharacters = maximumSourceCharacters,
            MaximumPerFileSourceCharacters = maximumPerFileSourceCharacters,
            TimeoutMilliseconds = 10_000,
        };
    }

    private static int GetNumberedLineNumber(string numberedLine)
    {
        var delimiter = numberedLine.IndexOf(':', StringComparison.Ordinal);
        return int.Parse(numberedLine[..delimiter], CultureInfo.InvariantCulture);
    }

    private static void AssertSha256(string? value)
    {
        Assert.NotNull(value);
        Assert.Equal(64, value.Length);
        Assert.All(value, character => Assert.True(Uri.IsHexDigit(character)));
    }

    private static ModelVisibleSourceFrontier CreateVisibleFrontier(
        CodeExploreFixture fixture,
        CodeExploreResult result)
    {
        // Record only complete source sections with a verified file digest.
        var entries = result.FileSections
            .Where(section => section.Source.Completeness == CodeExploreSourceCompleteness.Complete
                && section.Source.FileSha256 is not null)
            .Select(section => new ModelVisibleSourceEntry(
                "tool-result",
                "visible-tool-call",
                fixture.RepositoryPath,
                fixture.WorkspaceId,
                result.WorkspaceGeneration,
                section.FilePath,
                section.Source.Range,
                section.Source.FileSha256 ?? string.Empty,
                section.Source.RangeSha256,
                CountNumberedLineCharacters(section.Source.NumberedLines)))
            .ToArray();

        // Publish the visible-source entries with their character totals.
        return new ModelVisibleSourceFrontier(
            fixture.RepositoryPath,
            fixture.WorkspaceId,
            0,
            entries,
            entries.Length,
            entries.Length,
            entries.Sum(entry => entry.EmittedCharacters));
    }

    private static int CountNumberedLineCharacters(IReadOnlyList<string> numberedLines)
    {
        // Include separators between numbered lines in the character total.
        var total = 0;

        // Count the characters in each numbered line.
        for (var index = 0; index < numberedLines.Count; index++)
        {
            total += numberedLines[index].Length;

            // Count separators only after the first line.
            if (index > 0)
            {
                total += Environment.NewLine.Length;
            }
        }

        return total;
    }

    private static string ComputeSha256(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed class StubCodeExploreService : ICodeExploreService
    {
        private readonly CodeExploreResult _result;

        internal StubCodeExploreService(CodeExploreResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            _result = result;
        }

        public Task<CodeExploreResult> QueryCodeExploreAsync(
            WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_result);
        }
    }

    private sealed class TestCodeExploreSourceReader : ICodeExploreSourceReader
    {
        private readonly ToolInvocationContext _context;

        internal TestCodeExploreSourceReader(ToolInvocationContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            _context = context;
        }

        public int IsPathAllowedCallCount { get; private set; }

        public bool IsPathAllowed(string path)
        {
            // Count each policy probe and reject paths that cannot be normalized.
            IsPathAllowedCallCount++;
            try
            {
                _ = NormalizeAndValidate(path);
                return true;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException
                or IOException
                or ArgumentException
                or NotSupportedException
                or PathTooLongException
                or System.Security.SecurityException)
            {
                return false;
            }
        }

        public bool IsCaptureCurrent(CodeExploreSourceText capture)
        {
            // Recheck the fixture policy and metadata without reading file bytes.
            try
            {
                var info = new FileInfo(NormalizeAndValidate(capture.Path));
                return info.Exists && capture.FileStamp == (info.Length, info.LastWriteTimeUtc);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException
                or IOException
                or ArgumentException
                or NotSupportedException
                or System.Security.SecurityException)
            {
                return false;
            }
        }

        public async Task<CodeExploreSourceText> ReadTextAsync(
            string path,
            int maximumBytes,
            CancellationToken cancellationToken = default)
        {
            // Capture admitted file bytes and the metadata used for freshness checks.
            var normalized = NormalizeAndValidate(path);
            var info = new FileInfo(normalized);
            var stamp = (info.Length, info.LastWriteTimeUtc);
            var bytes = await File.ReadAllBytesAsync(normalized, cancellationToken);

            // Reject source content above the read limit.
            if (bytes.Length > maximumBytes)
            {
                throw new InvalidOperationException($"The source file exceeds the {maximumBytes}-byte code exploration read limit.");
            }

            // Decode strictly and retain the byte digest with the file stamp.
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return new CodeExploreSourceText(normalized, text, ComputeSha256(bytes)) { FileStamp = stamp };
        }

        private string NormalizeAndValidate(string path)
        {
            // Resolve the path and enforce the repository boundary.
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var repositoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_context.RepositoryPath));
            var normalized = Path.GetFullPath(Path.IsPathRooted(path)
                ? path
                : Path.Combine(repositoryPath, path));

            // Reject paths outside the repository boundary.
            if (!normalized.Equals(repositoryPath, PathComparison)
                && !normalized.StartsWith(repositoryPath + Path.DirectorySeparatorChar, PathComparison))
            {
                throw new UnauthorizedAccessException("Path is outside the repository.");
            }

            // Apply the invocation-specific path exclusions.
            var relativePath = Path.GetRelativePath(repositoryPath, normalized).Replace('\\', '/');

            // Reject paths excluded by the invocation policy.
            if (_context.ProhibitedPaths.Any(pattern => MatchesProhibitedPath(pattern, relativePath)))
            {
                throw new UnauthorizedAccessException("Path is prohibited by the test policy.");
            }

            return normalized;
        }

        private static bool MatchesProhibitedPath(string pattern, string relativePath)
        {
            // Match a subtree pattern before testing an exact path.
            var normalizedPattern = pattern.Replace('\\', '/');

            // Match subtree exclusions before exact paths.
            if (normalizedPattern.EndsWith("/**", StringComparison.Ordinal))
            {
                var prefix = normalizedPattern[..^3];
                return relativePath.Equals(prefix, PathComparison)
                    || relativePath.StartsWith(prefix + "/", PathComparison);
            }

            return relativePath.Equals(normalizedPattern, PathComparison);
        }

        private static string ComputeSha256(byte[] bytes)
        {
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static StringComparison PathComparison => OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    private sealed class CodeExploreFixture : IAsyncDisposable
    {
        private readonly DomainEventStream _events;
        private readonly string _repositoryPath;

        private CodeExploreFixture(
            string repositoryPath,
            DomainEventStream events,
            SemanticEngineRegistry registry,
            WorkspaceId workspaceId)
        {
            // Keep the workspace service and its disposable resources together.
            _repositoryPath = repositoryPath;
            _events = events;
            Registry = registry;
            WorkspaceId = workspaceId;
            Service = new AdvancedSemanticQueryService(registry, TestPromptLoader.Instance, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        }

        public AdvancedSemanticQueryService Service { get; }

        public SemanticEngineRegistry Registry { get; }

        public WorkspaceId WorkspaceId { get; }

        public string RepositoryPath => _repositoryPath;

        public static async Task<CodeExploreFixture> CreateAsync()
        {
            // Create the solution and library project in an isolated repository.
            var repositoryPath = Path.Combine(Path.GetTempPath(), $"threadsmith-plan81-{Guid.NewGuid():N}");
            Directory.CreateDirectory(repositoryPath);
            Write(repositoryPath, "Repo.slnx", """
                <Solution>
                  <Project Path="src/Library/Library.csproj" />
                  <Project Path="src/LinkedOne/LinkedOne.csproj" />
                  <Project Path="src/LinkedTwo/LinkedTwo.csproj" />
                  <Project Path="src/LinkedThree/LinkedThree.csproj" />
                </Solution>
                """);
            Write(repositoryPath, "src/Library/Library.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Include="../../secret/Secret.cs" Link="Secret.cs" /></ItemGroup>
                </Project>
                """);

            // Supply operation, overload, and local-function source without altering its text.
            Write(repositoryPath, "src/Library/Code.cs", """
                namespace Example;

                public sealed class Worker
                {
                    public string Run()
                    {
                        return "ok";
                    }
                }

                public sealed class TemporalTransparencyFlow
                {
                    public string BuildDefaultTemporalTransparency()
                    {
                        return ApplyDefaultTemporalFilter(CreateResponseTransparency());

                        static string HiddenLocalTemporalHelper()
                        {
                            return "local";
                        }
                    }

                    private static string ApplyDefaultTemporalFilter(string responseTransparency)
                    {
                        return $"temporal:{responseTransparency}";
                    }

                    private static string CreateResponseTransparency()
                    {
                        return "transparent";
                    }
                }

                public sealed class Overloads
                {
                    public string Handle(int value, string name)
                    {
                        return $"{value}:{name}";
                    }

                    public string Handle(ref int value, out string name)
                    {
                        value++;
                        name = value.ToString();
                        return name;
                    }

                    public string Inspect(in int value, ref readonly string name)
                    {
                        return $"{value}:{name}";
                    }
                }
                """);

            // Add source cases for fragmented ranges, prohibited paths, and duplicate names.
            Write(repositoryPath, "src/Library/Deeply/Nested/Verbose/Context/DeduplicationFragmentationCandidateWithExtraLongRepositoryRelativePath.cs", """
                namespace Example.Deeply.Nested.Verbose.Context;

                public sealed class DeduplicationFragmentationCandidateWithExtraLongRepositoryRelativePath
                {
                    public string FragmentationCandidate()
                    {
                        // fragmentation-one alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu
                        // fragmentation-two alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu
                        // fragmentation-three alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu
                        return "fragment";
                    }
                }
                """);
            Write(repositoryPath, "secret/Secret.cs", """
                namespace Secret;

                public sealed class SecretType
                {
                    public string Hidden() => "hidden";
                }
                """);
            Write(repositoryPath, "src/Library/One.cs", """
                namespace One { public class Duplicate { public void Run() { } } }
                """);
            Write(repositoryPath, "src/Library/Two.cs", """
                namespace Two { public class Duplicate { public void Run() { } } }
                """);

            // Share one source file across three consumer projects.
            Write(repositoryPath, "shared/Linked.cs", """
                namespace Linked;

                public sealed class LinkedThing
                {
                    public string Value => "linked";
                }
                """);
            WriteLinkedProject(repositoryPath, "LinkedOne");
            WriteLinkedProject(repositoryPath, "LinkedTwo");
            WriteLinkedProject(repositoryPath, "LinkedThree");

            // Load the completed fixture, including all three consumers of the shared source.
            var events = new DomainEventStream();
            var registry = new SemanticEngineRegistry(events, NullLoggerFactory.Instance, TestPromptLoader.Instance, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
            var workspaceId = WorkspaceId.New();
            var load = await registry.LoadAsync(
                new SemanticLoadRequest(
                    SessionId.New(),
                    workspaceId,
                    repositoryPath,
                    Path.Combine(repositoryPath, "Repo.slnx"),
                    RepositoryTrustLevel.TrustedBuild),
                TestContext.Current.CancellationToken);
            Assert.True(load.Confidence >= SemanticConfidenceLevel.PartialCompilation, string.Join(Environment.NewLine, load.Diagnostics));
            return new(repositoryPath, events, registry, workspaceId);
        }

        public string ResolvePath(string relativePath)
        {
            return Path.Combine(_repositoryPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        public TestCodeExploreSourceReader CreateSourceReader(params string[] prohibitedPaths)
        {
            // Bind source reads to this fixture and its requested exclusions.
            return new TestCodeExploreSourceReader(new ToolInvocationContext
            {
                RepositoryPath = _repositoryPath,
                WorkspaceId = WorkspaceId,
                TrustLevel = RepositoryTrustLevel.TrustedBuild,
                ApprovedRoots = ["."],
                ProhibitedPaths = prohibitedPaths,
                RequestedBy = "plan-81-tests",
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            await _events.DisposeAsync();
            Directory.Delete(_repositoryPath, recursive: true);
        }

        private static void WriteLinkedProject(string root, string projectName)
        {
            // Link each consumer project to the shared source file.
            Write(root, $"src/{projectName}/{projectName}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Include="../../shared/Linked.cs" Link="Linked.cs" /></ItemGroup>
                </Project>
                """);
        }

        private static void Write(string root, string relativePath, string content)
        {
            var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? root);
            File.WriteAllText(fullPath, content);
        }
    }
}
