namespace Threadsmith.App;

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Threadsmith.Core;
using Threadsmith.Tools;

/// <summary>Reads authority before ordinary merging loses presence and source identity.</summary>
internal static class SecurityPolicyConfigurationLoader
{
    /// <summary>Trusted machine and user settings use the shared reader's addressable byte ceiling.</summary>
    internal const long TrustedConfigurationMaximumBytes = int.MaxValue;

    /// <summary>Builds a detached trusted adapter view with whole-array replacement; runtime preferences can defer enforcement to the captured policy.</summary>
    internal static IConfigurationRoot BuildTrusted(ConfigurationPaths paths, bool includeEnforced = true, IConfigurationSource? launchSource = null)
    {
        // Merge trusted file sources while replacing whole arrays and scalar subtrees.
        var launch = ReadLaunchConfiguration(launchSource);
        using var launchLifetime = launch as IDisposable;
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var trustedSources = ReadTrustedSources(paths, [], launch);
        foreach (var source in trustedSources.Where(source => source.Kind != "Environment"))
        {
            foreach (var (key, node) in source.Values.Where(item => item.Value.ValueKind == JsonValueKind.Array))
            {
                RemoveSubtree(key);
                Flatten(node, key);
            }

            foreach (var (key, node) in source.Values.Where(item => item.Value.ValueKind is not JsonValueKind.Object and not JsonValueKind.Array))
            {
                RemoveSubtree(key);
                Flatten(node, key);
            }
        }

        // Remove earlier list values before applying indexed launch-environment replacements.
        var environmentValues = launch.AsEnumerable().Where(pair => pair.Value is not null).ToArray();
        foreach (var key in environmentValues.Select(pair => pair.Key))
        {
            var segments = key.Split(':');
            var firstIndex = Array.FindIndex(segments, segment => int.TryParse(segment, out _));
            if (firstIndex >= 0)
            {
                RemoveSubtree(string.Join(':', segments.Take(firstIndex)));
            }
        }

        foreach (var (key, value) in environmentValues)
        {
            if (!ConfigurationPermissionCatalog.Allows(key, PermissionConfigurationSources.Launch))
            {
                throw new InvalidDataException($"Permission '{key}' cannot be defined by the launch environment.");
            }

            merged[key] = value;
        }

        // Apply machine-enforced permissions last when the caller requests enforcement.
        var machine = trustedSources.Single(source => source.Kind == "Machine");
        if (includeEnforced && machine.Values.TryGetValue("enforced", out var enforced))
        {
            var values = ConfigurationDocument.Parse(Encoding.UTF8.GetBytes(enforced.GetRawText()));
            foreach (var (key, value) in values.Where(pair => pair.Value.ValueKind != JsonValueKind.Object))
            {
                if (!ConfigurationPermissionCatalog.IsPermission(key) || !ConfigurationPermissionCatalog.Allows(key, PermissionConfigurationSources.Machine))
                {
                    throw new InvalidDataException($"Machine enforced property '{key}' is not a declared permission.");
                }

                RemoveSubtree(key);
                Flatten(value, key);
            }
        }

        return new ConfigurationBuilder().AddInMemoryCollection(merged).Build();

        void RemoveSubtree(string key)
        {
            foreach (var prior in merged.Keys.Where(prior => prior.Equals(key, StringComparison.OrdinalIgnoreCase) || prior.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                merged.Remove(prior);
            }
        }

        void Flatten(JsonElement node, string key)
        {
            // The common parser already retains object descendants. Reuse its flattener
            // for a selected subtree too, rather than giving adapters another JSON dialect.
            var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            Add(node, key);
            foreach (var item in ConfigurationDocument.Flatten(values))
            {
                merged[item.Key] = item.Value;
            }

            void Add(JsonElement value, string path)
            {
                values[path] = value;
                if (value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in value.EnumerateObject())
                    {
                        Add(property.Value, path + ":" + property.Name);
                    }
                }
            }
        }
    }

    private static readonly (string Key, bool Seconds, string[] Tools)[] TimeoutMappings =
    [
        ("tools:runProcess:defaultTimeoutSeconds", true, ["run_process"]),
        ("tools:config:csharp_script:timeout_ms", false, ["csharp_script"]),
        ("webFetch:timeoutSeconds", true, ["web_request"]),
        ("webSearch:provider:timeoutSeconds", true, ["web_search"]),
    ];

    private static readonly string[] ListKeys =
    [
        .. ConfigurationPermissionCatalog.Properties
            .Where(property => property.Shape == PermissionInputShape.List).Select(property => property.Path),
    ];

    private static readonly string[] BooleanKeys =
    [
        .. ConfigurationPermissionCatalog.Properties
            .Where(property => property.Shape == PermissionInputShape.Boolean).Select(property => property.Path),
    ];

    private static readonly string[] ScalarKeys =
    [
        .. ConfigurationPermissionCatalog.Properties
            .Where(property => property.Shape is PermissionInputShape.Scalar or PermissionInputShape.Boolean).Select(property => property.Path),
    ];

    private static readonly Dictionary<string, int> ResourceDefaults = ConfigurationPermissionCatalog.Properties
        .Where(property => property.DefaultLimit.HasValue)
        .ToDictionary(property => property.Path, property => property.DefaultLimit.GetValueOrDefault(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolves a detached candidate without changing any live authority or settings.</summary>
    internal static EffectiveSessionPolicy Load(ConfigurationPaths paths, Guid bindingId, long generation, IConfigurationSource? launchSource = null)
    {
        // Capture source provenance and derive the trusted bound for repository-owned inputs.
        var sources = new List<PolicyInputSource>();
        var diagnostics = new List<string>();
        var launch = ReadLaunchConfiguration(launchSource);
        using var launchLifetime = launch as IDisposable;
        var trusted = ReadTrustedSources(paths, sources, launch);
        var maximumConfigurationBytes = 1024L * 1024;
        foreach (var source in trusted)
        {
            if (source.Values.TryGetValue("repository:configurationBytes", out var size))
            {
                if (!long.TryParse(size.ToString(), CultureInfo.InvariantCulture, out maximumConfigurationBytes) || maximumConfigurationBytes <= 0)
                {
                    throw Invalid(source, "repository:configurationBytes");
                }
            }
        }

        // Read repository inputs and user-owned repository permissions before collecting restrictions.
        var projectSources = new[]
        {
            ReadFile(paths.RepositoryConfiguration, "Repository", sources, maximumConfigurationBytes),
            ReadFile(paths.SessionConfiguration, "RepositorySession", sources, maximumConfigurationBytes),
        };
        var localPermissions = new RepositoryPermissionStore(paths.UserConfiguration).Read(paths.RepositoryRoot);
        var machine = trusted.Single(source => source.Kind == "Machine");
        var restrictions = new List<Source>();

        // Accept only declared permissions inside the machine enforcement envelope.
        if (machine.Values.TryGetValue("enforced", out var enforcement))
        {
            var values = ConfigurationDocument.Parse(Encoding.UTF8.GetBytes(enforcement.GetRawText()));
            if (values.ContainsKey("tools:runProcess:commandPolicy"))
            {
                throw new InvalidDataException("Command policy cannot use the outer enforced envelope; put machine constraints in tools.runProcess.commandPolicy platform/shell enforced lists.");
            }

            if (values.Any(pair => !ConfigurationPermissionCatalog.Allows(pair.Key, PermissionConfigurationSources.Machine)
                || (!ConfigurationPermissionCatalog.IsPermission(pair.Key)
                && !(pair.Value.ValueKind == JsonValueKind.Object && ConfigurationPermissionCatalog.Paths.Any(key => key.StartsWith(pair.Key + ":", StringComparison.OrdinalIgnoreCase))))))
            {
                throw new InvalidDataException("Machine enforced settings must contain declared permission properties only.");
            }

            restrictions.Add(new Source("Enforced", paths.MachineConfiguration, values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)));
        }

        // Resolve each resource ceiling in trusted-source order, narrowing enforced values.
        var repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.RepositoryRoot));
        var limits = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, defaultValue) in ResourceDefaults)
        {
            var ceiling = defaultValue;
            foreach (var source in trusted.Concat(restrictions))
            {
                if (!source.Values.TryGetValue(key, out var node))
                {
                    continue;
                }

                if (!int.TryParse(node.ToString(), CultureInfo.InvariantCulture, out var parsed)
                    || (parsed <= 0 && !(parsed == -1 && key.EndsWith(":timeoutMilliseconds", StringComparison.OrdinalIgnoreCase))
                        && !(parsed == 0 && (key == "webFetch:maximumRedirects" || key.EndsWith(":NumberOfExactToolInvocationsPerTurn", StringComparison.OrdinalIgnoreCase)))))
                {
                    throw Invalid(source, key);
                }

                ceiling = IsRestriction(source) ? Narrow(ceiling, parsed) : parsed;
            }

            limits[key] = ceiling;
        }

        // Reconcile process defaults with runtime overrides and enforced invocation ceilings.
        limits["tools:runProcess:defaultTimeoutSeconds"] = Math.Min(limits["tools:runProcess:defaultTimeoutSeconds"], limits["tools:runProcess:maxTimeoutSeconds"]);
        ResolveRuntimeOverrides(trusted, [.. restrictions], limits, sources);
        const string exactProcessKey = "tools:runProcess:NumberOfExactToolInvocationsPerTurn";
        const string exactRuntimeKey = "tools:runtime:byTool:run_process:NumberOfExactToolInvocationsPerTurn";
        var exactProcessLimit = limits.GetValueOrDefault(exactRuntimeKey, limits[exactProcessKey]);
        foreach (var source in restrictions)
        {
            if (source.Values.TryGetValue(exactProcessKey, out var enforcedLimit))
            {
                exactProcessLimit = Math.Min(exactProcessLimit, int.Parse(enforcedLimit.ToString(), CultureInfo.InvariantCulture));
            }
        }

        limits[exactRuntimeKey] = exactProcessLimit;
        var assemblies = ResolveScriptAssemblies(trusted, restrictions);

        ImmutableArray<string> ResolveList(string key, string[]? defaults, bool pathsAreRoots = false)
        {
            // Select the last trusted whole-list value before applying any restrictions.
            var value = defaults;
            foreach (var source in trusted)
            {
                if (ReadList(source, key) is { } configured)
                {
                    value = configured;
                }
            }

            // Normalize root lists before comparing them with enforced filters.
            if (pathsAreRoots && value is not null)
            {
                value = NormalizeRoots(value, repository);
            }

            // Intersect each restriction and report rejected attempts to widen authority.
            foreach (var source in restrictions)
            {
                if (ReadList(source, key) is not { } filter)
                {
                    continue;
                }

                if (pathsAreRoots)
                {
                    filter = NormalizeRoots(filter, repository);
                }

                var next = value is null
                    ? filter
                    : pathsAreRoots
                        ? RepositoryPathPolicy.IntersectRoots(value, filter)
                        : [.. value.Intersect(filter, StringComparer.OrdinalIgnoreCase)];
                if (filter.Any(item => pathsAreRoots
                    ? !next.Any(root => RepositoryPathPolicy.PathsEqual(root, item))
                    : !next.Contains(item, StringComparer.OrdinalIgnoreCase)))
                {
                    diagnostics.Add($"PolicyWideningRejected: {key}, {source.Kind} '{source.Location}', generation {generation}: only the intersection is effective. Review the filter or deliberately configure the trusted user policy.");
                }

                value = next;
            }

            // Canonicalize the final list while preserving the unrestricted sentinel.
            return value is null
                ? default
                : pathsAreRoots
                    ? [.. RepositoryPathPolicy.DistinctRoots(value).Order(StringComparer.Ordinal)]
                    : [.. value.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        }

        ImmutableArray<string> Union(string key, StringComparer comparer)
        {
            string[] defaults = [];
            foreach (var source in trusted)
            {
                defaults = ReadList(source, key) ?? defaults;
            }

            return
            [
                .. defaults.Concat(restrictions.SelectMany(source => ReadList(source, key) ?? []))
                    .Distinct(comparer).Order(comparer),
            ];
        }

        // Resolve executable grants and require literal bare executable or script names.
        var executables = ResolveList("tools:allowedExecutables", [OperatingSystem.IsWindows() ? "powershell" : "bash", "dotnet", "git"]);
        if (executables.Any(name => name.IndexOfAny(['/', '\\', '*', '?', ':']) >= 0
            || name.Any(char.IsControl)
            || (name.Any(char.IsWhiteSpace) && Path.GetExtension(name).ToLowerInvariant() is not (".ps1" or ".sh"))))
        {
            throw new InvalidDataException("PolicyValueInvalid: tools:allowedExecutables requires exact bare executable names; correct the indicated policy input.");
        }

        // Load trusted execution preferences and mutation defaults before enforcing restrictions.
        var requireShellApproval = true;
        var alwaysAskForUncoveredCommands = true;
        const string uncoveredCommandsKey = "tools:runProcess:alwaysAskForUncoveredCommands";
        var parallelEnabled = true;

        var mutationCeiling = MutationApprovalPolicy.AlwaysTrustRepo;
        var mutationDefault = MutationApprovalPolicy.ReviewAll;
        var hasExplicitMutationCeiling = false;
        var threshold = 500;
        foreach (var source in trusted)
        {
            if (source.Values.TryGetValue("tools:parallel:enabled", out var parallel))
            {
                parallelEnabled = ReadBoolean(parallel, source, "tools:parallel:enabled");
            }

            if (source.Values.TryGetValue("tools:runProcess:requireApproval", out var approval))
            {
                requireShellApproval = ReadBoolean(approval, source, "tools:runProcess:requireApproval");
            }

            if (source.Values.TryGetValue(uncoveredCommandsKey, out var uncovered))
            {
                alwaysAskForUncoveredCommands = ReadBoolean(uncovered, source, uncoveredCommandsKey);
            }

            if (source.Values.TryGetValue("mutation:approvalPolicy", out var mode))
            {
                if (mode.ValueKind != JsonValueKind.String || !Enum.TryParse(mode.GetString(), true, out mutationDefault)
                    || !Enum.IsDefined(mutationDefault))
                {
                    throw Invalid(source, "mutation:approvalPolicy");
                }

                if (mutationDefault is MutationApprovalPolicy.TrustPlan or MutationApprovalPolicy.TrustSession)
                {
                    mutationDefault = MutationApprovalPolicy.ReviewAll;
                }

                if (source.Kind == "Environment")
                {
                    mutationCeiling = RestrictMutation(mutationCeiling, mutationDefault);
                    hasExplicitMutationCeiling = true;
                }
            }

            threshold = ReadThreshold(source, threshold);
        }

        // Enforced settings can only narrow mutation, parallelism, and approval behavior.
        foreach (var source in restrictions)
        {
            if (source.Values.TryGetValue("mutation:approvalPolicy", out var mode))
            {
                if (mode.ValueKind != JsonValueKind.String || !Enum.TryParse<MutationApprovalPolicy>(mode.GetString(), true, out var restriction) || !Enum.IsDefined(restriction))
                {
                    throw Invalid(source, "mutation:approvalPolicy");
                }

                mutationCeiling = RestrictMutation(mutationCeiling, restriction);
                hasExplicitMutationCeiling = true;
            }

            if (source.Values.TryGetValue("tools:parallel:enabled", out var parallel))
            {
                parallelEnabled &= ReadBoolean(parallel, source, "tools:parallel:enabled");
            }

            if (source.Values.TryGetValue("tools:runProcess:requireApproval", out var approval))
            {
                requireShellApproval |= ReadBoolean(approval, source, "tools:runProcess:requireApproval");
            }

            if (source.Values.TryGetValue(uncoveredCommandsKey, out var uncovered))
            {
                alwaysAskForUncoveredCommands &= ReadBoolean(uncovered, source, uncoveredCommandsKey);
            }

            threshold = Math.Min(threshold, ReadThreshold(source, threshold));
        }

        // Static preauthorization and mandatory outbound restrictions are deliberately separate.
        string[] hosts = [];
        foreach (var source in trusted)
        {
            hosts = ReadList(source, "tools:allowedNetworkHosts") ?? hosts;
        }

        string[]? hostFilter = null;
        foreach (var source in restrictions)
        {
            if (ReadList(source, "tools:allowedNetworkHosts") is { } filter)
            {
                hostFilter = hostFilter is null ? filter : [.. hostFilter.Intersect(filter, StringComparer.OrdinalIgnoreCase)];
            }
        }

        if (hosts.Concat(hostFilter ?? []).Any(host => Uri.CheckHostName(host) == UriHostNameType.Unknown))
        {
            throw new InvalidDataException("PolicyValueInvalid: tools:allowedNetworkHosts requires exact hostnames, without URL paths or wildcard grants.");
        }

        // Resolve editable roots and default to mandatory mutation review without an explicit ceiling.
        var editableRoots = ResolveList("editableRoots", ["."], pathsAreRoots: true);
        if (!hasExplicitMutationCeiling)
        {
            mutationCeiling = MutationApprovalPolicy.ReviewAll;
        }

        // Compile command policy only from machine and user documents for the active platform.
        const string commandKey = "tools:runProcess:commandPolicy";
        if (projectSources.Any(source => source.Values.ContainsKey(commandKey) || source.Values.ContainsKey(uncoveredCommandsKey))
            || trusted.Any(source => source.Kind is not ("Machine" or "User")
                && (source.Values.ContainsKey(commandKey) || source.Values.ContainsKey(uncoveredCommandsKey))))
        {
            throw new InvalidDataException("Command policy and uncovered-command approval accept machine and user sources only.");
        }

        var commandDefaults = Threadsmith.Policies.Commands.ShippedCommandPolicy.CreateDefaults();
        var commandMachine = ReadCommandDocument(trusted.Single(source => source.Kind == "Machine"));
        var commandUser = ReadCommandDocument(trusted.Single(source => source.Kind == "User"));
        var platform = OperatingSystem.IsWindows()
            ? Threadsmith.Policies.Contracts.CommandPolicyNames.Windows
            : OperatingSystem.IsMacOS()
                ? Threadsmith.Policies.Contracts.CommandPolicyNames.MacOS
                : Threadsmith.Policies.Contracts.CommandPolicyNames.Linux;
        var commandPolicies = Threadsmith.Policies.Evaluation.PolicyCompiler.CompileAll(commandDefaults, commandMachine, commandUser)
            .Values.Where(snapshot => snapshot.Platform == platform)
            .Select(snapshot => snapshot with
            {
                AlwaysAskForUncoveredCommands = alwaysAskForUncoveredCommands,
                Fingerprint = Threadsmith.Policies.Configuration.PolicyJson.Fingerprint(new { snapshot.Fingerprint, alwaysAskForUncoveredCommands }),
            }).ToImmutableDictionary(snapshot => snapshot.Shell, StringComparer.Ordinal);

        // Materialize a detached host-owned policy with its sources and protected control paths.
        var policy = new EffectiveSessionPolicy
        {
            BindingId = bindingId,
            Generation = generation,
            RepositoryPath = repository,
            Fingerprint = string.Empty,
            StartupAuthorityFingerprint = CaptureStartupAuthority(paths, projectSources, launchSource),
            CommandPolicies = commandPolicies,
            AllowedExecutables = executables,
            AllowedTools = ResolveList("tools:allow", null),
            DeniedTools = Union("tools:deny", StringComparer.OrdinalIgnoreCase),
            ReviewTools = Union("tools:requireApproval", StringComparer.OrdinalIgnoreCase),
            WriteFolders = ResolveList("tools:writeFile:allowedFolders", [".inbox"], pathsAreRoots: true),
            ReadFolders = ResolveList("tools:readFile:allowedFolders", [], pathsAreRoots: true),
            EditableRoots = editableRoots,
            MutationRoots = [repository],
            ProhibitedPaths = Union("prohibitedPaths", StringComparer.Ordinal),
            AllowedNetworkHosts = [.. hosts.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)],
            NetworkHostRestriction = hostFilter is null ? default : [.. hostFilter.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)],
            RequireShellApproval = requireShellApproval,
            ParallelToolsEnabled = parallelEnabled,
            MutationCeiling = mutationCeiling,
            HasExplicitMutationCeiling = hasExplicitMutationCeiling,
            MutationDefault = mutationDefault,
            LargeDiffThreshold = threshold,
            ResourceLimits = limits.ToImmutable(),
            ToolTimeouts = ResolveToolTimeouts(trusted, [.. restrictions]),
            ScriptAssemblies = [.. assemblies.Order(StringComparer.OrdinalIgnoreCase)],
            ControlPaths =
            [
                paths.MachineConfiguration, paths.UserConfiguration, paths.RepositoryConfiguration,
                paths.SessionConfiguration, paths.UserProviderCatalog, paths.RepositoryProviderCatalog,
                Path.Combine(paths.RepositoryConfigurationDirectory, "extensions.json"),
                paths.SecretsConfiguration, paths.UserSecretsConfiguration,
                Path.Combine(Path.GetDirectoryName(paths.UserConfiguration) ?? repository, "mcp-tool-approvals.json"),
                Path.Combine(Path.GetDirectoryName(paths.UserConfiguration) ?? repository, "skill-policy.json"),
                Path.Combine(Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.UserProfile), ".threadsmith", "agent-policy.json"),
                Path.Combine(Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Threadsmith", "outbound-consent.json"),
                Path.Combine(Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Threadsmith", "repository-facts.db"),
                Path.Combine(Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Threadsmith", "repository-facts.db-wal"),
                Path.Combine(Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Threadsmith", "repository-facts.db-shm"),
                Path.Combine(Threadsmith.Core.HostStoragePaths.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Threadsmith", "repository-facts.db-journal"),
            ],
            ControlDirectories =
            [
                new RepositoryPermissionStore(paths.UserConfiguration).DirectoryPath,
                Path.Combine(AppContext.BaseDirectory, "repositories"),
            ],
            Sources = [.. sources],
            Diagnostics = [.. diagnostics.Distinct(StringComparer.Ordinal)],
        };

        // Fingerprint the canonical authority inputs before returning the validated candidate.
        var normalized = string.Join('\n', new[]
        {
            repository, string.Join('|', policy.AllowedExecutables),
            policy.StartupAuthorityFingerprint,
            string.Join('|', policy.CommandPolicies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value.Fingerprint + Threadsmith.Policies.Configuration.PolicyJson.Fingerprint(pair.Value.AlwaysAllow))),
            policy.AllowedTools.IsDefault ? "unrestricted" : string.Join('|', policy.AllowedTools),
            string.Join('|', policy.DeniedTools), string.Join('|', policy.ReviewTools),
            string.Join('|', policy.ReadFolders), string.Join('|', policy.WriteFolders), string.Join('|', policy.EditableRoots), string.Join('|', policy.MutationRoots),
            string.Join('|', policy.ProhibitedPaths), string.Join('|', policy.AllowedNetworkHosts),
            policy.NetworkHostRestriction.IsDefault ? "unrestricted" : string.Join('|', policy.NetworkHostRestriction),
            requireShellApproval.ToString(), parallelEnabled.ToString(), mutationCeiling.ToString(), mutationDefault.ToString(), hasExplicitMutationCeiling.ToString(), threshold.ToString(CultureInfo.InvariantCulture),
            localPermissions.Revision.ToString(CultureInfo.InvariantCulture),
            string.Join('|', policy.ScriptAssemblies),
            JsonSerializer.Serialize(new
            {
                policy.ToolTimeouts.Default,
                ByTool = policy.ToolTimeouts.ByTool.OrderBy(pair => pair.Key, StringComparer.Ordinal),
                policy.ToolTimeouts.Maximum,
                MaximumByTool = policy.ToolTimeouts.MaximumByTool.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            }),
            string.Join('|', policy.ResourceLimits.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value.ToString(CultureInfo.InvariantCulture))),
        });
        _ = WebFetchOptions.FromPolicy(policy);
        return policy with { Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))) };
    }

    private static string[] ResolveScriptAssemblies(Source[] trusted, List<Source> restrictions)
    {
        // Resolve the trusted assembly merge/override mode and configured assembly names.
        const string actionKey = "tools:config:csharp_script:assembly_config_action";
        var action = PermissionConfiguration.ToolsConfigCsharpScriptSettings.DefaultAssemblyConfigAction;
        string[]? configured = null;
        foreach (var source in trusted)
        {
            if (source.Values.TryGetValue(actionKey, out var node))
            {
                var value = node.ValueKind == JsonValueKind.String ? node.GetString() : null;
                action = value is "merge" or "override" ? value : throw Invalid(source, actionKey);
            }

            configured = ReadAssemblies(source) ?? configured;
        }

        // Restrictions may intersect assembly names but cannot change the trusted merge mode.
        var assemblies = PermissionConfiguration.ToolsConfigCsharpScriptSettings.ResolveAllowedAssemblies(configured, action);
        foreach (var source in restrictions)
        {
            if (source.Values.ContainsKey(actionKey))
            {
                throw Invalid(source, actionKey);
            }

            if (ReadAssemblies(source) is { } filter)
            {
                assemblies = [.. assemblies.Intersect(filter, StringComparer.OrdinalIgnoreCase)];
            }
        }

        return assemblies;

        static string[]? ReadAssemblies(Source source)
        {
            const string key = "tools:config:csharp_script:allowed_assemblies";
            if (!source.Values.TryGetValue(key, out var node))
            {
                return null;
            }

            if (node.ValueKind != JsonValueKind.String || node.GetString() is not { } value
                || value.IndexOfAny(['*', '?', '/', '\\', ':']) >= 0)
            {
                throw Invalid(source, key);
            }

            return value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }
    }

    private static Threadsmith.Policies.Contracts.PolicyDocument? ReadCommandDocument(Source source)
    {
        return source.Values.TryGetValue("tools:runProcess:commandPolicy", out var document)
            ? Threadsmith.Policies.Configuration.PolicyJson.Parse(document.GetRawText())
            : null;
    }

    private static string CaptureStartupAuthority(ConfigurationPaths paths, Source[] restrictions, IConfigurationSource? launchSource)
    {
        // Existing MCP, hook, skill, provider and secret adapters retain their own validators
        // and live revocation stores. Their immutable definitions are rebuilt only at restart.
        var trusted = BuildTrusted(paths, launchSource: launchSource);
        using var lifetime = trusted as IDisposable;
        var keys = ConfigurationPermissionCatalog.Properties.Where(property => property.StartupBound).Select(property => property.Path).ToArray();
        var entries = trusted.AsEnumerable()
            .Where(pair => keys.Any(key => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
                || pair.Key.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new KeyValuePair<string, string?>(pair.Key.ToUpperInvariant(), pair.Value)).ToArray();

        // The registry captures ordinary preferences separately from machine enforcement.
        // An enforced byTool array must not hide changes to those startup-bound values.
        var runtimePreferences = BuildTrusted(paths, includeEnforced: false, launchSource: launchSource);
        using var runtimePreferencesLifetime = runtimePreferences as IDisposable;
        var runtimeEntries = runtimePreferences.AsEnumerable()
            .Where(pair => pair.Key.StartsWith("tools:runtime:", StringComparison.OrdinalIgnoreCase)
                || pair.Key.Equals("tools:runProcess:NumberOfExactToolInvocationsPerTurn", StringComparison.OrdinalIgnoreCase))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new KeyValuePair<string, string?>(pair.Key.ToUpperInvariant(), pair.Value)).ToArray();
        var requests = restrictions.Select(source => source.Values.TryGetValue("hooks:repositoryHandlers", out var handlers)
            ? JsonSerializer.Serialize(Normalize(handlers))
            : string.Empty).ToArray();
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { entries, runtimeEntries, requests })));

        static object Normalize(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.Object => node.EnumerateObject().OrderBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(property => property.Name.ToUpperInvariant(), property => Normalize(property.Value), StringComparer.Ordinal),
            JsonValueKind.Array => node.EnumerateArray().Select(Normalize).ToArray(),
            _ => node,
        };
    }

    private static Source ReadFile(string path, string kind, List<PolicyInputSource> provenance, long maximumBytes = TrustedConfigurationMaximumBytes)
    {
        // Use the common bounded reader and validate permissions against the source's ownership scope.
        var values = ConfigurationDocument.Read(path, maximumBytes).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var allowedSource = kind == "Machine" ? PermissionConfigurationSources.Machine : PermissionConfigurationSources.User;
        if (kind is "Machine" or "User" && values.Keys.Any(key => !ConfigurationPermissionCatalog.Allows(key, allowedSource)))
        {
            throw new InvalidDataException($"Configuration '{path}' contains a permission property forbidden in {kind} scope.");
        }

        // Preserve the origin of each declared permission alongside the parsed values.
        foreach (var key in ConfigurationPermissionCatalog.Paths.Where(values.ContainsKey))
        {
            provenance.Add(new PolicyInputSource(key, kind, path));
        }

        return new Source(kind, path, values);
    }

    private static Source[] ReadTrustedSources(ConfigurationPaths paths, List<PolicyInputSource> provenance, IConfiguration launch)
    {
        // Record user-owned repository permissions before assembling the trusted precedence chain.
        var store = new RepositoryPermissionStore(paths.UserConfiguration);
        var local = store.Read(paths.RepositoryRoot);
        foreach (var key in ConfigurationPermissionCatalog.Paths.Where(local.Settings.ContainsKey))
        {
            provenance.Add(new(key, "UserRepository", store.GetPath(paths.RepositoryRoot)));
        }

        // Keep file, repository-specific, and launch sources distinct for later policy resolution.
        return
        [
            ReadFile(paths.MachineConfiguration, "Machine", provenance),
            ReadFile(paths.UserConfiguration, "User", provenance),
            new Source("UserRepository", store.GetPath(paths.RepositoryRoot), local.Settings.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)),
            ReadEnvironment(provenance, launch),
        ];
    }

    private static bool IsRestriction(Source source) => source.Kind == "Enforced";

    private static MutationApprovalPolicy RestrictMutation(MutationApprovalPolicy left, MutationApprovalPolicy right) =>
        left is MutationApprovalPolicy.ReviewAll or MutationApprovalPolicy.TrustPlan or MutationApprovalPolicy.TrustSession || right is MutationApprovalPolicy.ReviewAll or MutationApprovalPolicy.TrustPlan or MutationApprovalPolicy.TrustSession
            ? MutationApprovalPolicy.ReviewAll
            : left == MutationApprovalPolicy.ReviewRisky || right == MutationApprovalPolicy.ReviewRisky
                ? MutationApprovalPolicy.ReviewRisky
                : MutationApprovalPolicy.AlwaysTrustRepo;

    private static IConfigurationRoot ReadLaunchConfiguration(IConfigurationSource? launchSource) =>
        new ConfigurationBuilder().Add(launchSource ?? new NonSecretEnvironmentVariablesConfigurationSource("THREADSMITH_")).Build();

    private static Source ReadEnvironment(List<PolicyInputSource> provenance, IConfiguration configuration)
    {
        // Only these exact existing launch inputs are authority; arbitrary new environment keys are not grants.
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var runtimeOverrides = configuration.GetSection("tools:runtime:byTool").GetChildren().ToArray();
        if (runtimeOverrides.Length > 0)
        {
            values["tools:runtime:byTool"] = JsonSerializer.SerializeToElement(runtimeOverrides.Select(item =>
                item.GetChildren().ToDictionary(field => field.Key, field => field.Value, StringComparer.OrdinalIgnoreCase)).ToArray());
            provenance.Add(new PolicyInputSource("tools:runtime:byTool", "Environment", "THREADSMITH_ launch environment"));
        }

        // Parse only declared launch keys and validate indexed-list versus scalar shapes.
        foreach (var key in ListKeys.Concat(ScalarKeys).Concat(ResourceDefaults.Keys).Concat(TimeoutMappings.Select(mapping => mapping.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var section = configuration.GetSection(key);
            var children = section.GetChildren().ToArray();
            if (children.Length > 0)
            {
                if (!ListKeys.Contains(key) || children.Any(child => !int.TryParse(child.Key, out _)))
                {
                    throw new InvalidDataException($"PolicyValueInvalid: environment '{key}' must use indexed list entries.");
                }

                values[key] = JsonSerializer.SerializeToElement(children.Select(child => child.Value).ToArray());
            }
            else if (section.Value is { } scalar)
            {
                values[key] = BooleanKeys.Contains(key, StringComparer.OrdinalIgnoreCase) && bool.TryParse(scalar, out var boolean)
                    ? JsonSerializer.SerializeToElement(boolean)
                    : JsonSerializer.SerializeToElement(scalar);
            }
            else
            {
                continue;
            }

            // Reject launch-forbidden permissions before recording their provenance.
            if (!ConfigurationPermissionCatalog.Allows(key, PermissionConfigurationSources.Launch))
            {
                throw new InvalidDataException($"Permission '{key}' cannot be defined by the launch environment.");
            }

            provenance.Add(new PolicyInputSource(key, "Environment", "THREADSMITH_ launch environment"));
        }

        return new Source("Environment", "THREADSMITH_ launch environment", values);
    }

    private static string[]? ReadList(Source source, string key)
    {
        if (!source.Values.TryGetValue(key, out var node))
        {
            return null;
        }

        if (node.ValueKind != JsonValueKind.Array || node.EnumerateArray().Any(item =>
            item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())
            || (item.GetString() ?? string.Empty).Any(char.IsControl)))
        {
            throw Invalid(source, key);
        }

        return [.. node.EnumerateArray().Select(item => item.GetString() ?? string.Empty)];
    }

    private static bool ReadBoolean(JsonElement value, Source source, string key) =>
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Invalid(source, key);

    private static int ReadThreshold(Source source, int fallback)
    {
        const string key = "mutation:largeDiffThreshold";
        if (!source.Values.TryGetValue(key, out var value))
        {
            return fallback;
        }

        return int.TryParse(value.ToString(), CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw Invalid(source, key);
    }

    private static InvalidDataException Invalid(Source source, string key) =>
        new($"PolicyValueInvalid: {key}, {source.Kind} '{source.Location}': invalid authority input; correct this setting before opening the repository.");

    private static int Narrow(int ceiling, int restriction) => ceiling == -1 ? restriction : restriction == -1 ? ceiling : Math.Min(ceiling, restriction);

    private static void ResolveRuntimeOverrides(Source[] trusted, Source[] restrictions, ImmutableDictionary<string, int>.Builder limits, List<PolicyInputSource> provenance)
    {
        // Process whole per-tool override arrays in source order while retaining enforced ceilings.
        const string key = "tools:runtime:byTool";
        foreach (var source in trusted.Concat(restrictions))
        {
            if (!source.Values.TryGetValue(key, out var array))
            {
                continue;
            }

            if (array.ValueKind != JsonValueKind.Array)
            {
                throw Invalid(source, key);
            }

            // A new trusted array replaces earlier exceptions; enforcement never clears them.
            var isRestriction = IsRestriction(source);
            if (!isRestriction)
            {
                foreach (var previous in limits.Keys.Where(name => name.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    limits.Remove(previous);
                }
            }

            // Validate unique tool identities before applying each bounded override field.
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid(source, key);
                }

                var fields = item.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase);
                if (!fields.TryGetValue("toolId", out var id) || id.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(id.GetString()) || !ids.Add(id.GetString() ?? string.Empty))
                {
                    throw Invalid(source, key);
                }

                foreach (var (name, value) in fields.Where(field => !field.Key.Equals("toolId", StringComparison.OrdinalIgnoreCase)))
                {
                    var defaultKey = "tools:runtime:defaults:" + name;
                    var exactInvocations = name.Equals("NumberOfExactToolInvocationsPerTurn", StringComparison.OrdinalIgnoreCase);
                    if ((!exactInvocations && !ResourceDefaults.ContainsKey(defaultKey))
                        || !int.TryParse(value.ToString(), CultureInfo.InvariantCulture, out var parsed)
                        || (exactInvocations ? parsed < 0 : parsed <= 0 && !(parsed == -1 && name.Equals("timeoutMilliseconds", StringComparison.OrdinalIgnoreCase))))
                    {
                        throw Invalid(source, key);
                    }

                    var specific = key + ":" + id.GetString() + ":" + name;
                    limits[specific] = isRestriction
                        ? Narrow(limits.GetValueOrDefault(specific, exactInvocations ? int.MaxValue : limits[defaultKey]), parsed)
                        : parsed;
                }
            }

            provenance.Add(new PolicyInputSource(key, source.Kind, source.Location));
        }

        // Repository-wide limits also narrow trusted per-tool exceptions.
        foreach (var source in restrictions)
        {
            foreach (var specific in limits.Keys.Where(name => name.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                var defaultKey = "tools:runtime:defaults:" + specific[(specific.LastIndexOf(':') + 1)..];
                if (source.Values.ContainsKey(defaultKey))
                {
                    limits[specific] = Narrow(limits[specific], limits[defaultKey]);
                }
            }
        }
    }

    private static ToolTimeoutPolicy ResolveToolTimeouts(Source[] trusted, Source[] restrictions)
    {
        // Keep preferred timeouts separate from enforced maximums and explicit per-tool overrides.
        var preferences = ImmutableDictionary.CreateBuilder<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var overrides = ImmutableDictionary.CreateBuilder<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var maximums = ImmutableDictionary.CreateBuilder<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        TimeSpan? fallback = null;
        TimeSpan? maximum = null;

        // Resolve the default, legacy tool-specific mappings, and runtime exceptions by source order.
        foreach (var source in trusted.Concat(restrictions))
        {
            var enforced = IsRestriction(source);
            if (ReadTimeout(source, "tools:runtime:defaults:timeoutMilliseconds", false) is { } value)
            {
                if (enforced)
                {
                    maximum = NarrowTimeout(maximum, value);
                }
                else
                {
                    fallback = value;
                }
            }

            // Map legacy timeout settings to their affected tool identities.
            foreach (var mapping in TimeoutMappings)
            {
                if (ReadTimeout(source, mapping.Key, mapping.Seconds) is not { } timeout)
                {
                    continue;
                }

                foreach (var toolId in mapping.Tools)
                {
                    if (enforced)
                    {
                        maximums[toolId] = NarrowTimeout(maximums.TryGetValue(toolId, out var prior) ? prior : null, timeout);
                    }
                    else
                    {
                        preferences[toolId] = timeout;
                    }
                }
            }

            // Replace trusted runtime timeout exceptions while retaining enforced maximums.
            if (!source.Values.TryGetValue("tools:runtime:byTool", out var array))
            {
                continue;
            }

            if (!enforced)
            {
                overrides.Clear();
            }

            // Shape and numeric values were validated by ResolveRuntimeOverrides.
            foreach (var item in array.EnumerateArray())
            {
                var fields = item.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase);
                if (!fields.TryGetValue("timeoutMilliseconds", out var timeoutNode))
                {
                    continue;
                }

                var id = fields["toolId"].GetString() ?? throw Invalid(source, "tools:runtime:byTool");
                var timeout = TimeSpan.FromMilliseconds(int.Parse(timeoutNode.ToString(), CultureInfo.InvariantCulture));
                if (enforced)
                {
                    maximums[id] = NarrowTimeout(maximums.TryGetValue(id, out var prior) ? prior : null, timeout);
                }
                else
                {
                    overrides[id] = timeout;
                }
            }
        }

        // Explicit runtime exceptions take precedence over legacy timeout preferences.
        foreach (var pair in overrides)
        {
            preferences[pair.Key] = pair.Value;
        }

        return new ToolTimeoutPolicy { Default = fallback, ByTool = preferences.ToImmutable(), Maximum = maximum, MaximumByTool = maximums.ToImmutable() };
    }

    private static TimeSpan? ReadTimeout(Source source, string key, bool seconds)
    {
        // Treat an absent value as no preference and reject invalid configured durations.
        if (!source.Values.TryGetValue(key, out var node))
        {
            return null;
        }

        if (!int.TryParse(node.ToString(), CultureInfo.InvariantCulture, out var value)
            || (value <= 0 && !(value == -1 && key.StartsWith("tools:runtime:", StringComparison.OrdinalIgnoreCase))))
        {
            throw Invalid(source, key);
        }

        // Convert the declared units and enforce the supported timer range.
        var timeout = seconds ? TimeSpan.FromSeconds(value) : TimeSpan.FromMilliseconds(value);
        return timeout.TotalMilliseconds <= uint.MaxValue - 1L ? timeout : throw Invalid(source, key);
    }

    private static TimeSpan NarrowTimeout(TimeSpan? prior, TimeSpan next) =>
        prior is null || prior == Timeout.InfiniteTimeSpan
            ? next
            : next == Timeout.InfiniteTimeSpan || prior < next
                ? prior.Value
                : next;

    private static string[] NormalizeRoots(string[] values, string repository) =>
    [
        .. values.Select(value =>
        {
            if (value.IndexOfAny(['*', '?']) >= 0 || (Path.IsPathRooted(value) && !Path.IsPathFullyQualified(value)))
            {
                throw new InvalidDataException("PolicyValueInvalid: policy roots require literal repository-relative or fully qualified paths.");
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, repository));
        }),
    ];

    private sealed record Source(string Kind, string Location, Dictionary<string, JsonElement> Values);
}
