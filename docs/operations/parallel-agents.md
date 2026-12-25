# Parallel-agent operations

Threadsmith starts subagents only for model-requested `delegate_agents` tool calls. The host validates and schedules those requests; ordinary parent execution never launches children automatically.

For a component-by-component explanation of the conversation tool, see [`delegate_agents` under the hood](../architecture/delegate-agents-tool.md).

## Safety boundary

- Child agents are in-process asynchronous .NET runs. No process hosts an agent.
- Tools can opt out of subagent visibility with `ToolDefinition.SubagentAvailable = false`. `delegate_agents` and the parent-owned `pr_fetch` acquisition tool remain excluded: children cannot create grandchildren or reacquire a delegated PR. Eligible `inspect_skill` and `invoke_skill` calls use the same child authority at every procedure step, not a blanket workflow permission.
- Ordinary conversation delegation selects verified, enabled packages, including the seven shipped IDs and custom IDs. `inherit` uses `SharedWorkspace` mode with eligible caller tools narrowed by package declarations; explicit `readOnly` selects a narrower inspection surface.
- Parent and eligible inherited-child source edits use the shared `SourceEditApplication`, retaining exact-diff authorization, transactions, durable effects and advisory compiler feedback. Children need an explicit package declaration and the caller's exact `edit_source` registration; expanded effects must stay within assignment mutation scope. Build/test validation requires explicit invocation; completion does not start it.
- Assignment mutation scope authorizes paths; it does not prove that their contents are current. Before a shared-workspace child replaces, deletes, or moves an existing explicitly named source file, that child must have a same-run `read_file` observation or verified own write. A missing observation returns `NotApplied` before staging. A changed or removed file returns `Conflict`. Both receipts name the affected file when a safe repository-relative path is available and instruct the child to read current contents, check whether the change is already present, and submit a new edit only if needed. No rejected edit is replayed automatically.
- Freshness capture and transaction identity checks run under the edit lease, including a final check before publication. They detect competing changes observed at those boundaries; they cannot prevent an external process from writing after the final check or claim to eliminate all external-writer races.
- Existing isolated-worker APIs require approved ownership and managed detached Git worktrees. Selecting `implementer` in conversation does not start a worktree worker or automatic parallel application.
- Child inspection inherits the parent’s approved repository roots and configured external read-folder grants. Assignment file/directory targets constrain mutations, not read discovery: `read_file`, `list_files`, and `search` retain the parent’s path access for those tools. Parent prohibitions and explicit child tool restrictions still apply.
- Worktrees isolate file state but are not sandboxes. Trust, prohibited paths, reparse checks, tool policy, secrets, network, process, and approval gates still apply.
- Ordinary final responses cross durable join boundaries with host-owned role, model, and status metadata. Their claims are not promoted to verified findings. Legacy structured outcomes and approved mutation packages remain separate supported contracts; hidden reasoning is not joined.
- No automatic merge, rebase, cherry-pick, commit, push, or conflict resolution occurs.

## Start from ordinary conversation

Ask Threadsmith for parallel work in a trusted repository with a selected semantic workspace. When useful, the parent model can invoke the built-in `delegate_agents` tool with one to five children by default. Independent assignments belong in the same `agents` array to run concurrently, subject to configured concurrency. Separate calls in one model-response batch run sequentially. The parent can request several assignments in one call:

```json
{
  "sharedContext": "Inspect the current execution implementation. Cite exact files, report uncertainty, and do not edit files.",
  "agents": [
    {
      "task": "Trace scheduler admission and join behavior.",
      "toolAccess": "readOnly"
    },
    {
      "role": "testReviewer",
      "task": "Check cancellation and durable checkpoint coverage.",
      "context": "Identify relevant tests; report unavailable execution explicitly.",
      "toolAccess": "inherit"
    }
  ]
}
```

Each child requires `task` and `toolAccess`, with optional `role` and `context`. Optional top-level `sharedContext` holds common target identity, captured evidence IDs, source-access instructions, requirements, workspace preservation rules, and response instructions once. Each child needs nonempty `sharedContext` or individual `context`; either field may otherwise be omitted, null, or blank. The host trims outer whitespace, joins shared then individual context with a blank line, and freezes the result through the ordinary assignment path. Existing calls with individual contexts continue working. Shared text remains untrusted task data and grants no additional tools, permissions, or evidence access. Every child receives the combined context in its own input, so this saves repetition in the lead's generated tool call rather than eliminating child input costs.

The `role` field selects an exact, case-sensitive agent package ID; omitting it selects `explorer`. Unknown, conflicting, invalid, disabled or unverified packages fail before scheduling, as do unknown fields, empty tasks or missing effective context, unsupported access values, and excess children. Persona bytes and package identity are frozen on each assignment and revalidated at execution boundaries. The model cannot choose child models, reasoning, budgets, deadlines, trust, roots, tool IDs, approvals, or concurrency. Custom IDs use the existing Explorer host classification and model route; shipped IDs retain their role mappings. Add custom packages using the [agent-authoring reference](../agent-authoring.md), without rebuilding host C#.

The shipped defaults are:

| Role | Instruction focus |
|---|---|
| `explorer` | No edits or writes. Use `toolAccess:"readOnly"` for inspection, or `toolAccess:"inherit"` for non-mutating `run_process` investigation under the parent's permissions. Answer concrete codebase questions: locate implementations, trace execution or data flow, identify relevant files and contracts, or gather evidence for planning. Return source references and uncertainties. This is the default; use implementer to plan or implement changes and specialist reviewers for their review tasks. |
| `implementer` | Explicitly assign a plan only with `toolAccess:"readOnly"`, or a subset of changes and files to implement with `toolAccess:"inherit"`. Reuse existing patterns; report changes, actual validation, and limits in ASD-STE100 Simplified Technical English (STE). The parent must prevent overlapping file edits across itself and all children. |
| `securityReviewer` | Review security risks and possible mitigations. |
| `testReviewer` | Review test coverage and useful assertions. |
| `performanceReviewer` | Review performance behavior and possible measurements. |
| `architectureReviewer` | Review ownership, dependencies, and contracts. |
| `bugReviewer` | Compare implementation with requirements and acceptance criteria; find functional bugs and regressions. |

Pass common ticket details, including Jira acceptance criteria, in `sharedContext`, with individual objectives in `task` and additional details in each child's optional `context`. The lead can retrieve those details with its enabled tools; BugReviewer uses the same child execution path and assigned-model validation as the other roles.

Children use the shared tool-call history to reject an identical tool name and argument payload, including duplicate siblings in one batch. Rejected batches return correlated error responses to the same child model before any call in the batch executes. Children reuse the parent conversation's corrective-turn state and message factory, including `execution:maxCorrectiveTurns`; accepted tool batches reset the consecutive correction count. Ordinary tool execution failures also return to the model as tool results. A single duplicate does not terminate the child when correction attempts remain. Duplicate protection stays active when operational budgets are disabled and survives context compaction. Rejected batches are not recorded, so the child can correct and resubmit them. Each child has its own history and correction state; cancellation and exhausted correction/resource limits retain their normal terminal behavior.

Parent and child system messages also load the same `System-RepositoryInspection.md` asset for semantic-tool selection, evidence reuse, batching, and completion guidance. Both execution paths use the same semantic-first admission policy for broad active-workspace C# searches. Known-file reads and scoped searches remain directly available. Semantic tools describe the active workspace; reviews of another Git revision use ref-based evidence unless that workspace matches the target. The policy does not redirect Git process calls to semantic tools.

For change reviews, that shared asset anchors all reviewer roles to the changed files and applicable requirements. Reviewers read diffs with enough target context, reuse evidence, and follow dependencies only to answer concrete questions. They distinguish introduced or worsened defects from pre-existing observations and finish after assessing assigned coverage, stating unresolved limits. The maintained review prompt retains five specialists and its existing report format. TestReviewer owns test/build execution; PerformanceReviewer can identify relevant measurements without starting overlapping runs. Ordinary Git through `run_process` remains available under existing permissions; inspection does not authorize repository scratch files.

Each ordinary role is a verified package persona framed as lower-authority User content, combined with its host-selected model and eligible tools, not an output template. A child may return any final body, including plain text, JSON, whitespace, or an empty response. No role fields, citation GUIDs, or response-format repair are required. Reviewers can run tests or save results when the corresponding tools and permissions are inherited. A proposed check or a claim that checks passed is not host verification that those checks ran; inspect the actual tool results.

Give each child a distinct task. Put common files, evidence references, and constraints in `sharedContext` and unique details in the child's `context`. Reference captured evidence instead of repeating inventories or source contents, and rely on the existing role guidance. The maintained review skill supplies one shared handoff to all five specialists; TestReviewer alone owns build/test execution. Role prompts encourage focused inspection and batching independent reads when useful. Tool progress reports distinguish new source coverage from repeated or different payloads; they do not grade the answer. Rejected tool calls remain in the conversation with their error results, so the child can see what failed and decide how to proceed.

`inherit` retains eligible caller registrations, narrowed by package requirements and child policy. `write_file`, `edit_source`, and `run_process` each require an explicit package declaration and the caller's exact registration. Required native helpers can be resolved invocation-locally only under the existing native-helper policy; optional tools do not receive that exception. Tools marked `SubagentAvailable = false`, including `delegate_agents` and `pr_fetch`, remain excluded. Trust, approved roots, prohibited paths, executable/network allowlists, approval requirements, and tool policy remain effective. `readOnly` admits approval-free, non-network reads and conditionally `inspect_skill`/`invoke_skill`, with read-only enforcement inside each skill step; it does not open other workflows, process execution, or writes. Retained inspection tools can use their declared executable dependencies under the caller's allowlist. Inheritance never grants authority the parent did not have.

Inherited children share the invoking workspace. Give overlapping file edits to one owner and coordinate builds/tests that write the same output directories. Caller cancellation, assignment deadlines, and configured resource limits still apply.

As a safety net, each turn tracks the full-file SHA-256 that every agent (parent or child, by run) last read or wrote through `read_file`, `edit_source`, or `write_file`. When an agent edits or overwrites a file it read earlier in the turn, the host compares that digest with the current bytes under a shared turn-wide mutation lease used by both write tools (`edit_source` also retains its repository edit lease). This conservatively serializes writes within the turn, including semantic renames whose endpoints are discovered during materialization. If another agent, the user's editor, or an external process changed or removed the file in the meantime, nothing is written: `edit_source` returns a `Conflict` receipt and `write_file` fails, both asking the agent to re-read the file and reconsider, because the change may already be present. Files the agent never read or wrote in the turn are not checked. An agent's own successful edits establish or advance its recorded digest, and the tracker is discarded when the turn ends.

Each actual model request owns the snapshot used to inherit tools and scope. It stays available through that request's tool calls and child joins, then is released. A skill invoked by a child uses that caller scope and model through the normal skill runner. Child-origin skill checkpoints cannot resume or continue using parent session authority; a new invocation needs fresh child admission. Parent-origin workflows retain their existing revalidation and recovery path. Model calls, usage, and tool activity use the same shared paths as ordinary conversation and native skills.

The tool returns only after the children join or terminate. Its result carries child responses separately from host-owned delegation and assignment IDs, role, status, model-selection details, usage, and aggregate status (`Completed`, `Partial`, `Failed`, or `Cancelled`). A present response, even empty, can complete; completion describes transport and join mechanics, not answer quality. Failed or cancelled transport is not successful completion. Successful siblings remain available when another child fails, producing `Partial`. The joined checkpoint becomes durable before responses are exposed as joined results. Keep the delegation ID for inspection.

Joined children carry the exact package `agentId` separately from legacy `role`. Custom IDs keep the Explorer classification for compatibility; old records without package identity project their shipped role ID. Multiple assignments using one package still have distinct assignment/run GUIDs and share the same scheduler limits.

The ordinary final body is stored in `AgentRunOutcome.Response` and is not parsed into findings, graded, or repaired. Host result-envelope limits may omit detail; they do not define a role-specific body format. Legacy structured outcomes retain their compatibility path rather than being inferred from a new response's contents.

For tab names, per-role name lists, suffix allocation, focus keys, per-agent usage, and display limits, see [agent workspace operations](agent-workspace.md). Child request counters include provider-reported reasoning only when available; these tokens are already part of output usage.

## Discover and manage packages

Use `/agents manage` for the retained package dialog, grouped by Application, User, and Repository. Arrows navigate; type to filter; F2 shows identity, source, digest and verification details; F3 → Verify checks the selected package or filtered group; Space enables/disables eligible visible entries. Mixed groups disable when any eligible member is enabled, otherwise enable. Actions persist immediately and report partial success/rejection. Esc cancels active verification or stops a toggle batch after the current item; closing preserves completed changes. Reopen after changing package files.

Text alternatives are `/agents verify <agentId>`, `/agents enable <agentId>`, and `/agents disable <agentId>`. Verification alone does not enable a new custom package. A changed digest needs new explicit approval. See [agent authoring](../agent-authoring.md) for package locations, reserved IDs, collisions and the separate user policy store.

Bare `/agents` retains its live-run index; it does not open package management. Bare `/skills` manages skills, not agents. Command-word package IDs are unambiguous in the argument slot: `/agents enable manage` enables the package named `manage`.

## Inspect and cancel

Interactive commands:

```text
/agents
/agents <delegation-id>
/agents <delegation-id> cancel
/agents <delegation-id> cancel-child <assignment-id>
```

In TUIKit, accepted children appear as person/role tabs. Their queued, running, and final statuses update inside the live `delegate_agents` tool block in MAIN; completed statuses remain beneath its final timer. Duplicate final checkpoints do not add duplicate rows. The TUI no longer announces the delegation GUID or an inspection hint automatically; use bare `/agents` when an ID is needed. Bare `/agents` shows a bounded, active-first index of delegations observed in the current interactive session; assignment IDs appear as their lifecycle events arrive. This is a convenience index, not checkpoint history. `/agents <delegation-id>` remains the authoritative inspection path and reports the latest durable phase, generation, role, child status, effective provider/profile/reasoning, selection source and fallback, bounded usage, current lifecycle reason, and next legal host action. It does not render checkpoint history or the joined result's omission details. Cancellation is cooperative and hierarchical. Cancelling a parent stops admission, cancels queued/running children, observes every task, and records the cancellation boundary. Cancelling one child affects only that child and dependencies selected by its frozen failure/dependency policy.

While a conversation or delegation is active, TUIKit shows `ENTER to steer; ESC-ESC to cancel` after MAIN’s activity timer at the bottom of the output pane. The hint disappears when the turn ends or pauses and is not added to retained transcript history. Child tabs remain read-only; return to MAIN to steer. Pressing Enter creates one idempotent request and immediately writes `Steering request received; waiting for the current model/tool boundary.` Repeated Enter presses while it is pending do not create more events, prompts, or steering messages.

The current provider response or tool batch is allowed to finish. For `delegate_agents`, every still-running child then pauses before its next provider request (or becomes terminal), and the joined result cannot return to the parent. After all earlier output is flushed, the frontend’s steering composer opens as `steer >`; the run remains paused, so the prompt cannot scroll away. Submit text to add lower-authority user context to the parent and eligible children, submit empty/cancel to resume unchanged, or use bare `/agents` to recover the IDs before issuing an inspection or cancellation command while paused. Children that completed before submission are not reopened and appear in the joined delivered/undelivered steering accounting.

Press unmodified Escape twice within 850 ms to cooperatively cancel the active conversation. `Ctrl+C` remains supported. Neither shortcut can suspend a provider stream or tool halfway through; cancellation latency still depends on the operation observing its token.

Headless automation uses the same command dispatcher:

- `GetDelegationCommand`
- `CancelDelegationCommand`
- `CancelAgentAssignmentCommand`

## Deployed delegation prompts

The parent `delegate_agents` description and joined-result wording, task/evidence framing, progress, and steering guidance use the application-wide deployed [prompt catalog](prompts.md). Ordinary child personas come from verified agent packages, not the old flat role-prompt selection. Shipped persona source assets remain linked into `agents/<id>/persona.md` at publish time; host-owned internal assignments retain their existing prompt path. Use the [verified-package procedure](../agent-authoring.md) to add or change an ordinary role. Prompt wording and persona content cannot change a frozen assignment's authority. Ordinary final replies have no required schema or response-format correction loop. Tool argument validation, model routing, trust, paths, network, secrets, resource controls, cancellation, and join behavior remain code-owned.

## Configuration

The repository example documents these conservative defaults:

```json
{
  "agents": {
    "queueCapacity": 32,
    "maxActiveGlobal": 4,
    "maxActivePerParent": 3,
    "shutdownTimeoutSeconds": 30
  }
}
```

Concurrency limits do not depend on role. `maxActiveGlobal` limits active children across all parents; `maxActivePerParent` limits active children within one parent. Both limits apply to all roles, including `implementer`.

These values limit resources; they do not grant delegation, mutation, process, network, secret, model, or trust authority. Child reservations must fit within the parent resource limits. Selected-model context and output capacity, tool-policy checks, transport and result-envelope bounds, and cancellation still apply. Child failures cannot authorize source writes or borrow authority from siblings.

Trusted machine/user configuration controls ordinary conversation delegation under `agents:delegation`. Existing defaults allow five children and 1,024 summary characters, with no child deadline. A positive configured child wall time opts into a deadline. Task and context text have no separate character caps; the complete assembled child request must fit the selected model's actual context window. Positive operational values enforce their remaining caps; zero disables a configurable cap. When a count or text cap is disabled, the advertised `delegate_agents` schema omits the matching `maxItems` or `maxLength` keyword instead of publishing a stale compiled limit. An unrestricted final body does not disable active scheduler, request, tool, transport, or provider controls. Mutation, process, build, and test tools can be inherited when the parent's advertised tools and permissions allow them; explicit `readOnly` excludes execution and writes. Every eligible parent evidence item and every resolved `AGENTS.md` and configured prompt append source is included in the child request. Repository configuration cannot replace these trusted settings, and none are model-authored fields.

`childBudget:wallTime: "00:00:00"` or `enforceOperationalLimits: false` disables child deadlines. There is no additional delegation-tool timer that can override that choice. Caller cancellation and provider settings remain effective. Failed/cancelled and legacy fallback summaries, structured joined results, and parent-model joined text honor their configured delegation limits, including zero and the operational-limit off switch, so a disabled cap is not silently replaced with an older production value.

Coverage feedback is advisory and does not reintroduce a cumulative exploration budget. It hashes exact sanitized child tool payloads only to recognize distinct results and retains all existing messages. It does not trim host evidence, repository instructions, prompt appends, tool output, or caller-supplied context, and it cannot narrow or expand inherited authority.

Use trusted `agents:roleModels` to select existing provider/profile/reasoning preferences by role. Application assignment pins take precedence, followed by role mappings, inherited preferences, and compatible defaults. An unavailable or incompatible assigned model stops before model I/O; automatic model failover is disabled. Assignments, checkpoints, and outcomes retain configured and effective selections, their source, and fallback reasons. Repository configuration cannot route these models, even by replacing a provider endpoint under the same ID. Changes require restart and have no TUI editor. See [models for delegated roles](model-providers.md#models-for-delegated-roles) for executable user JSON, startup validation, and migration from rejected `agents:roleProfiles` settings.

Role keys and field names are case-sensitive; provider IDs and reasoning names are case-insensitive. Invalid role configuration stops startup instead of falling back. Only `RoleConfiguration` selections use the trusted catalog. Application pins, inherited preferences, and defaults use ordinary model routing and its normal repository and secret rules. Tool access mode does not change the model's routing authority.

## Parent-run mutation preparation

Parent and eligible inherited-child source edits use the shared `SourceEditApplication`, retaining exact-diff authorization, transactions, durable effects and advisory compiler feedback. Child `edit_source` additionally requires its named package declaration, the exact caller registration, and assignment mutation-scope checks, including expanded rename/move effects and recovery. Builds and tests require explicit invocation; completing a response does not launch validation.

This path does not automatically partition, apply, or merge parallel worktree changes. The existing isolated-worker APIs and their integration checks remain separate. A role name, a proposed file change, or a clean review cannot authorize a repository write.

## Diagnose a delegation-tool run

- No `delegate_agents` tool: confirm the repository is at least `TrustedRead`, a solution/workspace is selected, the tool remains enabled by effective tool policy, and a configured profile meets the actual request's capability and capacity requirements. Sensitive assignments additionally require a profile that permits sensitive data.
- Request rejected before a delegation ID: inspect the exact input shape and configured child/text bounds.
- `Partial` or `Failed`: inspect the original joined tool result for omissions and `/agents <delegation-id>` for the latest child status, reason, and usage exhaustion. Retry only with a narrower, non-duplicative assignment.
- Child tool unavailable: compare `readOnly` versus `inherit`, then check the parent's actual advertised tools and current approval, trust, path, executable/network, phase, and sensitivity policy. A role or its context cannot widen policy. Remote fetch requires an enabled ordinary tool such as `run_process` under those same permissions; there is no hidden acquisition path.
- Cancelled run: use the durable delegation ID to confirm queued and running children reached terminal cancellation; late results from the cancelled generation are not authoritative.

## Partition and integration failures

For callers of the existing worker APIs, parallel mutation falls back to serial execution when ownership is unproven or intersects another assignment by file, containing directory, symbol, project, generated output, or shared configuration surface. Worker integration fails closed for:

- incomplete or mismatched worker packages;
- obsolete attempt/generation results;
- stale parent baseline identity;
- touched paths outside assignment ownership;
- worker-to-worker path overlap;
- missing or invalid diff/validation evidence;
- unresolved required review findings;
- changed repository, solution, trust, or policy facts.

Resolve by revising or serializing assignments, excluding a worker, or restarting from a fresh baseline. Never resolve by manually merging a worker worktree into the primary repository behind Threadsmith's transactional boundary.

## Persistence and recovery

Ordinary child conversations can summarize inherited evidence and older completed tool exchanges after delivery, while retaining their task, instructions, recent work, and steering. Inherited results are delivered in full before they become eligible, and their original evidence IDs remain retrievable. The global trusted `context:activeTurnCompaction:profileId` and optional `reasoningLevel` select the same compaction model for the main loop and all child roles. With no global profile, each child uses its task model and reasoning. Role model assignments do not override an explicit global compaction model. Configure child history tuning under trusted `agents:delegation:compaction` independently from operational limits; see [Subagent history and evidence](../user-guide.md#subagent-history-and-evidence) for defaults, off switches, and exact-result lookup. Working notes and the evidence-ID index are in-memory request state, not a resumable checkpoint or a substitute for stored evidence. Raw model diagnostics show summary requests as `active-turn-compaction-policy` messages and child replacements through `HistoryRewriteGeneration`. Include those auxiliary requests when comparing input, cached input, output, and elapsed time; input already includes cache reads, so do not add cache reads again.

Failed attempts may still consume tokens. Count any usage chunks emitted before failure, without counting the same usage again from a response summary. If a stream ends before usage arrives, mark that attempt unknown and the totals as lower bounds. Compare answer quality and cache reuse as well as request size: summary overhead and cache misses can outweigh the saved input.

SQLite migration 4 stores delegation run-tree checkpoints and worktree-lease recovery records. Durable boundaries include acceptance, queue/start, role-specific terminal joins (`ResearchJoined`, `WorkersFrozen`, or `ReviewsJoined`), integration decision, parent staging, aggregate validation, failure, and cancellation. Checkpoints carry monotonically increasing revisions; persistence ignores a stale lower revision, including an abandoned progress write that completes after terminal state, and rejected writes emit no lifecycle event.

`Checkpoint.Assignments` preserves each role, contract marker, runner version, and configured/effective provider/profile/reasoning with selection source and fallback. The ordinary `agent-response/1` marker imposes no body shape. Outcomes retain model provenance and `Response`; an empty response is distinct from `null` in legacy structured checkpoints, which remain supported. These records support persisted inspection. The delegation coordinator has no automatic resume API for interrupted model loops. New delegated work requires a new attempt/generation and validation of the current baseline, worktrees where applicable, model/tool/trust policy, budgets, and artifacts. It does not reopen an interrupted task or provider stream, and earlier-generation results cannot become authoritative. Historical execution records remain inspectable; unresolved legacy writes are reconciled or fenced without resuming plan steps.

On shutdown, Threadsmith stops admission, links cancellation through active children, performs a bounded join, and records unresolved managed worktrees for recovery. Cleanup removes only worktrees owned by the current coordinator through the tracked Git adapter.

Inherited parent evidence is eligible for the shared active-turn compactor before the first child request. Children use the existing pressure thresholds, summary validation, evidence archive/index, and cancellation path. Later exchanges retain the recent-context policy. If compaction cannot fit the assigned model, the child stops with a capacity error instead of changing models.
