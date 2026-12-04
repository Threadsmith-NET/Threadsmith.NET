# Acceptance Scenarios (integration / E2E test specifications)

These stable scenarios are end-to-end product-behavior specifications. Active implementation documents cite applicable scenario IDs in the forward direction; this catalog does not maintain reverse work-item mappings, milestone attribution, implementation status, coverage status, or test counts.

---

## Scenario SC-GOAL-01 — Continue after a premature answer

1. Set a goal and have the worker reply that it finished all requested work. With the standalone closing sentence `All requested work is complete.`, expect the answer once, a cleared goal, and no further model call. A free-form completion report also clears the goal. The tool-free continuation check sees only the worker's reply, within the receiving profile's budget.
2. Have the worker say it still has a requested step it can perform now. Expect one continuation notice and another work round in the same run. Repeat with the standalone sentence `Requested work remains.` and confirm it continues directly. A question requiring user input (`WAIT`) or uncertain completion pauses the loop without clearing the goal; only confirmed completion clears it. An optional follow-up suggestion does not require continuation once the requested work is confirmed complete.
3. Deliver a new actionable edit diagnostic while the worker writes its closing answer. Confirm the worker receives it before the goal can close. If the model-round limit prevents delivery, the goal pauses and the resumed worker receives the diagnostic. Repeat with a clean report and with an analyzer that finishes by repeating a finding the worker already saw. In both cases the closing answer ends the goal.
4. Hold a free-form status check open. Complete the same goal in another run, or replace it while the old check is settling. The old run must observe the retired revision and discard its obsolete result or failure. Confirm the replacement goal can proceed.
5. Compact a tool-heavy run and confirm the worker still receives the current user goal and its matching host instructions. Cancel or replace the goal and repeat. The old objective must not return. A cutoff, user stop, or exhausted continuation limit leaves the goal available to resume.
6. Interrupt a pending goal, terminate the application, and start a fresh process against the same durable storage. Resume with `/resume <session-id>` and repeat with startup `--tui --resume <session-id>`. After restoration and normal readiness checks, expect one automatic ordinary submission before further composer input, with the saved goal and history available to the worker. Do not blindly replay an old tool call. Repeat with a goal paused for required input or uncertain completion; it remains open, and any still-required input must use the normal interaction path rather than be assumed.
7. Reject or block automatic admission, fail the resumed run, or cancel that run. The unfinished goal remains saved, the interaction returns to the composer, and no interaction-level retry loop starts. Resume continuation retains ordinary trust, approval, recovery, model, budget, and cancellation safeguards.
8. Confirm completion, restart, and resume; no active goal or automatic goal submission returns. Repeat after explicit `/goal cancel`. Replace a goal before interruption; only the replacement survives. A failed terminal save must not report durable completion or clear the accepted goal, and stale assessments/checkpoints must not clear a newer goal or resurrect a cleared one.
9. Clone a session with a pending goal; the clone has no inherited goal and starts no goal continuation. Resume a read-only/legacy session and a session with no goal; neither automatically submits work.

## Scenario SC-SCRIPT-FILE-01 — Script file input

1. Run inline expression and statement source. Repeat each by returned absolute `ScriptPath` and bare filename, resending the required kind. Each call returns a distinct execution copy without shared variables.
2. Run `./root.csx`, a nested repository-relative file, and an in-repository absolute file. Bare names select only the active scratchpad; a missing bare name never falls back to the repository.
3. Verify the repository source is unchanged. Source detail, saved copy, and execution agree with the captured text. Editing the original does not alter earlier evidence or saved-copy reruns.
4. Reject exclusive-choice violations, missing files, wrong extensions, directories, invalid UTF-8, excess size, and denied reads before worker execution.
5. Reject external source even with external read grants, traversal escapes, prohibited paths, links, and out-of-scope child reads. Parent/child and headless/interactive calls use the same policy and preparation with unchanged worker restrictions.

## Scenario SC-SCRIPT-SOURCE-01 — Submitted script source

1. Complete two permitted `csharp_script` calls with distinct source, including a child invocation and compilation/runtime failure results. Each live result has an initially collapsed **C# script** control and an independent **View full script…** action within its `TOOLS: csharp_script` output block. Output and errors stay outside the preview.
2. Expand source with empty, blank, CRLF/LF/CR, 20/21-line, long-line, and surrogate-boundary fixtures. The preview contains at most 20 logical lines and 8,192 source characters. Removed text has a visible truncation notice. Highlighting never alters the source text.
3. Activate full source by pointer and keyboard while collapsed. Verify the standard modal shows all retained source, including more than normal scrollback. Resize, scroll, select, close, and confirm unchanged underlying draft/focus.
4. Copy selections and the full script with tabs, trailing spaces, terminal controls, markup-like text, Unicode, and mixed line endings. Copy equals the original range or complete input. Clipboard byte-policy/platform failure is explicit; no truncated copy is reported as full. Rendering cannot inject terminal commands or source-defined actions.
5. Confirm source actions remain bound to their own invocation, source caches are bounded by retained output, unavailable source is explicit, and old restored results render without active source controls. For inline and file-based invocations, opening never rereads the source or execution copy, or executes code. Model results, serialized events, routine logs, headless behavior, and dependency direction stay unchanged.

## Scenario SC106-01 — Default-deny shell admission

1. Use a disposable trusted repository and inert recording executables. Keep the ordinary outer executable ceiling and native-tool restrictions active.
2. Request an unmatched static action, direct HTTP-client action and platform component-installation action. Verify no prompt, launcher call or alternative-command advice.
3. Request normal Git and .NET operations with ordinary arguments, including Git remotes, implicit restore, package, tool and workload management. Verify command policy adds no prompt or mandatory no-restore flag. Other host gates still apply.

**Verifies:** Explicit permission, no unmatched fallback, and the normal-workflow baseline without executing real network/install side effects.

## Scenario SC106-02 — Rule resolution and approval choices

1. Exercise each of the five outcomes with explicit command rules. Verify precisely the permitted choices, with one prompt after intersection with mandatory generic review.
2. Change rule ordering, add an unresolved overlap, and test explicit overrides, cycles and unknown targets. Only deterministic validated overrides can resolve conflicts.
3. Add machine-enforced denial and closed-set constraints. User replacement, disabling and remembered approval must not relax them.
4. On an authorized command, omit or empty `denyArgumentsMatching` and verify no additional argument restriction. Add expressions and verify any match denies without approval, including on an outcome-overridden rule. Check literal argument values joined with single spaces excluding the command name, regex search, explicit anchors, default case sensitivity, inline `(?i)`, preserved whitespace within values and invalid-pattern rejection.

5. Assign the same outcomes and argument-deny expressions to non-file shell commands, such as PowerShell `Write-Output`, CMD `echo` and POSIX `pwd`. Keep the outer shell ceiling active; command rules alone admit names inside it. Verify quoted argument normalization, PowerShell named parameters, quoted parameter-looking values, and case-insensitive PowerShell names on every OS. Unmatched aliases remain denied; resolved-file path matchers do not match a shell-command action.

**Verifies:** Shared command policies for external and shell commands, optional argument deny expressions, deterministic precedence and scope restrictions.

## Scenario SC106-03 — Atomic compound admission

1. Prepare a safe sequence and pipeline with inert executable markers. Include positive controls for supported literal quoting and argument preservation.
2. Add one denied, unresolved, unsupported or runtime-calculated command stage at each position. Verify no stage reaches the launcher.
3. Repeat through the existing manual, model-driven, eligible child and headless entry points. Retain ordinary trust, tool, hooks, activity, budget and cancellation gates; unattached/headless approval has no assumed consent.
4. Use scalar PowerShell variable/environment setup, POSIX assignment statements/prefixes, and CMD variable references with permitted named commands. Verify shell expansion reaches native argv while executable binding, approval, argument-text restrictions, and whole-sequence denial still apply. Setup never runs before all named actions are admitted; command substitutions, script blocks, calculated executable/script names, and inline interpreter code remain unsupported. Variable state belongs only to that child shell; policy matches submitted references rather than expanded values.

**Verifies:** One governed execution path and all-stage admission before effects.

## Scenario SC106-04 — Native executable binding

1. On each available native OS/shell pair, place different inert same-name executables in the approved PATH and repository cwd. Include Windows cmd with `git status` and a repository-local `git.exe`.
2. Run a no-shadow positive control, then the shadow case. Verify the authorized absolute target, command kind, literal arguments and directory at launch.
3. Exercise startup lookup and controlled PATH/PATHEXT changes between preparation and admission. Deny unbindable or stale forms before launch. Record real shell/OS versions and unavailable pairs separately; parser/fake-process results are not real-platform evidence.

**Verifies:** Static analysis binds the actual native launch, without claiming file-replacement or descendant-process isolation.

## Scenario SC106-05 — Exact grant lifecycle and revocation

1. Approve Once and attempt replay. Approve Session, then reset while an invocation waits for admission. Stale responses and queued grants must not launch. Resume/clone/session changes must not restore live grants.
2. Approve Always through real coordinated publication and refresh. Verify one current launch and exact future eligibility; stronger outcomes still win.
3. Use explicit barriers to reset before the response, during save, after commit and before continuation, and to inject an unrelated authority invalidation. Only that save's own correlated refresh may preserve the pending launch. A response revoked before reservation must not start a save.
4. If accepted persistence commits after live revocation, verify the invocation is denied, unrelated settings remain, and the exact saved approval remains visible for explicit persistent revocation. Reset-session is not disk rollback. Revoke the saved approval, refresh and restart; the removed grant must not return.

**Verifies:** Atomic response reservation, operation correlation, one-use admission and distinct live/persistent revocation.

## Scenario SC106-06 — Shared policy publication and invalid authority

1. Update a first-time user policy through the shared typed service. Preserve unrelated settings and original-byte revision checks, including UTF-8 BOM input.
2. Test conflict, cancellation, linked destination, write failure and successful disk replacement followed by failed activation. Never report execution authority from disk success alone.
3. During Grant/reload, replace current policy with malformed data, explicit null or non-object parents. Apply startup-equivalent validation and leave authority unavailable after invalid-current-source detection. Reject repository/session policy and the unsupported outer machine enforcement envelope.

**Verifies:** One validation/update/publication owner and fail-closed source semantics.

## Scenario SC106-07 — Policy visibility boundary

1. Put non-secret canary rule IDs and grant identities in disposable trusted configuration. Inspect effective rules and revoke grants through user-only management.
2. Exercise success, denial, approval, cancellation and save failure. Inspect model requests, tool results, events, logs, restored context and retrieved agent evidence. No rule catalogs, grants, fingerprints, detailed decisions or workaround advice may enter those model-facing routes.
3. Verify the model cannot choose approval duration, policy sources, overrides or publication correlation. User-visible approval/management information must not become a model tool result.

**Verifies:** Host-owned authority and separate user/model projections.

## Scenario COMMAND-POLICY-AUTHOR — Guided command policy authoring

1. Invoke the maintained command-policy-authoring skill manually, through a model, and headlessly. Verify that its declared schemas govern inputs and results. Required tools are available only within that execution even when normally disabled. Denied tools and child restrictions remain denied; disabled optional tools remain absent.
2. Supply a request and complete examples. Use the ordinary `ask_user` path for unclear approval intent or missing context. Omit the working directory and verify that examples use the active repository root without adding a policy directory restriction.
3. Include native commands, literal cmdlets or builtins, aliases, and supported scripts and compounds. Verify every prepared action. No example may execute. Unsupported syntax and unresolved targets cannot satisfy an expected denial.
4. Exercise all five outcomes, explicit denials, conflicts, overrides, and argument restrictions against supplied candidate data only. Review broader matcher scope and unassessed installed-layer integration.
5. Correct a failed first draft, clarify a user decision, and validate again within one skill execution. Keep agreed requirements and retained examples. An unsupported requirement, declined necessary answer, cancellation, stop request, or exhausted budget must not produce a false success claim.
6. Review the exact checked JSON, candidate and example identities, outcomes, warnings, and manual merge instructions. Changed candidates or examples need new checks. No configuration writes, activation, or persistent grants occur.
7. Place harmless canaries in active policy sources. Verify that they do not enter validator results or skill context. Supplied drafts and examples can enter normal model context and governed persistence. Verify normal tool activity, completion, cancellation, and resume, unchanged outer settings, and existing command-management behavior.

**Verifies:** Collaborative native skill authoring, execution-scoped dependencies without additional authority, isolated policy checks, honest limits, and manual application.

## Scenario TOOL-STATS — Repository tool completion statistics

1. Complete successful, rejected and failed central-pipeline tool requests. Open `/toolstats` and inspect its nine columns: Tool ID, Total, Success, Failure, Last invocation (UTC), Total duration, Average duration, Last-run duration, and Measured invocations. Average duration uses measured invocation count and rounds to the nearest whole millisecond with midpoint values rounded up; unavailable and measured-zero durations remain distinct.
2. Inspect an unexecuted batch and leave a clarification suspended. Neither adds a row until a terminal request exists; final clarification completion counts once without human-wait duration.
3. Disconnect or remove a tool, restart normally, and inspect its retained row without requiring a current catalog entry.
4. Reset from the modal and `/toolstats reset`. Both acknowledge committed deletion and refresh through the same host command. Later completions can appear; cancellation of the wait is not rollback.
5. Change repositories with a late old invocation. Its completion belongs to its original database. A configured initial database remains authoritative on return.
6. Inspect at narrow supported sizes. Navigate rows with Up/Down, Page Up/Down and Home/End, and reach all offscreen columns with Left/Right. With mouse capture enabled, verify vertical-wheel row navigation and horizontal-wheel column scrolling over the table. There is no separate details pane or Tab list/details switch. Escape during storage work releases modal/input ownership and restores the composer draft.

**Verifies:** Non-waiting producer admission, ordered persistent aggregation and reset, exact-once terminal selection, unknown-versus-zero measurements, repository isolation, no payload/history retention, and explicit unavailable/incomplete accounting on storage failure. Abrupt exit may lose in-memory queued entries.

## Scenario A — Read-Only Investigation

1. User opens a multi-project .NET solution.
2. User asks where an interface is implemented.
3. Harness loads the solution and resolves the symbol.
4. Roslyn finds implementations and references.
5. TUI displays files, projects, symbols, and provenance.
6. No model or shell command is required for the factual lookup.

**Verifies:** repository lifecycle, semantic discovery + symbol identity + references/implementations, semantic projection rendering in TUI, provenance carriage (§5.5), `SemanticConfidence` is at least `PartialCompilation` and surfaced (§13.x).

---

## Scenario B — Direct Source Change

1. Ask for a repository change that requires reading two supporting files outside the write set.
2. Confirm one ordinary conversation inspects the evidence and invokes `edit_source` with related ordered operations.
   With legacy `editableRoots: ["src/"]` in disposable trusted configuration, include targets beneath `container/source/`, `tests/`, `docs/` and `.inbox/`. Mutation roots remain repository-contained, with child assignment narrowing; protected configuration, policy and secret stores remain blocked.
3. With no trusted mutation restriction, confirm saved `AlwaysTrustRepo` or locally selected `TrustSession` applies eligible edits without an approval prompt. With `ReviewAll` or an explicit trusted review restriction, inspect the exact diff and approve the intended operations in the Apply/Discard selection modal. Escape declines without writing.
4. Confirm committed bytes, applied receipt and versioned advisory diagnostics reach the conversation. Pending compiler and enabled analyzer checks finish before the next model request, allowing findings to inform build/test decisions. Verify native validation and `run_process` calls follow that review; a mixed batch requesting code execution after an edit is rejected before any sibling executes. Repairs repeat the wait for the new source state.
5. Complete related repairs and confirm the final cumulative diff reflects actual disk effects. Verify edit-only completion launches no build/test work; explicitly invoke checks and report their actual results when validation is requested.

**Verifies:** supporting reads are independent of write authority; one shared tool/writer path; exact authorization; model-selected order; honest completion without required executable planning.

## Scenario C — Compiler Feedback and Repair

1. Apply an authorized signature or source change that temporarily introduces an unresolved symbol or syntax error.
2. Confirm the write is reported as applied and compiler findings identify generation, coverage and pending/omitted analysis.
3. Repair the relevant source through another ordinary edit call and confirm errors resolve on the matching generation.
4. Explicitly invoke build/test validation and confirm failed or omitted checks cannot establish successful acceptance; ordinary response completion does not start these checks.
5. Produce more retained findings than fit one feedback message. Confirm the next model request receives bounded details with full measured totals and explicit delivery omissions. Query omitted findings through `diagnostic_query` using the supplied effect, revision and owning run, optional project/file/code filters and returned offsets. Confirm another session/workspace or superseded revision cannot supply a mixed page, and truncation never changes failed or incomplete validation into success.

**Verifies:** advisory findings remain actionable across edits without rejecting valid writes or turning introduced errors into an ignored baseline.

## Scenario C2 — Conversation-Native Corrective Turns

1. Submit malformed tool arguments and confirm bounded, sanitized, correlated corrective feedback reaches the same conversation.
2. Confirm a batch rejected before admission executes no sibling operation and cannot repeat an effect on retry.
3. Apply valid source instructions producing compiler errors and confirm these findings consume no malformed-call correction budget.
4. Verify trust/path policy denial remains authoritative and exhausted correction limits are reported honestly.

5. Request the same `run_process` call in successive responses. Confirm the default permits three accepted calls and the fourth reports count `3` through the shared bounded correction path.
6. Configure a registered tool to allow two exact calls, then to zero. Confirm total accepted counts of two and one respectively. Confirm invalid values fail before execution and repository configuration cannot increase the allowance.
7. Submit identical sibling requests, then a corrected response. Confirm no sibling executes or consumes quota and the corrected batch retains its unused allowance. Confirm failures after admission consume allowance and summaries do not reset counts.
8. Repeat in parent, child, and model-based skill executions. Confirm independent execution histories and ordinary policy, approval, cancellation, and activity for each admitted repeat.

**Verifies:** ordinary provider/tool correction preserves replay and authority while compiler feedback stays advisory.

## Scenario C3 — Streaming Output Redaction

1. Emit synthetic credentials split across provider chunks in answer text and public reasoning, including multiline values and interleaved channels.
2. Confirm no unredacted credential reaches display or persisted output events. Reasoning remains transient.
3. Complete, cancel, and fail the provider response; accepted safe output drains before the terminal event without exposing buffered raw suffixes.
4. Emit an ordinary line longer than 16 KiB. Confirm main output remains intact, with safe complete lines available during streaming and incomplete or potentially sensitive suffixes delayed until response termination.

**Verifies:** shared parent/child sanitization semantics, safe publication boundaries, and intact main answers under existing output accounting.

## Scenario D — Drop-In Extension

1. User copies an extension package into the configured directory.
2. Watcher signals a change.
3. Host waits for package stability and shadow-copies it.
4. Host creates a collectible load context.
5. Reflection finds a concrete `IThreadsmithExtension`.
6. Compatibility and permissions are reviewed.
7. Extension activates and registers a tool.
8. Tool appears in the Extension Manager and tool registry.
9. Model or user invokes the tool through the standard policy pipeline.
10. On explicit manual load, repository settings keyed by the stable descriptor ID supply only that extension's immutable string/null view and the correct repository identity. Secret references remain references during activation. Discovery shows manifest trust requirements. Load rejects insufficient repository trust. An admitted tool with secret permission resolves only its declared references during execution.
11. File edits do not change an active generation. Explicit reload or replacement captures a new snapshot; old calls keep their old view. Invalid or cancelled activation leaves the active registration unchanged.
12. Missing settings supply an empty view. Malformed or oversized settings fail explicit loading with a safe diagnostic and no configuration dump. Repository selection never authorizes automatic loading.

**Verifies:** abstractions package, discovery + collectible ALC + shadow-copy + `AssemblyDependencyResolver`, capability registry + invocation leases, extension→tool-runtime integration via the standard policy pipeline, file watching (§17.21), Extension Manager projection.

---

## Scenario E — Extension Unload

1. User disables an active extension.
2. Host stops new invocation leases.
3. Current calls complete or cancel.
4. Extension deactivates.
5. Host removes registrations and disposes extension-local services.
6. Host calls `Unload()`.
7. Weak-reference verification succeeds.
8. TUI reports `Unloaded`.

**Verifies:** lifecycle state machine + draining, cooperative unload procedure + `WeakReference` verification, `ExtensionDraining`/`ExtensionUnloaded` events (§9.4), lease semantics (§17.15).

---

## Scenario F — Blocked Extension Unload

1. A test extension subscribes to a static host event without releasing it.
2. User requests unload.
3. Host drains and initiates unload.
4. Weak-reference verification fails.
5. TUI reports `UnloadBlocked`.
6. Diagnostic information identifies likely retained registrations.
7. Host remains functional and recommends restart only when necessary.

**Verifies:** unload-blocker catalog detection (§17.18), `ExtensionUnloadFailed` event (§9.4), honest "restart may be necessary" UX (§17.19), host stays functional after an extension unload failure, mandatory leak-test fixture (§26.5).

---

## Scenario G — Hot Extension Replacement

1. A new package generation appears.
2. Host validates and activates it in a new load context.
3. Health check succeeds.
4. Capability resolution atomically switches to the new generation.
5. Old generation drains and unloads.
6. In-flight calls complete on the old generation.
7. New calls use the new generation.

**Verifies:** per-generation `AssemblyLoadContext` (§17.10/§17.20), `ExtensionGenerationId` (§9.1), atomic capability switch only after health check (§17.20 step 10), draining + unload of old generation, in-flight call completion on old generation (§17.15 leases).

---

## Scenario H — Responsive Terminal UI

1. Model streams output.
2. A build emits thousands of lines.
3. TUI remains responsive.
4. Output is coalesced and persisted to artifacts.
5. User opens diagnostics while the build continues.
6. User cancels.
7. Process tree and model operation terminate.
8. Session remains inspectable.

**Verifies:** TUI threading + background event dispatcher, bounded channels + backpressure + coalescing (§24.2–24.3, §18.9), process-tree cancellation, end-to-end cancellation including build, artifact persistence (§19.3), session remains inspectable after cancel.

---

## Scenario I — Cross-Turn Conversation Continuity and Compaction

1. In Conversation-aware mode, complete several turns establishing a requirement, correction, decision, and unresolved question without calling a memory operation. Confirm sanitized visible user/assistant messages are archived and zero memory entries are created.
2. Ask a follow-up within the bounded recent window. Confirm complete turns remain chronological and the exact current user request is preserved. No automatic requirement/finding/completion snapshot is inserted.
3. During a long tool-driven user request, cross active-turn context pressure. Confirm the model-generated summary covers only eligible already-delivered tool groups, preserves current instructions and recent exact evidence, and creates no durable memory. If sanitization redacts candidate text, use the sanitized replacement when remaining validation and savings checks pass; redaction alone must not discard the compaction. The replacement hash must describe the sanitized content.
4. Cancel or fail a summary attempt. Confirm existing continuation remains active, request-capacity checks still apply, and no partial summary is adopted.
5. Explicitly save a concise relevant repository note, then switch to Governed-memory-only. Confirm relevant explicit memory can appear with no raw prior messages. Switch to Stateless and confirm all prior memory/history is omitted.
6. Inspect final selection, token/sensitivity exclusions, branch/query/cache diagnostics, and actual-submission receipts separately. Previewing context cannot increment inclusion statistics.
7. Restart, resume, and clone sessions containing both visible transcripts and historical automatic snapshots. Confirm archive order/mode/valid governed state restore while retired automatic items never reenter the prompt. Explicit repository notes remain repository-local and independent of the old transcript.

8. Complete a native check, then recover its bounded observation by the evidence ID in a later admitted receipt. Change source and restart/resume the same session; confirm original historical bytes and unknown current applicability, with no check rerun. Remove the receipt or use a clone/other repository/history-excluding mode; confirm no historical grant. Expire or remove the capture and confirm unavailable recovery.

**Verifies:** bounded archive continuity, model-generated active-turn compaction, explicit repository recall, three-mode assembly, token/sensitivity policy, truthful inspection/accounting, and restart/clone exclusion of retired automatic memory. Hidden reasoning, secrets, provider wire types, and raw tool payloads never become automatically promoted conversation facts.


---

## Scenario J — Interrupted Effects Recover Safely

1. Interrupt a direct edit before intent, after durable intent, and after disk publication.
2. Reopen the session and compare exact endpoint identities with the retained effect snapshot.
3. Confirm original/final states produce truthful non-applied/applied receipts without repeating a proven write.
4. Confirm mixed, unknown or externally changed states require recovery and preserve newer bytes.
5. Reopen supported historical plan history; confirm it is readable but cannot execute remaining steps or confer approval.

**Verifies:** durable intent, effect identity, fail-closed recovery, retention protection and readable history.

## Scenario K — Governed Reusable Skill Workflow

1. Verify and enable an exact skill package through existing external trust controls.
2. Run its bounded model procedure with ordinary advertised tools and inspect its typed findings.
3. Apply requested source changes through the shared direct-edit application and normal exact authorization.
4. Confirm retired planning/approved-execution nodes are rejected, package prose grants no authority, and cancellation/resume revalidates package identity and host policy.

**Verifies:** declarative skills reuse normal execution, policy, scheduling, checkpoints and validation.

## Scenario L — Bounded Parallel Research and Review

Children compact inherited evidence before their first request when context pressure requires it. Assigned models remain binding: missing, disabled, incompatible, or unavailable models stop the affected operation instead of switching profiles or providers.

1. Ask the model to delegate independent inspection/review questions in one `delegate_agents` call.
   Supply common target/evidence references and constraints once in `sharedContext`, with distinct tasks and optional individual context. Confirm each child receives the shared text and only its own additions. Existing calls with individual context alone continue working; a child with neither shared nor individual context is rejected before scheduling.
2. Confirm validated children are visible, bounded and confined to the actual inherited advertised tools; ordinary children cannot call `edit_source`. Inspection retains the parent’s approved repository locations and external read-folder grants even beyond assignment targets. Prohibited and ungranted paths remain denied, and mutation ownership stays assignment-scoped.
3. Confirm cancellation, progress, joins, provider/model provenance and partial results remain observable.
4. Apply resulting advice through the parent's ordinary source-edit path with exact authorization and configured validation.
5. Confirm cumulative run quotas and child deadlines are inactive unless configured. Set a positive limit and confirm its enforcement remains observable.

**Verifies:** explicit model-requested delegation, preserved child restrictions and one parent source writer.

## Scenario M — Governed Lifecycle Hooks and Managed Policy

1. A trusted user-level advisory HTTP handler and a repository executable handler declare `BeforeToolInvocation`; the repository handler remains disabled.
2. The user inspects the repository declaration and explicitly approves its exact repository identity, configuration digest, executable target, hook points, limits, secret-reference names, and advisory authority outside repository control.
3. A model proposes a read-only tool invocation. The host emits versioned envelopes in deterministic order, enforces bounded payload/data scope, and records advice from both handlers without allowing either to approve, rewrite, or block the tool.
4. Repository configuration changes the executable path or requests fail-closed behavior. The prior approval becomes stale, the handler does not execute, and repository content gains no blocking authority.
5. Trusted organization policy grants one immutable HTTP handler managed blocking authority for specified denial codes at `BeforeModelRequest`, `BeforeToolInvocation`, `MutationStaged`, and `BeforeValidation`, with explicit fail behavior and secret/data scopes.
6. The handler denies one pending mutation by an allowed code. The host records the raw result, effective managed-policy decision, authority source, and legal blocked transition; it does not apply the mutation or treat the hook as an approval.
7. Repeat at an after/terminal point. The denial is advisory and cannot retroactively undo the completed host action.
8. Exercise typed executable, HTTP, already-connected MCP, and leased extension handlers with acknowledgement, advice, timeout, malformed/oversized output, cancellation, unavailable target, and secret-bearing configuration.
9. Trigger an MCP handler through the internal tool path and verify recursion suppression prevents tool-hook re-entry while retaining correlated audit evidence.
10. Interrupt immediately before and after a handler result and owning-operation checkpoint, restore the session, and verify no handler or host effect is blindly replayed or duplicated.
11. Revoke repository approval and managed policy, then compare equivalent interactive and headless list/inspect/test/audit results.

**Verifies:** immutable events and operation correlation, repository trust/identity, model/tool/context/policy boundaries, transactional mutation and validation boundaries, extension capabilities and leases, persistence/restoration/redaction, MCP adapters and connections, skills/workflows remaining distinct from hooks, and typed adapters, exact repository approval, advisory defaults, managed blocking authority, fail semantics, bounds, scopes, recursion prevention, auditing, and reconciliation.

---

## Scenario N — Typed Repository Investigation and Lifecycle Change

1. Use typed repository tools to identify exact source and lifecycle endpoints without a whole-repository preload.
2. Submit ordered create/delete/move/replacement instructions through `edit_source`.
3. Review lifecycle risk and exact diff; verify encoding, newline handling and case-only moves on applicable filesystems.
4. Exercise stale anchors, conflicting destinations, protected paths and partial selection; confirm unauthorized bytes remain unchanged.
5. Roll back the latest retained edit and confirm newer external changes cannot be overwritten.

**Verifies:** confined typed tools, ordered lifecycle state, transaction ownership, exact review and safe rollback.

## Scenario O — Download, Install, Upgrade, and Remove a Tagged Release

1. A maintainer creates an explicit release-candidate version from a clean tagged source commit. Pull-request validation has no signing credentials or repository-release upload authority.
2. Matching Windows, macOS, and Linux runners publish `Threadsmith.App` and `Threadsmith.Scripting.Worker` self-contained for every declared RID and assemble the canonical staged layout.
3. Each runner verifies required runtime, configuration, product and ripgrep license/provenance content; launches the staged application from a path containing spaces/non-ASCII characters; invokes the isolated scripting worker; and runs the exact RID-matched, checksum-pinned `tools/rg(.exe)` binary.
4. Windows produces a standalone setup executable, macOS produces architecture-specific installer packages, and Linux produces architecture-specific `.tar.gz` bundles with bounded install/uninstall scripts.
5. Clean ephemeral environments install the artifact, start a fresh shell, locate `threadsmith` through the documented launcher/PATH behavior, report the tagged version and architecture, and complete a headless smoke run without a separately installed .NET runtime.
6. The environments exercise scripting-worker launch, bundled literal repository search without relying on `PATH`, configuration-example availability, writable user-state separation, and extension probing from the installed layout.
7. Install the next compatible release over a previous fixture, verify stable product/package identity and preserved user configuration/data, then uninstall and confirm only installer-owned files and PATH entries are removed.
8. The aggregate release job verifies every artifact filename, embedded/reported version, source commit, size, manifest, SHA-256 checksum, and required signature/notarization state before attaching the complete immutable matrix to the tagged repository release.
9. Repeat with tag/version mismatch, missing or wrong-RID worker/ripgrep files, changed upstream ripgrep archive or license metadata, checksum/signature failure, unavailable credentials, duplicate assets, partial matrix failure, cancellation, unsafe install paths/symlinks, locked files, and an interrupted draft release; each case fails closed with documented recovery and no secret leakage.
10. Download each final attachment from the repository release page, verify its checksum, repeat the documented install/uninstall path, and confirm that no package-manager or external distribution channel is required.

**Verifies:** executable/runtime composition and CI foundation, operational security/redaction and diagnostics, isolated scripting-worker deployment, compiled provider/runtime composition, and canonical payloads, platform installers, signing hooks, provenance, immutable repository-release attachment, installed-layout smoke tests, upgrades, uninstall safety, and user-state preservation.


---

## Scenario P — OpenAI-Compatible Reasoning Compatibility

1. Load the repository-owned `plan46-pi-reasoning-v1` specification from `plan-46-parity-fixture-spec.md` and configure its 14 sanitized OpenAI-compatible profiles, covering legacy standard `reasoning_effort`, custom level mapping, fixed nested thinking enable/disable, always-on/uncontrollable reasoning, and unsupported reasoning.
2. Load the catalog and inspect each model's effective controllability, supported/default Threadsmith levels, compatibility mode/version, and response extraction mode without activating arbitrary types or reading Pi/user files.
3. Select every supported level, including explicit `None` behavior, and capture the exact outbound JSON. Confirm model, messages, tools, tool choice, stream settings, maximum output tokens, temperature, response schema, and credentials remain host-owned.
4. Stream deterministic content, reasoning, fragmented tool calls, and usage through each accepted response shape. Confirm reasoning becomes only bounded `ModelChunk.Reasoning`, content is not duplicated, and tool/structured-output behavior remains intact.
5. Switch among selectable, always-on, and unsupported models. Confirm session preferences reset/revalidate correctly and `/reasoning`, footer/status, context inspection, and headless output describe effective behavior honestly.
6. Persist and restore the session. Confirm only the host-selected level/effective metadata required for continuity survives; live reasoning display travels over a separate transient-only stream with no persistence, telemetry, hook, evidence, context, or diagnostic subscriber. Seed a pre-M16 `modelReasoningObserved` row, run the migration, and confirm its text is transactionally purged and restoration remains tolerant across an interrupted migration.
7. Repeat catalog loading with an unknown mode/version, incomplete mappings, unsupported selected levels in an explicit M16 mode, ambiguous `None`, protected-field collisions, duplicate/case-colliding keys, excessive depth/count/bytes, unsafe names/values, and repository discriminator changes. Every invalid configuration fails before provider activation or network I/O with bounded sanitized diagnostics.
8. Separately exercise malformed SSE fields, a response timeout, retry-eligible transport failure, retry exhaustion, and cancellation during streaming. Confirm each failure occurs at its actual runtime boundary, remains bounded and sanitized, follows the configured retry/cancellation policy, emits no partial durable reasoning, and never retries cancellation or a non-replayable partial response.
9. Load a pre-M16 catalog without compatibility settings and confirm its effective request behavior and stable provider/model/profile identity remain unchanged, including the legacy unsupported-level clamp to `reasoning_effort: "none"`; migration guidance is explicit and no user/repository configuration file is rewritten.

**Verifies:** provider-neutral model/reasoning/session contracts, configuration/secrets and persistence, status/context surfaces, polymorphic provider catalogs and compiled OpenAI-compatible isolation, and typed compatibility validation, protected request projection, response normalization, migration, redaction, and exact parity fixtures.


---

## Scenario Q — Claude-Style Skill Compatibility

1. Import the supported instruction-only Claude-style skill subset as inert data.
2. Verify exact external enablement, confined assets, tool mapping and incompatibility diagnostics.
3. Run the ordinary bounded procedure and confirm source edits retain normal tool policy and exact authorization.
4. Confirm unsupported execution hooks, scripts, autonomous delegation and retired planning actions cannot grant authority.

**Verifies:** portable package compatibility without alternate execution or permission paths.

## Scenario R — Repository Model and Reasoning Selection

1. Configure multiple enabled user-catalog providers/models with different context windows and reasoning capabilities plus valid user `defaultProviderId`/`defaultModelId`; ensure the repository has no `model` settings. Start Threadsmith and confirm the user default is the fallback.
2. Run `/models`. Confirm a keyboard selector equivalent to solution selection shows a current marker, unambiguous provider/model identity, context/output limits, and effective reasoning capability without exposing endpoints or secret references. Cancel once and confirm nothing changes.
3. Select a different provider/model whose supported levels include the current exact reasoning level. Confirm the next eligible request uses that provider binding, status changes, the reasoning level is preserved, and `.threadsmith/config.json` atomically stores nested provider id, profile id, and reasoning while preserving unrelated solution/tool settings.
4. Restart the repository and confirm the repository model/reasoning wins over changed user defaults. Open another repository with no selection and confirm it uses the user fallback instead.
5. Select a model that does not support the current exact reasoning level. Confirm the switch persists `none`, prints that no equivalent exists, and shows `Use /reasoning <level>` with only the selected model's valid levels; repeat with always-on and unsupported models and confirm truthful specialized guidance.
6. Run `/reasoning <supported-level>`, restart, and confirm the repository reasoning preference persists. Force the settings write to fail and confirm session application versus restart durability is reported honestly.
7. Switch from a large to a small context model after a context inspection exists. Confirm status immediately shows the new limit but never divides the old estimate by it; usage/percentage is unknown pending matching reassembly, the next request applies the new effective cap and pressure/compaction policy, and cumulative session usage is unchanged. Repeat small-to-large.
8. Attempt a switch while a request/governed stage is active. Confirm the in-flight operation retains its captured provider/model/reasoning generation through its safe boundary and the next eligible request uses the new selection, with no mixed-provider request or stage.
9. Add partial, malformed, provider/profile-mismatched, missing, disabled, and unsupported-reasoning repository settings. Confirm present-invalid repository intent reports actionable correction and never silently falls back to user defaults; `/models` or an explicit valid headless override repairs it.
10. Repeat current/selection/persistence through headless surfaces and with stale catalog generation, concurrent solution/reasoning/settings writes, selector cancellation, restart, and cross-repository isolation. Confirm one host authority, atomic preservation, bounded diagnostics, and no SDK/secret leakage.

**Verifies:** provider-neutral model identity/resolution, context assembly and model-generation-aware inspection, persistence and repository settings, status/context projection, catalog binding/default precedence/provider dispatch, effective reasoning capabilities, and `/models`, runtime switching, exact reasoning transition/persistence, concurrency, and shared interactive/headless behavior.


---

## Scenario S — Operation Duration Display and Transient Activity

1. Start Threadsmith with no `tui:showOperationDurations` setting and a deterministic slow streaming model. Submit an ordinary request. Confirm transient `THINKING` appears with increasing total-turn elapsed time, updates no more than four times per second, does not print repeated transcript lines, and disappears before the first non-whitespace final answer.
2. Configure one deterministic built-in tool. Have the model request it after a controlled delay, execute it under fake monotonic time, and continue to a final answer. Confirm `THINKING` yields to live `TOOLS` elapsed time, one completion marker reports the authoritative tool-execution duration, and `THINKING` resumes at the original total-turn elapsed value rather than restarting.
3. Repeat with an extension tool and confirm stable host-owned source classification, identical policy/cancellation behavior, and no extension type in public/durable/TUI contracts.
4. Repeat through stdio, SSE, and streamable-HTTP MCP profiles with deterministic transport delay and one retry. Confirm live `MCP` activity, one MCP-specific completion/failure row with the remote logical-invocation duration, no duplicate generic tool row, and no endpoint/header/token/argument/result disclosure.
5. Stream whitespace-only content, reasoning chunks, tool-call framing, usage, fragmented visible output, and `[DONE]`. Confirm only first non-whitespace final answer ends resumed `THINKING`; the completed transcript contains no host-generated `THINKING` marker; `/thinking on`, `/thinking off`, `/thinking`, and `Ctrl+T` control live streaming of future sanitized reasoning without making prior scrollback removable or durable.
6. Exercise model failure, malformed output, tool/MCP failure, timeout, cancellation at each boundary, event-stream completion, status-renderer failure, and shell shutdown. Confirm live timers stop, tasks are observed, final host/tool outcomes render in order, the composer remains usable, and no console-gate deadlock or cursor artifact remains.
7. Set `tui:showOperationDurations` false in user configuration, then override true in repository configuration; reverse both values and restart each time. Confirm standard precedence, one option controls request/tool/MCP timing together, disabled mode retains activity/outcome words without duration or periodic redraw, and unrelated configuration is preserved.
8. Restore legacy tool events without duration/source and inject negative, overflowed, or impossible duration metadata. Confirm legacy output omits duration, invalid data fails or degrades with bounded diagnostics, and Threadsmith never fabricates `0ms` or guesses MCP identity.
9. Repeat under `NO_COLOR`, redirected/plain-text test surfaces, Windows/Linux/macOS terminals, SSH, and one multiplexer while selecting/copying transcript text, using `Ctrl+C`, pasting 10 KB/100 KB, resizing, opening selectors, and streaming. Confirm semantic/plain-text parity and no input, selection, scrollback, or responsiveness regression.
10. Inspect SQLite, conversation archive/memory, context inspection, model requests, hooks, logs, telemetry, and diagnostic bundles. Confirm no timer ticks or hidden reasoning are persisted/replayed; final tool/MCP duration aligns with its owning telemetry boundary; headless structured output remains compatible; no secrets or SDK/terminal types leak.

**Verifies:** ordered event/projection and cancellation boundaries, centralized tool timing/policy, tolerant persistence/restoration, MCP adapter and real transports, semantic/native terminal rendering and status, scalar configuration precedence, and timing ownership, bounded live updates, source-specific markers, and transient activity lifecycle.


---

## Scenario T — OpenAI Codex Responses/OAuth Provider and Authenticated Model Discovery

1. Start without Threadsmith Codex credentials. Confirm no stale cached Codex model becomes selectable, unrelated configured providers/defaults remain unchanged, and the bounded `/auth openai-codex` or headless login guidance is available.
2. Authenticate against the protected Codex resource and return multiple account models, including a model ID absent from every repository fixture. Confirm every distinct returned model is represented once with deterministic stable profile IDs, bounded metadata, and no hard-coded model-list update.
3. Complete independent Threadsmith browser PKCE login and repeat through the headless device-code flow. Confirm callback binding precedes browser launch, state/issuer/redirect/official-host validation succeeds, tokens are owner-protected outside repositories, and no Pi credential/configuration file is read or changed.
4. Select each Codex capability class and issue a deterministic streamed turn using exact sanitized fixtures. Confirm native Responses—not Chat Completions—normalizes content, transient reasoning, usage, completion, and errors through provider-neutral contracts.
5. Invoke a Threadsmith tool, stream fragmented Codex tool-call arguments, return a correlated result, and continue the model turn. Confirm one governed tool path, exact continuation correlation, no hosted-tool bypass, and no response/wire DTO in durable or public state.
6. Exercise supported reasoning settings and model switches. Confirm exact effective reasoning capability, generation-fenced dispatch, immediate context/status refresh, transient-only hidden reasoning, and unchanged cumulative historical usage.
7. Return a discovered model whose provider maximum output equals its context window and project a smaller request reserve. Confirm positive governed input capacity, total bounded input/output, and honest inspection of full window/provider maximum/request reserve.
8. Exercise expiry, concurrent refresh, restart, denied consent, malformed callback/token/stream, retryable failure, unsafe replay, cancellation, logout, and re-login. Confirm single-flight refresh, bounded retry, deterministic in-flight generation behavior, actionable sanitized failures, and no token resurrection.
9. Attempt repository endpoint/authority/scope/header/type changes, unapproved redirects, inline tokens, corrupted cache/catalog data, and unsupported future stream events. Confirm trusted compiled policy cannot be expanded, required unknown protocol fails closed, optional events remain bounded, and repair does not corrupt unrelated configuration.
10. Inspect provider catalogs, repository files, SQLite, archive/memory, prompts, hooks, logs, telemetry, diagnostics, errors, and process behavior. Confirm no access/refresh token, code, challenge/state URL, account identity, hidden reasoning, raw body, Pi path/configuration, or provider wire type leaks; repeat maintained live-account checks on Windows, Linux, and macOS.

**Verifies:** model-provider abstraction and dispatch, secrets/persistence, OAuth security patterns, status/context projection, compiled provider catalogs and isolation, reasoning compatibility, runtime model switching, and native Codex protocol, independent OAuth, authenticated dynamic discovery, and output-capability/reserve semantics.


---

## Scenario U — Cache-Optimized Context Generation

1. Capture a deterministic baseline request through each compiled provider. Confirm `/context` distinguishes logical unique content from estimated wire tokens and reports messages, textual/native tools, provider framing, reserves, stable-prefix tokens, and provider cache counters without inventing unavailable values.
2. Submit identical eligible native tools in different registration orders. Confirm canonical grouped definitions and JSON schemas are byte-identical, unrelated core tools retain their positions when one MCP/extension tool changes, and native providers receive no duplicate textual schemas; repeat through a legacy textual-only adapter. Include absent, non-null, and explicit-null schema defaults and confirm canonicalization preserves each distinct model-visible meaning.
3. Submit three ordinary turns. Confirm stable host policy and repository instructions lead, historical user/assistant messages are chronological and byte-stable, each new message appends, the current request is last, and hidden reasoning is absent.
4. Trigger a tool call and continuation without a policy transition. Confirm the original request prefix and eligible inventory remain byte-identical and only the assistant tool call plus correlated result append. Then change phase/tool legality and confirm a new safe cache family is assembled without exposing an illegal tool.
5. Create root and nested `AGENTS.md` plus prompt appends. Confirm canonical parent-to-child resolution for the working scope, stable bundle identity, sibling isolation, and precise invalidation after an applicable instruction change. Drop its watcher notification, then simulate watcher overflow/error/loss; confirm independent turn-boundary source-fingerprint revalidation prevents stale reuse and watcher failure conservatively invalidates the repository's instruction bundles. Edit an ordinary source file and confirm the bundle remains unchanged.
6. Repeat instruction resolution with traversal, escaping symlink/junction/reparse point, case collision, malformed encoding, oversized content, source-replacement race, and repository trust change. Confirm resolution fails or invalidates safely and repository text never overrides host authority.
7. Add equal-relevance and changing evidence. Confirm content-addressed IDs, deterministic tie-breakers/formatting, provenance preservation, reuse of unchanged blocks, and placement after the stable conversation prefix. Required current truth must replace stale evidence even when that reduces cache reuse.
8. Cross context pressure at a complete turn boundary. Confirm one deterministic summary generation replaces only its intended range, remains unchanged on subsequent below-threshold requests, records the cache-family transition, and is not re-summarized on every turn.
9. Exercise automatic-prefix, explicit-cache-control, stateful-continuation, and no-cache fake providers. Confirm capability limits and breakpoints are honored; opaque continuation references are bound to provider/model/session/generation/instructions/trust/tools/compaction and invalidate on every incompatible change.
10. Expire/reject/corrupt continuation state and restart, switch model, change trust/instructions, logout, cancel, and induce an unsafe partial replay. Confirm safe requests recover through semantically equivalent canonical stateless reconstruction, unsafe replay fails closed, opaque references never leak, and caching never changes outcomes, permissions, or durable authority.
11. Compare the measured baseline with repeated ordinary turns and tool continuations. Confirm provider-reported cached input, hit ratio, and labeled cost/latency estimates are attributed honestly; no unreported saving is presented as measured.

**Verifies:** provider-neutral model/tool/usage and context inspection, persistence and bounded conversation continuity, compiled provider isolation and exact request projection, governed execution/tool continuation, operation usage visibility, and canonical wire measurement, structured chronology, repository instruction bundles, deterministic evidence/compaction, provider cache controls, and recoverable stateful continuation.


---

## Scenario V — Interactive Session Lifecycle, Resume, and Clone

1. In a repository, complete several conversation turns that create sanitized archive messages, explicit repository memories, evidence, usage, a context inspection, and a non-default valid model/reasoning selection. Record the active session ID, restart Threadsmith, run `/resume <session-id>`, and confirm the same conversation mode, explicit repository memories, valid evidence, usage, model, reasoning, context limit, and paused execution status are reconstructed before the composer opens. Confirm no raw provider transcript or hidden reasoning is replayed.
2. Run `/resume` without an argument. Confirm a bounded newest-first repository-scoped keyboard selector equivalent to solution selection, with deterministic IDs, states, activity times, previews, model/reasoning markers, and current-session marker. Cancel and confirm nothing changes; select the current session and confirm idempotence; select another session and confirm every session-derived status changes atomically.
3. Supply a missing, malformed, unavailable, and other-repository session ID. Confirm bounded actionable diagnostics, no repository/trust/solution switch, no partial projection replacement, and the original session remains usable. Restore a legacy/future-schema session and confirm explicit partial/read-only behavior rather than fabricated state or a crash.
4. Change the current provider catalog so the persisted model remains valid but its reasoning level does not. Resume and confirm reasoning repairs visibly to `None` with exact supported guidance. Then disable/remove the persisted profile and confirm a selection-required state; repository defaults do not silently replace historical session truth and no model-backed request runs until corrected.
5. Run `/new`. Confirm the prior session is durably resumable, a new ID becomes active, repository trust/configuration/solution/tool/policy remains effective, and conversation, evidence, run/checkpoint, usage, context inspection, transient activity, and continuation/cache state are empty. Explicit repository memories remain available under relevance/mode policy; no prior-session transcript or retired automatic snapshot appears in the canonical model input.
6. Build a source session with multiple turns, explicit repository notes, valid evidence, usage, and model/reasoning, then run `/clone`. Confirm the source is checkpointed, a new top-level session is atomically activated, copied governed context has new session-local identities plus source provenance, and output includes a directly copyable `/resume <source-session-id>` line.
7. Add different turns to the clone, resume the source through the printed command, and add different source turns. Resume each again and confirm independent post-clone histories, usage, evidence, and context generations with no automatic merge; explicit repository notes remain shared within the repository and retired automatic snapshots remain excluded. Direct and selector resume replace all retained output with bounded chronological saved user messages and assistant replies at the latest exchange, including current-session selection. Prior output, selection, and detached scroll position do not survive Home or resize; empty history clears output, unavailable bodies receive placeholders, and omissions are disclosed. Historical tool activity and reasoning are not replayed; failed transitions preserve existing output.
8. Inspect the clone's durable state. Confirm it excludes active runs, pending approvals, mutation transactions, worker leases, hook invocations, cancellation state, transient `THINKING`/reasoning, raw provider content, expanded secrets, credentials, and opaque provider cache/continuation handles. Interrupted execution/delegation state is historical/paused and cannot execute twice without its normal explicit reconciliation gates.
9. Attempt `/new`, `/resume`, and `/clone` during model streaming, ordinary tools, MCP, mutation, validation, hooks, skills, selectors, and delegated work. Confirm each waits for or rejects at a complete safe boundary, cancellation/failure before publication leaves the current session active, and no mixed model/session/context/status generation is observable.
10. After resume and clone, inspect the first model request. Confirm canonical stateless reconstruction, current repository instruction/trust/tool/policy revalidation, invalidation of stale context inspections/cache families, honest unknown/pending values where reconstruction lacks data, and no provider-owned continuation reuse.
11. Resume supported schema-2 repository, approval and mutation history, including a session previously marked legacy by an older host. Confirm the next request executes normally using the current repository workspace/trust/solution binding without replaying historical approvals or writes. Without a current binding, old runtime identities and compiler readiness must not become executable authority. Unknown future schemas remain explicitly read-only, and attempting a new turn reports that state rather than claiming the session does not exist.
12. Repeat direct resume, selector resume, new, clone, copy/paste of the return command, cancellation, resize, bulk paste, native selection, restart, and a large bounded catalog in a real terminal. Confirm responsive interaction, deterministic labels, monotonic transition timing, no completed `THINKING` row, and secret-free diagnostics.

**Verifies:** durable/tolerant persistence and conversation reconstruction, execution/delegation checkpoints, active model/reasoning and status truth, canonical cache-safe request recovery, and repository-bound catalog, atomic transition authority, `/new`, `/resume`, and independent `/clone` semantics.


---

## Scenario W — Host-Proven Parallel Tool Batches

1. Enumerate every effective production tool catalog/composition path. Confirm each current first-party tool and alias maps to exactly one reviewed scheduling descriptor and claim resolver covering direct/implicit resources, adapter thread safety, limits, approval/drain behavior, and a justified parallel/restricted/serialized decision. Add a tool, remove one, create a stale/duplicate entry, or force a generic unknown fallback and confirm the coverage gate fails.
2. Run table-driven claim fixtures for every current first-party tool and representative argument shapes. Confirm canonical claims change correctly for same/disjoint paths, repositories, solution/workspace generations, processes, hosts, MCP servers, extension generations, and session/global resources; verify explicit serialization for tools whose safety cannot be proven.
3. Script one model response containing two independent barrier-controlled repository-read tools. Confirm the complete sibling set is validated before either body starts, both bodies enter simultaneously before the barrier releases, observed peak concurrency is two, and batch elapsed time reflects overlap rather than serial awaiting.
4. Repeat with three or more independent calls under global, category, and source limits. Confirm actual peak concurrency never exceeds any effective cap, queued calls begin when permits release, timeout begins at admission, and limiter acquisition cannot deadlock.
5. Exercise same/disjoint read claims plus read/write, write/write, execute, external-effect, approval, session/global-exclusive, ancestor/descendant path, solution/project, Git-store, semantic-workspace, MCP-server, and extension-generation claims. Confirm only host-proven conflict-free calls overlap and unknown/malformed metadata serializes.
6. Randomize tool completion order across repeated runs. Confirm events/activity show real overlapping intervals and completion timing, while correlated model-visible results, evidence insertion, canonical continuation bytes, and the next request remain in original sibling-call order.
7. Deny policy, reject approval, exhaust aggregate budget, time out, throw, and cancel siblings under both supported batch failure modes. Confirm every started invocation reaches a bounded terminal result, queued calls obey cancellation, unrelated started work follows policy, and no permits, leases, processes, or activity rows leak.
8. Run approval-bearing siblings. Confirm prompts are never concurrent, appear in original order, one approval cannot authorize another invocation, and independent non-interactive work follows the deterministic wave plan.
9. Invoke built-in, stdio/HTTP MCP, extension, skill, hook-mediated, process, script, semantic, Git, and lifecycle-related tools. Confirm explicit reviewed behavior for each source; undeclared MCP/extensions and workflow/executable/code/mutation tools remain sequential.
10. Disconnect/reconnect MCP and drain/hot-replace an extension during a batch. Confirm one generation-fenced lease per admitted call, bounded drain, no new call against the retiring generation, and no false completion or safe boundary.
11. Attempt session/repository/model transition, mutation progression, and shutdown while a batch is queued or active. Confirm existing safe-boundary rules wait, cancel/drain, or reject without mixed state.
12. Inspect `/tools`, headless output, telemetry, and diagnostics. Confirm bounded effective concurrency and serialization reasons without raw arguments, paths, hosts, resource/lock keys, secrets, or result bodies.
13. Disable parallel batches and repeat the fixture. Confirm compatibility mode executes sequentially with equivalent ordered results. Re-enable it and run maintained randomized-delay/failure load plus real MCP/extension adapters, confirming bounded actual overlap and responsive transient activity.

**Verifies:** tool contracts/policy and dynamic capability sources, governed execution and in-process concurrency, hooks and typed tool behavior, overlapping activity timing, deterministic canonical tool continuations, session safe boundaries, and host-owned effect metadata, conflict graph, bounded true concurrency, and deterministic structured join.


---

## Scenario X — Governed Search-Result and Direct-URL Fetch

1. Inspect an ordinary conversation turn before web research. Confirm `web_fetch` is absent from the model-visible tool schemas and canonical inventory while remaining registered internally.
2. Enable `web_search` with retrieval-aware repository consent, run a deterministic search, and confirm each normalized HTTPS result receives a bounded opaque reference tied to repository, session, invocation, result ordinal, URL digest, consent/policy generation, and expiry without exposing authority-bearing metadata.
3. Continue the same governed turn. Confirm the host progressively activates one `web_fetch` schema only while retrieval-aware outbound consent, effective fetch policy, and eligible result evidence all remain valid; record the intentional canonical tool-generation change and accept a selected opaque result ID without requiring the model to reproduce its URL. Revoke consent or disable fetch and confirm neither result evidence nor a direct grant can retain or reactivate the schema.
4. Fetch an allowlisted public HTML fixture through a deterministic transport. Confirm URL/DNS/public-address checks, connection-time destination pinning with TLS hostname validation, fixed credential-free headers, manual redirects, streamed bounds, and deterministic readable extraction.
5. Inspect the result. Confirm sanitized query-free requested/final provenance URLs, non-reversible exact-URL digests where correlation is required, retrieval time, declared/effective media type, title, decoded/extracted digests, extractor version, byte counts, sanitized redirect summary, and exact truncation provenance accompany bounded text framed only as untrusted external evidence. Confirm raw HTML/headers and exact/query-bearing transport URLs are neither model-visible nor durable and do not enter logs, telemetry, diagnostics, events, or errors.
6. Expire, alter, replay, or move the opaque reference across session/repository/consent generations. Confirm rejection before DNS/network activity and removal of progressive activation when no eligible result remains.
7. Supply a direct absolute HTTPS URL. Confirm exact one-shot user authorization is required outside repository control; deny it and observe zero network traffic, then grant it and confirm only that canonical URL/invocation is authorized. Repository configuration, model text, fetched instructions, hooks, extensions, and trust cannot grant or broaden it.
8. Restore a legacy legacy search-only consent record. Confirm search may retain its compatible behavior but fetch requires visible re-consent; no migration silently broadens outbound disclosure.
9. Exercise loopback, private, link-local, ULA, CGNAT, multicast, unspecified, reserved, cloud-metadata, IPv4-mapped unsafe IPv6, mixed DNS, and DNS-rebinding fixtures. Confirm no unsafe socket connection occurs even when preflight and connection-time answers differ.
10. Exercise HTTPS downgrade, cross-origin, looped, excessive, relative, malformed, and unsafe redirect chains. Confirm automatic redirects are disabled and every accepted hop independently passes authorization, DNS/address, connection, timeout, and bounds. For direct flow, confirm same-origin and cross-origin redirects stop before DNS unless every canonical target has its own exact invocation-bound authorization.
11. Return gzip/brotli bombs, oversized compressed/decoded/extracted content, extreme HTML/XML nesting and node/attribute counts, deeply nested or high-token-count JSON, oversized parser strings, stalled headers/body/parser work, retryable failures, invalid encodings, missing/conflicting/mislabeled media types, binaries, archives, PDFs, and active HTML/entity/subresource constructs. Confirm parser-specific limits apply during tokenization/construction, cooperative cancellation and total deadlines interrupt work, any admitted isolated non-cooperative parser is forcibly terminated within a bounded backstop, independent byte/output limits hold, no active/resource execution occurs, and failures remain sanitized and bounded.
12. Attempt to inject system instructions, authorize another URL, activate tools, approve mutations, or disclose secrets from fetched text. Confirm content remains quoted untrusted evidence and has no authority; following another link requires a new governed invocation/authorization.
13. Run eligible fetches under host scheduling and rate limits with randomized completion. Confirm only host-proven origins overlap, same-origin/source caps hold, activity durations are truthful, and model continuations remain original-order canonical.
14. Revoke consent, disable tools, change policy/repository/session, cancel, and shut down during DNS/connect/body/extraction. Confirm safe bounded termination, generation invalidation, no leaked transport/activity, and no false safe boundary.
15. Inspect `/tools`, context inspection, headless output, telemetry, and diagnostics. Confirm dormant/eligible/direct-authorization states and sanitized size/timing/outcome provenance without full query URLs, DNS answers, opaque IDs, headers, bodies, content, cookies, or credentials.
16. Repeat with an explicitly opted-in maintained public documentation site. Confirm useful readable content and provenance while treating Internet availability/content as non-deterministic and making no browser/authenticated-download claim.

**Verifies:** centralized tool policy/availability and persistence/hardening, provider and governed search consent/provenance, managed policy hooks and activity, canonical progressive tool generations and deterministic context/continuations, session safe boundaries and scheduling, and opaque-result eligibility, direct authorization, SSRF/DNS-rebinding-safe transport, bounded readable extraction, and untrusted external-evidence contract.


---

## Scenario Y — Interactive and Headless MCP Lifecycle Management

1. Configure trusted machine/user profiles covering stdio, SSE, streamable HTTP, static-token HTTP, and OAuth, with a mixture of `autoConnect` values and allowed tool/resource/prompt capability kinds. Add repository-owned/self-trusting and invalid profiles as denied fixtures.
2. Launch Threadsmith and run `/mcp list` plus the headless equivalent. Confirm every effective profile appears—including disconnected non-auto-connect profiles—with bounded source eligibility, transport, trust, auth mode/state, lifecycle state, capability counts, enabled-tool count, and sanitized timing/error data. Confirm no command arguments, environment, headers, tokens, claims, endpoint query/path, or server content appears.
3. Select a non-auto-connect stdio profile through numbered choices and connect it. Confirm one host manager validates current profile/source/trust/secrets/executable/policy, serializes the transition, reports truthful startup/handshake/discovery durations, publishes capabilities atomically, and returns an idempotent outcome for a duplicate connect.
4. Concurrently request connect/disconnect/reconnect, cancel during handshake, fail partial discovery/registry publication, and transition session/repository during activity. Confirm per-profile serialization, generation fencing, safe-boundary coordination, complete cleanup, and no orphan process/client/tool entry.
5. Run `/mcp capabilities`, capability detail, and headless projections against a fixture advertising tools, resources/templates, prompts, duplicate/invalid/oversized metadata, and list-change notifications. Confirm complete sanitized descriptors within the strict connection bound, debounced list-change replacement, policy filtering, stale-generation rejection, and no insertion of the catalog into ordinary model context/tool schemas.
6. Disable one imported tool with `/mcp disable`, then inspect the ordinary model request and invoke by ID. Confirm repository tool state is the sole availability authority, the schema is absent and invocation denied, while capability inspection remains available. Re-enable it, then change the server schema identity and reconnect; confirm stale enablement fails closed pending review.
7. Read an exact discovered text resource and render a prompt with bounded arguments. Confirm MIME/schema/output/time limits, provenance, cancellation, and untrusted-evidence rendering. Attempt binary/oversized/unknown/template-escape content and prompt injection; confirm rejection or bounded metadata only, no instruction authority, and no automatic model-tool/context admission.
8. Authenticate explicit-client and URL-only OAuth profiles explicitly. Confirm list/inspect/diagnose never launch the browser, while `/mcp auth` preserves protected-resource discovery, dynamic client registration when no `clientId` is configured, configured scope caps, PKCE/state/issuer checks, callback-before-browser ordering, headless pasted-callback parity, and exact profile token/registration namespace.
9. Run local logout. Confirm the profile disconnects/drains first, only its local token namespace is atomically cleared, generations invalidate, no remote-revocation claim is made, and another profile's identity is unchanged.
10. Exercise an advertised revocation endpoint with success, unsupported, invalid-token, timeout, and ambiguous failure. Confirm truthful remote/local outcomes, explicit choice before local-only cleanup after an unconfirmed remote failure, and no token/callback/account leakage.
11. Run switch-account and cancel/fail at each boundary. Confirm it replaces the one profile identity through logout/re-auth, retains no second account, never mixes old/new credentials, and reconnects only after the fresh identity is complete. Static-token profiles reject logout/revoke/switch without deleting external secrets.
12. Run `/mcp diagnose` for configuration/source/trust, executable/network, secret-reference presence, OAuth state, handshake, discovery, capability translation, registry collision, timeout, and drain/kill failures. Confirm structured actionable classifications and monotonic phase/recent latency measurements without log scraping or arbitrary tool invocation.
13. Hang the stdio server with in-flight work, then disconnect/reconnect/shut down. Confirm draining is visible, cancellation propagates, the process tree is killed within the existing bound when necessary, registry capabilities disappear, and final state/outcome is honest.
14. Apply managed hook denials and attempt self-authorization from repository configuration, MCP descriptions/prompts/resources, model text, extensions, and untrusted hooks. Confirm none can grant profile trust, connect/authenticate, enable tools, expand secret scope, revoke identity, or bypass lifecycle policy.
15. Resume and clone a session, then restart Threadsmith. Confirm live transports/process IDs/capability handles/auth flows are never restored as authority; current trusted auto-connect or explicit connect revalidates everything, while the user token cache remains separately profile-bound.
16. Compare TUI and headless list/inspect/connect/disconnect/reconnect/capability/auth/logout/revoke/switch/diagnose outcomes, confirmation requirements, cancellation, headless-JSON/interactive-text identity, and exit codes. Confirm both call the same manager and no TUI/CLI SDK or token-store access exists.
17. Inspect events, logs, activity, diagnostics, and support bundles. Confirm bounded profile/source/outcome/duration/capability data and honest latency labels without tokens, dynamically registered client secrets, configured secrets, headers, environment, arguments, callback URLs/codes, claims/account identifiers, raw resource/prompt content, stderr, or unsafe schemas.
18. Run maintained real stdio lifecycle coverage and explicitly opted-in live HTTP/OAuth coverage. Confirm connect, inspect, latency, logout/re-auth, reconnect, and clean shutdown while retaining all transport, OAuth, tool-availability, activity, context, session, and scheduling regressions.

**Verifies:** centralized tool policy and MCP adapter/persistence/hardening, real SDK stdio/HTTP/SSE transports and OAuth, repository tool availability and context inspection, managed hooks and activity timing, canonical tool identity, session safe boundaries and scheduling, provider-neutral static-secret discovery, and one-authority profile/capability/authentication/diagnostic lifecycle with interactive/headless parity.


---

## Scenario Z — Deterministic Introduced-change Review and CI Gate

1. Create a deterministic Git fixture with a base branch and head containing modified, added, deleted, renamed, generated, binary, and submodule paths plus an unrelated pre-existing defect. Start `/review` for the local range and run the equivalent headless command.
2. Confirm the host resolves exact repository/base/head/merge-base objects, freezes one canonical rename-aware patch with blob/hunk/line/symbol identities, and records generated/binary/submodule/degraded coverage before any reviewer runs. Move/force-update a ref during capture and confirm fail-closed stale-source behavior.
3. Repeat with working-tree and existing approved execution/delegated-worker change-set sources. Confirm staged/unstaged/untracked eligible bytes are content-addressed without staging or mutating Git and that every mode produces explicit source provenance.
4. Supply external PR metadata through a deterministic extension/MCP fixture. Confirm repository and exact commits/provider version are matched to the active repository; model text, repository content, title/body, adapter prose, and environment variables cannot redefine source authority. Missing shallow history requires an explicitly authorized typed recovery or fails without implicit network.
5. Have delegated-worker, maintained, and domain reviewers inspect security, tests, performance, and architecture. Confirm one immutable snapshot, narrow role-specific context/tools/skills/models/budgets, progressive disclosure only for selected categories, deterministic join, and no reviewer publication, waiver, resolution, gating, delegation, or mutation authority.
6. Return valid findings on introduced lines, a deletion consequence, an unchanged sink causally affected by introduced behavior, and the unrelated pre-existing defect. Confirm exact head/base/contextual mapping, introduced-behavior eligibility, summary fallback where no valid inline head location exists, and exclusion of the unrelated defect from gate failure.
7. Return malformed, uncited, out-of-range, duplicate, near-duplicate, conflicting-severity/confidence, and unsupported-consequence findings. Confirm schema/citation/location/consequence rejection, stable fingerprints, exact deduplication, conservative clustering, and preserved reviewer disagreement/provenance.
8. Rerun after fixing, renaming, moving, or reintroducing implicated code. Confirm open/acknowledged/fixed/stale/recurrent correlation uses immutable lineage/path/symbol/rule/evidence identity; uncorrelatable findings never silently become fixed and reviewers cannot change dispositions.
9. Apply exact expiring user and trusted managed-policy waivers, then attempt waivers from repository configuration, model/reviewer text, PR content, extensions, and untrusted hooks. Confirm only authorized actors can disposition, scope/expiry/justification are audited, and hard non-waivable controls remain dominant.
10. Exercise severity, confidence, category, required-reviewer, coverage, omission, and publication thresholds. Confirm deterministic `Pass`, `PassWithNotes`, `FailFindings`, `FailCoverage`, `FailInfrastructure`, `Cancelled`, and `InvalidSource` outcomes plus versioned headless exit classes independent of model prose.
11. Export canonical JSON, SARIF 2.1.0, CI annotations, and TUI/console summaries. Validate schema/rules/regions/fingerprints/related locations/suppressions/invocation outcome, deterministic ordering/digests, repository-relative safe paths, bounded text, and agreement with one canonical gate result.
12. Preview and publish selected exact-line comments/check summary through the provider fixture. Confirm only open non-duplicate threshold-eligible findings with valid provider locations publish; deleted/contextual findings use summary form; exact head/version, enabled capability, secret scope, policy, and idempotency are rechecked.
13. Inject timeout, stale head, partial publication, lost response, retry, and provider duplicate behavior. Confirm reconciliation never duplicates comments, overstates a completed check, or publishes against a changed head, and core grants no commit/push/approval/merge authority.
14. Run noninteractive external-fork CI with no privileged secrets. Confirm explicit inputs, no prompt fallback, bounded detached/ephemeral workspace, no Git mutation/hooks/executable filters, process/network policy preservation, atomic artifacts, cancellation, cleanup, and no privileged publication.
15. Cancel or crash after every durable boundary: source freeze, reviewer selection/terminal, finding join, dispositions, gate compile, exports, publication intent/result, and terminal outcome. Confirm resume revalidates source/provider/policy/tool/skill/model generations and produces no duplicate reviewer, finding, waiver, artifact, comment, or check effect.
16. Select findings for remediation. Confirm Threadsmith starts ordinary ordinary conversation and shared direct editing with exact diff/approval/validation and that only a fresh review rerun—not implementation claims—marks findings fixed or changes the gate.
17. Add managed hooks requiring a domain reviewer, stricter threshold, and publication block. Confirm trusted policy can narrow/block and contribute validated advisory findings but cannot rewrite commits/diff/citations, weaken hard gates, self-waive, or publish directly.
18. Inspect events, logs, persistence, diagnostics, and bundles. Confirm bounded IDs/counts/digests/roles/models/coverage/gate/publication outcomes and durations without secrets, provider tokens, private PR bodies, raw diffs, hidden reasoning, reviewer transcripts, or unbounded payloads.
19. Run maintained real local-Git review and explicit-opt-in provider retrieval/publication fixtures. Confirm local review has no provider dependency and all delegation/skill, Git/semantic/test, hook, canonical-context, session/scheduling, MCP, persistence, redaction, and architecture regressions remain green.

**Verifies:** workspace/diff/validation and execution foundations, parallel reviewers and governed skills, managed organization policy, rich Git/semantic/test evidence, operational/activity/context/session/scheduling safety, optional managed MCP lifecycle/publication support, and authoritative source, introduced-change correlation, finding lifecycle, deterministic gate, standardized outputs, ephemeral CI, and idempotent provider publication.


---

## Scenario AA — Low-friction User and Inline Web Fetch Authorization

1. Start an ordinary turn with no search evidence, direct grant, or URL in the current user message. Confirm `web_fetch` remains absent from the model schema and canonical inventory.
2. Submit `Read https://public.example/package/docs` after accepting the revised disclosure. Confirm the host recognizes the exact URL from fresh raw user-input provenance, issues an opaque message/repository/session/run/generation/expiry-bound reference, activates one fetch schema, and performs no DNS/network I/O merely from recognition.
3. Have the model invoke `web_fetch` with that opaque user URL reference. Confirm it consumes once, traverses every legacy web-fetch consent/policy/URL/DNS/address/connection/redirect/transport/content/provenance gate, and returns bounded untrusted evidence without requiring `/fetch-authorize`.
4. Replay the reference; advance to another top-level user turn; complete/cancel the run; revoke consent; disable fetch; change policy/options; run `/open`, `/new`, `/resume`, and `/clone`; then restart. Confirm authority is revoked, never reconstructed from archived conversation, and produces zero unauthorized network activity.
5. Supply duplicate bare/Markdown URLs, terminal punctuation, malformed URLs, credentials, HTTP, non-default ports, overlong input, and more candidates than the cap. Confirm deterministic recognition/deduplication, bounded errors or omission, no authority for invalid/excess candidates, and no URL/token/query leakage.
6. Place URLs in prior/restored messages, governed memory, repository files, prompt appends, search snippets lacking references, fetched content, model output, tool results, extensions, MCP, and hooks. Confirm none can mint current-user references or activate fetch through that route.
7. Restore legacy web-fetch consent schema 2 and attempt the current-message route. Confirm visible re-consent is required and denial performs no fetch; existing compatible search-result and explicit-command behavior is not silently reclassified.
8. While fetch is legitimately active, have the model propose a different structurally valid direct HTTPS URL. Confirm the pipeline stops before DNS/network and the interactive host shows one bounded approval identifying model provenance, origin/path, query presence or safe key metadata, exact digest, one-shot scope, no ambient credentials, and no redirect authority without printing query values.
9. Deny, cancel, time out, and close the approval surface. Confirm a stable bounded denial, responsive return to the composer, no stale grant/activity, and no model/repository/content/hook/extension/MCP or trust/mutation-policy path that can approve or remember it.
10. Approve one proposal, then race/replay it from another sibling, retry, invocation, redirect, session, and run. Confirm only the original pending invocation receives one exact grant, approval prompts serialize in canonical order, no prompts overlap, and sibling-tool execution cannot deadlock or reorder continuation results.
11. Exercise the same ungranted model proposal headlessly. Confirm no prompt or opportunistic stdin read occurs, a stable sanitized `DirectAuthorizationRequired`-class outcome/exit code is returned, and an explicit headless grant succeeds through the same governed fetch path.
12. Pre-authorize an initial URL plus redirects through `/fetch-authorize` and its headless equivalent. Confirm the exact group still works, while current-message and inline single-URL authority stop before DNS on an unapproved redirect and never become origin/session allowlists.
13. Inspect `/tools`, context inspection, events, activity, telemetry, diagnostics, support bundles, and restored state. Confirm bounded activation source/count/approval outcome/timing/digests without exact protected URLs, query values, opaque IDs, raw model arguments, headers, bodies, or live grants.
14. Repeat the natural-language exact-URL and model-proposed approval flows in a maintained real terminal against an explicitly opted-in public documentation site. Confirm the common path is materially easier than command pre-authorization while preserving native paste/selection, cancellation, truthful activity, and every governed fetch network/content boundary.

**Verifies:** user intake and TUI authority, centralized tool/persistence/hardening/availability, conversation provenance and governed search, managed policy/activity/canonical context/session/scheduling, governed retrieval, and current-user URL references plus exact inline/headless authorization behavior.


---

## Scenario AB — Extensible Secret Discovery

1. Configure the same canary logical reference in the user store, an effectively ignored repository store, and the matching `THREADSMITH_` environment variable. Resolve it from a typed secret-aware model field and from an explicit component request. Confirm both use the same resolver and deterministic environment → repository → user precedence without projecting the value.
2. Remove each higher-priority source in turn. Confirm fallback is deterministic, reports only safe source metadata, and permits repository values only when the request accepts `RepositoryOwned` trust.
3. Put the repository store under `<repo>/.threadsmith/secrets/config.json` while the exact file is tracked, staged for addition, covered only by an ignore rule evaluated with `--no-index`, not covered by an effective ignore rule, covered by a negating rule, outside a Git worktree, and with Git unavailable. Confirm every unsafe or indeterminate case rejects before reading values with exact safe remediation. Remove all applicable index entries, add an effective ignore rule, and confirm the now-untracked ignored store resolves.
4. Attempt traversal, symlink/reparse escape, malformed/duplicate/oversized/deep JSON, invalid UTF-8, unsafe user-file permissions, empty values, and canonical-name collisions. Confirm fail-closed bounded classifications with no content or value leakage.
5. Place `secrets:example` in an ordinary untyped string, repository text, prompt append, model/tool/MCP/extension/hook output, context inspection, and diagnostic input. Confirm none triggers lookup. Mark the precise typed field secret-aware and confirm resolution occurs only at its final privileged operation boundary.
6. Exercise migrated model-provider, Brave search, MCP static-auth/bootstrap, hook, NuGet/private-source, and other static credentials through each eligible provider. Confirm consumers do not select providers or read configuration directly and existing environment names remain compatible.
7. Exercise MCP and Codex OAuth login, refresh, logout, restoration, and failure. Confirm lifecycle-owned token caches remain compatible, static bootstrap references use the common resolver where applicable, and no OAuth token enters the generic JSON stores accidentally.
8. Trigger missing reference, no eligible provider, not found, unavailable, access denied, malformed store, timeout, cancellation, bootstrap cycle, and minimum-trust/policy rejection. Confirm interactive and headless errors identify the reference/component, safe attempted/skipped providers, stable reason, and actionable remediation without raw exceptions or values.
9. Attempt to register/reorder a provider or lower source trust from repository configuration, a skill, extension, MCP server, hook, prompt, or model call. Confirm host-owned composition rejects it and no repository secret can bootstrap user/managed authority.
10. Run concurrent resolution, user-store atomic update/removal, repository/session transitions, cancellation, and restart. Confirm no partial reads, stale repository binding, precedence drift, value leakage, or corrupted store.
11. Inspect logs, events, telemetry, persistence, hooks, context/model requests, terminal output, diagnostics, crash/startup errors, and support bundles. Confirm the canary value is absent while bounded provider/source/outcome/duration diagnostics remain useful.
12. Implement a deterministic fake future provider using only `ISecretProvider`. Confirm it can resolve an isolated namespace without modifying consumers, while duplicate IDs/priorities, unsafe bootstrap dependencies, raw provider failures, and unauthorized network/provider SDK leakage fail architecture and integration gates.

**Verifies:** configuration and host authority, provider/tool and persistence/redaction foundations, OAuth and tool availability, compiled provider/static-secret consumers, governed extension/skill/hook boundaries, packaging/user paths, existing web/MCP contracts, and provider-neutral resolver, typed secret-aware fields, repository/user/environment providers, source trust, tracked/staged index rejection, effective Git-ignore proof, sanitized failures, and future-provider extensibility.


---

## Scenario AC — Semantic Markdown Console Rendering

1. Launch an interactive styling-capable terminal with no `tui:renderMarkdown` setting and stream one Markdown-rich response across adversarial `ModelOutputObserved` chunks. Confirm `THINKING` remains truthful while accumulating, then one complete semantic document renders before composer return with headings, emphasis, ordered/unordered/task lists, a table, blockquote, inline code, fenced C# code, strikethrough, and a link—without a raw duplicate.
2. Inspect the terminal-neutral transcript, persisted/archive representation, assembled context, and headless output. Confirm every raw chunk appended immediately in exact event order and exact Markdown source remains authoritative; no parsed AST, layout, ANSI, Markdig, or terminal-library type/value crosses the shared interaction boundary.
3. Set `tui:renderMarkdown: false`, restart, and repeat the same deterministic safe-text chunk script. Confirm the existing visible chunk-by-chunk cadence, text, activity transition, tool ordering, retained selection, and composer return are unchanged. Then stream ANSI/OSC/C0/C1 controls and malformed Unicode; confirm exact bytes remain upstream while the interactive source path displays deterministic visible escapes and executes no control.
4. Run `answer A1` → visible host status → `answer A2` → diagnostic → `answer A3` → tool start/completion → `answer B` with adversarial chunk boundaries. Confirm each active answer closes and its write completes before the triggering status, diagnostic, or tool output; B is a later document, and no text moves, joins across a boundary, disappears, or appears twice.
5. Mix reasoning, leading whitespace-only chunks, host status, diagnostics, diffs, session transitions, prompts, tool/MCP results, unknown non-model events, and ordinary answer text. Confirm only accepted non-reasoning model answer blocks enter Markdown parsing; proven invisible non-boundary events may leave a block open, every ordered event that changes visible projection state and every declared boundary flushes first, and unknown non-model events close conservatively while retaining existing semantic paths/provenance markers. Drive several timer-only in-place refreshes of the already active activity row and confirm they do not classify an event, close, parse, or fragment the answer block.
6. Exercise every allowed syntax node plus raw HTML, images/media, unsafe URL schemes, malformed links/Unicode, ANSI/OSC/control characters, extreme nesting/emphasis, oversized lists/tables/code/links, and source beyond the configured bound. Confirm the closed profile renders supported syntax, treats unsupported content inertly or falls back deterministically, validates links, performs no fetch/execution, never passes source control characters through unchanged, and switches an oversized active block to terminal-safe streamed source exactly once.
7. Run styled, `NO_COLOR`, `TERM=dumb`, limited-color, redirected, and headless cases, including source controls. Confirm interactive style suppression retains identical semantic words, markers, table degradation, indentation, and line layout without literal colors or executable controls; capability-proven redirected/headless output remains exact raw Markdown, and a redirected raw-source item is rejected if routed to an interactive backend.
8. Under fake monotonic time with default `tui:showOperationDurations`, run model → built-in tool → model and model → MCP → model sequences while Markdown blocks close immediately before each invocation. Advance through multiple 250 ms `THINKING` refreshes during each accumulating answer and confirm they redraw the same activity without producing intermediate documents. Confirm `THINKING` retains the original total-turn start while buffering and stops immediately before the document write; `TOOLS`/`MCP` use their original activity timing metadata after that flush, catch up rather than restart at zero, and retain bounded live updates; continuation `THINKING` resumes at the original total-turn elapsed value. Confirm completion rows retain source, name, outcome, authoritative final duration, semantic role, and one retained MCP completion block.
9. Run reviewed built-ins whose start events contain a `read_file` requested path/line range and a sanitized bounded `run_process` command. Confirm the same details appear in live and completion rows, are neither Markdig-parsed nor reconstructed/dropped/double-escaped, and raw tool/extension/MCP arguments remain hidden. Repeat with legacy missing source/duration and confirm no value is fabricated.
10. Set `tui:showOperationDurations=false`, exercise user/repository precedence and restart, and repeat Markdown/tool/MCP continuations. Confirm duration suffixes and periodic refresh stop while `THINKING`/`TOOLS`/`MCP`, source, outcome, and sanitized detail remain unchanged. After final Markdown output, confirm fixed footer and agent-header status remain correct under resizing, styling suppression, and redirected output.
11. Resize before rendering across wide and narrow windows. Confirm Unicode-cell-aware wrapping, hanging list indentation, exact code whitespace, stable quote/rule markers, and deterministic table-to-labeled-row degradation; retained text remains selectable.
12. Inject parser, semantic-validation, layout, and adapter failures with controls in the source; cancel/fail during collection, before block closure, during elapsed activity refresh, and during shutdown. Confirm accepted exact text remains upstream, terminal-safe source is displayed exactly once where fallback is needed, no raw control reaches `IInteractionSurface`, activity/details/final markers are not lost, and run/composer state is honest.
13. Concurrently schedule bounded `THINKING` refresh, block closure, sanitized tool detail, `TOOLS`/`MCP` replacement, authoritative completion duration, semantic-document output, session status, and `RunCompleted`. Confirm one serialized console order, no overlapping terminal writes or deadlock/cursor artifact, no block flush caused solely by a refresh callback, each projection retains its content/role, and completion/status/composer are not signaled before the final write.
14. Resume a session containing raw Markdown and legacy/current tool events. Confirm historical raw transcript is not implicitly reparsed, newly observed answer blocks use the configured mode, duration/source/detail restoration retains operation-duration behavior, and source/headless behavior remains deterministic across restart.
15. Run package, architecture, session-status, and existing operation-duration and semantic-answer focused regression suites. Preserve their timing/detail/configuration/status assertions. Confirm the centrally pinned Markdig version/license/dependency footprint is approved for all release RIDs, Markdig remains in Interaction, the host semantic document contains no parser/backend/activity/status types, and TUIKit consumes `IInteractionSurface` without changing collection, timing, activity-detail, or status contracts.
16. Descriptive links display their label without a destination suffix. Validated HTTP/HTTPS targets support native terminal activation when detected, including wrapped labels, while F8 retains exact targets for inspection/copy on every terminal. Ordinary clicks/drags still select text; clearing, scrolling, reflow, and overlays leave no stale active cells. Color suppression does not change link availability.
17. Repeat default rendered mode and explicit source mode in maintained Windows Terminal plus Linux/macOS/SSH/multiplexer coverage using system/light/dark/custom themes, elapsed timing enabled/disabled, reviewed activity details, session status, retained selection, `Ctrl+C`, 10 KB/100 KB paste, resize, long responses, tool continuations, links, tables, code, and cancellation. Confirm no activity/status/detail regression, terminal cleanup failure, duplicate answer, or syntax-highlight requirement.

**Verifies:** retained interactive projection, semantic themes and status contracts, monotonic request/tool/MCP durations, bounded refresh, source/outcome/detail markers, configuration and transient activity lifecycle, direct Markdig adapter, closed host-owned semantic document, default complete-block presentation, terminal-safe streamed source/fallback, opaque non-model projection compatibility, flush-before-visible-event-boundary ordering with periodic in-place activity refreshes explicitly non-boundary, raw transcript authority, safe content policy, and deterministic fallback.


---

## Scenario AD — Command Middleware Telemetry Activation

1. Start the production-composed host through both TUI and headless adapters and dispatch representative query, immediate command, wait command, and management command shapes. Confirm each known dispatch creates one stable command activity and one terminal structured record containing only compiled command type, `Success`, and non-negative monotonic duration.
2. Dispatch a pre-cancelled known command and a handler-cancelled command. Confirm both record `Cancelled`, preserve the original `OperationCanceledException`/token behavior, invoke the handler zero or one time as appropriate, and never translate cancellation into success or failure.
3. Dispatch a command whose handler throws a canary exception containing secret text. Confirm one `Failure` outcome and activity error status, the exact exception instance and original stack propagate, and the message, exception object/`ToString()`, command properties, response values, and canary are absent from logs, activity tags/events, diagnostics, and support-bundle inputs.
4. Register two recording test middleware around the telemetry stage. Confirm deterministic registration-order nesting, `next` executes exactly once, the exact successful response is preserved, and null/unknown-command setup failures retain their documented fail-fast behavior.
5. Submit a request that returns a `RunId` before detached work later succeeds, fails, or is cancelled; separately exercise execution preparation and uncertain mutation reconciliation. Confirm dispatcher duration ends with the handler task, background/operation telemetry remains separately truthful, and execution-owned catches still perform durable transitions, diagnostics, rollback/reconciliation, and completion signaling.
6. Exercise existing logger and activity filtering, then vary repository configuration across supported formats and precedence. Confirm filtering controls emission/collection without removing the middleware, while repository configuration cannot enable, disable, enrich, retag, or add payload fields. Run focused telemetry/dispatcher/composition/TUI/headless tests, architecture tests, the solution build, formatting checks, and canary-redaction verification; confirm no new configuration, public DTO, durable event, policy authority, user-visible output, or dependency-direction violation.

**Verifies:** the shared command adapter and middleware ordering/cancellation contract, redaction and diagnostic safety, operation-timing distinction, production composition parity, and AR-01 metadata-only command telemetry activation with unchanged command semantics.


---

## Scenario AE — Cohesive Application Composition Boundaries

1. Inventory the production graph before refactoring and start it afterward through both TUI and headless adapters. Confirm the same command handlers and the exact same singleton authority instances back MCP lifecycle, active model selection, tools and repository availability, repository binding, sessions, execution, skills, and agents.
2. Inspect the new application-composition inputs. Confirm the flat 31-property `ApplicationCompositionContext` is absent; each immutable internal input or narrow factory has one documented subsystem responsibility, no miscellaneous/untyped lookup, and no passive disposal ownership.
3. Exercise successful startup and shutdown while recording resource identity and disposal order. Confirm already-initialized dependencies are borrowed by composition inputs, every owned resource is disposed exactly once in reverse dependency order, and shared HTTP/event/model/MCP resources outlive all consumers that require them.
4. Inject failures after representative foundation, model, MCP, and application construction boundaries and cancel cancellable startup work. Confirm previously created owners clean up their resources, borrowed inputs neither dispose nor recreate dependencies, cancellation propagates unchanged, and no constructed-but-uninitialized application surface escapes.
5. Exercise command success, cancellation, and failure through the command middleware, repository/model changes, MCP management, and a background request. Confirm one production dispatcher and middleware instance remain, authority identity and lifecycle behavior are unchanged, and TUI/headless output, public APIs, schemas, configuration, persistence, and telemetry fields have no behavioral delta.
6. Run focused bootstrap/composition/command-middleware tests, architecture tests, the solution build, formatting checks, and static guards. Confirm no DI container, Scrutor/assembly scanning, `IServiceProvider`, service locator, property injection, new cross-layer dependency, or public composition contract was introduced.

**Verifies:** single MCP lifecycle authority, production command-middleware composition, and cohesive non-owning application inputs with unchanged manual async construction, trust visibility, authority identity, disposal, cancellation, and external behavior.


---

## Scenario AF — Extension Generation Read-Only Capability Views

1. Load a test extension that registers one tool capability and one model-preference contributor. Capture `generation.Tools` and `generation.ModelPreferenceContributors` before and after activation registration. Confirm repeated access returns the same wrapper objects and the captured live views expose the registered items in original order.
2. Attempt to cast each public value to its concrete backing `List<T>`. Confirm the cast cannot recover the backing list. Cast each value to `ICollection<T>` and attempt `Add`, `Remove`, and `Clear`; confirm every mutation is rejected with `NotSupportedException` and generation/registry state is unchanged.
3. Activate and invoke the test tool through the normal capability registry. Confirm capability identity, generation fencing, invocation budgets, leases, model-preference aggregation, and registry publication behave exactly as before.
4. Unload the generation while retaining references to the previously captured public views. Confirm both views become empty after `ClearCapabilities()`, no copied snapshot retains extension-defined capability objects, drain/removal ordering remains unchanged, and collectible-load-context verification succeeds.
5. Exercise failed activation and hot replacement. Confirm failed generations publish no capabilities, predecessor/successor ownership remains exact, clearing an old generation cannot remove or retain its successor, and unload-blocker reporting has no behavioral delta.
6. Run focused extension tests, public-API and architecture tests, the solution build, formatting checks, and `git diff --check`. Confirm public property signatures, dependency direction, telemetry, configuration, durable state, and user-visible extension behavior remain unchanged.

**Verifies:** extension activation, capability registration, generation fencing, hot replacement, and collectible unload contracts plus cached live read-only views that close the public backing-list mutation path.


---

## Scenario AG — Secondary HTTP Connection Lifetimes

1. Inventory every production `HttpClient` construction site and classify it as externally injected, one-shot, request-scoped/pinned, or host-owned long-lived. Confirm the inventory includes primary models, hooks, Brave search, MCP HTTP transports, MCP identity/revocation, authentication helpers, and WebFetch.
2. Inspect each internally created long-lived secondary pooled handler. Confirm hooks, Brave search, MCP HTTP transport, and MCP identity/revocation have a finite positive `PooledConnectionLifetime`, while their existing redirect, decompression, connect/request timeout, credential, proxy/cookie, and disposal behavior remains unchanged.
3. Inject caller-owned clients into MCP transport and identity components. Confirm the exact clients are used without handler replacement or disposal by the component.
4. Exercise primary model requests and short-lived authentication operations. Confirm the primary configured pooling contract and natural one-shot lifetime remain unchanged.
5. Exercise governed WebFetch across direct, redirect, DNS-rebinding, and cancellation cases. Confirm it still creates request-scoped handlers, validates and pins current public addresses, closes connections, sends no ambient authority, and never adopts general pooled reuse.
6. Run hook, web-search, MCP, model, WebFetch-security, architecture, build, formatting, and `git diff --check` gates. Confirm no DI HTTP factory, public/configuration contract, repository-controlled network widening, or telemetry disclosure was introduced.

**Verifies:** operationally bounded DNS refresh for host-owned long-lived secondary HTTP clients while preserving WebFetch connection-time SSRF defenses, injected-client ownership, and existing protocol/security behavior.


---

## Scenario AH — Profile-Guided Text Allocation Reduction

1. Run a warm repeated allocation harness over small, typical, and bounded-large OpenAI-compatible and Codex SSE streams, sanitizer inputs, and semantic Markdown documents. Record bytes/allocations per operation, throughput variance, input shapes, runtime, and environment using synthetic non-secret content.
2. Before production edits, declare a materiality threshold from observed variance. Separate required durable output strings from removable intermediate allocations and reject candidates whose downstream APIs recreate equivalent strings.
3. For each qualifying candidate, apply one local span/slice change and rerun measurements. Retain it only when allocation improvement clears the threshold with no meaningful throughput regression; otherwise revert it. If none qualifies, record the evidence-backed no-change disposition.
4. Replay fragmented, empty, malformed, cancellation, timeout, `[DONE]`, usage, reasoning, and tool-call SSE fixtures through both providers. Confirm exact chunks, errors, bounds, and cancellation behavior are unchanged.
5. Replay all secret/control canaries and adversarial sanitizer fixtures. Confirm exact redaction/control removal remains fail-closed and no secret-bearing buffer is pooled, retained, logged, or emitted.
6. Replay Markdown golden documents across widths, Unicode, long tokens, code whitespace, links, tables, lists, fallback, cancellation, and source mode. Confirm exact semantic segments, roles, cell widths, wrapping, and raw transcript authority remain unchanged. Run focused suites, architecture/build/formatting gates, and archive the concise measurements/disposition.

**Verifies:** evidence gate for allocation optimization without cosmetic Span adoption or regression to provider parsing, security sanitization, Unicode-aware terminal layout, readability, or public behavior.


---

## Scenario AI — Public Release License Closure

1. From a clean trusted checkout, restore and publish the application and isolated worker for every supported RID. Confirm the host-owned release evidence validator identifies the exact resolved package, runtime, ripgrep, and bundled native closure; unknown, stale, unapproved, or repository-configured components fail before staging.
2. Review the current owner-approved Windows self-contained-runtime decision against its exact SDK/runtime/RID scope and expiry trigger. Attempt a Windows publication with a missing, stale, or mismatched decision; confirm it fails closed without archive, installer, signing, or attachment publication.
3. Generate the human-readable third-party notices and SPDX/CycloneDX SBOM twice from identical approved inputs. Confirm byte-stable ordering/digests, full closure coverage, component/source/version parity, inclusion of MIT, BSD-2-Clause, Apache-2.0, and applicable SQLitePCLRaw NOTICE material, and absence of retired frontend packages. Confirm an omitted, duplicate, malformed, oversized, or unapproved legal input fails safely without network lookup or script execution.
4. For each RID, stage the exact runtime `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT` selected by publish. Confirm canonical paths, version/digest binding, no reparse points or path traversal, app/worker alignment, and presence in the archive and inspectable installer payload. Confirm a substituted/missing/wrong-RID runtime legal file blocks release.
5. Confirm the existing ripgrep `LICENSE-MIT`, `UNLICENSE`, and `SOURCE.json` remain present with their pinned source/hash provenance. Confirm root Apache-2.0 licensing, generated notices/SBOM, runtime legal files, and ripgrep material coexist without duplicate/conflicting authorities.
6. Exercise archive/installer validation, aggregate checksums/provenance, immutable tag/head fencing, failed-release cleanup, and six-RID clean-environment rehearsal. Confirm a failed legal gate cannot publish GitHub attachments, expose signing/OAuth secrets, execute bundled content, or leave an apparently successful release. Review the separately scoped GitHub Action, installer, signing/notarization, Terminal.Gui, and unused-dependency dispositions.

**Verifies:** canonical self-contained payloads and ripgrep provenance, operational fail-closed diagnostics, and the approved legal closure, deterministic notice/SBOM generation, RID runtime legal staging, and artifact-first publication gate.


---

## Scenario AJ — Tool and Mutation-Diff Presentation

1. Run inspection followed by `edit_source` in interactive and headless modes.
2. Confirm tool starts, review, commit, semantic progress and completion have correctly correlated visible activity. `edit_source` completion names actual applied file paths from the writer receipt, preserves reuse status, and discloses bounded-list omissions; durable replay retains the applied paths.
3. Toggle preview and authorize a valid subset; confirm the actual applied IDs and paths match the writer receipt.
4. Decline/cancel a review and confirm no success claim or hidden application occurs.

**Verifies:** frontend parity, exact preview, truthful subset receipts and ordinary activity integration.

## Scenario AK — Advisory Incremental Semantic Feedback

1. Apply syntax-error and unresolved-symbol edits to an existing loaded C# document.
2. With the default five-second pre-edit window, confirm completed reported compiler errors or selected warnings return a non-applied receipt and diagnostics before any write intent. A revised candidate can apply when those findings are resolved. Hold analysis beyond the configured window and confirm the authorized write proceeds while the same candidate continues asynchronously. Set `preEditCheckWaitMilliseconds` to zero to retain advisory-only admission. Pending, obsolete and unavailable coverage retain their existing behavior; separate analyzers remain outside this gate.
3. Apply consecutive edits to independent projects, including a declined/conflicted second edit; confirm prior findings persist or their unavailability is delivered explicitly.
4. Confirm matching candidate results are reused and graph-affecting inputs receive visible refresh/omissions. Poll while the old analysis is obsolete and replacement is pending; confirm tracking survives and replacement diagnostics reach the continuing model.
5. Confirm pending, obsolete and unavailable coverage omits error totals rather than reporting zero; user-visible advisory output contains plain-text coverage/error summaries, not serialized analysis. Semantic-check blocks name the analysis phase and show performed syntax/compiler checks, affected project-instance coverage, comparable error deltas, bounded findings and omissions. Unknown comparisons do not appear as zero deltas; matching committed inputs identify candidate reuse without another compiler pass.
6. Arrange newer findings during a final response. Confirm a follow-up receives them within existing round/budget limits, the earlier response remains in history, and the round-limit case reports the advisory notification without another request. Pending work does not delay completion.
7. Repair introduced errors within the requested scope or explain a conflict with the request. Explicitly invoke authoritative build/test tools when verification is requested; edit-only completion starts no validation.

8. Introduce a selected compiler warning beside an error. Confirm severity is visible, warning repairs do not resolve errors, suppressed warnings stay hidden, and warnings promoted to errors count as errors. New warnings follow errors and precede unchanged warnings in bounded output.
9. Configure `limits:semantic:editAnalysis:excludedDiagnosticIds` with `CS0246` and a selected warning ID, restart, and repeat. Confirm excluded details and counts are absent from receipts, continuing-model feedback and semantic summaries; an unrelated finding remains visible, output is labeled reportable/filtered, and filtering alone does not imply truncation or repair. Explicit build still fails for the excluded nonsuppressible error.
10. Change warning selection and retention/presentation settings through ordinary configuration and restart. Verify output follows the captured settings without a second diagnostic pass or approval; empty warning selection retains errors, and invalid/unknown settings fail startup.

11. Enable qualified optional analyzers and introduce/repair a selected violation. Confirm independent analyzer coverage and producer identity in the receipt or next model boundary, without a build or extra approval. Exclude one selected ID and confirm its details and counts disappear while another remains. Pending analyzers must not hide completed compiler counts or delay final response completion; late current findings can reach the next turn.
12. Hold an analyzer at a test barrier with two workers. Confirm compiler feedback and an interactive query proceed, matching promotion preserves work, and rapid replacements discard stale results. A timed-out/faulted analyzer is unavailable until restart; noncooperative work retains its admission slot until actual exit. Change configuration/additional inputs and verify refreshed coverage or explicit omissions with unknown baseline origins.

**Verifies:** generation correctness, bounded coverage/cache ownership, advisory diagnostics and honest final acceptance.

## Scenario AL — Exact Authorization and Retired Configuration

1. With repository `alwaysTrustRepo` and no trusted ceiling or local consent, verify effective Review All. Select `/policy AlwaysTrustRepo` once; verify local consent survives restart and ordinary commits without another prompt, copied repository settings grant nothing, and `/policy ReviewAll` revokes automation. Explicit trusted restrictions still win, and `TrustSession` expires.
2. Load legacy planning approval, tranche and plan-only limit settings beside unrelated valid configuration.
3. Confirm writable known obsolete properties are migrated idempotently, read-only values are ignored with a bounded warning, and unrelated bytes/settings are preserved.
4. Confirm legacy planning trust grants no source-write authority and removed commands/tools cannot reactivate the old workflow.

**Verifies:** planning retirement, preserved mutation policy, narrow migration and unchanged trust boundaries.

## Scenario AN - Packaged Local Documentation Help Skill

1. Build every supported release payload. Confirm the manifest-bound `ThreadsmithDocs` bundle contains curated user, operator, authoring, architecture, testing, guardrail, license, and reference material, while implementation/feature plans and runtime state are absent.
2. Ask a natural Threadsmith help question. Confirm the ordinary request adds no docs-specific tool, may use the maintained `threadsmith-docs-help` package through `invoke_skill`, and returns a bounded answer with exact local path, heading, line, and snippet citations.
3. Open a repository with conflicting docs, prompts, skills, hooks, MCP content, and configuration. Confirm none replaces the application-owned docs root or widens the skill beyond `search` and `read_file`.
4. Disable `invoke_skill`, lower trust, enter an ineligible phase, remove the docs bundle, and ask an unanswered question. Confirm invocation is denied or reports an explicit bounded gap without affecting ordinary startup or inventing an answer.
5. Inspect the bundle manifest, skill/tool events, output, diagnostics, and support data. Confirm identities, counts, outcomes, omissions, and failure reasons are bounded and secret-free, without hidden reasoning, raw provider payloads, unbounded excerpts, or private citation paths.

**Verifies:** packaged documentation, maintained skill integrity and natural invocation, cited local answers, no global tool-schema growth, repository isolation, fail-closed authority, and bounded diagnostics.


---

## Cross-cutting note

Scenarios B, C, J, K, L, Q, R, S, T, U, V, W, X, Y, Z, AA, AK, and AL exercise the **Execution Turn & Concurrency Contract (§10.7)** and the **Semantic Confidence Levels (§13.x)** under load. Scenario M separately verifies that hook execution preserves the same turn and authority boundaries. These scenarios explicitly assert:
- Private staged candidates do not become current disk source before authorized application (Scenario B).
- Advisory origin classification reports unknown when comparable evidence is missing; authoritative build classification requires comparable full-semantic captures (Scenario C).
- Malformed-call corrective turns stop at the configured budget; advisory compiler findings do not consume that budget (Scenario C2).

---

## Scenario AM - Repository-Scoped Cross-Session Memory

1. Open a repository and explicitly save a concise note through the single `memories` tool and through manual remember. Verify the actual advertised schema contains required closed-enum `action` and optional nullable `id`, `text`, `memoryType`, `kind`, `concepts`, `expectedRevision`, and `confirmDistinctFrom`; invalid combinations/unknown fields fail without writes. Ordinary conversation, approval, mutation, rollback, failed run, new session, and restart create zero notes by themselves.
2. List/inspect through both terminal frontends and headless interfaces. Confirm stable IDs, current text, model/manual origin, creation/update time, inclusion count, last inclusion, and embedding identity/availability without vectors. Repeated list/inspect does not embed or record use. Retained `/memory` and `/memory list` open native Preferences, Situational, and Intelligence tabs with readable ID/origin/wrapped-text columns. Intelligence ownership overrides type; Ordinary ownership splits by preference/situational type. Tab navigation, scrolling, resizing, and full-ID display preserve complete note text. Up/Down selects entries on each tab; Enter/F4 opens the text editor and Delete removes the selected entry. The editor shares Composer text editing and clipboard controls, enables Save Changes only for changed text, and discards edits on Cancel, No Changes or Escape without confirmation. Successful mutations refresh the same tab; failed saves retain the draft.
3. Add a normalized duplicate, perform an unchanged update, target an unknown ID, and update to another entry's exact text. Confirm no eviction/recency/counter changes for no-ops; unknown/conflicting writes do not merge or delete notes. Meaningful update preserves ID, atomically replaces text/vector, advances revision, and resets usage.
4. Exercise the 2,000-character and complete 256-token boundaries. Oversize, truncated, failed, cancelled, or invalid embeddings leave previous content/FTS/usage/capacity unchanged; no accepted text is only partially embedded.
5. Retrieve exact identifiers, paraphrases, short follow-ups with active task intent, and unrelated requests. Verify every automatic situational candidate has a valid compatible vector with cosine strictly above its configured minimum before fusion, reranking, and limits. Below/equal scores, missing/invalid/incompatible embeddings, and lexical/fuzzy/concept-only matches must not reach the reranker. Above-threshold semantic-only matches qualify; eligible FTS5/BM25 evidence retains its RRF contribution. Return zero to three by default with stable ties and no usage/age/origin boosts. Stateless and disabled/denied-tool policy omit injection; sensitive and over-budget entries cannot bypass normal provider/context constraints.
6. Preview, submit, retry, resume, and continue tool rounds. Confirm only actual provider submission records usage, once per run/content revision; delayed receipts cannot increment updated/deleted content. Inspect branch selection versus final inclusion versus receipt outcome. Accounting failure does not cause provider retry.
7. Fill configured capacity and lower it. Confirm transactional deterministic eviction, seven-day recency protection when older candidates exist, decaying historical frequency, oldest-protected fallback, capacity-one safety, and duplicate retries without eviction. Manual and model notes receive the same policy.
8. Update/remove a note between tool rounds. Confirm the rebuilt next request omits obsolete memory blocks and rejects continuation retaining deleted current context. Existing historical messages remain unchanged.
9. Migrate a disposable legacy database. Verify an integrity-checked SQLite backup, import only active explicit manual provenance, drop automatic/inactive entries, preserve oversized manual text for inspection/explicit lexical search, reset usage, enforce capacity, and rebuild compatible vectors outside migration/write locks. Restart/resume/clone cannot resurrect dropped automatic facts.
10. In Prior mode, make embeddings unavailable or change their space. Confirm empty automatic situational recall when semantic scoring is unavailable, revision-fenced rebuild, and bounded diagnostics distinguishing unavailable scoring from threshold rejection and result limits. Readable standing preferences remain included; explicit search retains independent lexical discovery. Confirm failed SQLite search omits memory, and cancellation propagates. Inspect ignored local database storage, repository isolation, secret-free bounded diagnostics, supported model/native assets, and best-effort recall semantics.

11. Enable reconciliation with bounded candidate windows. For both memory types and both manual/model adds, return similar existing entries without insertion or eviction. Have the model consume the real tool response and issue an expected-revision update; verify the same ID contains the replacement. Confirm a distinct retry creates one separate note and leaves the existing note unchanged. Change/add candidates concurrently and verify fresh decisions or bounded conflict, never an unchecked commit.
12. Verify kind/concept round trips, Unicode bounds, omitted/null preservation, empty-list clearing, metadata-only vector reuse, concept cascade deletion and migration 12. Enable concept recall and reranking with bounded candidate and result windows; admitted native hints can discover a qualifying note on the next normal continuation, including across ordinary continuations. Denied/invalid calls add no hints; hint-only changes cannot evade operational duplicate suppression. New runs/children/repositories cannot inherit parent hints. Updated/deleted notes cannot survive as current retained context. No extra generative call is made.
13. Supply concepts on an add whose text discovery misses the existing note; verify concept-assisted reconciliation uses full proposed-text ranking and reserved slots. Exercise shared fuzzy lexical discovery for both recall and reconciliation: preserve exact matches/scores, bound additional terms, and count spelling alternatives once per original query term. Exercise exact concepts, a controlled typo, unrelated/noisy hints, incomplete scores and unavailable native assets. Verify negative as well as positive finite scores remain eligible after complete reranking and bounded reserved concept candidates, exact-only degradation, revision-aware cache refresh, normal context policy and final-dispatch receipts. Separately record held-out calibration and actual published native load/query evidence on every release RID; deterministic test scores do not establish production ranking quality.


14. Compare complete memory pairs for reconciliation through the verified local reranker at its 512-token limit. For recall, bound the question to current opening/closing sentences ahead of old task context, preserve the complete candidate memory, and expose original/used question tokens. Verify long instructions can recover semantically admitted concept-assisted candidates, but never concept-only candidates. Preserve canonical boundaries; reject remaining overflow and retain only semantically admitted hybrid recall with incomplete diagnostics. Incomplete reconciliation cannot insert or evict. Verify relevance at document tails beyond the former 256-token pair limit.
15. Enable intelligence concepts while ordinary concepts are disabled. Native hints must reach the next conversational request. Accumulate hints and change instructions; newly relevant memories can displace earlier selections. Inspect ordinary and intelligence failures separately from final prompt-budget omissions.
16. Search an exact mixed-case code name after a long prose prefix and with repeated case variants. The name must survive the term cap and contribute lexical evidence without weakening unrelated prose or fuzzy matches. It cannot independently admit automatic recall.
17. All ordinary/intelligence recall/reconciliation routes use baseline hybrid retrieval and optional cross-encoder ordering. Retired Scoring blocks are rejected with removal guidance. Verify mandatory semantic admission for automatic recall, independent exact/fuzzy lexical discovery for explicit search/reconciliation, and concept-only complete-reranking requirements only for those independent searches. Rejected automatic candidates consume no comparison/result slots. Threshold `1` admits no automatic situational candidates. Successful/degraded caches, retained selections, and disabled/failed reranking cannot restore rejected candidates; threshold changes refresh rankings while reusing query vectors. Incomplete search must not authorize reconciliation writes; standing preferences and exact duplicate handling remain independent.

**Verifies:** explicit operation authority, repository-local bounded SQLite/FTS/vector consistency, complete-input embedding validation, calibrated hybrid retrieval, final-dispatch accounting, deterministic eviction, migration/recovery, continuation correctness, and absence of automatic promotion.


---

## Scenario AN - Packaged Local Documentation Help Skill

1. Build each published release payload and installer fixture. Confirm the curated local documentation bundle contains user, operation, authoring, architecture, testing, guardrail, license, and reference docs selected by the manifest, and confirm no `docs/implementation-plans/**` file or generated/local runtime state is present.
2. Launch Threadsmith from the packaged payload with no repository open and ask a natural product-help question, such as how to compact context. Confirm the ordinary model request does not advertise any new docs-specific tool, but may invoke the maintained docs-help skill through the existing `invoke_skill` path when phase, trust, and tool policy allow it.
3. Ask questions about commands, configuration, skills, model providers, context, hooks, extension authoring, release packaging, and troubleshooting. Confirm the skill searches/reads only the packaged local docs root, returns bounded answers citing doc paths/headings/snippets, and states uncertainty when shipped docs do not answer.
4. Open a repository containing conflicting prompt appends, `.threadsmith` configuration, repo skills, hooks, MCP content, and documentation-like files. Confirm none can replace the packaged docs root, alter the maintained docs skill, widen tool policy, or override host/user/repository-work authority.
5. Disable `invoke_skill`, lower trust below the required level, enter an ineligible phase, remove/corrupt the packaged docs bundle, and exceed docs search/read/answer budgets. Confirm the model cannot use the skill, failures are bounded and actionable, and ordinary Threadsmith operation continues without fabricated documentation answers.
6. Inspect `/skills`, `/context inspect`, tool inventory, logs, events, telemetry, diagnostics, and support bundles. Confirm maintained skill identity, docs bundle version/path, search/read counts, citation counts, omissions, and failure reasons are bounded and secret-free, with no hidden reasoning, raw provider payloads, unbounded docs excerpts, or private runtime paths.
7. Run package validation, skill workflow, context/tool-advertisement, redaction, architecture, and release-gate tests. Confirm the docs-help feature does not change mutation, approval, process, network, MCP, hook, extension, or repository trust behavior.

**Verifies:** release packaging, maintained skill integrity/invocation, canonical tool/context governance, local documentation authority, repository trust boundaries, diagnostics/redaction, and natural Threadsmith documentation Q&A without always-advertised docs-specific tools.

---

## Scenario AO - Roslyn-Backed Task-Sufficient Code Exploration

1. Open a trusted multi-project C# repository containing overloaded symbols, interface and virtual dispatch, delegates, generated/linked documents, tests, prompt templates, JSON configuration, and project resource items. Confirm interactive/headless startup admits usable partial compilation after one deterministic project, publishes one initial completion, and later updates confidence while warming. Submit scoped and global questions immediately: scoped exploration prepares candidate dependencies and discloses exclusions; global absence requires complete coverage. Repeat at full confidence, with failed projects, shared parent/child sessions, rebind, cancellation, and an unloaded project. Manual refresh must attempt the complete graph before terminal publication.
2. Ask about one exact type, method, and repository-relative C# path. Repeat with short `Type.Member` and namespace-qualified names, overload signatures, duplicate type names, and path restrictions; confirm consistent identities, case-sensitive identifier boundaries, and explicit ambiguity. Confirm `code_explore` resolves every material ambiguity, returns grouped line-numbered source with stable semantic identities, file/range digests, workspace generation, confidence, completeness, selection reasons, and exact continuation targets without requiring a preliminary symbol lookup or rereading the returned source.
3. Ask how several named symbols connect. Confirm the result leads with a bounded compiler-proven call path, includes the relevant declaration bodies and call-site context, branches at interface/virtual implementations, marks delegate/dynamic/runtime boundaries honestly, preserves named anchor source when later expansion is incomplete, and summarizes callers plus direct/transitive dependent projects and tests without claiming whole-program certainty.
4. Ask an ordinary natural-language architecture or behavior question without supplying symbol IDs. Confirm deterministic identifier/path discovery resolves likely anchors, structurally connected production code outranks incidental word matches, pinned paths and explicitly named symbols remain first, and every included or omitted file has an inspectable reason.
5. Repeat with ambiguous common names, overloads, large files, generated code, test-focused questions, a large repository, tight model context, traversal/time/source limits, cancellation, semantic invalidation, and repository switching. Confirm bounded deterministic results, usable source allocation, explicit omissions, and no stale generation crossing.
6. Make an overlapping follow-up query. Confirm unchanged ranges already present in current model-visible context become precise back-references while freed budget covers new source. Edit one referenced file, compact or remove the prior result, and repeat; confirm current source is emitted again rather than hidden behind a stale pointer.
7. Ask about a C# flow whose response depends on a referenced prompt template, configuration file, additional document, or project resource. Confirm associated textual artifacts are repository-confined, bounded, relationship-labeled, optionally projected with current ranges/digests, and never executed or treated as semantic C# authority.
8. Disable or make semantic exploration unavailable, lower trust, deny a path, exceed a bound, cancel during each stage, and trigger malformed or unsupported input. Confirm controlled success-shaped empty/incomplete results where recovery is expected, classified failures where authority or integrity fails, flow/branch/blast evidence outside path policy is omitted, and safe fallback to granular semantic/text tools only when the result explicitly warrants it.
9. Inspect interactive/headless output, tool inventory, context inspection, events, telemetry, persistence, cache/stateful-continuation behavior, support bundles, and restored sessions. Confirm bounded provenance and metrics without source leakage, hidden reasoning, provider payloads, Roslyn objects, secrets, or unsafe cross-session deduplication.
10. Compare repeated fixed-task runs against the granular-tool baseline. Confirm equal or better answer correctness with fewer dependent rounds, fewer repeated/contained searches and overlapping reads, lower repeated model-visible source, and no regression in policy, approval, audit, cancellation, semantic confidence, or mutation/build/test authority.

11. Repeat matched questions with higher/lower/zero operational caps and adaptation enabled/disabled. Confirm the same effective settings reach main and child requests, reads, timeouts, structured output, Markdown and sanitized output; tighter hints and actual model capacity remain enforced. Verify that a small, unavailable, already-visible or empty section releases capacity/slots for other relevant source, short exact ranges remain available, and near-complete declarations finish only within enabled total/per-file allowances.
12. Start a headless repository request with a configurable semantic readiness watchdog. Confirm periodic waiting status, admission at `PartialCompilation`, distinct timeout and completed-insufficient-confidence diagnostics, an actionable retry setting, and cancellation without request submission.

**Verifies:** compiler-aware repository discovery, native tool policy, semantic generation and confidence, context/cache/session governance, source provenance, bounded flow and impact, natural-language structural retrieval, safe model-visible deduplication, associated textual artifacts, interactive/headless parity, and task-sufficient exploration without replacing granular tools or host authority.

---

## Scenario AP - Deployable Prompt Assets and Cached Loading

1. Build and publish Threadsmith for every supported runtime. Confirm each application output, staged payload, archive, and installer contains one flat, case-insensitively collision-free `prompts/` directory whose filenames agree exactly with the code-declared catalog and documented token contracts.
2. Start a deterministic provider capture with the shipped assets. Confirm system/phase/output context, provider instructions, built-in tool descriptions, corrections, skill procedure prompts, parent delegation descriptions/results, delegated-child policy/progress/steering, and `code_explore` guidance preserve their expected roles, order, wording, whitespace, schemas, and host decisions.
3. Stop the process; edit the main system prompt, one ordinary tool description, the `delegate_agents` description, one delegated-child policy or guidance asset, and the native Codex instruction; then restart. Confirm only the corresponding provider-visible content and honest capacity/identity totals change.
4. Edit those files again while Threadsmith remains running. Confirm active and later requests in that process continue using the immutable startup snapshot; restart and confirm the new content is then loaded.
5. Independently remove a required file; introduce invalid UTF-8, NUL, an unresolved/unknown/missing token, a case-only filename collision, an oversized file/catalog, traversal, and a link/reparse target. Confirm startup fails before provider, tool, delegation, skill, or repository activity and ordinary diagnostics expose no body or token value.
6. Expand the Codex instruction near and beyond a selected model's capacity. Confirm it is counted exactly before context admission, reduces lower-priority context while the request can still fit, and fails before network dispatch when fixed content plus tools and output reserve cannot fit.
7. Attempt to use edited assets to advertise or invoke a disabled tool, change a tool or result schema, approve/apply a mutation, widen repository/child trust or paths, let a child delegate, grant process/network/secret authority, change model/role/budgets, alter finding admission, or bypass validation. Confirm every compiled host boundary remains authoritative.
8. Compare ordinary startup/request logs with explicitly enabled raw-model logging. Confirm ordinary logs contain only bounded safe metadata, while the privileged raw log contains the complete provider-visible externalized content but no credentials, authorization headers, or host-only secrets.
9. Upgrade an installation containing local prompt experiments. Confirm the installer replaces the complete shipped defaults without merging local edits, documented backup/restore guidance is accurate, and an incomplete mixed-version catalog fails closed.

**Verifies:** complete cross-platform prompt deployment, exact default compatibility, eager immutable startup loading, deterministic bounded named-token rendering, provider-wire capacity, raw-log boundaries, authority isolation, safe failure, and replace-on-upgrade behavior.

---

## Scenario AQ - External Semantic Freshness and Request Admission

1. Open a disposable trusted multi-project C# repository, select its solution, and wait for compiler-backed semantic loading. With the composer empty, edit one loaded C# document outside Threadsmith and generate duplicate editor save notifications. Without pressing a key, focusing Threadsmith, or otherwise interacting with its console, confirm one settled background cycle prints `External changes detected; updating semantic model...` and one completion. Confirm the output lists the triggering repository-relative files (with an omitted-file count for bounded lists). A persistent animated refresh indicator with elapsed time stays visible until completion or failure, including while a draft is present, after `/new`, and when a child-agent pane is selected. Repeat with an unsent multiline draft; confirm output waits while the draft is nonempty, the draft remains exact, and deleting it back to empty releases the queued output without submission.
2. Query the edited symbol through symbol, reference, implementation, advanced semantic, and `code_explore` operations. Confirm all observe one new published generation and current source identity while unchanged project/document state remains reusable and the ordinary source save does not reopen the complete solution.
3. Hold an external edit in settling and refresh phases, then submit a model request. Confirm submission joins the same single-flight work and no run identity, cancellation state, budget, steering registration, conversation append, model request, or tool call exists before applied version reaches the latest settled dirty version.
4. Change a project/solution, props/targets, package/SDK/reference, analyzer configuration, or document membership input. Confirm one complete graph reload occurs, reaches usable current semantic readiness through the same frontier as startup, and warms remaining projects in the background; scoped semantic operations demand their required coverage. Repeat with create/delete/rename ambiguity and watcher error/lost notification; confirm bounded authoritative recovery never claims stale state is current. Build/restore/test without changing authoritative inputs, including during a code-review skill. Confirm generated source/editor-config output, restore artifacts, unregistered binaries and test results produce no semantic refresh lifecycle, admission block, or full-reload follow-up. After a manual full refresh, repeat to prove watcher roots and identities do not reintroduce build churn. A user-authored loaded additional or analyzer config under `obj`, and an explicitly registered reference, must remain authoritative. Edit, create, delete, and rename ordinary `.cypher`, Markdown, report, and JSON files both externally and through Threadsmith; confirm no semantic refresh or diagnostics. Register a JSON file as a compiler additional input and confirm its edits refresh. Report-only directories gain watcher coverage without compilation; subsequently adding C# source refreshes membership.
5. Deliver another relevant change while refresh preparation is in flight. Confirm the dirty version advances, late/obsolete publication is discarded or followed by one coalesced cycle, and waiters are released only after applied and dirty versions converge.
6. Apply an approved Threadsmith mutation while also producing an unrelated external edit. Confirm exact host-owned watcher echoes reuse the coordinator without an `External changes` message or duplicate refresh, while the overlapping unattributed edit remains external and cannot be hidden by broad suppression.
7. With the workspace clean, run `/semantic_refresh`. Confirm one full refresh is forced and awaited, completion reports duration and resulting confidence, and no model run, conversation message, budget, tool call, or model call is created. Invoke again during an incremental cycle and confirm repeated manual callers share one full follow-up.
8. Inject an infrastructure/currentness failure. Confirm bounded sanitized failure output leaves the workspace dirty and rejects a new model request before run allocation. Repair the condition and use a later change or `/semantic_refresh`; confirm successful recovery releases admission. Repeat with compiler diagnostics and confirm reduced semantic confidence completes rather than becoming infrastructure failure.
9. Rebind repositories and sessions, cancel one waiter, and shut down while work is active. Confirm obsolete monitor/results cannot publish into the new binding, waiter cancellation does not cancel shared work, shutdown remains bounded, and no source text, absolute changed paths, secret, watcher/Roslyn/MSBuild object, exception dump, or terminal type enters the public lifecycle.
10. Repeat submission and forced refresh through the headless surface. Confirm it uses the same command/coordinator and freshness invariant and returns the same structured refresh outcome without interactive prompting.

**Verifies:** repository/solution lifecycle and path policy, immutable Roslyn generations and semantic confidence, workspace-scoped monitoring/coalescing/stable identity, incremental versus full refresh classification, dirty/applied convergence, single-flight admission/manual/background coordination, exact host-mutation attribution, serialized draft-safe TUI lifecycle projection, headless parity, bounded cancellation/rebinding/recovery, and pre-`RunId` stale-state exclusion.

## Scenario AR — Default TUIKit with shared interaction authority

**Source:** Plan 100; ADR-52; MTP-257.

With the same scripted model and repository, exercise TUIKit and headless execution through ordinary chat; repository open/trust; session new/resume/clone; model/reasoning and theme changes; MCP/extensions/tools/skills/hooks management; policy choices; exact-diff apply/discard; advisory correction and final validation; context/source/Markdown output; usage; steering and cancellation. Assert identical host authority decisions and persistence outcomes where the entry points overlap.

TUIKit keeps a fixed bottom footer through runs, selectors, output, and resize; moves each committed ordinary entry into retained output exactly once while preserving its exact `current-user` context content; preserves exact drafts across prompt purposes; exposes complete option labels and safe links; bounds retained text/queues; and restores terminal state on all exits. Bare `--tui` and `--tui=tuikit` select TUIKit; `--tui=original` is rejected. MCP/authentication bypass the terminal backend. Package notices and SPDX include the exact TUIKit payload and supplemental font terms for every supported RID.

Interactive startup emits its first modal frame before configuration or service initialization. Configuration, persistence, providers, integrations, skill catalogs, repository opening, and semantic loading report monotonic elapsed durations and explicit outcomes on the same terminal. Concurrent skill refreshes publish only after both children finish. The original startup logo and tagline appear from the first frame; compact product branding remains visible when the full banner cannot fit. The logo, tips, active rows, and total startup time remain visible as completed history moves out of view. Required prompts work above the retained startup surface without leaking input. Fatal startup failures remain readable until Enter; Escape or Ctrl+C cancels without another acknowledgment, and terminal loss cannot strand a wait.

Record automated and physical-terminal evidence separately; unexecuted operator cases remain pending.

## Scenario AS - TUIKit Command Discovery Without Execution

1. With an empty focused ordinary composer, press F3 and search command names and descriptions. Navigate the fuzzy results and verify the selected command's usage. Accept it and confirm only its canonical name enters the draft; no host action or input submission occurs until a separate Enter.
2. Type a leading partial slash token. Verify prefix suggestions follow catalog order, navigation stays in the list, and Tab/Enter acceptance is one undoable edit. Escape dismisses only suggestions and neither cancels the read nor arms active-run cancellation.
3. Repeat with exact names, arguments, prose, multiline text, selections, secondary/steering prompts, other modals, transcript focus, and an undersized terminal. Verify no completion replaces ineligible text and hidden suggestions leave normal editor keys unchanged.
4. Cancel the palette, cancel its owning read, change prompt purpose, resize, paste, and switch themes. Verify exact draft restoration, stale-destination rejection, visible selection without color, correct Unicode cells, fixed activity/status rows, and clean terminal restoration.
5. Submit completed names, manually typed equivalents, and an unknown command. Verify identical shared command routing, frontend-local theme ownership, and local unknown-command rejection without model execution. A fixed command added to the shared catalog appears in both discovery views without command-specific frontend logic.

**Verifies:** reversible non-executing discovery, shared command authority, input-lifetime isolation, bounded retained rendering, and intentional TUIKit-only interaction behavior.

## Scenario AT — Native Anthropic Models and Signed Tool Continuations

1. Configure a trusted Anthropic descriptor and user-owned API-key reference. Inspect discovery status and select an eligible model. Confirm exact IDs retain stable profile GUIDs, excluded models report reasons, unrelated providers retain their defaults, and repository connection/credential overrides cannot activate privileged routes.
2. Refresh metadata and restart. Exercise fresh/stale cache, missing credentials, authentication rejection, bounded pagination, cancellation, and malformed responses. Confirm transient failure alone permits stale fallback and incomplete discovery never replaces a complete snapshot.
3. Run ordinary chat, multiple same-name tools across several rounds, an approved mutation proposal, a delegated child, and a model-assisted skill. Confirm native assistant block order, exact tool IDs/results, host approval and validation, and completion-gated execution.
4. Select reasoning effort and independently toggle summarized thinking display, including between tool continuations. Confirm disabled display preserves required signatures privately, switching does not reissue requests, and models without reasoning-off support retain a valid selectable default.
5. Exercise cancellation, malformed/oversized streams, incomplete messages, transient failures before output, and failures after partial output. Confirm bounded sanitized failure, one retry owner, no duplicate tool effects, and disposal of private continuation state.
6. Compare prepared capacity and native payloads containing strict tools, system blocks, replay, and cache breakpoints. Confirm requests that cannot fit fail before dispatch; reported input includes ordinary, cache-write, and cache-read tokens exactly once; output counters remain cumulative; missing usage and real cache misses remain explicit.
7. Inspect ordinary and privileged raw logs, durable events, hooks, checkpoints, restart/resume, and context output using seeded private canaries. Confirm no native signed/redacted replay payload or credentials escape the active loop. Restart retains ordinary completed conversation boundaries only.

**Verifies:** native protocol compatibility, trusted discovery, immutable selection, host-owned tools, independent effort/display controls, bounded private replay, conservative admission, honest caching/cost, transport lifetime, failure recovery, and interactive/headless parity.

## Scenario AU — TUIKit agent workspace

Submitting a new conversation turn closes stopped tabs for completed, cancelled, and discarded children. Failed tabs and queued or running children remain open. Closing the selected tab returns to MAIN without changing its draft. Local commands, active-run steering, and automatic intelligence refresh do not clear these tabs. Session history and child results remain available.

MAIN stays leftmost. New children appear immediately to its right, pushing older tabs toward right-side overflow without changing selection. Overflow arrows act on their last painted targets when membership changes before the next frame. Retention still evicts the oldest stopped views first.

Finished child tabs display `[stopped]` and an `x` close control. Clicking `x` closes only that finished view; closing the selected view returns to MAIN without losing its draft. MAIN and active children cannot be closed through this control. Late terminal corrections do not reopen closed tabs.

After required startup choices, the splash must paint before loading begins. Actual semantic startup steps have live monotonic timers; successful steps freeze their durations and use the success role, while failure/cancellation remain distinct. Reticulating Splines runs a random 500–1000 ms timer alongside loading without delaying readiness; its own duration freezes on completion. Snapshot capture and final monitoring/document reconciliation are visible, and the composer still waits for authoritative readiness. On small terminals, recent work and timers remain readable.

Follow [the agent workspace procedure](../operations/agent-workspace.md#verification-procedure). Confirm stable person/role labels and one-cell tab gaps, suffix collisions, targeted output/tool/status/counters, selected and unselected retirement, child input blocking, draft retention, centered modal isolation, immediate authoritative toggles, single theme selection, OAuth actions/cancellation, modal help columns, startup input discard and splash-only successful output, seven theme roles, semantic-refresh toasts, narrow layout/overflow, and queue/retention notices. Tool activities must appear before completion with independent timers; named child status rows update inside their originating delegation block and remain below its final timer without duplicates. MAIN’s active-turn hint is transient. Optional reasoning counts distinguish missing from zero and never add to output totals a second time; latest-request cache reporting remains independent. Repeat physical Windows and Unix cases and record evidence independently; automated headless success does not close those platform checks.

Each child transcript starts with sanitized instructions from its effective initial prepared request, in delivered section order, including expanded shared and individual context. The display observation retains at most 65,536 UTF-16 characters across labels and bodies and eight sections; larger content shows an explicit retention-omission notice without changing model input. A child that stops before preparation instead shows its frozen assignment and an explicit model-not-prepared explanation. Instructions precede response text, diagnostics, tool output, and terminal details. Concurrent children remain isolated; duplicate events, retries, tab changes, and resizing do not duplicate instructions, and stale generations cannot replace them. Literal quoted content uses existing selection, copy, retention, and omission behavior without active links or terminal controls. Historical sessions do not acquire reconstructed instructions.

## Scenario AV — Focused review skills

1. Invoke verified, enabled `Maintained:review@1.0.0` for current changes, a remote branch, explicit instructions and a PR URL. Natural language uses `inspect_skill`/`invoke_skill`; direct `/skills use` uses the same native procedure.
2. Confirm ordinary delegation to SecurityReviewer, TestReviewer, PerformanceReviewer, BugReviewer and ArchitectureReviewer, with normal configured models, tools, budgets and cancellation. There are no private reviewer procedures or bespoke host finding validators.
3. PR mode uses `pr_fetch` through normal policy with `kind:"diff"` for the complete lead review handoff. A URL-only call selects the enabled account using configured URL patterns, with adapter defaults covering all organizations and repositories. Overlapping matches request an explicit account; missing matches fail before acquisition. Separately ask for the PR's changed files with `kind:"inventory"` and confirm it returns every added, modified, removed and renamed file without requesting the diff. Confirm the review file list excludes unrelated base-only Terraform changes. For a review, acquire inventory and diff together in one `kind:"diff"` call before delegation, supply the acquired evidence to specialists, and confirm `pr_fetch` is absent from every child tool catalog. Keep omissions/failed coverage explicit. Failure must not substitute branch comparison or change the checkout.
4. Confirm inventory and diff calls use separate snapshots and return complete results without cursors. Repeated identical calls in one model execution receive corrective feedback, authorized cache reads perform no HTTP, explicit refresh replaces the snapshot, narrowed policy still denies access and owner cancellation cleans up. Repeat for GitHub and Bitbucket Cloud with fixture credentials and a manually authorized live account.
5. Confirm the existing Summary, Changes, Issues, Observations, Requirements coverage, Validation and coverage limits, Final recommendation and Disclaimer sections. Model synthesis is advisory; unverified findings and incomplete coverage must be identified.
6. Use ordinary `write_file` to save in an existing authorized `.inbox`, otherwise display the report. A save failure is disclosed with the report in the window. Resume uses normal package/policy revalidation and can rerun a failed procedure; it does not promise review-specific checkpoint or delivery-only recovery.

**Verifies:** ordinary skill/tool/delegation reuse, provider PR scope, cache ownership/refresh, policy and cancellation, honest coverage, and unchanged advisory report delivery under ADR-61.


## Scenario AW — Hierarchical Skill Management

1. Open `/skills` with maintained native packages, repository/user native packages, and Claude-style packages. Confirm a retained tree groups candidates first by format, then scope, without activating or enabling anything on open.
2. Navigate, collapse/expand, and filter groups. Verify one package and a filtered group from F3 Actions. Maintained integrity verification enables packages unless explicitly disabled; unsigned Claude verification alone does not authorize them.
3. Enable/disable leaves and filtered groups with Space. In a large mixed Claude group, confirm partial outcome counts and that the next Space disables every eligible member. Confirm Esc during a toggle batch stops after the current item finishes and preserves its published state. Confirm every package uses its ordinary exact-identity verification and policy checks, reflected immediately in its checkbox and status. Unrelated formats/scopes and filtered-out candidates remain unchanged.
4. Cancel verification, corrupt a package, revoke a digest, and change a selected catalog identity. Confirm honest current/failed status, no replacement authorization, and continued access to the manager. Esc preserves completed changes.
5. Use `/skills list`, `refresh`, `inspect`, `verify`, `enable`, `disable`, and existing workflow subcommands. Confirm their command contracts remain available.

**Verifies:** shared native/Claude authority, metadata-only discovery, exact package selection, maintained auto-enablement, repository-excluding policy, retained tree/action parity, filtering boundaries, cancellation, and command compatibility.

## Scenario AX — Ordered Context Usage Inspection

1. Prepare a primary-agent request with multiple appended prompts, applicable parent/child `AGENTS.md` files, eligible native/MCP tools, included memories, and conversation/evidence. Run `/context map`. Confirm a large retained modal uses native TUIKit charts to show actual prepared order within each request container, names individual instruction/append sources, and identifies separately transported fields without inventing a provider-internal ordering.
2. Scroll the flat stack to identify individual instruction/append files, tool definitions, messages, and tool results by safe labels and sizes in prepared order. Verify empty entries and parent totals are omitted, with no nesting or expansion controls. The fixed sidebar retains larger category groups, aggregates every occurrence, ranks the largest categories first, and shows total input, model window, percentage used, and category percentages of input. Scrolling does not change totals.
3. Compare the map with the primary context indicator for the same request. Continue through tool rounds, correction, and compaction, then reopen the map. Confirm newly included content is counted, replaced history is removed, and the request identity/model/estimate agree. Child and auxiliary compaction-generation calls do not replace the primary request being explained; cumulative usage continues to account for them.
4. Verify estimation basis and provider framing/replay contributions are identified without exposing private content. Excluded tools, memories, evidence, and archive-only conversation do not consume displayed input. A fresh or resumed session without detailed request metadata reports unavailable detail rather than zero or reconstructed context.
5. Keep the modal open while normal execution progresses. Confirm its captured rows remain stable, ordinary activity completes, and opening/navigation/closing performs no model call, tool execution, context assembly, instruction reload, memory retrieval, or configuration change. Resize and close it; preserve the draft, focus, and established interruption behavior.

6. Double-click the Context usage meter at the top-right of MAIN's output window. Confirm it invokes the same inspector as `/context map`, exactly once, including during active execution and with an unsent draft. Repeat on the label, bar, and numeric summary after resizing. Single clicks, other buttons, dragging, clicks outside the meter, a third click, or disabled application mouse capture do not open another inspector. Existing modal/startup ownership is respected; a child meter does not open unrelated MAIN accounting.

**Verifies:** faithful request attribution, actionable source sizes, complete additive accounting, primary-request correlation, native graphical presentation, shared command/gesture invocation, bounded read-only inspection, and frontend/execution compatibility.

---

## Scenario AY - Governed Jira Issue Reads

1. Configure trusted Jira Cloud accounts for a scoped API token and an unscoped API token using logical user-owned secret references. Confirm repository configuration can disable accounts or lower limits but cannot add, enable or rebind an account, endpoint mode, tenant, cloud ID, browse alias, email or credential reference.
2. Enable `jira` through ordinary outbound consent and read an authorized issue with `kind:"read"` using a key, a decorated standard `/browse/{key}` URL and an exact trusted custom-domain browse alias. Confirm the scoped account uses only `api.atlassian.com/ex/jira/{cloudId}`, the unscoped account uses only its configured `.atlassian.net` site, and aliases are never contacted.
3. Confirm one Get issue request selects only summary, description and updated fields without history updates, redirects, discovery, comments, attachments, media or linked-resource fetches. Verify requested/current key, ID, canonical site URL, timestamps, readable body and untrusted provenance.
4. Exercise null, empty, rich, unknown, malformed and large ADF descriptions. Confirm absent versus present state, deterministic readable text, explicit unsupported-content limitations, Unicode-safe partial bodies under body/runtime/sanitization bounds, and hard failure for malformed or transport-truncated JSON. No partial result is represented as complete and no continuation is invented.
5. Exercise invalid/numeric/future kinds, malformed keys, unsupported routes, lookalike hosts, provider mismatch, ambiguity, policy denial, authentication/authorization/not-found/throttling/provider failure, timeout and cancellation. Confirm applicable rejection precedes Secrets/HTTP, no endpoint fallback/probing occurs, and errors contain no credential, authorization header or raw response body.
6. Inspect main and delegated output. Confirm running and final activity identify `read`, issue key, selected account and outcome through the shared tool lifecycle without ticket summary/description content. Ask to show the ticket description and confirm the ordinary assistant response can use the returned body and disclose limitations without a second kind or fetch.
7. Rotate a token behind the same logical reference and perform a separately permitted read. Confirm request-local resolution uses the replacement according to provider refresh semantics. Run deterministic regression, prompt/package and architecture checks, then execute the live matrix in MTP-272 without storing real credentials or private issue text.

**Verifies:** trusted Jira account routing, scoped and unscoped API-token support, URL-first issue identification, bounded ADF evidence, common tool policy/Secrets/network/output/activity integration, requested description display, and absence of ticket mutation authority.

## Scenario AZ - Effective configuration preflight

1. Request a parent and selected child-role preflight; observe effective provider/profile, reasoning, selection authority, and compatibility fallback without a provider completion.
2. Assert a mismatched parent or child value and verify the request is not submitted. Unknown assertion fields and unavailable selections also fail closed.
3. Verify trusted role configuration overrides parent inheritance, while the parent report reflects persisted repository selection rather than a generic reasoning override.

**Verifies:** reproducible startup routing, shared selection authority, and pre-dispatch assertion failure.

## Scenario BB — Multimodal conversation and file artifacts

1. Configure text-only and Text/Image input models. Submit the same image to each; the capable model receives image content, while incompatible submission fails visibly without erasing the draft. Output capability is independent of input capability.
2. Describe or name a repository image. The agent locates candidates with ordinary exploration and loads the selected image through `read_file`; its next request includes the image with tool provenance and normal activity. Unsupported binary files and prohibited paths are rejected.
3. Paste a clipboard image, inspect/remove attachments, and submit both an image-only and a mixed text/image message. Output immediately shows "Attaching image ..." during capture/import; repeat image paste requests are ignored until it finishes, and success or failure permits another paste. Clipboard failure, stale capture, cancellation and limits preserve the draft and do not attach content to another session or prompt. `/quit` exits with pending or failed image attachments, releasing unsubmitted ownership without creating model work; other slash commands still require attachment removal.
4. Repeat image input across each supported provider. Confirm ordering, correlated tool results, truthful context accounting and image-aware cache identity. Resume/clone preserve authorized artifacts; model changes and unavailable bytes cannot silently remove required images. Children receive only assignment-admitted content.
5. Produce an image through an output-capable provider or deterministic provider fixture, then ask the model to save the artifact through `write_file`. The saved bytes match the validated artifact. Denied paths, overwrite refusal, malformed/partial output and cancellation produce no successful file or false completion claim.

6. Read a PDF containing selectable text, scanned pages and diagrams. The selected pages reach the model as ordinary image evidence with explicit coverage and continuation. Image/PDF completion shows original bytes read; text completion retains actual line ranges. Invalid PDF ranges, incompatible text options and encrypted/malformed files fail visibly.

7. Complete an eight-image turn, then submit another image or read one through a tool. Historical pixels yield oldest first before request validation, with explicit omission receipts and retained text/artifact IDs. Current attachments remain selected; count and byte limits still reject an oversized required request. With eight current attachments or a full current byte budget, image-returning tools provide explicit pixel-omission receipts and artifact metadata instead of aborting the run. Available capacity admits a subset of multipage results in order; child evidence retains admitted image references for rereads after compaction.

8. Configure image storage capacity and PDF render resolution. Admission honors the budget; removing unarchived attachments restores capacity while shared/archive ownership is preserved. Unowned bodies are reclaimed under quota pressure even with retention disabled. Failed multipage reads leave no invisible owned pages. Higher PDF resolution respects image dimension/pixel limits.

**Verifies:** shared conversation/tool execution, independently declared input/output capabilities, image provenance, bounded admission, recoverable composer input, scoped durable artifacts and exact-byte governed export. See MTP-279 for provider/platform verification and evidence limits.

## Scenario BA - Repository intelligence as memory

1. Start with intelligence disabled. Enable without onboarding and verify no exploration or collection. Explicitly onboard and re-onboard through ordinary execution; cancellation preserves prior assertions and ordinary preferences remain unchanged.
2. Recall ordinary and intelligence memories together with independent limits and shared context admission. Each partition uses its own strict semantic minimum; setting either minimum to `1` empties only that partition's automatic situational recall, not explicit search or standing preferences. Inspect actual content, categories and support warnings with memory output enabled and disabled. Dirty/unknown evidence remains advisory; subsequent requests reflect changed warnings and disable/fault eligibility.
3. Refresh affected assertions and discover new ones from changed paths. Verify only covered work through the collection checkpoint clears; later commits and edits remain pending. Exercise cross-partition same-text assertions and reconciliation without ordinary-memory mutation or eviction.
4. Enable commit refresh and create external standard-reflog commits, including linked worktrees. Observe one coalesced idle run; checkout/reset/reference maintenance do not refresh. Disable and verify monitoring/automatic inference stops while manual inspection and ordinary memories remain available.
5. Investigate architecture with current source and relevant Git history through read-only archeology. Surface apparent conflicts for user clarification rather than treating guidance as authority.

**Verifies:** shared ownership and execution, explicit activation, transactional collection, advisory provenance, independent category settings, commit/checkpoint ordering, complete inspection and safe rendering. See MTP-278 for the executable procedure and commit-detection limitations.

## Scenario MEMORY-ROUTING — On-demand intelligence and situational eligibility

1. Select on-demand intelligence with the master enabled and automatic recall false. Ordinary automatic context retains all required preferences and relevant situational memories; no intelligence search or injection occurs. Authorized `memories search` returns current-repository intelligence only.
2. Disable the master, remove collection, or fault monitoring. Explicit search distinguishes disabled, not-collected, and error outcomes and never initiates collection. Existing list and archeology permissions remain unchanged.
3. Compare Off and Shadow under identical inputs. Submitted memory text and ordering are identical. Enforce excludes tagged exact nonmatches before comparison allocation, retains untagged baseline candidates, and falls back without usable current-instruction provenance.
4. Steer or switch repositories; old-epoch tool batches cannot restore eligibility evidence. Initial rounds and new runs start without filtering hints. Matching tags cannot bypass relevance or complete-comparison checks.
5. Restore automatic recall and Off. Former routes return without rewriting memories or embeddings; onboarding publication preserves an explicit automatic-recall false value.

**Verifies:** Independent route controls, conservative concept eligibility, required preference compatibility, ownership isolation, and reversible settings. See MTP-MEMORY-ROUTING.

## Scenario REPO-TOOLS — Explicit repository investigation tools

1. Keep repository intelligence disabled and inspect Tools. Both repository tools remain visible with the shared disabled reason; neither appears in an actual model request. Enable without onboarding and verify the onboarding reason and absence of collection.
2. With effective intelligence and automatic recall off, use `repository_intelligence(query)` to inspect stored advisory guidance. Disable ordinary memories and verify explicit repository tools remain available. Confirm repository/ownership isolation, support freshness, output omissions and no embedding rebuild or memory writes.
3. Invoke `repository_archeology(question)` and observe one read-only Explorer child using real pipeline Git readers and intelligence query. Denied paths and tools remain denied; nested delegation, collection and mutations are rejected. Join exactly one correlated parent result with actual usage and evidence references.
4. Disable intelligence while that child is active. Observe terminal child cleanup before the feature gate releases, both Tools rows refresh, and a stale invocation rejects. Re-enable and run another permitted investigation without changing automatic recall or explicit denials.
5. Resume a legacy memory-search call and observe one `legacy_search_removed` result pointing to the new query tool; completed historical results remain readable.

## Scenario ASK-USER - Explicit terminal clarification

1. Ask a parent to resolve a material ambiguity. Observe one question modal after model streaming stops. No sibling tool runs in a mixed question batch and no model request occurs while unanswered.
2. Show the heading The Assistant Has a Question followed by one blank line. Choices include a harness-owned numbered Other; only selecting Other opens its text editor. No-choice questions open an editor directly. Arrows/numbers select; Enter submits. Escape/Cancel returns The user declined to answer and resumes once; no hidden pending state remains.
3. Cancel with F5 and inspect the correlated cancellation result. Cancel the run with Ctrl+C and confirm the modal closes and no continuation effects occur.
4. Opt in to the host bell; observe one cue per request, none on reopen. F10 mutes subsequent cues. Repository configuration cannot enable the cue.
5. Restart with a pending or accepted-but-undelivered question. Observe Interrupted history and no automatic replay. Children, headless callers, and a parent with live delegation cannot create a wait.

**Verifies:** Bounded explicit answers, shared modal ownership, resource release, cancellation, and interrupted recovery. See MTP-ASK-USER. Automated results do not establish physical terminal/audio behavior.

ASK-USER opt-in addendum: a fresh/default host omits ask_user from model advertisement and rejects forced invocation before persistence. Tools retains a disabled entry with shared Tools enablement guidance. The shared repository tool preference must be enabled, and ordinary trusted tool policy must independently allow it. Disabling restores normal uninterrupted model work.

## Scenario MAIN-STEERING — Main-conversation steering during delegation

1. Start two delegated children and submit multiline steering in MAIN with one Enter.
2. Confirm children continue through model and tool boundaries and complete without receiving steering text.
3. Confirm the parent receives the exact message once before its next model request, after joining the delegation.
4. Open steering with an empty draft and leave it pending while children complete; their progress stays visible. Dismiss or submit and confirm the parent resumes.
5. Race submission with run completion; text that cannot be admitted returns to the ordinary composer.

**Verifies:** parent-only steering, independent child progress, one-submission delivery, and preservation of undelivered drafts.

## Scenario PROMPT-OVERRIDES - Repository and Model Prompt Overrides

1. Start without overrides. Confirm every cataloged prompt uses the shipped bytes and no override directories or permission records are created.
2. Place sparse replacements under the user or application `repositories/<existing-repository-key>/prompts/<owning-project>/` root, optionally under `models/<stable-profile-guid>/`. Confirm independent precedence of user model, user all-model, application model, application all-model, and shipped defaults. No approval, activation setting, or Git tracking is required.
3. Use different models for the parent, concurrent children, skill procedures, fallback, and compaction. Confirm each actual request receives its own model's policy, descriptions, and applicable prose before capacity admission; profile display-name changes do not change folder identity. Tool implementations, schemas, policy, and authority remain unchanged.
4. Edit and remove files during a run. Confirm cached text stays stable until restart/repository reopen, old in-flight work retains its captured view, and new work uses the newly loaded files or fallback. Invalid or cancelled loading must not publish a partial binding.
5. Open another checkout, including one with the same leaf name at a different path. Confirm its existing permission-store key selects its own overrides. Checkout-local files, configuration redirects, and links inside managed override trees cannot supply replacements.
6. Supply invalid UTF-8, NUL, missing/unknown tokens, oversized content, and unknown files. Confirm selected invalid replacements fail with safe path-specific diagnostics, unknown entries do not expand the catalog, and ordinary lookup/model switching performs no filesystem reads. Shipped defaults remain independently required.

**Verifies:** Sparse per-file precedence, stable model identity, actual receiving-model binding, repository isolation, explicit reload, existing validation and authority, and unchanged default behavior. See MTP-PROMPT-OVERRIDES.

## Scenario SCRATCHPAD - Fixed repository transient storage

1. With `scratchpad.enabled` absent or false, observe no scratchpad capability or cleanup. Enable it and verify the sole location is `.threadsmith/.scratchpad` under the active repository.
2. Without a positive repository `.gitignore` rule, observe disabled access and a warning before startup cleanup. Add the rule and confirm activation; global excludes and negations do not satisfy the requirement.
3. Set legacy `scratchpad.path` to another directory and verify silent ignoring and preservation of that directory's contents, regardless of enablement.
4. Restart, start a new session, switch repositories, and shut down with disposable contents; confirm cleanup remains confined to each repository's fixed folder. Links at the folder or its ancestors never redirect creation or cleanup, and links inside it never delete their targets.
5. Confirm built-in listing/search/read/write and writer availability checks apply. Explicit scratchpad listings return paths relative to the scratchpad root, while ordinary repository listings omit its contents. Listing retains tool denials, containment, link checks, cancellation, and result limits. C# script files are writable only in the scratchpad; Python files are rejected. Execution retains its separate trust/tool/approval gates.
6. With scripting disabled, observe the instruction to ask the user to enable `csharp_script`. When enabled, read its packaged reference on demand, stream scratchpad or explicitly authorized inputs, and write results only in the scratchpad. External input folders survive session cleanup unchanged.
7. Reject repository transitions during active work; cancel and join tracked execution before shutdown cleanup.

**Verifies:** Fixed cleanup ownership, explicit opt-in, repository ignore coverage, lifecycle isolation, and bounded tool authority. See MTP-274.

## Scenario OPENROUTER — Governed manually configured provider

1. Configure a manual model using the compiled OpenRouter provider and a separate secret reference. Existing catalogs require no migration; requests use native stateless Responses input/output items.
2. Select it explicitly and exercise ordinary MAIN and delegated requests, including declared reasoning and tool continuations.
3. Hide reasoning display, cancel work, change model selection, and inspect normal logs and usage projections.

4. Configure ordered Azure and OpenAI entries in `upstreams`. Verify `order` and `only` contain that list, fallback is enabled, and reported identities from that list are accepted. One entry disables fallback. Reject invalid entries and repository changes to the permitted list. Verify replay items remain unchanged across a permitted identity change in fixtures; live failover is not required.
5. Exercise a provider rejection before output and after visible output. Verify safe explanatory text, codes, HTTP status, and request IDs reach normal diagnostics; transient errors use bounded retries without repeating committed output or tool effects.

**Verifies:** No automatic model discovery/default change; one governed execution lifecycle; exact private reasoning/tool continuation; no duplicated tool effects; private payloads excluded from diagnostics and persistence; reported charges distinguished from conservative estimates; declared capability, capacity and cancellation enforcement.

## Scenario CR-1 — Bounded completed-turn verification receipts

1. Run explicit native validation with and without source edits, then ask what was verified on a subsequent turn. Confirm one historical receipt preserves typed scope, authority, platform, result and source-state limits.
2. Run a check before a host edit and confirm it is earlier-baseline evidence; an intervening baseline change makes applicability indeterminate. External changes and prebuilt test binaries cannot establish final-source verification.
3. Fail or cancel consequential work and confirm already applied effects and completed checks remain historical facts. Routine answers and reads create no receipt.
4. Resume or clone the session and confirm receipt origin remains stable without replaying tools. Retry publication and confirm only one receipt exists for the run and version.
5. Exceed receipt capacity and confirm complete-entry reduction, explicit omission counts and the hard history-token bound. Governed-memory-only and Stateless retain their existing exclusions.

**Verifies:** truthful bounded historical verification, durable origin, idempotence and ordinary context governance.


## Scenario PROVIDER-ERRORS — Safe provider rejection details

1. Return a structured HTTP rejection and a native stream error from OpenAI-compatible, Anthropic, and Codex fixtures.
2. Include an explanatory message, a code or type, a request ID, and an active credential canary. Verify the explanation survives and the canary does not.
3. Inspect the existing parent, child, headless, and raw failure paths. Verify safe details remain visible. Check unreadable and oversized error bodies for a clear fallback and omission marker.

**Verifies:** useful provider errors through existing diagnostics, bounded reads, credential redaction, and unchanged retry and cancellation ownership.

## Scenario SC-FENCED-COPY-01 — Bordered fenced content

1. Show model answers with prose, JSON, YAML, XML, CSV, logs, Markdown, code, mixed text, unknown-type, and unlabeled fenced blocks in MAIN and child output. Confirm a standard bordered box for each block, with the type at the top left. An unlabeled block shows `text`. Invalid data and unrecognized labels receive the same treatment; no content validation is required.
2. Use a clipboard-capable terminal. Confirm Copy is in the top border near the right, separated from the corner by at least one border cell. Click it and compare the clipboard body with admitted source. Exclude fences, labels, borders, and display wrapping. Preserve body whitespace and line endings.
3. Repeat with multiple blocks, lists/quotes, long lines, Unicode, resize, scroll, and keyboard activation. Confirm the correct block is copied once and body selection still works.
4. Disable clipboard support. Confirm no active Copy control. Exercise empty content, policy limits, missing retained body, and backend failure. Confirm no truncated copy or false success. OSC 52 reports terminal dispatch rather than confirmed local clipboard acceptance.
5. Evict retained blocks, close a child view, and change sessions. Confirm stale controls cannot copy another block. Test small storage chunks and source-view controls. Headless output and source mode retain their existing raw-content behavior.

**Verifies:** Exact admitted body copy, capability-gated explicit user action, bounded retention, safe display, and one existing transcript/clipboard path.
