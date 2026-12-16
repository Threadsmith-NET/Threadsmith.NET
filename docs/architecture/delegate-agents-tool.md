# `delegate_agents` under the hood

This document explains the model-visible `delegate_agents` tool. Children can investigate, implement, or review using tools inherited from the parent's actual request, under the parent's existing permissions. An explicit `readOnly` selection narrows that tool surface to inspection. Parent source writes use the shared direct-edit application.

## Mental model

`delegate_agents` is a synchronous tool call backed by asynchronous child work. Children in one `agents` array can run concurrently within configured scheduler concurrency. Separate calls in the same model-response batch execute sequentially; the delegation tool itself is not advertised to children:

```text
parent model
    |
    | delegate_agents({ agents: [...] })
    v
validate input and freeze authority
    |
    v
create delegation plan with frozen caller authority
    |
    v
schedule bounded children concurrently
    |
    +--> assemble child context --> child model/tool loop --> final response
    +--> assemble child context --> child model/tool loop --> final response
    +--> assemble child context --> child model/tool loop --> final response
    |
    v
write joined checkpoint
    |
    v
retain responses separately from host-owned role/model/status metadata
    |
    v
project one compact model-visible result
```

The parent receives final responses, not child transcripts or hidden reasoning. Each child gets a fresh model request containing its frozen assignment, applicable repository instructions, governed evidence, and an inherited or explicitly narrowed tool inventory. Existing cooperative steering can add lower-authority user context at a model/tool boundary without changing that authority.

## End-to-end flow

### 1. Availability is decided before the model sees the tool

Application composition registers `delegate_agents` only when the configured model catalog can satisfy the child request's capability requirements. An ordinary final response has no required structured-output shape. Ordinary tool availability still applies, including repository trust, an open workspace, effective tool enablement, and invocation policy.

Each conversation, native-skill, and child model request owns an exact snapshot of its advertised tool registrations and invoking scope. Inheritance resolves against that snapshot, not against a newer global registry state. The snapshot remains available through that request's tool execution and descendant joins, then is released. The ordinary pipeline applies policy, approval, and cancellation checks to the captured request authority.

Primary implementation:

- `ConversationToolAvailability` decides whether delegation is compatible with the current model catalog.
- `ConversationToolSnapshotStore` freezes and resolves exact parent `ToolRegistration` identities.
- `ApplicationComposition` and `IntegrationComposition` compose the tool and its authorities.

### 2. The tool validates a deliberately small input

The model supplies an array of child requests and may supply common context once:

```json
{
  "sharedContext": "Inspect the current execution implementation. Cite exact files and preserve the checkout.",
  "agents": [
    {
      "task": "Trace the cancellation path.",
      "context": "Focus on delegation checkpoints.",
      "role": "explorer",
      "toolAccess": "readOnly"
    }
  ]
}
```

`agents[].role` is the exact, case-sensitive package selector and defaults to `explorer`. The shipped IDs remain `explorer`, `implementer`, `securityReviewer`, `testReviewer`, `performanceReviewer`, `architectureReviewer`, and `bugReviewer`; enabled user and repository packages add IDs without enum members or runner registrations. The tool advertises selectable IDs and bounded short descriptions, never persona bodies. This cached metadata is not authorization: unknown, disabled, unverified, changed, or ambiguous packages fail authoritative resolution before scheduling. Unknown fields remain invalid. The model cannot choose child IDs, provider/profile/reasoning, budgets, deadlines, trust, sensitivity, workspace roots, individual tool IDs, approval, or concurrency. Host policy owns those values.

`sharedContext` and `agents[].context` are optional nullable strings. Each child requires non-whitespace text in at least one of them. Use `sharedContext` for common target identity, captured evidence IDs, source-access instructions, requirements, preservation constraints, and response instructions. Keep each child's `task` focused and use its `context` only for additional individual details. Existing calls containing only individual contexts retain their behavior.

Primary implementation:

- `DelegateAgentsContracts` owns input/output DTOs, limits, and validation.
- `DelegateAgentsTool` owns the model-visible schema and execution entry point.

### 3. The host freezes a delegation plan

`DelegateAgentsPlanFactory.PrepareResolvedAsync` resolves ordinary model selectors through the Core `IAgentCatalog` contract composed in App. It freezes each verified package identity, digest, persona, source, and tool requirements onto an `AgentAssignment` before scheduling. Execution does not depend on Skills. The plan also records host-generated parent/session/run/assignment identities, workspace, repository and baseline identities, attempt and generation, budgets, internal role classification, stopping rules, sensitivity, tool policy, and failure policy. Package IDs never replace run or assignment IDs for scheduling or cancellation. The existing synchronous `Create` path is reserved for host-owned known-role assignments without package provenance.

Before freezing an assignment, the factory trims the outer whitespace of both context fields, prefixes the shared text to the individual text with a blank line, and stores the result in the existing `InitialContext`. A single nonempty field is used by itself. The expanded context follows ordinary validation, persistence, token estimation, prompt escaping, and capacity admission as untrusted user task data; it does not grant evidence access or change authority. The onboarding investigator's existing 8,192-character task-and-brief limit includes the expanded context and separator. Shared context reduces model-authored repetition in the parent's delegation call; every child still receives its own copy in its model input.

Conversation delegation creates:

- the exact package `AgentId`, plus the compatible shipped host classification (`Explorer` for custom IDs);
- mode `SharedWorkspace` for `inherit`, or `ReadOnlyBaseline`/`ReadOnlyReview` for explicit `readOnly` assignments;
- the common `agent-response/1` contract marker and runner version, with no required body format;
- configured ordinary child operational budgets;
- one frozen generation.

`inherit` narrows the parent's exact advertised registrations using the package's `requiredTools`, `optionalTools`, and `inheritAvailableTools`. Missing optional tools are omitted; missing required tools, incompatible minimum tool contract versions, or insufficient repository trust reject before scheduling. `write_file`, `edit_source`, and `run_process` additionally require an explicit required/optional declaration, an exact caller registration, and `inherit`; general inheritance alone cannot grant them. The same `AgentToolPolicy` restrictions apply to model advertisement and direct dispatch.

The only hidden-tool exception is an explicitly required `NativeSkillTools` helper absent from the caller snapshot. Planning uses the existing native invocation-local resolver, retaining consent, explicit denial, trust, allowlist, child-availability, feature-readiness, and contract-version checks. It cannot recover a stale caller registration or admit a privileged tool. `PreparedDelegationExecution` carries exact registrations per assignment/run outside durable plans and checkpoints; parent visibility and saved enablement are unchanged. The runner rechecks identity and required availability before model rounds and tool batches, and dispatch retains the ordinary pipeline's exact-registration checks. It never substitutes a newer implementation by name. Tools whose `ToolDefinition.SubagentAvailable` is `false` are removed before constructing the child policy. This property defaults to `true`; `delegate_agents` and the parent-owned `pr_fetch` acquisition tool set it to `false`, so a child cannot start another delegation or reacquire delegated PR evidence. `inspect_skill` and `invoke_skill` are conditionally available under child policy, not a grant of general workflow authority. The child runner also filters the captured registrations, including for directly constructed or older assignments. The retained tools preserve the caller's trust, path, executable, network, approval, and tool restrictions. `readOnly` is the explicit narrower option: approval-free, non-network read tools, excluding process/code execution, writes, and workflow tools other than `inspect_skill` and `invoke_skill`. Skill procedures remain constrained by that same read-only policy at every model request and tool dispatch. Retained inspection tools can still use their declared executable dependencies under the caller's allowlist. Shared-workspace children do not receive isolated worktrees; overlapping edits and builds need coordinated ownership.

Primary implementation:

- `DelegateAgentsPlanning` creates the plan and narrows child authority.
- `AgentToolPolicy` scopes and validates every child invocation.
- `DelegationPlanValidator` validates identities, graph shape, budgets, and assignment authority.

### 4. The scheduler runs observed in-process children

`DelegationCoordinator` writes accepted and queued checkpoints, then calls `AgentRunScheduler`. The scheduler enforces:

- total queue capacity;
- global active-child capacity;
- per-parent active-child capacity;
- dependency ordering and hierarchical cancellation;
- bounded shutdown observation.

Global and per-parent concurrency limits apply to all roles. The scheduler has no separate implementer capacity limit.

Every child is a normal asynchronous .NET task. There is no child agent process. Queue saturation returns a failed terminal checkpoint with terminal child outcomes, allowing `DelegateAgentsTool` to return a structured failure rather than leak a scheduler exception.

The generic scheduler retains support for host-owned nested work; `delegate_agents` is unavailable to child models. For nested work, the scheduler uses execution ancestry to release its active permits while descendants run and reacquires them before it resumes. This permits nested fork/join with a one-child active limit. The ancestor's original deadline and cancellation remain effective. Orchestration tools retain batch scheduling but do not hold a single source slot across descendant work.

Progress writes carry monotonically increasing revisions. A stale progress write cannot replace a newer terminal checkpoint.

Primary implementation:

- `AgentRunScheduler` owns admission, concurrency, dependency observation, and cancellation.
- `DelegationCoordinator` owns lifecycle checkpoints and join disposition.
- `DelegationCheckpointStore` persists the latest revision.

### 5. Each child gets governed context, not parent history

`AgentRoleRunnerRegistry` selects the existing runner by host classification while retaining one parent join. All packages share model/tool execution through `ModelExplorerAssignmentRunner`. Before queued work starts, at each model round, and before tool continuation, the catalog revalidates the frozen package against current integrity and enablement. Changes refuse execution rather than substituting another version. `ChildAgentPrompt` supplies the frozen persona as lower-authority User data after host System and repository Developer instructions. Host-owned assignments without package snapshots retain the existing shipped-role prompt assets and classification. Shipped classification still controls role model routing and legacy review behavior; custom IDs use ordinary Explorer defaults. A persona is not an output parser and cannot grant tools or change host policy. `AgentContextAssembler` includes every eligible, non-stale parent evidence item allowed by the child sensitivity policy. Repository instructions are resolved independently for the child.

`AgentRoleModelConfiguration` validates trusted `agents:roleModels` at startup. `AgentRoleModelPolicy` holds the immutable role mappings and provider bindings. `AgentModelSelector` applies application assignment pin, role mapping, inherited preference, then compatible default precedence. Configured role routes and their fallback candidates use a catalog and dispatcher built without repository entries, preventing a same-ID repository provider override from redirecting the request or its credentials.

Only source `RoleConfiguration` sets `UsesTrustedCatalog`. `ApplicationPin`, `Inherited`, and `Default` retain ordinary effective-catalog dispatch and its normal repository configuration and secret-source rules. A model preference inherited from the parent does not gain trusted routing authority. Role and field names are case-sensitive, while provider IDs and reasoning names are case-insensitive. Invalid configuration fails startup; compatible runtime fallback does not excuse a malformed or unsupported startup mapping.

Selection records configured and effective provider/profile/reasoning, source, and any fallback reason in `AgentModelProvenance`. Every actual request is checked for capability, workload, capacity, sensitivity, cost, deadline, and provider compatibility before I/O. A changed profile requires rebuilding instructions and capacity estimates and checking again. Only host selection can make that fallback; model output cannot reroute the child. See [models for delegated roles](../operations/model-providers.md#models-for-delegated-roles) for configuration and startup errors.

On every round, `ChildAgentModelLoop.FitRequest` checks the prepared request, including the output reserve, against the selected model's context window. If selection changes the model, the loop prepares the request again. If the request cannot fit, fitting fails rather than dropping evidence or instructions.

The request does not contain:

- parent or sibling transcripts;
- hidden reasoning;
- repository/network tools absent from the exact parent request, except explicitly required native helpers admitted as described above; the child-local `read_agent_evidence` lookup is a separate read capability restricted to previously delivered IDs;
- mutable global model or tool state;
- initial evidence omitted before its first delivery.

Primary implementation:

- `AgentContextAssembler` selects every policy-eligible governed evidence item.
- `ChildAgentModelLoop` fits each provider request and tracks delivered evidence IDs across rounds.
- `ChildAgentPrompt` renders instructions, role amendment, assignment, evidence, and tools.
- `ChildAgentInstructions` resolves the applicable repository instruction bundle.

### 6. The child returns its own final response

`ChildAgentHistory` tracks inherited evidence as its first group, followed by completed call/result batches plus their progress or correction messages. The common active-turn compactor can replace an older, previously delivered prefix with working notes, using child-specific token/percentage triggers and a recent-context target. Initial role/task/instruction messages and user steering are never eligible. Inherited evidence becomes eligible after its first verbatim delivery and retains its original IDs in the archived evidence index. The newest batch remains exact. Replacement must reduce the fully estimated request by the configured minimum, including the summary and archived evidence index. A failed attempt leaves the same messages active and observes the configured interval before retry. `HistoryRewriteGeneration` invalidates provider continuation state after each replacement. Normal request prefixes remain stable between replacements.

Child summaries use the already sanitized result content for useful paths and code locations. They do not send a duplicate raw-provenance file inventory or append an empty inventory claiming that no files were read. Every archived evidence ID remains in the child's separate index, without limiting it to the summary generator's metadata projection.

The summary request uses the same optional global compaction profile and reasoning as the main loop, selected by trusted `context:activeTurnCompaction:profileId` and `reasoningLevel`. App passes one immutable candidate descriptor through the runner factory; configured summaries use the repository-excluding provider and instructions even when the task model uses ordinary routing. Without a global profile, summaries use the child's selected model and reasoning. The task model still owns the pressure trigger and subsequent ordinary requests. Shared deployed compaction prompts advertise no tools or requirements on the child's eventual response. Summary usage contributes to both session and child totals. An ActivitySource named `Threadsmith.Execution.ChildAgentCompaction` records before/after estimates and outcome without source content. History tuning lives in trusted `agents:delegation:compaction`; see the [user guide](../user-guide.md#subagent-history-and-evidence).

`ChildAgentEvidenceTool` is a request-local capability, not a new parent or repository tool registration. The loop passes it through the central invocation pipeline with a context allowing only that lookup. Ordinary inspection registrations come from the exact parent snapshot or the explicitly required native-helper capture described above. Typed lookup arguments and the ordinary batch are prepared before execution; repository inspections use the existing batch pipeline and memory lookups use direct pipeline invocation. The lookup checks session, child run, delivered-ID membership, and current evidence staleness. It returns only the original sanitized stored content, with no fresh filesystem or network access. A lookup does not duplicate evidence or gain another child's access. Children with deny-all tool policy or an explicit lookup deny do not receive this capability.

`ChildAgentModelLoop` streams model output, executes validated inherited or read-only tool batches, stores each tool result as child-owned evidence, and sends a bounded tool-result continuation back to the child. Valid JSON tool content is embedded directly in the continuation envelope instead of being serialized as an escaped JSON string inside that envelope; non-JSON content remains a string. Provider adapters still encode the complete envelope according to their transport protocol. One immutable tool-schema estimate is reused across continuation rounds. Wire accounting includes message content, tool-call IDs, tool names, framing, tool schemas, and output reserve.

Instructions encourage focused inspection, batching independent calls, and using relevant semantic or structural evidence. These are guidance for useful work, not a required response template or a semantic acceptance test.

`ChildAgentEvidenceProgressTracker` seeds coverage from all delivered parent evidence and observes the exact sanitized result plus attributable sources for each child tool invocation. After every batch, the host appends an advisory progress message that distinguishes newly attributed files/source identities from merely distinct result payloads. A different payload without attributable source expansion is not represented as evidence-coverage progress. Feedback discourages equivalent repeated requests while telling the Explorer to continue with another relevant approach when a requested claim remains unsupported; one empty, noisy, irrelevant, or incomplete result is not a terminal gap. This signal is not a quota, role-independent workflow, or authority boundary: it never blocks a tool, prescribes a retrieval sequence, removes a result, drops prior messages, or replaces parent evidence, applicable `AGENTS.md`, configured prompt appends, or inherited policy.

The final body is stored unchanged in `AgentRunOutcome.Response`. Plain text, JSON, whitespace, and an empty string are all permitted. A non-null response distinguishes a new ordinary reply from legacy structured outcomes; no summary, findings, review fields, citation GUIDs, or other body contents are required. The loop does not parse ordinary responses into role DTOs or issue response-format repair turns.

The ledger records model tokens, tool calls, evidence items, files, bytes, and actions. Each request must still fit the selected model's real context window and provider output limit. Active request, tool-payload, transport, deadline, and final-envelope resource controls remain separate from the unrestricted response body. Tool arguments still undergo central validation and policy checks. Cancellation or a transport failure remains a terminal failure/cancellation, not a successful empty reply.

Completion is a host transport/join status, not a judgment that the answer is correct, useful, or complete. A clean review grants no approval and proves no test execution. Actual changes and checks are established by their tool results, not by the child's role or response.

Primary implementation:

- `ChildAgentModelLoop` owns streaming, continuations, tool batches, and resource charging.
- `ChildAgentEvidenceProgressTracker` measures distinct coverage without trimming context or enforcing a quota.
- `DelegationOutcomeClassifier` distinguishes ordinary response completion from legacy structured results and approved mutation protocols.
- `AgentBudgetLedger` enforces hierarchical resource reservations.
- `ModelWireEstimator` performs conservative provider-neutral request accounting.

### 7. Responses cross a durable join boundary

The host checks frozen assignment identity, role, generation, mode, and terminal status independently of the response body. A successful response is exposed only after the authoritative joined checkpoint is durable. Cancellation or stale-generation output cannot acquire authority by returning convincing prose.

Ordinary responses are opaque child claims, not verified findings or parent evidence. The host does not infer structured findings from JSON-looking text, invent citations, or promote claims that tests passed. Governed tool evidence and delivered-ID accounting remain available independently of the final body.

Core retains legacy structured outcome/checkpoint DTOs, which `DelegationCheckpointStore` deserializes for persisted compatibility. Their finding-admission path still validates identity, generation, schema, delivered citations, and provenance before atomic parent-evidence publication. This does not retain role-output parsers or impose a schema on new ordinary replies.

Primary implementation:

- `AgentFindingAdmission` validates identity, generation, schema, citation set, and provenance.
- `EvidenceStore.TryAddBatchAsync` owns the atomic evidence/commit gate.
- `DomainEventStream.PublishCommittedBatchAsync` prevents observers from seeing uncommitted evidence and bounds committed subscriber delivery.

### 8. The parent receives a compact projection

`DelegateAgentsResultProjector` maps the durable checkpoint to a model-facing envelope containing the returned child text and separate host metadata. `DelegateAgentsResultRenderer` renders every supplied child response and detail block without a separate character cap. Model context-capacity and existing tool/transport checks remain applicable; the renderer does not discard reports to fit a character budget.

Ordinary text is not semantically deduplicated, graded, or converted into reviewer/implementer fields. Legacy structured result projection remains compatible without treating new JSON-looking replies as legacy DTOs.

The result contains:

- delegation and assignment IDs, exact case-sensitive `children[].agentId`, and compatible PascalCase `children[].role` classification;
- aggregate and child statuses;
- configured and effective model provenance, selection source, and fallback reason;
- final child responses;
- host-reported failures and any envelope omissions;
- bounded token and tool-call usage.

`agentId` is the selected package identity (for example `securityReviewer` or `Custom.Auditor`), not the seven-value classification in `role` (`SecurityReviewer` or `Explorer` respectively). Both successful and terminal failed/cancelled children retain this distinction. New stored assignments and outcomes retain the exact ID; legacy shipped-role records without it project the known shipped selector without fabricated digests or verification provenance. Existing child tabs and live `/agents` views display selected IDs while targeting actions by run identity.

The result excludes child conversation transcripts, hidden reasoning, provider transport payloads, and mutable host objects. A response may contain unsupported claims; returning it does not verify those claims.

## Failure and cancellation semantics

The important rule is that every path becomes inspectable terminal state:

| Condition | Result |
|---|---|
| Every ordinary child completes and joins with a present response, even empty | `Completed` |
| At least one child completes and another fails or is cancelled | `Partial` |
| No child completes successfully | `Failed` |
| Parent cancellation wins before join commit | `Cancelled` |
| Queue capacity rejects admission | `Failed` with terminal child outcomes |
| Legacy structured finding validation or evidence join fails | `Failed`; no partial parent evidence |
| Cancellation arrives after join commit | Joined result remains authoritative |

Cancellation is cooperative, but non-cooperative work is still observed at host-owned wait boundaries. A cancelled or obsolete generation cannot publish an authoritative joined response or legacy finding later. Ordinary formatting, missing role fields, or answer quality do not determine host completion.

## Approved implementation and persisted inspection

`delegate_agents` is the sole subagent launch entry point. The plan factory requires host-owned model-origin invocation metadata and the exact model-visible tool snapshot before creating assignments. Direct headless start commands and automatic approved-plan preflight/implementation wrappers are removed; inspection and cancellation remain available.

Parent and eligible delegated source edits use the shared `SourceEditApplication`, retaining exact-diff authorization, transactions, durable effects and advisory compiler feedback. Child `edit_source` requires the named declaration, exact caller registration, `inherit`, ordinary enablement/trust/approval, and assignment mutation scope. Scope is checked against requested, materialized (including rename expansion), approved, and recovery effects; move endpoints are both checked. Inspection roots remain inherited and do not become extra mutation roots. `write_file` likewise retains ordinary path/artifact policy and child mutation scope. The built-in `run_process` checks its working directory as an execution location rather than a mutation endpoint, preserving command policy, executable allowlists, path policy and approval; assignment roots are not a process sandbox. Builds and tests require explicit invocation; completing a response does not launch validation.

`Checkpoint.Assignments` stores role, contract marker, runner version, and configured/effective provider/profile/reasoning with source and fallback. Outcomes retain their effective model provenance and optional `Response`. An empty ordinary response is distinct from a missing/null response in a legacy structured checkpoint. `/agents <id>` projects the role and effective provider/profile/reasoning/source/fallback alongside lifecycle state. Reading persisted state does not resume work: the coordinator has no automatic resume API for interrupted delegated model loops. Further delegation requires a new generation; it cannot continue an old provider stream. Historical execution records remain readable without resuming removed plan execution.

## Component review map

For a focused code review, read these files in order:

1. `DelegateAgentsTool.cs`: public tool contract and four-step execution path.
2. `DelegateAgentsContracts.cs`: DTOs, limits, and strict input validation.
3. `DelegateAgentsPlanning.cs`: host-owned assignment and authority construction.
4. `DelegationOrchestration.cs`: scheduler, checkpoints, cancellation, and join arbitration.
5. `AgentRoleRunnerRegistry.cs`, `ModelExplorerAssignmentRunner.cs`, `ChildAgentPrompt.cs`, and `Prompts/`: runner selection, role amendments, child composition, and parent join.
6. `ChildAgentModelLoop.cs`: per-round request fitting and the bounded model/tool continuation loop.
7. `AgentContext.cs`: child context selection and finding admission.
8. `EvidenceStore.cs`: atomic evidence batch commit.
9. `DelegateAgentsResultProjector.cs` and `DelegateAgentsResultRenderer.cs`: final bounded output.
10. `AgentRoleModelConfiguration.cs`, `AgentRoleModelPolicy.cs`, and `AgentModelSelection.cs`: trusted routing, precedence, and request checks.
11. `SourceEditApplication.cs`: shared source-edit materialization, exact authorization, durable effects and feedback.
12. `ContextContracts.cs` and `ContextAssembler.cs`: ordinary request assembly and complete capacity checks.

Application composition connects these services to provider dispatch, persistence, terminal inspection, and the central tool policy.

## Deliberate non-goals

The conversation tool does not:

- grant tools or permissions absent from the parent request;
- automatically merge, commit, push, rebase, or cherry-pick;
- transfer raw child conversation state to the parent;
- let the model select authority or resource limits;
- infer runtime-only evidence that no authorized tool returned;
- treat a worktree as a security sandbox.

Operational usage and troubleshooting are documented in [Parallel-agent operations](../operations/parallel-agents.md).

## Native skills

Native model procedures use the same request-scoped tool snapshot and `delegate_agents` entry as conversation models. The actual model call owns the snapshot and frozen parent model/reasoning selection. Role configuration still takes precedence over inherited selection. A skill name, prompt or manifest cannot grant delegation authority. There is no special review entry.

Eligible child snapshots can include `inspect_skill` and `invoke_skill`. Invocation uses the existing native workflow or Claude adapter under the child's run identity, cancellation, paths, permissions, aggregate budget and evidence accounting; it does not schedule a second child. Admission captures exact registrations for the workflow lifetime. Required native helpers remain subject to child policy; inherited and optional tools cannot escape the caller snapshot. Missing or denied required dependencies, including `delegate_agents`, reject before procedure model work. Child workflows cannot request host-action steps or parent-only question authority. Host-owned child identity continues to prohibit nested delegation even inside a procedure.

Parent resume and continuation still revalidate against current session authority rather than a transient caller snapshot. Child-origin checkpoints instead refuse resume and continuation: they cannot reconstruct the invoking child's live authority or borrow the parent session. Ordinary model usage and tool/skill lifecycle events retain the invoking run identity.

The workspace baseline identity records provenance; it does not freeze live files. For committed reviews, resolve branch tips to commit SHAs and use those SHAs in Git reads. Keep working changes stable during a review or repeat affected reads after edits. There is no review-specific capture engine. Remote acquisition needs an available ordinary tool, such as `run_process`, with its normal trust, executable allowlist, and approval policy.
