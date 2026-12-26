namespace Threadsmith.NativeTools.Tests.NativeTools;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.DotNet;
using Threadsmith.Execution;
using Threadsmith.Tools;
using Xunit;

/// <summary>Verifies Plan-85 associated non-C# artifact discovery, projection, and tool-policy boundaries.</summary>
public sealed class Plan85CodeExploreAssociatedArtifactTests
{
    /// <summary>The tool adapter's artifact reader uses host-owned Git inventory, deterministic caps, policy probes, and strict textual decoding.</summary>
    [Fact]
    public async Task CodeExploreTool_ArtifactPolicyReader_UsesGitInventoryAndRejectsUnsafeText()
    {
        // Arrange: include supported text, unsafe text, excluded paths, and duplicate names.
        using var repository = new TemporaryRepository();
        repository.Write("Prompts/Valid.prompt", "safe prompt");
        repository.WriteBytes("Prompts/Control.prompt", [.. Encoding.UTF8.GetBytes("safe"), 0]);
        repository.WriteBytes("Prompts/Malformed.prompt", [0xFF, 0xFE, 0x00, 0xD8]);
        repository.Write("Templates/A/SharedTemplate.prompt", "A");
        repository.Write("Templates/Z/SharedTemplate.prompt", "Z");
        repository.Write("bin/Generated.prompt", "generated");
        repository.Write(".env", "not projected");

        // Return deterministic host inventory for the exact-name search.
        var processManager = new RecordingProcessManager
        {
            Result = new ProcessExecutionResult(
                123,
                0,
                JsonSerializer.Serialize(new[]
                {
                    "Templates/Z/SharedTemplate.prompt",
                    "Templates/A/SharedTemplate.prompt",
                }),
                string.Empty,
                false,
                false,
                false,
                TimeSpan.FromMilliseconds(1)),
        };
        var service = new ArtifactReaderInspectingService(repository.Path);
        var context = new ToolExecutionContext(
            ToolInvocationId.New(),
            SessionId.New(),
            RunId.New(),
            new ToolInvocationContext
            {
                RepositoryPath = repository.Path,
                WorkspaceId = WorkspaceId.New(),
                TrustLevel = RepositoryTrustLevel.TrustedBuild,
                ApprovedRoots = ["."],
                RequestedBy = "plan-85-tests",
            });

        // Act: inspect the artifact reader supplied by the tool adapter.
        var execution = await new CodeExploreTool(service, TestPromptLoader.Instance, processManager).ExecuteAsync(
            new CodeExploreRequest
            {
                Query = "artifact policy probe",
                AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Enabled,
            },
            context,
            TestContext.Current.CancellationToken);

        // Assert: verify policy probes, decoding failures, and capped name discovery.
        Assert.NotNull(execution.Value);
        Assert.True(service.ValidProbe?.IsSupported);
        Assert.Equal(CodeExploreArtifactMediaKind.Prompt, service.ValidProbe?.MediaKind);
        Assert.False(service.MissingProbe?.IsSupported);
        Assert.Contains("does not exist", service.MissingProbe?.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(service.GeneratedProbe?.IsSupported);
        Assert.Contains("build-output", service.GeneratedProbe?.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(service.SecretProbe?.IsSupported);
        Assert.Contains("sensitivity", service.SecretProbe?.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<InvalidOperationException>(service.ControlArtifactException);
        Assert.IsType<DecoderFallbackException>(service.MalformedArtifactException);
        var exactMatch = Assert.Single(service.ExactNameSearch?.Matches ?? []);
        Assert.Equal(Path.Combine(repository.Path, "Templates", "A", "SharedTemplate.prompt"), exactMatch.Path);
        Assert.True(service.ExactNameSearch?.Truncated);
        Assert.Empty(service.MissingExactNameSearch?.Matches ?? [new CodeExploreArtifactFileMatch("unexpected", CodeExploreArtifactMediaKind.Text)]);

        // Inspect host-owned Git inventory arguments independently of artifact-policy results.
        var request = Assert.Single(processManager.Requests);
        Assert.Equal("git", request.FileName);
        Assert.Contains("ls-files", request.Arguments);
        Assert.Contains("--cached", request.Arguments);
        Assert.Contains("--others", request.Arguments);
        Assert.Contains("--exclude-standard", request.Arguments);
        Assert.Contains("-z", request.Arguments);
        Assert.Equal(ProcessRequestOrigin.Host, request.Origin);
        Assert.Contains("--literal-pathspecs", request.Arguments);
        Assert.Equal(ProcessStandardOutputFormat.NullDelimitedJsonArray, request.StandardOutputFormat);
        Assert.Equal("0", request.EnvironmentVariables["GIT_OPTIONAL_LOCKS"]);
        Assert.Equal("0", request.EnvironmentVariables["GIT_TERMINAL_PROMPT"]);
    }

    /// <summary>Model-budget artifact trimming preserves artifact continuations and returned-character accounting.</summary>
    [Fact]
    public async Task CodeExploreTool_ModelBudgetTrimmedArtifactContent_PreservesContinuationAndAccounting()
    {
        // Arrange: constrain an oversized artifact with the active model budget.
        using var repository = new TemporaryRepository();
        var context = new ToolExecutionContext(
            ToolInvocationId.New(),
            SessionId.New(),
            RunId.New(),
            new ToolInvocationContext
            {
                RepositoryPath = repository.Path,
                WorkspaceId = WorkspaceId.New(),
                TrustLevel = RepositoryTrustLevel.TrustedBuild,
                ApprovedRoots = ["."],
                RequestedBy = "plan-85-tests",
                ModelEffectiveInputBudgetTokens = 2_000,
                ModelRequestOutputReserveTokens = 256,
            });

        // Act: trim the artifact through the model-facing boundary.
        var execution = await new CodeExploreTool(
            new OversizedArtifactResultService(),
            TestPromptLoader.Instance).ExecuteAsync(
            new CodeExploreRequest
            {
                Query = "trim associated artifact",
                AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Enabled,
            },
            context,
            TestContext.Current.CancellationToken);

        // Assert: retain exact recovery and update character accounting.
        var artifact = Assert.Single(RequireArtifacts(execution.Value));
        Assert.Null(artifact.Content);
        Assert.Contains(artifact.Omissions, omission => omission.Contains("effective output budget", StringComparison.OrdinalIgnoreCase));
        var coverage = RequireArtifactCoverage(execution.Value);
        Assert.Equal(1, coverage.ReturnedCount);
        Assert.Equal(0, coverage.SpentCharacters);
        Assert.True(coverage.CharacterLimitReached);
        Assert.False(coverage.Complete);
        var continuation = Assert.Single(coverage.ContinuationTargets);
        Assert.Equal("Prompts/Huge.prompt", continuation.FilePath);
        Assert.Equal(1, continuation.StartLine);
        Assert.Equal(200, continuation.EndLine);
        AssertSha256(continuation.ExpectedFileSha256);
        Assert.Equal(execution.Value.WorkspaceGeneration, continuation.WorkspaceGeneration);
    }

    /// <summary>Associated-artifact controls remain host-owned and absent from the model-facing schema.</summary>
    [Fact]
    public void CodeExploreTool_InputSchema_ExcludesInternalAssociatedArtifactControls()
    {
        // Act: obtain the public model input schema.
        var schema = new CodeExploreTool(
            new EmptyCodeExploreService(),
            TestPromptLoader.Instance).Definition.InputSchema.JsonSchema;

        // Assert: internal artifact controls do not become model input fields.
        Assert.DoesNotContain("associatedArtifacts", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("associatedArtifactPathAnchors", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("maximumAssociatedArtifacts", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("maximumAssociatedArtifactCandidates", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("maximumAssociatedArtifactCharacters", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("maximumPerAssociatedArtifactCharacters", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("maximumAssociatedArtifactBytes", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("maximumAssociatedArtifactNameMatches", schema, StringComparison.Ordinal);
        _ = JsonDocument.Parse(schema);
    }

    private static ToolExecutionContext CreateToolExecutionContext(CodeExploreArtifactFixture fixture)
    {
        // Bind tool execution to the prepared artifact workspace.
        return new ToolExecutionContext(
            ToolInvocationId.New(),
            SessionId.New(),
            RunId.New(),
            new ToolInvocationContext
            {
                RepositoryPath = fixture.RepositoryPath,
                WorkspaceId = fixture.WorkspaceId,
                TrustLevel = RepositoryTrustLevel.TrustedBuild,
                ApprovedRoots = ["."],
                RequestedBy = "plan-85-tests",
            });
    }

    private static string ExtractContinuationCursor(string markdown)
    {
        // Locate the artifact recovery cursor.
        const string prefix = "code_explore:continue:";
        var start = markdown.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, "Expected an artifact continuation cursor.");

        // Read only the encoded cursor characters.
        var end = start + prefix.Length;

        // Stop when the encoded cursor characters end.
        while (end < markdown.Length && (char.IsAsciiLetterOrDigit(markdown[end]) || markdown[end] is '-' or '_'))
        {
            end++;
        }

        return markdown[start..end];
    }

    private static CodeExploreLimits CreateWideArtifactLimits(
        int maximumAssociatedArtifacts = 16,
        int maximumAssociatedArtifactCharacters = 50_000,
        int maximumPerAssociatedArtifactCharacters = 16_384)
    {
        // Keep source and artifact allowances explicit for the fixture.
        return new CodeExploreLimits
        {
            MaximumFiles = 8,
            MaximumSourceCharacters = 50_000,
            MaximumPerFileSourceCharacters = 16_384,
            MaximumAssociatedArtifacts = maximumAssociatedArtifacts,
            MaximumAssociatedArtifactCandidates = 64,
            MaximumAssociatedArtifactCharacters = maximumAssociatedArtifactCharacters,
            MaximumPerAssociatedArtifactCharacters = maximumPerAssociatedArtifactCharacters,
            MaximumAssociatedArtifactBytes = 128 * 1024,
            MaximumAssociatedArtifactNameMatches = 8,
            TimeoutMilliseconds = 10_000,
        };
    }

    private static IReadOnlyList<CodeExploreAssociatedArtifact> RequireArtifacts(CodeExploreResult result)
    {
        var artifacts = result.AssociatedArtifacts ?? throw new InvalidOperationException("Expected associated artifacts.");
        Assert.NotEmpty(artifacts);
        return artifacts;
    }

    private static CodeExploreArtifactCoverage RequireArtifactCoverage(CodeExploreResult result)
    {
        return result.ArtifactCoverage ?? throw new InvalidOperationException("Expected associated artifact coverage.");
    }

    private static void AssertSha256(string? value)
    {
        Assert.NotNull(value);
        Assert.Equal(64, value.Length);
        Assert.All(value, character => Assert.True(Uri.IsHexDigit(character)));
    }

    private static string ComputeSha256(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed class CodeExploreArtifactFixture : IAsyncDisposable
    {
        private readonly DomainEventStream _events;

        private CodeExploreArtifactFixture(
            string repositoryPath,
            DomainEventStream events,
            SemanticEngineRegistry registry,
            WorkspaceId workspaceId)
        {
            // Keep the artifact workspace service with its disposable resources.
            RepositoryPath = repositoryPath;
            _events = events;
            Registry = registry;
            WorkspaceId = workspaceId;
            Service = new AdvancedSemanticQueryService(registry, TestPromptLoader.Instance, new CodeExploreOptions { Limits = CreateWideArtifactLimits() }, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        }

        public string RepositoryPath { get; }

        public SemanticEngineRegistry Registry { get; }

        public AdvancedSemanticQueryService Service { get; }

        public WorkspaceId WorkspaceId { get; }

        public static async Task<CodeExploreArtifactFixture> CreateAsync(
            bool includeSensitiveProjectItem = false,
            int extraMissingExactNameLiterals = 0,
            bool includeSharedAnalyzerConfigProject = false)
        {
            // Create the solution and its optional shared-project entry.
            var repositoryPath = Path.Combine(Path.GetTempPath(), $"threadsmith-plan85-{Guid.NewGuid():N}");
            Directory.CreateDirectory(repositoryPath);
            var sharedProjectEntry = includeSharedAnalyzerConfigProject
                ? "  <Project Path=\"src/Shared/Shared.csproj\" />\n"
                : string.Empty;
            Write(repositoryPath, "Repo.slnx", string.Concat(
                "<Solution>\n",
                "  <Project Path=\"src/App/App.csproj\" />\n",
                sharedProjectEntry,
                "</Solution>\n"));

            // Declare the project artifacts and optional sensitive item.
            var sensitiveItem = includeSensitiveProjectItem
                ? "    <Content Include=\"secrets/Hidden.prompt\" />\n"
                : string.Empty;
            var projectXml = string.Concat(
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <AdditionalFiles Include="Additional/Guide.md" />
                    <EditorConfigFiles Include=".editorconfig" />
                    <None Include="appsettings.json" />
                    <None Include="appsettings.Development.json" />
                    <None Include="Config/settings.jsonc" />
                    <Content Include="Config/feature-flags.yaml" />
                    <Content Include="Config/feature_flags.yaml" />
                    <EmbeddedResource Include="Resources/Welcome.resx" />
                """,
                sensitiveItem,
                """
                  </ItemGroup>
                </Project>
                """);

            // Build source literals for artifact discovery without changing the fixture text.
            var extraMissingLiterals = string.Concat(Enumerable.Range(1, extraMissingExactNameLiterals)
                .Select(index => $"        var missingTemplate{index} = \"missing-{index}.prompt\";\n"));
            Write(repositoryPath, "src/App/App.csproj", projectXml);
            var responseBuilderSource = string.Concat(
                """
                namespace ArtifactSample;

                public sealed class ResponseBuilder
                {
                    public string BuildWelcomeResponse(RequestContext context)
                    {
                        var prompt = PromptCatalog.Load("Prompts/Welcome.prompt");
                        var enabled = ConfigurationReader.GetBoolean("Features:WelcomeEnabled");
                        var logicalPrompt = PromptCatalog.Load("WelcomeEmail");
                        var mode = ConfigurationReader.GetString("FeatureFlags:WelcomeMode");
                        var exactTemplate = "SharedTemplate.prompt";
                """,
                extraMissingLiterals,
                """
                        var placeholder = "{{name}}";
                        return enabled && context.Enabled
                            ? ResponseFormatter.Format(prompt, context.Name, logicalPrompt, mode, exactTemplate, placeholder)
                            : "disabled";
                    }
                }

                public static class PromptCatalog
                {
                    public static string Load(string promptReference) => promptReference;
                }

                public static class ConfigurationReader
                {
                    public static bool GetBoolean(string key) => key == "Features:WelcomeEnabled";
                    public static string GetString(string key) => key;
                }

                public static class ResponseFormatter
                {
                    public static string Format(
                        string template,
                        string name,
                        string promptName,
                        string mode,
                        string sharedTemplate,
                        string placeholder)
                    {
                        return template.Replace(placeholder, name, System.StringComparison.Ordinal)
                            + $" [{promptName}:{mode}:{sharedTemplate}]";
                    }
                }

                public sealed record RequestContext(string Name, bool Enabled);
                """);
            Write(repositoryPath, "src/App/ResponseBuilder.cs", responseBuilderSource);

            // Write the prompt, configuration, resource, and template artifacts.
            Write(repositoryPath, "src/App/Prompts/Welcome.prompt", """
                Hello {{name}}
                Use the welcome voice.
                """);
            Write(repositoryPath, "src/App/Additional/Guide.md", """
                # Additional guidance
                Keep answers concise.
                """);
            Write(repositoryPath, "src/App/.editorconfig", """
                root = true
                [*.cs]
                dotnet_diagnostic.CA1822.severity = warning
                """);
            Write(repositoryPath, "src/App/appsettings.json", """
                {
                  "Features": { "WelcomeEnabled": true },
                  "FeatureFlags": { "WelcomeMode": "friendly" }
                }
                """);
            Write(repositoryPath, "src/App/appsettings.Development.json", """
                {
                  "Features": { "WelcomeEnabled": false }
                }
                """);
            Write(repositoryPath, "src/App/Config/feature-flags.yaml", """
                welcomeMode: friendly
                """);
            Write(repositoryPath, "src/App/Config/feature_flags.yaml", """
                welcomeMode: careful
                """);
            Write(repositoryPath, "src/App/Config/settings.jsonc", """
                {
                  // Fixture comment
                  "welcomeMode": "friendly"
                }
                """);
            Write(repositoryPath, "src/App/Resources/Welcome.resx", """
                <?xml version="1.0" encoding="utf-8"?>
                <root><data name="Greeting"><value>Welcome resource</value></data></root>
                """);
            Write(repositoryPath, "src/App/Templates/SharedTemplate.prompt", """
                Shared template
                """);

            // Add a second project that shares the analyzer configuration when requested.
            if (includeSharedAnalyzerConfigProject)
            {
                var sharedEditorConfigInclude = OperatingSystem.IsWindows()
                    ? "../APP/.EDITORCONFIG"
                    : "../App/.editorconfig";
                Write(repositoryPath, "src/Shared/Shared.csproj", $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net10.0</TargetFramework>
                        <Nullable>enable</Nullable>
                      </PropertyGroup>
                      <ItemGroup>
                        <EditorConfigFiles Include="{sharedEditorConfigInclude}" />
                      </ItemGroup>
                    </Project>
                    """);
                Write(repositoryPath, "src/Shared/SharedArtifactConsumer.cs", """
                    namespace ArtifactSample;

                    public static class SharedArtifactConsumer
                    {
                        public static string Describe() => "shared";
                    }
                    """);
            }

            // Add the excluded artifact only for sensitivity-policy scenarios.
            if (includeSensitiveProjectItem)
            {
                Write(repositoryPath, "src/App/secrets/Hidden.prompt", "do not expose");
            }

            // Load the completed project and artifact fixtures into the semantic workspace.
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

        public TestCodeExploreArtifactReader CreateArtifactReader(params string[] prohibitedPaths)
        {
            return new TestCodeExploreArtifactReader(RepositoryPath, prohibitedPaths);
        }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            await _events.DisposeAsync();
            Directory.Delete(RepositoryPath, recursive: true);
        }

        private static void Write(string root, string relativePath, string content)
        {
            var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? root);
            File.WriteAllText(fullPath, content);
        }
    }

    private sealed class TestCodeExploreArtifactReader : ICodeExploreSourceReader, ICodeExploreArtifactReader
    {
        private static readonly HashSet<string> ExcludedDirectories = new(
            [".codegraph", ".git", "bin", "obj", "node_modules"],
            StringComparer.OrdinalIgnoreCase);

        private readonly string[] _prohibitedPaths;

        internal TestCodeExploreArtifactReader(string repositoryPath, IReadOnlyList<string> prohibitedPaths)
        {
            RepositoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
            _prohibitedPaths = [.. prohibitedPaths];
        }

        public int ProbeCalls { get; private set; }

        public int ArtifactReadCalls { get; private set; }

        public int ExactNameSearchCalls { get; private set; }

        private string RepositoryPath { get; }

        public bool IsPathAllowed(string path)
        {
            return TryNormalize(path, out _);
        }

        public bool IsSupportedTextArtifactPath(string path)
        {
            return ProbeArtifactPath(path).IsSupported;
        }

        public CodeExploreArtifactPathProbe ProbeArtifactPath(string path)
        {
            // Reject paths outside the approved scope before inspecting their media.
            ProbeCalls++;

            // Reject paths outside the approved scope.
            if (!TryNormalize(path, out var normalized))
            {
                return new CodeExploreArtifactPathProbe(false, null, "path is outside the approved repository scope or is prohibited by invocation policy.");
            }

            // Apply sensitivity and supported-media policy to admitted paths.
            if (GetPolicyRejection(normalized) is { } reason)
            {
                return new CodeExploreArtifactPathProbe(false, null, reason);
            }

            // Reject unsupported artifact media.
            if (!TryClassifyMedia(normalized, out var mediaKind))
            {
                return new CodeExploreArtifactPathProbe(false, null, "media type is not supported for associated artifacts.");
            }

            // Require an existing regular file with no reparse attributes.
            var info = new FileInfo(normalized);

            // Reject missing artifact files.
            if (!info.Exists)
            {
                return new CodeExploreArtifactPathProbe(false, null, "file does not exist.");
            }

            // Reject directories and files with special attributes.
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                return new CodeExploreArtifactPathProbe(false, null, "path is not a regular non-reparse file.");
            }

            return new CodeExploreArtifactPathProbe(true, mediaKind, null);
        }

        public bool IsCaptureCurrent(CodeExploreSourceText capture)
        {
            // Recheck the fixture policy and metadata without reading file bytes.
            try
            {
                var info = new FileInfo(Normalize(capture.Path));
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
            // Capture admitted source bytes and the stamp used for freshness checks.
            var normalized = Normalize(path);
            var info = new FileInfo(normalized);
            var stamp = (info.Length, info.LastWriteTimeUtc);
            var bytes = await ReadBoundedBytesAsync(normalized, maximumBytes, cancellationToken);
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return new CodeExploreSourceText(normalized, text, ComputeSha256(bytes)) { FileStamp = stamp };
        }

        public async Task<CodeExploreArtifactText> ReadArtifactTextAsync(
            string path,
            int maximumBytes,
            CancellationToken cancellationToken = default)
        {
            // Check artifact admission before reading any bytes.
            ArtifactReadCalls++;
            var probe = ProbeArtifactPath(path);

            // Reject artifacts that fail admission or have no media classification.
            if (!probe.IsSupported || probe.MediaKind is null)
            {
                throw new UnauthorizedAccessException(probe.RejectionReason ?? "artifact denied by policy");
            }

            // Read bounded bytes and decode supported text strictly.
            var normalized = Normalize(path);
            var bytes = await ReadBoundedBytesAsync(normalized, maximumBytes, cancellationToken);
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return new CodeExploreArtifactText(normalized, text, ComputeSha256(bytes), probe.MediaKind.Value, bytes.Length);
        }

        public Task<CodeExploreArtifactFileSearchResult> FindArtifactFilesByNameAsync(
            string directoryPath,
            string fileName,
            int maximumMatches,
            CancellationToken cancellationToken = default)
        {
            // Find admitted exact-name matches in deterministic path order.
            cancellationToken.ThrowIfCancellationRequested();
            ExactNameSearchCalls++;
            var directory = Normalize(directoryPath);
            var matches = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase))
                .Where(IsSupportedTextArtifactPath)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => new CodeExploreArtifactFileMatch(path, ProbeArtifactPath(path).MediaKind ?? CodeExploreArtifactMediaKind.Text))
                .ToArray();

            // Report the full match count while limiting the returned rows.
            return Task.FromResult(new CodeExploreArtifactFileSearchResult(
                matches.Take(maximumMatches).ToArray(),
                matches.Length,
                matches.Length > maximumMatches));
        }

        private static async Task<byte[]> ReadBoundedBytesAsync(
            string normalized,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            // Enforce the configured read limit before returning file bytes.
            var bytes = await File.ReadAllBytesAsync(normalized, cancellationToken);

            // Reject file content above the read limit.
            if (bytes.Length > maximumBytes)
            {
                throw new InvalidOperationException("The file exceeds the code exploration read limit.");
            }

            return bytes;
        }

        private string Normalize(string path)
        {
            // Return the canonical path only when policy permits it.
            if (TryNormalize(path, out var normalized))
            {
                return normalized;
            }

            throw new UnauthorizedAccessException("Path is outside the repository.");
        }

        private bool TryNormalize(string path, out string normalized)
        {
            // Reject empty paths before canonicalization.
            normalized = string.Empty;

            // Stop before canonicalization when no path is supplied.
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            // Enforce the repository boundary and invocation-specific exclusions.
            try
            {
                var candidate = Path.GetFullPath(Path.IsPathRooted(path)
                    ? path
                    : Path.Combine(RepositoryPath, path));

                // Reject paths outside the repository boundary.
                if (!candidate.Equals(RepositoryPath, PathComparison)
                    && !candidate.StartsWith(RepositoryPath + Path.DirectorySeparatorChar, PathComparison))
                {
                    return false;
                }

                var relative = Path.GetRelativePath(RepositoryPath, candidate).Replace('\\', '/');

                // Reject paths excluded by the invocation policy.
                if (_prohibitedPaths.Any(pattern => MatchesPattern(pattern, relative)))
                {
                    return false;
                }

                normalized = candidate;
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException
                or IOException
                or NotSupportedException
                or PathTooLongException
                or System.Security.SecurityException)
            {
                return false;
            }
        }

        private string? GetPolicyRejection(string normalized)
        {
            // Reject generated, dependency, and build-output directories.
            var relative = Path.GetRelativePath(RepositoryPath, normalized).Replace('\\', '/');
            var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // Check each path segment against the excluded directories.
            if (parts.Any(ExcludedDirectories.Contains))
            {
                return "path is in a Git, generated, dependency, or build-output directory.";
            }

            // Reject secret or credential names independently of directory exclusions.
            if (parts.Any(IsSensitiveName))
            {
                return "path is excluded by secret or credential sensitivity policy.";
            }

            return null;
        }

        private static bool TryClassifyMedia(string path, out CodeExploreArtifactMediaKind mediaKind)
        {
            // Recognize configuration files before general structured-text formats.
            var fileName = Path.GetFileName(path);
            var extension = Path.GetExtension(path);

            // Identify configuration files by name or extension.
            if (fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".config", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Configuration;
                return true;
            }

            // Distinguish application settings from other JSON artifacts.
            if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".jsonc", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = fileName.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
                    ? CodeExploreArtifactMediaKind.Configuration
                    : CodeExploreArtifactMediaKind.Json;
                return true;
            }

            // Classify project metadata and XML resources.
            if (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.ProjectMetadata;
                return true;
            }

            // Classify XML documents and resource files together.
            if (extension.Equals(".resx", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".xml", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Xml;
                return true;
            }

            // Recognize Markdown and prompt assets without accepting unknown extensions.
            if (extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Markdown;
                return true;
            }

            // Classify prompt assets separately from other text files.
            if (extension.Equals(".prompt", StringComparison.OrdinalIgnoreCase))
            {
                mediaKind = CodeExploreArtifactMediaKind.Prompt;
                return true;
            }

            mediaKind = CodeExploreArtifactMediaKind.Text;
            return false;
        }

        private static bool MatchesPattern(string pattern, string relativePath)
        {
            // Match subtree patterns before exact paths.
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

        private static bool IsSensitiveName(string value)
        {
            return value.Equals(".env", StringComparison.OrdinalIgnoreCase)
                || value.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || value.Contains("credential", StringComparison.OrdinalIgnoreCase)
                || value.Contains("token", StringComparison.OrdinalIgnoreCase);
        }

        private static StringComparison PathComparison => OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    private sealed class BoundedArtifactReplayService : ICodeExploreService
    {
        private readonly AdvancedSemanticQueryService _service;
        private readonly TestCodeExploreArtifactReader _reader;

        internal BoundedArtifactReplayService(
            AdvancedSemanticQueryService service,
            TestCodeExploreArtifactReader reader)
        {
            _service = service;
            _reader = reader;
        }

        internal CodeExploreRequest? LastRequest { get; private set; }

        public Task<CodeExploreResult> QueryCodeExploreAsync(
            WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            // Seed discovery only when the request is not an artifact continuation.
            var effectiveRequest = request.AssociatedArtifactPathAnchors.Count == 0
                ? request with
                {
                    ExactSymbolAnchors = ["ArtifactSample.ResponseBuilder.BuildWelcomeResponse"],
                    AssociatedArtifacts = CodeExploreAssociatedArtifactsMode.Enabled,
                    Limits = CreateWideArtifactLimits(maximumAssociatedArtifacts: 1),
                }
                : request;

            // Retain the effective request and use the existing semantic query path.
            LastRequest = effectiveRequest;
            return _service.QueryCodeExploreAsync(
                workspaceId,
                effectiveRequest,
                _reader,
                visibleSourceFrontier,
                cancellationToken);
        }
    }

    private sealed class ArtifactReaderInspectingService : ICodeExploreService
    {
        private readonly string _repositoryPath;

        internal ArtifactReaderInspectingService(string repositoryPath)
        {
            _repositoryPath = repositoryPath;
        }

        public CodeExploreArtifactPathProbe? ValidProbe { get; private set; }

        public CodeExploreArtifactPathProbe? MissingProbe { get; private set; }

        public CodeExploreArtifactPathProbe? GeneratedProbe { get; private set; }

        public CodeExploreArtifactPathProbe? SecretProbe { get; private set; }

        public Exception? ControlArtifactException { get; private set; }

        public Exception? MalformedArtifactException { get; private set; }

        public CodeExploreArtifactFileSearchResult? ExactNameSearch { get; private set; }

        public CodeExploreArtifactFileSearchResult? MissingExactNameSearch { get; private set; }

        public async Task<CodeExploreResult> QueryCodeExploreAsync(
            WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var artifactReader = Assert.IsAssignableFrom<ICodeExploreArtifactReader>(sourceReader);

            // Probe supported, missing, generated, and sensitive artifact paths.
            ValidProbe = artifactReader.ProbeArtifactPath("Prompts/Valid.prompt");
            MissingProbe = artifactReader.ProbeArtifactPath("Prompts/Missing.prompt");
            GeneratedProbe = artifactReader.ProbeArtifactPath("bin/Generated.prompt");
            SecretProbe = artifactReader.ProbeArtifactPath(".env");

            // Exercise textual decoding separately from path and media admission.
            ControlArtifactException = await CaptureExceptionAsync(() => artifactReader.ReadArtifactTextAsync(
                "Prompts/Control.prompt",
                1024,
                cancellationToken));
            MalformedArtifactException = await CaptureExceptionAsync(() => artifactReader.ReadArtifactTextAsync(
                "Prompts/Malformed.prompt",
                1024,
                cancellationToken));

            // Compare capped exact-name discovery with a missing-name lookup.
            var templatesPath = Path.Combine(_repositoryPath, "Templates");
            ExactNameSearch = await artifactReader.FindArtifactFilesByNameAsync(
                templatesPath,
                "SharedTemplate.prompt",
                1,
                cancellationToken);
            MissingExactNameSearch = await artifactReader.FindArtifactFilesByNameAsync(
                templatesPath,
                "Missing.prompt",
                1,
                cancellationToken);
            return new CodeExploreResult(
                1,
                SemanticConfidenceLevel.FullSemantic,
                [],
                [],
                new CodeExploreCoverage(true, true, true, true, []),
                [],
                []);
        }

        private static async Task<Exception?> CaptureExceptionAsync(Func<Task> action)
        {
            // Preserve expected reader failures for the test assertions.
            try
            {
                await action();
                return null;
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or DecoderFallbackException
                or UnauthorizedAccessException
                or IOException)
            {
                return exception;
            }
        }
    }

    private sealed class EmptyCodeExploreService : ICodeExploreService
    {
        public Task<CodeExploreResult> QueryCodeExploreAsync(
            WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            // Return a complete empty result without semantic work.
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new CodeExploreResult(
                1,
                SemanticConfidenceLevel.FullSemantic,
                [],
                [],
                new CodeExploreCoverage(true, true, true, true, []),
                [],
                []));
        }
    }

    private sealed class LiteralPathspecInspectingService : ICodeExploreService
    {
        private readonly string _repositoryPath;

        internal LiteralPathspecInspectingService(string repositoryPath)
        {
            _repositoryPath = repositoryPath;
        }

        public CodeExploreArtifactFileSearchResult? SearchResult { get; private set; }

        public async Task<CodeExploreResult> QueryCodeExploreAsync(
            WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var artifactReader = Assert.IsAssignableFrom<ICodeExploreArtifactReader>(sourceReader);

            // Exercise exact-name discovery in a directory with literal pathspec characters.
            SearchResult = await artifactReader.FindArtifactFilesByNameAsync(
                Path.Combine(_repositoryPath, "Meta[Dir]"),
                "Literal.prompt",
                1,
                cancellationToken);
            return new CodeExploreResult(
                1,
                SemanticConfidenceLevel.FullSemantic,
                [],
                [],
                new CodeExploreCoverage(true, true, true, true, []),
                [],
                []);
        }
    }

    private sealed class OversizedArtifactResultService : ICodeExploreService
    {
        public Task<CodeExploreResult> QueryCodeExploreAsync(
            WorkspaceId workspaceId,
            CodeExploreRequest request,
            ICodeExploreSourceReader sourceReader,
            ModelVisibleSourceFrontier? visibleSourceFrontier = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Create oversized prompt content with exact line and byte identities.
            var numberedLines = Enumerable.Range(1, 200)
                .Select(index => $"{index}: {new string('x', 80)}")
                .ToArray();
            var returnedCharacters = string.Join(Environment.NewLine, numberedLines).Length;
            var fileSha256 = ComputeSha256(Encoding.UTF8.GetBytes("huge-artifact"));
            var content = new CodeExploreArtifactContent(
                new SourceRange(1, 1, 200, 81),
                numberedLines,
                fileSha256,
                ComputeSha256(Encoding.UTF8.GetBytes(string.Join('\n', numberedLines))),
                CodeExploreSourceCompleteness.Complete,
                [],
                null,
                returnedCharacters);

            // Link the prompt to its source symbol and declare complete artifact coverage.
            CodeExploreAssociatedArtifact[] artifacts =
            [
                new(
                    "Prompts/Huge.prompt",
                    CodeExploreArtifactMediaKind.Prompt,
                    "App",
                    "M:ArtifactSample.ResponseBuilder.BuildWelcomeResponse",
                    "src/App/ResponseBuilder.cs",
                    new SourceRange(1, 1, 10, 6),
                    CodeExploreArtifactRelationshipKind.PromptReference,
                    CodeExploreArtifactEvidenceLevel.SourceLiteral,
                    ["Selected C# source literal references 'Prompts/Huge.prompt'."],
                    content,
                    []),
            ];
            var coverage = new CodeExploreArtifactCoverage(
                1,
                1,
                0,
                1,
                1,
                0,
                returnedCharacters,
                true,
                false,
                false,
                false,
                false,
                [],
                []);

            // Return the full result for the tool boundary to trim.
            return Task.FromResult(new CodeExploreResult(
                1,
                SemanticConfidenceLevel.FullSemantic,
                [],
                [],
                new CodeExploreCoverage(true, true, true, true, []),
                [],
                [],
                AssociatedArtifacts: artifacts,
                ArtifactCoverage: coverage));
        }
    }

    private sealed class RecordingProcessManager : IProcessManager
    {
        public ProcessExecutionResult Result { get; init; } = new(
            0,
            0,
            string.Empty,
            string.Empty,
            false,
            false,
            false,
            TimeSpan.Zero);

        public List<ProcessExecutionRequest> Requests { get; } = [];

        public IReadOnlyList<ActiveProcessInfo> ActiveProcesses => [];

        public Task<ProcessExecutionResult> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(Result);
        }
    }

    private sealed class TemporaryRepository : IDisposable
    {
        public TemporaryRepository()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"threadsmith-plan85-tool-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Directory.Delete(Path, recursive: true);
        }

        public void Write(string relativePath, string content)
        {
            var fullPath = System.IO.Path.Combine(Path, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath) ?? Path);
            File.WriteAllText(fullPath, content);
        }

        public void WriteBytes(string relativePath, byte[] content)
        {
            var fullPath = System.IO.Path.Combine(Path, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath) ?? Path);
            File.WriteAllBytes(fullPath, content);
        }
    }
}
