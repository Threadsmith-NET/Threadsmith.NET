# Semantic Refresh

The refresh inventory tracks evaluated NuGet assets and generated props and targets by project and target framework. Missing inputs retain their expected paths. Changes at those exact paths enter the ordinary graph refresh queue, including files beneath generated directories. A design-time load failure or missing required restore input limits compiler and analyzer coverage for affected projects and their dependents. A settled refresh re-evaluates those inputs and replaces the previous generation's health evidence.

Use `/workload_resolver status` to see the saved preference. `/workload_resolver disable` and `/workload_resolver enable` write the boolean `solution.workloadResolverEnabled` to the active repository’s `.threadsmith/config.json`. An absent setting inherits the SDK default. The choice applies when the semantic workspace next opens or fully reloads. Run `/semantic_refresh` to apply it immediately. Project-level refreshes inherit the open workspace’s properties. Restore, build and publish continue using their own MSBuild settings. Keep workload resolution enabled for repositories that need workload imports, such as Android or MAUI projects.

Threadsmith keeps the selected Roslyn workspace current when relevant repository files change outside the host. One workspace-scoped coordinator owns automatic background refresh, request admission, Threadsmith-owned mutation refresh, recovery, and explicit manual refresh.

## Automatic refresh

The repository monitor treats filesystem notifications as untrusted hints. It normalizes and confines candidate paths beneath the active repository, excludes prohibited paths, `.git`, `bin`, `obj`, Threadsmith state, reparse points, and known temporary files, and coalesces duplicate editor notifications during a short bounded settling window. Monitoring uses non-recursive directory scopes so excluded nested directories do not first consume a recursive operating-system notification buffer. Stable content identity removes timestamp-only and duplicate no-op notifications. A watcher error or notification-bound overflow rebuilds monitoring and triggers bounded recovery with a complete reload rather than declaring the workspace current.

An ordinary edit to an existing loaded C# document is eligible for incremental replacement. This includes an editor's atomic save when create/delete/rename hints settle to the same existing loaded path. The host reads the stable confined file, verifies its loaded document identity, builds one immutable replacement solution, and publishes one new semantic generation.

Adding a C# file to a project in an open solution can refresh just that project. Threadsmith uses MSBuild evaluation without running build targets to discover linked inputs, including conditional and wildcard imports. It also checks declarations for identifiable file dependencies, such as a literal `Exists` condition that changes compiler settings in a project that does not compile the added file. Only affected projects receive Roslyn design-time loads. Those loads use the open workspace's properties and project-reference identities. Independent loads can overlap up to the configured compilation worker limit; results are validated in project order. The scoped update publishes verified parse and compilation options together with source additions and simultaneous text edits.

If the affected set cannot be determined before loading (for example, because custom targets or opaque expressions can alter compiler inputs), Threadsmith records the reason at debug level and uses one shared graph load without speculative project loads. Broad membership changes, affected multi-target projects, and configuration or membership changes the scoped path cannot reconcile also use the shared loader. An unrelated multi-target project is not design-time loaded on the scoped path. Threadsmith verifies that its in-process MSBuild toolchain agrees with SDK selection for the workspace and the scoped projects. It records resolved import paths, XML identities, and identifiable literal `Exists` states for projects Roslyn opens, without walking metadata-only reference subtrees. A toolchain mismatch, new wildcard match, changed import, unverified baseline, or `Exists` change outside the added-source batch requires a graph load. The scoped path rechecks imports, existence states, and known local inputs, including generated imports under `obj` and the effective NuGet assets files. Conventional SDK projects outside the added path can reuse their verified import baseline without another evaluation. Shared declaration files are hashed once per verification phase. Scoped loads also check ignored generated inputs retained by the workspace, since an independent build can change them outside the selected output directories without a watcher notification. An unbounded output scope in a solution uses the shared graph loader before starting a scoped build. Retained documents' logical metadata, such as linked names and folders, is also verified. Committed edit diagnostics cover affected projects, their transitive dependents, and retained coverage from earlier edits.

Literal `Exists` operands in trusted package imports can refer to the package cache outside the checkout. Refresh verification records their existence without reading their contents or admitting them as repository documents; prohibited repository paths remain rejected. Simple property substitutions and known string operations with literal arguments do not force graph evaluation. Unrecognized functions and item-dependent expressions remain conservative.

When a source-addition batch requires the complete-load path, the evaluated graph is compared with the live workspace before publication. Matching projects keep their identities and existing Roslyn state when references, binary input stamps, document metadata, and all text outside the admitted batch remain consistent. Verified parse and compilation option changes are reconciled with the additions. Post-edit analysis then covers affected projects and dependents rather than restarting for the entire solution. An unexpected source or generated-input change, changed binary reference or file stamp, or incompatible project configuration uses normal graph replacement. The refresh remains reported as a full graph evaluation even when publication retains project state.

Ambiguous ownership, document removals, solution/project changes, build property/target changes, package, SDK, reference, analyzer/configuration, and uncertain changes use the existing complete-load path. Explicit manual refresh and recovery do not use source-addition reconciliation. A completed load with compiler diagnostics may publish reduced confidence; only infrastructure or currentness failure leaves the workspace dirty.

Incremental publication uses safe operation boundaries and immutable generations. An active run can observe its own committed generation without waiting for run completion. Admitted queries retain their snapshots; stale results are discarded. Host-write attribution prevents duplicate watcher reloads for the same proven edit.

`edit_source` analyzes the authorized candidate within a bounded allowance and applies independently of compiler findings. Matching candidate analysis is reused after commit. Owning and dependent project coverage continues through the existing compilation coordinator. Results identify their generation, partial/pending/complete coverage and omissions. Unchanged cached project findings are reused; bounded carry-forward coverage preserves earlier edit errors or reports omissions explicitly.

The shared input policy also filters exact edit candidates: unrelated endpoints run no diagnostics, preserve pending source analysis, and do not prevent promotion of a mixed source/report edit. A JSON file registered as a generator additional input is relevant; ordinary JSON is not.

Unresolved or deleted C# membership, project/reference/option changes and generator inputs use visible graph refresh rather than guessed inclusion. During graph replacement, the old applied analysis is obsolete but replacement feedback remains pending; a conversation poll retains delivery tracking until the verified replacement arrives. Replacement coverage conservatively includes evaluated projects and reports error origins as unknown across the graph change.

Feedback enters ordinary provider boundaries without rewriting delivered tool results. Pending, obsolete or unavailable coverage omits model-facing error totals; missing totals mean unknown. The output window shows plain-text advisory coverage/error summaries instead of serialized analysis. New feedback during a final response permits another model round within existing limits; the host does not wait for pending work. Explicit build/test results remain authoritative for the checks actually run, and response completion starts no validation.

## External edits: refresh or ignore

Threadsmith applies these rules after it confines a notification to the active repository and lets the file settle:

| External edit or signal | Treatment |
| --- | --- |
| Content change or atomic replacement of an existing C# document already loaded in the selected workspace | Incremental refresh when the settled path still exists and its document identity and project membership are exact; otherwise complete refresh. |
| Existing-on-disk `.cs` file absent from the loaded workspace | Project-scoped refresh for verified additions, including in open solutions. Broad or unresolved ownership and incompatible project changes use complete refresh. |
| Change to a loaded additional document or analyzer-config document | Complete refresh. |
| Change to a solution or project file, `.props`, `.targets`, `.ruleset`, `.editorconfig`, `.globalconfig`, `global.json`, `nuget.config`, `Directory.Packages.props`, or `Directory.Build.props` / `Directory.Build.targets` | Complete refresh. |
| Change to another inventoried semantic input, such as an analyzer or reference | Complete refresh, including explicitly registered references under normally excluded directories. |
| Edit, create, delete, or rename of an ordinary `.cypher`, Markdown, report, JSON, or other file outside compiler inputs | No semantic refresh or compiler diagnostics. |
| Create, delete, or rename of a directory | Maintain watcher coverage; refresh only when the directory contains catalogued or registered compiler inputs. |
| Watcher error or overflow while its directory remains available, or internal notification-bound overflow | Complete recovery refresh. |
| Native watcher error caused by a removed or moved directory | Reconcile directory lifecycle and rebuild monitoring; compile only when relevant descendants are affected. |
| An uncertain notification for a compiler input or the repository | Complete refresh, retaining the original attribution unless recovery was separately requested. Unrelated file notifications remain ignored. |
| A file that does not remain stable long enough to read | No workspace publication. The refresh fails, the workspace remains dirty, and a later stable notification or `/semantic_refresh` can retry. |

The following notifications do not start a refresh:

- duplicate editor notifications, timestamp-only touches, and writes whose stable content identity has not changed;
- changes beneath `.git`, `.threadsmith`, `.codegraph`, `.idea`, `.inbox`, `.vs`, `.vscode`, `artifacts`, `bin`, `node_modules`, `obj`, or `TestResults`;
- known editor temporary files: names beginning or ending with `~`, plus `.tmp`, `.swp`, and `.swo` files;
- paths outside the active repository, configured prohibited paths, and paths reached through a reparse point or symbolic link;
- all lifecycle changes to files outside the finite source/build catalog and evaluated compiler-input membership.

An explicitly loaded source, additional, analyzer-config document, or reference takes precedence over the normal directory exclusions. Known derived sources and MSBuild editor configuration remain excluded. This includes the Microsoft.Testing.Platform `SelfRegisteredExtensions.cs` and xUnit `XunitAutoGeneratedEntryPoint.cs` outputs under `obj`. Roslyn can still include them in the compilation it loads. Changes to their project and build configuration follow the normal refresh rules. Unregistered generated binaries remain ignored. Otherwise-relevant, non-excluded Threadsmith-owned writes follow the same refresh rules; host attribution does not bypass the relevance filter. Their watcher echoes join the same refresh work and are coalesced so they do not produce a second external-change announcement.

Before the initial load, the startup consistency snapshot reads repository graph-control files and possible repository-local binary inputs. Excluded directories are not traversed, and ignored temporary files are not captured. Threadsmith imposes no repository file-count, directory-depth, scan-entry, watcher-count, per-file size, or aggregate snapshot-size limit. Binary inputs are hashed through a stream without loading the entire file into memory. Candidate inputs are reconciled with the exact semantic inputs reported by the loaded workspace. Later edits, creates, deletes, and renames of uninventoried binaries remain unrelated-file no-ops.

For a successful externally attributed cycle, the interactive terminal prints exactly one start/completion pair:

```text
External changes detected; updating semantic model...
Semantic model updated (3 files, 240 ms).
```

Watcher-recovery cycles instead begin with `External changes require semantic recovery; updating semantic model...` and use the same single completion or actionable failure projection. Duration uses the ordinary operation-duration format. Reduced-confidence completion also names the resulting confidence. The serialized console owner writes these messages without clearing, submitting, or losing an active composer draft. Threadsmith-owned mutation echoes use the same coordinator but are not mislabeled as external and do not create duplicate mutation noise.

If a refresh switches from incremental to full mode, its existing activity updates before the full load starts. This does not produce a second start announcement.

File creation, deletion, or replacement inside an already watched directory reuses that watcher. Directory changes and watcher recovery still reconcile monitoring coverage. The completion count covers the inputs that required refresh work across the sequence.

Once a refresh has started, failures during preparation, no-op watcher restart, publication or final completion produce a terminal failure event through the same worker owner. Failure reporting does not repeat path-policy evaluation, so a path-matching exception cannot leave the activity running after the worker exits. The failure preserves recovery state and directs the user to `/semantic_refresh`.

Semantic work does not wait for Threadsmith to regain focus or for the composer to submit. External/recovery refresh events remain in MAIN and are also echoed by short-lived toasts below the agent header. Toasts neither take focus nor alter drafts or freshness admission. Focusing the window alone is not a semantic trigger. If the user submits while refresh is active, request admission still waits for the current semantic generation before creating a model run.

## Request admission

Every ordinary interactive or headless model request passes the same application freshness gate. If relevant changes are settling, refreshing, or awaiting controlled publication, submission waits for the shared work to converge before the host allocates a `RunId`, cancellation state, run budget, steering registration, conversation entry, model request, or tool activity. A change arriving during refresh advances the dirty version and causes a coalesced follow-up before waiters are released.

An asynchronous initialization failure is shown in the output with the failed stage and recovery guidance, rather than appearing only as unavailable semantic confidence.

Failure does not advance the applied version. The submitted request fails with bounded actionable detail and never reaches the model. Local non-model commands remain available for inspection and recovery.

## Manual refresh

In the interactive terminal, run:

```text
/semantic_refresh
```

The command forces one complete refresh even when the workspace is clean, waits for controlled publication, and reports file count, duration, and resulting confidence. It is handled locally: it creates no model run, conversation message, budget, or tool call. If an incremental refresh is already active, the command joins it and requests one shared complete follow-up. Repeated manual callers share that follow-up. Cancelling one waiter does not cancel shared work; repository rebind and application shutdown obsolete the owning refresh safely.

Headless hosts call `HeadlessShell.ForceSemanticRefreshAsync(sessionId, cancellationToken)` and receive the same `SemanticRefreshResult`. A repository and selected solution must already be bound; otherwise both surfaces return a clear error.

## Validation baseline recovery

A graph replacement can make the origins of source-edit diagnostics unknown. `/semantic_refresh` still refreshes the semantic workspace. It does not accept those diagnostics as a new baseline.

Use `/validation_recover` only when you want to accept the current compiler and analyzer diagnostics as a new baseline for future edits. The command shows a warning and asks for confirmation. **No** is the default. Select **Yes** to dispatch recovery. Cancel, No, and invalid arguments do not dispatch recovery.

Recovery performs a full semantic refresh, then runs fresh compiler checks across loaded project instances and enabled analyzer checks across loaded source documents. It blocks new run admission during those checks and refuses acceptance while model work is active. Recovery creates no model run. It reports whether the host could establish the baseline, with current analysis and its coverage limits when available. It does not fix or remove diagnostics. It cannot validate earlier edits, restore their diagnostic origins, or establish build or test results. A failed or incomplete recovery does not establish a new baseline; use the returned detail to decide the next action.

Acceptance requires complete, healthy, current, nontruncated checks within the existing origin-retention bounds: at most 32 loaded project instances (or the smaller configured compiler-cache bound), with at most 1,024 distinct fingerprints per project for each diagnostic producer. If discovery succeeds but no analyzers apply to a project, its documents are reported separately and do not prevent acceptance. Failed discovery, failed checks, or missing coverage still prevent acceptance. After acceptance, only edits made since the checkpoint contribute to carry-forward scope; the full checkpoint is not rechecked on every edit. These are diagnostic checkpoints, not whole-project analyzer validation. Resolve the reported limitation before retrying; increasing a reporting limit does not remove the project-origin capacity bound.

Headless hosts call `HeadlessShell.RecoverValidationBaselineAsync(sessionId, cancellationToken)` after they obtain explicit caller consent. It dispatches `RecoverValidationBaselineCommand` and returns `ValidationBaselineRecoveryResult`. Unlike the interactive command, the adapter does not show a confirmation prompt. The caller must explain and confirm the same acceptance before it calls this method.

## Recovery and safety

- Retry with `/semantic_refresh` after a transient load failure or watcher recovery.
- Reopen the repository when its root or selected solution moved.
- Treat reduced semantic confidence as an honest usable result when the command succeeds; inspect compilation diagnostics separately.
- Refresh configuration cannot disable monitoring, widen watcher roots, lower settling or notification-queue bounds, switch the already-bound solution, select arbitrary or escaping paths, grant read authority, or mark repository writes trusted. Repository `solution.path` may still remember the confined solution selected during normal repository opening.
- Normal lifecycle events contain identities, reason/mode, counts, versions, confidence, duration, and safe failure classification—never source text, raw changed paths, secrets, watcher objects, Roslyn/MSBuild objects, exception dumps, or terminal types.
