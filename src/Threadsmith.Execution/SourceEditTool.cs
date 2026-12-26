namespace Threadsmith.Execution;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Threadsmith.Core;
using Threadsmith.Tools;

/// <summary>Ordinary conversation tool using the execution-owned direct edit command.</summary>
public sealed class SourceEditTool : Tool<SourceEditInput, SourceEditReceipt>, IExactMutationAuthorizationTool, IPostSanitizationToolOutputBoundary
{
    private static readonly SourceEditReceiptSerialization _evidenceSerialization = new(ConversationReceiptChecks.MaximumEvidenceBytes);
    private readonly ICommandHandler<ApplySourceEditCommand, SourceEditReceipt> _edits;
    private readonly ToolDefinition _definition;
    private readonly IPromptLoader _prompts;
    private readonly int _maximumMutations;

    /// <summary>Initializes a new instance of the <see cref="SourceEditTool"/> class.</summary>
    public SourceEditTool(ICommandHandler<ApplySourceEditCommand, SourceEditReceipt> edits, IPromptLoader prompts, WorkspaceResourceLimits? limits = null)
    {
        // Validate dependencies and resolve the mutation limit.
        ArgumentNullException.ThrowIfNull(edits);
        ArgumentNullException.ThrowIfNull(prompts);
        _edits = edits;
        _prompts = prompts;
        var effectiveLimits = limits ?? new WorkspaceResourceLimits();
        effectiveLimits.Validate();
        _maximumMutations = effectiveLimits.MaximumMutations;

        // Apply host limits to the advertised mutation schema.
        var schema = JsonNode.Parse(MutationInstructionSchema.Schema)
            ?? throw new InvalidOperationException("Mutation schema is unavailable.");
        var properties = schema["properties"]?.AsObject()
            ?? throw new InvalidOperationException("Mutation properties are unavailable.");
        var mutations = properties["mutations"] ?? throw new InvalidOperationException("Mutation schema has no operations.");
        mutations["minItems"] = 1;
        mutations["maxItems"] = effectiveLimits.MaximumMutations;

        // Advertise the direct-edit tool and its execution requirements.
        _definition = new()
        {
            Id = "edit_source",
            DisplayName = "Edit source",
            Source = "Built-in",
            Version = "1.0.0",
            Description = prompts.Get(PromptFileNames.ToolSourceEditDescription),
            DescriptionResolver = () => prompts.Get(PromptFileNames.ToolSourceEditDescription),
            Category = ToolCategory.FileWrite,
            InputSchema = new(nameof(SourceEditInput), 1, schema.ToJsonString()),
            OutputSchema = new(nameof(SourceEditReceipt), 1, "{\"type\":\"object\"}"),
            RequiredTrust = RepositoryTrustLevel.TrustedMutation,
            RequiredApproval = ApprovalLevel.None,
            SideEffect = ToolSideEffect.WritesFiles,
            Idempotency = ToolIdempotency.Idempotent,
            SupportsCancellation = true,
            Timeout = Timeout.InfiniteTimeSpan,
            MaximumOutputBytes = 65536,
            SubagentAvailable = true,
            RequiresWorkspace = true,
            Scheduling = new()
            {
                ConcurrencyMode = ToolConcurrencyMode.ExclusiveSession,
                ClaimResolverId = "source-edit-session-v1",
            },
        };
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<SourceEditReceipt>> ExecuteAsync(SourceEditInput input, ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        // Reserve enough output capacity to report the proven disk outcome.
        var maximumOutputBytes = context.MaximumOutputBytes ?? Definition.MaximumOutputBytes;

        // Reject output limits that cannot hold the disk outcome.
        if (maximumOutputBytes < 1024)
        {
            throw new ToolArgumentValidationException("edit_source requires maximumOutputBytes of at least 1024 to preserve its disk outcome. No edit was attempted.");
        }

        // Bind the edit identity, read observations, and child authority before admission.
        var workspaceId = context.Invocation.WorkspaceId ?? throw new InvalidOperationException("Source editing requires an active workspace.");
        var repositoryPath = context.Invocation.RepositoryPath;
        var reads = FileReadTracker.For(context.Invocation);
        using var mutationLease = reads is null ? null : await reads.AcquireMutationAsync(cancellationToken);
        var key = context.InvocationKey ?? context.ToolInvocationId.Value.ToString("D");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{context.SessionId.Value:D}|{context.RunId.Value:D}|edit_source|{key}"));
        var instructions = new MutationProposalSet { Rationale = input.Rationale, Mutations = input.Mutations };
        var command = new ApplySourceEditCommand(context.SessionId, context.RunId, workspaceId, new Guid(hash.AsSpan(0, 16)), instructions, context.RequireExactDiffReview)
        {
            MutationScope = context.Invocation.IsChildAgent
                ? new(context.Invocation.RepositoryPath, context.Invocation.ChildAssignmentMode == AgentRunMode.SharedWorkspace ? [.. context.Invocation.ChildMutationRoots] : [])
                : null,
            ObservedFileHashes = reads is null ? null : GetObservedHashes(reads, context.RunId, repositoryPath),
            RequireCurrentFileObservation = context.Invocation.IsChildAgent
                && context.Invocation.ChildAssignmentMode == AgentRunMode.SharedWorkspace,
        };

        // Apply the edit through the shared owner and retain verified own-write observations.
        try
        {
            var receipt = await _edits.HandleAsync(command, cancellationToken);

            // Retain observations for files written by this run.
            if (reads is not null && receipt.Status == SourceEditStatus.Applied)
            {
                RecordWrittenFiles(receipt, reads, context.RunId, repositoryPath);
            }

            // Bound transport output without changing the retained disk receipt.
            var bounded = BoundReceipt(receipt, maximumOutputBytes, _prompts.Get(PromptFileNames.ToolSourceEditReceiptTruncated), _prompts);
            var modelResult = CreateModelResult(bounded);

            // Report analysis reuse separately from the edit outcome.
            var reuseDetail = receipt.Status == SourceEditStatus.Applied && receipt.Analysis is { CandidateReused: true, Obsolete: false, CommittedGeneration: not null }
                ? "Candidate analysis reused for committed source" + (receipt.Analysis.Pending ? "; broader analysis pending" : string.Empty)
                : null;
            return new(bounded, receipt.ChangedFiles.Select(path => new ToolProvenanceSource("file", path)).ToArray(), bounded.OutputTruncated, ModelResultContent: modelResult, TransientActivityDetail: reuseDetail)
            {
                RetainedEvidenceContent = _evidenceSerialization.TrySerialize(receipt),
            };
        }
        catch (MutationInstructionException exception)
        {
            throw new ToolArgumentValidationException(exception.Diagnostic.SafeMessage, exception);
        }
    }

    /// <inheritdoc />
    PostSanitizationToolOutput IPostSanitizationToolOutputBoundary.BoundSanitizedOutput(
        string resultJson,
        string? modelResultContent,
        ToolInvocationContext context,
        int maximumOutputBytes,
        IOutputSanitizer sanitizer)
    {
        // Read the sanitized receipt as the only source for this boundary.
        var receipt = JsonSerializer.Deserialize<SourceEditReceipt>(resultJson)
            ?? throw new InvalidOperationException("The sanitized edit receipt could not be deserialized.");

        // This boundary may only reduce sanitized content, never reload raw prompt overrides.
        var bounded = BoundReceipt(receipt, maximumOutputBytes, receipt.Detail);
        return new(JsonSerializer.Serialize(bounded), CreateModelResult(bounded), bounded.OutputTruncated);
    }

    /// <inheritdoc />
    protected override IReadOnlyList<string> GetResourcePaths(SourceEditInput input, ToolInvocationContext context)
    {
        return input.Mutations.SelectMany(change => change is MoveFileMutationProposal move
            ? new[] { change.RelativePath, move.DestinationRelativePath } : [change.RelativePath]).ToArray();
    }

    /// <inheritdoc />
    protected override void ValidateInput(SourceEditInput input)
    {
        // Require a rationale before checking operation count and endpoints.
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Rationale);

        // Reject malformed batches before direct-edit admission.
        if (input.Mutations is null || input.Mutations.Count == 0 || input.Mutations.Count > _maximumMutations
            || input.Mutations.Any(change => change is null || string.IsNullOrWhiteSpace(change.RelativePath)
                || (change is MoveFileMutationProposal move && string.IsNullOrWhiteSpace(move.DestinationRelativePath))))
        {
            throw new ToolArgumentValidationException("Source edits require a bounded nonempty list of operations with valid endpoints.");
        }
    }

    private static IReadOnlyDictionary<string, string> GetObservedHashes(FileReadTracker reads, RunId runId, string repositoryPath)
    {
        // Include observations beyond proposal paths: semantic renames discover additional endpoints later.
        var observed = new Dictionary<string, string>(RepositoryPathPolicy.GetPathComparer(repositoryPath));

        // Convert each recorded path to the edit endpoint format.
        foreach (var (path, sha256) in reads.GetObservations(runId))
        {
            observed.TryAdd(Path.GetRelativePath(repositoryPath, path).Replace('\\', '/'), sha256);
        }

        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(observed);
    }

    private static void RecordWrittenFiles(SourceEditReceipt receipt, FileReadTracker reads, RunId runId, string repositoryPath)
    {
        // Establish own-write observations even for unread files; do not replace a newer, different observation.
        foreach (var endpoint in receipt.WrittenEndpoints ?? [])
        {
            var path = Path.GetFullPath(endpoint.RelativePath, repositoryPath);
            reads.RecordWritten(runId, path, endpoint.BeforeSha256, endpoint.AfterSha256);
        }
    }

    private static string CreateModelResult(SourceEditReceipt receipt)
    {
        // Use a readable status and the bounded analysis projection for the model.
        var result = JsonSerializer.SerializeToNode(receipt)?.AsObject()
            ?? throw new InvalidOperationException("Source edit receipt could not be serialized.");
        result[nameof(receipt.Status)] = receipt.Status.ToString();

        // Include only the model-facing analysis projection.
        if (receipt.Analysis is { } analysis)
        {
            result[nameof(receipt.Analysis)] = SourceEditAnalysisProjection.Create(analysis);
        }

        return result.ToJsonString();
    }

    private static SourceEditReceipt BoundReceipt(
        SourceEditReceipt receipt,
        int maximumOutputBytes,
        string truncationDetail,
        IPromptLoader? prompts = null)
    {
        // The journal retains the recovery path. Transport needs it only once, in the detail.
        var recoveryPath = receipt.RecoveryPath;
        receipt = receipt with { RecoveryPath = null };
        var serialization = new SourceEditReceiptSerialization(maximumOutputBytes);
        bool Fits(SourceEditReceipt candidate) => serialization.TrySerialize(candidate) is not null
            && Encoding.UTF8.GetByteCount(CreateModelResult(candidate)) <= maximumOutputBytes;

        // Reduce optional receipt content in priority order while preserving the disk-outcome envelope.
        while (!Fits(receipt))
        {
            receipt = receipt with
            {
                OutputTruncated = true,
                OriginalChangedFileCount = receipt.OriginalChangedFileCount ?? receipt.ChangedFiles.Count,
                Detail = recoveryPath is not null || receipt.Status == SourceEditStatus.Conflict ? receipt.Detail : truncationDetail,
            };

            // Remove optional payloads before reducing recovery detail.
            if (receipt.Commit is not null)
            {
                receipt = receipt with { Commit = null };
            }

            // Reduce diagnostics before removing changed file names.
            else if (receipt.Analysis is { Diagnostics.Count: > 0 } analysis)
            {
                receipt = receipt with { Analysis = analysis with { Diagnostics = analysis.Diagnostics.Take(Math.Min(analysis.Diagnostics.Count / 2, maximumOutputBytes / 2)).ToArray(), FindingProjectionTruncated = true } };
            }

            // Reduce the file list while retaining its original count.
            else if (receipt.ChangedFiles.Count > 0)
            {
                receipt = receipt with { ChangedFiles = receipt.ChangedFiles.Take(Math.Min(receipt.ChangedFiles.Count / 2, maximumOutputBytes / 2)).ToArray() };
            }

            // Remove remaining optional analysis when space is still limited.
            else if (receipt.Analysis is not null)
            {
                receipt = receipt with { Analysis = null };
            }

            // Reduce recovery text only after optional payloads are removed.
            else
            {
                // Never reload prompts at the post-sanitization boundary.
                if (recoveryPath is not null && prompts is not null)
                {
                    var compact = prompts.Render(
                        PromptFileNames.ToolSourceEditCompactRecovery,
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["RelativePath"] = recoveryPath });
                    receipt = receipt with { Detail = compact };

                    // Return when the compact recovery text fits.
                    if (Fits(receipt))
                    {
                        return receipt;
                    }

                    // Keep the actual filename and mark omitted directories explicitly.
                    var fileName = Path.GetFileName(recoveryPath);
                    receipt = receipt with { Detail = compact.Replace(recoveryPath, ".../" + fileName, StringComparison.Ordinal) };

                    // Return when the filename-only recovery text fits.
                    if (Fits(receipt))
                    {
                        return receipt;
                    }

                    // JSON can escape each UTF-16 unit to six bytes. Keep both ends of oversized names.
                    if (fileName.Length > 64)
                    {
                        var startLength = char.IsHighSurrogate(fileName[31]) ? 31 : 32;
                        var endLength = char.IsLowSurrogate(fileName[^32]) ? 31 : 32;
                        var abbreviated = fileName[..startLength] + "..." + fileName[^endLength..];
                        receipt = receipt with { Detail = compact.Replace(recoveryPath, abbreviated, StringComparison.Ordinal) };

                        // Return when the shortened filename fits.
                        if (Fits(receipt))
                        {
                            return receipt;
                        }
                    }
                }

                // Keep a minimal disk-outcome envelope when recovery detail still cannot fit.
                var bounded = receipt with { Detail = truncationDetail };
                return Fits(bounded) ? bounded : bounded with { Detail = string.Empty };
            }
        }

        return receipt;
    }
}

/// <summary>Model-owned ordered instructions without execution plans or host scheduling identities.</summary>
public sealed record SourceEditInput
{
    /// <summary>Why the requested changes are needed.</summary>
    public required string Rationale { get; init; }

    /// <summary>Ordered source operations.</summary>
    public required IReadOnlyList<MutationProposalChange> Mutations { get; init; }
}
