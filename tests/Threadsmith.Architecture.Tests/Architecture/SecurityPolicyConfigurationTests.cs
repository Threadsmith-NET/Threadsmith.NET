namespace Threadsmith.Architecture.Tests.Architecture;

using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.App;
using Threadsmith.Core;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Threadsmith.Workspaces;
using Xunit;

/// <summary>Exercises source-aware authority resolution using disposable configuration files.</summary>
[Collection("Security policy environment")]
public sealed partial class SecurityPolicyConfigurationTests : IDisposable
{
    private readonly string _root;
    private readonly ConfigurationPaths _paths;

    /// <summary>Initializes a new instance of the <see cref="SecurityPolicyConfigurationTests"/> class.</summary>
    public SecurityPolicyConfigurationTests()
    {
        // macOS temporary paths may traverse /var -> /private/var. Use the physical
        // directory so positive write controls do not trip the production link guard.
        var temporary = Path.GetFullPath(Path.GetTempPath());
        var physical = Path.GetPathRoot(temporary)!;
        foreach (var segment in temporary[physical.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = new DirectoryInfo(Path.Combine(physical, segment));
            physical = directory.ResolveLinkTarget(true)?.FullName ?? directory.FullName;
        }

        _root = Path.Combine(physical, "threadsmith-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var repository = Path.Combine(_root, "repository");
        Directory.CreateDirectory(Path.Combine(repository, ".threadsmith"));
        _paths = ConfigurationBootstrap.ResolvePaths(repository) with
        {
            MachineConfiguration = Path.Combine(_root, "machine.json"),
            UserConfiguration = Path.Combine(_root, "user.json"),
            UserProviderCatalog = Path.Combine(_root, "providers.json"),
        };
    }

    /// <summary>Trusted settings merge by default and can explicitly replace the defaults.</summary>
    [Fact]
    public void ScriptDefaultsIncludeTextApisAndRespectExplicitConfiguration()
    {
        var defaults = Load().ScriptAssemblies;
        Assert.Contains("System.Text", defaults);
        Assert.Contains("System.Text.Json", defaults);
        Assert.Contains("System.Text.RegularExpressions", defaults);
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"config":{"csharp_script":{"allowed_assemblies":"System.Linq,System.Numerics"}}}}""");
        var merged = Load().ScriptAssemblies;
        Assert.Contains("System.Text.Json", merged);
        Assert.Contains("System.Numerics", merged);
        Assert.Single(merged, name => name == "System.Linq");

        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"config":{"csharp_script":{"allowed_assemblies":"System.Linq","assembly_config_action":"override"}}}}""");
        Assert.Equal(["System.Linq"], Load().ScriptAssemblies);
    }

    /// <summary>Verifies the compiled text defaults and exact namespace admission in the real worker.</summary>
    [Fact]
    public async Task ScriptWorkerResolvesTextDefaultsAndRejectsUnlistedDescendantsAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var launch = new MemoryConfigurationSource();
        var repository = _paths.RepositoryRoot;
        var scratchpad = Directory.CreateDirectory(Path.Combine(repository, ".threadsmith", ".scratchpad")).FullName;
        var invocation = new ToolInvocationContext
        {
            RepositoryPath = repository,
            RequestedBy = "test",
            TrustLevel = RepositoryTrustLevel.FullyTrustedAutomation,
            Scratchpad = new ScratchpadSessionCapability { IsActive = true, RootPath = scratchpad },
            SecurityPolicy = SecurityPolicyConfigurationLoader.Load(_paths, Guid.NewGuid(), 1, launch),
        };
        var context = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), invocation)
        {
            ExecutionTimeout = Timeout.InfiniteTimeSpan,
        };
        var processes = new ProcessManager(new SecretOutputSanitizer(), NullLogger<ProcessManager>.Instance);
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var dotnetHost = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", hostName));
        await using var engine = new CSharpScriptEngine(
            processes,
            new ToolConfig(new ConfigurationBuilder().Build()),
            Path.Combine(AppContext.BaseDirectory, "Threadsmith.Scripting.Worker.dll"),
            workerOptions: new ScriptWorkerOptions { NumberOfWarmWorkersInPool = 0 },
            dotnetHostPath: dotnetHost);

        var allowed = await engine.ExecuteAsync(
            """new StringBuilder().Append(Regex.Replace("a1b2", "[0-9]", "", RegexOptions.None, Regex.InfiniteMatchTimeout)).ToString()""",
            ScriptKind.Expression,
            context,
            cancellationToken);
        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal("ab", allowed.Output);

        // Replace the defaults with an exact namespace grant before testing descendant denial.
        await File.WriteAllTextAsync(
            _paths.UserConfiguration,
            """{"tools":{"config":{"csharp_script":{"allowed_assemblies":"System.Text","assembly_config_action":"override"}}}}""",
            cancellationToken);
        var restrictedPolicy = SecurityPolicyConfigurationLoader.Load(_paths, Guid.NewGuid(), 2, launch);
        Assert.Equal(["System.Text"], restrictedPolicy.ScriptAssemblies);
        var restricted = context with { Invocation = invocation with { SecurityPolicy = restrictedPolicy } };

        // Utf8 is in the core library, so a missing reference cannot satisfy this check.
        var denied = await engine.ExecuteAsync("nameof(System.Text.Unicode.Utf8)", ScriptKind.Expression, restricted, cancellationToken);
        Assert.False(denied.Success);
        Assert.Contains("Namespace 'System.Text.Unicode' is not permitted", denied.Error, StringComparison.Ordinal);
    }

    /// <summary>The removed assembly-count setting does not prevent existing machine policy from loading.</summary>
    [Fact]
    public void LegacyScriptAssemblyCapIsIgnored()
    {
        const string capKey = "tools:config:csharp_script:max_assemblies";
        const string nameLimitKey = "tools:config:csharp_script:max_assembly_name_characters";
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"config":{"csharp_script":{"max_assemblies":4}}}}""");
        File.WriteAllText(_paths.MachineConfiguration, """
            {"enforced":{"tools":{"config":{"csharp_script":{"max_assemblies":4,"max_assembly_name_characters":64}}}}}
            """);

        var policy = Load();

        Assert.DoesNotContain(capKey, policy.ResourceLimits.Keys);
        Assert.Equal(64, policy.ResourceLimits[nameLimitKey]);
        var defaults = PermissionConfiguration.ToolsConfigCsharpScriptSettings.DefaultAllowedAssemblies.Split(',');
        Assert.Equal(defaults.Order(StringComparer.Ordinal), policy.ScriptAssemblies.Order(StringComparer.Ordinal));
    }

    /// <summary>Ordinary tool preferences cannot broaden the trusted tool allowlist.</summary>
    [Fact]
    public void QuestionToolPreferenceCannotBroadenPolicy()
    {
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"allow":["datetime"]}}""");
        File.WriteAllText(_paths.RepositoryConfiguration, """{"tools":{"defaultEnabledOverrides":["ask_user"]}}""");
        Assert.DoesNotContain("ask_user", Load().AllowedTools);
        Assert.Contains("datetime", Load().AllowedTools);
    }

    /// <summary>Distinguishes absent authority from explicit denial.</summary>
    [Fact]
    public void MissingAndExplicitEmptyToolListsHaveDifferentAuthority()
    {
        Assert.True(Load().AllowedTools.IsDefault);
        File.WriteAllText(_paths.RepositoryConfiguration, """{"tools":{"allow":[]}}""");
        Assert.True(Load().AllowedTools.IsDefault);
        Assert.Empty(Load().Diagnostics);
        File.WriteAllText(_paths.RepositoryConfiguration, "{}");
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"allow":[]}}""");
        var denied = Load();
        Assert.Empty(denied.AllowedTools);
        Assert.False(denied.AllowedTools.IsDefault);
        Assert.Empty(denied.Diagnostics);
        File.WriteAllText(_paths.UserConfiguration, "{}");
        Assert.True(Load().AllowedTools.IsDefault);
    }

    /// <summary>Trusted arrays replace defaults without accepting repository authority.</summary>
    [Fact]
    public void TrustedArraysReplaceAndRepositoryArraysAreIgnored()
    {
        File.WriteAllText(_paths.MachineConfiguration, """{"tools":{"allowedExecutables":["git","dotnet","powershell"]}}""");
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"allowedExecutables":["git","dotnet"]}}""");
        File.WriteAllText(_paths.RepositoryConfiguration, """{"tools":{"allowedExecutables":["git","curl"]}}""");
        File.WriteAllText(_paths.SessionConfiguration, """{"tools":{"allowedExecutables":["dotnet"]}}""");
        Assert.Equal(["dotnet", "git"], Load().AllowedExecutables);
        File.WriteAllText(_paths.SessionConfiguration, "{}");
        var policy = Load();
        Assert.Equal(["dotnet", "git"], policy.AllowedExecutables);
        Assert.Empty(policy.Diagnostics);
        Assert.Contains(policy.Sources, source => source.Kind == "User" && source.Key == "tools:allowedExecutables");
    }

    /// <summary>Malformed restrictions never become defaults.</summary>
    [Theory]
    [InlineData("null")]
    [InlineData("false")]
    [InlineData("[null]")]
    [InlineData("[\"\"]")]
    [InlineData("{}")]
    public void InvalidRestrictionsFailClosed(string value)
    {
        File.WriteAllText(_paths.UserConfiguration, "{\"tools\":{\"allow\":" + value + "}}");
        Assert.Throws<InvalidDataException>(Load);
    }

    /// <summary>Duplicate keys cannot hide a restriction.</summary>
    [Fact]
    public void DuplicateCaseVariantKeysAreRejected()
    {
        File.WriteAllText(_paths.RepositoryConfiguration, """{"tools":{"allow":[],"Allow":["write_file"]}}""");
        Assert.Throws<InvalidDataException>(Load);
    }

    /// <summary>Mandatory denials and reviews are monotonic.</summary>
    [Fact]
    public void RepositoryCannotRemoveDenialsOrReviewRequirements()
    {
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"deny":["write_file"],"requireApproval":["git_status"],"runProcess":{"requireApproval":true}}}""");
        File.WriteAllText(_paths.RepositoryConfiguration, """{"tools":{"deny":[],"requireApproval":[],"runProcess":{"requireApproval":false}}}""");
        var policy = Load();
        Assert.Contains("write_file", policy.DeniedTools);
        Assert.Contains("git_status", policy.ReviewTools);
        Assert.True(policy.RequireShellApproval);
    }

    /// <summary>Compiled artifact-write defaults use .inbox and retain explicit folder configuration.</summary>
    [Fact]
    public void WriteFoldersDefaultToInboxAndHonorRestrictions()
    {
        Assert.Equal([Path.Combine(_paths.RepositoryRoot, ".inbox")], Load().WriteFolders);

        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"writeFile":{"allowedFolders":["exports"]}}}""");
        Assert.Equal([Path.Combine(_paths.RepositoryRoot, "exports")], Load().WriteFolders);

        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"writeFile":{"allowedFolders":[]}}}""");
        Assert.Empty(Load().WriteFolders);
    }

    /// <summary>Directory intersection preserves narrower subtrees.</summary>
    [Fact]
    public void PathsIntersectByContainmentWithoutSiblingPrefixGrants()
    {
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"writeFile":{"allowedFolders":["exports"]}}}""");
        File.WriteAllText(_paths.MachineConfiguration, """{"enforced":{"tools":{"writeFile":{"allowedFolders":["exports/reports","exports-sibling"]}}}}""");
        Assert.Equal([Path.Combine(_paths.RepositoryRoot, "exports", "reports")], Load().WriteFolders);
    }

    /// <summary>The scripting reference describes the wire shape, not the tool input naming conventions.</summary>
    [Theory]
    [InlineData("`find_symbol` and `find_references`", typeof(IReadOnlyList<SymbolResult>))]
    [InlineData("`find_symbol` and `find_references`", typeof(IReadOnlyList<ReferenceResult>))]
    [InlineData("`read_file`", typeof(ReadFileOutput))]
    public static void ScriptingReferenceSchemasMatchResults(string heading, Type resultType)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ThreadsmithDocs", "docs", "operations", "csharp-scripting-execution.md");
        var lines = File.ReadAllLines(path);
        var section = Array.IndexOf(lines, "### " + heading);
        Assert.True(section >= 0, heading);
        var block = Array.IndexOf(lines, "```json", section);
        Assert.True(block > section, heading);
        var end = Array.IndexOf(lines, "```", block + 1);
        Assert.True(end > block, heading);
        var documented = JsonNode.Parse(string.Join('\n', lines[(block + 1)..end]));
        var actual = JsonSerializerOptions.Default.GetJsonSchemaAsNode(resultType);
        Assert.True(JsonNode.DeepEquals(actual, documented), actual.ToJsonString());
    }

    /// <summary>The installed reference is readable from unrelated repositories for parents and children.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptingReferenceUsesOrdinaryReadTool(bool child)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ThreadsmithDocs", "docs", "operations", "csharp-scripting-execution.md");
        Assert.True(File.Exists(path));
        var tool = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var context = new ToolInvocationContext
        {
            RepositoryPath = _paths.RepositoryRoot,
            RequestedBy = "test",
            TrustLevel = RepositoryTrustLevel.TrustedRead,
            IsChildAgent = child,
            ApprovedRoots = ["src"],
            SecurityPolicy = Load(),
        };
        var input = new ReadFileInput { Path = path };
        var decision = new DefaultPolicyEngine().Evaluate(tool, input, context);
        Assert.True(decision.IsAllowed, decision.Reason);
        var result = await tool.ExecuteAsync(input, new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), context), TestContext.Current.CancellationToken);
        Assert.Contains(result.Value.Lines, line => line.Contains("ReadLines", StringComparison.Ordinal));
        Assert.False(new DefaultPolicyEngine().Evaluate(tool, input, context with { DeniedToolIds = ["read_file"] }).IsAllowed);
    }

    /// <summary>Read grants require trusted sources and intersect machine restrictions independently of exports.</summary>
    [Fact]
    public void ReadFoldersUseTrustedPermissionSourcesAndNarrowing()
    {
        Assert.Empty(Load().ReadFolders);
        File.WriteAllText(_paths.RepositoryConfiguration, """{"tools":{"readFile":{"allowedFolders":["inputs"]}}}""");
        Assert.Empty(Load().ReadFolders);
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"readFile":{"allowedFolders":["inputs"]},"writeFile":{"allowedFolders":["exports"]}}}""");
        var granted = Load();
        Assert.Equal([Path.Combine(_paths.RepositoryRoot, "inputs")], granted.ReadFolders);
        File.WriteAllText(_paths.MachineConfiguration, """{"enforced":{"tools":{"readFile":{"allowedFolders":["inputs/logs","inputs-sibling"]}}}}""");
        var restricted = Load();
        Assert.Equal([Path.Combine(_paths.RepositoryRoot, "inputs", "logs")], restricted.ReadFolders);
        Assert.NotEqual(granted.Fingerprint, restricted.Fingerprint);
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"readFile":{"allowedFolders":[]}}}""");
        Assert.Empty(Load().ReadFolders);
    }

    /// <summary>Static preauthorization is separate from consent eligibility.</summary>
    [Fact]
    public void StaticHostAbsencePreservesConsentEligibilityWhileEmptyRestrictionDeniesAll()
    {
        var baseline = Load();
        Assert.Empty(baseline.AllowedNetworkHosts);
        Assert.True(baseline.NetworkHostRestriction.IsDefault);
        File.WriteAllText(_paths.MachineConfiguration, """{"enforced":{"tools":{"allowedNetworkHosts":[]}}}""");
        var restricted = Load();
        Assert.False(restricted.NetworkHostRestriction.IsDefault);
        Assert.Empty(restricted.NetworkHostRestriction);
    }

    /// <summary>Repository requests cannot supply consent; explicit trusted ceilings remain authoritative.</summary>
    [Fact]
    public void MutationPreferenceCannotRaiseTrustedCeilingOrThreshold()
    {
        File.WriteAllText(_paths.RepositoryConfiguration, """{"mutation":{"approvalPolicy":"alwaysTrustRepo","largeDiffThreshold":10000}}""");
        var policy = Load();
        Assert.Equal(MutationApprovalPolicy.ReviewAll, policy.MutationCeiling);
        Assert.False(policy.HasExplicitMutationCeiling);
        Assert.Equal(500, policy.LargeDiffThreshold);
        var binding = new SessionPolicyBinding();
        binding.Publish(policy);
        Assert.True(new MutationApprovalPolicyService(policyBinding: binding).RequiresApproval(new MutationRiskAssessment()));

        // Bind the repository preference without granting it authority to relax approval.
        var preference = new ConfigurationBuilder().AddJsonFile(_paths.RepositoryConfiguration).Build();
        var approval = new MutationApprovalPolicyService(preference, policyBinding: binding);
        Assert.True(approval.RequiresApproval(new MutationRiskAssessment()));
        Assert.True(approval.RequiresApproval(new MutationRiskAssessment { HasLargeDiff = true }));
        File.WriteAllText(_paths.UserConfiguration, """{"mutation":{"approvalPolicy":"reviewAll"}}""");
        binding.Publish(Load());
        Assert.True(approval.RequiresApproval(new MutationRiskAssessment()));
        File.WriteAllText(_paths.UserConfiguration, """{"mutation":{"approvalPolicy":"reviewRisky","largeDiffThreshold":200}}""");
        Assert.Equal(MutationApprovalPolicy.ReviewRisky, Load().MutationDefault);
        Assert.False(Load().HasExplicitMutationCeiling);
        Assert.Equal(200, Load().LargeDiffThreshold);
        binding.Publish(Load());
        Assert.False(approval.RequiresApproval(new MutationRiskAssessment()));
        Assert.True(approval.RequiresApproval(new MutationRiskAssessment { HasLargeDiff = true }));
    }

    /// <summary>Captured immutable authority cannot survive a generation change.</summary>
    [Fact]
    public void SnapshotRemainsStableAndGenerationFenceRejectsOldRequests()
    {
        var captured = Load();
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"allow":[]}}""");
        var next = Load() with { BindingId = captured.BindingId, Generation = captured.Generation + 1 };
        Assert.True(captured.AllowedTools.IsDefault);
        Assert.NotEqual(captured.Fingerprint, next.Fingerprint);
        var binding = new SessionPolicyBinding();
        binding.Publish(captured);
        binding.Validate(captured);
        binding.Publish(next);
        Assert.Throws<UnauthorizedAccessException>(() => binding.Validate(captured));
        binding.Invalidate();
        Assert.Throws<UnauthorizedAccessException>(() => binding.Validate(next));
    }

    /// <summary>Control paths do not accidentally include ordinary state or prefix siblings.</summary>
    [Theory]
    [InlineData(".threadsmith/config.json", true)]
    [InlineData(".threadsmith", true)]
    [InlineData(".threadsmith/config.json.backup", false)]
    [InlineData(".threadsmith/memory.json", false)]
    [InlineData(".inbox/report.md", false)]
    public void ControlGuardProtectsOnlyExactFilesAndTheirAncestors(string path, bool denied)
    {
        if (denied)
        {
            Assert.Throws<UnauthorizedAccessException>(() => AuthorityControlPathGuard.Validate(path, _paths.RepositoryRoot));
        }
        else
        {
            AuthorityControlPathGuard.Validate(path, _paths.RepositoryRoot);
        }
    }

    /// <summary>Boolean launch inputs preserve trusted precedence despite repository values.</summary>
    [Theory]
    [InlineData("true", false, true)]
    [InlineData("false", true, false)]
    [InlineData("TRUE", false, true)]
    [InlineData("invalid", true, null)]
    public void BooleanEnvironmentValuesAreTypedAndOverrideTrustedFiles(string value, bool lower, bool? expected)
    {
        foreach (var key in new[] { "parallel__enabled", "runProcess__requireApproval" })
        {
            var variable = "THREADSMITH_tools__" + key;
            var previous = Environment.GetEnvironmentVariable(variable);
            try
            {
                File.WriteAllText(
                    _paths.UserConfiguration,
                    "{\"tools\":{\"parallel\":{\"enabled\":" + lower.ToString().ToLowerInvariant()
                    + "},\"runProcess\":{\"requireApproval\":" + lower.ToString().ToLowerInvariant() + "}}}");
                Environment.SetEnvironmentVariable(variable, value);
                if (expected is null)
                {
                    var error = Assert.Throws<InvalidDataException>(Load);
                    Assert.Contains("PolicyValueInvalid", error.Message);
                    Assert.Contains("Environment", error.Message);
                }
                else
                {
                    var policy = Load();
                    Assert.Equal(expected.Value, key.StartsWith("parallel", StringComparison.Ordinal)
                        ? policy.ParallelToolsEnabled : policy.RequireShellApproval);
                    File.WriteAllText(
                        _paths.RepositoryConfiguration,
                        """{"tools":{"parallel":{"enabled":false},"runProcess":{"requireApproval":true}}}""");
                    File.WriteAllText(
                        _paths.SessionConfiguration,
                        """{"tools":{"parallel":{"enabled":true},"runProcess":{"requireApproval":false}}}""");
                    var narrowed = Load();
                    Assert.Equal(policy.ParallelToolsEnabled, narrowed.ParallelToolsEnabled);
                    Assert.Equal(policy.RequireShellApproval, narrowed.RequireShellApproval);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
                File.WriteAllText(_paths.RepositoryConfiguration, "{}");
                File.WriteAllText(_paths.SessionConfiguration, "{}");
            }
        }
    }

    /// <summary>Case-distinct restrictions survive source merging and reach all path validators.</summary>
    [Fact]
    public void CrossSourceCaseDistinctProhibitionsReachReadAndWriteValidators()
    {
        File.WriteAllText(_paths.UserConfiguration, """{"prohibitedPaths":["Private/**"],"tools":{"writeFile":{"allowedFolders":["."]}}}""");
        File.WriteAllText(_paths.MachineConfiguration, """{"enforced":{"prohibitedPaths":["private/**"]}}""");
        var policy = Load();
        Assert.Equal(["Private/**", "private/**"], policy.ProhibitedPaths);
        AssertPathAdmission(policy, "Private/file.txt", false);
        AssertPathAdmission(policy, "private/file.txt", false);
        AssertPathAdmission(policy, "public/file.txt", true);
    }

    /// <inheritdoc />
    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Existing BOM-prefixed JSON files retain their policy semantics.</summary>
    [Fact]
    public void BomFilesAndTrustedArrayReplacementRemainCompatible()
    {
        var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        File.WriteAllText(_paths.MachineConfiguration, """{"tools":{"allowedExecutables":["git","dotnet"]}}""", encoding);
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"allowedExecutables":["git"]}}""", encoding);
        File.WriteAllText(_paths.RepositoryConfiguration, "{}", encoding);
        Assert.Equal(["git"], Load().AllowedExecutables);
        var trusted = SecurityPolicyConfigurationLoader.BuildTrusted(_paths);
        using var lifetime = trusted as IDisposable;
        Assert.Equal("git", trusted["tools:allowedExecutables:0"]);
        Assert.Null(trusted["tools:allowedExecutables:1"]);
    }

    /// <summary>Explicit machine restrictions bound live scheduler and fetch options.</summary>
    [Fact]
    public void EnforcedResourceRestrictionsCannotBeOverwrittenByRepositoryOrSessionValues()
    {
        File.WriteAllText(_paths.MachineConfiguration, """{"enforced":{"tools":{"parallel":{"enabled":false,"maximumConcurrency":1}},"webFetch":{"maximumRedirects":0,"maximumDecodedBytes":1024}}}""");
        File.WriteAllText(_paths.RepositoryConfiguration, """{"tools":{"parallel":{"enabled":false,"maximumConcurrency":2}},"webFetch":{"maximumRedirects":0,"maximumDecodedBytes":1024}}""");
        File.WriteAllText(_paths.SessionConfiguration, """{"tools":{"parallel":{"enabled":true,"maximumConcurrency":1}},"webFetch":{"maximumDecodedBytes":2048}}""");
        var policy = Load();
        Assert.False(policy.ParallelToolsEnabled);
        Assert.Equal(1, policy.ResourceLimits["tools:parallel:maximumConcurrency"]);
        var options = WebFetchOptions.FromPolicy(policy);
        Assert.Equal(0, options.MaximumRedirects);
        Assert.Equal(1024, options.MaximumDecodedBytes);
    }

    /// <summary>Compound adapter bounds are checked before a policy candidate becomes executable.</summary>
    [Fact]
    public void InvalidFetchCandidateCannotBeResolved()
    {
        File.WriteAllText(_paths.UserConfiguration, """{"webFetch":{"maximumExtractedCharacters":2147483647}}""");
        Assert.Throws<InvalidOperationException>(Load);
    }

    /// <summary>Specialized startup identity changes only when its authority definitions change.</summary>
    [Fact]
    public void SpecializedIdentityIgnoresOrdinaryPreferences()
    {
        var initial = Load();
        File.WriteAllText(_paths.UserConfiguration, """{"theme":"new-theme"}""");
        Assert.Equal(initial.StartupAuthorityFingerprint, Load().StartupAuthorityFingerprint);
        File.WriteAllText(_paths.UserConfiguration, """{"mcp":{"profiles":[]}}""");
        Assert.NotEqual(initial.StartupAuthorityFingerprint, Load().StartupAuthorityFingerprint);
    }

    /// <summary>Indexed launch inputs replace trusted arrays rather than retaining lower-provider suffixes.</summary>
    [Fact]
    public void EnvironmentArrayReplacesUserAndMachineArrays()
    {
        const string prefix = "THREADSMITH_tools__allowedExecutables";
        var saved = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(entry => ((string)entry.Key).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var key in saved.Keys)
            {
                Environment.SetEnvironmentVariable(key, null);
            }

            File.WriteAllText(_paths.MachineConfiguration, """{"tools":{"allowedExecutables":["git","dotnet","curl"]}}""");
            File.WriteAllText(_paths.UserConfiguration, """{"tools":{"allowedExecutables":["git","dotnet"]}}""");
            Environment.SetEnvironmentVariable(prefix + "__0", "git");
            var policy = Load();
            Assert.Equal(["git"], policy.AllowedExecutables);
            Assert.Contains(policy.Sources, source => source.Kind == "Environment" && source.Key == "tools:allowedExecutables");
            var trusted = SecurityPolicyConfigurationLoader.BuildTrusted(_paths);
            Assert.Equal("git", trusted["tools:allowedExecutables:0"]);
            Assert.Null(trusted["tools:allowedExecutables:1"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "__0", null);
            foreach (var (key, value) in saved)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    /// <summary>A broad export grant cannot create or replace the user-owned secret store.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserSecretStoreIsProtectedUnderBroadWriteGrant(bool exists)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(
            _paths.UserConfiguration,
            System.Text.Json.JsonSerializer.Serialize(new { tools = new { writeFile = new { allowedFolders = new[] { _root } } } }),
            token);
        var secretPath = _paths.UserSecretsConfiguration;
        const string original = "synthetic-secret-store";
        if (exists)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(secretPath)!);
            await File.WriteAllTextAsync(secretPath, original, token);
        }

        var policy = Load();
        Assert.Contains(secretPath, policy.ControlPaths);
        var configuration = new ConfigurationBuilder().Build();
        var write = new WriteFileTool(
            new WriteFileConfiguration(configuration, configuration, _paths.RepositoryRoot),
            new UnusedConversationStore(),
            TestPromptLoader.Instance);
        var invocation = new ToolInvocationContext
        {
            RepositoryPath = _paths.RepositoryRoot,
            RequestedBy = "test",
            TrustLevel = RepositoryTrustLevel.TrustedMutation,
            SecurityPolicy = policy,
        };
        var context = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), invocation);
        var input = new WriteFileInput(secretPath, "replacement") { Overwrite = true };
        Assert.False(new DefaultPolicyEngine().Evaluate(write, input, invocation).IsAllowed);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => write.ExecuteAsync(input, context, token));
        Assert.Equal(exists, File.Exists(secretPath));
        if (exists)
        {
            Assert.Equal(original, await File.ReadAllTextAsync(secretPath, token));
        }

        Assert.Throws<UnauthorizedAccessException>(() => AuthorityControlPathGuard.Validate(
            Path.GetDirectoryName(secretPath)!, _paths.RepositoryRoot, policy.ControlPaths));

        // Confirm the broad grant still permits an ordinary artifact outside the secret store.
        var artifact = Path.Combine(_root, "export.txt");
        await write.ExecuteAsync(new WriteFileInput(artifact, "allowed"), context, token);
        Assert.Equal("allowed", await File.ReadAllTextAsync(artifact, token));
    }

    private void AssertPathAdmission(EffectiveSessionPolicy policy, string path, bool allowed)
    {
        var context = new ToolInvocationContext
        {
            RepositoryPath = _paths.RepositoryRoot,
            RequestedBy = "test",
            TrustLevel = RepositoryTrustLevel.TrustedMutation,
            ProhibitedPaths = policy.ProhibitedPaths,
            SecurityPolicy = policy,
        };
        var read = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer());
        var configuration = new ConfigurationBuilder().Build();
        var write = new WriteFileTool(
            new WriteFileConfiguration(configuration, configuration, _paths.RepositoryRoot),
            new UnusedConversationStore(),
            TestPromptLoader.Instance);
        var engine = new DefaultPolicyEngine();
        var readDecision = engine.Evaluate(read, new ReadFileInput { Path = path }, context);
        var writeDecision = engine.Evaluate(write, new WriteFileInput(path, "fixture"), context);
        Assert.Equal(allowed, readDecision.IsAllowed);
        Assert.Equal(allowed, writeDecision.IsAllowed);
        if (!allowed)
        {
            Assert.Contains("prohibited", readDecision.Reason);
            Assert.Contains("prohibited", writeDecision.Reason);
        }

        // Apply the same path expectation through the mutation validator.
        var binding = new SessionPolicyBinding();
        binding.Publish(policy);
        var mutations = new MutationApprovalPolicyService(policyBinding: binding);
        if (allowed)
        {
            mutations.ValidatePaths([path], _paths.RepositoryRoot);
        }
        else
        {
            Assert.Throws<MutationPolicyException>(() => mutations.ValidatePaths([path], _paths.RepositoryRoot));
        }
    }

    private EffectiveSessionPolicy Load() => SecurityPolicyConfigurationLoader.Load(_paths, Guid.NewGuid(), 1);

    private sealed class UnusedConversationStore : IConversationStore
    {
        public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(SessionId sessionId, IReadOnlyCollection<ConversationMessageId> messageIds, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ConversationMessage> ArchiveMessageAsync(ConversationMessage message, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<ConversationStateSnapshot> GetSnapshotAsync(SessionId sessionId, bool includeBodies = true, ConversationHistoryWindow? historyWindow = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<int> RemoveMessageBodiesOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task ReplaceSummaryAsync(SessionId sessionId, IReadOnlyList<ConversationMemoryItem> items, ConversationSummarySnapshot snapshot, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task SetModeAsync(SessionId sessionId, ConversationContextMode mode, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task UpdateMemoryAsync(ConversationMemoryItem item, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}

/// <summary>Serializes process-wide launch environment changes against other architecture tests.</summary>
[CollectionDefinition("Security policy environment", DisableParallelization = true)]
public sealed class SecurityPolicyEnvironmentCollection;
