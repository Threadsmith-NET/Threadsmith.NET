namespace Threadsmith.Execution;

using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Tools;

/// <summary>Input for one bounded request-authorized historical evidence read.</summary>
public sealed record ActiveTurnEvidenceInput(
    Guid EvidenceId,
    int StartLine = 1,
    int? EndLine = null,
    int StartColumn = 1);

/// <summary>Closed recovery outcome for one referenced historical evidence body.</summary>
public enum ActiveTurnEvidenceStatus
{
    /// <summary>The requested bounded content is available.</summary>
    Available,

    /// <summary>The evidence was invalidated after its original delivery.</summary>
    Stale,

    /// <summary>The referenced evidence body is no longer retained.</summary>
    Missing,
}

/// <summary>Bounded historical evidence content and continuation state.</summary>
public sealed record ActiveTurnEvidenceOutput
{
    /// <summary>Recovery outcome.</summary>
    public required ActiveTurnEvidenceStatus Status { get; init; }

    /// <summary>Authorized evidence identity.</summary>
    public required Guid EvidenceId { get; init; }

    /// <summary>Historical sanitized content page, when available.</summary>
    public string? Content { get; init; }

    /// <summary>One-based next line, or null when complete.</summary>
    public int? NextLine { get; init; }

    /// <summary>One-based next column within <see cref="NextLine"/>.</summary>
    public int? NextColumn { get; init; }

    /// <summary>Total lines in the historical evidence body.</summary>
    public int? TotalLines { get; init; }

    /// <summary>Bounded stale or missing explanation.</summary>
    public string? Detail { get; init; }

    /// <summary>Original run for a recovered archived observation; never a current validation claim.</summary>
    public Guid? OriginRunId { get; init; }

    /// <summary>Whether the original retained observation already omitted output.</summary>
    public bool? OriginalTruncated { get; init; }
}

/// <summary>Reads only historical evidence explicitly referenced by the current canonical request.</summary>
public sealed class ActiveTurnEvidenceTool : Tool<ActiveTurnEvidenceInput, ActiveTurnEvidenceOutput>
{
    /// <summary>Stable tool identifier advertised only while exact recovery references are visible.</summary>
    public const string ToolId = "read_active_turn_evidence";

    private const int MaximumOutputBytes = 128 * 1024;
    private const string InputSchemaJson = """
        {"type":"object","additionalProperties":false,"required":["evidenceId"],"properties":{"evidenceId":{"type":"string","format":"uuid"},"startLine":{"type":"integer","minimum":1},"endLine":{"type":"integer","minimum":1},"startColumn":{"type":"integer","minimum":1}}}
        """;

    private readonly ToolDefinition _definition;
    private readonly IEvidenceStore _store;
    private readonly IReceiptEvidenceStore? _receiptStore;

    /// <summary>Initializes a new instance of the <see cref="ActiveTurnEvidenceTool"/> class.</summary>
    public ActiveTurnEvidenceTool(IEvidenceStore store, IPromptLoader prompts, IReceiptEvidenceStore? receiptStore = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(prompts);
        _store = store;
        _receiptStore = receiptStore;
        _definition = new ToolDefinition
        {
            Id = ToolId,
            Version = "1.1",
            DisplayName = "Read Referenced Evidence",
            Description = prompts.Get(PromptFileNames.ToolReadActiveTurnEvidenceDescription),
            DescriptionResolver = () => prompts.Get(PromptFileNames.ToolReadActiveTurnEvidenceDescription),
            Category = ToolCategory.SystemInformation,
            RequiredTrust = RepositoryTrustLevel.UntrustedInspection,
            RequiredApproval = ApprovalLevel.None,
            SideEffect = ToolSideEffect.ReadOnly,
            Idempotency = ToolIdempotency.Idempotent,
            SupportsCancellation = true,
            Timeout = Timeout.InfiniteTimeSpan,
            MaximumOutputBytes = MaximumOutputBytes,
            InputSchema = new ToolSchema("active-turn-evidence-input", 1, InputSchemaJson),
            OutputSchema = new ToolSchema(
                "active-turn-evidence-output",
                2,
                """{"type":"object","additionalProperties":false,"required":["status","evidenceId"],"properties":{"status":{"type":"string","enum":["Available","Stale","Missing"]},"evidenceId":{"type":"string","format":"uuid"},"content":{"type":["string","null"]},"nextLine":{"type":["integer","null"],"minimum":1},"nextColumn":{"type":["integer","null"],"minimum":1},"totalLines":{"type":["integer","null"],"minimum":0},"detail":{"type":["string","null"]},"originRunId":{"type":["string","null"],"format":"uuid"},"originalTruncated":{"type":["boolean","null"]}}}"""),
            SubagentAvailable = false,
            Scheduling = new ToolSchedulingDescriptor
            {
                ConcurrencyMode = ToolConcurrencyMode.ParallelSafe,
                ClaimResolverId = "active-turn-evidence-v1",
            },
        };
    }

    /// <inheritdoc />
    public override ToolDefinition Definition => _definition;

    /// <inheritdoc />
    public override async Task<ToolExecution<ActiveTurnEvidenceOutput>> ExecuteAsync(
        ActiveTurnEvidenceInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var evidenceId = new EvidenceId(input.EvidenceId);
        if (context.Invocation.ReceiptEvidenceReferences.FirstOrDefault(item => item.Reference.EvidenceId == evidenceId) is { } grant)
        {
            if (context.Invocation.IsChildAgent
                || grant.Receipt.OriginSessionId != context.SessionId
                || grant.Reference.RepositoryIdentity != RepositoryIdentity.Create(context.Invocation.RepositoryPath))
            {
                throw new UnauthorizedAccessException("This evidence is not referenced by the current model request.");
            }

            return await ReadArchivedAsync(input, context, grant, cancellationToken);
        }

        var reference = context.Invocation.ActiveTurnEvidenceReferences
            .FirstOrDefault(item => item.EvidenceId == evidenceId)
            ?? throw new UnauthorizedAccessException(
                "This evidence is not referenced by the current model request.");

        bool MatchesReference(Evidence item) => item.RunId == context.RunId
            && item.Provenance.ToolInvocationId == reference.ToolInvocationId
            && string.Equals(
                RepositoryIdentity.Create(context.Invocation.RepositoryPath),
                reference.RepositoryIdentity,
                StringComparison.Ordinal);

        // Recover a bounded page only while its metadata still matches the request-authorized reference.
        var maximumCharacters = TextEvidenceDocument.GetMaximumReadCharacters(context.MaximumOutputBytes ?? MaximumOutputBytes, envelopeBytes: 512);
        var recovered = await _store.ReadPageAsync(
            context.SessionId,
            evidenceId,
            item =>
            {
                if (!MatchesReference(item) || item.IsStale)
                {
                    return false;
                }

                if (item.Images.Count > 0 && (input.StartLine != 1 || input.StartColumn != 1 || input.EndLine is not null))
                {
                    throw new ToolArgumentValidationException("Image evidence must be recovered without text range options.");
                }

                return true;
            },
            input.StartLine,
            input.EndLine,
            input.StartColumn,
            maximumCharacters,
            cancellationToken);
        var evidence = recovered?.Metadata;
        if (evidence is null || !MatchesReference(evidence))
        {
            return CreateResult(
                ActiveTurnEvidenceStatus.Missing,
                input.EvidenceId,
                detail: "The referenced historical evidence body is no longer retained.");
        }

        if (evidence.IsStale)
        {
            return CreateResult(
                ActiveTurnEvidenceStatus.Stale,
                input.EvidenceId,
                detail: evidence.StaleReason ?? "The historical evidence was invalidated.");
        }

        if (recovered?.Page is not { } read)
        {
            return CreateResult(
                ActiveTurnEvidenceStatus.Missing,
                input.EvidenceId,
                detail: "The referenced historical evidence body is no longer retained.");
        }

        var output = new ActiveTurnEvidenceOutput
        {
            Status = ActiveTurnEvidenceStatus.Available,
            EvidenceId = input.EvidenceId,
            Content = read.Content,
            NextLine = read.NextLine,
            NextColumn = read.NextColumn,
            TotalLines = read.TotalLines,
        };
        return new ToolExecution<ActiveTurnEvidenceOutput>(
            output,
            [new ToolProvenanceSource("evidence", input.EvidenceId.ToString("D"))],
            IsTruncated: read.NextLine is not null,
            Images: evidence.Images);
    }

    /// <inheritdoc />
    protected override void ValidateInput(ActiveTurnEvidenceInput input)
    {
        if (input.EvidenceId == Guid.Empty)
        {
            throw new ToolArgumentValidationException("An evidence ID is required.");
        }

        if (input.StartLine < 1 || input.EndLine is < 1 || input.StartColumn < 1
            || (input.EndLine is { } endLine && endLine < input.StartLine))
        {
            throw new ToolArgumentValidationException(
                "Evidence lines and columns must be positive and ordered.");
        }
    }

    private static ToolExecution<ActiveTurnEvidenceOutput> CreateResult(
        ActiveTurnEvidenceStatus status,
        Guid evidenceId,
        string detail)
    {
        return new ToolExecution<ActiveTurnEvidenceOutput>(
            new ActiveTurnEvidenceOutput
            {
                Status = status,
                EvidenceId = evidenceId,
                Detail = detail,
            },
            []);
    }

    private async Task<ToolExecution<ActiveTurnEvidenceOutput>> ReadArchivedAsync(ActiveTurnEvidenceInput input, ToolExecutionContext context, ReceiptEvidenceGrant grant, CancellationToken cancellationToken)
    {
        TextEvidenceReadResult? read;
        try
        {
            read = _receiptStore is null ? null : await _receiptStore.ReadReceiptEvidenceAsync(context.SessionId, grant, input.StartLine, input.EndLine, input.StartColumn, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            throw new ToolArgumentValidationException(exception.Message);
        }

        if (read is null)
        {
            return CreateResult(ActiveTurnEvidenceStatus.Missing, input.EvidenceId, "The referenced historical observation is unavailable.");
        }

        return new ToolExecution<ActiveTurnEvidenceOutput>(
            new ActiveTurnEvidenceOutput
            {
                Status = ActiveTurnEvidenceStatus.Available,
                EvidenceId = input.EvidenceId,
                Content = read.Content,
                NextLine = read.NextLine,
                NextColumn = read.NextColumn,
                TotalLines = read.TotalLines,
                OriginRunId = grant.Receipt.OriginRunId.Value,
                OriginalTruncated = grant.Reference.WasTruncated,
                Detail = "Historical captured observation; current-source applicability is unknown. Current output sanitization applies.",
            },
            [new ToolProvenanceSource("evidence", input.EvidenceId.ToString("D"))],
            IsTruncated: read.NextLine is not null);
    }
}
