namespace Threadsmith.Tools;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Threadsmith.Core;

/// <summary>Categories used for policy, concurrency, and activity projections.</summary>
public enum ToolCategory
{
    /// <summary>Repository structure inspection.</summary>
    RepositoryInspection,

    /// <summary>Bounded file content reads.</summary>
    FileRead,

    /// <summary>Repository text search.</summary>
    FileSearch,

    /// <summary>Compiler-aware symbol search.</summary>
    SemanticSearch,

    /// <summary>Read-only Git inspection.</summary>
    GitInspection,

    /// <summary>Approved child-process execution.</summary>
    ProcessExecution,

    /// <summary>Host system information without repository access.</summary>
    SystemInformation,

    /// <summary>Explicitly approved isolated code execution.</summary>
    CodeExecution,

    /// <summary>Explicitly consented outbound information retrieval.</summary>
    ExternalSearch,

    /// <summary>Host-owned workflow orchestration.</summary>
    Workflow,

    /// <summary>Direct writes of allowlisted text artifacts.</summary>
    FileWrite,

    /// <summary>Ordinary tools supporting governed native skill procedures.</summary>
    NativeSkillTools,

    /// <summary>Operations on an external service, including database queries and schema inspection.</summary>
    ExternalService,
}

/// <summary>Whether a tool can change externally visible state.</summary>
public enum ToolSideEffect
{
    /// <summary>No intended state change.</summary>
    ReadOnly,

    /// <summary>May execute repository or external code without changing files intentionally.</summary>
    ExecutesCode,

    /// <summary>Writes files through a host-enforced folder allowlist.</summary>
    WritesFiles,

    /// <summary>Changes only explicit repository-local memory state.</summary>
    WritesRepositoryMemory,

    /// <summary>May commit changes to an external system.</summary>
    WritesExternalData,
}

/// <summary>Whether retrying an identical tool call is safe.</summary>
public enum ToolIdempotency
{
    /// <summary>Repeated calls are expected to have the same side effects.</summary>
    Idempotent,

    /// <summary>Repeated calls may not be equivalent.</summary>
    NonIdempotent,
}

/// <summary>Normalized tool failure classification.</summary>
public enum ToolErrorClassification
{
    /// <summary>No failure.</summary>
    None,

    /// <summary>Arguments failed schema or invariant validation.</summary>
    InvalidArguments,

    /// <summary>Host policy denied the request.</summary>
    PolicyDenied,

    /// <summary>User approval was required but not granted.</summary>
    ApprovalDenied,

    /// <summary>An exact direct destination requires explicit interactive or pre-existing host authority.</summary>
    DirectAuthorizationRequired,

    /// <summary>The tool exceeded its timeout.</summary>
    Timeout,

    /// <summary>The caller cancelled the operation.</summary>
    Cancelled,

    /// <summary>The tool failed during execution.</summary>
    ExecutionFailure,

    /// <summary>The result exceeded its declared bound.</summary>
    OutputLimitExceeded,
}

/// <summary>A stable typed JSON schema reference.</summary>
public sealed record ToolSchema(string TypeName, int SchemaVersion, string JsonSchema);

/// <summary>Resource access performed by one tool invocation.</summary>
public enum ToolAccessMode
{
    /// <summary>Shared observation only.</summary>
    Read,

    /// <summary>Changes host or repository state.</summary>
    Write,

    /// <summary>Executes code or a child process.</summary>
    Execute,

    /// <summary>Produces an external effect such as a network request.</summary>
    ExternalEffect,

    /// <summary>Requires exclusive access.</summary>
    Exclusive,
}

/// <summary>Closed host-owned resource domains used for conflict analysis.</summary>
public enum ToolResourceKind
{
    /// <summary>The active repository.</summary>
    Repository,

    /// <summary>A confined file-system path.</summary>
    Path,

    /// <summary>The repository Git object store and index.</summary>
    GitStore,

    /// <summary>The selected solution.</summary>
    Solution,

    /// <summary>The loaded compiler workspace generation.</summary>
    SemanticWorkspace,

    /// <summary>The tracked child-process pool.</summary>
    ProcessPool,

    /// <summary>An outbound network host.</summary>
    NetworkHost,

    /// <summary>An MCP server registration.</summary>
    McpServer,

    /// <summary>An extension registration generation.</summary>
    ExtensionGeneration,

    /// <summary>Session-owned workflow or approval state.</summary>
    SessionState,

    /// <summary>Process-global state.</summary>
    Global,
}

/// <summary>Host scheduling behavior for a tool registration.</summary>
public enum ToolConcurrencyMode
{
    /// <summary>Independent read invocations may overlap.</summary>
    ParallelSafe,

    /// <summary>Overlapping resource claims serialize.</summary>
    SerializedPerResource,

    /// <summary>Every invocation of this registration serializes.</summary>
    SerializedPerRegistration,

    /// <summary>Every invocation from this dynamic source serializes.</summary>
    SerializedPerSource,

    /// <summary>The invocation is exclusive within its session.</summary>
    ExclusiveSession,

    /// <summary>The invocation is process-global exclusive.</summary>
    ExclusiveGlobal,
}

/// <summary>Versioned host-owned scheduling classification.</summary>
public sealed record ToolSchedulingDescriptor
{
    /// <summary>Current descriptor schema version.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Descriptor schema version.</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Effective concurrency behavior.</summary>
    public ToolConcurrencyMode ConcurrencyMode { get; init; } = ToolConcurrencyMode.SerializedPerRegistration;

    /// <summary>Stable reviewed resolver identity.</summary>
    public string ClaimResolverId { get; init; } = "compatibility-serialized-v1";

    /// <summary>Hard maximum per built-in tool or shared external source; one is conservative.</summary>
    public int MaximumSourceConcurrency { get; init; } = 1;
}

/// <summary>Static metadata and policy requirements for one tool.</summary>
public sealed record ToolDefinition
{
    /// <summary>Default total exact invocations admitted per turn.</summary>
    public const int DefaultNumberOfExactToolInvocationsPerTurn = 3;

    /// <summary>Whether this tool may be offered to a script after caller-specific admission.</summary>
    [JsonIgnore]
    public bool VisibleToScriptingHost { get; init; }

    /// <summary>Native concept metadata does not distinguish otherwise identical operational requests.</summary>
    public bool ConceptsAreHints { get; init; }

    /// <summary>Stable snake-case identifier requested by models.</summary>
    public required string Id { get; init; }

    /// <summary>Human-readable tool name.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>Built-in or extension source label.</summary>
    public string Source { get; init; } = "Built-in";

    /// <summary>Whether the tool is protected from disablement.</summary>
    public bool Essential { get; init; }

    /// <summary>Whether the tool is available before a repository preference is applied.</summary>
    public bool EnabledByDefault { get; init; } = true;

    /// <summary>Whether availability also requires user-owned outbound consent.</summary>
    public bool RequiresOutboundConsent { get; init; }

    /// <summary>Contract version.</summary>
    public required string Version { get; init; }

    /// <summary>Human-readable capability description.</summary>
    public required string Description
    {
        get => DescriptionResolver?.Invoke() ?? field;
        init
        {
            field = value;
            DescriptionResolver = null;
        }
    }

    /// <summary>Renders host-owned prose in the captured receiving-model scope without changing tool execution.</summary>
    [JsonIgnore]
    public Func<string>? DescriptionResolver { get; init; }

    /// <summary>Policy and concurrency category.</summary>
    public ToolCategory Category { get; init; }

    /// <summary>Typed input schema.</summary>
    public required ToolSchema InputSchema { get; init; }

    /// <summary>Typed output schema.</summary>
    public required ToolSchema OutputSchema { get; init; }

    /// <summary>Minimum repository trust required.</summary>
    public RepositoryTrustLevel RequiredTrust { get; init; }

    /// <summary>Approval required after policy permits the operation.</summary>
    public ApprovalLevel RequiredApproval { get; init; }

    /// <summary>External side-effect classification.</summary>
    public ToolSideEffect SideEffect { get; init; }

    /// <summary>Retry safety.</summary>
    public ToolIdempotency Idempotency { get; init; }

    /// <summary>Whether cooperative cancellation is implemented.</summary>
    public bool SupportsCancellation { get; init; }

    /// <summary>Maximum invocation duration.</summary>
    public TimeSpan Timeout { get; init; }

    /// <summary>Explicit tool configuration that takes precedence over a general runtime default.</summary>
    public TimeSpan? ConfiguredTimeout { get; init; }

    /// <summary>Optional total budget starting at pipeline admission, including scheduling and source waits.
    /// The implementation must honor the forwarded absolute deadline while joining its owned work.</summary>
    public TimeSpan? AdmissionTimeout { get; init; }

    /// <summary>Maximum serialized result size retained in durable activity.</summary>
    public int MaximumOutputBytes { get; init; }

    /// <summary>Whether this tool may be included in a subagent's inherited tool surface.</summary>
    public bool SubagentAvailable { get; init; } = true;

    /// <summary>Whether a read-only subagent may receive this network tool under its frozen policy.</summary>
    public bool ReadOnlySubagentNetworkAvailable { get; init; }

    /// <summary>Maximum total exact invocations per turn. Zero retains single-use admission without a numeric counter.</summary>
    public int NumberOfExactToolInvocationsPerTurn
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = DefaultNumberOfExactToolInvocationsPerTurn;

    /// <summary>Whether invocation requires a currently loaded semantic workspace identity.</summary>
    public bool RequiresWorkspace { get; init; }

    /// <summary>Whether providers should use strict argument generation when their wire protocol supports it.</summary>
    /// <remarks>Canonical host validation remains authoritative regardless of this preference.</remarks>
    public bool PreferStrictArguments { get; init; }

    /// <summary>Host-only concurrency and claim-resolution classification.</summary>
    public ToolSchedulingDescriptor Scheduling { get; init; } = new();
}

/// <summary>Repository and requester state evaluated for every tool invocation.</summary>
public sealed record ToolInvocationContext
{
    /// <summary>Host-owned child scope, retained when the requester changes to the child model.</summary>
    [JsonIgnore]
    public bool IsChildAgent { get; init; }

    /// <summary>Host-owned clarification admission, absent in headless and child invocations.</summary>
    [JsonIgnore]
    public IUserQuestionAdmission? UserQuestions { get; init; }

    /// <summary>Image references admitted to this immutable child assignment and its own tool results.</summary>
    [JsonIgnore]
    public IReadOnlySet<string> AdmittedImageIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Request-local evidence references authorized for active-turn recovery.</summary>
    [JsonIgnore]
    public IReadOnlyList<ActiveTurnEvidenceReference> ActiveTurnEvidenceReferences { get; init; } = [];

    /// <summary>Original archived observations explicitly admitted in the dispatched request.</summary>
    public IReadOnlyList<ReceiptEvidenceGrant> ReceiptEvidenceReferences { get; init; } = [];

    /// <summary>Optional session-scoped scratchpad authority.</summary>
    [JsonIgnore]
    public ScratchpadSessionCapability Scratchpad { get; init; }
        = ScratchpadSessionCapability.Disabled(ScratchpadDisabledReason.NotConfigured);

    /// <summary>Transient state shared by one primary operation and its permitted descendants.</summary>
    [JsonIgnore]
    public ToolOperationScope? OperationScope { get; init; }

    /// <summary>Expected script integrity by absolute source path; checked on the captured execution bytes.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, ScriptSourceIntegrity> ScriptSourceIntegrity { get; init; } = new Dictionary<string, ScriptSourceIntegrity>();

    /// <summary>Verified skill dependencies supplied only to this execution, not the session catalog.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> RequiredSkillToolIds { get; init; } = [];

    /// <summary>Opened workspace used to scope semantic operations.</summary>
    public WorkspaceId? WorkspaceId { get; init; }

    /// <summary>Normalized repository root.</summary>
    public required string RepositoryPath { get; init; }

    /// <summary>Immutable authority captured at the host invocation boundary.</summary>
    public EffectiveSessionPolicy? SecurityPolicy { get; init; }

    /// <summary>Host-owned publication fence used to reject stale queued effects.</summary>
    [JsonIgnore]
    public SessionPolicyBinding? PolicyBinding { get; init; }

    /// <summary>Whether the assignment permits direct artifact writes.</summary>
    public bool AllowDirectWrites { get; init; } = true;

    /// <summary>Effective repository trust.</summary>
    public RepositoryTrustLevel TrustLevel { get; init; }

    /// <summary>Sensitivity frozen for the active model/tool request.</summary>
    public ConversationSensitivity Sensitivity { get; init; }

    /// <summary>Repository-relative or absolute roots that tools may inspect.</summary>
    public IReadOnlyList<string> ApprovedRoots { get; init; } = ["."];

    /// <summary>Repository-relative prohibited path patterns.</summary>
    public IReadOnlyList<string> ProhibitedPaths { get; init; } = [];

    /// <summary>Executable basenames permitted for process tools.</summary>
    public IReadOnlyList<string> AllowedExecutables { get; init; } = [];

    /// <summary>Network hostnames permitted for network-aware tools.</summary>
    public IReadOnlyList<string> AllowedNetworkHosts { get; init; } = [];

    /// <summary>Optional tool-id restriction on use of allowed network hosts; null preserves ordinary host behavior.</summary>
    public IReadOnlyList<string>? AllowedNetworkToolIds { get; init; }

    /// <summary>Tool identifiers permitted by repository configuration; empty permits registered tools.</summary>
    public IReadOnlyList<string> AllowedToolIds { get; init; } = [];

    /// <summary>Whether the effective policy explicitly denies every tool.</summary>
    public bool DenyAllTools { get; init; }

    /// <summary>Tool identifiers explicitly denied by repository configuration.</summary>
    public IReadOnlyList<string> DeniedToolIds { get; init; } = [];

    /// <summary>Tool identifiers for which repository configuration raises approval to user level.</summary>
    public IReadOnlyList<string> RequireApprovalToolIds { get; init; } = [];

    /// <summary>Opaque identity for the host-owned model-visible tool snapshot, when frozen.</summary>
    public Guid? ModelVisibleToolSnapshotId { get; init; }

    /// <summary>Actual parent model profile captured at the model request boundary.</summary>
    public ModelProfileId? ModelProfileId { get; init; }

    /// <summary>Whether the actual caller uses the repository-excluding model catalog and provider route.</summary>
    public bool ModelUsesTrustedCatalog { get; init; }

    /// <summary>Actual parent reasoning selection captured at the model request boundary.</summary>
    public string? ModelReasoningLevel { get; init; }

    /// <summary>Selected model context window captured for this request, when model resolution has occurred.</summary>
    public int? ModelContextWindowTokens { get; init; }

    /// <summary>Selected model output reserve captured for this request, when model resolution has occurred.</summary>
    public int? ModelRequestOutputReserveTokens { get; init; }

    /// <summary>Effective selected-model input budget after output reserve, when model resolution has occurred.</summary>
    public int? ModelEffectiveInputBudgetTokens { get; init; }

    /// <summary>Capacity remaining after the current request and output reserve, before tool results are appended.</summary>
    public int? ModelRemainingInputBudgetTokens { get; init; }

    /// <summary>Host-derived source ranges already visible in the current canonical model request.</summary>
    public ModelVisibleSourceFrontier? VisibleSourceFrontier { get; init; }

    /// <summary>Host-owned activity origin inherited by nested tools, independent of requester authorization.</summary>
    public string? ActivityOrigin { get; init; }

    /// <summary>Requester identity retained in audit events.</summary>
    public required string RequestedBy { get; init; }

    /// <summary>Frozen child mode; absent child authority is treated as read-only.</summary>
    [JsonIgnore]
    internal AgentRunMode? ChildAssignmentMode { get; init; }

    /// <summary>Named privileged capabilities from the verified assignment, never model arguments.</summary>
    [JsonIgnore]
    internal IReadOnlyList<string> ChildDeclaredToolIds { get; init; } = [];

    /// <summary>Assignment mutation roots, independent of inherited inspection roots.</summary>
    [JsonIgnore]
    internal IReadOnlyList<string> ChildMutationRoots { get; init; } = [];

    /// <summary>Invocation-local child accounting shared by inline skill procedures.</summary>
    [JsonIgnore]
    internal AgentBudgetLedger? ChildBudget { get; init; }

    /// <summary>Records inline procedure results through the owning child's evidence path.</summary>
    [JsonIgnore]
    internal Func<ToolInvocationResult, CancellationToken, Task>? ChildToolResult { get; init; }

    /// <summary>Caller-owned nested admission and result accounting.</summary>
    [JsonIgnore]
    internal ScriptCaller? ScriptCaller { get; init; }

    /// <summary>Invocation-local handlers supplied to the script engine.</summary>
    [JsonIgnore]
    internal IReadOnlyDictionary<string, Func<string, CancellationToken, Task<ScriptToolReply>>>? ScriptHandlers { get; init; }

    /// <summary>Host-only attribution; never changes the requester.</summary>
    [JsonIgnore]
    internal bool IsScriptOrigin { get; init; }

    /// <summary>Bounded parent-run validation observations; never inherited as child verification.</summary>
    [JsonIgnore]
    internal ConversationReceiptChecks? ReceiptChecks { get; init; }

    /// <summary>Cheap live baseline identity; does not prove all inputs.</summary>
    [JsonIgnore]
    internal Func<WorkspaceBaseline?>? ReceiptBaseline { get; init; }
}

/// <summary>One historical evidence body explicitly referenced by the current model request.</summary>
public sealed record ActiveTurnEvidenceReference(
    EvidenceId EvidenceId,
    string ToolCallId,
    ToolInvocationId ToolInvocationId,
    string RepositoryIdentity,
    string FilePath,
    int StartLine,
    int EndLine,
    long? GroupSequence = null);

/// <summary>A model or host request entering the dynamic invocation pipeline.</summary>
public sealed record ToolInvocationRequest
{
    /// <summary>Provider or host invocation identity, stable when replaying the same request within a run.</summary>
    public string? InvocationKey { get; init; }

    /// <summary>The exact dynamic registration authorized for this invocation, when identity pinning is required.</summary>
    public ToolRegistration? ExpectedRegistration { get; init; }

    /// <summary>Owning session.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Owning run.</summary>
    public required RunId RunId { get; init; }

    /// <summary>Authoritative run phase for this invocation.</summary>
    public RunPhase Phase { get; init; } = RunPhase.Intake;

    /// <summary>Stable tool identifier.</summary>
    public required string ToolId { get; init; }

    /// <summary>JSON arguments validated against the tool input type.</summary>
    public required string ArgumentsJson { get; init; }

    /// <summary>Policy context.</summary>
    public required ToolInvocationContext Context { get; init; }

    /// <summary>Detached database ownership captured before preparation or scheduler waiting.</summary>
    [JsonIgnore]
    public RepositoryStorageBinding? StorageBinding { get; init; }

    /// <summary>Invocation-local terminal owner attached only during execution.</summary>
    [JsonIgnore]
    internal ToolSuspensionCompletion? Completion { get; init; }
}

/// <summary>One source used to produce a tool result.</summary>
public sealed record ToolProvenanceSource(
    string Kind,
    string Identifier,
    string? Range = null)
{
    /// <summary>Digest observed by a nested read and retained for outer evidence.</summary>
    [JsonIgnore]
    public string? ReadDigest { get; init; }

    /// <summary>Time of the originating nested read, not the enclosing script completion.</summary>
    [JsonIgnore]
    public DateTimeOffset? NestedReadAt { get; init; }

    /// <summary>Observed text page, when available.</summary>
    [JsonIgnore]
    public SourceRange? ReadRange { get; init; }
}

/// <summary>A terminal failure that retains the tool's bounded diagnostic output.</summary>
public sealed record ToolExecutionFailure(ToolErrorClassification Classification, string Message);

/// <summary>Typed execution output before dynamic serialization.</summary>
public sealed record ToolExecution<TOutput>(
    TOutput Value,
    IReadOnlyList<ToolProvenanceSource> Sources,
    bool IsTruncated = false,
    string? ModelResultContent = null,
    [property: JsonIgnore] string? TransientActivityDetail = null,
    ToolExecutionFailure? Failure = null,
    IReadOnlyList<ImageArtifact>? Images = null,
    [property: JsonIgnore] UserQuestionRequest? Suspension = null)
{
    /// <summary>Original observation for bounded host retention, never sent directly to the model.</summary>
    [JsonIgnore]
    public string? RetainedEvidenceContent { get; init; }
}

/// <summary>Typed attributable result for direct host invocation.</summary>
public sealed record ToolResult<TOutput>
{
    /// <summary>Invocation identity.</summary>
    public required ToolInvocationId ToolInvocationId { get; init; }

    /// <summary>Whether execution succeeded.</summary>
    public bool Succeeded { get; init; }

    /// <summary>Typed output when successful.</summary>
    public TOutput? Value { get; init; }

    /// <summary>Sources supporting the result.</summary>
    public IReadOnlyList<ToolProvenanceSource> Sources { get; init; } = [];

    /// <summary>Whether the tool bounded its output.</summary>
    public bool IsTruncated { get; init; }

    /// <summary>Normalized failure kind.</summary>
    public ToolErrorClassification ErrorClassification { get; init; }

    /// <summary>Sanitized failure text.</summary>
    public string? Error { get; init; }
}

/// <summary>Provider-neutral dynamic result returned to the model execution layer.</summary>
public sealed record ToolInvocationResult
{
    /// <summary>Gets optional live source, excluded from model and durable result serialization.</summary>
    [JsonIgnore]
    public ToolSourceDetail? SourceDetail { get; init; }

    /// <summary>Explicit live suspension; never a completed model-visible tool result.</summary>
    [JsonIgnore]
    public UserQuestionRequest? Suspension { get; init; }

    /// <summary>Admitted image evidence delivered alongside textual tool metadata.</summary>
    public IReadOnlyList<ImageArtifact> Images { get; init; } = [];

    /// <summary>Normalized hints from an admitted native execution, absent from durable/wire result serialization.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Concepts { get; init; } = [];

    /// <summary>Invocation identity.</summary>
    public required ToolInvocationId ToolInvocationId { get; init; }

    /// <summary>Tool identifier.</summary>
    public required string ToolId { get; init; }

    /// <summary>Whether execution succeeded.</summary>
    public bool Succeeded { get; init; }

    /// <summary>Bounded structured JSON output when successful.</summary>
    public string? ResultJson { get; init; }

    /// <summary>Optional bounded content supplied to the model instead of <see cref="ResultJson" />.</summary>
    public string? ModelResultContent { get; init; }

    /// <summary>Sanitized original observation for bounded host retention.</summary>
    [JsonIgnore]
    public string? RetainedEvidenceContent { get; init; }

    /// <summary>Sources supporting the result.</summary>
    public IReadOnlyList<ToolProvenanceSource> Sources { get; init; } = [];

    /// <summary>Whether the output was truncated or omitted at its declared bound.</summary>
    public bool IsTruncated { get; init; }

    /// <summary>Normalized failure kind.</summary>
    public ToolErrorClassification ErrorClassification { get; init; }

    /// <summary>Sanitized failure text.</summary>
    public string? Error { get; init; }

    /// <summary>Authoritative execution-boundary duration.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Action-level refusal or uncertainty even if returning the structured result succeeded.</summary>
    [JsonIgnore]
    internal ToolErrorClassification ActionFailure { get; init; }

    /// <summary>Whether a batch invocation began sending the script to its worker.</summary>
    [JsonIgnore]
    internal bool ScriptDispatched { get; init; }

    /// <summary>Conservative host observation boundary, before execution and its lifecycle notifications.</summary>
    [JsonIgnore]
    internal DateTimeOffset? ObservationStartedAt { get; init; }

    /// <summary>Conservative file observation boundary, before read_file captures bytes or processes the result.</summary>
    [JsonIgnore]
    internal DateTimeOffset? ReadObservedAt { get; init; }

    /// <summary>Captured effective output ceiling for a live continuation.</summary>
    [JsonIgnore]
    internal int? SuspensionMaximumOutputBytes { get; init; }

    /// <summary>One live terminal attempt, shared by copies of the suspended result.</summary>
    [JsonIgnore]
    internal ToolSuspensionCompletion? SuspensionCompletion { get; init; }
}

/// <summary>Dynamic tool contract used by the registry and model invocation pipeline.</summary>
public interface ITool
{
    /// <summary>Static contract metadata.</summary>
    ToolDefinition Definition { get; }

    /// <summary>Deserializes and validates model-provided arguments.</summary>
    object DeserializeInput(string argumentsJson);

    /// <summary>Returns optional host-renderable context for validated arguments.</summary>
    string? GetActivityDetail(object input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return null;
    }

    /// <summary>Returns every path subject to repository policy.</summary>
    IReadOnlyList<string> GetResourcePaths(object input, ToolInvocationContext context);

    /// <summary>Returns every logical secret reference subject to policy.</summary>
    IReadOnlyList<string> GetSecretReferences(object input);

    /// <summary>Returns the requested executable basename when applicable.</summary>
    string? GetExecutable(object input);

    /// <summary>Returns the requested executable basename for this invocation context when applicable.</summary>
    string? GetExecutable(object input, ToolInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);
        return GetExecutable(input);
    }

    /// <summary>Returns network hosts evaluated by host policy.</summary>
    IReadOnlyList<string> GetNetworkHosts(object input);

    /// <summary>Derives normalized host-owned scheduling claims from validated input.</summary>
    IReadOnlyList<ToolResourceClaim> GetSchedulingClaims(object input, ToolInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);
        return [new ToolResourceClaim(ToolResourceKind.Global, "compatibility", ToolAccessMode.Exclusive)];
    }

    /// <summary>Executes validated typed input and returns a host-owned envelope.</summary>
    Task<ToolExecutionEnvelope> ExecuteAsync(
        object input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Executes an external write, calling <paramref name="markDispatched"/> immediately before handing off to the executor.</summary>
    /// <remarks>Host adapters that perform their own admission must complete it before calling the marker. If the marker throws, do not invoke the executor.</remarks>
    Task<ToolExecutionEnvelope> ExecuteExternalWriteAsync(
        object input,
        ToolExecutionContext context,
        Action markDispatched,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(markDispatched);
        markDispatched();
        return ExecuteAsync(input, context, cancellationToken);
    }
}

/// <summary>One normalized scheduling claim derived by the host after typed validation.</summary>
public sealed record ToolResourceClaim(
    ToolResourceKind ResourceKind,
    string CanonicalIdentity,
    ToolAccessMode AccessMode);

/// <summary>Host state passed to a tool after policy and approval.</summary>
public sealed record ToolExecutionContext(
    ToolInvocationId ToolInvocationId,
    SessionId SessionId,
    RunId RunId,
    ToolInvocationContext Invocation)
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ToolExecutionContext, SecretAdmission> _admissions = [];

    /// <summary>Consumes the exact execution grant issued by the pipeline for this tool and input.</summary>
    public IReadOnlySet<string>? TakeSecretReferences(ITool tool, object input)
    {
        // Consume the grant only for the exact tool and input pair.
        if (_admissions.TryGetValue(this, out var admission)
            && ReferenceEquals(tool, admission.Tool) && ReferenceEquals(input, admission.Input)
            && _admissions.Remove(this))
        {
            return admission.References;
        }

        return null;
    }

    private sealed record SecretAdmission(ITool Tool, object Input, IReadOnlySet<string> References);

    /// <summary>Host-forwarded invocation identity for durable effect deduplication.</summary>
    public string? InvocationKey { get; init; }

    /// <summary>Authoritative run phase for this invocation.</summary>
    public RunPhase Phase { get; init; } = RunPhase.Intake;

    /// <summary>Effective serialized output ceiling after configured runtime wrappers are applied.</summary>
    public int? MaximumOutputBytes { get; init; }

    /// <summary>Absolute deadline established at pipeline admission, including time already spent waiting.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>Resolved whole-operation timeout; null denotes a direct invocation without runtime resolution.</summary>
    public TimeSpan? ExecutionTimeout { get; init; }

    /// <summary>Execution deadline shared by inner operations, distinct from admission waiting.</summary>
    public DateTimeOffset? ExecutionDeadline { get; init; }

    /// <summary>Returns the remaining shared execution budget without restarting its clock.</summary>
    public TimeSpan GetRemainingExecutionTimeout(TimeSpan fallback)
    {
        // Prefer the live active-time budget over an absolute deadline.
        if (ActiveBudget is { } budget)
        {
            var allowance = budget.Remaining;
            return allowance == Timeout.InfiniteTimeSpan || allowance > TimeSpan.Zero
                ? allowance : throw new TimeoutException("The tool execution deadline expired.");
        }

        // Use the configured fallback when no absolute deadline exists.
        if (ExecutionDeadline is not { } deadline)
        {
            return ExecutionTimeout ?? fallback;
        }

        // Reject an expired deadline rather than restarting the timeout.
        var remaining = deadline - TimeProvider.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : throw new TimeoutException("The tool execution deadline expired.");
    }

    /// <summary>Host clock used to interpret the absolute deadline.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Captured scripting input, excluded from durable and model output.</summary>
    [JsonIgnore]
    internal PreparedCSharpScriptSource? PreparedScriptSource { get; init; }

    /// <summary>Records when the script may have reached the worker.</summary>
    [JsonIgnore]
    internal Action? MarkScriptDispatched { get; init; }

    /// <summary>Binds one admission to this exact execution context.</summary>
    internal void AdmitSecretReferences(ITool tool, object input, IReadOnlySet<string> references)
    {
        _admissions.Add(this, new(tool, input, references));
    }

    /// <summary>Live active-time owner, excluded from durable and model output.</summary>
    [JsonIgnore]
    internal ActiveExecutionBudget? ActiveBudget { get; init; }

    /// <summary>Whether tool policy requires review of the exact staged diff.</summary>
    internal bool RequireExactDiffReview { get; init; }

    /// <summary>Original pipeline cancellation, distinct from its linked execution timeout.</summary>
    [JsonIgnore]
    internal CancellationToken? CallerCancellation { get; init; }
}

/// <summary>Applies tool-specific host limits to the configured execution timeout.</summary>
internal interface IToolTimeoutPolicy
{
    /// <summary>Returns the configured timeout bounded by the tool's host-owned hard maximum.</summary>
    TimeSpan ResolveTimeout(ToolInvocationContext context, TimeSpan configuredTimeout);
}

/// <summary>Non-generic execution envelope retained inside the tool runtime.</summary>
public sealed record ToolExecutionEnvelope(
    object Value,
    IReadOnlyList<ToolProvenanceSource> Sources,
    bool IsTruncated,
    long? AuthoritativeElapsedMilliseconds = null,
    string? ModelResultContent = null,
    [property: JsonIgnore] string? TransientActivityDetail = null,
    ToolExecutionFailure? Failure = null,
    IReadOnlyList<ImageArtifact>? Images = null,
    [property: JsonIgnore] UserQuestionRequest? Suspension = null)
{
    /// <summary>Original observation for bounded host retention, never sent directly to the model.</summary>
    [JsonIgnore]
    public string? RetainedEvidenceContent { get; init; }
}

/// <summary>Supplies live-only display detail that must not enter serialized events or model output.</summary>
internal interface ITransientToolActivityDetail
{
    /// <summary>Describes validated input without consuming or granting invocation authority.</summary>
    string? GetTransientActivityDetail(object input, ToolExecutionContext context);
}

/// <summary>Host-owned capability requiring exact-diff authorization through the transactional mutation owner.</summary>
internal interface IExactMutationAuthorizationTool
{
}

/// <summary>Applies a tool-specific model-output boundary after centralized sanitization.</summary>
internal interface IPostSanitizationToolOutputBoundary
{
    /// <summary>Bounds sanitized output, using the invocation sanitizer for any newly rendered content.</summary>
    PostSanitizationToolOutput BoundSanitizedOutput(
        string resultJson,
        string? modelResultContent,
        ToolInvocationContext context,
        int maximumOutputBytes,
        IOutputSanitizer sanitizer);
}

/// <summary>Sanitized tool output after applying a tool-specific model boundary.</summary>
internal sealed record PostSanitizationToolOutput(
    string ResultJson,
    string? ModelResultContent,
    bool WasTruncated);

/// <summary>Host-owned network authorization that can admit exact transient claims independently of repository configuration.</summary>
internal interface IHostAuthorizedNetworkClaims
{
    /// <summary>Returns whether one claimed host is covered by current host-owned authorization for this invocation.</summary>
    bool IsNetworkHostAuthorized(object input, ToolInvocationContext context, string networkHost);
}

/// <summary>Base class preserving typed implementation while supporting dynamic registration.</summary>
public abstract class Tool<TInput, TOutput> : ITool
    where TInput : class
{
    private const int MaximumSchemaPathCharacters = 128;
    private const string TruncationSuffix = "...";

    private static readonly JsonNodeOptions _jsonNodeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowOutOfOrderMetadataProperties = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <inheritdoc />
    public abstract ToolDefinition Definition { get; }

    /// <inheritdoc />
    public object DeserializeInput(string argumentsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(argumentsJson);

        // Bind normalized JSON and validate host-owned input constraints.
        try
        {
            // Normalize optional nulls before typed input binding.
            argumentsJson = ModelJsonCleanup.Clean(argumentsJson);
            var normalizedArgumentsJson = NormalizeOptionalNullArguments(argumentsJson);
            var input = JsonSerializer.Deserialize<TInput>(normalizedArgumentsJson, _jsonOptions)
                ?? throw new ToolArgumentValidationException("Tool arguments were empty.");

            // Check concept hints before tool-specific validation.
            if (input is IConceptToolInput conceptInput)
            {
                // Validate hints before the tool consumes them.
                try
                {
                    _ = MemoryConcepts.Normalize(conceptInput.Concepts);
                }

                // Return correction guidance for invalid concept hints.
                catch (ArgumentException exception)
                {
                    throw new ToolArgumentValidationException(
                        $"Invalid concepts: supply at most {MemoryConcepts.MaximumPerInput} single words or hyphenated terms, each 1–{MemoryConcepts.MaximumConceptRunes} characters using Unicode letters/digits and single internal hyphens, with no spaces or other punctuation. For example, use theme-catalog-caching instead of a phrase, csharp for C#, and dotnet for .NET. Correct concepts or omit the optional field, then re-emit the full intended batch.",
                        exception);
                }
            }

            // Admit only inputs that satisfy the tool contract.
            ValidateInput(input);
            return input;
        }

        // Preserve errors already classified as input failures.
        catch (ToolArgumentValidationException)
        {
            throw;
        }

        // Report malformed JSON through the schema correction path.
        catch (JsonException exception)
        {
            throw new ToolArgumentValidationException(
                CreateSchemaMismatchMessage(exception, argumentsJson),
                exception);
        }

        // Convert remaining input constraint errors to validation failures.
        catch (ArgumentException exception)
        {
            throw new ToolArgumentValidationException(
                "Tool arguments violate the declared input constraints.",
                exception);
        }
    }

    /// <inheritdoc />
    public string? GetActivityDetail(object input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return DescribeActivity((TInput)input);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetResourcePaths(object input, ToolInvocationContext context)
    {
        return GetResourcePaths((TInput)input, context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSecretReferences(object input)
    {
        return GetSecretReferences((TInput)input);
    }

    /// <inheritdoc />
    public string? GetExecutable(object input)
    {
        return GetExecutable((TInput)input);
    }

    /// <inheritdoc />
    public string? GetExecutable(object input, ToolInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return GetExecutable((TInput)input, context);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetNetworkHosts(object input)
    {
        return GetNetworkHosts((TInput)input);
    }

    /// <inheritdoc />
    public IReadOnlyList<ToolResourceClaim> GetSchedulingClaims(object input, ToolInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);

        // Derive path and repository claims from the declared side effect.
        var accessMode = Definition.SideEffect switch
        {
            ToolSideEffect.ReadOnly => ToolAccessMode.Read,
            ToolSideEffect.WritesFiles or ToolSideEffect.WritesRepositoryMemory or ToolSideEffect.WritesExternalData => ToolAccessMode.Write,
            _ => ToolAccessMode.Execute,
        };
        var claims = GetResourcePaths((TInput)input, context)
            .Select(path => new ToolResourceClaim(
                ToolResourceKind.Path,
                Path.GetFullPath(path, context.RepositoryPath),
                accessMode))
            .ToList();
        claims.Add(new ToolResourceClaim(
            ToolResourceKind.Repository,
            Path.GetFullPath(context.RepositoryPath),
            accessMode));

        // Include semantic workspace and process capacity when required.
        if (Definition.Category == ToolCategory.SemanticSearch && context.WorkspaceId is { } workspaceId)
        {
            claims.Add(new ToolResourceClaim(
                ToolResourceKind.SemanticWorkspace,
                workspaceId.Value.ToString("D"),
                accessMode));
        }

        // Reserve process capacity for executable tool requests.
        if (GetExecutable((TInput)input, context) is not null)
        {
            claims.Add(new ToolResourceClaim(ToolResourceKind.ProcessPool, "host", ToolAccessMode.Execute));
        }

        return claims;
    }

    /// <inheritdoc />
    public async Task<ToolExecutionEnvelope> ExecuteAsync(
        object input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync((TInput)input, context, cancellationToken);
        return CreateEnvelope(result);
    }

    /// <inheritdoc />
    public async Task<ToolExecutionEnvelope> ExecuteExternalWriteAsync(
        object input,
        ToolExecutionContext context,
        Action markDispatched,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(markDispatched);
        var result = await ExecuteExternalWriteAsync((TInput)input, context, markDispatched, cancellationToken);
        return CreateEnvelope(result);
    }

    /// <summary>Executes validated typed input.</summary>
    public abstract Task<ToolExecution<TOutput>> ExecuteAsync(
        TInput input,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Executes a typed external write, marking dispatch before executor handoff by default.</summary>
    /// <remarks>Adapters with their own admission must override this and defer the marker until admission completes.</remarks>
    protected virtual Task<ToolExecution<TOutput>> ExecuteExternalWriteAsync(
        TInput input,
        ToolExecutionContext context,
        Action markDispatched,
        CancellationToken cancellationToken = default)
    {
        markDispatched();
        return ExecuteAsync(input, context, cancellationToken);
    }

    /// <summary>Validates type-specific invariants after JSON schema binding.</summary>
    protected abstract void ValidateInput(TInput input);

    /// <summary>Creates a sanitized schema-mismatch message suitable for model-visible correction.</summary>
    protected virtual string CreateSchemaMismatchMessage(JsonException exception, string argumentsJson)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(argumentsJson);
        var path = BoundJsonPath(exception.Path);
        return path is null
            ? "Tool arguments do not match the declared input schema."
            : $"Tool arguments do not match the declared input schema at {path}.";
    }

    /// <summary>Returns optional concise context for interactive activity display.</summary>
    protected virtual string? DescribeActivity(TInput input)
    {
        return null;
    }

    /// <summary>Returns paths evaluated by host policy.</summary>
    protected virtual IReadOnlyList<string> GetResourcePaths(
        TInput input,
        ToolInvocationContext context)
    {
        return [];
    }

    /// <summary>Returns logical secret references evaluated by host policy.</summary>
    protected virtual IReadOnlyList<string> GetSecretReferences(TInput input)
    {
        return [];
    }

    /// <summary>Returns an executable evaluated by host policy.</summary>
    protected virtual string? GetExecutable(TInput input)
    {
        return null;
    }

    /// <summary>Returns an executable evaluated by host policy for this invocation context.</summary>
    protected virtual string? GetExecutable(TInput input, ToolInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return GetExecutable(input);
    }

    /// <summary>Returns network hosts evaluated by host policy.</summary>
    protected virtual IReadOnlyList<string> GetNetworkHosts(TInput input)
    {
        return [];
    }

    private static ToolExecutionEnvelope CreateEnvelope(ToolExecution<TOutput> result)
    {
        // Reject missing output before creating the dynamic result.
        if (result.Value is null)
        {
            throw new InvalidOperationException("A tool returned a null output value.");
        }

        // Transfer typed output into the host-owned execution envelope.
        return new ToolExecutionEnvelope(
            result.Value,
            result.Sources,
            result.IsTruncated,
            ModelResultContent: result.ModelResultContent,
            TransientActivityDetail: result.TransientActivityDetail,
            Failure: result.Failure,
            Images: result.Images,
            Suspension: result.Suspension)
        {
            RetainedEvidenceContent = result.RetainedEvidenceContent,
        };
    }

    private string NormalizeOptionalNullArguments(string argumentsJson)
    {
        // Avoid parsing when no null argument can be present.
        if (!argumentsJson.Contains("null", StringComparison.Ordinal))
        {
            return argumentsJson;
        }

        // Inspect argument and schema objects only when null values may need removal.
        var argumentsNode = JsonNode.Parse(argumentsJson, nodeOptions: _jsonNodeOptions);

        // Leave non-object input for typed schema validation.
        if (argumentsNode is not JsonObject argumentsObject)
        {
            return argumentsJson;
        }

        // Read the declared schema before removing optional nulls.
        var schemaNode = JsonNode.Parse(Definition.InputSchema.JsonSchema, nodeOptions: _jsonNodeOptions);

        // Keep arguments unchanged when no object schema is available.
        if (schemaNode is not JsonObject schemaObject)
        {
            return argumentsJson;
        }

        // Serialize only when schema-driven normalization changed the arguments.
        var definitions = schemaObject["$defs"] as JsonObject;
        return RemoveOptionalNulls(argumentsObject, schemaObject, definitions)
            ? argumentsObject.ToJsonString()
            : argumentsJson;
    }

    private static bool RemoveOptionalNulls(
        JsonObject valueObject,
        JsonObject schemaObject,
        JsonObject? definitions)
    {
        // Resolve local references before inspecting property declarations.
        var effectiveSchema = ResolveSchema(schemaObject, definitions) ?? schemaObject;

        // Stop when the schema has no declared object properties.
        if (effectiveSchema["properties"] is not JsonObject properties)
        {
            return false;
        }

        // Remove only optional nulls rejected by their schema, then recurse into declared nested shapes.
        var required = ReadRequiredProperties(effectiveSchema);
        var changed = false;

        // Check a copy so optional entries can be removed safely.
        foreach (var property in valueObject.ToArray())
        {
            var propertySchema = FindPropertySchema(properties, property.Key, definitions);

            // Leave undeclared properties for typed validation.
            if (propertySchema is null)
            {
                continue;
            }

            // Remove only optional null properties that reject null.
            if (property.Value is null)
            {
                // Keep required properties and explicit nullable values.
                if (!required.Contains(property.Key) && !SchemaAllowsNull(propertySchema))
                {
                    _ = valueObject.Remove(property.Key);
                    changed = true;
                }

                continue;
            }

            // Apply the same null rules to declared nested objects and arrays.
            var nestedSchema = ResolveSchema(propertySchema, definitions) ?? propertySchema;

            // Normalize declared child objects with the same rules.
            if (property.Value is JsonObject nestedObject)
            {
                changed |= RemoveOptionalNulls(nestedObject, nestedSchema, definitions);
            }

            // Normalize child arrays when their item schema is known.
            else if (property.Value is JsonArray nestedArray
                && TryGetArrayItemSchema(nestedSchema, definitions) is { } itemSchema)
            {
                changed |= RemoveOptionalNullsFromArray(nestedArray, itemSchema, definitions);
            }
        }

        return changed;
    }

    private static bool RemoveOptionalNullsFromArray(
        JsonArray array,
        JsonObject itemSchema,
        JsonObject? definitions)
    {
        // Visit nested containers without removing array positions.
        var changed = false;

        // Keep array positions while normalizing nested containers.
        foreach (var item in array)
        {
            // Apply object property rules to each object item.
            if (item is JsonObject itemObject)
            {
                changed |= RemoveOptionalNulls(itemObject, itemSchema, definitions);
            }

            // Recurse into nested arrays with a declared item shape.
            else if (item is JsonArray nestedArray
                && TryGetArrayItemSchema(itemSchema, definitions) is { } nestedItemSchema)
            {
                changed |= RemoveOptionalNullsFromArray(nestedArray, nestedItemSchema, definitions);
            }
        }

        return changed;
    }

    private static JsonObject? FindPropertySchema(
        JsonObject properties,
        string propertyName,
        JsonObject? definitions)
    {
        // Match declared property names using the input binding case rules.
        foreach (var property in properties)
        {
            // Return the schema for the matching declared name.
            if (string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value is JsonObject schema)
            {
                return ResolveSchema(schema, definitions) ?? schema;
            }
        }

        return null;
    }

    private static JsonObject? TryGetArrayItemSchema(JsonObject schema, JsonObject? definitions)
    {
        var effectiveSchema = ResolveSchema(schema, definitions) ?? schema;
        return effectiveSchema["items"] is JsonObject itemSchema
            ? ResolveSchema(itemSchema, definitions) ?? itemSchema
            : null;
    }

    private static JsonObject? ResolveSchema(JsonObject schema, JsonObject? definitions)
    {
        // Resolve only valid references into local definitions.
        if (definitions is null
            || schema["$ref"] is not JsonValue refValue
            || !refValue.TryGetValue<string>(out var reference)
            || string.IsNullOrWhiteSpace(reference)
            || !reference.StartsWith("#/$defs/", StringComparison.Ordinal))
        {
            return null;
        }

        // Resolve only local schema definitions.
        var name = reference["#/$defs/".Length..];
        return definitions.TryGetPropertyValue(name, out var definition)
            && definition is JsonObject definitionObject
                ? definitionObject
                : null;
    }

    private static HashSet<string> ReadRequiredProperties(JsonObject schema)
    {
        // Start with no required properties until the schema declares them.
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Return the empty set when no required list is declared.
        if (schema["required"] is not JsonArray requiredArray)
        {
            return required;
        }

        // Retain valid required-property names with case-insensitive lookup.
        foreach (var item in requiredArray)
        {
            // Ignore invalid entries in the required-property list.
            if (item is JsonValue value && value.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name))
            {
                required.Add(name);
            }
        }

        return required;
    }

    private static bool SchemaAllowsNull(JsonObject schema)
    {
        // Check direct null declarations before union and enum forms.
        if (schema["type"] is JsonValue typeValue
            && typeValue.TryGetValue<string>(out var typeName)
            && string.Equals(typeName, "null", StringComparison.Ordinal))
        {
            return true;
        }

        // Accept null as one member of a type union.
        if (schema["type"] is JsonArray typeArray
            && typeArray.Any(item => item is JsonValue value
                && value.TryGetValue<string>(out var arrayType)
                && string.Equals(arrayType, "null", StringComparison.Ordinal)))
        {
            return true;
        }

        // Check the remaining enum and anyOf representations.
        if (schema["enum"] is JsonArray enumArray && enumArray.Any(static item => item is null))
        {
            return true;
        }

        return schema["anyOf"] is JsonArray anyOf
            && anyOf.Any(static item => item is JsonObject anyOfObject
                && anyOfObject["type"] is JsonValue value
                && value.TryGetValue<string>(out var anyOfType)
                && string.Equals(anyOfType, "null", StringComparison.Ordinal));
    }

    private static string? BoundJsonPath(string? path)
    {
        // Omit missing schema paths from model-visible errors.
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // Bound and neutralize the path before using it in an error message.
        var maximumContentCharacters = MaximumSchemaPathCharacters - TruncationSuffix.Length;
        var builder = new StringBuilder(Math.Min(path.Length, maximumContentCharacters));
        var truncated = false;

        // Copy a bounded path without whitespace or control characters.
        foreach (var character in path)
        {
            // Stop before consuming space reserved for the truncation mark.
            if (builder.Length == maximumContentCharacters)
            {
                truncated = true;
                break;
            }

            builder.Append(char.IsWhiteSpace(character) || char.IsControl(character) ? ' ' : character);
        }

        // Suppress empty paths and mark any truncation.
        var result = builder.ToString().Trim();

        // Suppress paths that contain no visible text.
        if (result.Length == 0)
        {
            return null;
        }

        return truncated
            ? result.TrimEnd() + TruncationSuffix
            : result;
    }
}

/// <summary>Exception carrying authoritative execution-boundary timing from a tool adapter.</summary>
public sealed class ToolExecutionException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ToolExecutionException"/> class.</summary>
    public ToolExecutionException()
        : this("A tool failed during execution.", ToolErrorClassification.ExecutionFailure)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ToolExecutionException"/> class.</summary>
    public ToolExecutionException(string message)
        : this(message, ToolErrorClassification.ExecutionFailure)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ToolExecutionException"/> class.</summary>
    public ToolExecutionException(string message, Exception innerException)
        : this(message, ToolErrorClassification.ExecutionFailure, null, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ToolExecutionException"/> class.</summary>
    public ToolExecutionException(
        string message,
        ToolErrorClassification classification,
        long? authoritativeElapsedMilliseconds = null,
        Exception? innerException = null,
        string? transientError = null)
        : base(message, innerException)
    {
        ErrorClassification = classification;
        AuthoritativeElapsedMilliseconds = authoritativeElapsedMilliseconds;
        TransientError = transientError;
    }

    /// <summary>Gets the normalized failure classification.</summary>
    public ToolErrorClassification ErrorClassification { get; }

    /// <summary>Gets authoritative elapsed milliseconds, or null when unavailable.</summary>
    public long? AuthoritativeElapsedMilliseconds { get; }

    /// <summary>Gets process-local actionable failure text that must not be published durably.</summary>
    public string? TransientError { get; }
}

/// <summary>Exception thrown before execution when arguments violate the declared contract.</summary>
public sealed class ToolArgumentValidationException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ToolArgumentValidationException"/> class.</summary>
    public ToolArgumentValidationException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ToolArgumentValidationException"/> class.</summary>
    public ToolArgumentValidationException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ToolArgumentValidationException"/> class.</summary>
    public ToolArgumentValidationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
