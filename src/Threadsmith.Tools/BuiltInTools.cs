namespace Threadsmith.Tools;

using System.ComponentModel;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Threadsmith.Core;
using Threadsmith.Policies.Contracts;

/// <summary>Input for bounded repository file listing.</summary>
public sealed record ListFilesInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    private string _path = ".";

    /// <summary>Readable file or directory; omitted, null, or blank paths use the repository root.</summary>
    public string Path
    {
        get => _path;
        init => _path = string.IsNullOrWhiteSpace(value) ? "." : value;
    }

    /// <summary>
    /// Maximum entries returned. <c>0</c> means "use the host default"
    /// (see <see cref="ToolLimits.ListFilesDefaultEntries"/>).
    /// </summary>
    public int MaximumEntries { get; init; } = 0;
}

/// <summary>One repository file entry.</summary>
public sealed record RepositoryFileEntry(
    string Path,
    long Length,
    DateTimeOffset LastWriteTime);

/// <summary>Bounded repository file listing.</summary>
public sealed record ListFilesOutput(
    IReadOnlyList<RepositoryFileEntry> Files,
    bool IsTruncated);

/// <summary>Lists repository files without following reparse points.</summary>
public sealed class ListFilesTool : Tool<ListFilesInput, ListFilesOutput>
{
    private readonly ToolDefinition _definition;
    private readonly ToolLimits _limits;

    /// <summary>Initializes a new instance of the <see cref="ListFilesTool"/> class.</summary>
    public ListFilesTool(IPromptLoader promptLoader, ToolLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(promptLoader);
        _limits = limits ?? ToolLimits.Default;
        _definition = ToolDefinitionFactory.WithNonNegativeIntegerHint(
            ToolDefinitionFactory.Create<ListFilesInput, ListFilesOutput>(
                "list_files",
                () => promptLoader.Get(PromptFileNames.ToolListFilesDescription),
                ToolCategory.RepositoryInspection,
                RepositoryTrustLevel.UntrustedInspection,
                ApprovalLevel.None,
                ToolSideEffect.ReadOnly,
                TimeSpan.FromSeconds(10),
                128 * 1024),
            "maximumEntries");
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override Task<ToolExecution<ListFilesOutput>> ExecuteAsync(
        ListFilesInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        // Validate the requested root before applying the tool's delivery limit.
        var root = ScriptFilePolicy.ValidateRead(input.Path, context.Invocation);
        var maximumEntries = ResolveMaximumEntries(input);
        var files = new List<RepositoryFileEntry>();
        var truncated = false;

        // Fetch metadata only for admitted entries that will actually be delivered.
        foreach (var (path, displayPath) in EnumerateAdmitted(root, context.Invocation, mentionsOnly: false, cancellationToken))
        {
            if (files.Count == maximumEntries)
            {
                truncated = true;
                break;
            }

            var info = new FileInfo(path);
            files.Add(new RepositoryFileEntry(displayPath, info.Length, info.LastWriteTimeUtc));
        }

        // Preserve the tool's existing provenance and truncation contract.
        var output = new ListFilesOutput(files, truncated);
        return Task.FromResult(new ToolExecution<ListFilesOutput>(
            output,
            [new ToolProvenanceSource("directory", root)],
            truncated));
    }

    /// <summary>Enumerates admitted source and root inbox names without invoking a tool or bypassing read policy.</summary>
    public static IEnumerable<string> EnumerateMentionPaths(ToolInvocationContext invocation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        cancellationToken.ThrowIfCancellationRequested();
        var root = ScriptFilePolicy.ValidateRead(".", invocation, allowBypass: false);
        return EnumerateAdmitted(root, invocation, mentionsOnly: true, cancellationToken)
            .Where(entry => !entry.DisplayPath.Any(char.IsControl) && (OperatingSystem.IsWindows() || !entry.Path.Contains('\\')))
            .Select(entry => entry.DisplayPath);
    }

    /// <summary>Filters normalized repository-relative paths before descent or per-file authorization.</summary>
    internal static bool IncludeMentionPath(string path, bool directory)
    {
        // Only the root inbox admits non-source files and output directories. Keep Git metadata excluded.
        if (path.StartsWith(".inbox/", StringComparison.Ordinal) || (directory && path == ".inbox"))
        {
            return !path.Split('/').Contains(".git", StringComparer.OrdinalIgnoreCase);
        }

        // Reject unrelated extensions before inspecting path segments.
        return (directory || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            && !path.Split('/').Any(RepositoryObservationPaths.IsIgnoredDirectorySegment);
    }

    /// <summary>Prunes excluded trees before descending, using the caller's inventory scope.</summary>
    internal static FileSystemEnumerable<string> EnumerateFiles(
        string root,
        bool includeExcludedDirectories = false,
        bool mentionsOnly = false,
        CancellationToken cancellationToken = default)
    {
        return new FileSystemEnumerable<string>(
            root,
            static (ref entry) => entry.ToFullPath(),
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            })
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mentionsOnly)
                {
                    var relative = Path.GetRelativePath(root, entry.ToFullPath()).Replace('\\', '/');
                    return IncludeMentionPath(relative, directory: true);
                }

                var name = entry.FileName;
                return includeExcludedDirectories || (!name.SequenceEqual(".git")
                    && !name.SequenceEqual("bin")
                    && !name.SequenceEqual("obj"));
            },
        };
    }

    /// <inheritdoc />
    protected override string DescribeActivity(ListFilesInput input)
    {
        return input.Path;
    }

    /// <inheritdoc />
    protected override void ValidateInput(ListFilesInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Path);
        if (input.MaximumEntries < 0)
        {
            throw new ToolArgumentValidationException(
                "maximumEntries must be nonnegative (0 uses the host default; larger values are clamped to the host maximum).");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        ListFilesInput input,
        ToolInvocationContext context)
    {
        return [input.Path];
    }

    private static IEnumerable<(string Path, string DisplayPath)> EnumerateAdmitted(
        string root,
        ToolInvocationContext invocation,
        bool mentionsOnly,
        CancellationToken cancellationToken)
    {
        // Distinguish repository, scratchpad and explicitly granted external listings.
        var caseContext = new RepositoryPathCaseContext(invocation.RepositoryPath);
        var scratchpadListing = ToolPathRules.IsWithinScratchpad(root, invocation, caseContext: caseContext);
        var repositoryListing = RepositoryPathPolicy.ContainsPath(invocation.RepositoryPath, root, caseContext: caseContext);
        var projectionRoot = scratchpadListing
            ? invocation.Scratchpad.RootPath ?? throw new UnauthorizedAccessException("The session scratchpad is unavailable.")
            : invocation.RepositoryPath;
        var singleFile = File.Exists(root);
        var includeExcluded = !mentionsOnly && invocation.PolicyBinding?.YoloMode.IsEnabled == true;
        IEnumerable<string> candidates = singleFile ? [root] : EnumerateFiles(root, includeExcluded, mentionsOnly, cancellationToken);

        // Recheck each candidate's read authority before counting it toward the delivered listing.
        foreach (var path in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var displayPath = repositoryListing || scratchpadListing
                ? Path.GetRelativePath(projectionRoot, path).Replace('\\', '/')
                : path;
            var scopedPath = repositoryListing || scratchpadListing
                ? displayPath
                : singleFile ? Path.GetFileName(path) : Path.GetRelativePath(root, path).Replace('\\', '/');
            var excluded = mentionsOnly
                ? !IncludeMentionPath(scopedPath, directory: false)
                : !singleFile && invocation.PolicyBinding?.YoloMode.IsEnabled != true && scopedPath.Split('/').Any(segment => segment is ".git" or "bin" or "obj");
            if (excluded || (!scratchpadListing && ToolPathRules.IsWithinScratchpad(path, invocation, caseContext: caseContext))
                || ToolPathRules.ContainsReservedWindowsDeviceName(scopedPath))
            {
                continue;
            }

            try
            {
                _ = ScriptFilePolicy.ValidateRead(path, invocation, allowBypass: !mentionsOnly);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            yield return (path, displayPath);
        }
    }

    private int ResolveMaximumEntries(ListFilesInput input)
    {
        return input.MaximumEntries > 0
            ? Math.Min(input.MaximumEntries, _limits.ListFilesMaxEntries)
            : Math.Min(_limits.ListFilesDefaultEntries, _limits.ListFilesMaxEntries);
    }
}

/// <summary>Input for a bounded file-range read.</summary>
public sealed record ReadFileInput : IConceptToolInput
{
    /// <summary>Read mode: auto, text, image, or pdf. Auto classifies a bounded file prefix.</summary>
    public string Mode { get; init; } = "auto";

    /// <summary>One-based first PDF page; null selects page 1. Only valid for PDFs.</summary>
    public int? StartPage { get; init; }

    /// <summary>PDF pages to render, from 1 through 4; null selects one page.</summary>
    public int? MaximumPages { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Returns an exact bounded UTF-8 snapshot and digest instead of a line page.</summary>
    public bool Snapshot { get; init; }

    /// <summary>Zero-based UTF-8 byte offset returned by the previous snapshot page.</summary>
    public int SnapshotOffset { get; init; }

    /// <summary>Repository-relative file path.</summary>
    public required string Path { get; init; }

    /// <summary>One-based first line.</summary>
    public int StartLine { get; init; } = 1;

    /// <summary>
    /// Maximum lines returned. <c>0</c> means "use the host default"
    /// (see <see cref="ToolLimits.ReadFileDefaultLines"/>).
    /// </summary>
    public int MaximumLines { get; init; } = 0;
}

/// <summary>Reason one bounded file read stopped before the end of the file.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReadFileTruncationReason>))]
public enum ReadFileTruncationReason
{
    /// <summary>The configured or requested line limit was reached.</summary>
    LineLimit,

    /// <summary>The host textual-content byte limit was reached.</summary>
    ContentByteLimit,
}

/// <summary>Bounded file content with explicit range and continuation metadata.</summary>
public sealed record ReadFileOutput(
    string Path,
    int StartLine,
    int? EndLine,
    int TotalLines,
    IReadOnlyList<string> Lines,
    bool IsTruncated,
    int? NextStartLine,
    ReadFileTruncationReason? TruncationReason)
{
    /// <summary>Original binary file bytes read; absent for line-oriented text reads.</summary>
    public long? BytesRead { get; init; }

    /// <summary>Selected PDF pages and continuation, delivered through the image artifact pipeline.</summary>
    public ReadPdfOutput? Pdf { get; init; }

    /// <summary>Validated image metadata when this is an image read; no line receipt is implied.</summary>
    public ImageArtifact? Image { get; init; }

    /// <summary>SHA256 of the original complete file bytes for exact snapshot identity.</summary>
    public string? FileSha256 { get; init; }

    /// <summary>SHA256 of the canonical sanitized delivered lines for projection identity.</summary>
    public string? VisibleRangeSha256 { get; init; }

    /// <summary>Exact current-request support when historical source lines were projected out.</summary>
    public ReadFileSourceReceipt? SourceReceipt { get; init; }

    /// <summary>UTF-8 source content with centrally sanitized values when snapshot mode is requested.</summary>
    public string? Content { get; init; }

    /// <summary>SHA256 of source bytes before sanitization for integrity-sensitive host consumers.</summary>
    public string? ContentDigest { get; init; }

    /// <summary>Next UTF-8 byte offset in the sanitized snapshot, or null when complete.</summary>
    public int? NextSnapshotOffset { get; init; }
}

/// <summary>Compact proof that an exact file range remains visible through another tool result.</summary>
public sealed record ReadFileSourceReceipt(
    string ToolCallId,
    Guid EvidenceId,
    string FileSha256,
    string VisibleRangeSha256,
    int StartLine,
    int EndLine,
    string RecoveryTool);

/// <summary>Reads a bounded UTF-8 file range.</summary>
public sealed partial class ReadFileTool : Tool<ReadFileInput, ReadFileOutput>
{
    private readonly IImageArtifactStore? _artifacts;
    private readonly ToolDefinition _definition;
    private readonly ToolLimits _limits;
    private readonly IOutputSanitizer _sanitizer;

    /// <summary>Initializes a new instance of the <see cref="ReadFileTool"/> class.</summary>
    public ReadFileTool(IPromptLoader promptLoader, IOutputSanitizer sanitizer, ToolLimits? limits = null, IImageArtifactStore? artifacts = null)
    {
        ArgumentNullException.ThrowIfNull(promptLoader);
        _limits = limits ?? ToolLimits.Default;
        ArgumentNullException.ThrowIfNull(sanitizer);
        _sanitizer = sanitizer;
        _artifacts = artifacts;

        // Keep the historical envelope and add worst-case JSON escaping and line-array overhead.
        var outputBytes = (384L * 1024)
            + (6L * Math.Max(0, (long)_limits.ReadFileMaximumContentBytes - ToolLimits.DefaultReadFileContentByteLimit))
            + (3L * Math.Max(0, (long)_limits.ReadFileMaxLines - ToolLimits.DefaultReadFileLineLimit));
        _definition = ToolDefinitionFactory.Create<ReadFileInput, ReadFileOutput>(
            "read_file",
            () => promptLoader.Render(PromptFileNames.ToolReadFileDescription, new Dictionary<string, string>
            {
                ["DefaultLines"] = _limits.ReadFileDefaultLines.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["MaximumLines"] = _limits.ReadFileMaxLines.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["MaximumContentBytes"] = _limits.ReadFileMaximumContentBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["MaximumFileBytes"] = _limits.ReadFileMaximumBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }),
            ToolCategory.FileRead,
            RepositoryTrustLevel.TrustedRead,
            ApprovalLevel.None,
            ToolSideEffect.ReadOnly,
            TimeSpan.FromSeconds(10),
            (int)Math.Min(int.MaxValue, outputBytes)) with
        {
            VisibleToScriptingHost = true,
        };
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.ReadFileMaximumBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.ReadFileDefaultLines, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.ReadFileMaxLines, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            _limits.ReadFileDefaultLines,
            _limits.ReadFileMaxLines);
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.ReadFileMaximumContentBytes, 1);
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<ReadFileOutput>> ExecuteAsync(
        ReadFileInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var path = ScriptFilePolicy.ValidateRead(input.Path, context.Invocation);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The requested repository file does not exist.", path);
        }

        if (info.Length > _limits.ReadFileMaximumBytes)
        {
            throw new InvalidOperationException(
                $"The requested file exceeds the {_limits.ReadFileMaximumBytes}-byte read limit.");
        }

        if (input.Mode is not ("auto" or "text" or "image" or "pdf"))
        {
            throw new ToolArgumentValidationException("mode must be auto, text, image, or pdf.");
        }

        // Classify a bounded prefix before selecting PDF, image, snapshot, or line-oriented delivery.
        await using (var imageStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.Asynchronous))
        {
            var prefix = new byte[16];
            var count = await imageStream.ReadAsync(prefix, cancellationToken);
            var image = count >= 3 && ((prefix[0] == 137 && prefix[1] == 80 && prefix[2] == 78)
                || (prefix[0] == 255 && prefix[1] == 216 && prefix[2] == 255));
            var pdf = count >= 5 && prefix.AsSpan(0, 5).SequenceEqual("%PDF-"u8);
            if (pdf || input.Mode == "pdf")
            {
                return await ReadPdfAsync(input, context, imageStream, path, cancellationToken);
            }

            if (input.StartPage is not null || input.MaximumPages is not null)
            {
                throw new ToolArgumentValidationException("Page options are only valid for PDF files.");
            }

            if (input.Mode == "image" || image)
            {
                if (input.Mode == "text" || input.Snapshot || input.SnapshotOffset != 0 || input.StartLine != 1 || input.MaximumLines != 0)
                {
                    throw new ToolArgumentValidationException("Images require auto/image mode without text range or snapshot options.");
                }

                var artifacts = _artifacts ?? throw new InvalidOperationException("Image artifact storage is unavailable.");
                imageStream.Position = 0;
                var relativeImage = GetDisplayPath(path, context.Invocation);
                var artifact = await artifacts.StoreImageAsync(imageStream, context.SessionId, relativeImage, maximumBytes: _limits.ReadFileMaximumBytes, cancellationToken: cancellationToken);
                var output = new ReadFileOutput(relativeImage, 0, null, 0, [], false, null, null)
                {
                    ContentDigest = artifact.ContentHash,
                    Image = artifact,
                    BytesRead = artifact.ByteLength,
                };
                FileReadTracker.For(context.Invocation)?.RecordObserved(context.RunId, path, artifact.ContentHash);
                return new ToolExecution<ReadFileOutput>(output, [new ToolProvenanceSource("file", ToolPathRules.IsWithinScratchpad(path, context.Invocation) ? path : relativeImage)], Images: [artifact]);
            }

            var textBom = (count >= 2 && ((prefix[0] == 255 && prefix[1] == 254) || (prefix[0] == 254 && prefix[1] == 255)))
                || (count >= 4 && prefix[0] == 0 && prefix[1] == 0 && prefix[2] == 254 && prefix[3] == 255);
            var unsupportedImage = (count >= 6 && (prefix.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || prefix.AsSpan(0, 6).SequenceEqual("GIF89a"u8)))
                || (count >= 12 && prefix.AsSpan(0, 4).SequenceEqual("RIFF"u8) && prefix.AsSpan(8, 4).SequenceEqual("WEBP"u8));
            if (unsupportedImage || (!textBom && prefix.AsSpan(0, count).Contains((byte)0)))
            {
                throw new InvalidDataException("Unsupported binary file. Only text, PNG, JPEG and PDF can be read.");
            }
        }

        if (input.Snapshot)
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            if (bytes.Length > _limits.ReadFileMaximumBytes)
            {
                throw new InvalidDataException("The requested snapshot grew beyond the configured content bound.");
            }

            var encoding = new UTF8Encoding(false, true);
            var content = encoding.GetString(bytes);
            if (content.Contains('\0'))
            {
                throw new InvalidDataException("The requested snapshot is not text.");
            }

            // Sanitize before paging so a credential spanning pages is removed as a whole.
            // The digest still identifies the original bytes for source-change detection.
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            bytes = encoding.GetBytes(_sanitizer.Sanitize(content));
            ArgumentOutOfRangeException.ThrowIfNegative(input.SnapshotOffset);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(input.SnapshotOffset, bytes.Length);
            var end = (int)Math.Min(bytes.Length, (long)input.SnapshotOffset + _limits.ReadFileMaximumContentBytes);
            while (end < bytes.Length && end > input.SnapshotOffset && (bytes[end] & 0xC0) == 0x80)
            {
                end--;
            }

            if (end == input.SnapshotOffset && end < bytes.Length)
            {
                throw new InvalidDataException("The configured snapshot page cannot fit one UTF-8 character.");
            }

            content = encoding.GetString(bytes, input.SnapshotOffset, end - input.SnapshotOffset);
            var relativePath = GetDisplayPath(path, context.Invocation);
            var snapshot = new ReadFileOutput(relativePath, 1, null, 0, [], false, null, null)
            {
                Content = content,
                NextSnapshotOffset = end < bytes.Length ? end : null,
                ContentDigest = digest,
            };
            FileReadTracker.For(context.Invocation)?.RecordObserved(context.RunId, path, digest);
            return new ToolExecution<ReadFileOutput>(snapshot, [new ToolProvenanceSource("file", ToolPathRules.IsWithinScratchpad(path, context.Invocation) ? path : relativePath)]);
        }

        // Capture and sanitize the complete text before selecting a bounded line page.
        var sourceBytes = await File.ReadAllBytesAsync(path, cancellationToken);
        await using var sourceStream = new MemoryStream(sourceBytes, writable: false);
        using var sourceReader = new StreamReader(
            sourceStream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        var sourceText = await sourceReader.ReadToEndAsync(cancellationToken);
        sourceText = _sanitizer.Sanitize(sourceText);
        using var lineReader = new StringReader(sourceText);
        var sourceLines = new List<string>();
        while (await lineReader.ReadLineAsync(cancellationToken) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sourceLines.Add(line);
        }

        var lines = sourceLines.ToArray();
        var startIndex = Math.Min(input.StartLine - 1, lines.Length);
        var maximumLines = ResolveMaximumLines(input);
        var page = BoundedTextLines.Select(lines, input.StartLine, maximumLines, _limits.ReadFileMaximumContentBytes, cancellationToken: cancellationToken);
        var selected = page.Lines;
        var contentLimitReached = page.ContentLimitReached;
        if (selected.Count == 0 && contentLimitReached)
        {
            throw new InvalidOperationException($"Line {input.StartLine} exceeds the {_limits.ReadFileMaximumContentBytes}-byte read content limit.");
        }

        int? endLine = selected.Count == 0 ? null : input.StartLine + selected.Count - 1;
        var truncated = startIndex + selected.Count < lines.Length;
        ReadFileTruncationReason? truncationReason = truncated
            ? contentLimitReached
                ? ReadFileTruncationReason.ContentByteLimit
                : ReadFileTruncationReason.LineLimit
            : null;
        int? nextStartLine = truncated ? input.StartLine + selected.Count : null;
        var relative = GetDisplayPath(path, context.Invocation);
        var sourceHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sourceBytes));
        var sourceLocation = endLine is null
            ? $"L{input.StartLine}"
            : $"L{input.StartLine}-L{endLine.Value}";
        var source = new ToolProvenanceSource("file", ToolPathRules.IsWithinScratchpad(path, context.Invocation) ? path : relative, sourceLocation);
        FileReadTracker.For(context.Invocation)?.RecordObserved(context.RunId, path, sourceHash);
        return new ToolExecution<ReadFileOutput>(
            new ReadFileOutput(
                relative,
                input.StartLine,
                endLine,
                lines.Length,
                selected,
                truncated,
                nextStartLine,
                truncationReason)
            {
                FileSha256 = sourceHash,
                VisibleRangeSha256 = selected.Count == 0
                    ? null
                    : Convert.ToHexStringLower(
                        System.Security.Cryptography.SHA256.HashData(
                            Encoding.UTF8.GetBytes(string.Join('\n', selected)))),
            },
            [source],
            truncated);
    }

    /// <inheritdoc />
    protected override string DescribeActivity(ReadFileInput input)
    {
        return input.Path;
    }

    /// <inheritdoc />
    protected override void ValidateInput(ReadFileInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Path);
        if (input.StartLine < 1 || input.MaximumLines < 0 || input.MaximumLines > _limits.ReadFileMaxLines)
        {
            throw new ToolArgumentValidationException(
                $"startLine must be positive and maximumLines must be between 0 and {_limits.ReadFileMaxLines} (0 uses the host default).");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        ReadFileInput input,
        ToolInvocationContext context)
    {
        return [input.Path];
    }

    private static string GetDisplayPath(string path, ToolInvocationContext context)
    {
        if (!RepositoryPathPolicy.ContainsPath(context.RepositoryPath, path) && !ToolPathRules.IsWithinScratchpad(path, context))
        {
            return path;
        }

        var root = ToolPathRules.IsWithinScratchpad(path, context)
            ? context.Scratchpad.RootPath!
            : context.RepositoryPath;
        return Path.GetRelativePath(root, path).Replace('\\', '/');
    }

    private int ResolveMaximumLines(ReadFileInput input)
    {
        return input.MaximumLines > 0 ? input.MaximumLines : _limits.ReadFileDefaultLines;
    }
}

/// <summary>Input for bounded repository text search.</summary>
public sealed record SearchTextInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    private string? _path;

    /// <summary>Text or regex pattern.</summary>
    public required string Query { get; init; }

    /// <summary>Repository-relative file or directory; omitted, null, or blank paths use the repository root.</summary>
    public string? Path
    {
        get => _path;
        init => _path = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>Simple repository-relative glob.</summary>
    public string Glob { get; init; } = "*";

    /// <summary>Whether query is a regular expression.</summary>
    public bool UseRegularExpression { get; init; }

    /// <summary>
    /// Maximum matching lines returned. <c>0</c> means "use the host default"
    /// (see <see cref="ToolLimits.SearchDefaultMatches"/>).
    /// </summary>
    public int MaximumMatches { get; init; } = 0;
}

/// <summary>One bounded text match.</summary>
public sealed record TextSearchMatch(string Path, int Line, int Column, string Text);

/// <summary>Bounded repository text-search result.</summary>
public sealed record SearchTextOutput(
    IReadOnlyList<TextSearchMatch> Matches,
    bool IsTruncated,
    string? Warning = null);

/// <summary>Searches bounded text without executing repository code.</summary>
public sealed class SearchTextTool : Tool<SearchTextInput, SearchTextOutput>
{
    private static readonly string[] _searchExcludedDirectories =
    [
        ".codegraph",
        ".git",
        ".idea",
        ".vs",
        "artifacts",
        "bin",
        "node_modules",
        "obj",
        "TestResults",
    ];

    private readonly ToolLimits _limits;
    private readonly IPromptLoader _prompts;
    private readonly IProcessManager? _processManager;
    private readonly string _ripgrepExecutable;
    private readonly ToolDefinition _definition;

    /// <summary>Initializes a new instance of the <see cref="SearchTextTool"/> class.</summary>
    public SearchTextTool(
        IPromptLoader promptLoader,
        ToolLimits? limits = null,
        IProcessManager? processManager = null,
        string ripgrepExecutable = "rg")
    {
        ArgumentNullException.ThrowIfNull(promptLoader);
        ArgumentException.ThrowIfNullOrWhiteSpace(ripgrepExecutable);
        _limits = limits ?? ToolLimits.Default;
        _definition = ToolDefinitionFactory.WithNonNegativeIntegerHint(
            ToolDefinitionFactory.Create<SearchTextInput, SearchTextOutput>(
                "search",
                () => promptLoader.Render(PromptFileNames.ToolSearchDescription, new Dictionary<string, string>
                {
                    ["MaximumQueryCharacters"] = _limits.SearchMaximumQueryCharacters.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }),
                ToolCategory.FileSearch,
                RepositoryTrustLevel.TrustedRead,
                ApprovalLevel.None,
                ToolSideEffect.ReadOnly,
                TimeSpan.FromSeconds(30),
                256 * 1024),
            "maximumMatches");
        _prompts = promptLoader;
        _processManager = processManager;
        _ripgrepExecutable = ripgrepExecutable;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override Task<ToolExecution<SearchTextOutput>> ExecuteAsync(
        SearchTextInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(input, context, new RepositoryPathCaseContext(context.Invocation.RepositoryPath), cancellationToken);

    /// <summary>Runs a search with operation-owned directory case evidence.</summary>
    internal async Task<ToolExecution<SearchTextOutput>> ExecuteAsync(
        SearchTextInput input,
        ToolExecutionContext context,
        RepositoryPathCaseContext caseContext,
        CancellationToken cancellationToken = default)
    {
        var matches = new List<TextSearchMatch>();
        var sources = new List<ToolProvenanceSource>();
        var truncated = false;
        var regex = input.UseRegularExpression
            ? new Regex(
                input.Query,
                RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(_limits.SearchRegexTimeoutMilliseconds))
            : null;
        var searchPath = ToolPathRules.NormalizeAndValidateForTool(input.Path ?? ".", context.Invocation, Definition.Id, caseContext: caseContext);
        var scratchpadSearch = ToolPathRules.IsWithinScratchpad(input.Path ?? ".", context.Invocation, caseContext: caseContext);
        var yolo = context.Invocation.PolicyBinding?.YoloMode.IsEnabled == true;
        var repositoryPath = scratchpadSearch
            ? context.Invocation.Scratchpad.RootPath!
            : yolo ? context.Invocation.RepositoryPath : ToolPathRules.NormalizeAndValidate(".", context.Invocation, caseContext: caseContext);
        if (yolo && !RepositoryPathPolicy.ContainsPath(repositoryPath, searchPath))
        {
            repositoryPath = Directory.Exists(searchPath) ? searchPath : Path.GetDirectoryName(searchPath) ?? repositoryPath;
        }

        if (!File.Exists(searchPath) && !Directory.Exists(searchPath))
        {
            throw new FileNotFoundException("The search path does not exist.", searchPath);
        }

        var maximumMatches = ResolveMaximumMatches(input);
        var ripgrepAttempt = await TryExecuteRipgrepAsync(
            input,
            context,
            repositoryPath,
            searchPath,
            maximumMatches,
            scratchpadSearch,
            caseContext,
            cancellationToken);
        if (ripgrepAttempt.Execution is not null)
        {
            return ripgrepAttempt.Execution;
        }

        // Fall back to managed matching over the available ignore-aware file inventory.
        var fileSet = await GetManagedSearchFilesAsync(
            repositoryPath,
            searchPath,
            context,
            scratchpadSearch,
            caseContext,
            cancellationToken);
        truncated = fileSet.IsTruncated;
        foreach (var path in fileSet.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(repositoryPath, path)
                .Replace('\\', '/');
            if ((!yolo && relative.Split('/').Any(IsManagedSearchExcludedDirectory))
                || ToolPathRules.ContainsReservedWindowsDeviceName(relative)
                || (!yolo && ToolPathRules.IsProhibited(relative, context.Invocation.ProhibitedPaths, context.Invocation.RepositoryPath, caseContext))
                || IsUnsupportedSearchFile(path)
                || !MatchesSearchGlob(input.Glob, relative))
            {
                continue;
            }

            try
            {
                if (IsManagedSearchLinkOrReparsePoint(path)
                    || new FileInfo(path).Length > _limits.SearchMaximumBytes)
                {
                    continue;
                }

                var lineNumber = 0;
                await foreach (var line in File.ReadLinesAsync(path, cancellationToken))
                {
                    lineNumber++;
                    var match = regex?.Match(line);
                    var column = regex is null
                        ? line.IndexOf(input.Query, StringComparison.OrdinalIgnoreCase)
                        : match is { Success: true }
                            ? match.Index
                            : -1;
                    if (column < 0)
                    {
                        continue;
                    }

                    if (matches.Count == maximumMatches)
                    {
                        truncated = true;
                        break;
                    }

                    var projectedPath = !scratchpadSearch && !RepositoryPathPolicy.ContainsPath(context.Invocation.RepositoryPath, path)
                        ? path : relative;
                    matches.Add(new TextSearchMatch(projectedPath, lineNumber, column + 1, line));
                    sources.Add(new ToolProvenanceSource("file", projectedPath, $"L{lineNumber}"));
                }
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (truncated)
            {
                break;
            }
        }

        var warning = ripgrepAttempt.FallbackWarning;
        if (fileSet.IsTruncated)
        {
            const string inventoryWarning =
                "The ignore-aware managed search file inventory was truncated; results may be incomplete.";
            warning = string.IsNullOrEmpty(warning)
                ? inventoryWarning
                : $"{warning} {inventoryWarning}";
        }

        return new ToolExecution<SearchTextOutput>(
            new SearchTextOutput(matches, truncated, warning),
            sources,
            truncated);
    }

    /// <inheritdoc />
    protected override string DescribeActivity(SearchTextInput input)
    {
        return $"{input.Query} in {input.Path ?? "."}";
    }

    /// <inheritdoc />
    protected override void ValidateInput(SearchTextInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Query);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Glob);
        if (input.Query.Length > _limits.SearchMaximumQueryCharacters || input.MaximumMatches < 0)
        {
            throw new ToolArgumentValidationException(
                _prompts.Render(
                    PromptFileNames.CorrectionSearchBounds,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["MaximumQueryCharacters"] = _limits.SearchMaximumQueryCharacters.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["MaximumMatches"] = _limits.SearchMaxMatches.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                    }));
        }

        if (input.UseRegularExpression)
        {
            try
            {
                _ = new Regex(input.Query, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(_limits.SearchRegexTimeoutMilliseconds));
            }
            catch (ArgumentException exception)
            {
                throw new ToolArgumentValidationException("query is not a valid regular expression.", exception);
            }
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        SearchTextInput input,
        ToolInvocationContext context)
    {
        // Declare the requested resource; policy admission and execution validate it at their own boundaries.
        return [input.Path ?? "."];
    }

    private int ResolveMaximumMatches(SearchTextInput input)
    {
        return input.MaximumMatches > 0
            ? Math.Min(input.MaximumMatches, _limits.SearchMaxMatches)
            : Math.Min(_limits.SearchDefaultMatches, _limits.SearchMaxMatches);
    }

    private async Task<RipgrepSearchAttempt> TryExecuteRipgrepAsync(
        SearchTextInput input,
        ToolExecutionContext context,
        string repositoryPath,
        string searchPath,
        int maximumMatches,
        bool scratchpadSearch,
        RepositoryPathCaseContext caseContext,
        CancellationToken cancellationToken)
    {
        if (_processManager is null)
        {
            return new RipgrepSearchAttempt(
                null,
                "Ripgrep process execution is unavailable; used the managed text-search fallback.");
        }

        if (input.Glob.StartsWith('!'))
        {
            throw new ToolArgumentValidationException("glob must be an inclusion pattern, not an exclusion pattern.");
        }

        var arguments = new List<string>
        {
            "--json",
            "--color=never",
            "--hidden",
            $"--max-filesize={_limits.SearchMaximumBytes}",
            $"--max-count={maximumMatches}",
            "--iglob=!**/*.db",
            "--iglob=!**/*.db-shm",
            "--iglob=!**/*.db-wal",
            "--iglob=!**/*.sqlite",
            "--iglob=!**/*.sqlite3",
        };
        var yolo = context.Invocation.PolicyBinding?.YoloMode.IsEnabled == true;
        if (scratchpadSearch || yolo)
        {
            arguments.Add("--no-ignore");
        }

        foreach (var excludedDirectory in yolo ? [] : _searchExcludedDirectories)
        {
            arguments.Add($"--iglob=!**/{excludedDirectory}/**");
        }

        foreach (var prohibitedPath in scratchpadSearch || yolo ? [] : context.Invocation.ProhibitedPaths)
        {
            if (TryCreateRipgrepExclusionGlob(prohibitedPath, out var exclusionGlob))
            {
                arguments.Add($"--iglob=!{exclusionGlob}");
            }
        }

        if (!input.UseRegularExpression)
        {
            arguments.Add("--fixed-strings");
            arguments.Add("--ignore-case");
        }

        if (!string.Equals(input.Glob, "*", StringComparison.Ordinal))
        {
            arguments.Add($"--iglob={input.Glob}");
        }

        arguments.Add("--regexp");
        arguments.Add(input.Query);
        arguments.Add("--");
        arguments.Add(Path.GetRelativePath(repositoryPath, searchPath));

        ProcessExecutionResult result;
        try
        {
            result = await _processManager.RunAsync(
                new ProcessExecutionRequest
                {
                    ToolInvocationId = context.ToolInvocationId,
                    RunId = context.RunId,
                    FileName = _ripgrepExecutable,
                    Arguments = arguments,
                    WorkingDirectory = repositoryPath,
                    Timeout = TimeSpan.FromMilliseconds(_limits.SearchProcessTimeoutMilliseconds),
                    MaximumOutputCharacters = Definition.MaximumOutputBytes,
                    StandardOutputFormat = ProcessStandardOutputFormat.RipgrepJsonLines,
                    Origin = ProcessRequestOrigin.Host,
                },
                cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return new RipgrepSearchAttempt(
                null,
                "Ripgrep was not found; used the managed text-search fallback.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is 2 or 3)
        {
            return new RipgrepSearchAttempt(
                null,
                "Ripgrep was not found; used the managed text-search fallback.");
        }

        if (result.TimedOut)
        {
            throw new TimeoutException("The ripgrep search exceeded its 25-second timeout.");
        }

        if (result.ExitCode is not 0 and not 1)
        {
            throw new InvalidOperationException(
                $"Ripgrep exited with code {result.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}.");
        }

        var matches = new List<TextSearchMatch>();
        var sources = new List<ToolProvenanceSource>();
        var truncated = result.StandardOutputTruncated;
        var records = result.StandardOutput.Split('\n');
        for (var index = 0; index < records.Length; index++)
        {
            var trimmed = records[index].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(trimmed);
            }
            catch (JsonException) when (result.StandardOutputTruncated
                && index == records.Length - 1
                && !result.StandardOutput.EndsWith('\n'))
            {
                break;
            }

            using (document)
            {
                var root = document.RootElement;
                if (!root.TryGetProperty("type", out var type)
                    || !string.Equals(type.GetString(), "match", StringComparison.Ordinal)
                    || !root.TryGetProperty("data", out var data)
                    || !TryReadRipgrepText(data, "path", out var relative)
                    || !TryReadRipgrepSanitizedPath(data, out var projectedRelative)
                    || !TryReadRipgrepText(data, "lines", out var text)
                    || !data.TryGetProperty("line_number", out var lineNumber)
                    || !lineNumber.TryGetInt32(out var line)
                    || !TryReadRipgrepColumn(data, out var column))
                {
                    continue;
                }

                if (relative.StartsWith("./", StringComparison.Ordinal)
                    || relative.StartsWith(".\\", StringComparison.Ordinal))
                {
                    relative = relative[2..];
                }

                relative = relative.Replace('\\', '/');

                // Authorize the raw match path independently of its sanitized display projection.
                string matchedPath;
                try
                {
                    var candidate = Path.GetFullPath(relative, repositoryPath);
                    matchedPath = ToolPathRules.NormalizeAndValidateForTool(
                        candidate,
                        context.Invocation,
                        Definition.Id,
                        caseContext: caseContext);
                }
                catch (Exception exception) when (
                    exception is ToolArgumentValidationException
                        or UnauthorizedAccessException
                        or IOException)
                {
                    continue;
                }

                if (!IsWithinSearchPath(matchedPath, searchPath))
                {
                    continue;
                }

                relative = Path.GetRelativePath(repositoryPath, matchedPath).Replace('\\', '/');
                projectedRelative = scratchpadSearch
                    ? Path.GetRelativePath(repositoryPath, matchedPath).Replace('\\', '/')
                    : !RepositoryPathPolicy.ContainsPath(context.Invocation.RepositoryPath, matchedPath)
                        ? Path.GetFullPath(NormalizeProjectedRipgrepPath(projectedRelative), repositoryPath)
                        : NormalizeProjectedRipgrepPath(projectedRelative);
                if (matches.Count == maximumMatches)
                {
                    truncated = true;
                    break;
                }

                matches.Add(new TextSearchMatch(projectedRelative, line, column, text.TrimEnd('\r', '\n')));
                sources.Add(new ToolProvenanceSource("file", projectedRelative, $"L{line}"));
            }
        }

        return new RipgrepSearchAttempt(
            new ToolExecution<SearchTextOutput>(
                new SearchTextOutput(matches, truncated),
                sources,
                truncated),
            null);
    }

    private static bool TryReadRipgrepText(JsonElement data, string propertyName, out string value)
    {
        value = string.Empty;
        if (!data.TryGetProperty(propertyName, out var container)
            || !container.TryGetProperty("text", out var text)
            || text.GetString() is not { } textValue)
        {
            return false;
        }

        value = textValue;
        return true;
    }

    private static bool TryReadRipgrepSanitizedPath(JsonElement data, out string value)
    {
        value = string.Empty;
        if (!data.TryGetProperty("path", out var container))
        {
            return false;
        }

        if (container.TryGetProperty("sanitizedText", out var sanitizedText)
            && sanitizedText.GetString() is { } sanitizedValue)
        {
            value = sanitizedValue;
            return true;
        }

        if (container.TryGetProperty("text", out var text)
            && text.GetString() is { } textValue)
        {
            value = textValue;
            return true;
        }

        return false;
    }

    private static string NormalizeProjectedRipgrepPath(string relative)
    {
        if (relative.StartsWith("./", StringComparison.Ordinal)
            || relative.StartsWith(".\\", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        return relative.Replace('\\', '/');
    }

    private static bool TryReadRipgrepColumn(JsonElement data, out int column)
    {
        column = 1;
        if (!data.TryGetProperty("submatches", out var submatches)
            || submatches.ValueKind != JsonValueKind.Array
            || submatches.GetArrayLength() == 0)
        {
            return true;
        }

        var first = submatches[0];
        if (!first.TryGetProperty("start", out var start)
            || !start.TryGetInt32(out var zeroBasedColumn))
        {
            return false;
        }

        column = zeroBasedColumn + 1;
        return true;
    }

    private async Task<SearchFileSet> GetManagedSearchFilesAsync(
        string repositoryPath,
        string searchPath,
        ToolExecutionContext context,
        bool scratchpadSearch,
        RepositoryPathCaseContext caseContext,
        CancellationToken cancellationToken)
    {
        var yolo = context.Invocation.PolicyBinding?.YoloMode.IsEnabled == true;
        if (scratchpadSearch || yolo)
        {
            return new SearchFileSet(
                File.Exists(searchPath) ? [searchPath] : EnumerateSearchFiles(searchPath, yolo),
                false);
        }

        var gitFileSet = await TryEnumerateGitSearchFilesAsync(
            repositoryPath,
            context,
            caseContext,
            cancellationToken);
        if (gitFileSet is not null)
        {
            return new SearchFileSet(
                [.. gitFileSet.Paths.Where(path => IsWithinSearchPath(path, searchPath))],
                gitFileSet.IsTruncated);
        }

        return new SearchFileSet(
            File.Exists(searchPath) ? [searchPath] : EnumerateSearchFiles(searchPath),
            false);
    }

    private async Task<SearchFileSet?> TryEnumerateGitSearchFilesAsync(
        string repositoryPath,
        ToolExecutionContext context,
        RepositoryPathCaseContext caseContext,
        CancellationToken cancellationToken)
    {
        if (_processManager is null)
        {
            return null;
        }

        ProcessExecutionResult result;
        try
        {
            result = await _processManager.RunAsync(
                new ProcessExecutionRequest
                {
                    ToolInvocationId = context.ToolInvocationId,
                    RunId = context.RunId,
                    FileName = "git",
                    Arguments =
                    [
                        "--no-pager",
                        "-c",
                        "color.ui=false",
                        "-c",
                        "core.pager=cat",
                        "-c",
                        "core.quotepath=false",
                        "-c",
                        "core.fsmonitor=false",
                        "ls-files",
                        "--cached",
                        "--others",
                        "--exclude-standard",
                        "-z",
                    ],
                    WorkingDirectory = repositoryPath,
                    Timeout = TimeSpan.FromSeconds(10),
                    MaximumOutputCharacters = Definition.MaximumOutputBytes,
                    EnvironmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["GIT_OPTIONAL_LOCKS"] = "0",
                        ["GIT_TERMINAL_PROMPT"] = "0",
                        ["GIT_CONFIG_NOSYSTEM"] = "1",
                    },
                    Origin = ProcessRequestOrigin.Host,
                },
                cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is 2 or 3)
        {
            return null;
        }

        if (result.TimedOut || result.ExitCode != 0)
        {
            return null;
        }

        var relativePaths = result.StandardOutput.Split('\0');
        var pathCount = relativePaths.Length;
        if (result.StandardOutputTruncated && !result.StandardOutput.EndsWith('\0'))
        {
            pathCount--;
        }

        var paths = new List<string>(pathCount);
        for (var index = 0; index < pathCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = relativePaths[index];
            if (relativePath.Length == 0)
            {
                continue;
            }

            try
            {
                var normalizedPath = ToolPathRules.NormalizeAndValidate(relativePath, context.Invocation, caseContext: caseContext);
                if (!IsManagedSearchLinkOrReparsePoint(normalizedPath))
                {
                    paths.Add(normalizedPath);
                }
            }
            catch (Exception exception) when (
                exception is ToolArgumentValidationException
                    or UnauthorizedAccessException
                    or IOException)
            {
                continue;
            }
        }

        return new SearchFileSet(paths, result.StandardOutputTruncated);
    }

    private static bool IsWithinSearchPath(string path, string searchPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (File.Exists(searchPath))
        {
            return path.Equals(searchPath, comparison);
        }

        var root = Path.TrimEndingDirectorySeparator(searchPath);
        return path.Equals(root, comparison)
            || path.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    private static bool TryCreateRipgrepExclusionGlob(
        string prohibitedPattern,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? exclusionGlob)
    {
        exclusionGlob = null;
        var pattern = prohibitedPattern.Replace('\\', '/').Trim().TrimStart('/');
        if (pattern.Length == 0 || ContainsRipgrepOnlyGlobSyntax(pattern))
        {
            return false;
        }

        if (pattern.EndsWith('/'))
        {
            pattern += "**";
        }

        exclusionGlob = pattern;
        return true;
    }

    private static bool ContainsRipgrepOnlyGlobSyntax(string pattern)
    {
        return pattern.Contains('[')
            || pattern.Contains(']')
            || pattern.Contains('{')
            || pattern.Contains('}')
            || pattern.Contains('!');
    }

    private static bool MatchesSearchGlob(string glob, string relativePath)
    {
        var ignoreCase = OperatingSystem.IsWindows();
        if (FileSystemName.MatchesSimpleExpression(glob, relativePath, ignoreCase))
        {
            return true;
        }

        if (glob.Contains('/') || glob.Contains('\\'))
        {
            return false;
        }

        var fileName = Path.GetFileName(relativePath);
        return FileSystemName.MatchesSimpleExpression(glob, fileName, ignoreCase);
    }

    private static bool IsManagedSearchLinkOrReparsePoint(string path)
    {
        var file = new FileInfo(path);
        return file.LinkTarget is not null
            || (file.Attributes & FileAttributes.ReparsePoint) != 0;
    }

    private static bool IsManagedSearchExcludedDirectory(string segment)
    {
        return _searchExcludedDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsUnsupportedSearchFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".db", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".db-shm", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".db-wal", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sqlite3", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateSearchFiles(string repositoryPath, bool includeExcludedDirectories = false)
    {
        var files = new FileSystemEnumerable<string>(
            repositoryPath,
            static (ref entry) => entry.ToFullPath(),
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            })
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref entry) =>
            {
                var name = entry.FileName.ToString();
                return (includeExcludedDirectories || !IsManagedSearchExcludedDirectory(name))
                    && !ToolPathRules.ContainsReservedWindowsDeviceName(name);
            },
        };
        return files;
    }

    private sealed record RipgrepSearchAttempt(
        ToolExecution<SearchTextOutput>? Execution,
        string? FallbackWarning);

    private sealed record SearchFileSet(
        IEnumerable<string> Paths,
        bool IsTruncated);
}

/// <summary>Input for read-only Git status.</summary>
public sealed record GitStatusInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }
}

/// <summary>Normalized Git status output.</summary>
public sealed record GitStatusOutput(
    string Branch,
    IReadOnlyList<string> Entries,
    bool IsTruncated);

/// <summary>Gets machine-readable read-only Git status through the process manager.</summary>
public sealed class GitStatusTool : Tool<GitStatusInput, GitStatusOutput>
{
    private readonly ToolDefinition _definition;
    private readonly IProcessManager _processManager;

    /// <summary>Initializes a new instance of the <see cref="GitStatusTool"/> class.</summary>
    public GitStatusTool(IProcessManager processManager, IPromptLoader promptLoader)
    {
        ArgumentNullException.ThrowIfNull(processManager);
        ArgumentNullException.ThrowIfNull(promptLoader);
        _definition = ToolDefinitionFactory.Create<GitStatusInput, GitStatusOutput>(
            "git_status",
            () => promptLoader.Get(PromptFileNames.ToolGitStatusDescription),
            ToolCategory.GitInspection,
            RepositoryTrustLevel.TrustedRead,
            ApprovalLevel.None,
            ToolSideEffect.ReadOnly,
            TimeSpan.FromSeconds(15),
            128 * 1024);
        _processManager = processManager;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<GitStatusOutput>> ExecuteAsync(
        GitStatusInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var repositoryPath = ToolPathRules.NormalizeAndValidate(".", context.Invocation);
        var result = await _processManager.RunAsync(
            new ProcessExecutionRequest
            {
                ToolInvocationId = context.ToolInvocationId,
                RunId = context.RunId,
                FileName = "git",
                Arguments = ["status", "--short", "--branch", "--untracked-files=normal"],
                WorkingDirectory = repositoryPath,
                Timeout = context.GetRemainingExecutionTimeout(Definition.Timeout),
                MaximumOutputCharacters = Definition.MaximumOutputBytes / 2,
                Origin = ProcessRequestOrigin.Host,
            },
            cancellationToken);
        if (result.TimedOut)
        {
            throw new TimeoutException("Git status exceeded its execution timeout.");
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Git status exited with code {result.ExitCode}: {result.StandardError}");
        }

        var lines = result.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var branch = lines.FirstOrDefault(line => line.StartsWith("## ", StringComparison.Ordinal))
            ?? string.Empty;
        string[] entries = [.. lines.Where(line => !line.StartsWith("## ", StringComparison.Ordinal))];
        entries = [.. entries
            .Where(line => !ToolPathRules.IsProhibited(
                line.Length > 3 ? line[3..].Trim('"') : line,
                context.Invocation.ProhibitedPaths,
                context.Invocation.RepositoryPath))];
        var truncated = result.StandardOutputTruncated || result.StandardErrorTruncated;
        return new ToolExecution<GitStatusOutput>(
            new GitStatusOutput(branch, entries, truncated),
            [new ToolProvenanceSource("git", repositoryPath)],
            truncated);
    }

    /// <inheritdoc />
    protected override void ValidateInput(GitStatusInput input)
    {
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        GitStatusInput input,
        ToolInvocationContext context)
    {
        return [context.RepositoryPath];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(GitStatusInput input)
    {
        return "git";
    }
}

/// <summary>Input for semantic symbol lookup.</summary>
public sealed record FindSymbolInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Declaration name.</summary>
    public required string Query { get; init; }
}

/// <summary>Input for reference lookup.</summary>
public sealed record FindReferencesInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Stable symbol identity returned by find_symbol.</summary>
    public required string SymbolId { get; init; }
}

/// <summary>Input for implementation lookup.</summary>
public sealed record FindImplementationsInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Stable symbol identity returned by find_symbol.</summary>
    public required string SymbolId { get; init; }
}

/// <summary>Compiler-aware declaration search tool.</summary>
public sealed class FindSymbolTool : Tool<FindSymbolInput, IReadOnlyList<SymbolResult>>
{
    private readonly ToolDefinition _definition;
    private readonly ISemanticEngineResolver _semanticEngine;
    private readonly ToolLimits _limits;

    /// <summary>Initializes a new instance of the <see cref="FindSymbolTool"/> class.</summary>
    public FindSymbolTool(
        ISemanticEngineResolver semanticEngine,
        IPromptLoader promptLoader,
        ToolLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(semanticEngine);
        ArgumentNullException.ThrowIfNull(promptLoader);
        _definition = ToolDefinitionFactory.Create<FindSymbolInput, IReadOnlyList<SymbolResult>>(
            "find_symbol",
            () => promptLoader.Get(PromptFileNames.ToolFindSymbolDescription),
            ToolCategory.SemanticSearch,
            RepositoryTrustLevel.TrustedBuild,
            ApprovalLevel.None,
            ToolSideEffect.ReadOnly,
            TimeSpan.FromSeconds(30),
            256 * 1024) with
        { VisibleToScriptingHost = true };
        _semanticEngine = semanticEngine;
        _limits = limits ?? ToolLimits.Default;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<IReadOnlyList<SymbolResult>>> ExecuteAsync(
        FindSymbolInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        _ = ToolPathRules.NormalizeAndValidate(".", context.Invocation);
        var workspaceId = context.Invocation.WorkspaceId
            ?? throw new InvalidOperationException("Semantic symbol search requires an opened workspace.");
        var results = await _semanticEngine.FindSymbolsAsync(
            workspaceId,
            input.Query,
            cancellationToken);
        SymbolResult[] allowed = [.. results.Where(result => LegacySemanticToolOutput.IsAllowed(
            result.Location,
            context.Invocation))];
        SymbolResult[] selected = [.. allowed.Take(_limits.FindSymbolMaxResults)];
        var truncated = results.Count > selected.Length;
        return new ToolExecution<IReadOnlyList<SymbolResult>>(
            selected,
            selected.Select(result => new ToolProvenanceSource(
                "symbol",
                result.Symbol.Id,
                $"{result.Location.FilePath}:L{result.Location.Range.StartLine}"))
                .ToArray(),
            truncated,
            LegacySemanticToolOutput.Render(selected, truncated, _limits.SemanticMaximumModelResults));
    }

    /// <inheritdoc />
    protected override string DescribeActivity(FindSymbolInput input)
    {
        return input.Query;
    }

    /// <inheritdoc />
    protected override void ValidateInput(FindSymbolInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Query);
        if (input.Query.Length > 256)
        {
            throw new ToolArgumentValidationException("query exceeds 256 characters.");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        FindSymbolInput input,
        ToolInvocationContext context)
    {
        return [context.RepositoryPath];
    }
}

/// <summary>Compiler-aware reference search tool with host-selected degraded fallback.</summary>
public sealed class FindReferencesTool : Tool<FindReferencesInput, IReadOnlyList<ReferenceResult>>
{
    private readonly ToolDefinition _definition;
    private readonly ISemanticEngineResolver _semanticEngine;
    private readonly ToolLimits _limits;

    /// <summary>Initializes a new instance of the <see cref="FindReferencesTool"/> class.</summary>
    public FindReferencesTool(
        ISemanticEngineResolver semanticEngine,
        IPromptLoader promptLoader,
        ToolLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(semanticEngine);
        ArgumentNullException.ThrowIfNull(promptLoader);
        _definition = ToolDefinitionFactory.Create<FindReferencesInput, IReadOnlyList<ReferenceResult>>(
            "find_references",
            () => promptLoader.Get(PromptFileNames.ToolFindReferencesDescription),
            ToolCategory.SemanticSearch,
            RepositoryTrustLevel.TrustedRead,
            ApprovalLevel.None,
            ToolSideEffect.ReadOnly,
            TimeSpan.FromSeconds(30),
            256 * 1024) with
        { VisibleToScriptingHost = true };
        _semanticEngine = semanticEngine;
        _limits = limits ?? ToolLimits.Default;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<IReadOnlyList<ReferenceResult>>> ExecuteAsync(
        FindReferencesInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        _ = ToolPathRules.NormalizeAndValidate(".", context.Invocation);
        var workspaceId = context.Invocation.WorkspaceId
            ?? throw new InvalidOperationException("Semantic reference search requires an opened workspace.");
        var results = await _semanticEngine.FindReferencesAsync(
            workspaceId,
            input.SymbolId,
            allowTextFallback: true,
            cancellationToken);
        ReferenceResult[] allowed = [.. results.Where(result => LegacySemanticToolOutput.IsAllowed(
            result.Location,
            context.Invocation))];
        ReferenceResult[] selected = [.. allowed.Take(_limits.FindReferencesMaxResults)];
        var truncated = results.Count > selected.Length;
        return new ToolExecution<IReadOnlyList<ReferenceResult>>(
            selected,
            selected.Select(result => new ToolProvenanceSource(
                "reference",
                result.Symbol.Id,
                $"{result.Location.FilePath}:L{result.Location.Range.StartLine}"))
                .ToArray(),
            truncated,
            LegacySemanticToolOutput.Render(selected, truncated, _limits.SemanticMaximumModelResults));
    }

    /// <inheritdoc />
    protected override string DescribeActivity(FindReferencesInput input)
    {
        return input.SymbolId;
    }

    /// <inheritdoc />
    protected override void ValidateInput(FindReferencesInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.SymbolId);
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        FindReferencesInput input,
        ToolInvocationContext context)
    {
        return [context.RepositoryPath];
    }
}

/// <summary>Compiler-aware implementation search tool.</summary>
public sealed class FindImplementationsTool : Tool<FindImplementationsInput, IReadOnlyList<ImplementationResult>>
{
    private readonly ToolDefinition _definition;
    private readonly ISemanticEngineResolver _semanticEngine;
    private readonly ToolLimits _limits;

    /// <summary>Initializes a new instance of the <see cref="FindImplementationsTool"/> class.</summary>
    public FindImplementationsTool(
        ISemanticEngineResolver semanticEngine,
        IPromptLoader promptLoader,
        ToolLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(semanticEngine);
        ArgumentNullException.ThrowIfNull(promptLoader);
        _definition = ToolDefinitionFactory.Create<FindImplementationsInput, IReadOnlyList<ImplementationResult>>(
            "find_implementations",
            () => promptLoader.Get(PromptFileNames.ToolFindImplementationsDescription),
            ToolCategory.SemanticSearch,
            RepositoryTrustLevel.TrustedBuild,
            ApprovalLevel.None,
            ToolSideEffect.ReadOnly,
            TimeSpan.FromSeconds(30),
            256 * 1024);
        _semanticEngine = semanticEngine;
        _limits = limits ?? ToolLimits.Default;
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<IReadOnlyList<ImplementationResult>>> ExecuteAsync(
        FindImplementationsInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        _ = ToolPathRules.NormalizeAndValidate(".", context.Invocation);
        var workspaceId = context.Invocation.WorkspaceId
            ?? throw new InvalidOperationException(
                "Semantic implementation search requires an opened workspace.");
        var results = await _semanticEngine.FindImplementationsAsync(
            workspaceId,
            input.SymbolId,
            cancellationToken);
        ImplementationResult[] allowed = [.. results.Where(result => LegacySemanticToolOutput.IsAllowed(
            result.Location,
            context.Invocation))];
        ImplementationResult[] selected = [.. allowed.Take(_limits.FindImplementationsMaxResults)];
        var truncated = results.Count > selected.Length;
        return new ToolExecution<IReadOnlyList<ImplementationResult>>(
            selected,
            selected.Select(result => new ToolProvenanceSource(
                "implementation",
                result.Symbol.Id,
                $"{result.Location.FilePath}:L{result.Location.Range.StartLine}"))
                .ToArray(),
            truncated,
            LegacySemanticToolOutput.Render(selected, truncated, _limits.SemanticMaximumModelResults));
    }

    /// <inheritdoc />
    protected override string DescribeActivity(FindImplementationsInput input)
    {
        return input.SymbolId;
    }

    /// <inheritdoc />
    protected override void ValidateInput(FindImplementationsInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.SymbolId);
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        FindImplementationsInput input,
        ToolInvocationContext context)
    {
        return [context.RepositoryPath];
    }
}

/// <summary>Input for bounded shell-command execution.</summary>
public sealed record RunProcessInput : IConceptToolInput
{
    /// <inheritdoc />
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Shell command to execute in the repository root.</summary>
    public required string Command { get; init; }

    /// <summary>Optional repository-relative or absolute working directory; defaults to the repository root.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets the immutable host preparation; this is never accepted from tool JSON.</summary>
    [JsonIgnore]
    internal PreparedShellCommand? PreparedCommand { get; init; }
}

/// <summary>Runs one bounded command through a configured allow-listed shell.</summary>
public sealed partial class RunProcessTool : Tool<RunProcessInput, ProcessExecutionResult>, IToolTimeoutPolicy
{
    private readonly ToolDefinition _definition;
    private readonly IProcessManager _processManager;
    private readonly ToolLimits _limits;
    private readonly string _shellExecutable;
    private readonly IPromptLoader _prompts;

    /// <summary>Initializes a new instance of the <see cref="RunProcessTool"/> class.</summary>
    public RunProcessTool(
        IProcessManager processManager,
        IPromptLoader promptLoader,
        ToolLimits? limits = null,
        bool requireApproval = true,
        string? shellExecutable = null)
    {
        ArgumentNullException.ThrowIfNull(processManager);
        ArgumentNullException.ThrowIfNull(promptLoader);
        _processManager = processManager;
        _prompts = promptLoader;
        _limits = limits ?? ToolLimits.Default;
        _shellExecutable = string.IsNullOrWhiteSpace(shellExecutable)
            ? OperatingSystem.IsWindows() ? "powershell" : "bash"
            : shellExecutable.Trim();
        _definition = ToolDefinitionFactory.Create<RunProcessInput, ProcessExecutionResult>(
            "run_process",
            () => promptLoader.Render(
                PromptFileNames.ToolRunProcessDescription,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ShellLanguage"] = GetShellLanguage(_shellExecutable),
                }),
            ToolCategory.ProcessExecution,
            RepositoryTrustLevel.TrustedBuild,
            requireApproval ? ApprovalLevel.User : ApprovalLevel.None,
            ToolSideEffect.ExecutesCode,
            TimeSpan.FromSeconds(Math.Min(_limits.RunProcessDefaultTimeoutSeconds, _limits.RunProcessMaxTimeoutSeconds)),
            256 * 1024) with
        { NumberOfExactToolInvocationsPerTurn = _limits.RunProcessNumberOfExactToolInvocationsPerTurn };
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<ProcessExecutionResult>> ExecuteAsync(
        RunProcessInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var prepared = (context.Invocation.PolicyBinding?.YoloMode.IsEnabled == true
            ? Prepare(input, context.Invocation).PreparedCommand : input.PreparedCommand)
            ?? throw new UnauthorizedAccessException(ShellCommandPreparation.DenialReasonCode);
        if (input.Command != prepared.OriginalCommand
            || prepared.IsRaw != (context.Invocation.PolicyBinding?.YoloMode.IsEnabled == true)
            || !RepositoryPathPolicy.PathsEqual(prepared.WorkingDirectory, Path.GetFullPath(input.WorkingDirectory ?? ".", context.Invocation.RepositoryPath)))
        {
            throw new UnauthorizedAccessException(ShellCommandPreparation.DenialReasonCode);
        }

        var workingDirectory = prepared.WorkingDirectory;
        var fallback = TimeSpan.FromSeconds(context.Invocation.SecurityPolicy?.ResourceLimits.GetValueOrDefault(
            "tools:runProcess:defaultTimeoutSeconds", _limits.RunProcessDefaultTimeoutSeconds) ?? _limits.RunProcessDefaultTimeoutSeconds);
        var timeout = context.ExecutionTimeout is null
            ? ((IToolTimeoutPolicy)this).ResolveTimeout(context.Invocation, fallback)
            : context.GetRemainingExecutionTimeout(fallback);

        var result = await _processManager.RunAsync(
            new ProcessExecutionRequest
            {
                ToolInvocationId = context.ToolInvocationId,
                RunId = context.RunId,
                FileName = prepared.Launch.FileName,
                Arguments = prepared.Launch.Arguments,
                PreparedLaunch = prepared.Launch,
                WorkingDirectory = workingDirectory,
                Timeout = timeout,
                MaximumOutputCharacters = Definition.MaximumOutputBytes / 2,
                Origin = ProcessRequestOrigin.Model,
            },
            cancellationToken);
        if (result.TimedOut)
        {
            throw new TimeoutException(
                $"Shell command exceeded its {(context.ExecutionTimeout ?? timeout).TotalSeconds}-second timeout.");
        }

        var truncated = result.StandardOutputTruncated || result.StandardErrorTruncated;
        return new ToolExecution<ProcessExecutionResult>(
            result,
            [new ToolProvenanceSource("process", _shellExecutable)],
            truncated);
    }

    /// <inheritdoc />
    TimeSpan IToolTimeoutPolicy.ResolveTimeout(ToolInvocationContext context, TimeSpan configuredTimeout)
    {
        var maximum = TimeSpan.FromSeconds(context.SecurityPolicy?.ResourceLimits.GetValueOrDefault(
            "tools:runProcess:maxTimeoutSeconds", _limits.RunProcessMaxTimeoutSeconds) ?? _limits.RunProcessMaxTimeoutSeconds);
        return configuredTimeout == Timeout.InfiniteTimeSpan || configuredTimeout > maximum ? maximum : configuredTimeout;
    }

    /// <summary>Gets generic model feedback from the deployed prompt catalog.</summary>
    internal string CommandDenialMessage => _prompts.Get(PromptFileNames.CorrectionRunProcessDenied);

    /// <summary>Gets unquoted-metacharacter denial feedback naming the denied shell character.</summary>
    internal string UnquotedMetacharacterDenialMessage(char metacharacter) => _prompts.Render(
        PromptFileNames.CorrectionRunProcessUnquotedMetacharacter,
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Metacharacter"] = metacharacter.ToString(),
        });

    /// <summary>Gets host-owned deterministic preparation environment additions, never tool input.</summary>
    internal IReadOnlyDictionary<string, string> PreparationEnvironment { get; init; } = new Dictionary<string, string>();

    /// <summary>Freezes the validated shell request before approval and execution.</summary>
    internal RunProcessInput Prepare(RunProcessInput input, ToolInvocationContext context)
    {
        var raw = context.PolicyBinding?.YoloMode.IsEnabled == true;
        var candidate = input.WorkingDirectory ?? ".";
        if (input.PreparedCommand is { } prepared
            && prepared.IsRaw == raw && prepared.OriginalCommand == input.Command
            && RepositoryPathPolicy.PathsEqual(prepared.WorkingDirectory, Path.GetFullPath(candidate, context.RepositoryPath)))
        {
            return input;
        }

        var scratchpad = ToolPathRules.IsWithinScratchpad(candidate, context);
        var directory = raw ? Path.GetFullPath(candidate, context.RepositoryPath)
            : scratchpad ? ToolPathRules.NormalizeScratchpadPath(candidate, context) : ToolPathRules.NormalizeAndValidate(candidate, context);
        var additions = scratchpad ? ScriptFilePolicy.TemporaryEnvironment(context.Scratchpad.RootPath ?? throw new UnauthorizedAccessException(ShellCommandPreparation.DenialReasonCode), context.RepositoryPath) : new Dictionary<string, string>();
        var environment = PreparationEnvironment.Concat(additions).ToDictionary(pair => pair.Key, pair => pair.Value, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return input with { PreparedCommand = ShellCommandPreparation.Prepare(input.Command, _shellExecutable, directory, environment, raw) };
    }

    /// <inheritdoc />
    protected override string DescribeActivity(RunProcessInput input)
    {
        return CommandCredentialPattern().Replace(input.Command, "$1[REDACTED]");
    }

    /// <inheritdoc />
    protected override void ValidateInput(RunProcessInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Command);
        if (input.Command.Length > 32 * 1024
            || input.Command.Contains('\0', StringComparison.Ordinal))
        {
            throw new ToolArgumentValidationException(
                "command must be at most 32768 characters without nulls.");
        }
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(
        RunProcessInput input,
        ToolInvocationContext context)
    {
        return [input.WorkingDirectory ?? context.RepositoryPath];
    }

    /// <inheritdoc />
    protected override string? GetExecutable(RunProcessInput input)
    {
        return Path.GetFileName(_shellExecutable);
    }

    [GeneratedRegex(
        "(?i)((?:^|\\s)(?:--?|/)(?:api[-_]?key|authorization|token|access[-_]?token|refresh[-_]?token|client[-_]?secret|password|passwd|pwd)(?:\\s+|[=:]\\s*))(?:\"[^\"]*\"|'[^']*'|[^\\s;&|]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex CommandCredentialPattern();

    private static string GetShellLanguage(string shellExecutable)
    {
        var shellName = Path.GetFileNameWithoutExtension(shellExecutable);
        return shellName.ToLowerInvariant() switch
        {
            "pwsh" or "powershell" => "PowerShell",
            "bash" => "Bash",
            "sh" => "POSIX shell",
            "zsh" => "Z shell",
            "cmd" => "Windows command-shell",
            _ => shellName,
        };
    }
}

/// <summary>Creates versioned built-in tool definitions from host-owned input and output types.</summary>
internal static class ToolDefinitionFactory
{
    private static readonly HashSet<string> _essentialToolIds = new(
        ["list_files", "read_file", "search", "find_symbol", "run_process"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions _schemaOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Creates a built-in definition with the standard execution contract.</summary>
    public static ToolDefinition Create<TInput, TOutput>(
        string id,
        string description,
        ToolCategory category,
        RepositoryTrustLevel requiredTrust,
        ApprovalLevel requiredApproval,
        ToolSideEffect sideEffect,
        TimeSpan timeout,
        int maximumOutputBytes)
    {
        var inputSchema = _schemaOptions.GetJsonSchemaAsNode(
            typeof(TInput),
            new JsonSchemaExporterOptions
            {
                TreatNullObliviousAsNonNullable = true,
            });
        var inputTypeInfo = _schemaOptions.GetTypeInfo(typeof(TInput));
        if (inputTypeInfo.Kind == JsonTypeInfoKind.Object
            && inputTypeInfo.Properties.Count == 0
            && inputSchema is JsonObject inputObject)
        {
            inputObject["properties"] = new JsonObject();
        }

        if (typeof(IConceptToolInput).IsAssignableFrom(typeof(TInput))
            && inputSchema is JsonObject conceptSchema
            && conceptSchema["properties"]?["concepts"] is JsonObject concepts)
        {
            concepts["maxItems"] = MemoryConcepts.MaximumPerInput;
            concepts["description"] = "Optional applicability hints. Use Unicode letters or digits, with single internal hyphens only.";

            // Keep Unicode category validation in MemoryConcepts.Normalize: provider JSON Schema
            // validators do not consistently support Unicode property escapes in regex patterns.
            concepts["items"] = new JsonObject
            {
                ["type"] = "string",
                ["minLength"] = 1,
                ["maxLength"] = MemoryConcepts.MaximumConceptRunes,
            };
        }

        SealObjectSchemas(inputSchema);

        var outputSchema = _schemaOptions.GetJsonSchemaAsNode(
            typeof(TOutput));
        return new()
        {
            Id = id,
            ConceptsAreHints = typeof(IConceptToolInput).IsAssignableFrom(typeof(TInput)) && typeof(TInput) != typeof(MemoriesInput),
            DisplayName = id.Replace('_', ' '),
            Source = "Built-in",
            Essential = _essentialToolIds.Contains(id),
            Version = "1.0",
            Description = description,
            Category = category,
            InputSchema = new ToolSchema(
                    typeof(TInput).Name,
                    1,
                    inputSchema.ToJsonString()),
            OutputSchema = new ToolSchema(
                    typeof(TOutput).Name,
                    1,
                    outputSchema.ToJsonString()),
            RequiredTrust = requiredTrust,
            RequiredApproval = requiredApproval,
            SideEffect = sideEffect,
            Idempotency = ToolIdempotency.Idempotent,
            SupportsCancellation = true,
            Timeout = timeout,
            MaximumOutputBytes = maximumOutputBytes,
            RequiresWorkspace = category == ToolCategory.SemanticSearch,
            Scheduling = CreateSchedulingDescriptor(category, sideEffect),
        };
    }

    /// <summary>Creates a built-in definition whose prose follows the receiving model's captured prompt scope.</summary>
    public static ToolDefinition Create<TInput, TOutput>(
        string id,
        Func<string> description,
        ToolCategory category,
        RepositoryTrustLevel requiredTrust,
        ApprovalLevel requiredApproval,
        ToolSideEffect sideEffect,
        TimeSpan timeout,
        int maximumOutputBytes)
    {
        ArgumentNullException.ThrowIfNull(description);
        return Create<TInput, TOutput>(
            id,
            description(),
            category,
            requiredTrust,
            requiredApproval,
            sideEffect,
            timeout,
            maximumOutputBytes) with
        {
            DescriptionResolver = description,
        };
    }

    /// <summary>Adds a nonnegative minimum to one generated integer hint.</summary>
    internal static ToolDefinition WithNonNegativeIntegerHint(ToolDefinition definition, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        var schema = JsonNode.Parse(definition.InputSchema.JsonSchema)?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no object input schema.");
        var property = schema["properties"]?[propertyName]?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no '{propertyName}' input property.");
        property["minimum"] = 0;
        return definition with
        {
            InputSchema = definition.InputSchema with { JsonSchema = schema.ToJsonString() },
        };
    }

    /// <summary>Adds documentation to named properties in one generated model-facing schema.</summary>
    internal static ToolDefinition WithPropertyDescriptions(
        ToolDefinition definition,
        params (string PropertyName, string Description)[] descriptions)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(descriptions);
        var schema = JsonNode.Parse(definition.InputSchema.JsonSchema)?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no object input schema.");
        foreach ((var propertyName, var description) in descriptions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
            ArgumentException.ThrowIfNullOrWhiteSpace(description);
            var property = schema["properties"]?[propertyName]?.AsObject()
                ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no '{propertyName}' input property.");
            property["description"] = description;
        }

        return definition with
        {
            InputSchema = definition.InputSchema with { JsonSchema = schema.ToJsonString() },
        };
    }

    /// <summary>Constrains one generated string property to closed model-facing values.</summary>
    internal static ToolDefinition WithStringEnum(
        ToolDefinition definition,
        string propertyName,
        string defaultValue,
        params string[] values)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultValue);
        var schema = JsonNode.Parse(definition.InputSchema.JsonSchema)?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no object input schema.");
        var property = schema["properties"]?[propertyName]?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no '{propertyName}' input property.");
        property["type"] = "string";
        property["enum"] = new JsonArray(values.Select(value => JsonValue.Create(value)).ToArray());
        property["default"] = defaultValue;
        return definition with
        {
            InputSchema = definition.InputSchema with { JsonSchema = schema.ToJsonString() },
        };
    }

    /// <summary>Adds bounded nonempty-string constraints to one generated array property.</summary>
    internal static ToolDefinition WithStringArrayBounds(
        ToolDefinition definition,
        string propertyName,
        int maximumItems)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var schema = JsonNode.Parse(definition.InputSchema.JsonSchema)?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no object input schema.");
        var property = schema["properties"]?[propertyName]?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no '{propertyName}' input property.");
        property["maxItems"] = maximumItems;
        var item = property["items"]?.AsObject()
            ?? throw new InvalidOperationException($"Tool '{definition.Id}' has no string items schema for '{propertyName}'.");
        item["minLength"] = 1;
        return definition with
        {
            InputSchema = definition.InputSchema with { JsonSchema = schema.ToJsonString() },
        };
    }

    private static void SealObjectSchemas(JsonNode? schema)
    {
        switch (schema)
        {
            case JsonObject schemaObject:
                if (IsObjectSchema(schemaObject))
                {
                    schemaObject["additionalProperties"] ??= false;
                }

                foreach (var property in schemaObject.ToArray())
                {
                    SealObjectSchemas(property.Value);
                }

                break;
            case JsonArray schemaArray:
                foreach (var item in schemaArray)
                {
                    SealObjectSchemas(item);
                }

                break;
        }
    }

    private static bool IsObjectSchema(JsonObject schemaObject)
    {
        if (schemaObject.ContainsKey("properties"))
        {
            return true;
        }

        return schemaObject["type"] switch
        {
            JsonValue typeValue when typeValue.TryGetValue<string>(out var type) =>
                string.Equals(type, "object", StringComparison.Ordinal),
            JsonArray typeArray => typeArray.OfType<JsonValue>()
                .Any(value => value.TryGetValue<string>(out var type)
                    && string.Equals(type, "object", StringComparison.Ordinal)),
            _ => false,
        };
    }

    private static ToolSchedulingDescriptor CreateSchedulingDescriptor(
        ToolCategory category,
        ToolSideEffect sideEffect)
    {
        var parallelSafe = sideEffect == ToolSideEffect.ReadOnly
            && category is ToolCategory.RepositoryInspection
                or ToolCategory.FileRead
                or ToolCategory.GitInspection
                or ToolCategory.SystemInformation;
        return new ToolSchedulingDescriptor
        {
            ConcurrencyMode = parallelSafe
                ? ToolConcurrencyMode.ParallelSafe
                : category == ToolCategory.SemanticSearch
                    ? ToolConcurrencyMode.SerializedPerResource
                    : ToolConcurrencyMode.SerializedPerRegistration,
            ClaimResolverId = parallelSafe
                ? "builtin-confined-resources-v1"
                : category == ToolCategory.SemanticSearch
                    ? "builtin-semantic-workspace-v1"
                    : "builtin-exclusive-registration-v1",
            MaximumSourceConcurrency = parallelSafe ? 4 : 1,
        };
    }
}
