namespace Threadsmith.Context;

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Threadsmith.Core;

/// <summary>Immutable safe metadata for one loaded deployed prompt asset.</summary>
public sealed record LoadedPromptAssetMetadata
{
    /// <summary>Gets the flat deployed filename.</summary>
    public required string FileName { get; init; }

    /// <summary>Gets the exact UTF-8 byte count.</summary>
    public long Bytes { get; init; }

    /// <summary>Gets the SHA-256 digest prefixed with <c>sha256:</c>.</summary>
    public required string Digest { get; init; }
}

/// <summary>Immutable host-owned bounds for loading deployed prompt assets.</summary>
public sealed record DeployedPromptLoadLimits
{
    /// <summary>Initializes a new instance of the <see cref="DeployedPromptLoadLimits"/> class.</summary>
    public DeployedPromptLoadLimits(int maximumFileBytes = 128 * 1024, int maximumCatalogBytes = 4 * 1024 * 1024)
    {
        if (maximumFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
        }

        if (maximumCatalogBytes <= 0 || maximumCatalogBytes < maximumFileBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumCatalogBytes));
        }

        MaximumFileBytes = maximumFileBytes;
        MaximumCatalogBytes = maximumCatalogBytes;
    }

    /// <summary>Gets the aggregate catalog byte bound.</summary>
    public int MaximumCatalogBytes { get; }

    /// <summary>Gets the per-file byte bound.</summary>
    public int MaximumFileBytes { get; }

    /// <summary>Gets the deployed production limits.</summary>
    public static DeployedPromptLoadLimits Production { get; } = new(
        DeployedPromptLoader.MaximumFileBytes,
        DeployedPromptLoader.MaximumCatalogBytes);
}

/// <summary>Eagerly loads the deployed catalog and repository overrides, and renders captured receiving-model views.</summary>
public sealed class DeployedPromptLoader : IPromptLoader
{
    /// <summary>Maximum UTF-8 bytes accepted from one prompt asset.</summary>
    public const int MaximumFileBytes = 128 * 1024;

    /// <summary>Maximum aggregate UTF-8 bytes accepted from the required prompt catalog.</summary>
    public const int MaximumCatalogBytes = 4 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly IReadOnlyDictionary<string, LoadedPrompt> _prompts;
    private readonly AsyncLocal<ModelBinding?> _binding = new();
    private readonly string _applicationBaseDirectory;
    private readonly DeployedPromptLoadLimits _limits;
    private IReadOnlyDictionary<ModelProfileId, DeployedPromptLoader> _models
        = new ReadOnlyDictionary<ModelProfileId, DeployedPromptLoader>(new Dictionary<ModelProfileId, DeployedPromptLoader>());

    private DeployedPromptLoader? _repository;

    private DeployedPromptLoader(
        IReadOnlyDictionary<string, LoadedPrompt> prompts,
        IReadOnlyList<LoadedPromptAssetMetadata> assets,
        long totalBytes,
        string catalogDigest,
        string applicationBaseDirectory,
        DeployedPromptLoadLimits limits)
    {
        _prompts = prompts;
        Assets = assets;
        TotalBytes = totalBytes;
        CatalogDigest = catalogDigest;
        _applicationBaseDirectory = applicationBaseDirectory;
        _limits = limits;
    }

    /// <summary>Gets safe per-file metadata in deterministic filename order.</summary>
    public IReadOnlyList<LoadedPromptAssetMetadata> Assets { get; }

    /// <summary>Gets the aggregate UTF-8 byte count.</summary>
    public long TotalBytes { get; }

    /// <summary>Gets a digest over the ordered filename and content-digest catalog.</summary>
    public string CatalogDigest { get; }

    /// <inheritdoc />
    public IDisposable BeginModelScope(ModelProfileId? modelProfileId)
    {
        var previous = _binding.Value;
        var catalog = previous?.Catalog ?? Volatile.Read(ref _repository) ?? this;
        var selected = modelProfileId is { } id && catalog._models.TryGetValue(id, out var model)
            ? model : catalog;
        _binding.Value = new ModelBinding(catalog, selected);
        return new ModelScope(_binding, previous);
    }

    /// <inheritdoc />
    public bool HasSameModelPrompts(ModelProfileId? first, ModelProfileId? second)
    {
        var catalog = _binding.Value?.Catalog ?? Volatile.Read(ref _repository) ?? this;
        var firstDigest = first is { } firstId && catalog._models.TryGetValue(firstId, out var firstModel)
            ? firstModel.CatalogDigest : catalog.CatalogDigest;
        var secondDigest = second is { } secondId && catalog._models.TryGetValue(secondId, out var secondModel)
            ? secondModel.CatalogDigest : catalog.CatalogDigest;
        return firstDigest == secondDigest;
    }

    /// <summary>Loads a complete repository override candidate without changing active prompts.</summary>
    public async Task<DeployedPromptLoader> LoadRepositoryAsync(
        string repositoryPath,
        string userConfigurationPath,
        CancellationToken cancellationToken = default)
    {
        var permissionPath = new RepositoryPermissionStore(userConfigurationPath).GetPath(repositoryPath);
        var userRepositoryDirectory = Path.GetDirectoryName(permissionPath)
            ?? throw new InvalidOperationException("The repository permission path has no directory.");
        var repositoryKey = Path.GetFileName(userRepositoryDirectory);
        var userDirectory = Path.GetDirectoryName(Path.GetFullPath(userConfigurationPath))
            ?? throw new InvalidOperationException("The user configuration path has no directory.");
        OverrideRoot[] roots =
        [
            new(Path.Combine(userRepositoryDirectory, "prompts"), userDirectory),
            new(Path.Combine(_applicationBaseDirectory, "repositories", repositoryKey, "prompts"), _applicationBaseDirectory),
        ];
        var availableRoots = new List<OverrideRoot>();
        var modelIds = new HashSet<ModelProfileId>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsOverrideDirectory(root.Path, repositoryPath, root.Boundary))
            {
                continue;
            }

            availableRoots.Add(root);
            foreach (var owner in PromptAssetCatalog.All.Select(asset => asset.Owner).Distinct(StringComparer.Ordinal))
            {
                var modelRoot = Path.Combine(root.Path, owner, "models");
                if (!IsOverrideDirectory(modelRoot, repositoryPath, root.Path))
                {
                    continue;
                }

                foreach (var directory in Directory.EnumerateDirectories(modelRoot))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(directory);
                    if (Guid.TryParseExact(name, "D", out var id) && name == id.ToString("D"))
                    {
                        modelIds.Add(new ModelProfileId(id));
                        if (modelIds.Count > 256)
                        {
                            throw new InvalidOperationException("The repository prompt overrides exceed 256 model folders.");
                        }
                    }
                }
            }
        }

        // Build generic and model-specific views with one shared bounded override cache.
        var cache = new OverrideCache();
        var generic = await LoadOverrideViewAsync(availableRoots, repositoryPath, null, cache, cancellationToken);
        var models = new Dictionary<ModelProfileId, DeployedPromptLoader>();
        foreach (var id in modelIds)
        {
            models.Add(id, await LoadOverrideViewAsync(availableRoots, repositoryPath, id, cache, cancellationToken));
        }

        cancellationToken.ThrowIfCancellationRequested();
        generic._models = new ReadOnlyDictionary<ModelProfileId, DeployedPromptLoader>(models);
        return generic;
    }

    /// <summary>Publishes a previously validated repository candidate at the existing repository-open boundary.</summary>
    public void PublishRepository(DeployedPromptLoader candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Volatile.Write(ref _repository, candidate);
    }

    /// <summary>Loads the complete required catalog from the application base directory.</summary>
    /// <param name="applicationBaseDirectory">Trusted application base directory supplied by the composition root.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An immutable loader published only after every required asset succeeds.</returns>
    public static async Task<DeployedPromptLoader> LoadAsync(
        string applicationBaseDirectory,
        CancellationToken cancellationToken = default)
    {
        return await LoadCoreAsync(
            applicationBaseDirectory,
            PromptAssetCatalog.All,
            DeployedPromptLoadLimits.Production,
            cancellationToken);
    }

    /// <summary>Loads the required catalog with explicitly configured input limits.</summary>
    /// <param name="applicationBaseDirectory">Trusted application base directory.</param>
    /// <param name="limits">Validated resource limits.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The immutable complete prompt catalog.</returns>
    public static Task<DeployedPromptLoader> LoadAsync(
        string applicationBaseDirectory,
        DeployedPromptLoadLimits limits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return LoadCoreAsync(applicationBaseDirectory, PromptAssetCatalog.All, limits, cancellationToken);
    }

    /// <inheritdoc />
    public string Get(string promptFileName)
    {
        return Resolve(promptFileName).Content;
    }

    /// <inheritdoc />
    public string GetVersion(string promptFileName)
    {
        return Resolve(promptFileName).Digest;
    }

    /// <inheritdoc />
    public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var prompt = Resolve(promptFileName);
        var supplied = SnapshotTokens(tokens, prompt.Definition);
        foreach (var requiredToken in prompt.Definition.RequiredTokens)
        {
            if (!supplied.ContainsKey(requiredToken))
            {
                throw new ArgumentException(
                    $"Required prompt token '{requiredToken}' was not supplied for '{promptFileName}'.",
                    nameof(tokens));
            }
        }

        // Substitute markers from the captured template without rescanning inserted token values.
        var builder = new StringBuilder(prompt.Content.Length);
        var cursor = 0;
        foreach (var marker in EnumerateMarkers(prompt.Content, promptFileName))
        {
            builder.Append(prompt.Content, cursor, marker.Start - cursor);
            if (supplied.TryGetValue(marker.Name, out var value))
            {
                builder.Append(value);
            }

            cursor = marker.End;
        }

        builder.Append(prompt.Content, cursor, prompt.Content.Length - cursor);
        return builder.ToString();
    }

    /// <summary>Loads an explicit code-owned catalog under immutable host bounds.</summary>
    internal static Task<DeployedPromptLoader> LoadAsync(
        string applicationBaseDirectory,
        IReadOnlyList<PromptAssetDefinition> definitions,
        DeployedPromptLoadLimits limits,
        CancellationToken cancellationToken = default)
    {
        return LoadCoreAsync(applicationBaseDirectory, definitions, limits, cancellationToken);
    }

    private static async Task<DeployedPromptLoader> LoadCoreAsync(
        string applicationBaseDirectory,
        IReadOnlyList<PromptAssetDefinition> definitions,
        DeployedPromptLoadLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationBaseDirectory);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(limits);
        cancellationToken.ThrowIfCancellationRequested();

        PromptAssetDefinition[] catalog = [.. definitions];

        var baseDirectory = Path.GetFullPath(applicationBaseDirectory);
        var promptRoot = Path.GetFullPath(Path.Combine(baseDirectory, "prompts"));
        EnsureDirectChild(baseDirectory, promptRoot);
        EnsureOrdinaryDirectory(promptRoot);
        ValidateCatalogDefinitions(catalog);
        ValidatePhysicalNameCollisions(promptRoot);

        // Admit every required asset before exposing an immutable catalog.
        var loaded = new Dictionary<string, LoadedPrompt>(StringComparer.Ordinal);
        var metadata = new List<LoadedPromptAssetMetadata>(catalog.Length);
        long totalBytes = 0;
        foreach (var definition in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(Path.Combine(promptRoot, definition.FileName));
            EnsureDirectChild(promptRoot, path);
            var bytes = await ReadPromptBytesAsync(
                path,
                definition.FileName,
                limits.MaximumFileBytes,
                cancellationToken);
            totalBytes = checked(totalBytes + bytes.Length);
            if (totalBytes > limits.MaximumCatalogBytes)
            {
                throw CreateInitializationException(definition.FileName, "catalog-size-limit");
            }

            var content = Decode(bytes, definition.FileName);
            ValidateTemplate(definition, content);
            var digest = ComputeDigest(bytes);
            loaded.Add(definition.FileName, new LoadedPrompt(definition, content, digest));
            metadata.Add(new LoadedPromptAssetMetadata
            {
                FileName = definition.FileName,
                Bytes = bytes.Length,
                Digest = digest,
            });
        }

        // Derive deterministic catalog identity only after all required assets have loaded.
        cancellationToken.ThrowIfCancellationRequested();
        var orderedMetadata = metadata
            .OrderBy(asset => asset.FileName, StringComparer.Ordinal)
            .ToArray();
        var catalogDigest = ComputeCatalogDigest(orderedMetadata);
        return new DeployedPromptLoader(
            new ReadOnlyDictionary<string, LoadedPrompt>(loaded),
            Array.AsReadOnly(orderedMetadata),
            totalBytes,
            catalogDigest,
            baseDirectory,
            limits);
    }

    private async Task<DeployedPromptLoader> LoadOverrideViewAsync(
        IReadOnlyList<OverrideRoot> roots,
        string repositoryPath,
        ModelProfileId? modelProfileId,
        OverrideCache cache,
        CancellationToken cancellationToken)
    {
        var loaded = new Dictionary<string, LoadedPrompt>(_prompts, StringComparer.Ordinal);
        var metadata = Assets.ToDictionary(asset => asset.FileName, StringComparer.Ordinal);

        // Select the first available replacement in root order, preferring model-specific files within each root.
        foreach (var definition in PromptAssetCatalog.All)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var root in roots)
            {
                var ownerDirectory = Path.Combine(root.Path, definition.Owner);
                string[] directories = modelProfileId is { } id
                    ? [Path.Combine(ownerDirectory, "models", id.Value.ToString("D")), ownerDirectory]
                    : [ownerDirectory];
                var found = false;
                foreach (var directory in directories)
                {
                    if (!cache.Directories.TryGetValue(directory, out var exists))
                    {
                        exists = IsOverrideDirectory(directory, repositoryPath, root.Path);
                        if (exists)
                        {
                            ValidatePhysicalNameCollisions(directory);
                        }

                        cache.Directories.Add(directory, exists);
                    }

                    if (!exists)
                    {
                        continue;
                    }

                    var path = Path.Combine(directory, definition.FileName);
                    try
                    {
                        _ = File.GetAttributes(path);
                    }
                    catch (FileNotFoundException)
                    {
                        continue;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        continue;
                    }

                    try
                    {
                        if (!cache.Files.TryGetValue(path, out var replacement))
                        {
                            var bytes = await ReadPromptBytesAsync(path, definition.FileName, _limits.MaximumFileBytes, cancellationToken);
                            var content = Decode(bytes, definition.FileName);
                            ValidateTemplate(definition, content);
                            var digest = ComputeDigest(bytes);
                            replacement = new LoadedOverride(
                                new LoadedPrompt(definition, content, digest),
                                new LoadedPromptAssetMetadata
                                {
                                    FileName = definition.FileName,
                                    Bytes = bytes.Length,
                                    Digest = digest,
                                });
                            cache.Files.Add(path, replacement);
                            cache.TotalBytes = checked(cache.TotalBytes + bytes.Length);
                            if (cache.TotalBytes > _limits.MaximumCatalogBytes)
                            {
                                throw new InvalidOperationException("The repository prompt replacements exceed the catalog byte limit.");
                            }
                        }

                        loaded[definition.FileName] = replacement.Prompt;
                        metadata[definition.FileName] = replacement.Metadata;
                    }
                    catch (InvalidOperationException exception)
                    {
                        throw new InvalidOperationException($"Prompt override '{path}' is invalid: {exception.Message}", exception);
                    }

                    found = true;
                    break;
                }

                if (found)
                {
                    break;
                }
            }
        }

        var ordered = metadata.Values.OrderBy(asset => asset.FileName, StringComparer.Ordinal).ToArray();
        var totalBytes = ordered.Sum(asset => asset.Bytes);
        if (totalBytes > _limits.MaximumCatalogBytes)
        {
            throw new InvalidOperationException("The effective prompt catalog exceeds the catalog byte limit.");
        }

        return new DeployedPromptLoader(
            new ReadOnlyDictionary<string, LoadedPrompt>(loaded),
            Array.AsReadOnly(ordered),
            totalBytes,
            ComputeCatalogDigest(ordered),
            _applicationBaseDirectory,
            _limits);
    }

    private static bool IsOverrideDirectory(string directory, string repositoryPath, string boundary)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if (!attributes.HasFlag(FileAttributes.Directory))
            {
                throw new InvalidOperationException($"Prompt override directory '{directory}' is not a directory.");
            }

            if (RepositoryPathPolicy.ContainsPath(repositoryPath, directory, RepositoryPathPolicy.GetPathComparer(repositoryPath)))
            {
                throw new InvalidOperationException($"Prompt overrides cannot be loaded from the opened repository: '{directory}'.");
            }

            var normalizedBoundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(boundary));
            var comparer = RepositoryPathPolicy.GetPathComparer(normalizedBoundary);
            for (var parent = directory; parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new InvalidOperationException($"Prompt override path '{directory}' contains a link or reparse point.");
                }

                if (comparer.Equals(parent, normalizedBoundary))
                {
                    return true;
                }
            }

            throw new InvalidOperationException($"Prompt override path '{directory}' escaped its host-selected root.");
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string ComputeCatalogDigest(IReadOnlyList<LoadedPromptAssetMetadata> metadata)
    {
        var canonical = string.Join(
            "\n",
            metadata.Select(asset => $"{asset.FileName}\0{asset.Bytes}\0{asset.Digest}"));
        return ComputeDigest(Encoding.UTF8.GetBytes(canonical));
    }

    private static string ComputeDigest(ReadOnlySpan<byte> bytes)
    {
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static InvalidOperationException CreateInitializationException(
        string fileName,
        string category,
        Exception? innerException = null)
    {
        return new InvalidOperationException(
            $"Prompt asset initialization failed for '{fileName}' ({category}).",
            innerException);
    }

    private static string Decode(byte[] bytes, string fileName)
    {
        try
        {
            var content = StrictUtf8.GetString(bytes);
            if (content.IndexOf('\0', StringComparison.Ordinal) >= 0)
            {
                throw CreateInitializationException(fileName, "nul-content");
            }

            return content;
        }
        catch (DecoderFallbackException exception)
        {
            throw CreateInitializationException(fileName, "invalid-utf8", exception);
        }
    }

    private static IEnumerable<TemplateMarker> EnumerateMarkers(string template, string fileName)
    {
        var cursor = 0;
        while (cursor < template.Length)
        {
            var start = template.IndexOf("{{", cursor, StringComparison.Ordinal);
            if (start < 0)
            {
                yield break;
            }

            var close = template.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                throw CreateInitializationException(fileName, "invalid-token-marker");
            }

            var name = template[(start + 2)..close];
            if (!IsValidTokenName(name))
            {
                throw CreateInitializationException(fileName, "invalid-token-marker");
            }

            yield return new TemplateMarker(start, close + 2, name);
            cursor = close + 2;
        }
    }

    private static void EnsureDirectChild(string parentDirectory, string childPath)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDirectory));
        var child = Path.GetFullPath(childPath);
        var expectedPrefix = parent + Path.DirectorySeparatorChar;
        if (!child.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)
            || child.AsSpan(expectedPrefix.Length).Contains(Path.DirectorySeparatorChar)
            || child.AsSpan(expectedPrefix.Length).Contains(Path.AltDirectorySeparatorChar))
        {
            throw new InvalidOperationException("The deployed prompt path is not a confined flat child path.");
        }
    }

    private static void EnsureOrdinaryDirectory(string promptRoot)
    {
        if (!Directory.Exists(promptRoot))
        {
            throw new InvalidOperationException("The deployed prompt catalog directory is missing.");
        }

        try
        {
            if (File.GetAttributes(promptRoot).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException("The deployed prompt catalog directory cannot be a reparse point.");
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The deployed prompt catalog directory is unreadable.");
        }
        catch (System.Security.SecurityException)
        {
            throw new InvalidOperationException("The deployed prompt catalog directory is unreadable.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("The deployed prompt catalog directory is unreadable.");
        }
    }

    private static bool IsValidFileName(string fileName)
    {
        if (!fileName.EndsWith(".md", StringComparison.Ordinal)
            || fileName.Length <= 3)
        {
            return false;
        }

        return fileName[..^3].All(character =>
            character is (>= 'A' and <= 'Z')
                or (>= 'a' and <= 'z')
                or (>= '0' and <= '9')
                or '-' or '_');
    }

    private static bool IsValidTokenName(string name)
    {
        return name.Length > 0
            && name[0] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
            && name.All(character =>
                character is (>= 'A' and <= 'Z')
                    or (>= 'a' and <= 'z')
                    or (>= '0' and <= '9'));
    }

    private static async Task<byte[]> ReadPromptBytesAsync(
        string path,
        string fileName,
        int maximumFileBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.Directory)
                || attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw CreateInitializationException(fileName, "non-ordinary-file");
            }

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > maximumFileBytes)
            {
                throw CreateInitializationException(fileName, "file-size-limit");
            }

            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (stream.Length != bytes.Length)
            {
                throw CreateInitializationException(fileName, "changed-during-read");
            }

            return bytes;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            throw CreateInitializationException(fileName, "missing");
        }
        catch (DirectoryNotFoundException)
        {
            throw CreateInitializationException(fileName, "missing");
        }
        catch (UnauthorizedAccessException)
        {
            throw CreateInitializationException(fileName, "unreadable");
        }
        catch (System.Security.SecurityException)
        {
            throw CreateInitializationException(fileName, "unreadable");
        }
        catch (IOException)
        {
            throw CreateInitializationException(fileName, "unreadable");
        }
    }

    private static Dictionary<string, string> SnapshotTokens(
        IReadOnlyDictionary<string, string> tokens,
        PromptAssetDefinition definition)
    {
        var supplied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            if (!supplied.TryAdd(
                token.Key,
                token.Value ?? throw new ArgumentException("Prompt token values cannot be null.", nameof(tokens))))
            {
                throw new ArgumentException("Duplicate prompt token names are not allowed.", nameof(tokens));
            }

            if (!definition.RequiredTokens.Contains(token.Key)
                && !definition.OptionalTokens.Contains(token.Key))
            {
                throw new ArgumentException(
                    $"Prompt token '{token.Key}' is not declared for '{definition.FileName}'.",
                    nameof(tokens));
            }
        }

        return supplied;
    }

    private static void ValidateCatalogDefinitions(IReadOnlyList<PromptAssetDefinition> definitions)
    {
        var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            if (!IsValidFileName(definition.FileName)
                || !fileNames.Add(definition.FileName)
                || definition.RequiredTokens.Overlaps(definition.OptionalTokens)
                || definition.RequiredTokens.Concat(definition.OptionalTokens).Any(token => !IsValidTokenName(token)))
            {
                throw new InvalidOperationException("The code-owned prompt catalog is invalid.");
            }
        }
    }

    private static void ValidatePhysicalNameCollisions(string promptRoot)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in Directory.EnumerateFiles(promptRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(path);
                if (fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    && !names.Add(fileName))
                {
                    throw new InvalidOperationException(
                        "The deployed prompt catalog contains a case-insensitive filename collision.");
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The deployed prompt catalog directory is unreadable.");
        }
        catch (System.Security.SecurityException)
        {
            throw new InvalidOperationException("The deployed prompt catalog directory is unreadable.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("The deployed prompt catalog directory is unreadable.");
        }
    }

    private static void ValidateTemplate(PromptAssetDefinition definition, string content)
    {
        var markers = EnumerateMarkers(content, definition.FileName)
            .Select(marker => marker.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (markers.Any(marker =>
                !definition.RequiredTokens.Contains(marker)
                && !definition.OptionalTokens.Contains(marker))
            || definition.RequiredTokens.Any(required => !markers.Contains(required))
            || definition.OptionalTokens.Any(optional => !markers.Contains(optional)))
        {
            throw CreateInitializationException(definition.FileName, "token-contract");
        }
    }

    private LoadedPrompt Resolve(string promptFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptFileName);
        var selected = _binding.Value?.Selected ?? Volatile.Read(ref _repository) ?? this;
        return selected._prompts.TryGetValue(promptFileName, out var prompt)
            ? prompt
            : throw new ArgumentException("The prompt filename is not declared by the host catalog.", nameof(promptFileName));
    }

    private sealed record LoadedPrompt(PromptAssetDefinition Definition, string Content, string Digest);

    private sealed record LoadedOverride(LoadedPrompt Prompt, LoadedPromptAssetMetadata Metadata);

    private sealed record OverrideRoot(string Path, string Boundary);

    private sealed class OverrideCache
    {
        internal Dictionary<string, LoadedOverride> Files { get; } = new(StringComparer.Ordinal);

        internal Dictionary<string, bool> Directories { get; } = new(StringComparer.Ordinal);

        internal long TotalBytes { get; set; }
    }

    private sealed record ModelBinding(DeployedPromptLoader Catalog, DeployedPromptLoader Selected);

    private sealed class ModelScope : IDisposable
    {
        private readonly AsyncLocal<ModelBinding?> _binding;
        private readonly ModelBinding? _previous;
        private bool _disposed;

        internal ModelScope(AsyncLocal<ModelBinding?> binding, ModelBinding? previous)
        {
            _binding = binding;
            _previous = previous;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _binding.Value = _previous;
                _disposed = true;
            }
        }
    }

    private sealed record TemplateMarker(int Start, int End, string Name);
}
