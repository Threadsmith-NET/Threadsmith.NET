# Configurable resource limits

Threadsmith-owned operational limits can be changed in configuration. Omitted values retain their defaults. This includes the formerly fixed conversation tool-call count, workspace baseline and mutation limits, file response windows, semantic search and inventory limits, validation and Git output, MCP transport bounds, memory retrieval, and TUI retention/rendering.

Use the tables below as a **merge reference**. Copy only the settings you want into `~/.threadsmith/config.json` or another eligible layer. The `config.example` beside the installed application shows common settings; it is not another automatically loaded configuration file. Settings and units are identical on Windows, Linux, and macOS.

## Optional cumulative execution budgets

Run quotas are disabled by default. Set a positive value to enable only that quota. Omitted values and zero disable it; negative values are rejected. Usage is still recorded when quotas are disabled.

| Setting | Unit | Default |
|---|---|---|
| `budget:tokens` | Cumulative tokens | Disabled |
| `budget:calls` | Calls | `0` (disabled) |
| `budget:wallClockSeconds` | Seconds | `0` (disabled) |
| `budget:cost` | Provider cost units | `0` (disabled) |

These quotas apply to one run, not the whole conversation. Wall-clock accounting includes model requests, tool execution, and waits for delegated work. For example, `--set:budget:wallClockSeconds=7200` explicitly enables a two-hour run limit. Remove that setting or set it to zero to disable the limit. Restart after changing configuration.

Ordinary sub-agents and native skills have no host execution deadline by default. Set `agents:delegation:childBudget:wallTime` for sub-agents or `skills:budget:wallTime` for skills in trusted configuration. Both accept a duration string such as `"00:10:00"`; omitting it or using `"00:00:00"` disables the host deadline. A skill package can still impose its own positive `budget.wallTime`. Caller cancellation, model context capacity, provider timeouts, and per-tool controls continue to apply independently.

## Scope and validation

Normal precedence is compiled defaults, machine, user, repository, session, CLI, then environment. For example, `--set:limits:workspace:maximumBaselineContentBytes=1073741824` configures a 1 GiB baseline. `THREADSMITH_limits__workspace__maximumBaselineContentBytes` is the equivalent environment key. **Trusted-only** groups below read machine/user/environment configuration; repository, session, and CLI values do not widen those policies. Web-fetch, prompt-append, and skill catalog, schema, discovery, and installer options may narrow their trusted ceilings. The LCS diff allocation threshold uses the trusted machine/user/environment ceiling; ordinary configuration can narrow it. Larger valid diffs use the existing linear fallback.

New typed limit groups reject unknown members and invalid values. Most new bounds require positive values; there is no arbitrary upper ceiling beyond the storage/runtime type. Exceptions are stated in the tables. Existing settings that support zero as disabled retain that behavior. Byte counts are bytes (KiB = 1,024; MiB = 1,048,576); character counts are .NET UTF-16 code units unless a setting explicitly says otherwise. Counts, milliseconds, and seconds are named accordingly. Related settings must remain consistent: a default cannot exceed its maximum, aggregate prompt budgets cannot be smaller than one file, and extension stability timeout cannot be shorter than its quiet interval.

Most settings are captured when the application starts: restart after editing them. Repository-memory settings retain their existing repository-rebind behavior. Increasing a limit changes resource admission or retained output; it does not grant filesystem, tool, network, or secret authority.

Numeric and downstream API boundaries still apply. Invalid values fail with configuration/argument errors rather than wrapping arithmetic or being silently clamped. `tools.runProcess.maxTimeoutSeconds` cannot exceed 4,294,967 whole seconds because .NET cancellation timers store unsigned 32-bit milliseconds. `model.http.connectTimeoutSeconds` accepts 0 (disabled) through 2,147,483 whole seconds because `SocketsHttpHandler` uses a signed 32-bit millisecond bound. MCP profile startup, request, and drain/kill timeouts must be positive and cannot exceed 4,294,967 whole seconds for the same .NET timer reason. MCP OAuth metadata and callback-line byte ceilings cannot exceed `Array.MaxLength`; readers allocate incrementally from actual input. These are representation limits, not repository admission policies. Defaults remain unchanged.

Large composer drafts with many separate graphemes can be slow in the current TUIKit grapheme splitter, which repeatedly scans preceding characters. Raising `tui.limits.maximumDraftBytes` changes admission but does not change that backend processing cost.

Shipped defaults preserve the previous fixed values except that registered tools' serialized result-byte defaults below 1 MiB are raised to 1 MiB. Lowering semantic traversal ceilings also lowers tool-owned request defaults; callers are not required to override hidden request fields. MCP management caps requested result counts at `mcp.limits.maximumCapabilities`, including its normal 256-item request default, without disabling connection or authentication operations. `execution.maxAgentDisplayFragmentCharacters` retains its 4,096 default and accepts values of at least two UTF-16 code units so a complete Unicode scalar can fit. Smaller values produce a configuration error. Skill dependency-cycle validation is iterative and introduces no graph-depth admission ceiling.

Web-search and web-fetch request timeouts must fit the .NET timer range: at most 4,294,967,294 milliseconds (4,294,967 whole seconds). Values above that range are rejected during configuration/provider construction, before a request starts. Their defaults remain 15 seconds.

Model/reasoning preference saves check the final serialized UTF-8 size against `repository.configurationBytes`; an oversized update leaves the previous file intact and reports that the session selection was not persisted.

## Tool runtime overrides

Registered tools use a default serialized result-byte limit of at least **1 MiB (1,048,576 bytes)**. The shared runtime policy raises smaller declarations for built-in, MCP, and extension tools, including dynamic replacements, while retaining declarations already at or above 1 MiB. Explicit global or per-tool runtime overrides and mandatory session ceilings can still impose smaller limits. This default floor does not enlarge tool-specific content/read windows, projection limits, worker output, or MCP transport bounds.

The `read_file` declared result-byte limit grows with `tools.readFile.maxContentBytes` and `maxLines`, reserving JSON-escaping overhead; the shared runtime policy raises its default 384 KiB declaration to a 1 MiB effective envelope. An explicit runtime override can still impose a smaller independent ceiling.

Every registered tool has a deadline, serialized result-byte limit, and source concurrency declaration. `tools.runtime.defaults` overrides those declarations; `tools.runtime.byTool` overrides matching fields for an exact registered tool ID (case-insensitive). Omitted fields retain the normalized declaration or global override. Dynamic MCP/extension registrations use the same policy and preserve replacement identity. IDs for unloaded dynamic tools can be configured before they register. Entries form an array with a `toolId` field so colon-qualified MCP IDs survive configuration binding; duplicate IDs are rejected.

```json
{
  "tools": {
    "runtime": {
      "defaults": { "timeoutMilliseconds": 120000 },
      "byTool": [
        { "toolId": "read_file", "maximumOutputBytes": 2097152 },
        { "toolId": "edit_source", "maximumOutputBytes": 65536 },
        { "toolId": "run_process", "NumberOfExactToolInvocationsPerTurn": 5 },
        { "toolId": "list_files", "NumberOfExactToolInvocationsPerTurn": 2 },
        { "toolId": "server:search", "timeoutMilliseconds": 90000, "maximumSourceConcurrency": 8 }
      ]
    },
    "readFile": { "defaultLines": 4000, "maxLines": 4000, "maxContentBytes": 262144 }
  }
}
```

`timeoutMilliseconds` accepts positive values or `-1` to disable the outer tool deadline. `maximumOutputBytes` and `maximumSourceConcurrency` must be positive. For built-ins, `maximumSourceConcurrency` limits concurrent calls to the same tool ID across callers; unrelated built-ins have independent allowances. MCP and extension tools retain a shared allowance per source. Batch wave limits and trust policy remain additional constraints.

`NumberOfExactToolInvocationsPerTurn` is a per-tool admission limit. Set it in `tools.runtime.byTool`, never in `tools.runtime.defaults` or `tools.config`. Omission retains the tool declaration. Zero permits one exact invocation and uses set membership without a numeric counter. A positive value permits that many total accepted invocations, including the first. Values must be integers from zero through `Int32.MaxValue`; negative, fractional, Boolean, empty, null, and out-of-range values fail before execution, including entries for unloaded tools.

Tools default to three total exact invocations per turn. `run_process` declares ten exact invocations per turn. `tools.runProcess.NumberOfExactToolInvocationsPerTurn` has the same default. The per-tool runtime override takes precedence. Mandatory machine constraints still apply; zero and one both permit one call when comparing ceilings. Use the existing trusted machine, user, user-owned repository-permission, or launch configuration sources. Repository configuration cannot increase the allowance. These settings bind at startup; restart after a change.

Exact identity uses the canonical tool ID and the caller's existing tracked argument string. Operational identity ignores concept hints where the tool declares them as hints. Each argument string has its own allowance. Admission records the complete valid batch before dispatch. Failed, denied, timed-out, or subsequently cancelled admitted calls consume allowance. Rejected calls and rejected batches do not. Identical siblings in one response are always invalid. No automatic retry occurs. Every admitted repeat passes normal policy, approval, cancellation, and activity handling.

Parent turns, child executions, and skill procedures retain independent histories. Model continuations and context summaries do not reset them; a new execution does. File reads, native validation, memories, and skill invocation use the shared default of three. Automatic-memory extraction is background host work, not a model tool call. Skill lifecycle deduplication still applies.

**Limits compose.** To enlarge a result, raise each relevant layer: source-file/read window, service/projection size, then tool serialization size. For MCP, profile request timeouts and response/frame/line limits also apply. For scripts, worker timeout/output and outer tool timeout/output are separate. Model context budgets remain independent; a large tool result can still require compaction. Truncation, existing fallback behavior, or an explicit failure applies at the enforcing layer.

`edit_source` defaults to **1 MiB serialized UTF-8 bytes** through the shared runtime policy. Configure it through `tools.runtime.byTool` as above. Limits below 1024 bytes reject the invocation before attempting an edit. Oversized receipts omit details rather than losing `Status`, `EffectId`, `MutationSetId`, or `DurableOutcomeRecorded`; `OutputTruncated` is explicit. Full receipts are eligible for completed-turn evidence recovery (1 MiB per capture, 4 MiB aggregate, up to eight captures). Retention limits can omit recovery; omitted diagnostics never imply successful validation. Sanitized output is bounded again.

The existing `limits.workspace.maximumMutations` default is **100**, enforced by the edit schema and host validation. Analyzer document-instance counts are not mutation counts: one file can be analyzed in several projects or target frameworks. Lowering this cap does not solve oversized diagnostic receipts.

## Settings and defaults

Each table gives fields beneath the named configuration section. Defaults below retain prior behavior unless noted. Implementation paths refer to files in a source checkout.

### `limits:workspace`

Ordinary configuration. Implementation: `src/Threadsmith.Core/OperationalLimits.cs`.

Mutation previews and cumulative diffs use a linear-space shortest-edit comparison. Comparison work is bounded independently of file length; a range that exhausts the budget falls back to exact delete/add output while sparse edits can retain unchanged lines in large files.

Baseline admission counts raw file bytes, not total process memory. Repository opening captures each eligible file once and shares that immutable content with the transactional workspace. Text is validated during capture and decoded and cached only when requested; inspecting every file can still retain both raw bytes and decoded strings (roughly three times the raw byte count for ASCII UTF-8), plus metadata and other subsystem allocations.

Published hashes identify the captured bytes. Registration adopts that capture without rereading disk; later external edits are detected by the ordinary staging and commit conflict checks. Metadata-only callers still read and verify files against their supplied hashes. Capture rejects lengths changed since byte admission instead of allocating beyond the admitted size.

| Field | Default | Purpose |
|---|---:|---|
| `maximumSdkConfigurationBytes` | `1048576` | Maximum global.json SDK metadata bytes. |
| `maximumBaselineContentBytes` | `268435456` | Maximum aggregate raw baseline content bytes; excludes decoded text and other memory overhead. |
| `maximumMutations` | `100` | Maximum mutations admitted in one batch. |
| `maximumMutationCharacters` | `4194304` | Maximum aggregate replacement/content characters in one batch. |
| `maximumRationaleCharacters` | `8192` | Maximum characters in the batch rationale. |
| `maximumDiffLinesForLcs` | `512` | Line-count scale whose square bounds shared diff comparison work. Ordinary configuration can only narrow the trusted machine/user/environment ceiling. A range that exhausts the budget uses exact delete/add output. |
| `maximumFinalDiffCharacters` | `4194304` | Maximum characters retained for one exact cumulative execution diff. Ordinary configuration can only narrow the trusted machine/user/environment ceiling. If the exact diff exceeds the bound, Threadsmith omits the final-diff artifact instead of publishing truncated evidence. |
| `maximumConcurrentConflictHashes` | `4` | Maximum concurrent hashes during conflict detection. |
| `maximumConcurrentBaselineHashes` | `8` | Maximum concurrent hashes during baseline capture. |
| `maximumBaselineStatusLines` | `1000` | Maximum Git status lines retained with a baseline. |
| `maximumProcessOutputCharacters` | `65536` | Maximum characters captured by repository lifecycle and worktree Git commands. |
| `maximumMutationMetadataItems` | `100` | Maximum affected projects, expected diagnostics, or expected tests. |
| `maximumMutationPathCharacters` | `1024` | Maximum characters in a mutation path. |
| `maximumMutationSymbolIdCharacters` | `4096` | Maximum related-symbol identifier characters. |
| `maximumValidationPolicyCharacters` | `256` | Maximum validation-policy name characters. |

### `limits:semantic`

Ordinary configuration. Implementation: `src/Threadsmith.Core/OperationalLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumConcurrentFileReads` | `4` | Maximum concurrent reads per semantic file snapshot or loaded-document pass. Positive integer; `1` reads sequentially. Captured at startup; restart after changes. Separate from baseline hashes and compiler workers; not a process-wide I/O limit. |
| `maximumFallbackEntries` | `50000` | Maximum fallback directory entries inspected. |
| `maximumFallbackFiles` | `10000` | Maximum fallback files inspected. |
| `maximumFallbackMatches` | `500` | Maximum fallback matches returned. |
| `maximumFallbackFileBytes` | `1048576` | Maximum fallback-search input file size in bytes. |
| `maximumInventoryProjects` | `2000` | Maximum projects returned by inventory. |
| `maximumInventoryXmlBytes` | `1048576` | Maximum project/import XML input bytes for inventory metadata. |
| `maximumGeneratedDocuments` | `100` | Maximum generated documents inspected. |
| `maximumGeneratedContentCharacters` | `16384` | Maximum generated document content characters. |
| `maximumTraversalDepth` | `8` | Maximum requested semantic traversal depth. |
| `maximumTraversalNodes` | `1000` | Maximum requested semantic traversal nodes. |
| `maximumTraversalEdges` | `5000` | Maximum requested semantic traversal edges. |
| `maximumTraversalTimeoutMilliseconds` | `60000` | Maximum requested traversal or pattern-search milliseconds. |
| `maximumPatternMatches` | `1000` | Maximum requested pattern-search matches. |
| `maximumPatternNameCharacters` | `256` | Maximum characters in a pattern predicate. |
| `maximumPatternPredicateValues` | `16` | Maximum pattern modifier or attribute values. |
| `maximumSymbolIdCharacters` | `2048` | Maximum symbol identifier characters. |
| `modelMaximumCallEdges` | `32` | Model-facing maximum call edges. |
| `modelMaximumCallSymbols` | `32` | Model-facing maximum call symbols. |
| `modelMaximumImpactItems` | `32` | Model-facing maximum impact items. |
| `modelMaximumPatternMatches` | `40` | Model-facing maximum pattern matches. |
| `modelMaximumGeneratedDocuments` | `12` | Model-facing maximum generated documents. |
| `modelMaximumGeneratedContentCharacters` | `4096` | Model-facing maximum generated content characters. |
| `modelMaximumOmissions` | `8` | Model-facing maximum omissions. |
| `maximumModelItemsPerProject` | `12` | Inventory maximum model items per project. |
| `maximumModelOmissions` | `20` | Inventory maximum model omissions. |
| `maximumModelProjects` | `25` | Inventory maximum model projects. |
| `maximumModelResultCharacters` | `131072` | Inventory maximum model result characters. |
| `maximumModelTargetFrameworks` | `12` | Inventory maximum model target frameworks. |

### `limits:semantic:editAnalysis`

These startup-captured settings govern the existing advisory edit analysis, across projects, target frameworks and sessions. Restart after changing them. The default warning IDs (`CS4014`, `CS8602`, `CS8604`, `CS8618`) highlight unawaited work and common nullable-reference mistakes. Effective project severity and suppression apply: a warning promoted to error is counted as an error. An empty `compilerWarningIds` list retains errors only. `excludedDiagnosticIds` defaults to `[]` (filter nothing), wins over warning selection and severity, and accepts complete IDs after trimming, case-insensitively. Duplicates collapse; empty/whitespace entries fail. Unknown IDs such as a future `CA2016` are permitted; wildcards have no special meaning.

Exclusions filter structured advisory output before bounded finding selection. Receipts, deferred model feedback and semantic summaries show only reportable findings and reportable counts, plus an output-filtered indicator. Filtering is distinct from truncation and incomplete coverage and never counts an excluded error as repaired. Zero reportable errors does not establish build success. Compiler execution and internal error evidence remain intact; explicit build/test logs, exit status and authoritative validation are unaffected. Analyzer execution remains separate.

| Setting | Default | Meaning |
|---|---|---|
| `compilerWarningIds` | `["CS4014", "CS8602", "CS8604", "CS8618"]` | Selected effective compiler warnings; empty disables warning inclusion. |
| `excludedDiagnosticIds` | `[]` | Exact globally excluded advisory diagnostic IDs; empty filters nothing. |
| `maximumRetainedDiagnostics` | `0` | Unlimited by default; a positive value explicitly caps retained findings per project and aggregate candidate. |
| `maximumReportedDiagnostics` | `0` | Unlimited by default; a positive value explicitly caps receipt/model findings. When both limits are positive, reporting must not exceed retention. |
| `maximumCachedProjects` | `0` | No configured cap on project origin/analyzer state or carried scope; a positive value caps both. Compiler diagnostic reuse has a separate finite bound below, including when this is zero. |
| `maximumOmissions` | `16` | Distinct omission descriptions. |
| `maximumDiagnosticMessageCharacters` | `384` | Message UTF-16 units. |
| `maximumDiagnosticPathCharacters` | `256` | Path UTF-16 units. |
| `maximumDiagnosticProjectCharacters` | `128` | Project name UTF-16 units. |
| `maximumDiagnosticFrameworkCharacters` | `64` | Framework name UTF-16 units. |
| `immediateObservationMilliseconds` | `500` | Semantic refresh allowance; zero returns without waiting. Candidate compiler and enabled analyzer checks use `preEditCheckWaitMilliseconds` independently. |
| `preEditCheckWaitMilliseconds` | `60000` | Maximum wait for candidate compiler and enabled analyzer checks before write intent. Expiry leaves the edit unapplied. Zero observes only completed work. Negative values are invalid. |
| `finalFeedbackWaitMilliseconds` | `60000` | Maximum wait for applied compiler and enabled analyzer feedback before model continuation and final completion. Use -1 to wait until completion or cancellation. Zero immediately reports outstanding coverage. |
| `candidateLifetimeMilliseconds` | `-1` | No automatic expiry; work ends on completion, supersession, retirement or cancellation. A positive value explicitly sets a lifetime. |
| `analyzers.enabled` | `true` | Enables project-provided automatic document analyzer feedback by default, independently of compiler completion. |
| `analyzers.diagnosticIds` | `[]` | Explicit performance-experiment selection only; ignored by automatic feedback, which uses project rules. |
| `analyzers.budgetMilliseconds` | `1000` | Explicit performance-experiment deadline only; automatic feedback has no analyzer time budget. |
| `analyzers.coldStartBudgetMilliseconds` | `10000` | Legacy compatibility setting; automatic feedback does not impose a first-use deadline. |
| `analyzers.maximumConcurrentOperations` | `1` | Physically running advisory operations, including abandoned work. Must not exceed compilation workers; when enabled, must leave at least one worker for other work. |
| `analyzers.concurrentAnalysis` | `false` | Roslyn internal concurrency. Keep false while existing outer compilation workers own admission; the explicit harness can compare true. |

Compiler diagnostic reuse has an additional optimization-only bound: at most 32 cached projects and 1,024 findings in each baseline/candidate evidence slot. Larger evidence is analyzed and reported normally but not cached. In-flight staging uses the same bounds and publishes only after all scoped work succeeds; old and staged generations can coexist until then. Positive `maximumCachedProjects` and `maximumRetainedDiagnostics` values can narrow retention further. Exceeding these optimization-only bounds causes recomputation, not reduced analysis coverage or diagnostic truncation. Initial compiler-origin metadata is retained independently of optional slots, but is also bounded to 32 projects with at most 1,024 distinct fingerprint counts per project (32,768 entries total); positive configured project limits narrow this further. Only complete origin maps are admitted. Successful publication updates recency and evicts only compiler-origin metadata, preserving analyzer state. Oversized maps and evicted maps are recomputed from a complete baseline only for projects without accepted edits. Once a project has accepted edits, unavailable original evidence produces `unknown` origin labels and an omission rather than rebasing current findings as initial. Before/after error comparison remains independent. Cached and staged origin generations can temporarily coexist within twice the retained entry bound. These bounds do not bound Roslyn, analyzer state, current-result projections, or total process memory.

Analyzer controls are captured at startup; restart after changes. Compiler and project-provided analyzer feedback are enabled by default. Disable analyzer feedback with `--set:limits:semantic:editAnalysis:analyzers:enabled=false` or `THREADSMITH_limits__semantic__editAnalysis__analyzers__enabled=false`. Automatic feedback runs each evaluated project's installed analyzers with its severities, suppressions, analyzer configuration and additional files. Host reporting exclusions still apply. Legacy diagnostic-ID and timing controls do not restrict automatic feedback. Whole-document results omit compilation-wide and other-file diagnostics; cancelled or failed work cannot establish a clean result.

Automatic analysis uses each evaluated project's analyzer references, including SDK and package analyzers and applicable suppressors, without a rule, implementation or version allowlist. An optional package's absence is not missing coverage. Empty analyzer sets are skipped. Failure is reported for that check; analyzers remain enabled for later edits. The existing candidate lifetime and cancellation still discard expired or superseded snapshots, but no analyzer deadline or failure quarantines identities until restart. Work uses the existing compiler coordinator and bounded physical admission. Matching writer promotion preserves pending work; superseded results are discarded.

In-process cancellation cannot terminate arbitrary analyzer code: abandoned work retains its advisory slot until actual execution exits, protecting remaining capacity without unlimited replacements. Pending admission remains bounded by the candidate lifetime. Compiler feedback remains independent, but final response completion waits for enabled analyzer checks as well as compiler checks through the existing feedback boundary before the next model request as well as final completion. Results arriving during the final answer must reach another ordinary model round before success is accepted. Repairs reset the wait for the new applied effect. Timeout, unavailable or stale evidence, incomplete coverage, and exhausted review rounds produce an unsuccessful run with a validation-incomplete reason; applied edits remain applied. Introduced errors and warnings also block success until repaired. Initial findings do not require unrelated cleanup; unknown-origin errors or warnings cannot be assumed pre-existing. Disabled analyzers are not pending checks. A still-current late result can reach the next turn through existing revision delivery. Analyzer status, document coverage, findings and producer identities remain separate from compiler totals. Shared diagnostic exclusions apply before analyzer retention and counts. Truncated or incompatible baselines produce unknown comparison counts/origins. Final completion checks structured coverage, including carried projects omitted by the scope limit, independently of whether a feedback revision was already delivered. Enabled analyzer checks retain earlier applied document paths in the existing semantic owner and recheck those documents against later snapshots, so editing another file cannot hide an earlier finding. Coverage remains scoped: these checks do not run or replace explicit builds and tests, and informational scope limitations are not treated as failed checks.

The initial uncached 2026-10-25 Windows experiment used SDK 10.0.403/Roslyn 5.9.0, the active solution, and an in-memory edit to `SemanticEngine.EditAnalysis.cs`. Six warm baseline/candidate comparisons per individual rule produced observed p95/max values of 1461 ms (CA2016), 1459 ms (CA2012), 1328 ms (VSTHRD002), and 1410 ms (VSTHRD100). The four-rule group also missed the target with one/two outer workers, overlapping exploration, and internal concurrency. All seven attempts with the actual 1000 ms budget cancelled without a successful comparison.

The follow-up reuses complete analyzer evidence in the existing bounded project evidence store when the immutable snapshot, document scope and analyzer policy match. Exact writer promotion permits candidate evidence to become the next baseline; changed inputs conservatively rerun. With two workers, six warm four-rule comparisons against a fixed source snapshot improved from a matched uncached median/max of 1377/1573 ms to 723/802 ms. All six reused the baseline; candidate analysis still executed. First use remained 4309 ms, and all seven unprimed attempts with the actual 1000 ms budget cancelled without seeding reuse. This demonstrates a warm-path improvement, not automatic-feedback qualification or a saved-edit latency guarantee. At that stage automatic execution remained unwired; the historical opt-in integration used a separate first-use allowance; current automatic feedback has no analyzer deadline.

A subsequent pre-promotion experiment compared compiler-first and concurrent submission through the existing queue, promoting each completed candidate before the next edit. Across twelve warm comment-only edits per mode, two-worker concurrency moved median analyzer availability from 3245 to 284 ms; seven-project compiler feedback remained near 3.1 seconds. An actual 1000 ms analyzer budget cancelled the cold attempt but completed all six later warm observations after the cold compiler pass finished. These results support earlier independent feedback for the measured workload, not qualification of substantive code edits or full save/model latency. Those explicit snapshot measurements rejected pending work at promotion. The automatic integration instead preserves matching candidate work through the existing promotion lifetime.

The 2026-10-26 Windows production-admission qualification used the same SDK, rule group, active solution and target file, with immediate candidate promotion and a competing full symbol query. All fourteen checkout observations completed: cold analyzer feedback took 4789/4775 ms; six warm observations per workload had median/max 386/415 ms for the original workload and 348/487 ms for alternating a method-body expression. Warm competing queries had median/max 424/441 and 419/510 ms. Compiler medians were 3686/3864 ms. A separate fixture alternated violations and repairs, observing 5/0 findings with a 39 ms warm analyzer maximum. These are small local samples, not cross-platform or end-to-end model guarantees; the checkout edits produced no selected findings. Those historical budgets no longer restrict automatic feedback. Functional barriers separately verify supersession, timeout, physical admission, independent compiler/query progress and exact promotion.

Compiler-feedback numeric defaults preserve existing retention, text and timing bounds; the analyzer warm observation budget uses the separately declared experiment target above. All numeric values are positive signed 32-bit integers except the immediate, pre-edit and final waits, which allow zero. No additional ID-count or ID-length ceiling applies. Incomplete or truncated comparison evidence does not produce measured new/resolved counts. Warning totals appear only when project coverage supports them.

The feedback wait applies once per applied edit before the next model request, so the model reviews completed compiler and enabled analyzer results before choosing builds or tests. It also covers results that become pending during the final answer. The existing `finalFeedbackWaitMilliseconds` setting controls both boundaries; zero disables waiting, and an explicit deadline reports incomplete validation without repeatedly waiting on the same effect. Repairs start a new wait. Batches that request code execution after `edit_source` are rejected before any sibling executes, requiring a model review boundary between the edit and execution. This includes native validation tools, `run_process`, and other tools declared to execute code; shell command text is not parsed to guess whether it builds or tests. Both waiting and timeout notices use the ordinary advisory feedback text role. The waiting notice is correlated with the edit activity and is suppressed if that activity has already completed in the transcript, including during replay. Finalized feedback uses the detailed `Consolidated Edit Feedback: finalized edit feedback` block with the existing finding/omission limits, committed generation, and an explicit candidate-reuse note when applicable; it does not display another compiler-operation duration. After timeout, the running host retains one latest feedback reference per session; a later turn can receive the completed result while that edit remains current. This reference does not survive a host restart, and a newer semantic edit replaces it. Waiting does not run builds or tests.

The host waits up to 60 seconds by default for candidate compiler and enabled analyzer tasks. Pending or obsolete pre-checks leave the edit unapplied. Zero observes only completed work. Exact syntax errors, introduced compiler errors and introduced selected warnings block admission. When origin is unknown, reported compiler findings remain conservative. Analyzer findings remain separately identified in feedback. Direct-edit admission compares diagnostics from the exact snapshots and has no separate baseline-ignore setting.

For a 60-second pre-edit window, merge into ordinary user or repository configuration and restart:

```json
{ "limits": { "semantic": { "editAnalysis": { "preEditCheckWaitMilliseconds": 60000 } } } }
```

For user-wide diagnostic defaults, merge into `~/.threadsmith/config.json`:

```json
{ "limits": { "semantic": { "editAnalysis": { "excludedDiagnosticIds": ["CS0246", "CS4014"] } } } }
```

For repository-specific preferences, the same structure goes in `<repo>/.threadsmith/config.json`, for example:

```json
{ "limits": { "semantic": { "editAnalysis": { "excludedDiagnosticIds": ["CS4014"] } } } }
```

These use the existing layered array semantics: trusted machine/user arrays replace lower trusted arrays; ordinary repository/session/CLI/environment indexed keys override matching indices and can retain lower-layer trailing indices. An empty array filters nothing when no lower indexed entries remain; it does not erase inherited indexed keys in ordinary merged layers. To remove inherited exclusions, change the defining layer. Configured warning lists replace the compiled warning defaults rather than appending to them.

CLI: `--set:limits:semantic:editAnalysis:excludedDiagnosticIds:0=CS0246`. Environment: `THREADSMITH_limits__semantic__editAnalysis__excludedDiagnosticIds__0=CS0246`. Further entries use indices `1`, `2`, etc.; environment takes final precedence. These are reporting preferences, not permission grants, and use the ordinary settings workflow.

### `limits:git`

Ordinary configuration. Implementation: `src/Threadsmith.Core/OperationalLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `timeoutMilliseconds` | `30000` | Maximum elapsed milliseconds per Git query. |
| `maximumCapturedCharacters` | `524288` | Maximum captured text-command characters; also the byte ceiling for raw Git blobs. Truncated UTF-8 blobs end at a complete scalar and retain their truncation flag. |
| `maximumCommits` | `500` | Maximum log commits returned. |
| `maximumBlameLines` | `500` | Maximum blame lines returned. |
| `maximumChangedPaths` | `500` | Maximum changed paths returned. |
| `maximumDiffEntries` | `200` | Maximum diff entries returned. |
| `maximumPatchCharacters` | `131072` | Maximum patch text characters. |
| `maximumShowCharacters` | `131072` | Maximum git-show text characters. |

### `limits:validation`

Ordinary configuration. Implementation: `src/Threadsmith.Core/OperationalLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumProjectXmlBytes` | `1048576` | Maximum test-project XML bytes. |
| `timeoutMilliseconds` | `120000` | Maximum elapsed milliseconds per validation operation. |
| `diagnosticPageSize` | `100` | Maximum diagnostic entries per page. |
| `maximumAdvisories` | `200` | Maximum advisories returned. |
| `maximumOutputCharacters` | `524288` | Maximum native-validation subprocess output characters. |
| `maximumDependencies` | `1000` | Maximum dependencies returned. |
| `maximumDiscoveredTests` | `500` | Maximum tests returned by discovery. |
| `maximumAssetsBytes` | `16777216` | Maximum project.assets.json input bytes. |
| `maximumBuildOutputCharacters` | `1048576` | Maximum build-executor captured output characters. |
| `maximumAdvisorySources` | `16` | Maximum configured advisory sources. |
| `maximumModelAdvisories` | `200` | Maximum Model Advisories in validation projections. |
| `maximumModelDependencies` | `100` | Maximum Model Dependencies in validation projections. |
| `maximumModelDiagnostics` | `100` | Maximum Model Diagnostics in validation projections. |
| `maximumModelTests` | `200` | Maximum Model Tests in validation projections. |
| `maximumModelOmissions` | `20` | Maximum Model Omissions in validation projections. |
| `maximumModelAttachments` | `10` | Maximum Model Attachments in validation projections. |
| `maximumModelLabelCharacters` | `64` | Maximum Model Label Characters in validation projections. |
| `maximumModelIdentifierCharacters` | `128` | Maximum Model Identifier Characters in validation projections. |
| `maximumModelNameCharacters` | `256` | Maximum Model Name Characters in validation projections. |
| `maximumModelSummaryCharacters` | `512` | Maximum Model Summary Characters in validation projections. |
| `maximumModelPathCharacters` | `1024` | Maximum Model Path Characters in validation projections. |
| `maximumModelMessageCharacters` | `2048` | Maximum Model Message Characters in validation projections. |
| `maximumModelOutputCharacters` | `16384` | Maximum Model Output Characters in validation projections. |



### `limits:process`

Ordinary configuration. Implementation: `src/Threadsmith.Core/OperationalLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumEnvironmentVariables` | `16` | Maximum child environment additions. |
| `maximumEnvironmentNameCharacters` | `128` | Maximum environment-variable name characters. |
| `maximumEnvironmentValueCharacters` | `16384` | Maximum environment-variable value characters. |
| `drainTimeoutMilliseconds` | `5000` | Deadline for draining a terminated child process in milliseconds. |

### `limits:policyStores`

Trusted configuration only (user, environment, or CLI); repository values do not control these user-wide approval and skill-policy stores. Lowering a repository setting must not invalidate or replace approvals belonging to other repositories. Implementation: `src/Threadsmith.Core/OperationalLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumApprovalEntries` | `4096` | Maximum persisted MCP tool approvals. |
| `maximumPolicyFileBytes` | `1048576` | Maximum MCP approval or skill trust-policy file bytes, enforced before replacing a file as well as during load. |
| `maximumSkillPolicyEntries` | `2048` | Maximum items per skill policy selector/package list; rejected updates preserve the previous policy. |
| `maximumSkillPolicyItemCharacters` | `1024` | Maximum skill policy item characters. |

### `tui:limits`

Ordinary configuration. Implementation: `src/Threadsmith.Interaction/Contracts/TuiResourceLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumBuildDiagnostics` | `20` | Positive maximum explicit build diagnostic lines; errors precede warnings and informational findings. Extra diagnostics and truncated capture are disclosed. Restart to apply. |
| `maximumEditAnalysisFindings` | `3` | Positive maximum advisory findings in each semantic completion. |
| `maximumEditAnalysisOmissions` | `4` | Positive maximum advisory omission lines in each semantic completion. |
| `maximumDraftBytes` | `1048576` | Maximum editable draft and pasted UTF-8 bytes. |
| `maximumUndoBytes` | `1048576` | Maximum retained undo text bytes. |
| `maximumUndoEntries` | `200` | Maximum retained undo operations. |
| `maximumHistoryBytes` | `1048576` | Maximum submitted history UTF-8 bytes per composer. |
| `maximumHistoryEntries` | `1000` | Maximum submitted entries per composer. |
| `clipboardTimeoutMilliseconds` | `2000` | Clipboard helper timeout across Windows, Linux, and macOS. |
| `maximumClipboardCopyBytes` | `65536` | Maximum UTF-8 bytes copied to the terminal clipboard, including full fenced-body actions. Admission is all-or-nothing; oversized bodies are not truncated. |
| `maximumToggleOptions` | `2048` | Maximum selectable entries in an enable/disable modal. |
| `maximumTranscriptBytes` | `524288` | Maximum retained source or projected text bytes per transcript. Fenced-body source ranges and retained frame metadata count toward the existing budgets; no separate copy store is allocated. Evicted or partly retained blocks cannot offer full copy. |
| `maximumTranscriptLines` | `1024` | Maximum retained logical transcript chunks. |
| `maximumTranscriptLineCharacters` | `16384` | Maximum characters per projected line chunk. |
| `maximumGlyphCacheRows` | `512` | Maximum cached glyph rows per transcript. |
| `maximumLinks` | `512` | Maximum links offered by the output link selector. |
| `maximumChildTranscriptBytes` | `4194304` | Aggregate child source and projected text bytes shared among agent tabs. |
| `maximumChildTranscriptLines` | `8192` | Aggregate projected child transcript chunks. |
| `maximumRetainedDelegations` | `64` | Maximum recently closed delegation records. |
| `maximumPendingAgentUpdates` | `256` | Maximum child output updates pending agent registration. |
| `maximumAgentProgressCharacters` | `240` | Maximum child progress summary characters. |
| `maximumFilterCharacters` | `256` | Maximum modal search/filter characters. |
| `maximumCommandTitleCharacters` | `512` | Maximum command palette title characters. |
| `maximumAgentNames` | `128` | Maximum configured names per role or shared list. |
| `maximumAgentNameCharacters` | `32` | Maximum normalized agent-name UTF-16 units. |
| `maximumThemes` | `32` | Maximum configured themes. |
| `maximumThemeNameCharacters` | `80` | Maximum theme display-name characters. |
| `maximumThemeUiCharacters` | `40` | Maximum theme spinner, marker, or separator characters. |
| `maximumTrackedRefreshStarts` | `128` | Maximum retained semantic-refresh start identities. |
| `maximumDisplayedDelegations` | `12` | Maximum delegation summaries displayed. |
| `maximumTrackedDelegations` | `64` | Maximum retained delegation status records. |
| `maximumToolInspectionCharacters` | `98304` | Maximum expanded tool or memory output characters. |

### `tui:limits:markdown`

Ordinary configuration. Implementation: `src/Threadsmith.Interaction/Markdown/MarkdownRenderingLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumSourceBytes` | `262144` | Maximum UTF-8 answer bytes parsed as Markdown; longer answers stream as escaped source. |
| `maximumNodes` | `10000` | Maximum parser and semantic nodes. |
| `maximumDepth` | `32` | Maximum semantic nesting depth, from 1 through 32. The recursive parser/validator/layout retain a host-owned stack-safety ceiling; deeper content uses escaped-source fallback. |
| `maximumListItems` | `1000` | Maximum items per list. |
| `maximumTableRows` | `200` | Maximum rows per table. |
| `maximumTableColumns` | `20` | Maximum columns per table. |
| `maximumCellCharacters` | `4096` | Maximum text characters per table cell. |
| `maximumCodeCharacters` | `131072` | Maximum code block characters. |
| `maximumLinkCharacters` | `2048` | Maximum link target characters. |
| `maximumLanguageCharacters` | `64` | Maximum code language identifier characters. |

### `mcp:limits`

Trusted machine/user/environment configuration. Implementation: `src/Threadsmith.Mcp/McpResourceLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumContentItems` | `64` | Maximum resource, prompt, or tool content blocks retained. |
| `maximumIdentityJsonDepth` | `16` | Maximum OAuth identity metadata JSON depth. |
| `maximumResourceLabelCharacters` | `1024` | Maximum resource label characters. |
| `maximumHeaderValueCharacters` | `8192` | Maximum configured HTTP header value characters. |
| `maximumArguments` | `32` | Maximum Arguments. |
| `maximumArgumentCharacters` | `16384` | Maximum Argument Characters. |
| `maximumCapabilities` | `256` | Maximum Capabilities. |
| `maximumFailureCharacters` | `1024` | Maximum Failure Characters. |
| `maximumProfiles` | `64` | Maximum Profiles. |
| `maximumRecentLatencySamples` | `32` | Maximum Recent Latency Samples. |
| `maximumCapabilitiesPerKind` | `256` | Maximum Capabilities Per Kind. |
| `maximumContentCharacters` | `262144` | Maximum Content Characters. |
| `maximumDescriptionCharacters` | `2048` | Maximum Description Characters. |
| `maximumIdentityCharacters` | `4096` | Maximum Identity Characters. |
| `maximumPromptArguments` | `32` | Maximum Prompt Arguments. |
| `maximumSchemaCharacters` | `65536` | Maximum Schema Characters. |
| `maximumResponseBytes` | `1048576` | Maximum Response Bytes. |
| `maximumLineBytes` | `1048576` | Maximum Line Bytes. |
| `maximumNameCharacters` | `256` | Maximum Name Characters. |
| `maximumArgumentNameCharacters` | `128` | Maximum Argument Name Characters. |
| `maximumArgumentDescriptionCharacters` | `1024` | Maximum prompt argument description characters, in transport mapping and inspection. |
| `maximumProfileIdCharacters` | `128` | Maximum Profile Id Characters. |
| `maximumCommandCharacters` | `4096` | Maximum Command Characters. |
| `maximumProfileArguments` | `64` | Maximum Profile Arguments. |
| `maximumProfileArgumentCharacters` | `8192` | Maximum Profile Argument Characters. |
| `maximumEnvironmentVariables` | `64` | Maximum Environment Variables. |
| `maximumEnvironmentValueCharacters` | `32768` | Maximum Environment Value Characters. |
| `maximumHeaders` | `64` | Maximum Headers. |
| `maximumSecretReferences` | `64` | Maximum Secret References. |
| `maximumSecretReferenceCharacters` | `512` | Maximum Secret Reference Characters. |
| `maximumScopes` | `64` | Maximum Scopes. |
| `maximumScopeCharacters` | `256` | Maximum Scope Characters. |
| `maximumClientIdCharacters` | `1024` | Maximum Client Id Characters. |
| `maximumStandardErrorLineCharacters` | `8192` | Maximum Standard Error Line Characters. |
| `maximumOAuthAuthorizationServers` | `4` | Maximum advertised OAuth authorization servers. |
| `maximumOAuthMetadataBytes` | `65536` | Maximum OAuth metadata or identity-response bytes; at most `Array.MaxLength`. |
| `maximumCallbackHeaderBytes` | `32768` | Maximum loopback OAuth request-header bytes. |
| `maximumCallbackHeaders` | `64` | Maximum loopback OAuth request headers. |
| `maximumCallbackLineBytes` | `8192` | Maximum loopback OAuth request-line bytes; at most `Array.MaxLength`. |

### `hooks:limits`

Trusted machine/user/environment configuration. Implementation: `src/Threadsmith.Hooks/HookResourceLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumHandlers` | `64` | Maximum configured hook handlers. |
| `maximumHookPoints` | `16` | Maximum declared points per handler. |
| `maximumAggregateTimeoutMilliseconds` | `120000` | Maximum sum of enabled hook timeouts including retries. |
| `maximumTargetCharacters` | `2048` | Maximum hook target characters. |
| `maximumIdCharacters` | `128` | Maximum handler identifier characters. |
| `maximumVersionCharacters` | `64` | Maximum version characters. |
| `maximumSecretReferences` | `16` | Maximum secret references per handler. |
| `maximumSecretReferenceCharacters` | `128` | Maximum secret reference characters. |
| `maximumFindings` | `32` | Maximum advice findings. |
| `maximumFindingCharacters` | `1024` | Maximum advice or failure explanation characters. |
| `maximumCodeCharacters` | `64` | Maximum failure/denial code characters. |
| `maximumPayloadEntries` | `32` | Maximum lifecycle metadata entries. |
| `maximumPayloadKeyCharacters` | `64` | Maximum lifecycle metadata key characters. |
| `maximumPayloadValueCharacters` | `2048` | Maximum lifecycle metadata value characters. |

### `secretResolution:limits`

Trusted machine/user/environment configuration. Implementation: `src/Threadsmith.Tools/SecretResourceLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumStoreBytes` | `65536` | Maximum bytes in a JSON secret store. |
| `maximumProperties` | `512` | Maximum total JSON secret-store properties. |
| `maximumJsonDepth` | `16` | Maximum JSON secret-store nesting depth. Validation is iterative so raising this does not consume the process call stack. |
| `maximumValueCharacters` | `65536` | Maximum resolved secret-value characters, for every provider. |
| `providerTimeoutMilliseconds` | `5000` | Default deadline for each secret-provider attempt. Explicit request deadlines must fit the runtime timer range (at most 4,294,967,294 ms). |

### `model:catalogLimits`

Trusted machine/user/environment configuration. Implementation: `src/Threadsmith.Models/ModelProviderConfiguration.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumFileBytes` | `1048576` | Maximum bytes accepted from one catalog file. |
| `maximumDepth` | `32` | Maximum JSON nesting depth. |
| `maximumProviders` | `32` | Maximum provider count. |
| `maximumModelsPerProvider` | `128` | Maximum models beneath one provider. |
| `maximumModels` | `512` | Maximum aggregate model count. |
| `maximumStringLength` | `4096` | Maximum length of any JSON string or property name. |
| `maximumPropertiesPerObject` | `128` | Maximum properties accepted in one JSON object. |

### `skills:catalogLimits`

Trusted machine/user/environment ceilings; repository settings may narrow them. Implementation: `src/Threadsmith.Skills/SkillCatalog.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumManifestBytes` | `262144` | Maximum manifest bytes. |
| `maximumPackages` | `512` | Maximum packages across all sources. |
| `maximumAssetsPerPackage` | `64` | Maximum assets declared by one package. |
| `maximumAssetBytes` | `4194304` | Maximum bytes in one declared asset. |
| `maximumTextCharacters` | `4096` | Maximum metadata text length. |
| `maximumRequiredTools` | `64` | Maximum required or optional tools. |
| `maximumContractVersions` | `128` | Maximum required tool contracts. |
| `maximumApprovalCategories` | `32` | Maximum approval disclosures. |
| `maximumWorkloads` | `16` | Maximum model workloads. |
| `maximumModelProfiles` | `128` | Maximum allowed or denied profiles. |
| `maximumIdentifierCharacters` | `128` | Maximum requirement identifiers. |
| `maximumVersionCharacters` | `64` | Maximum contract version or workload-name characters. |
| `maximumPathCharacters` | `512` | Maximum package-relative asset path characters. |

### `skills:schemaLimits`

Trusted machine/user/environment ceilings; repository settings may narrow them. Implementation: `src/Threadsmith.Skills/BoundedJsonSchema.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumSchemaBytes` | `131072` | Maximum schema bytes. |
| `maximumValueBytes` | `1048576` | Maximum value bytes. |
| `maximumDepth` | `16` | Maximum schema/value depth; values above the original 64-level recursive-validation ceiling are rejected to prevent stack overflow. |
| `maximumProperties` | `256` | Maximum object properties across a schema. |
| `maximumArrayItems` | `1024` | Maximum array items. |
| `maximumPropertyNameCharacters` | `128` | Maximum schema property-name characters. |
| `maximumEnumValues` | `256` | Maximum enum members. |
| `maximumMetadataCharacters` | `4096` | Maximum schema title/description characters. |

### `skills:claudeLimits`

Trusted machine/user/environment ceilings; repository settings may narrow them. Implementation: `src/Threadsmith.Skills/ClaudeSkillCompatibilityCatalog.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumRoots` | `16` | Maximum configured roots. |
| `maximumCandidates` | `256` | Maximum candidates. |
| `maximumFrontmatterBytes` | `32768` | Maximum frontmatter bytes read during discovery. |
| `maximumInstructionBytes` | `262144` | Maximum SKILL.md bytes loaded on activation. |
| `maximumFiles` | `64` | Maximum files eligible for one immutable snapshot. |
| `maximumAggregateBytes` | `1048576` | Maximum aggregate eligible bytes. |

### `skills:installerLimits`

Trusted machine/user/environment ceilings; repository settings may narrow them. Implementation: `src/Threadsmith.Skills/SkillPackageSecurity.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumArchiveBytes` | `16777216` | Maximum archive bytes. |
| `maximumExtractedBytes` | `67108864` | Maximum extracted bytes. |
| `maximumFiles` | `256` | Maximum archive entries. |

### `skills:runtimeLimits`

Trusted machine/user/environment configuration. Implementation: `src/Threadsmith.Skills/SkillRuntimeLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumInputCharacters` | `1048576` | Maximum invocation input JSON characters. |
| `maximumSelectorCharacters` | `1024` | Maximum invocation selector characters. |
| `maximumModelOutputCharacters` | `1048576` | Maximum accumulated model procedure output characters. |
| `inspectSkillTimeoutSeconds` | `60` | Maximum `inspect_skill` tool runtime in seconds. |
| `workflowDisposeTimeoutSeconds` | `30` | Maximum skill workflow disposal wait in seconds. |

The former `skills:runtimeLimits:invokeSkillTimeoutSeconds` setting was removed. Remove it from trusted configuration. To retain an execution deadline, set `skills:budget:wallTime` instead (for example, `1200` seconds becomes `"00:20:00"`). The workflow limit applies to both direct and model-driven invocations; `invoke_skill` adds no dedicated deadline.

### `tools:config:memories`

Ordinary note settings support repository rebinding. Binding: `src/Threadsmith.Tools/RepositoryMemoryConfiguration.cs`. Ordinary recall and reconciliation use independent blocks with shared search mechanics; see [memory operations](conversation-context.md#reconciliation-and-concept-recall). `AutomaticMemory` settings come only from trusted machine/user/environment configuration, not repository or repository-owned session overrides. Automatic history has separate retention and result limits, with no reconciliation or ordinary storage-capacity limit. See [automatic memory](conversation-context.md#automatic-memory) for the complete configuration.

Use the nested configuration paths in this table. The parser maps them to runtime options; for example, `Recall:MaximumResults` maps to `RepositoryMemoryOptions.MaxRepoMemoriesInContext`, and `AutomaticMemory:Recall:Concepts:Enabled` maps to `AutomaticMemory.Recall.ConceptRecallEnabled`. The sample test uses this trusted parser, compares the complete result with compiled defaults, and checks that each sample leaf rejects an invalid scalar value. Other typed sample sections keep strict unknown-property binding.

| Field | Default | Purpose |
|---|---:|---|
| `MaxNumberOfRepoMemories` | `20` | Ordinary memory storage capacity, including standing preferences. |
| `AutomaticMemory:Enabled` | `false` | Trusted activation for extraction and recall; cleanup remains active when disabled. |
| `AutomaticMemory:RetentionDays` | `14` | Positive whole rolling days from original turn completion, across sessions. |
| `AutomaticMemory:MaximumSummaryTokens` | `192` | Complete encoder input limit, including boundaries; 1–256. |
| `AutomaticMemory:TimeoutSeconds` | `60` | Background processing deadline; 1–3600 seconds. |
| `AutomaticMemory:DisplayWhenIdle` | `true` | Permit full summary output when idle. TUIKit evaluation and recording toasts are independent of this setting. |
| `AutomaticMemory:Recall:MaximumResults` | `5` | Independent history context limit; zero disables recall, not extraction. |
| `AutomaticMemory:Recall:SemanticMinimum` | `0.47` | Strict finite cosine minimum in `[-1,1]`. |
| `AutomaticMemory:Recall:RerankerEnabled` | `false` | Optional cross-encoder scoring within the recent window; recall slots still go to the newest qualified summaries. |
| `AutomaticMemory:Recall:RerankerCandidateLimit` | `32` | Positive window over newest qualified candidates. |
| `AutomaticMemory:Recall:Concepts:Enabled` / `CandidateLimit` | `true` / `16` | Shared concept controls; no semantic bypass. |
| `AutomaticMemory:Recall:Fuzzy:Enabled` / `MaximumDistance` | `false` / `1` | Shared text/concept spelling controls. |
| `AutomaticMemory:Recall:Lexical:MaximumExpansionsPerTerm` / `MaximumExpansions` | `3` / `16` | Shared lexical expansion bounds. |
| `standingPreferenceWarningThreshold` | `3` | Warning threshold for committed standing preferences. |
| `MaximumTextCharacters` | `2000` | Complete sanitized memory text limit. |
| `MaximumQueryTerms` | `32` | Shared lexical query-term bound. |
| `MaximumCacheEntries` | `64` | Bound for each retrieval cache. |
| `MaximumDiagnostics` | `64` | Retained search diagnostics. |
| `MaximumListBytes` | `49152` | Serialized entry limit for memory responses. |
| `Recall:MaximumResults` | `3` | Situational context admissions; zero disables situational recall. |
| `Recall:MaximumQueryCharacters` | `8000` | Conversational retrieval query bound. |
| `Recall:SemanticMinimum` / `Reconciliation:SemanticMinimum` | `0.47` | Mandatory strict cosine admission for automatic recall; independent semantic discovery threshold for reconciliation. Finite `[-1,1]`. |
| `Recall:RerankerEnabled` | `false` | Optional recall reranking. |
| `Reconciliation:Enabled` | `false` | Checks manual/model adds against both memory types. |
| `Reconciliation:RerankerEnabled` | `true` | Required while reconciliation is enabled. |
| `Recall:RerankerCandidateLimit` / `Reconciliation:RerankerCandidateLimit` | `8` / `20` | Independent positive hybrid comparison windows. |
| `Recall:Concepts:Enabled` / `Reconciliation:Concepts:Enabled` | `false` / `true` | Independent concept discovery switches. |
| `Recall:Concepts:CandidateLimit` / `Reconciliation:Concepts:CandidateLimit` | `4` | Reserved concept-only slots for explicit search/reconciliation; cannot bypass automatic semantic admission. |
| `Recall:Fuzzy:Enabled` / `Reconciliation:Fuzzy:Enabled` | `false` | One policy for both text and concept spelling alternatives per scenario. |
| `Recall:Fuzzy:MaximumDistance` / `Reconciliation:Fuzzy:MaximumDistance` | `1` | Native weighted edit-cost bound. |
| `Recall:Lexical:MaximumExpansionsPerTerm` / `Reconciliation:Lexical:MaximumExpansionsPerTerm` | `3` | One to three text alternatives per unmatched term. |
| `Recall:Lexical:MaximumExpansions` / `Reconciliation:Lexical:MaximumExpansions` | `16` | Total additional text terms per query. |

Reconciliation requires `MaximumListBytes` of at least 24 KiB; tool output caps serialized entries at 48 KiB. Concepts accept at most eight inputs per note/tool call, each at most 48 Unicode scalar values after normalization. Active runs retain at most 64 distinct hints. These are code-owned bounds. Cross-encoder scores only order discovered candidates; no absolute score cutoff exists. Production ranking-quality evaluation remains separate from feature configuration.

### `tools:runtime:presentation`

Ordinary configuration. Implementation: `src/Threadsmith.Tools/ToolRuntimeOptions.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumActivityDetailCharacters` | `240` | Maximum compact tool activity characters. |
| `maximumTransientActivityDetailCharacters` | `8192` | Maximum transient activity-detail characters. |
| `maximumPreflightReasonCharacters` | `512` | Maximum preflight diagnostic characters. |

### `context:promptAppends:limits`

Trusted machine/user/environment ceilings; repository settings may narrow them. The effective per-file bound also cannot exceed the aggregate bound. Implementation: `src/Threadsmith.Context/PromptAppendLoader.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumFileBytes` | `32768` | Maximum bytes per prompt append file. |
| `maximumTotalBytes` | `65536` | Maximum aggregate prompt append bytes. |

### `context:instructions:limits`

Ordinary configuration. Implementation: `src/Threadsmith.Context/RepositoryInstructionResolver.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumDepth` | `32` | Maximum hierarchical instruction discovery depth. |
| `maximumFiles` | `32` | Maximum AGENTS.md files. |
| `maximumFileBytes` | `65536` | Maximum bytes per instruction file. |
| `maximumTotalBytes` | `262144` | Maximum aggregate instruction bytes. |

### `context:deployedPrompts:limits`

Trusted machine/user/environment configuration only. Repository, session, and CLI overrides cannot change admission of the host's shipped prompt assets. Implementation: `src/Threadsmith.Context/DeployedPromptLoader.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumFileBytes` | `131072` | Maximum bytes per shipped prompt asset. |
| `maximumCatalogBytes` | `4194304` | Maximum aggregate shipped prompt bytes. |

### `semanticRefresh:limits`

Ordinary configuration. Implementation: `src/Threadsmith.DotNet/SemanticRefreshCoordinator.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumPendingPaths` | `1024` | Maximum pending filesystem paths before coalescing to broader refresh. |
| `maximumRecentHostEchoIdentities` | `1024` | Maximum remembered host mutation identities. |
| `maximumSafeReasonLength` | `256` | Maximum failure reason characters. |
| `maximumStableFileReadAttempts` | `2` | Maximum attempts to read a file without concurrent modification. |

### `execution`

Ordinary configuration. Implementation: `src/Threadsmith.Execution/ExecutionLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maxGoalContinuations` | `10` | Maximum automatic goal continuations per run after the initial work. Repository and session preferences can only lower the trusted ceiling (default 10). Zero disables automatic goal continuation, not manual resumption. Tool-free status checks count toward the run budget. |
| `maxRetainedToolCalls` | `256` | Conversation tool-call count; zero disables this cap. |
| `maxSourceFrontierEntries` | `256` | Maximum model-visible source references. |
| `maxSteeringCharacters` | `100000` | Maximum steering input characters. |
| `maxAgentDisplayFragments` | `256` | Maximum pending child display fragments. |
| `maxAgentDisplayFragmentCharacters` | `4096` | Maximum characters per display fragment. |
| `maxAgentDisplayLineCharacters` | `16384` | Maximum characters per child sanitizer line. |




### `agents:delegation`

Ordinary configuration. Implementation: `src/Threadsmith.Execution/DelegateAgentsContracts.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumDisagreements` | `8` | Maximum disagreement summaries; zero disables this bound. |
| `maximumDisagreementSubjectCharacters` | `256` | Maximum characters per disagreement subject; zero disables this bound. |

### `events`

Trusted-only machine/user/environment configuration. Repository, session, and CLI settings cannot shorten durable event delivery. Implementation: `src/Threadsmith.Execution/DomainEventStream.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `committedDeliveryTimeoutMilliseconds` | `5000` | Positive deadline for committed event delivery. Expiry removes a subscriber; choose a value that accommodates persistence latency. |

### `embeddings`

Ordinary configuration. Implementation: `src/Threadsmith.Embeddings.Local/LocalTextEmbeddingGenerator.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `disposalTimeoutMilliseconds` | `10000` | Maximum wait for active inference during shutdown. |

### `reranking`

Ordinary configuration. Implementation: `src/Threadsmith.Reranking.Local/LocalTextCrossEncoder.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `cpuThreads` | `8` | Requested positive CPU inference thread count; no artificial 32-thread cap. |
| `disposalTimeoutMilliseconds` | `10000` | Maximum wait for active inference during shutdown. |

### `extensions`

Ordinary configuration. Implementation: `src/Threadsmith.Extensions.Runtime/ShadowCopier.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `stabilityQuietPeriodMilliseconds` | `250` | Minimum quiet interval before shadow copying. |
| `stabilityTimeoutMilliseconds` | `30000` | Maximum wait for a stable extension package. |

### `tools:writeFile`

Ordinary configuration. Implementation: `src/Threadsmith.Tools/WriteFileTool.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maxContentBytes` | `1048576` | Maximum write_file content bytes. |
| `maxPathCharacters` | `4096` | Maximum write_file path characters; path authorization still applies. |

### `tools:semantic`

Ordinary configuration. Implementation: `src/Threadsmith.Tools/ToolLimits.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maxModelResults` | `100` | Maximum model-facing results from legacy semantic tools. |

### `tools:search`

Ordinary configuration. Implementation: `src/Threadsmith.Tools/BuiltInTools.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maxQueryCharacters` | `500` | Maximum file-search query characters. |
| `regexTimeoutMilliseconds` | `250` | Per-match regex timeout; at most 2,147,483,646 milliseconds, the regex engine's finite timeout ceiling. |
| `processTimeoutMilliseconds` | `25000` | Ripgrep process deadline. |

### `tools:config:csharp_script`

Ordinary configuration. Implementation: `src/Threadsmith.Tools/NewBuiltInTools.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `NumberOfWarmWorkersInPool` | `1` | Unused workers prepared in the background; `0` disables pooling. Startup preference, not a permission grant. |
| `WorkerCreationTimeOut` | `3000` | Worker creation/acquisition timeout in milliseconds, separate from script execution. Startup preference. |
| `timeout_ms` | `30000` | Script execution deadline in milliseconds. An explicit shorter setting such as `5000` still applies. |
| `max_output_bytes` | `65536` | Maximum worker output bytes. |
| `max_code_characters` | `65536` | Maximum submitted C# code characters. |
| `max_assembly_name_characters` | `128` | Maximum assembly-name characters. |
| `max_assembly_setting_characters` | `4096` | Maximum allowed-assemblies setting characters. |

### `webFetch`

Trusted ceiling; repository settings can narrow it. Implementation: `src/Threadsmith.Tools/WebFetch.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumHtmlTokens` | `100000` | Maximum parsed HTML tokens. |
| `maximumHtmlDepth` | `128` | Maximum HTML nesting depth. |
| `maximumJsonTokens` | `100000` | Maximum parsed JSON tokens. |
| `maximumJsonDepth` | `64` | Maximum JSON nesting depth. |
| `maximumStringCharacters` | `131072` | Maximum parsed string characters. |
| `referenceLifetimeSeconds` | `600` | Lifetime of issued retrieval references. |
| `maximumScannedUserCharacters` | `32768` | Maximum user message characters scanned for exact URLs. |
| `maximumUserUrlCandidates` | `8` | Maximum candidate URLs recognized. |
| `maximumReferences` | `100` | Maximum remembered retrieval references. |

### `webSearch:provider`

Trusted provider configuration. Implementation: `src/Threadsmith.Tools/WebSearch.cs`.

| Field | Default | Purpose |
|---|---:|---|
| `maximumQueryCharacters` | `500` | Maximum query characters; cannot exceed the provider 600-character limit. |
| `maximumJsonDepth` | `16` | Maximum provider response JSON depth. |
| `maximumFreshnessDays` | `365` | Maximum requested freshness in days; cannot exceed the days between the current UTC date and `DateOnly.MinValue`. |
| `maximumTitleCharacters` | `300` | Maximum result title characters. |
| `maximumSnippetCharacters` | `1000` | Maximum result snippet characters. |

## Anthropic provider limits

Put `resourceLimits` on the Anthropic provider entry in `~/.threadsmith/providers.json`, alongside `baseUrl` and `models`; it is not a top-level application configuration section. Stream frame, block, replay, metadata, and discovery limits are shared consistently by provider construction and catalog refresh.

```json
"resourceLimits": {
  "maximumToolCallIdCharacters": 256,
  "maximumSseFrameBytes": 1048576,
  "maximumContentBlocks": 4096,
  "maximumReplayBytes": 8388608,
  "maximumMetadataBytes": 1048576,
  "maximumDiscoveredModels": 128,
  "maximumDiscoveryPages": 10,
  "discoveryTimeoutMilliseconds": 15000,
  "metadataCacheLifetimeSeconds": 86400
}
```

## Existing settings with removed artificial ceilings

- `tools.readFile.defaultLines`, `maxLines`, and `maxContentBytes` can exceed the old 2,000-line / 50 KiB maxima. `tools.readFile.maxBytes` still controls the input file size.
- `tools.config.memories.Recall.RerankerCandidateLimit` and `tools.config.memories.Reconciliation.RerankerCandidateLimit` accept any positive count. The provider processes candidates in its supported batches; actual model token/shape limits remain in force.
- `repository.configurationBytes` (default 1 MiB, trusted machine/user/environment setting) is used by bootstrap and subsequent model, theme, allowed-host, and repository preference readers/writers.
- `mcp.maximumConcurrentConnections` defaults to 4 with no artificial maximum of 16. MCP profile startup/request/shutdown timeouts require positive values without the previous 30-minute / 5-minute caps.
- Model HTTP pool connections and lifetime/idle settings, hook handler budgets, script budgets, skill package/workflow budgets, and web fetch/search resource settings retain their existing configuration locations. Former arbitrary upper validation ceilings have been removed; positive values and meaningful cross-field relationships still apply.
- Session and hook-audit page counts are caller-supplied positive request values; they no longer have hidden 500/1,000-item ceilings.

## Limits intentionally retained

These are not general resource-capacity knobs:

- **Model and API contracts:** local embedding vector dimensions and model token/batch shapes; provider context/output capabilities; OpenAI-family wire tool names; supported protocol/schema versions. A configuration value cannot make an external model or API support another shape.
- **Brave search:** 600 query characters, 75 words, and 20 results follow the [Brave API request contract](https://api-dashboard.search.brave.com/api-reference/web/search/get). Locale syntax and supported codes are protocol validation.
- **Closed syntax and identity contracts:** enum members, recognized color/style syntax, canonical secret-reference grammar, schema identities, JSON duplicate/member validation, path confinement, and control-character rejection. These checks remain regardless of resource settings.
- **Hook attempt representation:** `maximumRetries` must be at most 2,147,483,646 so the one-based integer attempt field can represent the initial attempt plus every retry. Aggregate timeout validation uses wider arithmetic.
- **Serialized output representation:** C# script `max_output_bytes` cannot exceed 357,913,258 because JSON escaping plus envelope overhead must fit the process capture's 32-bit character count. Web-fetch URL, redirect, and extracted-content limits must together fit the 32-bit serialized tool-output byte count. Invalid combinations fail explicitly before execution.
- **Recursive Markdown traversal:** nesting is configurable from 1 through 32, preserving the original recursive renderer's safety ceiling. This prevents an unrecoverable stack overflow; deeper content falls back to escaped source. Raising the ceiling requires an iterative implementation, not a configuration override.
- **Algorithms and layout:** relevance/ranking thresholds, fuzzy edit distance, diversity sampling, generated-source classification probes, viewport row counts, Markdown heading levels, and fixed synchronization/coalescing channel capacities. These define behavior or screen layout rather than rejecting a repository for its size.
- **Cancellation cleanup:** the short noncooperative Roslyn-compilation backstop remains an internal cancellation mechanism, separate from the configured normal query deadline. Platform interop buffer dimensions and ordinary I/O block sizes remain implementation details.

The removed semantic-load file-count and aggregate 64 MiB restrictions have **not** been reintroduced. Fallback-search limits and transactional baseline capture are separate operations with explicitly named settings.

Semantic loading and refresh therefore have no fixed repository-size resource ceiling. Large contributor-controlled project inputs can consume substantial memory, I/O, and watcher resources even with read-only trust; trust controls execution authority, not a resource sandbox. This is the intended capacity policy, rather than an assurance that arbitrary repositories have bounded resource costs.

Diagnostic query pages use the smaller of `diagnosticPageSize` and `maximumModelDiagnostics`, preserving continuation across all results. Advisory projections report omitted advisories. Inventory projections that cannot fit even their summarized envelope return a bounded omission notice.
