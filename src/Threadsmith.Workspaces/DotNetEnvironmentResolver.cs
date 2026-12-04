namespace Threadsmith.Workspaces;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;

/// <summary>Resolves the installed dotnet host and SDK selected for a repository.</summary>
public sealed class DotNetEnvironmentResolver
{
    /// <summary>Resolves safe environment facts without evaluating repository projects.</summary>
    /// <param name="repositoryPath">Normalized repository root.</param>
    /// <param name="configuration">Build configuration.</param>
    /// <param name="platform">Build platform.</param>
    /// <param name="allowRepositorySdkResolution">Whether dotnet may resolve the SDK from the repository directory.</param>
    /// <param name="limits">Resource limits for process capture.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Resolved environment facts, or <see langword="null"/> when dotnet is unavailable.</returns>
    public static async Task<MsBuildEnvironmentSnapshot?> ResolveAsync(
        string repositoryPath,
        string configuration,
        string platform,
        bool allowRepositorySdkResolution,
        WorkspaceResourceLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);

        // Locate the installed host, preferring DOTNET_ROOT over PATH.
        var executableName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? dotNetPath = null;
        var dotNetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotNetRoot))
        {
            var rootedCandidate = Path.Combine(dotNetRoot, executableName);
            if (File.Exists(rootedCandidate))
            {
                dotNetPath = Path.GetFullPath(rootedCandidate);
            }
        }

        if (dotNetPath is null)
        {
            var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory.Trim(), executableName);
                if (File.Exists(candidate))
                {
                    dotNetPath = Path.GetFullPath(candidate);
                    break;
                }
            }
        }

        if (dotNetPath is null)
        {
            return null;
        }

        // Inspect the nearest SDK configuration without evaluating repository projects.
        string? globalJsonPath = null;
        for (var directory = new DirectoryInfo(repositoryPath); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "global.json");
            if (File.Exists(candidate))
            {
                globalJsonPath = candidate;
                break;
            }
        }

        var hostDirectory = Path.GetDirectoryName(dotNetPath);
        if (hostDirectory is null)
        {
            return null;
        }

        string? configuredSdkVersion = null;
        if (globalJsonPath is not null && new FileInfo(globalJsonPath).Length <= (limits ?? new()).MaximumSdkConfigurationBytes)
        {
            await using var globalJsonStream = new FileStream(
                globalJsonPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var globalJson = await JsonDocument.ParseAsync(
                globalJsonStream,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                },
                cancellationToken);
            if (globalJson.RootElement.TryGetProperty("sdk", out var sdk)
                && sdk.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.String)
            {
                configuredSdkVersion = version.GetString();
            }
        }

        // Select SDK facts according to whether repository-directed resolution is permitted.
        var versionWorkingDirectory = allowRepositorySdkResolution
            ? repositoryPath
            : hostDirectory;
        var versionResult = await RunDotNetAsync(
            dotNetPath,
            versionWorkingDirectory,
            ["--version"],
            limits?.MaximumProcessOutputCharacters ?? new WorkspaceResourceLimits().MaximumProcessOutputCharacters,
            cancellationToken);
        var sdkVersion = versionResult.StandardOutput.Trim();
        if (!allowRepositorySdkResolution
            && !string.IsNullOrWhiteSpace(configuredSdkVersion)
            && Directory.Exists(Path.Combine(hostDirectory, "sdk", configuredSdkVersion)))
        {
            sdkVersion = configuredSdkVersion;
        }

        if (versionResult.ExitCode != 0 || string.IsNullOrWhiteSpace(sdkVersion))
        {
            return null;
        }

        var sdkBasePath = Path.Combine(hostDirectory, "sdk", sdkVersion);
        if (!Directory.Exists(sdkBasePath))
        {
            sdkBasePath = null;
        }

        var msBuildPath = sdkBasePath is null
            ? null
            : Path.Combine(sdkBasePath, "MSBuild.dll");
        if (msBuildPath is not null && !File.Exists(msBuildPath))
        {
            msBuildPath = null;
        }

        var relevantEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_MULTILEVEL_LOOKUP", "MSBuildSDKsPath" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                relevantEnvironment[name] = value;
            }
        }

        return new MsBuildEnvironmentSnapshot(
            dotNetPath,
            sdkVersion,
            sdkBasePath,
            msBuildPath,
            globalJsonPath,
            configuration,
            platform,
            RepositoryRestoreState.NotAttempted,
            relevantEnvironment);
    }

    /// <summary>Runs an explicitly trusted restore and records its outcome.</summary>
    public static async Task<MsBuildEnvironmentSnapshot> RestoreAsync(
        MsBuildEnvironmentSnapshot environment,
        string repositoryPath,
        string solutionPath,
        WorkspaceResourceLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(solutionPath);
        var result = await RunDotNetAsync(
            environment.DotNetPath,
            repositoryPath,
            ["restore", solutionPath, "--nologo"],
            limits?.MaximumProcessOutputCharacters ?? new WorkspaceResourceLimits().MaximumProcessOutputCharacters,
            cancellationToken);
        return environment with
        {
            RestoreState = result.ExitCode == 0
                ? RepositoryRestoreState.Succeeded
                : RepositoryRestoreState.Failed,
        };
    }

    private static async Task<DotNetProcessResult> RunDotNetAsync(
        string dotNetPath,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        int maximumCapturedCharacters,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = dotNetPath,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (!process.Start())
        {
            return new DotNetProcessResult(-1, string.Empty, "The dotnet process did not start.");
        }

        // Drain both pipes concurrently, terminating the process tree if the wait is cancelled.
        var standardOutput = ReadBoundedAsync(process.StandardOutput, maximumCapturedCharacters);
        var standardError = ReadBoundedAsync(process.StandardError, maximumCapturedCharacters);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await Task.WhenAll(standardOutput, standardError);
            throw;
        }

        var captured = await Task.WhenAll(standardOutput, standardError);
        return new DotNetProcessResult(
            process.ExitCode,
            captured[0],
            captured[1]);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maximumCapturedCharacters)
    {
        var retained = new StringBuilder(Math.Min(maximumCapturedCharacters, 4096));
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer);
            if (count == 0)
            {
                break;
            }

            var remaining = maximumCapturedCharacters - retained.Length;
            if (remaining > 0)
            {
                retained.Append(buffer, 0, Math.Min(count, remaining));
            }
        }

        return retained.ToString();
    }

    private sealed record DotNetProcessResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);
}
